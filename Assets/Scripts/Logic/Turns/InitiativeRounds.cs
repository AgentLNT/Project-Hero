using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ProjectHero.Logic.Grid;

namespace ProjectHero.Logic.Turns
{
    public sealed record InitiativeMember(long Id, GridPoint Anchor, int Initiative);
    public sealed record InitiativeGroup(IReadOnlyList<long> Members, long Initiative, bool Duel = false);
    public sealed record InitiativeRound(int Number, IReadOnlyList<InitiativeGroup> Groups);
    public sealed record FormationLock(InitiativeGroup Group, int Fee, int RoundNumber);

    public sealed record InitiativeChange(long UnitId, bool Earlier);

    // Each instance compares candidate moves against one frozen, public board.
    public sealed class InitiativeMovePreview
    {
        private readonly InitiativeMember[] _members;
        private readonly InitiativeGroup[] _locks;
        private readonly InitiativeRound _round;
        private readonly int _radius;
        private readonly Lazy<Dictionary<long, int>> _baseline;

        public InitiativeMovePreview(IEnumerable<InitiativeMember> members, int radius, InitiativeRound round,
            IEnumerable<FormationLock> locks)
        {
            _members = members.ToArray();
            _radius = radius;
            _round = round;
            _locks = locks.Where(l => l.RoundNumber == round.Number + 1).Select(l => l.Group).ToArray();
            _baseline = new Lazy<Dictionary<long, int>>(() => WindowOrder(_members));
        }

        public IReadOnlyList<InitiativeChange> ChangesFor(long mover, GridPoint destination)
        {
            var before = _baseline.Value;
            var after = WindowOrder(_members.Select(m => m.Id == mover ? m with { Anchor = destination } : m));
            return after.Where(p => p.Value != before[p.Key]).OrderBy(p => p.Key)
                .Select(p => new InitiativeChange(p.Key, p.Value < before[p.Key])).ToArray();
        }

        private Dictionary<long, int> WindowOrder(IEnumerable<InitiativeMember> members)
        {
            var order = new Dictionary<long, int>();
            int position = 0;
            foreach (var group in InitiativeRounds.Build(members, _radius, _round, _locks).Groups)
            {
                foreach (long id in group.Members)
                {
                    order[id] = position;
                    if (!group.Duel) position++;
                }
                if (group.Duel) position++;
            }
            return order;
        }
    }

    public static class InitiativeRounds
    {
        public static long Distance(GridPoint a, GridPoint b) =>
            Math.Abs((long)a.X - b.X) + Math.Abs((long)a.Y - b.Y);

        private sealed record Choice(int A, int B, int C, BigInteger Mask, long Cost, bool Retained, BigInteger Tie);
        private sealed record Result(int Count, long Cost, int Retained, BigInteger Tie, Choice Head, Result Tail);

        public static InitiativeRound Build(IEnumerable<InitiativeMember> members, int radius,
            InitiativeRound previous = null, IReadOnlyList<InitiativeGroup> locks = null)
        {
            var all = members.ToDictionary(m => m.Id);
            var groups = new List<InitiativeGroup>();
            var used = new HashSet<long>();
            void AddGroup(IEnumerable<long> ids, bool duel = false)
            {
                var sorted = ids.OrderByDescending(id => all[id].Initiative).ThenBy(id => id).ToArray();
                groups.Add(new InitiativeGroup(Array.AsReadOnly(sorted), sorted.Sum(id => (long)all[id].Initiative), duel));
            }
            foreach (var group in locks ?? Array.Empty<InitiativeGroup>())
            {
                if (group.Members.Any(id => !all.ContainsKey(id) || used.Contains(id))) continue;
                used.UnionWith(group.Members);
                AddGroup(group.Members, group.Duel);
            }
            var units = all.Values.Where(m => !used.Contains(m.Id)).OrderBy(m => m.Id).ToArray();
            var candidates = units.Select(_ => new List<Choice>()).ToArray();
            // Digit i is the improvement over making unit i its own leader.
            // Digits cannot carry because a unit belongs to at most one selected triple.
            var weights = units.Select((_, i) => BigInteger.Pow(units.Length + 1, units.Length - 1 - i)).ToArray();
            var old = new HashSet<(long,long,long)>();
            foreach (var group in previous?.Groups ?? Array.Empty<InitiativeGroup>())
                if (group.Members.Count == 3)
                {
                    var ids = group.Members.OrderBy(id => id).ToArray();
                    old.Add((ids[0], ids[1], ids[2]));
                }
            for (int i = 0; i < units.Length; i++)
            for (int j = i + 1; j < units.Length; j++)
            {
                long ij = Distance(units[i].Anchor, units[j].Anchor);
                if (ij > radius) continue;
                for (int k = j + 1; k < units.Length; k++)
                {
                    long ik = Distance(units[i].Anchor, units[k].Anchor), jk = Distance(units[j].Anchor, units[k].Anchor);
                    if (ik > radius || jk > radius) continue;
                    var mask = (BigInteger.One << i) | (BigInteger.One << j) | (BigInteger.One << k);
                    var tie = weights[j] * (j - i) + weights[k] * (k - i);
                    var choice = new Choice(i,j,k,mask,ij + ik + jk,old.Contains((units[i].Id,units[j].Id,units[k].Id)), tie);
                    candidates[i].Add(choice); candidates[j].Add(choice); candidates[k].Add(choice);
                }
            }
            var empty = new Result(0, 0, 0, BigInteger.Zero, null, null);
            var memo = new Dictionary<BigInteger,Result>();
            Result Solve(BigInteger remaining)
            {
                if (remaining.IsZero) return empty;
                if (memo.TryGetValue(remaining, out var cached)) return cached;
                int pivot = 0;
                while ((remaining & (BigInteger.One << pivot)).IsZero) pivot++;
                Result best = null;
                foreach (var c in candidates[pivot])
                {
                    if ((remaining & c.Mask) != c.Mask) continue;
                    var tail = Solve(remaining ^ c.Mask);
                    var result = new Result(tail.Count + 1, tail.Cost + c.Cost,
                        tail.Retained + (c.Retained ? 1 : 0), tail.Tie + c.Tie, c, tail);
                    if (Better(result, best)) best = result;
                }
                var single = Solve(remaining ^ (BigInteger.One << pivot));
                if (Better(single, best)) best = single;
                return memo[remaining] = best;
            }
            var visited = new bool[units.Length];
            for (int i = 0; i < units.Length; i++)
            {
                if (visited[i]) continue;
                var stack = new Stack<int>();
                stack.Push(i);
                BigInteger component = 0;
                while (stack.Count > 0)
                {
                    int current = stack.Pop();
                    if (visited[current]) continue;
                    visited[current] = true;
                    component |= BigInteger.One << current;
                    foreach (var c in candidates[current])
                    {
                        if (!visited[c.A]) stack.Push(c.A);
                        if (!visited[c.B]) stack.Push(c.B);
                        if (!visited[c.C]) stack.Push(c.C);
                    }
                }
                for (var result = Solve(component); result.Head != null; result = result.Tail)
                {
                    var c = result.Head;
                    var ids = new[] {units[c.A].Id, units[c.B].Id, units[c.C].Id};
                    used.UnionWith(ids); AddGroup(ids);
                }
            }
            foreach (var unit in units) if (!used.Contains(unit.Id)) AddGroup(new[] {unit.Id});
            return new InitiativeRound((previous?.Number ?? 0) + 1, Array.AsReadOnly(groups
                .OrderByDescending(g => g.Initiative).ThenBy(g => g.Members.Min()).ToArray()));
        }

        private static bool Better(Result a, Result b)
        {
            if (b == null) return true;
            if (a.Count != b.Count) return a.Count > b.Count;
            if (a.Cost != b.Cost) return a.Cost < b.Cost;
            if (a.Retained != b.Retained) return a.Retained > b.Retained;
            return a.Tie > b.Tie;
        }
    }
}
