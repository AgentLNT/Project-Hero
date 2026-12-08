using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;

// Standalone 12-unit benchmark. Array order is stable unit ID order.
public static class InitiativeBench
{
    const int N = 12, All = (1 << N) - 1, Radius = 8;
    const int Samples = 2000, Warmups = 500;
    static readonly int[] Initiative = { 12, 9, 10, 8, 11, 8, 10, 9, 12, 10, 8, 11 };
    static readonly int[] Previous = { 7, 56, 448, 3584 };
    static int Bit(int id) => 1 << id;
    static int First(int mask) => BitOperations.TrailingZeroCount((uint)mask);
    static int Distance((int x, int y) a, (int x, int y) b) => Math.Abs(a.x - b.x) + Math.Abs(a.y - b.y);
    static int[] Members(int mask) => Enumerable.Range(0, N).Where(i => (mask & Bit(i)) != 0).ToArray();
    // One nibble per member stores its group's lowest ID + 1. Smaller sequence wins ties.
    static ulong IdKey(int mask)
    {
        ulong key = 0, leader = (ulong)(First(mask) + 1);
        for (int rest = mask; rest != 0; rest &= rest - 1)
            key |= leader << (4 * (N - 1 - First(rest)));
        return key;
    }

    readonly record struct Score(int Groups, int Cost, int Kept, ulong Key)
    {
        public Score Plus(Score b) => new(Groups + b.Groups, Cost + b.Cost, Kept + b.Kept, Key | b.Key);
        public bool Beats(Score b) => Groups != b.Groups ? Groups > b.Groups :
            Cost != b.Cost ? Cost < b.Cost : Kept != b.Kept ? Kept > b.Kept : Key < b.Key;
    }

    sealed class Solver
    {
        readonly Score[] memo = new Score[1 << N];
        readonly int[] stamp = new int[1 << N];
        readonly Score[] single = Enumerable.Range(0, N).Select(i => new Score(0, 0, 0, IdKey(Bit(i)))).ToArray();
        readonly List<(int mask, Score score)>[] triples = Enumerable.Range(0, N)
            .Select(_ => new List<(int, Score)>()).ToArray();
        readonly int[] neighbors = new int[N];
        readonly int[,] distance = new int[N, N];
        int generation;
        public int Candidates, States;
        public Score Best;
        public int[][] Order;

        Score Solve(int remaining)
        {
            if (remaining == 0) return default;
            if (stamp[remaining] == generation) return memo[remaining];
            States++;
            int pivot = First(remaining);
            for (int rest = remaining; rest != 0; rest &= rest - 1)
            {
                int i = First(rest);
                if (triples[i].Count < triples[pivot].Count) pivot = i;
            }
            Score best = single[pivot].Plus(Solve(remaining ^ Bit(pivot)));
            foreach (var t in triples[pivot])
            {
                if ((t.mask & remaining) != t.mask) continue;
                Score candidate = t.score.Plus(Solve(remaining ^ t.mask));
                if (candidate.Beats(best)) best = candidate;
            }
            stamp[remaining] = generation;
            return memo[remaining] = best;
        }

        public void Round((int x, int y)[] positions, int locked)
        {
            generation++; // No result survives into the next round.
            Candidates = States = 0;
            int active = All ^ locked;
            for (int i = 0; i < N; i++)
            {
                triples[i].Clear();
                neighbors[i] = Bit(i);
                for (int j = i + 1; j < N; j++) distance[i, j] = Distance(positions[i], positions[j]);
            }
            for (int i = 0; i < N; i++)
            for (int j = i + 1; j < N; j++)
            for (int k = j + 1; k < N; k++)
            {
                int mask = Bit(i) | Bit(j) | Bit(k);
                if ((locked & mask) != 0 || distance[i,j] > Radius || distance[i,k] > Radius || distance[j,k] > Radius) continue;
                Score s = new(1, distance[i,j] + distance[i,k] + distance[j,k],
                    Array.IndexOf(Previous, mask) >= 0 ? 1 : 0, IdKey(mask));
                triples[i].Add((mask, s));
                triples[j].Add((mask, s));
                triples[k].Add((mask, s));
                neighbors[i] |= mask;
                neighbors[j] |= mask;
                neighbors[k] |= mask;
                Candidates++;
            }
            Best = default;
            while (active != 0)
            {
                int component = 0, frontier = Bit(First(active));
                while (frontier != 0)
                {
                    int i = First(frontier);
                    component |= Bit(i);
                    frontier = (frontier | neighbors[i]) & ~component;
                }
                Best = Best.Plus(Solve(component));
                active &= ~component;
            }
            ulong key = Best.Key | (locked == 0 ? 0UL : IdKey(locked));
            Order = Enumerable.Range(0, N).GroupBy(i => (key >> (4 * (N - 1 - i))) & 15)
                .OrderByDescending(g => g.Sum(i => Initiative[i])).ThenBy(g => g.Min())
                .Select(g => g.OrderByDescending(i => Initiative[i]).ThenBy(i => i).ToArray()).ToArray();
        }
    }

    // Independent exhaustive partition enumeration. No memo, component split or candidate lists.
    static Score BruteForce((int x, int y)[] p, int remaining)
    {
        if (remaining == 0) return default;
        int a = First(remaining), others = remaining ^ Bit(a);
        Score best = BruteForce(p, others).Plus(new Score(0, 0, 0, IdKey(Bit(a))));
        for (int b = a + 1; b < N; b++)
        for (int c = b + 1; c < N; c++)
        {
            int pair = Bit(b) | Bit(c);
            if ((others & pair) != pair) continue;
            int ab = Distance(p[a], p[b]), ac = Distance(p[a], p[c]), bc = Distance(p[b], p[c]);
            if (Math.Max(ab, Math.Max(ac, bc)) > Radius) continue;
            int mask = Bit(a) | pair;
            Score s = BruteForce(p, others ^ pair).Plus(new Score(1, ab + ac + bc,
                Previous.Contains(mask) ? 1 : 0, IdKey(mask)));
            if (s.Beats(best)) best = s;
        }
        return best;
    }

    static void Verify(Solver solver, (int, int)[] p, int locked)
    {
        solver.Round(p, locked);
        if (solver.Best != BruteForce(p, All ^ locked)) throw new Exception("Partition mismatch");
        var order = solver.Order;
        if (!order.SelectMany(g => g).OrderBy(i => i).SequenceEqual(Enumerable.Range(0, N)))
            throw new Exception("Unit coverage mismatch");
        if (locked != 0 && !order.Any(g => g.OrderBy(i => i).SequenceEqual(Members(locked))))
            throw new Exception("Lock mismatch");
        int[] sums = order.Select(g => g.Sum(i => Initiative[i])).ToArray();
        if (!sums.SequenceEqual(sums.OrderByDescending(s => s)) ||
            order.Any(g => !g.SequenceEqual(g.OrderByDescending(i => Initiative[i]).ThenBy(i => i))))
            throw new Exception("Window order mismatch");
    }

    static double[] Measure(Action<int> solve)
    {
        for (int i = 0; i < Warmups; i++) solve(i);
        var times = new double[Samples];
        for (int i = 0; i < Samples; i++)
        {
            long start = Stopwatch.GetTimestamp();
            solve(i);
            times[i] = (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;
        }
        Array.Sort(times);
        return times;
    }

    public static object Run()
    {
        var dense = Enumerable.Range(0, N).Select(i => (i % 4 + i / 4, i % 4 - i / 4)).ToArray();
        var front = Enumerable.Range(0, N).Select(i => (4 * (i % 6), 4 * (i / 6))).ToArray();
        var sparse = Enumerable.Range(0, N).Select(i => (14 * (i / 3) + i % 3, i % 3)).ToArray();
        var cases = new[] { ("四个分离的小组", sparse, 0), ("两排接战", front, 0), ("全员密集", dense, 0),
            ("密集且锁定三人", dense, 7), ("密集且锁定七人", dense, 127) };
        var solver = new Solver();
        foreach (var item in cases) Verify(solver, item.Item2, item.Item3);
        var random = new Random(1207);
        for (int trial = 0; trial < 100; trial++)
        {
            var p = new HashSet<(int, int)>();
            while (p.Count < N)
            {
                int x = random.Next(10), y = random.Next(10);
                p.Add((x+y, x-y));
            }
            Verify(solver, p.ToArray(), 0);
        }
        var results = new List<object>();
        foreach (var (name, p, locked) in cases)
        {
            var times = Measure(_ => solver.Round(p, locked));
            results.Add(new { name, candidates = solver.Candidates, states = solver.States,
                ordinaryTriples = solver.Best.Groups, cost = solver.Best.Cost, retained = solver.Best.Kept,
                medianMs = times[Samples / 2], p95Ms = times[(Samples * 95 / 100) - 1],
                p99Ms = times[(Samples * 99 / 100) - 1], maxMs = times[Samples - 1],
                meanMs = times.Average(), over60HzFrame = times.Count(ms => ms > 1000d / 60),
                orderIds = solver.Order.Select(g => g.Select(i => i + 1).ToArray()).ToArray() });
        }
        // Sweep a unit along three rows of valid grid points beside the dense formation.
        var hover = new List<(int,int)[]>();
        for (int row = 0; row < 3; row++)
        for (int col = 0; col < 8; col++)
        {
            int u = row % 2 == 0 ? col - 2 : 5 - col, v = -1 - row;
            var next = ((int,int)[])dense.Clone();
            next[0] = (u + v, u - v);
            hover.Add(next);
            Verify(solver, next, 0);
        }
        var sweep = Measure(i => solver.Round(hover[i % hover.Count], 0));
        var hoverResult = new { distinctCells = hover.Count, medianMs = sweep[Samples / 2],
            p95Ms = sweep[Samples * 95 / 100 - 1], p99Ms = sweep[Samples * 99 / 100 - 1], maxMs = sweep[Samples - 1],
            meanMs = sweep.Average(), over60HzFrame = sweep.Count(ms => ms > 1000d / 60) };
        return new { radius = Radius, samplesPerCase = Samples, warmupsPerCase = Warmups,
            exhaustiveChecks = cases.Length + 100 + hover.Count, runtime = Environment.Version.ToString(),
            tieredCompilationEnvironment = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"), results, hoverResult };
    }
}
