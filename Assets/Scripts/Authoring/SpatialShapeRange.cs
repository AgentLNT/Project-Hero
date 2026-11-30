using System;
using System.Collections.Generic;
using ProjectHero.Core.Grid;

namespace ProjectHero.Authoring
{
    public static class SpatialShapeRange
    {
        // A filled range contains 6 × radius² triangles and expands into twelve directions.
        public const int MaxFillRadius = 128;

        public enum Edit { FillInside, FillRing, FillBetween, ClearInside, ClearOutside, ClearBetween }

        public static long RingOf(TrianglePoint triangle)
        {
            long x = triangle.X, y = triangle.Y;
            // The ring is the smallest hexagon containing all three vertices of the triangle.
            // The two base vertices bound both diagonals; the apex can extend one row farther.
            long diagonal = (Math.Abs(x) + Math.Abs(y) + 1) / 2;
            long vertical = Math.Max(Math.Abs(y), Math.Abs(y + triangle.T));
            return Math.Max(diagonal, vertical);
        }

        public static List<TrianglePoint> Apply(IReadOnlyList<TrianglePoint> selected, int x, int y, Edit edit)
        {
            if (x < 0) throw new ArgumentOutOfRangeException(nameof(x));
            if (y < 0) throw new ArgumentOutOfRangeException(nameof(y));
            var (inner, outer) = edit switch
            {
                Edit.FillRing => (x, x),
                Edit.FillBetween or Edit.ClearBetween => (Math.Min(x, y), Math.Max(x, y)),
                _ => (0, x)
            };
            if (edit is Edit.ClearInside or Edit.ClearOutside or Edit.ClearBetween)
            {
                var kept = new List<TrianglePoint>(selected.Count);
                foreach (var triangle in selected)
                {
                    long ring = RingOf(triangle);
                    bool inRange = ring >= inner && ring <= outer;
                    if (inRange == (edit == Edit.ClearOutside)) kept.Add(triangle);
                }
                return kept;
            }

            if (outer > MaxFillRadius) throw new ArgumentOutOfRangeException(nameof(x));
            var result = new List<TrianglePoint>(selected);
            var seen = new HashSet<TrianglePoint>(selected);
            for (int row = -outer; row <= outer; row++)
            {
                // The x bound is determined by the two endpoints of the triangle's base edge.
                int bound = 2 * outer - Math.Abs(row) - 1;
                int first = -bound;
                if (((first + row) & 1) == 0) first++;
                for (int column = first; column <= bound; column += 2)
                for (int t = -1; t <= 1; t += 2)
                {
                    if (Math.Abs(row + t) > outer) continue;
                    var triangle = new TrianglePoint(column, row, t);
                    if (RingOf(triangle) >= inner && seen.Add(triangle)) result.Add(triangle);
                }
            }
            return result;
        }
    }
}
