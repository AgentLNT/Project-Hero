using System.Linq;
using NUnit.Framework;
using ProjectHero.Core.Compatibility.Runtime;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Interactions;
using ProjectHero.Logic.Snapshots;
using ProjectHero.Logic.Units;
using ProjectHero.UnityView;
using UnityEditor;
using UnityEngine;

namespace ProjectHero.Authoring.Tests
{
    public sealed class Task10CombatAnimationTests
    {
        private const string Folder = "Assets/QuaterniusRPGTest/";
        private GameObject _root;
        private CombatUnitView _view;
        private UnitSnapshot _unit;
        private Animator _animator;
        private Transform _sword, _foot, _head;
        private CombatAnimationProfile _profile;

        [SetUp]
        public void SetUp()
        {
            _root = new GameObject("Animated view");
            var grid = _root.AddComponent<GridView>();
            _view = new GameObject("Unit").AddComponent<CombatUnitView>();
            _view.transform.SetParent(_root.transform, false);
            _view.Configure("hero", grid);
            var body = new GameObject("Visuals").transform;
            body.SetParent(_view.transform, false);
            var model = Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "Warrior.fbx"), body);
            model.transform.localRotation = Quaternion.Euler(0, 90, 0);
            _animator = model.GetComponent<Animator>();
            // EditMode has no game camera to mark the test rig as visible.
            _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            _animator.runtimeAnimatorController = AssetDatabase.LoadAssetAtPath<RuntimeAnimatorController>(Folder + "WarriorTest.controller");
            _view.ConfigureBody(body, _animator);
            _profile = AssetDatabase.LoadAssetAtPath<CombatAnimationProfile>(Folder + "WarriorMotion.asset");
            var so = new SerializedObject(_view);
            so.FindProperty("_animationProfile").objectReferenceValue = _profile;
            so.ApplyModifiedPropertiesWithoutUndo();
            var bones = model.GetComponentsInChildren<Transform>();
            _sword = bones.Single(t => t.name == "Warrior_Sword");
            _foot = bones.Single(t => t.name == "Foot.L");
            _head = bones.Single(t => t.name == "Head");
            using var sim = Task03.Task03.NewSim();
            _unit = sim.CurrentSnapshot.Units.Single(u => u.UnitId == Task03.Task03.HeroUnitId.Value)
                with { X = 0, Y = 0, Facing = 0 };
            _view.Bind(BattleInitializer.BuildInitialState(Task03.Task03.Definition, Task03.Task03.EncounterId, Task03.Task03.Inputs), _unit);
        }

        [TearDown]
        public void TearDown()
        {
            if (_view) _view.Unbind();
            Object.DestroyImmediate(_root);
        }

        private LogicSnapshot Snapshot(long tick, ActionPlanSnapshot plan = null, MovementSegmentSnapshot step = null, bool ended = false)
        {
            return new LogicSnapshot(tick, "test", "", "", ended ? new BattleEndSnapshot(true, tick, "test") : BattleEndSnapshot.Active(), new[] { _unit },
                null, null, null, null, 0, plan == null ? null : new[] { plan }, null, null, null,
                step == null ? null : new[] { step }, null, null, null, null,
                1, 1, 1, 1, 1, 1, 1, 1, 1, 1, HistorySummary.Empty(), "test");
        }

        private void Present(long tick, ActionPlanSnapshot plan = null, MovementSegmentSnapshot step = null, bool ended = false)
        {
            var snapshot = Snapshot(tick, plan, step, ended);
            _view.ApplyMovementSnapshot(snapshot);
            _view.ApplySnapshot(_unit);
        }

        private Vector3 Local(Transform bone) => _animator.transform.InverseTransformPoint(bone.position);

        [TestCase("long_spear", "spear_thrust", "LongSpear")]
        [TestCase("warhammer", "heavy_smash", "Warhammer")]
        public void EquippedWeaponFollowsBothHandsThroughContactAndUnbindRestoresSword(string weapon, string move, string meshName)
        {
            var mesh = _sword.GetComponent<MeshFilter>();
            var renderer = _sword.GetComponent<MeshRenderer>();
            var sword = mesh.sharedMesh;
            var materials = renderer.sharedMaterials;
            _view.Unbind();
            _unit = _unit with { DefinitionId = "unit.sample.equipped." + weapon + ".rank_1" };
            _view.Bind(BattleInitializer.BuildInitialState(Task03.Task03.Definition, Task03.Task03.EncounterId, Task03.Task03.Inputs), _unit);
            Assert.That(mesh.sharedMesh.name, Is.EqualTo(meshName));
            Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(mesh.sharedMesh.subMeshCount));
            var plan = new ActionPlanSnapshot(1, _unit.UnitId, "action." + move + ".equipped.test",
                State: (int)ActionPlanState.Running, StartTick: 10, ImpactTick: 70, EndTick: 110);
            var left = _animator.GetComponentsInChildren<Transform>().Single(t => t.name == "Fist1.L");
            var grip = _sword.parent;
            // The wooden shaft is symmetric around the line through the rear grip.
            var vertices = mesh.sharedMesh.vertices;
            var wood = mesh.sharedMesh.GetIndices(0).Distinct().Select(i => vertices[i]).ToArray();
            Vector3 centre = wood.Aggregate(Vector3.zero, (sum, vertex) => sum + vertex) / wood.Length;
            Vector3 Shaft() => (_animator.transform.InverseTransformPoint(_sword.TransformPoint(centre)) - Local(grip)).normalized;
            float highest = 0;
            for (int tick = 10; tick < 110; tick++)
            {
                Present(tick, plan);
                var separation = Local(left) - Local(grip);
                var axis = Shaft();
                Assert.That(Vector3.Cross(separation, axis).magnitude, Is.LessThan(.105f), "grip at " + tick);
                Assert.That(Vector3.Dot(separation, axis), Is.GreaterThan(.22f), "hand spacing at " + tick);
                var strike = Local(grip) + axis * (weapon == "long_spear" ? 2.74f : 1.44f);
                highest = Mathf.Max(highest, strike.y);
                if (tick != 70) continue;
                Assert.That(Mathf.Abs(strike.x), Is.LessThan(.17f));
                Assert.That(strike.z, Is.GreaterThan(weapon == "long_spear" ? 3.4f : 2f));
                if (weapon == "warhammer") Assert.That(highest, Is.GreaterThan(3.1f));
            }
            _view.Unbind();
            Assert.That(mesh.sharedMesh, Is.SameAs(sword));
            CollectionAssert.AreEqual(materials, renderer.sharedMaterials);
        }

        [Test]
        public void KnockbackNeedsDisplacementAndRecoversWithoutMovingTheAnchorAgain()
        {
            var push = new ForcedDisplacementResolvedEvent(10, 1, _view.UnitId, new GridPoint(0, 0),
                new GridPoint(0, 0), GridDirection.East, 1, 0, 100, 1, ForcedDisplacementStopReason.Boundary, null);
            _view.Consume(push);
            Present(16);
            float ready = Local(_head).z;
            _view.Consume(push with { Tick = 20, Sequence = 2, AppliedSteps = 1, To = new GridPoint(2, 0),
                StopReason = ForcedDisplacementStopReason.Completed });
            _unit = _unit with { X = 2 };
            Present(26);
            Assert.That(Local(_head).z, Is.GreaterThan(ready + .25f));
            _view.AdvanceVisual(.2f);
            Assert.That(_view.transform.position.x, Is.EqualTo(1).Within(.001f));
            Present(50);
            Assert.That(Local(_head).z, Is.EqualTo(ready).Within(.085f));
            Assert.That(_view.transform.position.x, Is.EqualTo(1).Within(.001f));
        }

        [TestCase(GridDirection.East, 2, 0)]
        [TestCase(GridDirection.West, -2, 0)]
        [TestCase(GridDirection.NorthEast, 1, 1)]
        [TestCase(GridDirection.SouthWest, -1, -1)]
        public void TrailOnlyCoversTravelledDistanceAndStopsAtDestination(GridDirection direction, int x, int y)
        {
            var from = new GridPoint(0, 0);
            var to = new GridPoint(x, y);
            var motion = new ForcedDisplacementMotion(direction, 100, 100, 22, 12, 1, new ActionPlanId(1));
            _view.Consume(new ForcedDisplacementStartedEvent(10, 1, _view.UnitId, from, motion));
            _unit = _unit with { ForcedMotion = motion };
            Present(10);
            Assert.That(_view.TryGetKnockbackTrail(out _, out _), Is.False);
            _view.AdvanceVisual(1f / 60);
            Assert.That(_view.TryGetKnockbackTrail(out var tail, out var head), Is.True);
            var destination = _root.GetComponent<GridView>().GridToWorld(to);
            Assert.That(tail, Is.EqualTo(Vector3.zero));
            Assert.That(head, Is.EqualTo(_view.transform.position));
            Assert.That(Vector3.Distance(head, destination * (23f / 144)), Is.LessThan(.001f));
            _view.SetPresentationPaused(true);
            _view.AdvanceVisual(1);
            Assert.That(_view.TryGetKnockbackTrail(out _, out var frozen), Is.True);
            Assert.That(frozen, Is.EqualTo(head));
            _view.SetPresentationPaused(false);
            Present(21);
            _view.AdvanceVisual(1f / 60);
            Assert.That(_view.transform.position, Is.EqualTo(destination));
            _view.Consume(new ForcedDisplacementResolvedEvent(22, 2, _view.UnitId, from, to, direction,
                1, 1, 100, 1, ForcedDisplacementStopReason.Completed, null));
            _unit = _unit with { X = x, Y = y, ForcedMotion = null };
            Present(22);
            _view.AdvanceVisual(.1f);
            Assert.That(_view.transform.position, Is.EqualTo(destination));
            Assert.That(_view.TryGetKnockbackTrail(out _, out _), Is.False);
        }

        [Test]
        public void RepeatedForcedStepsHoldTheRecoilUntilRelease()
        {
            _unit = _unit with { ForcedMotion = new ForcedDisplacementMotion(GridDirection.East, 200, 100, 30, 20, 1, new ActionPlanId(1)) };
            Present(10);
            Present(29);
            var tilted = Local(_head);
            _view.AdvanceVisual(1f / 60);
            Assert.That(_view.transform.position.x, Is.EqualTo(1).Within(.001f));
            _view.Consume(new ForcedDisplacementResolvedEvent(30, 1, _view.UnitId, new GridPoint(0, 0),
                new GridPoint(2, 0), GridDirection.East, 1, 1, 200, 1, ForcedDisplacementStopReason.Completed, null));
            _unit = _unit with { X = 2, ForcedMotion = _unit.ForcedMotion with { NextStepTick = 50, RemainingMomentumUnits = 100 } };
            Present(30);
            Assert.That(_view.transform.position.x, Is.EqualTo(1).Within(.001f));
            Assert.That(Vector3.Distance(Local(_head), tilted), Is.LessThan(.03f));
            Present(49);
            Assert.That(_view.transform.position.x, Is.InRange(1.9f, 2f));
            _unit = _unit with { X = 4, ForcedMotion = null };
            Present(50);
            Assert.That(_view.transform.position.x, Is.EqualTo(2).Within(.001f));
            Assert.That(Vector3.Distance(Local(_head), tilted), Is.LessThan(.03f));
            Present(70);
            Assert.That(Local(_head).z, Is.LessThan(tilted.z - .2f));
        }

        [TestCase(GridDirection.North, 0, false)]
        [TestCase(GridDirection.South, 0, true)]
        [TestCase(GridDirection.EastNorth, 8, false)]
        [TestCase(GridDirection.WestSouth, 3, true)]
        public void KnockdownFollowsContactOrResultantAndRestoresFacing(GridDirection force, int facing, bool combined)
        {
            _unit = _unit with { Facing = facing, State = (int)UnitState.KnockedDown, StateStartTick = 10, StateEndTick = 40 };
            var direction = combined ? GridDirection.East : force;
            _view.Consume(new DamageChannelResolvedEvent(10, 1, 1, _view.UnitId, new ActionPlanId(1),
                new UnitId(2), default, direction, 100, 100, null, 0, 0, "", null));
            if (combined)
            {
                _view.Consume(new TargetAggregateResolvedEvent(10, 2, 1, _view.UnitId, null, 0, 200, 200, 200,
                    force, 100, false, true, 1, ""));
                var motion = new ForcedDisplacementMotion(force, 200, 100, 34, 24, 1, new ActionPlanId(1));
                _view.Consume(new ForcedDisplacementStartedEvent(10, 3, _view.UnitId, new GridPoint(0, 0), motion));
                _unit = _unit with { ForcedMotion = motion };
            }
            Present(10);
            Present(24);
            var expected = Quaternion.Euler(0, -30 * (int)force, 0) * Vector3.right;
            var offset = Vector3.ProjectOnPlane(_head.position - _view.transform.position, Vector3.up);
            Assert.That(Vector3.Angle(offset, expected), Is.LessThan(8));
            Assert.That(offset.magnitude, Is.GreaterThan(1));
            Assert.That(Quaternion.Angle(_view.transform.rotation, Quaternion.Euler(0, -30 * facing, 0)), Is.LessThan(.1f));
            _unit = _unit with { ForcedMotion = null };
            Present(35);
            _unit = _unit with { State = (int)UnitState.Idle, StateStartTick = 40, StateEndTick = long.MaxValue };
            Present(52);
            Assert.That(Vector3.Angle(_animator.transform.forward, _view.transform.right), Is.LessThan(.1f));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SidePushKeepsFeetDownAndAnOngoingStrikeStillConnects(bool attacking)
        {
            var motion = new ForcedDisplacementMotion(GridDirection.North, 100, 100, 22, 12, 1, new ActionPlanId(1));
            var plan = attacking ? new ActionPlanSnapshot(2, _unit.UnitId, "action.quick_slash.small_values.test",
                State: (int)ActionPlanState.Running, StartTick: 1, ImpactTick: 24, EndTick: 51) : null;
            // The slash crouches below idle height. Compare the same windup frame
            // without a push, then start a fresh view timeline for the side hit.
            float windupHeight = 0;
            Vector3 plantedFoot = default;
            if (attacking)
            {
                _unit = _unit with { State = (int)UnitState.Windup };
                Present(10, plan);
                Present(18, plan);
                windupHeight = Local(_head).y;
                plantedFoot = Local(_foot);
                _view.Unbind();
                _view.Bind(BattleInitializer.BuildInitialState(Task03.Task03.Definition,
                    Task03.Task03.EncounterId, Task03.Task03.Inputs), _unit);
            }
            _unit = _unit with { ForcedMotion = motion, State = (int)(attacking ? UnitState.Windup : UnitState.Idle) };
            _view.Consume(new ForcedDisplacementStartedEvent(10, 1, _view.UnitId, new GridPoint(0, 0), motion));
            Present(10, plan);
            Present(18, plan);
            if (attacking)
            {
                Assert.That(Local(_head).y, Is.EqualTo(windupHeight).Within(.09f));
                Assert.That(Local(_foot).x, Is.LessThan(plantedFoot.x - .05f), "left leg braces against the side push");
                Assert.That(Local(_foot).y, Is.InRange(-.01f, .06f));
            }
            else
            {
                Assert.That(Local(_head).y, Is.GreaterThan(1.5f));
                Assert.That(Vector3.Angle(_animator.transform.forward, Vector3.right), Is.LessThan(1));
                Assert.That(Local(_head).x, Is.LessThan(-.5f));
            }
            _view.Consume(new ForcedDisplacementResolvedEvent(22, 2, _view.UnitId, new GridPoint(0, 0),
                new GridPoint(0, 2), GridDirection.North, 1, 1, 100, 1, ForcedDisplacementStopReason.Completed, null));
            _unit = _unit with { ForcedMotion = null, Y = 2 };
            Present(22, plan);
            _view.AdvanceVisual(.04f);
            Present(24, plan);
            Assert.That(_view.transform.position.z, Is.EqualTo(Mathf.Sqrt(3)).Within(.001f));
            Assert.That(Local(_head).y, Is.GreaterThan(1.5f));
            if (attacking)
            {
                Assert.That(Vector3.Distance(Local(_sword), new Vector3(.66f, 1.08f, 1.05f)), Is.LessThan(.025f));
                Assert.That(Vector3.Angle(_animator.transform.forward, Vector3.right), Is.LessThan(.1f));
            }
            _view.AdvanceVisual(.2f);
            Present(52);
            Assert.That(_view.transform.position.z, Is.EqualTo(Mathf.Sqrt(3)).Within(.001f));
            Assert.That(Vector3.Angle(_animator.transform.forward, Vector3.right), Is.LessThan(.1f));
        }

        [TestCase("sword", "quick_slash", 30)]
        [TestCase("long_spear", "spear_thrust", 48)]
        [TestCase("warhammer", "heavy_smash", 90)]
        public void AttackAndPushShareTheBraceThroughContactAndRecovery(string weapon, string move, int windup)
        {
            var profile = _profile;
            if (weapon != "sword")
            {
                _view.Unbind();
                _unit = _unit with { DefinitionId = "unit.sample.equipped." + weapon + ".rank_1" };
                _view.Bind(BattleInitializer.BuildInitialState(Task03.Task03.Definition, Task03.Task03.EncounterId, Task03.Task03.Inputs), _unit);
                profile = _profile.Weapons.Single(w => w.ConfigurationId == weapon).Motion;
            }
            var vertices = _sword.GetComponent<MeshFilter>().sharedMesh.vertices;
            var grid = _root.GetComponent<GridView>();
            Vector3 Tip() => _sword.TransformPoint(profile.StrikePoint) - _view.transform.position;
            ActionPlanSnapshot Strike(int impact) => new ActionPlanSnapshot(impact, _unit.UnitId,
                "action." + move + ".equipped.test", State: (int)ActionPlanState.Running,
                StartTick: impact - windup, ImpactTick: impact, EndTick: impact + 30);
            Present(100, Strike(100));
            var contact = Tip();
            int hit = 100;
            for (int i = 0; i < 12; i++)
            {
                var force = (GridDirection)i;
                var to = GridNeighborTable.OffsetPoint(force);
                int delay = i % 2 == 0 ? 12 : 24;
                // Bracket the *arrival*, as well as the start, around the hit.
                foreach (int offset in new[] { -delay - 1, -delay, 1 - delay, -12, -1, 0, 8, 24 }.Distinct())
                {
                    hit += 200;
                    var strike = Strike(hit);
                    int push = hit + offset, slide = push + delay;
                    var motion = new ForcedDisplacementMotion(force, 100, 100, slide, delay, 1, new ActionPlanId(2));
                    string at = move + " " + force + " at " + offset;
                    Vector3 priorHead = default, priorTip = default;
                    for (int t = Mathf.Min(hit - 15, push - 2); t <= hit + 70; t++)
                    {
                        if (t == push)
                        {
                            if (Mathf.Abs(slide - hit) <= 1 || offset == -1 || offset == 0 || offset == 24)
                                _view.Consume(new DamageChannelResolvedEvent(t, 1, 1, _view.UnitId, new ActionPlanId(2),
                                    new UnitId(2), default, force, 100, 100, null, 1024, 1024, "", null));
                            _view.Consume(new ForcedDisplacementStartedEvent(t, 2, _view.UnitId, default, motion));
                        }
                        if (t == slide)
                            _view.Consume(new ForcedDisplacementResolvedEvent(t, 3, _view.UnitId, default, to,
                                force, 1, 1, 100, 1, ForcedDisplacementStopReason.Completed, null));
                        bool active = t < strike.EndTick;
                        _unit = _unit with { X = t < slide ? 0 : to.X, Y = t < slide ? 0 : to.Y,
                            ForcedMotion = t >= push && t < slide ? motion : null,
                            State = (int)(active ? t < hit ? UnitState.Windup : UnitState.Recovery : UnitState.Idle),
                            StateStartTick = t < hit ? strike.StartTick : active ? hit : strike.EndTick,
                            StateEndTick = t < hit ? hit : active ? strike.EndTick : long.MaxValue };
                        Present(t, active ? strike : null);
                        if (t == slide)
                        {
                            Assert.That(_view.transform.position, Is.EqualTo(grid.GridToWorld(to)), at);
                            Assert.That(_view.IsInterpolating, Is.False, at);
                            Assert.That(_view.TryGetKnockbackTrail(out _, out _), Is.False, at);
                        }
                        _view.AdvanceVisual(1f / 60);
                        var destination = _root.GetComponent<GridView>().GridToWorld(to);
                        float progress = Vector3.Dot(_view.transform.position, destination) / destination.sqrMagnitude;
                        if (t < push) Assert.That(progress, Is.Zero.Within(.0001f), at);
                        if (t == push) Assert.That(progress, Is.InRange(.05f, .2f), at);
                        if (t >= slide - 1) Assert.That(progress, Is.EqualTo(1).Within(.0001f), at);
                        var head = _head.position - _view.transform.position;
                        var tip = Tip();
                        if (t == hit) Assert.That(Vector3.Distance(tip, contact), Is.LessThan(.001f), at);
                        if (t == strike.EndTick)
                        {
                            Assert.That(Vector3.Distance(head, priorHead), Is.LessThan(.2f), at);
                            Assert.That(Vector3.Distance(tip, priorTip), Is.LessThan(.5f), at);
                        }
                        if (t >= push && t < strike.EndTick)
                        {
                            var matrix = _animator.transform.worldToLocalMatrix * _sword.localToWorldMatrix;
                            float low = float.MaxValue;
                            foreach (var p in vertices) low = Mathf.Min(low, matrix.MultiplyPoint3x4(p).y);
                            Assert.That(low, Is.GreaterThanOrEqualTo(-.01f), at);
                        }
                        priorHead = head;
                        priorTip = tip;
                    }
                    Assert.That(Vector3.Distance(_view.transform.position, grid.GridToWorld(to)), Is.LessThan(.001f), at);
                }
            }
        }

        [TestCase(false, 0)]
        [TestCase(true, 0)]
        [TestCase(false, 3)]
        [TestCase(true, 3)]
        [TestCase(false, 6)]
        [TestCase(true, 6)]
        [TestCase(false, 9)]
        [TestCase(true, 9)]
        public void PushMovesTheSkeletonWithoutTurningTheModel(bool fall, int facing)
        {
            _unit = _unit with { Facing = facing };
            Present(9);
            var prior = _animator.transform.forward;
            var motion = new ForcedDisplacementMotion(GridDirection.East, 100, 100, 22, 12, 1, new ActionPlanId(1));
            _view.Consume(new ForcedDisplacementStartedEvent(10, 1, _view.UnitId, new GridPoint(0, 0), motion));
            for (int t = 10; t <= 43; t++)
            {
                bool down = fall && t < 40;
                if (t == 22)
                    _view.Consume(new ForcedDisplacementResolvedEvent(t, 2, _view.UnitId, new GridPoint(0, 0),
                        new GridPoint(2, 0), GridDirection.East, 1, 1, 100, 1, ForcedDisplacementStopReason.Completed, null));
                _unit = _unit with { ForcedMotion = t < 22 ? motion : null, X = t < 22 ? 0 : 2,
                    State = (int)(down ? UnitState.KnockedDown : UnitState.Idle), StateStartTick = down ? 10 : 40,
                    StateEndTick = down ? 40 : long.MaxValue };
                Present(t);
                Assert.That(Vector3.Angle(prior, _animator.transform.forward), Is.LessThan(.1f), "turn at " + t);
                if (t == 22)
                    Assert.That(_head.position.x - _view.transform.position.x, Is.GreaterThan(fall ? 1.4f : .35f));
                _view.AdvanceVisual(1f / 60);
                Assert.That(Vector3.Angle(prior, _animator.transform.forward), Is.LessThan(.1f));
            }
            Assert.That(Vector3.Angle(prior, _view.transform.right), Is.LessThan(1));
        }

        [TestCase("sword", false)]
        [TestCase("sword", true)]
        [TestCase("warhammer", false)]
        [TestCase("warhammer", true)]
        [TestCase("long_spear", false)]
        [TestCase("long_spear", true)]
        public void DirectionalTreesFollowAllTwelveForcesWithoutTurning(string weapon, bool fall)
        {
            if (weapon != "sword")
            {
                _view.Unbind();
                _unit = _unit with { DefinitionId = "unit.sample.equipped." + weapon + ".rank_1" };
                _view.Bind(BattleInitializer.BuildInitialState(Task03.Task03.Definition, Task03.Task03.EncounterId, Task03.Task03.Inputs), _unit);
            }
            var profile = weapon == "sword" ? _profile : _profile.Weapons.Single(w => w.ConfigurationId == weapon).Motion;
            Assert.That(profile.DirectionalReactions.animationClips.Distinct().Count(), Is.EqualTo(8));
            var vertices = _sword.GetComponent<MeshFilter>().sharedMesh.vertices;
            var left = _animator.GetComponentsInChildren<Transform>().Single(t => t.name == "Fist1.L");
            var front = fall ? profile.DrivenFall : profile.Knockback;
            front.SampleAnimation(_animator.gameObject, 0);
            var grip = _sword.InverseTransformPoint(left.position);
            float worstGrip = 0, lowest = 0;
            for (int i = 0; i < 12; i++)
            {
                int start = 10 + i * 60;
                var force = (GridDirection)i;
                var motion = new ForcedDisplacementMotion(force, 100, 100, start + 12, 12, 1, new ActionPlanId(2));
                var expected = Quaternion.Euler(0, -30 * i, 0) * Vector3.right;
                for (int t = 0; t <= 42; t++)
                {
                    bool down = fall && t < 36;
                    _unit = _unit with { ForcedMotion = t < 12 ? motion : null,
                        State = (int)(down ? UnitState.KnockedDown : UnitState.Idle),
                        StateStartTick = start, StateEndTick = down ? start + 36 : long.MaxValue };
                    Present(start + t);
                    Assert.That(Vector3.Angle(_animator.transform.forward, _view.transform.right), Is.LessThan(.1f));
                    if (t == (fall ? 12 : 7))
                    {
                        var offset = Vector3.ProjectOnPlane(_head.position - _view.transform.position, Vector3.up);
                        Assert.That(Vector3.Angle(expected, offset), Is.LessThan(12), force.ToString());
                        Assert.That(offset.magnitude, Is.GreaterThan(fall ? 1.15f : .45f));
                    }
                    if (t < 4 || t > (fall ? 32 : 24)) continue;
                    var matrix = _animator.transform.worldToLocalMatrix * _sword.localToWorldMatrix;
                    foreach (var v in vertices) lowest = Mathf.Min(lowest, matrix.MultiplyPoint3x4(v).y);
                    if (weapon != "sword")
                        worstGrip = Mathf.Max(worstGrip, Vector3.Distance(matrix.MultiplyPoint3x4(grip), Local(left)));
                }
            }
            Assert.That(lowest, Is.GreaterThanOrEqualTo(-.01f), "grip error " + worstGrip);
            Assert.That(worstGrip, Is.LessThan(.06f));
        }

        [Test]
        public void KnockdownBeginsFromInterruptedStrikeInsteadOfResettingToIdle()
        {
            var plan = new ActionPlanSnapshot(1, _unit.UnitId, "action.quick_slash.radius_1",
                State: (int)ActionPlanState.Running, StartTick: 1, ImpactTick: 31, EndTick: 61);
            Present(31, plan);
            var head = _head.position;
            var grip = _sword.position;
            var motion = new ForcedDisplacementMotion(GridDirection.East, 100, 100, 44, 12, 1, new ActionPlanId(2));
            _unit = _unit with { ForcedMotion = motion, State = (int)UnitState.KnockedDown,
                StateStartTick = 32, StateEndTick = 62 };
            Present(32);
            Assert.That(Vector3.Distance(_head.position, head), Is.LessThan(.01f));
            Assert.That(Vector3.Distance(_sword.position, grip), Is.LessThan(.01f));
            Present(36);
            Assert.That(Vector3.Distance(_sword.position, grip), Is.GreaterThan(.25f));
            Present(40);
            Assert.That(Local(_foot).y, Is.GreaterThan(.4f));
            Present(44);
            Assert.That(Local(_head).y, Is.LessThan(.6f));
            Assert.That(Local(_foot).y, Is.LessThan(.2f));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReactionInterpolatesBetweenTicksAndPausesWithoutDrift(bool fall)
        {
            var motion = new ForcedDisplacementMotion(GridDirection.East, 100, 100, 22, 12, 1, new ActionPlanId(1));
            _unit = _unit with { ForcedMotion = motion, State = (int)(fall ? UnitState.KnockedDown : UnitState.Idle),
                StateStartTick = 10, StateEndTick = 40 };
            Present(10);
            Present(12);
            var start = _head.position;
            _view.AdvanceVisual(1f / 120);
            var midway = _head.position;
            Assert.That(Vector3.Distance(start, midway), Is.GreaterThan(.005f));
            _view.SetPresentationPaused(true);
            _view.AdvanceVisual(1);
            Assert.That(_head.position, Is.EqualTo(midway));
            _view.SetPresentationPaused(false);
            _view.AdvanceVisual(1f / 120);
            var next = _head.position;
            Assert.That(Vector3.Distance(midway, next), Is.GreaterThan(.005f));
            Present(13);
            Assert.That(Vector3.Distance(next, _head.position), Is.LessThan(.001f));
            Assert.That(_view.transform.position.x, Is.EqualTo(.4375f).Within(.001f));
        }

        private void BeginFallAndSlide(int delay)
        {
            var motion = new ForcedDisplacementMotion(GridDirection.East, 200, 100, 10 + delay, delay, 1, new ActionPlanId(1));
            _view.Consume(new ForcedDisplacementStartedEvent(10, 1, _view.UnitId, new GridPoint(0, 0), motion));
            _unit = _unit with { State = (int)UnitState.KnockedDown, StateStartTick = 10, StateEndTick = 40, ForcedMotion = motion };
            Present(10);
            float previous = 0;
            for (int tick = 11; tick < 10 + delay; tick++)
            {
                Present(tick);
                Assert.That(_view.transform.position.x, Is.GreaterThan(previous).And.LessThan(1));
                Assert.That(_view.TryGetKnockbackTrail(out var tail, out var head), Is.True);
                Assert.That(tail, Is.EqualTo(Vector3.zero));
                Assert.That(head, Is.EqualTo(_view.transform.position));
                previous = _view.transform.position.x;
                if (tick == 10 + delay * 2 / 3)
                {
                    Assert.That(Local(_head).y, Is.InRange(1.15f, 1.75f));
                    Assert.That(Local(_foot).y, Is.GreaterThan(.4f));
                }
            }
            _view.Consume(new ForcedDisplacementResolvedEvent(10 + delay, 2, _view.UnitId, new GridPoint(0, 0),
                new GridPoint(2, 0), GridDirection.East, 1, 1, 200, 1, ForcedDisplacementStopReason.Completed, null));
            _unit = _unit with { X = 2, ForcedMotion = null };
            Present(10 + delay);
        }

        [TestCase(12)]
        [TestCase(24)]
        public void CombinedKnockdownLandsDuringTravelAndThenRecovers(int delay)
        {
            BeginFallAndSlide(delay);
            Assert.That(Local(_head).y, Is.LessThan(.6f));
            for (int tick = 10 + delay; tick <= 46; tick++)
            {
                if (tick == 40) _unit = _unit with { State = (int)UnitState.Idle, StateStartTick = 40, StateEndTick = long.MaxValue };
                Present(tick);
                Assert.That(_view.TryGetKnockbackTrail(out _, out _), Is.False);
                Assert.That(_view.transform.position.x, Is.EqualTo(1).Within(.001f));
            }
            Assert.That(Local(_head).y, Is.GreaterThan(2));
        }

        [Test]
        public void BlockedDrivenFallCompletesWithoutMovingOrRestartingTheFall()
        {
            var definition = Task03.Task03.Definition;
            var spec = definition.FindUnit(new UnitDefinitionId(_unit.DefinitionId));
            var volume = definition.FindVolume(spec.VolumeSpecId);
            var west = VolumeFootprint.ResolveCells(volume.Directions, default, GridDirection.East).First().Translate(-2, 0);
            var encounter = Task03.Task03.Encounter with { StaticWalls = new[] { west } };
            var mapping = BattleInitializer.BuildInitialState(definition, Task03.Task03.EncounterId, Task03.Task03.Inputs);
            var seed = new BattleSimulationSeed(definition with { Encounters = new[] { encounter } },
                encounter.EncounterId, Task03.Task03.Inputs, "", sceneUnitViews:
                    new System.Collections.Generic.Dictionary<EncounterSlotId, CombatUnitView> { [new EncounterSlotId("hero")] = _view });
            var registry = _root.AddComponent<BattleViewRegistry>();
            typeof(BattleViewRegistry).GetMethod("Bind", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Invoke(registry, new object[] { mapping, Snapshot(9), _root.GetComponent<GridView>(), seed });
            var motion = new ForcedDisplacementMotion(GridDirection.West, 100, 100, 34, 24, 1, new ActionPlanId(1));
            _unit = _unit with { State = (int)UnitState.KnockedDown, StateStartTick = 10, StateEndTick = 40, ForcedMotion = motion };
            registry.Consume(new EventBatch(10, new LogicEvent[] {
                new ForcedDisplacementStartedEvent(10, 1, _view.UnitId, default, motion) }), Snapshot(10));
            Present(33);
            Assert.That(_view.transform.position, Is.EqualTo(Vector3.zero));
            Assert.That(_view.TryGetKnockbackTrail(out _, out _), Is.False);
            var before = _head.position;
            _view.Consume(new ForcedDisplacementResolvedEvent(34, 2, _view.UnitId, new GridPoint(0, 0),
                new GridPoint(0, 0), GridDirection.West, 1, 0, 100, 1, ForcedDisplacementStopReason.StaticObstacle, null));
            _unit = _unit with { ForcedMotion = null };
            Present(34);
            Assert.That(_view.TryGetKnockbackTrail(out _, out _), Is.False);
            Assert.That(Vector3.Distance(before, _head.position), Is.LessThan(.25f));
            Assert.That(_view.transform.position, Is.EqualTo(Vector3.zero));
            Assert.That(Local(_head).y, Is.LessThan(.6f));
            _unit = _unit with { State = (int)UnitState.Idle, StateStartTick = 40, StateEndTick = long.MaxValue };
            Present(52);
            Assert.That(Local(_head).y, Is.GreaterThan(2));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LateRiseYieldsToNewActionOrDamage(bool attack)
        {
            BeginFallAndSlide(24);
            Present(39);
            _unit = _unit with { State = (int)UnitState.Idle, StateStartTick = 40, StateEndTick = long.MaxValue };
            Present(40);
            Assert.That(Local(_head).y, Is.InRange(1.2f, 2.05f));
            if (attack)
            {
                var plan = new ActionPlanSnapshot(2, _unit.UnitId, "action.quick_slash.small_values.test",
                    State: (int)ActionPlanState.Running, StartTick: 41, ImpactTick: 47, EndTick: 60);
                Present(41, plan);
                Present(47, plan);
                Assert.That(Vector3.Distance(Local(_sword), new Vector3(.66f, 1.08f, 1.05f)), Is.LessThan(.025f));
            }
            else
            {
                _view.Consume(new DamageChannelResolvedEvent(41, 3, 1, _view.UnitId, new ActionPlanId(2),
                    new UnitId(2), default, GridDirection.East, 0, 0, null, 1, 1, "", null));
                Present(42);
                Assert.That(Local(_head).y, Is.GreaterThan(1.7f));
            }
        }

        [TestCase("SwordAttack", 33)]
        [TestCase("SwordQuick", 14)]
        [TestCase("SwordCleave", 15)]
        [TestCase("SwordThrust", 26)]
        [TestCase("SwordWhirlwind", 30)]
        [TestCase("HammerAttack", 58)]
        [TestCase("SpearAttack", 30)]
        public void StrikeExtendsLimbsAndReturnsToRestWithRigidWeapon(string name, int contact)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "Arms/" + name + "Blender.anim");
            var bones = _animator.GetComponentsInChildren<Transform>().ToDictionary(t => t.name);
            var rear = name.StartsWith("Sword") ? "L" : "R";
            var shin = bones["LowerLeg." + rear];
            var ankle = bones["LowerLeg." + rear + "_end"];
            var foot = bones["Foot." + rear];
            float Arm() => Vector3.Distance(Local(bones["Fist.R"]), Local(bones["LowerArm.R"]));
            float Leg() => Vector3.Distance(Local(shin), Local(ankle));
            void Sample(int frame) => clip.SampleAnimation(_animator.gameObject, frame / clip.frameRate);
            Sample(0);
            float arm = Arm(), leg = Leg(), scale = _sword.lossyScale.x;
            for (int frame = contact - 3; frame <= contact + 3; frame++)
            {
                Sample(frame);
                Assert.That(_sword.lossyScale.x / scale, Is.EqualTo(1).Within(.005f), "weapon at " + frame);
                Assert.That(Vector3.Distance(Local(ankle), Local(foot)), Is.LessThan(.015f), "ankle at " + frame);
                if (frame != contact) continue;
                Assert.That(Arm() / arm, Is.InRange(1.32f, 1.48f));
                Assert.That(Leg() / leg, Is.GreaterThan(name == "SwordWhirlwind" ? 1.04f : 1.14f));
            }
            clip.SampleAnimation(_animator.gameObject, clip.length);
            Assert.That(Arm() / arm, Is.EqualTo(1).Within(.001f));
            Assert.That(Leg() / leg, Is.EqualTo(1).Within(.001f));
        }

        [TestCase("SwordQuick", 10, 14)]
        [TestCase("SwordCleave", 10, 15)]
        [TestCase("SwordAttack", 24, 33)]
        [TestCase("SwordThrust", 18, 26)]
        [TestCase("SwordWhirlwind", 16, 30)]
        [TestCase("HammerAttack", 45, 58)]
        [TestCase("SpearAttack", 22, 30)]
        public void AttackCoilsThenOpensTheShouldersWithHandsIntact(string name, int coil, int impact)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "Arms/" + name + "Blender.anim");
            var bones = _animator.GetComponentsInChildren<Transform>().ToDictionary(t => t.name);
            float Width() => Vector3.Distance(Local(bones["UpperArm.L"]), Local(bones["UpperArm.R"]));
            void Sample(int frame) => clip.SampleAnimation(_animator.gameObject, frame / clip.frameRate);
            Sample(0);
            float width = Width(), height = Local(_head).y, torso = bones["Torso"].lossyScale.x;
            bool slash = name == "SwordQuick" || name == "SwordCleave" || name == "SwordAttack";
            Sample(coil);
            Assert.That(Width() / width, Is.LessThan(.9f));
            Assert.That(Local(_head).y, Is.LessThan(height - (slash ? .5f : .2f)));
            Sample(impact);
            Assert.That(Width() / width, Is.GreaterThan(slash ? 1.5f : 1.2f));
            Assert.That(bones["Torso"].lossyScale.x / torso, Is.GreaterThan(slash ? 1.25f : 1.1f));
            Sample(impact + 2);
            Assert.That(Width() / width, Is.GreaterThan(1.2f));
            int last = Mathf.RoundToInt(clip.length * clip.frameRate);
            for (int frame = 0; frame <= last; frame++)
            {
                Sample(frame);
                foreach (var side in "LR")
                    Assert.That(Vector3.Distance(Local(bones["Thumb1." + side]), Local(bones["Fist." + side])),
                        Is.LessThan(.01f), "thumb " + side + " at " + frame);
            }
            Assert.That(Width() / width, Is.EqualTo(1).Within(.001f));
            Assert.That(bones["Torso"].lossyScale.x / torso, Is.EqualTo(1).Within(.001f));
        }

        [TestCase("action.quick_slash", 30)]
        [TestCase("action.wide_cleave", 60)]
        [TestCase("action.whirlwind", 80)]
        public void SwordDeformsDuringSwingWithoutScalingBladeOrLeavingResidualPose(string action, int windup)
        {
            var torso = _animator.GetComponentsInChildren<Transform>().Single(t => t.name == "Torso");
            var variant = _profile.Variants.Single(v => v.ActionId == action);
            Assert.That(variant.Clip, Is.Not.SameAs(_profile.Attack));
            var plan = new ActionPlanSnapshot(1, _unit.UnitId, action + ".radius_1",
                State: (int)ActionPlanState.Running, StartTick: 10, ImpactTick: 10 + windup, EndTick: 40 + windup);
            Present(9);
            float rest = torso.lossyScale.x;
            float length = _sword.lossyScale.x;
            float widest = 1, narrowest = 1;
            for (int tick = 10; tick < plan.EndTick; tick++)
            {
                Present(tick, plan);
                float ratio = torso.lossyScale.x / rest;
                widest = Mathf.Max(widest, ratio);
                narrowest = Mathf.Min(narrowest, ratio);
                Assert.That(_sword.lossyScale.x / length, Is.EqualTo(1).Within(.01f), "blade at " + tick);
                Assert.That(_view.transform.position, Is.EqualTo(Vector3.zero));
                if (tick == plan.ImpactTick && action != "action.whirlwind")
                    Assert.That(_animator.transform.position.x, Is.GreaterThan(.5f));
            }
            Assert.That(widest, Is.GreaterThan(1.12f));
            Assert.That(narrowest, Is.LessThan(.91f));
            Present(plan.EndTick);
            Assert.That(torso.lossyScale.x / rest, Is.EqualTo(1).Within(.001f));
            Present(plan.EndTick + 1, plan with { StartTick = plan.EndTick - windup + 1,
                ImpactTick = plan.EndTick + 1, EndTick = plan.EndTick + 31 });
            _view.Unbind();
            Assert.That(torso.lossyScale.x / rest, Is.EqualTo(1).Within(.001f));
        }

        [TestCase("warhammer")]
        [TestCase("long_spear")]
        [TestCase("sword")]
        public void RearHitBracesForwardWithoutFallingOrAddingRootTravel(string weapon)
        {
            if (weapon != "sword")
            {
                _view.Unbind();
                _unit = _unit with { DefinitionId = "unit.sample.equipped." + weapon + ".rank_1" };
                _view.Bind(BattleInitializer.BuildInitialState(Task03.Task03.Definition, Task03.Task03.EncounterId, Task03.Task03.Inputs), _unit);
            }
            var rear = _animator.GetComponentsInChildren<Transform>().Single(t => t.name == "Foot.R");
            var motion = new ForcedDisplacementMotion(GridDirection.East, 100, 100, 22, 12, 1, new ActionPlanId(1));
            _unit = _unit with { ForcedMotion = motion };
            for (int tick = 10; tick < 22; tick++)
            {
                Present(tick);
                Assert.That(Local(_head).y, Is.GreaterThan(1.5f));
                Assert.That(Local(rear).y, Is.InRange(-.01f, .06f));
                float u = (tick - 10) / 12f;
                Assert.That(_view.transform.position.x, Is.EqualTo(u * (2 - u)).Within(.001f));
                Assert.That(_view.TryGetKnockbackTrail(out _, out _), Is.EqualTo(tick > 10));
                if (tick == 16) Assert.That(Local(_head).z, Is.GreaterThan(.55f));
            }
        }

        [Test]
        public void HammerBrieflyStopsWhileSpearKeepsExtending()
        {
            Vector3 Grip(string weapon, int frame)
            {
                var clip = _profile.Weapons.Single(w => w.ConfigurationId == weapon).Motion.Attack;
                clip.SampleAnimation(_animator.gameObject, frame / clip.frameRate);
                return Local(_sword);
            }

            var impact = Grip("warhammer", 58);
            Assert.That(Vector3.Distance(impact, Grip("warhammer", 60)), Is.LessThan(.001f));
            Assert.That(Grip("warhammer", 63).y, Is.LessThan(impact.y - .04f));
            var spear = Grip("long_spear", 30);
            Assert.That(Grip("long_spear", 31).z, Is.GreaterThan(spear.z));
            Assert.That(Grip("long_spear", 33).z, Is.GreaterThan(spear.z));
            Assert.That(Grip("long_spear", 39).z, Is.LessThan(spear.z));
        }

        [TestCase("Sword")]
        [TestCase("Hammer")]
        [TestCase("Spear")]
        public void DrivenFallSettlesWithoutASecondBounceBeforeRising(string style)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "Arms/" + style + "DrivenFallBlender.anim");
            float Height(int frame)
            {
                clip.SampleAnimation(_animator.gameObject, frame / clip.frameRate);
                return Local(_head).y;
            }
            float lowest = Height(19);
            for (int frame = 20; frame <= 23; frame++)
            {
                float height = Height(frame);
                Assert.That(height, Is.LessThan(lowest + .035f));
                lowest = Mathf.Min(lowest, height);
            }
            Assert.That(Height(28), Is.GreaterThan(1));
        }

        [TestCase("warhammer")]
        [TestCase("long_spear")]
        public void TwoHandedAttacksAndReactionsKeepTheShaftInHandAndClearOfTheFloor(string weapon)
        {
            var binding = _profile.Weapons.Single(w => w.ConfigurationId == weapon);
            var motion = binding.Motion;
            Assert.That(motion.FullBodyAttack, Is.True);
            var vertices = binding.Mesh.vertices;
            var left = _animator.GetComponentsInChildren<Transform>().Single(t => t.name == "Fist1.L");
            var wood = binding.Mesh.GetIndices(0).Distinct().Select(i => vertices[i]).ToArray();
            var center = wood.Aggregate(Vector3.zero, (sum, vertex) => sum + vertex) / wood.Length;
            var reactions = motion.DirectionalReactions.animationClips.Distinct().ToArray();
            Assert.That(reactions.Length, Is.EqualTo(8));
            foreach (var clip in reactions.Append(motion.Attack))
            {
                int frames = Mathf.RoundToInt(clip.length * clip.frameRate);
                for (int frame = 0; frame <= frames; frame++)
                {
                    clip.SampleAnimation(_animator.gameObject, frame / clip.frameRate);
                    var matrix = _animator.transform.worldToLocalMatrix * _sword.localToWorldMatrix;
                    var axis = (matrix.MultiplyPoint3x4(center) - Local(_sword.parent)).normalized;
                    var grip = Local(left) - Local(_sword.parent);
                    string at = clip.name + " frame " + frame;
                    Assert.That(Vector3.Cross(grip, axis).magnitude, Is.LessThan(.06f), at);
                    Assert.That(Vector3.Dot(grip, axis), Is.GreaterThan(.22f), at);
                    float lowest = float.PositiveInfinity;
                    foreach (var vertex in vertices)
                        lowest = Mathf.Min(lowest, matrix.MultiplyPoint3x4(vertex).y);
                    Assert.That(lowest, Is.GreaterThanOrEqualTo(-.01f), at);
                }
            }
        }

        [TestCase("long_spear", "spear_thrust", "LongSpear")]
        [TestCase("warhammer", "heavy_smash", "Warhammer")]
        public void AttackStepsForwardWithFixedWeaponLengthAndBlendsBackWhenInterrupted(string weapon, string move, string meshName)
        {
            _view.Unbind();
            _unit = _unit with { DefinitionId = "unit.sample.equipped." + weapon + ".rank_1" };
            _view.Bind(BattleInitializer.BuildInitialState(Task03.Task03.Definition, Task03.Task03.EncounterId, Task03.Task03.Inputs), _unit);
            var mesh = _sword.GetComponent<MeshFilter>();
            var rest = mesh.sharedMesh;
            var scale = _sword.localScale;
            var origin = _animator.transform.position;
            var plan = new ActionPlanSnapshot(1, _unit.UnitId, "action." + move + ".equipped.test",
                State: (int)ActionPlanState.Running, StartTick: 10, ImpactTick: 70, EndTick: 110);
            Present(50, plan);
            var windup = BladeTip();
            Assert.That(mesh.sharedMesh.name, Is.EqualTo(meshName));
            Present(50, plan);
            Assert.That(Vector3.Distance(BladeTip(), windup), Is.LessThan(.001f));
            Present(70, plan);
            Assert.That(mesh.sharedMesh, Is.SameAs(rest));
            Assert.That(_sword.localScale, Is.EqualTo(scale));
            Assert.That(_animator.transform.position.x - origin.x, Is.GreaterThan(.5f));
            Assert.That(_view.transform.position.x, Is.EqualTo(0).Within(.001f));
            Assert.That(_foot.position.x - origin.x, Is.GreaterThan(.95f));
            Assert.That(Vector3.Distance(BladeTip(), windup), Is.GreaterThan(1));
            var lunge = _animator.transform.position;
            _unit = _unit with { State = (int)UnitState.KnockedDown, StateStartTick = 71, StateEndTick = 101 };
            Present(71);
            Assert.That(Vector3.Distance(_animator.transform.position, lunge), Is.LessThan(.001f));
            float previous = Vector3.Distance(lunge, origin);
            for (int tick = 72; tick <= 75; tick++)
            {
                Present(tick);
                float distance = Vector3.Distance(_animator.transform.position, origin);
                Assert.That(distance, Is.LessThan(previous));
                Assert.That(previous - distance, Is.LessThan(.4f * Vector3.Distance(lunge, origin)));
                Assert.That(mesh.sharedMesh, Is.SameAs(rest));
                Assert.That(_sword.localScale, Is.EqualTo(scale));
                Assert.That(_view.transform.position.x, Is.EqualTo(0).Within(.001f));
                previous = distance;
            }
            Assert.That(previous, Is.LessThan(.001f));
        }

        [TestCase("action.spear_thrust", "LongSpear")]
        [TestCase("action.heavy_smash", "Warhammer")]
        public void SingleAttackChoosesTheModelFromTheFinalSetEvenWithoutEquipmentSuffix(string attack, string expected)
        {
            var source = Task03.Task03.Definition;
            var setId = source.FindUnit(new UnitDefinitionId(_unit.DefinitionId)).ActionSetId;
            var only = source.FindActionSet(setId).ActionSpecIds.Single(id => id.Value.StartsWith(attack + "."));
            var definition = source with { ActionSets = source.ActionSets.Select(s =>
                s.ActionSetId == setId ? s with { ActionSpecIds = new[] { only } } : s).ToArray() };
            _view.Unbind();
            _view.Bind(BattleInitializer.BuildInitialState(source, Task03.Task03.EncounterId, Task03.Task03.Inputs),
                _unit, definition);
            Assert.That(_sword.GetComponent<MeshFilter>().sharedMesh.name, Is.EqualTo(expected));
        }

        [TestCase(6)]
        [TestCase(7)]
        public void OversizedSpearShortensTravelAtTheDirectionalFootprintEdge(int facing)
        {
            var definition = Task03.Task03.Definition;
            var set = definition.FindActionSet(definition.FindUnit(new UnitDefinitionId(_unit.DefinitionId)).ActionSetId);
            var id = set.ActionSpecIds.Single(a => a.Value.StartsWith("action.spear_thrust."));
            var pattern = ((AttackPayloadSpec)definition.FindAction(id).Payload).Pattern;
            var grid = _root.GetComponent<GridView>();
            var forward = Quaternion.Euler(0, -30 * facing, 0) * Vector3.right;
            float depth = VolumeFootprint.ResolveCells(pattern.Directions, default, (GridDirection)facing)
                .Max(p => Vector3.Dot(grid.GridToWorld(p) - grid.GridToWorld(default), forward));
            var binding = _profile.Weapons.Single(w => w.ConfigurationId == "long_spear");
            var motion = binding.Motion;
            _view.Unbind();
            motion.Attack.SampleAnimation(_animator.gameObject, motion.Attack.length * motion.Contact);
            float authored = Vector3.Dot(_sword.TransformPoint(motion.StrikePoint) - _animator.transform.position,
                _animator.transform.forward);
            motion.Attack.SampleAnimation(_animator.gameObject, 0);
            // Exceed the available depth by 10% without changing the weapon mesh.
            _animator.transform.parent.localScale *= 1.1f * depth / authored;
            _view.Bind(BattleInitializer.BuildInitialState(definition, Task03.Task03.EncounterId, Task03.Task03.Inputs),
                _unit, definition);
            var plan = new ActionPlanSnapshot(1, _unit.UnitId, id.Value, State: (int)ActionPlanState.Running,
                StartTick: 10, ImpactTick: 58, EndTick: 88, Facing: facing);
            Present(10, plan);
            float scale = _sword.lossyScale.x;
            Present(58, plan);
            float reach = Vector3.Dot(_sword.TransformPoint(motion.StrikePoint) - _view.transform.position, forward);
            Assert.That(reach, Is.EqualTo(depth).Within(.01f));
            Assert.That(_sword.lossyScale.x / scale, Is.EqualTo(1).Within(.005f));
            Assert.That(_view.transform.position, Is.EqualTo(Vector3.zero));
            Assert.That(Vector3.Dot(_animator.transform.position, forward), Is.GreaterThan(0));
        }

        [Test]
        public void MixedSetSwitchesAtWindupAndReusesTheCorrectMotionBank()
        {
            var definition = Task03.Task03.Definition;
            var setId = definition.FindUnit(new UnitDefinitionId(_unit.DefinitionId)).ActionSetId;
            var actions = definition.FindActionSet(setId).ActionSpecIds;
            var mesh = _sword.GetComponent<MeshFilter>();
            var original = mesh.sharedMesh;
            var scale = _sword.localScale;
            _view.Unbind();
            _view.Bind(BattleInitializer.BuildInitialState(definition, Task03.Task03.EncounterId, Task03.Task03.Inputs),
                _unit, definition);
            long start = 10;
            foreach (var (action, expected) in new[] { ("spear_thrust", "LongSpear"), ("heavy_smash", "Warhammer"),
                ("quick_slash", original.name), ("spear_thrust", "LongSpear") })
            {
                var id = actions.Single(a => a.Value.StartsWith("action." + action + "."));
                var plan = new ActionPlanSnapshot(start, _unit.UnitId, id.Value,
                    State: (int)ActionPlanState.Running, StartTick: start, ImpactTick: start + 45, EndTick: start + 75);
                Present(start, plan);
                Assert.That(mesh.sharedMesh.name, Is.EqualTo(expected));
                Present(start + 45, plan);
                Assert.That(mesh.sharedMesh.name, Is.EqualTo(expected));
                Assert.That(_sword.localScale, Is.EqualTo(scale));
                if (action == "quick_slash")
                    Assert.That(Vector3.Distance(Local(_sword), new Vector3(.66f, 1.08f, 1.05f)), Is.LessThan(.025f));
                Present(start + 75);
                Assert.That(mesh.sharedMesh.name, Is.EqualTo(expected));
                start += 90;
            }
            _view.Unbind();
            Assert.That(mesh.sharedMesh, Is.SameAs(original));
        }

        [TestCase(0, "VIEW_ATTACK_UNMAPPED")]
        [TestCase(1, "VIEW_ATTACK_MAPPING_DUPLICATE")]
        [TestCase(2, "VIEW_ATTACK_WEAPON_INVALID")]
        [TestCase(3, "VIEW_WEAPON_SOCKET_INVALID")]
        public void SeedRejectsInvalidAssignedModelsBeforeBattle(int mode, string code)
        {
            var copy = Object.Instantiate(_profile);
            try
            {
                if (mode == 0) copy.Weapons[0].Attacks = new[] { "action.spear_thrust_extra" };
                if (mode == 1) copy.Weapons[0].Attacks = new[] { "action.quick_slash" };
                if (mode == 2) copy.Weapons[0].Mesh = null;
                if (mode == 3) copy.Weapons[0].MeshNode = "MissingNode";
                var so = new SerializedObject(_view);
                so.FindProperty("_animationProfile").objectReferenceValue = copy;
                so.ApplyModifiedPropertiesWithoutUndo();
                var seed = new ProjectHero.Core.Compatibility.Runtime.BattleSimulationSeed(Task03.Task03.Definition,
                    Task03.Task03.EncounterId, Task03.Task03.Inputs, "test", sceneUnitViews:
                    new System.Collections.Generic.Dictionary<EncounterSlotId,CombatUnitView>
                        { [new EncounterSlotId("hero")] = _view });
                Assert.That(seed.Validate(), Does.StartWith(code).And.EndWith("|hero"));
            }
            finally { Object.DestroyImmediate(copy); }
        }

        private Vector3 BladeTip()
        {
            var tip = _sword.GetComponent<MeshFilter>().sharedMesh.vertices.OrderByDescending(p => p.sqrMagnitude).First();
            return _animator.transform.InverseTransformPoint(_sword.TransformPoint(tip));
        }

        [TestCase("action.spear_thrust", 2.48f)]
        [TestCase("action.wide_cleave", 2.08f)]
        public void RetargetedBladeCrossesTheForwardLineAtImpact(string id, float reach)
        {
            var plan = new ActionPlanSnapshot(1, _unit.UnitId, id + ".small_values.test",
                State: (int)ActionPlanState.Running, StartTick: 5, ImpactTick: 55, EndTick: 85);
            Present(51, plan);
            var before = BladeTip();
            Present(55, plan);
            var impact = BladeTip();
            Assert.That(Mathf.Abs(impact.x), Is.LessThan(.16f));
            Assert.That(impact.z, Is.EqualTo(reach).Within(.06f));
            Assert.That(Vector3.Distance(before, impact), Is.GreaterThan(.4f));
        }

        [TestCase(30)]
        [TestCase(60)]
        public void KnockdownHoldsTheGroundThenRisesWithinTheControlInterval(int duration)
        {
            _unit = _unit with { State = (int)UnitState.KnockedDown, StateStartTick = 10, StateEndTick = 10 + duration };
            Present(10 + duration / 2);
            Assert.That(Local(_head).y, Is.InRange(.28f, .5f));
            Present(10 + duration * 3 / 4);
            Assert.That(Local(_head).y, Is.InRange(1.45f, 2.05f));
            Present(10 + duration - 1);
            Assert.That(Local(_head).y, Is.GreaterThan(2));
            _unit = _unit with { State = (int)UnitState.Idle };
            Present(10 + duration);
            Assert.That(_animator.gameObject.activeInHierarchy, Is.True);
            Assert.That(Local(_head).y, Is.GreaterThan(2));
        }

        [TestCase("action.quick_slash", 30)]
        [TestCase("action.wide_cleave", 60)]
        public void CutHoldsForThreeRecoveryTicksThenFollowsThrough(string action, int windup)
        {
            int hit = 10 + windup;
            var plan = new ActionPlanSnapshot(1, _unit.UnitId, action + ".radius_1",
                State: (int)ActionPlanState.Running, StartTick: 10, ImpactTick: hit, EndTick: hit + 30);
            var rear = _animator.GetComponentsInChildren<Transform>().Single(t => t.name == "Fist.L");
            var tip = _profile.StrikePoint;
            Present(hit - 1, plan);
            Vector3 before = _sword.TransformPoint(tip);
            Present(hit, plan);
            Vector3 contact = _sword.TransformPoint(tip), hand = rear.position;
            Assert.That(Vector3.Distance(before, contact), Is.GreaterThan(.25f));
            for (int age = 1; age <= 3; age++)
            {
                Present(hit + age, plan);
                Assert.That(Vector3.Distance(_sword.TransformPoint(tip), contact), Is.LessThan(.01f), "tip " + age);
                Assert.That(Vector3.Distance(rear.position, hand), Is.LessThan(.01f), "hand " + age);
            }
            Present(hit + 4, plan);
            Vector3 release = _sword.TransformPoint(tip);
            Present(hit + 5, plan);
            Vector3 follow = _sword.TransformPoint(tip);
            Assert.That(Vector3.Distance(follow, contact), Is.GreaterThan(.25f));
            Assert.That(Vector3.Distance(release, contact), Is.LessThan(Vector3.Distance(follow, release)));
            Present(plan.EndTick);
            Assert.That(_animator.transform.position.x, Is.EqualTo(0).Within(.001f));
        }

        [Test]
        public void QuickSlashUsesItsOwnContactInsteadOfHeavySwing()
        {
            var plan = new ActionPlanSnapshot(1, _unit.UnitId, "action.quick_slash.small_values.test",
                State: (int)ActionPlanState.Running, StartTick: 10, ImpactTick: 40, EndTick: 60);
            Present(40, plan);
            Assert.That(Vector3.Distance(Local(_sword), new Vector3(.66f, 1.08f, 1.05f)), Is.LessThan(.025f));
            Present(40, plan with { ActionSpecId = "action.heavy_smash.small_values.test" });
            Assert.That(Vector3.Distance(Local(_sword), new Vector3(.888f, 1.025f, .808f)), Is.LessThan(.02f));
        }

        [Test]
        public void DodgeOnlyRollsAfterCommitAndKeepsTheDestinationAnchor()
        {
            var dodge = new DodgeResolvedEvent(10, 1, 1, new ActionPlanId(3), _view.UnitId, new GridPoint(0, 0),
                new GridPoint(2, 0), false, "blocked", false, null, null, null, null);
            _view.Consume(dodge);
            Present(25);
            Assert.That(Local(_head).y, Is.GreaterThan(2));
            _view.Consume(dodge with { Tick = 30, Sequence = 2, DestinationCommitted = true, FailureCode = "" });
            _unit = _unit with { X = 2, State = (int)UnitState.Dodging };
            Present(30);
            Assert.That(_view.transform.position.x, Is.EqualTo(1).Within(.001f));
            Assert.That(_animator.transform.position.x, Is.EqualTo(0).Within(.001f));
            Present(45);
            Assert.That(Local(_head).y, Is.LessThan(1));
            Assert.That(_animator.transform.position.x, Is.EqualTo(.5f).Within(.001f));
            Assert.That(_view.transform.position.x, Is.EqualTo(1).Within(.001f));
            Present(60);
            Assert.That(_animator.transform.position.x, Is.EqualTo(1).Within(.001f));
            Assert.That(Local(_head).y, Is.GreaterThan(2));
        }

        [TestCase(UnitState.Guarding)]
        [TestCase(UnitState.Blocking)]
        public void DefenseHoldsSwordAndOnlyEffectiveBlockRecoils(UnitState state)
        {
            _unit = _unit with { State = (int)state, StateStartTick = 10, StateEndTick = 70 };
            var block = new BlockResolvedEvent(12, 1, 1, new ActionPlanId(3), _view.UnitId, new ActionPlanId(4),
                new UnitId(2), BlockContactOutcome.BlockIneffective, false, 0, 0, 0, 0, null);
            _view.Consume(block);
            Present(17);
            Assert.That(Local(_sword).z, Is.GreaterThan(1));
            var ready = Local(_sword);
            // Cover the thrust line across the torso, rather than holding the sword above it.
            var tip = BladeTip();
            Assert.That(tip.x, Is.LessThan(-.1f));
            var crossing = Vector3.Lerp(ready, tip, Mathf.InverseLerp(ready.x, tip.x, -.1f));
            Assert.That(crossing.y, Is.EqualTo(1.36f).Within(.1f));
            var head = Local(_head);
            _view.Consume(block with { Tick = 20, Sequence = 2, Outcome = BlockContactOutcome.Blocked });
            Present(25);
            Assert.That(Local(_sword).z, Is.LessThan(ready.z - .1f));
            Assert.That(Local(_head).z, Is.LessThan(head.z - .08f));
            Present(40);
            Assert.That(Local(_sword).z, Is.GreaterThan(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DeathFallsBeforeHidingEvenAtBattleEnd(bool ended)
        {
            _view.Consume(new UnitDiedEvent(10, 1, _view.UnitId, 0));
            _unit = _unit with { IsAlive = false, HealthQ10 = 0, State = (int)UnitState.Dead };
            Present(10, ended: ended);
            Assert.That(_animator.gameObject.activeInHierarchy, Is.True);
            _view.SetPresentationPaused(true);
            _view.AdvanceVisual(1);
            if (!ended) Present(70);
            Assert.That(Local(_head).y, Is.LessThan(.6f));
            if (ended) _view.AdvanceVisual(.3f);
            else Present(82);
            Assert.That(_animator.gameObject.activeInHierarchy, Is.False);
        }

        [TestCase(6)]
        [TestCase(90)]
        public void ContactMatchesSwordFrameAtImpactAndUnbindRestoresController(int windup)
        {
            long impact = 10 + windup;
            var attack = new ActionPlanSnapshot(1, _unit.UnitId, State: (int)ActionPlanState.Running,
                StartTick: 10, ImpactTick: impact, EndTick: impact + 30, Facing: 3, ResolvedWindupTicks: windup);
            Present(impact - 2, attack);
            var before = Local(_sword);
            Present(impact, attack);
            Assert.That(Vector3.Distance(Local(_sword), new Vector3(.888f, 1.025f, .808f)), Is.LessThan(.02f));
            Assert.That(Vector3.Distance(before, Local(_sword)), Is.GreaterThan(.35f));
            Assert.That(Vector3.Angle(Vector3.forward, _animator.transform.forward), Is.LessThan(.1f));
            Assert.That(_view.transform.rotation, Is.EqualTo(Quaternion.identity));
            Present(impact + 1, attack with { State = (int)ActionPlanState.Terminated });
            Assert.That(Vector3.Angle(Vector3.right, _animator.transform.forward), Is.LessThan(.1f));
            _view.Unbind();
            Assert.That(_animator.runtimeAnimatorController.name, Is.EqualTo("WarriorTest"));
        }

        [Test]
        public void RunTracksDistanceAcrossStepsAndFreezesWhenPaused()
        {
            var move = new ActionPlanSnapshot(2, _unit.UnitId, State: (int)ActionPlanState.Running,
                StartTick: 10, EndTick: 40, MoveDurationTicks: 20);
            Present(15, move, new MovementSegmentSnapshot(2, 0, 0, 0, 2, 0, 20, 10));
            var first = Local(_foot);
            Present(25, move, new MovementSegmentSnapshot(2, 1, 2, 0, 4, 0, 30, 20));
            Assert.That(Vector3.Distance(first, Local(_foot)), Is.GreaterThan(.3f));
            var stopped = _foot.position;
            _view.SetPresentationPaused(true);
            _view.AdvanceVisual(1);
            Assert.That(_foot.position, Is.EqualTo(stopped));
            _view.SetPresentationPaused(false);
            _view.AdvanceVisual(1);
            Assert.That(_foot.position, Is.Not.EqualTo(stopped));
        }

        [Test]
        public void OnlyPositiveDamageReactsAndBodyScaleStaysConstant()
        {
            var damage = new DamageChannelResolvedEvent(10, 1, 1, _view.UnitId, new ActionPlanId(1),
                new UnitId(2), default, GridDirection.East, 0, 0, null, 1, 0, "", null);
            var scale = _animator.transform.lossyScale;
            _view.Consume(damage);
            Present(15);
            Assert.That(Local(_head).z, Is.GreaterThan(0));
            _view.Consume(damage with { Tick = 20, Sequence = 2, AfterBlockDamageQ10 = 1 });
            Present(25);
            Assert.That(Local(_head).z, Is.LessThan(-.1f));
            Assert.That(_animator.transform.lossyScale, Is.EqualTo(scale));
            Present(20 + _profile.HitTicks);
            Assert.That(Local(_head).z, Is.GreaterThan(0));
        }
    }
}
