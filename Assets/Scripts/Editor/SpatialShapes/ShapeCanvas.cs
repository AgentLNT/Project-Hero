using System;
using System.Collections.Generic;
using ProjectHero.Core.Grid;
using UnityEngine;
using UnityEngine.UIElements;

namespace ProjectHero.EditorTools
{
    internal sealed class ShapeCanvas : VisualElement
    {
        private const float RowHeight = .8660254f;
        private static readonly Color RangeLineColor = new Color32(84, 232, 129, 184);
        private static readonly Color RangeXColor = new Color32(219, 255, 115, 255);
        private static readonly Color RangeYColor = new Color32(99, 255, 212, 255);
        private static readonly Color ReferenceFillColor = new Color(.2f, .72f, .86f, .55f);
        private static readonly Vector2 StripeNormal = new Vector2(.7071068f, .7071068f);
        public Func<bool> BeginStroke;
        public Action<TrianglePoint, bool> Paint;
        public Action EndStroke;
        public Action<TrianglePoint?> Hover;
        public bool HasFitted { get; private set; }
        private readonly HashSet<TrianglePoint> selected = new HashSet<TrianglePoint>();
        private readonly HashSet<TrianglePoint> reference = new HashSet<TrianglePoint>();
        private readonly List<Label> rangeLabels = new List<Label>();
        private float scale = 42;
        private Vector2 pan;
        private int direction;
        private bool unit;
        private int pointer = -1;
        private bool panning;
        private bool erase;
        private Vector2 last;
        private TrianglePoint? hovered;
        private bool showRanges;
        private int rangeX;
        private int rangeY;
        private Vector2 Origin => contentRect.center + pan;

        public ShapeCanvas()
        {
            AddToClassList("shape-canvas");
            focusable = true;
            generateVisualContent += Draw;
            RegisterCallback<GeometryChangedEvent>(_ => UpdateRangeLabels());
            RegisterCallback<PointerDownEvent>(Down);
            RegisterCallback<PointerMoveEvent>(Move);
            RegisterCallback<PointerUpEvent>(Up);
            RegisterCallback<PointerCaptureOutEvent>(_ => Finish());
            RegisterCallback<PointerCancelEvent>(_ => Finish());
            RegisterCallback<PointerLeaveEvent>(_ => { hovered = null; Hover?.Invoke(null); MarkDirtyRepaint(); });
            RegisterCallback<WheelEvent>(e =>
            {
                Vector2 before = (e.localMousePosition - Origin) / scale;
                scale = Mathf.Clamp(scale * Mathf.Exp(-e.delta.y * .07f), 12, 160);
                pan = e.localMousePosition - contentRect.center - before * scale;
                UpdateRangeLabels(); MarkDirtyRepaint(); e.StopPropagation();
            });
        }

        public void SetShape(IEnumerable<TrianglePoint> points, int facing, bool isUnit)
        {
            selected.Clear(); foreach (var point in points) selected.Add(point);
            direction = facing; unit = isUnit; MarkDirtyRepaint();
        }

        public void SetReferenceVolume(IEnumerable<TrianglePoint> points)
        {
            reference.Clear(); foreach (var point in points) reference.Add(point);
            MarkDirtyRepaint();
        }

        public void SetRanges(bool visible, int x, int y)
        {
            if (showRanges == visible && rangeX == x && rangeY == y) return;
            showRanges = visible;
            rangeX = x;
            rangeY = y;
            UpdateRangeLabels(); MarkDirtyRepaint();
        }

        public void Fit()
        {
            if (contentRect.width < 1 || contentRect.height < 1) return;
            Vector2 min = new Vector2(-2, -2), max = new Vector2(2, 2);
            foreach (var p in CombinedPoints())
            {
                min = Vector2.Min(min, new Vector2((p.X - 1f) * .5f, -(p.Y + 1f) * RowHeight));
                max = Vector2.Max(max, new Vector2((p.X + 1f) * .5f, -(p.Y - 1f) * RowHeight));
            }
            scale = Mathf.Clamp(Mathf.Min((contentRect.width - 64) / (max.x - min.x), (contentRect.height - 64) / (max.y - min.y)), 12, 80);
            pan = -(min + max) * .5f * scale;
            HasFitted = true; UpdateRangeLabels(); MarkDirtyRepaint();
        }

        private IEnumerable<TrianglePoint> CombinedPoints()
        {
            foreach (var point in selected) yield return point;
            foreach (var point in reference) yield return point;
        }

        private Vector2 Position(float x, float y) => Origin + new Vector2(x * .5f, -y * RowHeight) * scale;
        private static void Triangle(Painter2D painter, Vector2 left, Vector2 right, Vector2 tip)
        {
            painter.BeginPath();
            painter.MoveTo(left);
            painter.LineTo(right);
            painter.LineTo(tip);
            painter.ClosePath();
        }

        private void DrawOverlapStripes(Painter2D painter, Vector2 left, Vector2 right, Vector2 tip, Vector2 origin, Color shapeColor)
        {
            // Sort the vertices by their projection across the diagonal stripes.
            bool pointsUp = tip.y < left.y;
            Vector2 first = pointsUp ? tip : left;
            Vector2 middle = pointsUp ? left : right;
            Vector2 last = pointsUp ? right : tip;
            float split = Vector2.Dot(middle - first, StripeNormal);
            float extent = Vector2.Dot(last - first, StripeNormal);
            float stripeWidth = Mathf.Clamp(scale / 8f, 2f, 5f);
            float period = 2f * stripeWidth;
            float phase = Mathf.Repeat(Vector2.Dot(first - origin, StripeNormal), period);

            Vector2 PointOnSplitEdge(float offset) => offset < split
                ? Vector2.Lerp(first, middle, Mathf.InverseLerp(0f, split, offset))
                : Vector2.Lerp(middle, last, Mathf.InverseLerp(split, extent, offset));

            void FillStripes(Color color, float offset)
            {
                painter.BeginPath();
                for (; offset < extent; offset += period)
                {
                    float from = Mathf.Max(0f, offset);
                    float to = Mathf.Min(extent, offset + stripeWidth);
                    if (from >= to) continue;

                    painter.MoveTo(Vector2.Lerp(first, last, Mathf.InverseLerp(0f, extent, from)));
                    painter.LineTo(Vector2.Lerp(first, last, Mathf.InverseLerp(0f, extent, to)));
                    if (to < extent) painter.LineTo(PointOnSplitEdge(to));
                    if (from < split && split < to) painter.LineTo(middle);
                    if (from > 0f) painter.LineTo(PointOnSplitEdge(from));
                    painter.ClosePath();
                }
                painter.fillColor = color;
                painter.Fill();
            }

            FillStripes(ReferenceFillColor, -phase);
            FillStripes(shapeColor, stripeWidth - phase);
        }

        private TrianglePoint? Hit(Vector2 local)
        {
            Vector2 grid = local - Origin;
            float x = grid.x * 2 / scale, y = -grid.y / (RowHeight * scale);
            int bx = Mathf.FloorToInt(x), by = Mathf.FloorToInt(y);
            for (int xx = bx - 1; xx <= bx + 1; xx++)
            for (int yy = by - 1; yy <= by + 1; yy++)
            for (int t = -1; t <= 1; t += 2)
            {
                if (!ProjectHero.Logic.Grid.TrianglePoint.IsValid(xx, yy, t)) continue;
                float height = (y - yy) * t;
                if (height >= 0 && height <= 1 && Mathf.Abs(x - xx) <= 1 - height + .00001f)
                    return new TrianglePoint(xx, yy, t);
            }
            return null;
        }

        private void Down(PointerDownEvent e)
        {
            if (e.button > 2 || pointer != -1) return;
            panning = e.button == 2;
            if (!panning && !(BeginStroke?.Invoke() ?? false)) return;
            Focus(); pointer = e.pointerId; last = e.localPosition;
            erase = e.button == 1 || e.shiftKey;
            this.CapturePointer(pointer);
            if (!panning) Sample(last);
            e.StopPropagation();
        }

        private void Move(PointerMoveEvent e)
        {
            Vector2 here = e.localPosition;
            hovered = Hit(here); Hover?.Invoke(hovered);
            if (pointer == e.pointerId)
            {
                if (panning) { pan += here - last; UpdateRangeLabels(); }
                else
                {
                    int samples = Mathf.CeilToInt(Vector2.Distance(last, here) / (scale * .15f));
                    for (int i = 1; i <= samples; i++) Sample(Vector2.Lerp(last, here, i / (float)samples));
                }
                last = here; e.StopPropagation();
            }
            MarkDirtyRepaint();
        }

        private void Sample(Vector2 local)
        {
            if (!contentRect.Contains(local)) return;
            var point = Hit(local); if (point.HasValue) Paint?.Invoke(point.Value, erase);
        }

        private void Up(PointerUpEvent e)
        {
            if (e.pointerId != pointer) return;
            int captured = pointer; Finish(); this.ReleasePointer(captured); e.StopPropagation();
        }

        private void Finish()
        {
            if (pointer == -1) return;
            if (!panning) EndStroke?.Invoke();
            pointer = -1;
        }

        private (int First, int Last) VisibleRanges()
        {
            Rect rect = contentRect;
            Vector2 o = Origin;
            float left = (rect.xMin - o.x) * 2 / scale, right = (rect.xMax - o.x) * 2 / scale;
            float top = (rect.yMin - o.y) / (RowHeight * scale), bottom = (rect.yMax - o.y) / (RowHeight * scale);
            float nearX = Mathf.Max(0, left, -right), nearY = Mathf.Max(0, top, -bottom);
            float farX = Mathf.Max(Mathf.Abs(left), Mathf.Abs(right)), farY = Mathf.Max(Mathf.Abs(top), Mathf.Abs(bottom));
            return (Mathf.Max(1, Mathf.FloorToInt(Mathf.Max(nearY, (nearX + nearY) * .5f))),
                Mathf.CeilToInt(Mathf.Max(farY, (farX + farY) * .5f)));
        }

        private void UpdateRangeLabels()
        {
            int used = 0;
            float axis = Origin.y;
            if (showRanges && contentRect.width >= 1 && axis >= 20 && axis <= contentRect.height)
            {
                var (first, last) = VisibleRanges();
                int stride = Mathf.CeilToInt(26 / scale);
                for (int ring = first; ring <= last; ring++)
                {
                    bool highlighted = ring == rangeX || ring == rangeY;
                    if (!highlighted && (ring % stride != 0 || Mathf.Abs(ring - rangeX) < stride || Mathf.Abs(ring - rangeY) < stride))
                        continue;
                    float x = Position(2f * ring, 0).x;
                    if (x < 18 || x > contentRect.width - 18) x = Position(-2f * ring, 0).x;
                    if (x < 18 || x > contentRect.width - 18) continue;
                    if (used == rangeLabels.Count)
                    {
                        var extra = new Label { pickingMode = PickingMode.Ignore };
                        extra.AddToClassList("range-label");
                        rangeLabels.Add(extra); Add(extra);
                    }
                    var label = rangeLabels[used++];
                    label.text = ring.ToString();
                    label.style.left = x - 17;
                    label.style.top = axis - (ring == rangeY && rangeY != rangeX && Math.Abs((long)rangeY - rangeX) < stride ? 34 : 17);
                    label.style.display = DisplayStyle.Flex;
                    var color = ColorForRange(ring);
                    color.a = 1;
                    label.style.color = color;
                    label.EnableInClassList("range-label--boundary", highlighted);
                }
            }
            for (int index = used; index < rangeLabels.Count; index++) rangeLabels[index].style.display = DisplayStyle.None;
        }

        private Color ColorForRange(int ring) => ring == rangeX ? RangeXColor : ring == rangeY ? RangeYColor : RangeLineColor;

        private void DrawRanges(Painter2D painter)
        {
            var (first, last) = VisibleRanges();
            for (int ring = first; ring <= last; ring++)
            {
                bool highlighted = ring == rangeX || ring == rangeY;
                painter.lineWidth = highlighted ? 2.2f : 1.05f;
                painter.strokeColor = ColorForRange(ring);
                painter.BeginPath();
                painter.MoveTo(Position(2f * ring, 0));
                painter.LineTo(Position(ring, ring));
                painter.LineTo(Position(-ring, ring));
                painter.LineTo(Position(-2f * ring, 0));
                painter.LineTo(Position(-ring, -ring));
                painter.LineTo(Position(ring, -ring));
                painter.ClosePath(); painter.Stroke();
            }
        }

        private void Draw(MeshGenerationContext context)
        {
            if (contentRect.width < 1 || contentRect.height < 1) return;
            var p = context.painter2D;
            var o = Origin;
            int xmin = Mathf.FloorToInt(-o.x * 2 / scale) - 2;
            int xmax = Mathf.CeilToInt((contentRect.width - o.x) * 2 / scale) + 2;
            int ymin = Mathf.FloorToInt((o.y - contentRect.height) / (RowHeight * scale)) - 1;
            int ymax = Mathf.CeilToInt(o.y / (RowHeight * scale)) + 1;
            var fill = unit ? new Color(.2f, .72f, .86f, .78f) : new Color(.95f, .48f, .25f, .8f);
            for (int x = xmin; x <= xmax; x++)
            for (int y = ymin; y <= ymax; y++)
            for (int t = -1; t <= 1; t += 2)
            {
                if (!ProjectHero.Logic.Grid.TrianglePoint.IsValid(x, y, t)) continue;
                var point = new TrianglePoint(x, y, t);
                bool inShape = selected.Contains(point);
                bool inReference = reference.Contains(point);
                bool overlaps = inShape && inReference;
                Vector2 left = Position(x - 1f, y);
                Vector2 right = Position(x + 1f, y);
                Vector2 triangleTip = Position(x, y + (float)t);
                if (overlaps) DrawOverlapStripes(p, left, right, triangleTip, o, fill);
                p.lineWidth = .7f; p.strokeColor = new Color(.36f, .46f, .56f, .45f);
                Triangle(p, left, right, triangleTip);
                if (!overlaps && (inShape || inReference))
                {
                    p.fillColor = inShape ? fill : ReferenceFillColor;
                    p.Fill();
                }
                p.Stroke();
                if (inReference && !inShape)
                {
                    p.lineWidth = 2; p.strokeColor = new Color(.3f, .86f, 1f);
                    Triangle(p, left, right, triangleTip); p.Stroke();
                }
                if (hovered.HasValue && hovered.Value == point)
                {
                    p.lineWidth = 2; p.strokeColor = Color.white; Triangle(p, left, right, triangleTip); p.Stroke();
                }
            }
            if (showRanges) DrawRanges(p);
            p.lineWidth = 2; p.strokeColor = new Color(1, .83f, .34f);
            p.BeginPath(); p.MoveTo(o - Vector2.right * 7); p.LineTo(o + Vector2.right * 7);
            p.MoveTo(o - Vector2.up * 7); p.LineTo(o + Vector2.up * 7); p.Stroke();
            float angle = direction * 30 * Mathf.Deg2Rad;
            var forward = new Vector2(Mathf.Cos(angle), -Mathf.Sin(angle));
            var side = new Vector2(-forward.y, forward.x);
            var tip = o + forward * 48;
            p.BeginPath(); p.MoveTo(o + forward * 12); p.LineTo(tip);
            p.MoveTo(tip - forward * 9 + side * 5); p.LineTo(tip); p.LineTo(tip - forward * 9 - side * 5); p.Stroke();
        }
    }
}
