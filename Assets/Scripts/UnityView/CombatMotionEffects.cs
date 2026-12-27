using System;
using System.Collections.Generic;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Snapshots;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ProjectHero.UnityView
{
    // Preserve tick-based contacts and swings between simulation steps. Append
    // knockback trails from the final interpolated positions of this render frame.
    internal sealed class CombatMotionEffects : IDisposable
    {
        private static readonly Color Blue = new Color(.12f, .78f, 1).linear;
        private static readonly Color Steel = new Color(.68f, .78f, 1).linear;
        private static readonly Color Amber = new Color(1, .38f, .035f).linear;
        private static readonly Color Gold = new Color(1, .7f, .13f).linear;
        private static readonly Color Light = new Color(1, .98f, .78f).linear;
        private readonly Camera _camera;
        private readonly GridView _grid;
        private readonly BattleDefinition _definition;
        private readonly Dictionary<long, Area> _areas = new();
        private readonly GameObject _root;
        private readonly Mesh _mesh;
        private readonly List<Vector3> _vertices = new List<Vector3>(512);
        private readonly List<Color> _colors = new List<Color>(512);
        private readonly List<int> _indices = new List<int>(768);
        private readonly List<(long Tick, Vector3 To, CombatAnimationProfile.WeaponStyle? Style)> _hits = new();
        private bool _dirty, _hadSlides;
        private readonly Dictionary<long, Trail> _trails = new();
        private Vector3 _forward, _up;

        private sealed class Trail
        {
            public readonly Vector3[] Tips = new Vector3[9];
            public long Plan, Tick;
            public int Count;

            public void Add(long plan, long tick, Vector3 point)
            {
                if (plan != Plan || tick < Tick || tick - Tick > 2) Count = 0;
                Plan = plan;
                if (Count > 0 && tick == Tick) { Tips[Count - 1] = point; return; }
                Tick = tick;
                if (Count == Tips.Length)
                {
                    Array.Copy(Tips, 1, Tips, 0, Count - 1);
                    Count--;
                }
                Tips[Count++] = point;
            }
        }

        public CombatMotionEffects(Camera camera, GridView grid, Material material, Transform parent, BattleDefinition definition)
        {
            _camera = camera;
            _grid = grid;
            _definition = definition;
            _mesh = new Mesh { name = "Combat motion accents" };
            _mesh.MarkDynamic();
            _root = new GameObject(_mesh.name, typeof(MeshFilter), typeof(MeshRenderer));
            _root.transform.SetParent(parent, true);
            _root.GetComponent<MeshFilter>().sharedMesh = _mesh;
            var renderer = _root.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
        }

        public void Consume(EventBatch events, LogicSnapshot snapshot, Dictionary<long, CombatUnitView> views)
        {
            if (!_camera) return;
            long tick = snapshot.Tick;
            _up = _camera.transform.up;
            _forward = _camera.transform.forward;
            _vertices.Clear();
            _colors.Clear();
            _indices.Clear();
            foreach (var entry in views)
            {
                if (!entry.Value) continue;
                var pose = entry.Value.WeaponPose;
                DrawArea(entry.Key, entry.Value, tick);
                if (pose?.Attack != null)
                {
                    int first = _vertices.Count;
                    DrawWeapon(entry.Key, pose, tick);
                    BehindFighters(first);
                }
            }
            foreach (var fact in events.EventsInSequenceOrder)
            {
                switch (fact)
                {
                    case DamageChannelResolvedEvent hit when hit.AfterBlockDamageQ10 > 0:
                        if (!views.TryGetValue(hit.TargetUnitId.Value, out var victim) || !victim) break;
                        var target = victim.transform.position + Vector3.up * .98f;
                        var weapon = views.TryGetValue(hit.AttackerUnitId.Value, out var owner) && owner
                            ? owner.WeaponPose : null;
                        _hits.Add((hit.Tick, target, weapon?.Style));
                        break;
                }
            }
            DrawContacts(tick);
            _dirty = true;
        }

        public void Finish(long tick)
        {
            if (!_camera) return;
            _vertices.Clear();
            _colors.Clear();
            _indices.Clear();
            DrawContacts(tick);
            _dirty = true;
        }

        public void RenderFrame(Dictionary<long, CombatUnitView> views)
        {
            if (!_camera) return;
            int count = _vertices.Count;
            _forward = _camera.transform.forward;
            foreach (var view in views.Values)
            {
                if (!view || !view.isActiveAndEnabled || !view.TryGetKnockbackTrail(out var from, out var head)) continue;
                var travel = head - from;
                var side = Vector3.Cross(_forward, travel).normalized;
                var tail = Vector3.ClampMagnitude(travel, 1.15f * _grid.SideLength);
                float width = .055f * Ease(0, .36f * _grid.SideLength, travel.magnitude);
                for (int j = -1; j <= 1; j++)
                {
                    var p = head + _grid.transform.up * .34f + side * (.18f * j);
                    Beam(p - tail * (j == 0 ? 1 : .75f), p, 0, width, Light);
                }
            }
            int added = _vertices.Count - count;
            if (_dirty || _hadSlides || added > 0) Upload();
            _dirty = false;
            _hadSlides = added > 0;
            if (added == 0) return;
            // Every triangle owns three vertices, colors and indices.
            _vertices.RemoveRange(count, added);
            _colors.RemoveRange(count, added);
            _indices.RemoveRange(count, added);
        }

        private void Upload()
        {
            if (_vertices.Count == 0 && _mesh.vertexCount == 0) return;
            _mesh.Clear();
            if (_vertices.Count == 0) return;
            _mesh.SetVertices(_vertices);
            _mesh.SetColors(_colors);
            _mesh.SetTriangles(_indices, 0);
        }

        private static float Ease(float a, float b, float t) => Mathf.SmoothStep(0, 1, Mathf.InverseLerp(a, b, t));

        // A plan's origin can move during windup. Freeze the geometry on the
        // impact tick so that a subsequent push cannot drag the strike with it.
        private sealed class Area
        {
            public long Plan, Impact;
            public GridPoint Anchor;
            public int Facing;
            public Vector3 Origin, Forward;
            public float Depth;
            public Color Color;
            public readonly List<(Vector3 A, Vector3 B, Vector3 C)> Tiles = new();
            public readonly HashSet<(GridPoint A, GridPoint B)> Outline = new();

            public void Build(GridView grid, AttackPayloadSpec payload, ActionPlanSnapshot plan, GridPoint anchor)
            {
                Plan = plan.ActionPlanId;
                Anchor = anchor;
                Facing = plan.Facing;
                Origin = grid.GridToWorld(anchor);
                Forward = grid.transform.rotation * Quaternion.Euler(0, -30 * Facing, 0) * Vector3.right;
                Depth = 0;
                Tiles.Clear();
                Outline.Clear();
                foreach (var tile in VolumeFootprint.ResolveTriangles(payload.Pattern.Directions, anchor, (GridDirection)Facing))
                {
                    var a = new GridPoint(tile.X - 1, tile.Y);
                    var b = new GridPoint(tile.X + 1, tile.Y);
                    var c = new GridPoint(tile.X, tile.Y + tile.T);
                    Edge(a, b); Edge(b, c); Edge(c, a);
                    Tiles.Add((Vertex(a), Vertex(b), Vertex(c)));
                }

                void Edge(GridPoint a, GridPoint b)
                {
                    var edge = a.CompareTo(b) < 0 ? (a, b) : (b, a);
                    if (!Outline.Add(edge)) Outline.Remove(edge);
                }
                Vector3 Vertex(GridPoint point)
                {
                    var p = grid.GridToWorld(point);
                    Depth = Mathf.Max(Depth, Vector3.Dot(p - Origin, Forward));
                    return p + grid.transform.up * .12f;
                }
            }
        }

        private void DrawArea(long unit, CombatUnitView view, long tick)
        {
            var plan = view.Attack;
            _areas.TryGetValue(unit, out var area);
            if (plan != null && tick <= plan.ImpactTick && plan.ImpactTick - tick <= 16)
            {
                var snapshot = view.LatestSnapshot;
                var anchor = new GridPoint(snapshot.X, snapshot.Y);
                if (area == null || area.Plan != plan.ActionPlanId || !area.Anchor.Equals(anchor) || area.Facing != plan.Facing)
                {
                    if (_definition.FindAction(new ActionSpecId(plan.ActionSpecId))?.Payload is not AttackPayloadSpec payload) return;
                    if (area == null) _areas.Add(unit, area = new Area());
                    area.Build(_grid, payload, plan, anchor);
                    area.Color = view.WeaponPose == null || view.WeaponPose.Sword ? Light : view.WeaponPose.Hammer ? Amber : Blue;
                }
                area.Impact = plan.ImpactTick;
            }
            if (area == null) return;
            long t = tick - area.Impact;
            if (t >= 11 || (t <= 0 && (plan == null || plan.ActionPlanId != area.Plan || plan.ImpactTick != area.Impact)))
            {
                _areas.Remove(unit);
                return;
            }
            float fade = Ease(-13, -2, t) * (1 - Ease(0, 11, t));
            if (fade <= 0) return;
            var color = area.Color;
            color.a = (.13f + .32f * Ease(-3, 0, t)) * fade;
            var weapon = view.WeaponPose;
            bool hammer = weapon?.Hammer == true;
            foreach (var tile in area.Tiles)
            {
                // A brief shock front travels over the legal triangles only.
                var delta = (tile.A + tile.B + tile.C) / 3 - area.Origin;
                float depth = Vector3.Dot(delta, area.Forward) / Mathf.Max(.01f, area.Depth);
                float wave = hammer ? (depth - .54f) * 11 : (depth - 1) * 6;
                float pulse = (1 - Ease(0, 3, Mathf.Abs(t - wave))) * fade;
                var tileColor = Color.Lerp(color, hammer ? Gold : Light, .45f * pulse);
                Triangle(tile.A, tile.B, tile.C, tileColor);
            }
            color.a = .85f * fade;
            var offset = _grid.transform.up * .12f;
            foreach (var edge in area.Outline)
                Beam(_grid.GridToWorld(edge.A) + offset, _grid.GridToWorld(edge.B) + offset, .032f, .032f, color);
            if (weapon?.Attack?.ActionPlanId != area.Plan || weapon.Sword || t < -5 || t > 7) return;
            int first = _vertices.Count;
            var tip = weapon.Tip;
            float power = Ease(-5, 0, t) * (1 - Ease(0, 7, t));
            var across = Vector3.Cross(_grid.transform.up, area.Forward);
            if (!hammer)
            {
                // A tapered gust starts at the unscaled spearhead. It never
                // seeks a target and finishes at the edge even on a miss.
                var end = area.Origin + area.Forward * area.Depth
                    + _grid.transform.up * Vector3.Dot(tip - area.Origin, _grid.transform.up);
                end = Vector3.Lerp(tip, end, Ease(-5, 0, t));
                Beam(tip, end, .135f * power, 0, Blue);
                Beam(tip, end, .055f * power, 0, Light);
                for (int side = -1; side <= 1; side += 2)
                    Beam(tip + across * (.31f * side), end, .043f * power, 0, Blue);
            }
            else if (t >= 0)
            {
                var point = Vector3.ProjectOnPlane(tip - area.Origin, _grid.transform.up) + area.Origin + offset;
                for (int i = -2; i <= 2; i++)
                {
                    var end = point + (area.Forward + across * (i * .38f)) * (.40f + .08f * t)
                        + _grid.transform.up * (.62f - .075f * i * i);
                    Beam(Vector3.Lerp(point, end, t / 8f), end, .105f * power, 0, Gold);
                }
            }
            BehindFighters(first);
        }

        private void DrawWeapon(long unit, CombatWeaponPose pose, long tick)
        {
            var plan = pose.Attack;
            long t = tick - plan.ImpactTick;
            if (t < -34 || t >= 12) return;
            var tip = pose.Tip;
            if (pose.Sword)
            {
                // A narrow glint follows the actual edge. Record every tick of
                // the fast cuts, including the continuation of the spin.
                if (t < -14) return;
                if (!_trails.TryGetValue(unit, out var edge)) _trails.Add(unit, edge = new Trail());
                edge.Add(plan.ActionPlanId, tick, tip);
                float strength = Ease(-12, -4, t) * (1 - Ease(1, 9, t));
                Beam(Vector3.Lerp(pose.Grip, tip, .58f), tip, 0, .042f * strength, Light);
                DrawSwordArc(edge, strength);
                return;
            }
            tip -= _forward * .15f;
            if (t < 0) Star(tip, (pose.Hammer ? .37f : .29f) * Ease(-34, -13, t) * (1 - Ease(-9, 0, t)),
                pose.Hammer ? Gold : Blue);
            float fade = 1 - Ease(1, 12, t);
            if (!pose.Hammer)
            {
                if (t < -10) return;
                Beam(Vector3.Lerp(pose.Grip, tip, .19f), tip, .008f, .135f * fade, Blue);
                Beam(Vector3.Lerp(pose.Grip, tip, .5f), tip, 0, .061f * fade, Light);
                return;
            }
            if (!_trails.TryGetValue(unit, out var trail)) _trails.Add(unit, trail = new Trail());
            if (t >= -26 && t <= 0 && t % 2 == 0) trail.Add(plan.ActionPlanId, tick, tip);
            if (trail.Plan != plan.ActionPlanId) return;
            for (int i = 1; i < trail.Count; i++)
            {
                float a = fade * (i - 1) / trail.Count, b = fade * i / (trail.Count - 1);
                Beam(trail.Tips[i - 1], trail.Tips[i], .145f * a, .145f * b, Amber);
                Beam(trail.Tips[i - 1], trail.Tips[i], .047f * a, .047f * b, Light);
            }
        }

        private void DrawSwordArc(Trail trail, float strength)
        {
            // A quick cut can span just four ticks. Round the joints between
            // samples inside the swept path and keep the live tip exact.
            var tips = trail.Tips;
            int last = trail.Count - 1;
            var point = tips[0];
            float width = 0;
            for (int i = 1; i <= last; i++)
            {
                var start = point;
                var mid = tips[i];
                var end = i == last ? mid : (mid + tips[i + 1]) * .5f;
                float speed = Mathf.Clamp01(Vector3.Distance(mid, tips[i - 1]) / .26f);
                float target = .078f * strength * speed * i / last;
                float initial = width;
                const int segments = 4;
                for (int j = 1; j <= segments; j++)
                {
                    float u = (float)j / segments;
                    var next = Vector3.Lerp(Vector3.Lerp(start, mid, u), Vector3.Lerp(mid, end, u), u);
                    float nextWidth = Mathf.Lerp(initial, target, u);
                    Beam(point, next, width, nextWidth, Steel);
                    Beam(point, next, width * .42f, nextWidth * .42f, Light);
                    point = next;
                    width = nextWidth;
                }
            }
        }

        // Preserve each vertex's screen position, but depth-test the weapon
        // effects just above the grid. Opaque silhouettes cut their own holes,
        // including bystanders, without guessing the size of a character.
        private void BehindFighters(int first)
        {
            if (first == _vertices.Count) return;
            var up = _grid.transform.up;
            var plane = _grid.transform.position + up * .06f;
            bool parallel = _camera.orthographic;
            var eye = _camera.transform.position;
            for (int i = first; i < _vertices.Count; i++)
            {
                var vertex = _vertices[i];
                var ray = parallel ? _forward : vertex - eye;
                float descent = -Vector3.Dot(ray, up);
                if (descent > .001f)
                    _vertices[i] = vertex + ray * (Vector3.Dot(vertex - plane, up) / descent);
            }
        }

        private void DrawContacts(long tick)
        {
            for (int i = _hits.Count - 1; i >= 0; i--)
            {
                var hit = _hits[i];
                float t = (tick - hit.Tick) / 16f;
                if (t >= 1 || t < 0) { _hits.RemoveAt(i); continue; }
                float fade = 1 - t;
                if (hit.Style.HasValue)
                {
                    int first = _vertices.Count;
                    bool hammer = hit.Style == CombatAnimationProfile.WeaponStyle.Hammer;
                    int rays = hammer ? 8 : 6;
                    for (int j = 0; j < rays; j++)
                    {
                        var ray = Quaternion.AngleAxis(j * (360f / rays) + 20, _forward) * _up;
                        Beam(hit.To + ray * (.44f + .68f * t), hit.To + ray * (.98f + .14f * t),
                            (hammer ? .085f : .062f) * fade, 0, hammer ? Gold : Light);
                    }
                    BehindFighters(first);
                    continue;
                }
                // Keep the contact flash visible on the near side of the model.
                // The attack footprint stays on the ground, behind opaque bodies.
                var p = hit.To - _forward * .85f;
                Star(p, .62f * fade * fade, Light);
                for (int j = 0; j < 7; j++)
                {
                    var ray = Quaternion.AngleAxis(j * 360f / 7 + 25, _forward) * _up * (.88f - .08f * (j % 3));
                    Beam(p + ray * (.16f + t * .79f), p + ray * (.68f + t * .34f), .07f * fade, 0,
                        Light);
                }
            }
        }

        private void Star(Vector3 point, float radius, Color color)
        {
            for (int i = 0; i < 4; i++)
            {
                var dir = Quaternion.AngleAxis(90 * i + 12, _forward) * _up;
                var edge = Vector3.Cross(dir, _forward) * (radius * .21f);
                Triangle(point + edge, point + dir * radius, point - edge, color);
            }
        }

        private void Beam(Vector3 a, Vector3 b, float start, float end, Color color)
        {
            var edge = Vector3.Cross(_forward, b - a).normalized;
            Triangle(a - edge * start, a + edge * start, b - edge * end, color);
            Triangle(b - edge * end, a + edge * start, b + edge * end, color);
        }

        private void Triangle(Vector3 a, Vector3 b, Vector3 c, Color color)
        {
            int start = _vertices.Count;
            _vertices.Add(a); _vertices.Add(b); _vertices.Add(c);
            _colors.Add(color); _colors.Add(color); _colors.Add(color);
            _indices.Add(start); _indices.Add(start + 1); _indices.Add(start + 2);
        }

        public void Dispose()
        {
            if (_root) _root.SetActive(false);
            if (Application.isPlaying) { Object.Destroy(_root); Object.Destroy(_mesh); }
            else { Object.DestroyImmediate(_root); Object.DestroyImmediate(_mesh); }
        }
    }
}
