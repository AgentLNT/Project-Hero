using System.Collections.Generic;
using ProjectHero.Logic.Snapshots;
using UnityEngine;

namespace ProjectHero.UnityView
{
    // Corrections on top of a freshly sampled two-handed clip. Both hands and the
    // weapon inherit the same torso rotation, so the shaft stays inside the hands.
    internal sealed class CombatWeaponPose
    {
        private readonly Transform _model, _root, _abdomen, _head;
        private readonly MeshFilter _weapon;
        private readonly CombatAnimationProfile _profile;
        private readonly bool _hammer;
        private readonly Transform _camera;
        private readonly ReactionArm _leftGrip, _rightGrip;

        public CombatWeaponPose(Animator animator, MeshFilter weapon, CombatAnimationProfile profile)
        {
            _model = animator.transform;
            _weapon = weapon;
            _profile = profile;
            _hammer = profile.Style == CombatAnimationProfile.WeaponStyle.Hammer;
            if (!profile.DirectionalReactions && (profile.FullBodyAttack || Sword)) return;
            var bones = new Dictionary<string, Transform>();
            foreach (var bone in animator.GetComponentsInChildren<Transform>(true)) bones[bone.name] = bone;
            if (profile.DirectionalReactions)
            {
                _rightGrip = new ReactionArm(bones, "R");
                if (!Sword) _leftGrip = new ReactionArm(bones, "L");
                if (profile.FullBodyAttack || Sword) return;
            }
            var camera = Camera.main;
            _camera = camera ? camera.transform : null;
            _root = bones["Body"];
            _abdomen = bones["Abdomen"];
            _head = bones["Head"];
        }

        public Vector3 Tip => _weapon.transform.TransformPoint(_profile.StrikePoint);
        public Vector3 Grip => _weapon.transform.position;
        public CombatAnimationProfile.WeaponStyle Style => _profile.Style;
        public bool Hammer => _hammer;
        public bool Sword => _profile.Style == CombatAnimationProfile.WeaponStyle.Default;
        public ActionPlanSnapshot Attack { get; private set; }

        public void ResetAttack() => Attack = null;

        // The ribs can recoil without pitching a hammer head through the
        // floor. Keep both wrists on the attacking grip, including any
        // authored slide of the support hand along the shaft.
        public void BraceStrike(Transform abdomen, Quaternion lean)
        {
            if (!abdomen || _rightGrip == null) return;
            var hand = _rightGrip.Hand;
            var rotation = hand.rotation;
            var origin = hand.position;
            var offset = Sword ? Vector3.zero : _leftGrip.Hand.position - origin;
            var support = Sword ? Quaternion.identity : _leftGrip.Hand.rotation;
            abdomen.rotation = lean * abdomen.rotation;
            var goal = origin + Vector3.ProjectOnPlane(hand.position - origin, _model.up);
            _rightGrip.Place(goal, rotation);
            if (!Sword) _leftGrip.Place(goal + offset, support);
        }

        public void AlignSupportHand()
        {
            if (_leftGrip == null) return;
            var hand = _rightGrip.Hand;
            var support = _leftGrip.Hand;
            // The authored grip is offset slightly from the shaft center.
            // Keep that offset and allow the hand to slide along its length.
            var rest = hand.position + hand.rotation * (_profile.ReactionGrip * _model.lossyScale.x);
            var point = rest + Vector3.Project(support.position - rest, hand.right);
            _leftGrip.Place(point, support.rotation);
        }

        // Local-space shoulder blends do not preserve a closed kinematic chain.
        // Keep the authored distance between hands on the blended shaft axis.
        public void BraceFall(Transform abdomen, Quaternion lean)
        {
            // On sword poses the free arm catches the fall. Hold the blade at
            // its blended height while the chest settles toward the ground.
            if (Sword)
            {
                var grip = _rightGrip.Hand;
                var position = grip.position;
                var rotation = grip.rotation;
                abdomen.rotation = lean * abdomen.rotation;
                _rightGrip.Place(position, rotation);
                return;
            }
            abdomen.rotation = lean * abdomen.rotation;
            if (_leftGrip == null) return;
            var l = _leftGrip.Goal;
            var r = _rightGrip.Goal;
            var axis = l.position - r.position;
            var span = r.rotation * (_profile.ReactionGrip * _model.lossyScale.x);
            var align = Quaternion.FromToRotation(span, axis);
            var center = (r.position + l.position) * .5f;
            var half = align * span * .5f;
            _rightGrip.Place(center - half, align * r.rotation);
            _leftGrip.Place(center + half, align * l.rotation);
        }

        private sealed class ReactionArm
        {
            public readonly Transform Goal;
            private readonly Transform _arm, _elbow, _wrist, _grip;
            public Transform Hand => _grip;

            public ReactionArm(Dictionary<string, Transform> bones, string side)
            {
                Goal = bones["PoleTarget." + side];
                _arm = bones["UpperArm." + side];
                _elbow = bones["LowerArm." + side];
                _wrist = bones["Fist." + side];
                _grip = bones["Fist1." + side];
            }

            public void Place(Vector3 point, Quaternion rotation)
            {
                var delta = rotation * Quaternion.Inverse(_grip.rotation);
                var wristRotation = delta * _wrist.rotation;
                var target = point - delta * (_grip.position - _wrist.position);
                var upper = _elbow.position - _arm.position;
                var lower = _wrist.position - _elbow.position;
                var axis = target - _arm.position;
                float distance = axis.magnitude;
                if (distance < .0001f) return;
                axis /= distance;
                // Allow the shoulder to follow a fully extended arm. Keeping
                // it fixed here lets the support hand slip off the shaft.
                float reach = upper.magnitude + lower.magnitude - .0001f;
                if (distance > reach)
                {
                    _arm.position += axis * (distance - reach);
                    distance = reach;
                }
                float along = (upper.sqrMagnitude - lower.sqrMagnitude + distance * distance) / (2 * distance);
                var bend = Vector3.ProjectOnPlane(upper, axis).normalized;
                var elbow = axis * along + bend * Mathf.Sqrt(Mathf.Max(0, upper.sqrMagnitude - along * along));
                _arm.rotation = Quaternion.FromToRotation(upper, elbow) * _arm.rotation;
                _elbow.rotation = Quaternion.FromToRotation(_wrist.position - _elbow.position,
                    target - _elbow.position) * _elbow.rotation;
                _wrist.rotation = wristRotation;
            }
        }

        public void Apply(ActionPlanSnapshot plan, long tick, float weight)
        {
            Attack = plan;
            if (_profile.FullBodyAttack || Sword) return;
            float time = tick - plan.ImpactTick;
            float preparation = Mathf.Min(45, plan.ImpactTick - plan.StartTick);
            float release = Mathf.Min(preparation * .7f, _hammer ? 18 : 9);
            float swing = Ease(-release, 0, time);
            float windup = Ease(-preparation, -release - Mathf.Min(3, preparation * .1f), time) * (1 - swing) * weight;
            float strike = swing * (1 - Ease(7, 24, time)) * weight;

            var forward = _model.forward;
            var right = _model.right;
            float side = Vector3.Dot(right, _camera ? _camera.right : Vector3.right) >= 0 ? 1 : -1;
            float advance = strike * (_hammer ? .17f : .25f) - windup * (_hammer ? .18f : .31f);
            float lower = windup * (_hammer ? .16f : .25f) + strike * .10f;
            _root.position += _model.lossyScale.x * (forward * advance - Vector3.up * lower);
            var head = _head.rotation;
            var lean = Quaternion.AngleAxis((_hammer ? -24 : -8) * windup + (_hammer ? 13 : 1) * strike, right);
            var roll = Quaternion.AngleAxis((_hammer ? -29 : -15) * side * windup, forward);
            var turn = Quaternion.AngleAxis(_hammer ? 0 : -32 * windup, Vector3.up);
            _abdomen.rotation = turn * lean * roll * _abdomen.rotation;
            _head.rotation = Quaternion.Slerp(head, _head.rotation, .4f);
        }

        private static float Ease(float a, float b, float t) => Mathf.SmoothStep(0, 1, Mathf.InverseLerp(a, b, t));
    }

    // Move only the visual child. Counter the model's translation at each foot,
    // then solve the legs against the two independent plant and lift timings.
    internal sealed class CombatAttackStep
    {
        private readonly Transform _model, _body;
        private readonly Leg _left, _right;
        private readonly CombatAnimationProfile.WeaponStyle _style;
        private readonly Transform _travelRoot;
        private readonly Transform _pelvis;
        private Pose _braceLeft, _braceRight;

        private CombatAttackStep(Transform model, Transform body, Dictionary<string, Transform> bones,
            CombatAnimationProfile profile)
        {
            _model = model;
            _body = body;
            _left = new Leg(bones, "L");
            _right = new Leg(bones, "R");
            _style = profile.Style;
            bones.TryGetValue("Body", out _pelvis);
            if (profile.FullBodyAttack) _travelRoot = bones["Root"];
        }

        public static CombatAttackStep Create(Transform model, Transform body, CombatAnimationProfile profile)
        {
            var bones = new Dictionary<string, Transform>();
            foreach (var bone in model.GetComponentsInChildren<Transform>(true)) bones[bone.name] = bone;
            foreach (var side in new[] { "L", "R" })
                if (!bones.ContainsKey("UpperLeg." + side) || !bones.ContainsKey("LowerLeg." + side)
                    || !bones.ContainsKey("LowerLeg." + side + "_end") || !bones.ContainsKey("Foot." + side)) return null;
            if (profile.FullBodyAttack && !bones.ContainsKey("Root")) return null;
            return new CombatAttackStep(model, body, bones, profile);
        }

        public void CaptureBrace()
        {
            _braceLeft = _left.Target;
            _braceRight = _right.Target;
        }

        public void ApplyBrace(float weight, Vector3 shift)
        {
            if (!_pelvis || weight <= 0) return;
            _pelvis.position += shift * _model.lossyScale.x;
            _left.Brace(_braceLeft, weight, _model);
            _right.Brace(_braceRight, weight, _model);
        }

        public void Apply(ActionPlanSnapshot plan, long tick, float weight, CombatWeaponPose pose, float depth)
        {
            if (_travelRoot)
            {
                // Limit only the forward stride. Preserve the limb pose, rigid
                // grip and full weapon length even on oversized characters.
                var axis = _model.forward;
                float authored = Vector3.Dot(_travelRoot.position - _model.position, axis);
                float advance = authored;
                if (authored > 0 && pose != null && !float.IsInfinity(depth))
                {
                    float reach = Vector3.Dot(pose.Tip - _model.position, axis);
                    advance -= Mathf.Clamp(reach - depth, 0, authored);
                }
                _body.position += axis * advance;
                _travelRoot.position -= axis * authored;
                return;
            }
            bool hammer = _style == CombatAnimationProfile.WeaponStyle.Hammer;
            bool spear = _style == CombatAnimationProfile.WeaponStyle.Spear;
            float t = tick - plan.ImpactTick;
            float start = -Mathf.Min(plan.ImpactTick - plan.StartTick, hammer ? 20 : spear ? 14 : 10);
            float end = Mathf.Min(plan.EndTick - plan.ImpactTick, hammer ? 27 : 22);
            if (t <= start || t >= end || weight <= 0) return;
            float Progress(float a, float b) => Mathf.SmoothStep(0, 1, Mathf.InverseLerp(a, b, t));
            float lead = Progress(start, start * .15f) - Progress(end * .47f, end);
            float trail = Progress(start * .55f, end * .13f) - Progress(end * .24f, end * .8f);
            float drive = Progress(start * .84f, 0) - Progress(end * .23f, end * .9f);
            var forward = _model.forward;
            float scale = _model.lossyScale.x * weight;
            float travel = spear ? .82f : hammer ? .60f : .38f;
            float shift = drive * travel;
            _body.position += forward * (scale * shift);
            _left.Step(forward, -_model.right, scale, lead, lead * (travel + .45f) - shift);
            _right.Step(forward, _model.right, scale, trail, trail * (travel + .12f) - shift);
        }

        private readonly struct Leg
        {
            private readonly Transform _thigh, _shin, _ankle, _foot;

            public Leg(Dictionary<string, Transform> bones, string side)
            {
                _thigh = bones["UpperLeg." + side];
                _shin = bones["LowerLeg." + side];
                _ankle = bones["LowerLeg." + side + "_end"];
                _foot = bones["Foot." + side];
            }

            public Pose Target => new Pose(_foot.localPosition, _foot.localRotation);

            public void Brace(Pose target, float weight, Transform model)
            {
                // Foot targets are siblings of the pelvis. Blend in root space
                // so the lunge and the committed grid displacement apply once.
                float height = model.InverseTransformPoint(_foot.position).y;
                var step = _foot.parent.TransformPoint(target.position) - _foot.position;
                // Preserve a load-bearing foot while the other foot steps.
                float lift = Mathf.InverseLerp(.025f, .09f, height);
                _foot.position += weight * (step - model.up * (Mathf.Max(0, Vector3.Dot(step, model.up)) * (1 - lift)));
                _foot.localRotation = Quaternion.Slerp(_foot.localRotation, target.rotation, weight);
                var bend = Vector3.ProjectOnPlane(_shin.position - _thigh.position, _ankle.position - _thigh.position);
                Solve(bend.sqrMagnitude > .0001f ? bend : model.forward);
            }

            // Two-bone solve against the independent foot target on the Warrior rig.
            public void Step(Vector3 forward, Vector3 outside, float scale, float phase, float offset)
            {
                float lift = .20f * Mathf.Sin(phase * Mathf.PI);
                _foot.position += (forward * offset + outside * (.065f * phase) + Vector3.up * lift) * scale;
                Solve(forward + outside * .28f);
            }

            private void Solve(Vector3 bend)
            {
                var target = _foot.position - _thigh.position;
                float distance = target.magnitude;
                if (distance < .001f) return;
                var dir = target / distance;
                float a = Vector3.Distance(_thigh.position, _shin.position);
                float b = Vector3.Distance(_shin.position, _ankle.position);
                distance = Mathf.Min(distance, a + b - .0001f);
                _foot.position = _thigh.position + dir * distance;
                float axial = Mathf.Clamp((a * a - b * b + distance * distance) / (2 * distance), -a, a);
                float height = Mathf.Sqrt(Mathf.Max(0, a * a - axial * axial));
                var knee = dir * axial + Vector3.ProjectOnPlane(bend, dir).normalized * height;
                _thigh.rotation = Quaternion.FromToRotation(_shin.position - _thigh.position, knee) * _thigh.rotation;
                _shin.rotation = Quaternion.FromToRotation(_ankle.position - _shin.position,
                    _foot.position - _shin.position) * _shin.rotation;
            }
        }
    }
}
