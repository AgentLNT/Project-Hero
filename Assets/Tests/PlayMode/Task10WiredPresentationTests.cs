using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using ProjectHero.Authoring;
using ProjectHero.Core.Compatibility.Authoring;
using ProjectHero.Logic.Combat;
using ProjectHero.Core.Compatibility.Runtime;
using ProjectHero.Logic.Actions;
using ProjectHero.UnityView;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.TestTools;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Snapshots;
using ProjectHero.Logic.Replay;
using ProjectHero.Logic.Simulation;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Definitions;
using System.IO;

namespace ProjectHero.Tests.PlayMode
{
    public sealed class Task10WiredPresentationTests : ProductionRuntimeTestBase
    {
        protected override bool UseTwoFighterFixture => true;
        protected override bool UseLegacyComparisonScene => false;
        private static object Field(object value, string name)
            => value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(value);
        private static void Click(object button)
            => ((UnityEvent)button.GetType().GetProperty("onClick").GetValue(button)).Invoke();

        private static void AppendAuthoredUnits(MonoBehaviour source, BattleUnitSceneSlot[] placements)
        {
            var field = source.GetType().GetField("_authoredUnits", BindingFlags.Instance | BindingFlags.NonPublic);
            var existing = (BattleUnitSceneSlot[])field.GetValue(source);
            field.SetValue(source, existing.Concat(placements).ToArray());
        }

        [UnityTest] public IEnumerator FixedWindowHudRemovesEndTurnAndShowsOutOfRangeRejection()
        {
            yield return LoadMainScene();
            Bootstrap.StopBattle("window-hud-prepare"); Bootstrap.ReleaseBattle();
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            var presentation = UnityEngine.Object.FindFirstObjectByType<BattlePresentationView>();
            var model = presentation.Model; var hero = model.Decision.ControlledUnitIds.Single();
            Assert.That(presentation.GetComponentsInChildren<Transform>(true).Any(t => t.name == "End turn"), Is.False);
            Assert.That(model.Window.DurationTicks, Is.EqualTo(180));
            var guard = model.Decision.ActionSetOf(hero).First(id => model.Decision.FindAction(id).Type == ActionType.Guard);
            Assert.That(model.SetDraft(new[] { new AddOrdinaryPlanOperation(1, hero, guard, model.Window.EndTick) }).RejectionCode,
                Is.EqualTo("SCHEDULE_START_OUTSIDE_SOURCE_WINDOW"));
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            presentation.GetType().GetMethod("Render", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(presentation, null);
            var textType = Type.GetType("TMPro.TMP_Text, Unity.TextMeshPro", true);
            Assert.That((string)textType.GetProperty("text").GetValue(Field(presentation, "_status")), Does.Contain("剩余"));
            CaptureView(presentation, "12C-window-rejection");
            while (model.Decision.Tick < 180) Bootstrap.DriveFrameForTests(0, 1f / 60);
            Assert.That(model.Window.OpenedAtTick, Is.EqualTo(180));
            Assert.That(model.Window.OwnerUnitId, Is.Not.EqualTo(hero.Value));
            File.WriteAllText("优化任务/执行记录/M1-regression/12C-main-window-observations.txt",
                "mode=New\nfirstWindow=[0,180)\nsecondWindowOpenedAtTick=180\nendTurnButtons=0\nstatus=remaining seconds\nrejection=SCHEDULE_START_OUTSIDE_SOURCE_WINDOW\n");
        }

        private static void CaptureView(BattlePresentationView presentation, string name)
        {
            if (UnityEngine.Rendering.GraphicsDeviceType.Null == SystemInfo.graphicsDeviceType) return;
            var camera = (Camera)Field(presentation, "_camera");
            var canvas = ((GameObject)Field(presentation, "_panel")).GetComponentInParent<Canvas>();
            var mode = canvas.renderMode; var worldCamera = canvas.worldCamera; var distance = canvas.planeDistance;
            var target = camera.targetTexture; var previous = RenderTexture.active;
            var texture = new RenderTexture(1920, 1080, 24);
            var pixels = new Texture2D(1920, 1080, TextureFormat.RGB24, false);
            try
            {
                texture.Create(); camera.targetTexture = texture;
                // Camera-space capture reproduces the overlay layout in the same viewport.
                canvas.renderMode = RenderMode.ScreenSpaceCamera; canvas.worldCamera = camera; canvas.planeDistance = camera.nearClipPlane + 1;
                presentation.GetType().GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(presentation, null);
                Canvas.ForceUpdateCanvases();
                var requestType = Type.GetType("UnityEngine.Rendering.Universal.UniversalRenderPipeline+SingleCameraRequest, Unity.RenderPipelines.Universal.Runtime", true);
                var request = Activator.CreateInstance(requestType); requestType.GetField("destination").SetValue(request, texture);
                typeof(UnityEngine.Rendering.RenderPipeline).GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Single(m => m.Name == "SubmitRenderRequest" && m.IsGenericMethodDefinition)
                    .MakeGenericMethod(requestType).Invoke(null, new[] { camera, request });
                RenderTexture.active = texture; pixels.ReadPixels(new Rect(0, 0, 1920, 1080), 0, 0); pixels.Apply();
                var path = Path.GetFullPath("优化任务/执行记录/M1-regression/" + name + ".png");
                File.WriteAllBytes(path, pixels.EncodeToPNG());
                TestContext.WriteLine("Actual URP presentation capture: " + path + " device=" + SystemInfo.graphicsDeviceName);
            }
            finally
            {
                RenderTexture.active = previous; camera.targetTexture = target;
                canvas.renderMode = mode; canvas.worldCamera = worldCamera; canvas.planeDistance = distance;
                UnityEngine.Object.Destroy(pixels); UnityEngine.Object.Destroy(texture);
            }
        }

        private static bool Contact(DecisionSnapshot decision, UnitSnapshot owner, UnitSnapshot target,
            AttackPayloadSpec attack, GridDirection facing, GridPoint origin)
        {
            var volume = decision.Definition.FindVolume(decision.Definition.FindUnit(new UnitDefinitionId(target.DefinitionId)).VolumeSpecId);
            var targetCells = volume.Directions.Single(d => (int)d.Direction == target.Facing).Triangles;
            return attack.Pattern != null && attack.Pattern.Directions.Single(d => d.Direction == facing).Triangles
                .Any(a => targetCells.Any(b => origin.X + a.X == target.X + b.X && origin.Y + a.Y == target.Y + b.Y && a.T == b.T));
        }
        private static bool DraftCombatAction(BattlePresentationModel model)
        {
            var decision = model.Decision; var hero = decision.ControlledUnitIds.Single();
            var owner = decision.VisibleUnits.Single(u => u.UnitId == hero.Value);
            var origin = new GridPoint(owner.X, owner.Y);
            var attacks = decision.ActionSetOf(hero).Select(decision.FindAction).Where(s => s.Type == ActionType.Attack).ToArray();
            foreach (var spec in attacks)
                foreach (var target in model.Targets(hero, spec.ActionSpecId))
                    for (int f = 0; f < 12; f++)
                    {
                        var facing = (GridDirection)f;
                        if (!Contact(decision, owner, target, (AttackPayloadSpec)spec.Payload, facing, origin)) continue;
                        var result = model.SetDraft(new ScheduleEditOperation[] { new AddOrdinaryPlanOperation(1, hero, spec.ActionSpecId,
                            PrimaryTargetUnitId: new UnitId(target.UnitId), Facing: facing) });
                        if (result?.Succeeded == true) return true;
                    }
            var destinations = new System.Collections.Generic.HashSet<GridPoint>();
            foreach (var spec in attacks)
                foreach (var target in model.Targets(hero, spec.ActionSpecId))
                {
                    var attack = (AttackPayloadSpec)spec.Payload;
                    if (attack.Pattern == null) continue;
                    var volume = decision.Definition.FindVolume(decision.Definition.FindUnit(new UnitDefinitionId(target.DefinitionId)).VolumeSpecId);
                    foreach (var a in attack.Pattern.Directions.SelectMany(d => d.Triangles))
                        foreach (var b in volume.Directions.Single(d => (int)d.Direction == target.Facing).Triangles)
                            if (a.T == b.T && ((target.X + b.X - a.X + target.Y + b.Y - a.Y) & 1) == 0)
                                destinations.Add(new GridPoint(target.X + b.X - a.X, target.Y + b.Y - a.Y));
                }
            foreach (var spec in decision.ActionSetOf(hero).Select(decision.FindAction).Where(s => s.Type == ActionType.Move))
                foreach (var destination in destinations.OrderBy(p => Math.Abs(p.X - owner.X) + Math.Abs(p.Y - owner.Y)).ThenBy(p => p.X).ThenBy(p => p.Y))
                {
                    var result = model.SetDraft(new ScheduleEditOperation[] { new AddOrdinaryPlanOperation(1, hero, spec.ActionSpecId, Destination: destination) });
                    if (result?.Succeeded == true) return true;
                }
            model.CancelDraft(); return false;
        }

        private IEnumerator CompleteColdLegacyBattle()
        {
            yield return LoadLegacyComparisonScene();
            var Bootstrap = UnityEngine.Object.FindFirstObjectByType<MigrationBattleHost>();
            Assert.That(Bootstrap.BattleMode, Is.EqualTo(BattleRuntimeMode.Legacy));
            Assert.That(Bootstrap.NewDriver.SimulationCreated, Is.False);
            var units = FindLegacyUnits();
            var hero = units.Hero; var enemy = units.Enemy;
            var unitType = hero.GetType();
            var timeline = FindProductionComponent("ProjectHero.Core.Timeline.BattleTimeline");
            var manager = FindProductionComponent("ProjectHero.Core.Gameplay.BattleManager");
            var grid = FindProductionComponent("ProjectHero.Core.Grid.GridManager");
            var scheduler = ResolveProductionType("ProjectHero.Core.Actions.ActionScheduler");
            var pathfinderType = ResolveProductionType("ProjectHero.Core.Pathfinding.Pathfinder");
            var pointType = unitType.GetProperty("GridPosition").PropertyType;
            var initialHero = unitType.GetProperty("GridPosition").GetValue(hero);
            Assert.That((int)pointType.GetField("X").GetValue(initialHero), Is.EqualTo(-5));
            Assert.That((int)pointType.GetField("Y").GetValue(initialHero), Is.EqualTo(-5));
            Assert.That((float)unitType.GetField("CurrentHealth").GetValue(hero), Is.EqualTo(200f));
            Assert.That((float)unitType.GetField("CurrentHealth").GetValue(enemy), Is.EqualTo(200f));
            var directionType = unitType.GetField("FacingDirection").FieldType;
            var library = unitType.GetField("ActionLibrary").GetValue(hero);
            var entries = (IEnumerable)library.GetType().GetField("Actions").GetValue(library);
            var actions = entries.Cast<object>().Select(e => e.GetType().GetField("Data").GetValue(e))
                .Where(a => a != null && a.GetType().GetField("Type").GetValue(a).ToString() == "Attack"
                    && a.GetType().GetField("Pattern").GetValue(a) != null).ToArray();
            Assert.That(actions, Is.Not.Empty);
            int ReadInt(object value, string name) => (int)value.GetType().GetField(name).GetValue(value);
            int attacks = 0, moves = 0;
            for (int frame = 0; frame < 12000 && !(bool)manager.GetType().GetProperty("BattleEnded").GetValue(manager); frame++)
            {
                if ((bool)unitType.GetProperty("CanAct").GetValue(hero))
                {
                    var origin = unitType.GetProperty("GridPosition").GetValue(hero);
                    var targets = ((IEnumerable)unitType.GetMethod("GetOccupiedTriangles").Invoke(enemy, null)).Cast<object>().ToArray();
                    bool scheduled = false;
                    var destinations = new System.Collections.Generic.Dictionary<(int, int), object>();
                    foreach (var action in actions)
                    {
                        var pattern = action.GetType().GetField("Pattern").GetValue(action);
                        var affected = pattern.GetType().GetMethod("GetAffectedTriangles");
                        for (int f = 0; f < 12 && !scheduled; f++)
                        {
                            var facing = Enum.ToObject(directionType, f);
                            var cells = ((IEnumerable)affected.Invoke(pattern, new[] { origin, facing })).Cast<object>().ToArray();
                            if (cells.Any(a => targets.Any(b => a.Equals(b))))
                            {
                                scheduler.GetMethod("ScheduleAttack").Invoke(null, new[] { timeline, hero, action, (object)0f, facing, 0L });
                                attacks++; scheduled = true; break;
                            }
                            var zero = Activator.CreateInstance(pointType, 0, 0);
                            var relative = ((IEnumerable)affected.Invoke(pattern, new[] { zero, facing })).Cast<object>();
                            foreach (var a in relative)
                                foreach (var b in targets)
                                    if (ReadInt(a, "T") == ReadInt(b, "T"))
                                    {
                                        int x = ReadInt(b, "X") - ReadInt(a, "X"), y = ReadInt(b, "Y") - ReadInt(a, "Y");
                                        if (((x + y) & 1) == 0) destinations[(x, y)] = Activator.CreateInstance(pointType, x, y);
                                    }
                        }
                        if (scheduled) break;
                    }
                    if (!scheduled)
                    {
                        var obstacles = grid.GetType().GetMethod("GetGlobalObstacles").Invoke(grid, new[] { hero });
                        var volume = unitType.GetField("UnitVolumeDefinition").GetValue(hero);
                        foreach (var destination in destinations.OrderBy(d => Math.Abs(d.Key.Item1 - ReadInt(origin, "X")) + Math.Abs(d.Key.Item2 - ReadInt(origin, "Y")))
                            .ThenBy(d => d.Key.Item1).ThenBy(d => d.Key.Item2))
                        {
                            var pathfinder = Activator.CreateInstance(pathfinderType);
                            var path = pathfinderType.GetMethod("FindPath").Invoke(pathfinder, new[] { origin, destination.Value, volume, obstacles }) as IList;
                            if (path == null || path.Count < 2) continue;
                            scheduler.GetMethod("ScheduleMoveTo").Invoke(null, new[] { timeline, hero, destination.Value, (object)0f, 0L });
                            moves++; break;
                        }
                    }
                }
                Bootstrap.DriveFrameForTests(1f / 60, 1f / 60);
                if (frame % 12 == 0) yield return null;
            }
            yield return null;
            Assert.That((bool)manager.GetType().GetProperty("BattleEnded").GetValue(manager), Is.True,
                "Cold Legacy battle must really finish; attacks=" + attacks + " moves=" + moves);
            Assert.That(LegacyTimelineAdvanceTimeCalls(), Is.GreaterThan(0));
            Assert.That(Bootstrap.NewDriver.SimulationCreated, Is.False);
            TestContext.WriteLine("Cold Legacy rehearsal completed through its own scheduler; attacks=" + attacks + " moves=" + moves
                + " result=" + manager.GetType().GetProperty("EndMessage").GetValue(manager));
            Bootstrap.StopBattle("cold-legacy-completed"); Bootstrap.ReleaseBattle();
            Time.timeScale = 1;
        }

        // Four cold New scenes, a real Legacy rehearsal and 100 complete file replays.
        // This is a bounded integration check, not the separately deferred performance gate.
        [UnityTest, Timeout(360000)] public IEnumerator MainSceneNewCompletesThreeColdBattlesWithPlayerCommandsAndOneEndFeedback()
        {
            BattleRuntimeBootstrap previous = null;
            ulong? initialHash = null;
            for (int run = 0; run < 4; run++)
            {
                if (run == 3) yield return CompleteColdLegacyBattle();
                yield return LoadMainScene();
                Assert.That(ReferenceEquals(previous, Bootstrap), Is.False, "Each scene reload creates a fresh Bootstrap.");
                previous = Bootstrap;
                Bootstrap.StopBattle("complete-smoke-prepare"); Bootstrap.ReleaseBattle();
                long legacyBefore = LegacyTimelineAdvanceTimeCalls();
                Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
                Assert.That(Bootstrap.NewDriver.TicksAdvanced, Is.Zero);
                // The pre-Step canonical snapshot is labelled Tick 0; the driver has advanced zero Ticks.
                Assert.That(Bootstrap.NewDriver.CurrentSnapshot.Tick, Is.EqualTo(0));
                Assert.That(Bootstrap.NewDriver.CurrentSnapshot.Plans, Is.Empty);
                if (initialHash == null) initialHash = Bootstrap.NewDriver.ReplayHeader.InitialStateHash;
                Assert.That(Bootstrap.NewDriver.ReplayHeader.InitialStateHash, Is.EqualTo(initialHash.Value), "Cold mode changes never transfer the preceding world's state.");
                var presentation = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                    .SelectMany(root => root.GetComponentsInChildren<BattlePresentationView>(true)).Single();
                var feedback = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                    .SelectMany(root => root.GetComponentsInChildren<BattleFeedbackPlayer>(true)).Single();
                var model = presentation.Model;
                long lastClose = 0;
                for (int frame = 0; frame < 12000 && !model.Decision.BattleEnd.IsEnded; frame++)
                {
                    var own = model.Decision.ControlledUnitIds.Single();
                    if (model.Window?.OwnerUnitId == own.Value && model.Window.WindowId != lastClose)
                    {
                        bool hasPlan = model.Decision.OwnPlans.Any(p => p.OwnerUnitId == own.Value);
                        if (!hasPlan && DraftCombatAction(model)) Assert.That(model.ConfirmDraft(), Is.Null);
                        else { lastClose = model.Window.WindowId; Assert.That(WaitForWindowExpiry(model), Is.Null); }
                    }
                    Bootstrap.DriveFrameForTests(0, 1f / 60);
                    if (run == 0 && frame == 0) CaptureView(presentation, "12C-main-new-start");
                    if (frame % 120 == 0) yield return null;
                }
                Assert.That(model.Decision.BattleEnd.IsEnded, Is.True,
                    "run=" + run + " tick=" + model.Decision.Tick + " window=" + model.Window + " units="
                    + string.Join(";", model.Decision.VisibleUnits) + " rejection=" + model.LastRejection);
                Assert.That(model.SubmittedCommands, Is.GreaterThan(0));
                Assert.That(feedback.EndFeedbackCount, Is.EqualTo(1));
                if (run == 0) CaptureView(presentation, "12C-main-new-ended");
                var finalHash = Bootstrap.NewDriver.CurrentSnapshot.ComputeHash();
                for (int i = 0; i < 20; i++) Bootstrap.DriveFrameForTests(0, 1f / 60);
                Assert.That(Bootstrap.NewDriver.CurrentSnapshot.ComputeHash(), Is.EqualTo(finalHash));
                Assert.That(feedback.EndFeedbackCount, Is.EqualTo(1));
                Assert.That(LegacyTimelineAdvanceTimeCalls(), Is.EqualTo(legacyBefore));
                TestContext.WriteLine("MainScene New cold run=" + run + " endedTick=" + model.Decision.BattleEnd.EndedAtTick
                    + " result=" + model.Decision.BattleEnd.ResultCode + " playerSubmissions=" + model.SubmittedCommands
                    + " oldAdvanceDelta=" + (LegacyTimelineAdvanceTimeCalls() - legacyBefore) + " endFeedback=" + feedback.EndFeedbackCount);
                if (run == 0)
                {
                    var definition = model.Decision.Definition;
                    using (var file = new MemoryStream())
                    {
                        var recorded = Bootstrap.NewDriver.RecordedReplay;
                        Assert.That(recorded.Records.Count, Is.GreaterThan(100));
                        ReplayFile.Save(file, recorded); file.Position = 0;
                        var loaded = ReplayFile.Load(file, definition);
                        using (var player = new ReplayPlayer(definition, h => ProductionBattleComposition.Create(definition, h.EncounterId, h.RuntimeInputs)))
                        {
                            player.Load(loaded);
                            for (int replay = 0; replay < 100; replay++)
                            {
                                if (replay > 0) player.Restart();
                                player.Play();
                                while (!player.IsComplete && player.Deviation == null) player.AdvanceOneTick();
                                Assert.That(player.Deviation, Is.Null, "Production main file replay=" + replay);
                                Assert.That(player.IsComplete, Is.True);
                                Assert.That(player.CurrentSnapshot.ComputeHash(), Is.EqualTo(finalHash));
                            }
                        }
                        TestContext.WriteLine("MainScene complete file replay: 100 restarts from Tick 0; records=" + recorded.Records.Count + " bytes=" + file.Length);
                    }
                }
                Bootstrap.ReleaseBattle();
                // Loading Single destroys the previous scene and all its runtime objects before the next run.
            }
        }
        [UnityTest] public IEnumerator MainSceneNewPresentationBindsRealPlayerInputAndConfirmsOnlyOnce()
        {
            yield return LoadMainScene();
            Bootstrap.StopBattle("wired-input-prepare"); Bootstrap.ReleaseBattle();
            long legacyBefore = LegacyTimelineAdvanceTimeCalls();
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
            var presentation = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<BattlePresentationView>(true)).Single();
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            var model = presentation.Model;
            CaptureView(presentation, "12C-main-new-start");
            var hero = model.Decision.ControlledUnitIds.Single();
            Assert.That(presentation.Registry.TryGetView(hero.Value, out var view), Is.True);
            Assert.That(view.UnitId, Is.EqualTo(hero));
            var legacyHudRoots = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<Transform>(true)).Where(t => t.name.StartsWith("HUD_", StringComparison.Ordinal))
                .Select(t => t.gameObject).ToArray();
            Assert.That(legacyHudRoots.Length, Is.Zero, "Production must no longer create Legacy stamina/focus HUDs.");
            var buttonType = Type.GetType("UnityEngine.UI.Button, UnityEngine.UI", true);
            var attempts = new System.Collections.Generic.List<string>();
            foreach (var attack in model.Decision.ActionSetOf(hero).Where(id => model.Decision.FindAction(id).Type == ActionType.Attack
                && model.Targets(hero, id).Count > 0))
            {
                presentation.SelectAction(attack);
                var targets = (IList)Field(presentation, "_targetButtons");
                Assert.That(targets.Count, Is.Zero, "Attack selection uses the battlefield, not target text buttons.");
                var target = model.Targets(hero, attack)[0];
                Assert.That(presentation.SelectAttackCell(new GridPoint(target.X, target.Y)), Is.True);
                attempts.Add(attack.Value + ":" + (presentation.CandidatePreview.RejectionCode ?? "available"));
                if (presentation.CandidatePreview.Succeeded) break;
                Assert.That(presentation.CandidatePreview.RejectionCode, Is.EqualTo("SCHEDULE_START_OUTSIDE_SOURCE_WINDOW"));
            }
            Click(Field(presentation.GetComponent<M1HudView>(), "_add"));
            Assert.That(model.Preview?.Succeeded, Is.True, "The real 180 Tick window needs an affordable Attack: " + string.Join(",", attempts));
            Assert.That(model.SubmittedCommands, Is.Zero, "Target selection only creates a local draft.");
            Click(Field(presentation, "_confirm")); Click(Field(presentation, "_confirm"));
            Assert.That(model.SubmittedCommands, Is.EqualTo(1), "A repeated confirm cannot resubmit the consumed draft.");
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            Assert.That(model.Timeline.Any(p => p.OwnerUnitId == hero.Value && p.State == (int)ActionPlanState.Running), Is.True);
            Assert.That(LegacyTimelineAdvanceTimeCalls(), Is.EqualTo(legacyBefore));
            Bootstrap.StopBattle("wired-input-complete"); Bootstrap.ReleaseBattle();
            Assert.That(view.UnitId.IsValid, Is.False, "Release clears the preceding world's visual identity.");
            Assert.That(legacyHudRoots.All(go => go.activeSelf), Is.True, "Legacy visibility is restored on release.");
            yield return null;
        }

        [UnityTest] public IEnumerator UnitSkillSetReachesTheProductionHudWithTheSelectedVolume()
        {
            yield return LoadMainScene();
            Bootstrap.StopBattle("skill-set-prepare"); Bootstrap.ReleaseBattle();
            var original = (MonoBehaviour)Field(Bootstrap, "_simulationSourceSlot");
            var source = (MonoBehaviour)NewGameObject("SkillSetScenario").AddComponent(original.GetType());
            UnityEditor.EditorUtility.CopySerialized(original, source);
            var profile = ScriptableObject.CreateInstance<BattleUnitProfile>();
            try
            {
                profile.DefinitionId = "unit.test.hud_skill_set";
                profile.Kind = UnitKind.Combatant;
                profile.Control = UnitControl.PlayerOnly;
                profile.HitPoints = 50;
                profile.ImpactResistance = 20;
                profile.SkillSet = Resources.Load<BattleSkillSetProfile>("ActionLibrary/StarterBattleSkillSet");
                profile.CustomVolume = Resources.Load<ProjectHero.Core.Grid.UnitVolume>("Unit Volume/Radius_2");
                profile.VisualPrefab = NewGameObject("SkillSetTestBody");
                Assert.That(profile.SkillSet, Is.Not.Null);
                Assert.That(profile.CustomVolume, Is.Not.Null);
                var placements = new[]
                {
                    new BattleUnitSceneSlot { SlotId = "fighter.skill_set", Profile = profile,
                        Position = new Vector2Int(-10, 0), Controller = BattleUnitController.Player }
                };
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                AppendAuthoredUnits(source, placements);
                Bootstrap.GetType().GetField("_simulationSourceSlot", fields).SetValue(Bootstrap, source);
                Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
                Bootstrap.DriveFrameForTests(0, 1f / 60);
                var hud = UnityEngine.Object.FindAnyObjectByType<BattlePresentationView>();
                var decision = hud.Model.Decision;
                var fighter = decision.VisibleUnits.Single(unit => unit.DefinitionId == profile.DefinitionId);
                var unitId = new UnitId(fighter.UnitId);
                Assert.That(decision.ControlledUnitIds, Does.Contain(unitId));
                var thrustId = new ActionSpecId("action.spear_thrust.radius_2");
                Assert.That(decision.ActionSetOf(unitId), Does.Contain(thrustId));
                Assert.That(decision.ActionSetOf(unitId).Contains(new ActionSpecId("action.spear_thrust.radius_1")), Is.False);
                Assert.That(((AttackPayloadSpec)decision.FindAction(thrustId).Payload).Pattern.AttackPatternId.Value,
                    Is.EqualTo("pattern.thrust.radius_2"));
            }
            finally
            {
                Bootstrap.StopBattle("skill-set-complete"); Bootstrap.ReleaseBattle();
                UnityEngine.Object.DestroyImmediate(profile);
            }
        }

        [UnityTest] public IEnumerator EnvironmentPrefabsFitTheirFootprintsAndFollowSnapshots()
        {
            yield return LoadMainScene();
            Bootstrap.StopBattle("environment-model-prepare"); Bootstrap.ReleaseBattle();
            var original = (MonoBehaviour)Field(Bootstrap, "_simulationSourceSlot");
            var source = (MonoBehaviour)NewGameObject("EnvironmentModelScenario").AddComponent(original.GetType());
            UnityEditor.EditorUtility.CopySerialized(original, source);
            var placements = new[]
            {
                Placement("StoneWall", "model.wall", -10, 0),
                Placement("WoodenCrate", "model.crate", 10, 0),
                Placement("NarrowStoneWall", "model.narrow", 0, 8),
                Placement("SmallWoodenCrate", "model.small.upper", 0, -8),
                Placement("SmallWoodenCrate", "model.small.lower", 0, -8, GridDirection.EastNorth)
            };
            BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            AppendAuthoredUnits(source, placements);
            Bootstrap.GetType().GetField("_simulationSourceSlot", fields).SetValue(Bootstrap, source);
            var seed = ((IBattleSimulationSource)source).BuildSeed();
            Assert.That(seed, Is.Not.Null, ((IBattleSimulationSource)source).LastConfigurationError);
            Assert.That(seed.UnitVisuals.Count, Is.EqualTo(4));
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
            var presentation = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<BattlePresentationView>(true)).Single();
            var grid = (GridView)Field(presentation, "_grid");
            var props = Bootstrap.NewDriver.CurrentSnapshot.Units.Where(unit => !unit.Traits.IsCombatant).ToArray();
            Assert.That(props.Length, Is.EqualTo(placements.Length));
            foreach (var unit in props)
            {
                Assert.That(presentation.Registry.TryGetView(unit.UnitId, out var view), Is.True);
                var model = view.GetComponentInChildren<FootprintModelView>();
                Assert.That(model, Is.Not.Null);
                var filter = model.GetComponent<MeshFilter>();
                var renderer = model.GetComponent<MeshRenderer>();
                Assert.That(renderer.sharedMaterials.Length, Is.EqualTo(3));
                Assert.That(renderer.sharedMaterials.All(material => material != null), Is.True);
                Assert.That(model.GetComponentsInChildren<Collider>().Length, Is.Zero);
                var definition = seed.Definition.FindUnit(new UnitDefinitionId(unit.DefinitionId));
                var volume = seed.Definition.FindVolume(definition.VolumeSpecId);
                var anchor = new GridPoint(unit.X, unit.Y);
                for (int direction = 0; direction < GridDirectionInfo.DirectionCount; direction++)
                {
                    view.ApplySnapshot(unit with { Facing = direction });
                    var mesh = filter.sharedMesh;
                    Assert.That(mesh.bounds.size.y, Is.GreaterThan(0));
                    var triangles = VolumeFootprint.ResolveTriangles(volume.Directions, anchor, (GridDirection)direction);
                    foreach (var vertex in mesh.vertices)
                    {
                        Vector3 position = model.transform.TransformPoint(vertex);
                        Vector3 up = grid.transform.up;
                        Assert.That(grid.TryPickTriangle(new Ray(position + up, -up), out var picked), Is.True);
                        Assert.That(triangles.Contains(picked), Is.True, $"{unit.DefinitionId} facing {direction}: {picked}");
                    }
                }
                view.ApplySnapshot(unit);
                var destination = new GridPoint(unit.X + 2, unit.Y);
                view.Consume(new ForcedDisplacementResolvedEvent(1, 1, new UnitId(unit.UnitId), anchor, destination,
                    GridDirection.East, 1, 1, 40000, 1, ForcedDisplacementStopReason.Completed, Array.Empty<ActionPlanId>()));
                view.ApplySnapshot(unit with { X = destination.X });
                view.AdvanceVisual(1);
                Assert.That(Vector3.Distance(view.transform.position, grid.GridToWorld(destination)), Is.LessThan(.001f));
                view.ApplySnapshot(unit with { X = destination.X, HealthQ10 = 0, IsAlive = false });
                Assert.That(model.gameObject.activeSelf, Is.False);
            }
            Bootstrap.StopBattle("environment-model-complete"); Bootstrap.ReleaseBattle();
            Assert.That(props.Any(unit => presentation.Registry.TryGetView(unit.UnitId, out _)), Is.False);
            yield return null;

            BattleUnitSceneSlot Placement(string asset, string slot, int x, int y, GridDirection facing = GridDirection.East)
            {
                var profile = Resources.Load<BattleUnitProfile>("BattleUnits/" + asset);
                Assert.That(profile?.VisualPrefab, Is.Not.Null, asset);
                return new BattleUnitSceneSlot
                {
                    SlotId = slot, Profile = profile, Position = new Vector2Int(x, y), Facing = facing
                };
            }
        }

        [UnityTest] public IEnumerator AttackPickingDistinguishesCratesWithTheSameAnchor()
        {
            yield return LoadMainScene();
            Bootstrap.StopBattle("triangle-picking-prepare"); Bootstrap.ReleaseBattle();
            var original = ((IBattleSimulationSource)Field(Bootstrap, "_simulationSourceSlot")).BuildSeed();
            var upper = new TrianglePoint(1, 0, 1);
            var lower = new TrianglePoint(1, 0, -1);
            var volume = new VolumeSpec(new VolumeSpecId("volume.triangle_picking"),
                DirectionalGeometry.ExpandFromBases(new[] { upper }, new[] { lower }));
            var crate = new UnitDefinition(new UnitDefinitionId("unit.triangle_picking.crate"), 1, 1, 20, 20, null,
                12, default, volume.VolumeSpecId)
            {
                Traits = new UnitTraits(UnitKind.Object, UnitControl.Passive),
                ScalarControlResistanceUnits = 4000
            };
            var anchor = new GridPoint(0, -8);
            var placements = new[]
            {
                new BattleUnitPlacement(new EncounterSlotId("crate.upper"), crate, anchor, GridDirection.East, volume: volume),
                new BattleUnitPlacement(new EncounterSlotId("crate.lower"), crate, anchor, GridDirection.EastNorth, volume: volume)
            };
            var authored = BattleDefinitionBuilder.WithAuthoredUnits(original.Definition, original.EncounterId, placements);
            Assert.That(authored.Succeeded, Is.True, string.Join(", ", authored.ErrorKeys()));
            var source = NewGameObject("TrianglePickingScenario").AddComponent<Task11SceneScenarioSource>();
            source.Seed = new BattleSimulationSeed(authored.Definition, original.EncounterId, original.RuntimeInputs,
                "Triangle picking test", sceneUnitViews: original.SceneUnitViews);
            Bootstrap.GetType().GetField("_simulationSourceSlot", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(Bootstrap, source);
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            var presentation = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<BattlePresentationView>(true)).Single();
            var decision = presentation.Model.Decision;
            var actor = decision.ControlledUnitIds.Single();
            presentation.SelectAction(decision.ActionSetOf(actor).First(id => decision.FindAction(id).Type == ActionType.Attack));
            foreach (var crateSnapshot in decision.VisibleUnits.Where(unit => unit.Traits.Kind == UnitKind.Object))
            {
                var triangle = VolumeFootprint.ResolveTriangles(volume.Directions, anchor, (GridDirection)crateSnapshot.Facing).Single();
                Assert.That(presentation.SelectAttackTriangle(triangle), Is.True);
                Assert.That(Field(presentation, "_target"), Is.EqualTo(new UnitId(crateSnapshot.UnitId)));
            }
            Bootstrap.StopBattle("triangle-picking-complete"); Bootstrap.ReleaseBattle();
        }

        [UnityTest] public IEnumerator MainSceneTimelineDragDeleteAndRevisionRebaseUseRealPlayerPort()
        {
            yield return LoadMainScene();
            Bootstrap.StopBattle("timeline-prepare"); Bootstrap.ReleaseBattle();
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            var presentation = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<BattlePresentationView>(true)).Single();
            var model = presentation.Model; var hero = model.Decision.ControlledUnitIds.Single();
            var guard = model.Decision.ActionSetOf(hero).Single(id => model.Decision.FindAction(id).Type == ActionType.Guard);
            var move = model.Decision.ActionSetOf(hero).Single(id => model.Decision.FindAction(id).Type == ActionType.Move);
            var owner = model.Decision.VisibleUnits.Single(u => u.UnitId == hero.Value);
            GridPoint? destination = null;
            for (int x = -2; x <= 2 && destination == null; x++)
                for (int y = -2; y <= 2 && destination == null; y++)
                {
                    if (x == 0 && y == 0 || ((x + y) & 1) != 0) continue;
                    var candidate = new GridPoint(owner.X + x, owner.Y + y);
                    if (model.SetDraft(new ScheduleEditOperation[] {
                        new AddOrdinaryPlanOperation(1, hero, guard, 10),
                        new AddOrdinaryPlanOperation(2, hero, move, 70, Destination: candidate) }).Succeeded)
                        destination = candidate;
                }
            Assert.That(destination.HasValue, Is.True, "The real footprint needs a valid affordable future Move.");
            Assert.That(model.SubmittedCommands, Is.Zero);
            Click(Field(presentation, "_confirm")); Bootstrap.DriveFrameForTests(0, 1f / 60);
            var plans = model.Decision.OwnPlans.OrderBy(p => p.StartTick).ToArray();
            Assert.That(plans.Length, Is.EqualTo(2));
            long firstId = plans[0].ActionPlanId, secondId = plans[1].ActionPlanId;
            var row = presentation.GetComponentsInChildren<TimelinePlanView>(true).Single(r => (long)Field(r, "_id") == firstId);
            var pointer = new UnityEngine.EventSystems.PointerEventData(UnityEngine.EventSystems.EventSystem.current)
                { position = UnityEngine.RectTransformUtility.WorldToScreenPoint(null, row.transform.parent.TransformPoint(new Vector3(100, 100, 0))) };
            long revision = model.Decision.ScheduleRevision, submissions = model.SubmittedCommands;
            var original = Bootstrap.NewDriver.CurrentSnapshot;
            row.OnBeginDrag(pointer);
            for (int offset = 20; offset <= 40; offset += 2)
            {
                float dx = offset / 4f * presentation.TimelinePixelsPerSecond / model.Decision.Definition.TicksPerSecond;
                pointer.position = UnityEngine.RectTransformUtility.WorldToScreenPoint(null, row.transform.parent.TransformPoint(new Vector3(100 + dx, 100, 0))); row.OnDrag(pointer);
            }
            row.OnEndDrag(pointer);
            Assert.That(model.Preview.Succeeded, Is.True);
            Assert.That(model.SubmittedCommands, Is.EqualTo(submissions), "Every drag position remains a local preview.");
            Assert.That(Bootstrap.NewDriver.CurrentSnapshot, Is.SameAs(original));
            var preview = model.Preview.PreviewPlans.Select(p => p.Plan).ToArray();
            Assert.That(preview.Single(p => p.ActionPlanId == firstId).StartTick, Is.EqualTo(20));
            Assert.That(preview.Single(p => p.ActionPlanId == secondId).StartTick, Is.EqualTo(80), "Logic previews right ripple after the 60-Tick Guard.");
            Click(Field(presentation, "_confirm")); Click(Field(presentation, "_confirm"));
            Assert.That(model.SubmittedCommands, Is.EqualTo(submissions + 1));
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            Assert.That(model.Decision.ScheduleRevision, Is.EqualTo(revision + 1));
            Assert.That(model.Decision.OwnPlans.Single(p => p.ActionPlanId == secondId).StartTick, Is.EqualTo(80));

            pointer.button = UnityEngine.EventSystems.PointerEventData.InputButton.Right; row.OnPointerClick(pointer);
            Assert.That(model.HasDraft, Is.True); Assert.That(model.SubmittedCommands, Is.EqualTo(submissions + 1));
            Click(Field(presentation, "_confirm")); Bootstrap.DriveFrameForTests(0, 1f / 60);
            Assert.That(model.Decision.OwnPlans.Any(p => p.ActionPlanId == firstId), Is.False);
            Assert.That(model.Timeline.Single(p => p.ActionPlanId == firstId).State, Is.EqualTo((int)ActionPlanState.Terminated));
            Assert.That(model.Decision.OwnPlans.Single(p => p.ActionPlanId == secondId).StartTick, Is.EqualTo(80), "Delete never compacts left.");

            // An accepted transaction is still pending while the next local draft is made.
            Assert.That(model.SetDraft(new ScheduleEditOperation[] { new AddOrdinaryPlanOperation(3, hero, guard, 165) }).Succeeded, Is.True);
            Click(Field(presentation, "_confirm"));
            model.SetDraft(new ScheduleEditOperation[] { new MoveEditablePlanOperation(new ActionPlanId(secondId), 82) });
            submissions = model.SubmittedCommands;
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            Assert.That(model.HasDraft, Is.False, "A new committed revision discards the preceding local candidate.");
            Assert.That(model.SubmittedCommands, Is.EqualTo(submissions));
            Assert.That(model.SetDraft(new ScheduleEditOperation[] { new MoveEditablePlanOperation(new ActionPlanId(secondId), 83) }).Succeeded, Is.True);
            Assert.That(model.Preview.BaseScheduleRevision, Is.EqualTo(model.Decision.ScheduleRevision));
            TestContext.WriteLine("Real main timeline: future Guard/Move, 20 drag previews, one atomic confirmation, right ripple, delete without compaction, revision rebase.");
            Bootstrap.StopBattle("timeline-complete"); Bootstrap.ReleaseBattle(); yield return null;
        }

        [UnityTest] public IEnumerator MainSceneTimelinePreservesDraftWhenPlanStartsWithoutRevisionChange()
        {
            yield return LoadMainScene(); Bootstrap.StopBattle("lock-prepare"); Bootstrap.ReleaseBattle();
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True);
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            var presentation = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<BattlePresentationView>(true)).Single();
            var model = presentation.Model; var hero = model.Decision.ControlledUnitIds.Single();
            var guard = model.Decision.ActionSetOf(hero).Single(id => model.Decision.FindAction(id).Type == ActionType.Guard);
            model.SetDraft(new ScheduleEditOperation[] { new AddOrdinaryPlanOperation(1, hero, guard, 5) });
            Click(Field(presentation, "_confirm")); Bootstrap.DriveFrameForTests(0, 1f / 60);
            var plan = model.Decision.OwnPlans.Single(); long revision = model.Decision.ScheduleRevision;
            Assert.That(model.SetDraft(new ScheduleEditOperation[] { new MoveEditablePlanOperation(new ActionPlanId(plan.ActionPlanId), 100) }).Succeeded, Is.True);
            for (int tick = 2; tick <= 5; tick++) Bootstrap.DriveFrameForTests(0, 1f / 60);
            Assert.That(model.Decision.ScheduleRevision, Is.EqualTo(revision));
            Assert.That(model.Decision.OwnPlans.Single().State, Is.EqualTo((int)ActionPlanState.Running));
            Assert.That(model.CanEdit(plan.ActionPlanId), Is.False);
            Assert.That(model.HasDraft, Is.True, "Natural locking marks the intent stale and keeps it available to the player.");
            Assert.That(model.Drafts.State, Is.EqualTo(ScheduleDraftState.Stale));
            Assert.That(model.LastRejection, Is.EqualTo("PLAN_NOT_EDITABLE"));
            Assert.That(model.SubmittedCommands, Is.EqualTo(1));
            Bootstrap.StopBattle("lock-complete"); Bootstrap.ReleaseBattle(); yield return null;
        }

        [UnityTest] public IEnumerator MainSceneBlockButtonUsesRealThreatAndDamageEarnedAdrenaline()
        { yield return MainSceneReaction(ActionType.Block); }

        [UnityTest] public IEnumerator MainSceneDodgeSelectionIsLocalUntilConfirmAndUsesRealThreat()
        { yield return MainSceneReaction(ActionType.Dodge); }

        [UnityTest] public IEnumerator DodgeMoveInvalidationClearsPathReservationsWithoutBudgetRelease()
        { yield return MainSceneReaction(ActionType.Dodge, true); }

        [UnityTest] public IEnumerator MainCanvasPlayerAttackFundsAiReactionAndFeedbackThroughProductionPorts()
        {
            yield return LoadMainScene(); Bootstrap.StopBattle("ai-reaction-prepare"); Bootstrap.ReleaseBattle();
            var original = ((IBattleSimulationSource)Field(Bootstrap, "_simulationSourceSlot")).BuildSeed();
            var source = NewGameObject("Task11AiReactionScenario").AddComponent<Task11SceneScenarioSource>();
            source.Seed = Task11SceneScenarioSource.Configure(original, true);
            TestContext.WriteLine(source.Seed.InputSummary);
            Bootstrap.GetType().GetField("_simulationSourceSlot", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(Bootstrap, source);
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            var presentation = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<BattlePresentationView>(true)).Single();
            var model = presentation.Model; var hero = model.Decision.ControlledUnitIds.Single();
            var enemy = new UnitId(model.Decision.VisibleUnits.Single(u => u.UnitId != hero.Value).UnitId);
            var facts = new System.Collections.Generic.List<LogicEvent>();
            presentation.Registry.Feedback.FeedbackRequested += cue => facts.Add(cue.Fact);
            Assert.That(model.Decision.VisibleUnits.Single(u => u.UnitId == enemy.Value).AvailableAdrenaline, Is.Zero);
            long oldAdvance = LegacyTimelineAdvanceTimeCalls();
            for (int tick = 0; tick < 6000 && !model.Decision.BattleEnd.IsEnded
                && !facts.OfType<ReactionTriggeredEvent>().Any(e => e.DefenderUnitId == enemy.Value); tick++)
            {
                if (model.Window?.OwnerUnitId == hero.Value && !model.Decision.OwnPlans.Any())
                {
                    if (DraftCombatAction(model)) { Click(Field(presentation, "_confirm")); }
                    else Assert.That(WaitForWindowExpiry(model), Is.Null);
                }
                Bootstrap.DriveFrameForTests(0, 1f / 60);
            }
            Assert.That(facts.OfType<ReactionTriggeredEvent>().Any(e => e.DefenderUnitId == enemy.Value), Is.True,
                "AI reaction required; tick=" + model.Decision.Tick + "; submissions=" + model.SubmittedCommands
                + "; units=" + string.Join(";", model.Decision.VisibleUnits) + "; damage=" + string.Join(";", facts.OfType<DamageChannelResolvedEvent>().TakeLast(3)));
            var triggered = facts.OfType<ReactionTriggeredEvent>().Single(e => e.DefenderUnitId == enemy.Value);
            Assert.That(facts.OfType<DamageChannelResolvedEvent>().Any(e => e.TargetUnitId == enemy && e.Tick < triggered.Tick), Is.True);
            Assert.That(facts.Any(e => e is DodgeResolvedEvent || e is BlockResolvedEvent), Is.True);
            Assert.That(LegacyTimelineAdvanceTimeCalls(), Is.EqualTo(oldAdvance));
            var replay = Bootstrap.NewDriver.RecordedReplay;
            Assert.That(replay.Submissions.All(s => s.Fact.SourceKind == CommandSourceKind.Player), Is.True, "AI is rebuilt by production composition, never injected from a recording.");
            using (var file = new MemoryStream())
            {
                ReplayFile.Save(file, replay);
                File.WriteAllBytes(Path.GetFullPath("优化任务/执行记录/M1-regression/12C-11-scene-ai-reaction.heroReplay"), file.ToArray());
                file.Position = 0; var loaded = ReplayFile.Load(file, source.Seed.Definition);
                using var player = new ReplayPlayer(source.Seed.Definition,
                    h => ProductionBattleComposition.Create(source.Seed.Definition, h.EncounterId, h.RuntimeInputs)); player.Load(loaded);
                for (int run = 0; run < 100; run++)
                {
                    if (run > 0) player.Restart(); player.Play();
                    while (!player.IsComplete && player.Deviation == null) player.AdvanceOneTick();
                    Assert.That(player.Deviation, Is.Null, "AI scene replay run=" + run); Assert.That(player.IsComplete, Is.True);
                }
                TestContext.WriteLine("Actual Canvas / AI reaction fixture: damage-funded, one feedback trigger, 100 Tick-0 file restarts; ticks=" + replay.Records.Count + "; bytes=" + file.Length + "; definition=" + source.Seed.BattleDefinitionHash);
            }
            Bootstrap.StopBattle("ai-reaction-complete"); Bootstrap.ReleaseBattle(); yield return null;
        }

        private IEnumerator MainSceneReaction(ActionType kind, bool futureChain = false)
        {
            yield return LoadMainScene(); Bootstrap.StopBattle("reaction-prepare"); Bootstrap.ReleaseBattle();
            if (futureChain)
            {
                var original = ((IBattleSimulationSource)Field(Bootstrap, "_simulationSourceSlot")).BuildSeed();
                var configured = Task11SceneScenarioSource.Configure(original, false);
                var source = NewGameObject("Task11MinimumMomentumScenario").AddComponent<Task11SceneScenarioSource>();
                source.Seed = configured;
                Bootstrap.GetType().GetField("_simulationSourceSlot", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(Bootstrap, source);
                TestContext.WriteLine("Canvas combination fixture definition=" + configured.Definition.BattleDefinitionHashValue + "; uniform per-direction pattern union; forceMultiplier=0.000001; attack timing=60/30; reaction timing=1/30; move timing=1/1 so two future Moves fit R1; unchanged grid/body/180 Tick/hero; explicit fixture.");
            }
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            var presentation = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<BattlePresentationView>(true)).Single();
            var model = presentation.Model; var hero = model.Decision.ControlledUnitIds.Single();
            if (futureChain) Assert.That(model.Decision.Definition.Actions.Where(a => a.Type == ActionType.Attack)
                .All(a => ((AttackPayloadSpec)a.Payload).ForceMultiplier == 0.000001f), Is.True, "The explicit fixture definition must reach the actual Canvas/driver.");
            var owner = model.Decision.VisibleUnits.Single(u => u.UnitId == hero.Value);
            var enemy = model.Decision.VisibleUnits.Single(u => u.UnitId != hero.Value);
            var feedbackFacts = new System.Collections.Generic.List<LogicEvent>();
            presentation.Registry.Feedback.FeedbackRequested += cue => feedbackFacts.Add(cue.Fact);
            var move = model.Decision.ActionSetOf(hero).Single(id => model.Decision.FindAction(id).Type == ActionType.Move);
            var attacks = model.Decision.Definition.Actions.Where(s => s.Type == ActionType.Attack
                && model.Decision.ActionSetOf(new UnitId(enemy.UnitId)).Contains(s.ActionSpecId)).ToArray();
            var candidates = new System.Collections.Generic.List<(GridPoint Point, int Contacts)>();
            // Choose a legal destination in the production AI's published East-facing patterns.
            // Only the real Player Move command changes position; damage and resources are never injected.
            for (int x = -5; x <= 5; x++) for (int y = -5; y <= 5; y++)
            {
                if (((enemy.X + x + enemy.Y + y) & 1) != 0) continue;
                var point = new GridPoint(enemy.X + x, enemy.Y + y);
                var target = owner with { X = point.X, Y = point.Y };
                int count = attacks.Count(s => Contact(model.Decision, enemy, target, (AttackPayloadSpec)s.Payload,
                    GridDirection.East, new GridPoint(enemy.X, enemy.Y)));
                if (count > 0) candidates.Add((point, count));
            }
            GridPoint goal = default; bool validGoal = false;
            foreach (var candidate in candidates.OrderByDescending(c => c.Contacts)
                .ThenBy(c => Math.Abs(c.Point.X - owner.X) + Math.Abs(c.Point.Y - owner.Y)).ThenBy(c => c.Point.X).ThenBy(c => c.Point.Y))
            {
                var preview = model.SetDraft(new ScheduleEditOperation[] { new AddOrdinaryPlanOperation(1, hero, move, Destination: candidate.Point) });
                if (!preview.Succeeded && preview.RejectionCode != "SCHEDULE_START_OUTSIDE_SOURCE_WINDOW") continue;
                goal = candidate.Point; validGoal = true; break;
            }
            Assert.That(validGoal, Is.True, "A threat contact origin must also accommodate the full hero footprint.");
            int Distance(GridPoint point) => Math.Abs(point.X - goal.X) + Math.Abs(point.Y - goal.Y);
            int frames = 0;
            for (int leg = 0; leg < 8; leg++)
            {
                owner = model.Decision.VisibleUnits.Single(u => u.UnitId == hero.Value);
                var origin = new GridPoint(owner.X, owner.Y); if (origin == goal) break;
                while (model.Window?.OwnerUnitId != hero.Value && frames++ < 3000) Bootstrap.DriveFrameForTests(0, 1f / 60);
                bool drafted = false;
                foreach (var point in model.Decision.Definition.FindEncounter(Bootstrap.NewDriver.ReplayHeader.EncounterId)
                    .GridBoundary.EnumerateValidPoints().Where(p => Distance(p) < Distance(origin))
                    .OrderBy(Distance).ThenBy(p => p.X).ThenBy(p => p.Y))
                    if (model.SetDraft(new ScheduleEditOperation[] { new AddOrdinaryPlanOperation(1, hero, move, Destination: point) }).Succeeded)
                    { drafted = true; break; }
                Assert.That(drafted, Is.True, "A real window-bound Move must approach the production threat region: leg=" + leg
                    + " origin=" + origin + " goal=" + goal + " window=" + model.Window + " rejection=" + model.LastRejection);
                Click(Field(presentation, "_confirm")); Bootstrap.DriveFrameForTests(0, 1f / 60);
                var movement = model.Decision.OwnPlans.Single(p => p.ActionSpecId == move.Value);
                while (model.Decision.OwnPlans.Any(p => p.ActionPlanId == movement.ActionPlanId) && frames++ < 5000)
                    Bootstrap.DriveFrameForTests(0, 1f / 60);
                Assert.That(model.Timeline.Single(p => p.ActionPlanId == movement.ActionPlanId).State, Is.EqualTo((int)ActionPlanState.Completed));
                owner = model.Decision.VisibleUnits.Single(u => u.UnitId == hero.Value);
                if (new GridPoint(owner.X, owner.Y) == goal) break;
                if (model.Window?.OwnerUnitId == hero.Value) Assert.That(WaitForWindowExpiry(model), Is.Null);
                Bootstrap.DriveFrameForTests(0, 1f / 60);
            }
            owner = model.Decision.VisibleUnits.Single(u => u.UnitId == hero.Value);
            Assert.That(new GridPoint(owner.X, owner.Y), Is.EqualTo(goal), "Every leg uses the formal 180 Tick window.");
            Assert.That(WaitForWindowExpiry(model), Is.Null);
            long activatedWindow = 0, acceptedOpportunity = 0; bool concurrent = false;
            long chainWindow = 0, sourceEnd = 0, guardId = 0, guardStart = 0;
            long[] chainIds = Array.Empty<long>();
            void PlaceChain(long start)
            {
                var current = model.Decision.VisibleUnits.Single(u => u.UnitId == hero.Value);
                var guard = model.Decision.ActionSetOf(hero).Single(id => model.Decision.FindAction(id).Type == ActionType.Guard);
                bool placed = false;
                foreach (var delta in new[] { new GridPoint(2, 0), new GridPoint(-2, 0), new GridPoint(0, 2), new GridPoint(0, -2) })
                {
                    var first = new GridPoint(current.X + delta.X, current.Y + delta.Y);
                    var second = new GridPoint(current.X + 2 * delta.X, current.Y + 2 * delta.Y);
                    if (!model.SetDraft(new ScheduleEditOperation[] {
                        new AddOrdinaryPlanOperation(101, hero, move, start, Destination: first),
                        new AddOrdinaryPlanOperation(102, hero, move, start + 20, Destination: second),
                        new AddOrdinaryPlanOperation(103, hero, guard, start + 40) }).Succeeded) continue;
                    placed = true; break;
                }
                Assert.That(placed, Is.True, "Real Move / Guard / Move chain: " + model.LastRejection);
                chainWindow = model.Window.WindowId; sourceEnd = model.Window.EndTick;
                Click(Field(presentation, "_confirm")); Bootstrap.DriveFrameForTests(0, 1f / 60);
                var added = model.Decision.OwnPlans.Where(p => p.StartTick >= start).ToArray();
                chainIds = added.Where(p => p.ActionSpecId == move.Value).Select(p => p.ActionPlanId).OrderBy(id => id).ToArray();
                Assert.That(chainIds.Length, Is.EqualTo(2));
                var heldGuard = added.Single(p => p.ActionSpecId == guard.Value); guardId = heldGuard.ActionPlanId; guardStart = heldGuard.StartTick;

            }
            var buttonType = Type.GetType("UnityEngine.UI.Button, UnityEngine.UI", true);
            var textType = Type.GetType("TMPro.TMP_Text, Unity.TextMeshPro", true);
            var chainTrace = new System.Text.StringBuilder();
            for (frames = 0; frames < 3000 && acceptedOpportunity == 0 && !model.Decision.BattleEnd.IsEnded; frames++)
            {
                var window = model.Window;
                if (futureChain && model.Decision.Tick % 10 == 0)
                    chainTrace.Append(model.Decision.Tick).Append(" window=").Append(window?.WindowId).Append(" owner=").Append(window?.OwnerUnitId)
                        .Append(" end=").Append(window?.EndTick).Append(" auth=").Append(Bootstrap.NewDriver.CurrentSnapshot.ConcurrentAction.HasActiveAuthorization)
                        .Append(" available=").Append(model.Adrenaline.Single(l => l.UnitId == hero.Value).AvailableAdrenaline).Append(" chain=").Append(chainWindow)
                        .Append(" reactions=").Append(string.Join(",", model.Reactions.Select(o => o.SourceImpactTick))).Append('\n');
                if (window != null && window.OwnerUnitId != hero.Value && window.WindowId != activatedWindow)
                {
                    activatedWindow = window.WindowId;
                    Click(Field(presentation, "_concurrent"));
                    Bootstrap.DriveFrameForTests(0, 1f / 60);
                    concurrent |= Bootstrap.NewDriver.CurrentSnapshot.ConcurrentAction.HasActiveAuthorization;
                }
                if (futureChain && chainWindow == 0 && model.Window != null
                    && (model.Window.OwnerUnitId == hero.Value || Bootstrap.NewDriver.CurrentSnapshot.ConcurrentAction.HasActiveAuthorization))
                {
                    var incoming = model.Reactions.FirstOrDefault(o => o.SourceImpactTick > model.Decision.Tick + 2
                        && o.SourceImpactTick + 45 < model.Window.EndTick);
                    if (incoming != null && model.Adrenaline.Single(l => l.UnitId == hero.Value).AvailableAdrenaline >= 1)
                        PlaceChain(incoming.SourceImpactTick + 2);
                }
                if (!concurrent || (futureChain && chainWindow == 0))
                { Bootstrap.DriveFrameForTests(0, 1f / 60); continue; }
                foreach (var opportunity in model.Reactions.Where(o => o.BoundActionPlanId == 0).ToArray())
                {
                    var option = opportunity.Options?.FirstOrDefault(o => o.IsOpen && o.IsPublished && model.Decision.FindAction(new ActionSpecId(o.ActionSpecId))?.Type == kind);
                    if (option == null) continue;
                    var action = new ActionSpecId(option.ActionSpecId);
                    if (!model.HudPreviews.PreviewReaction(new ReactionOpportunityId(opportunity.ReactionOpportunityId), action).IsFeasible) continue;
                    if (futureChain && model.Adrenaline.Single(l => l.UnitId == hero.Value).AvailableAdrenaline < model.Decision.ActionSetOf(hero)
                        .Select(model.Decision.FindAction).Single(s => s.Type == kind).AdrenalineCost) continue;
                    long before = model.SubmittedCommands;
                    presentation.Clock.PauseTactically("反应卡回归");
                    presentation.ReactionView.Select(opportunity.ReactionOpportunityId, action);
                    if (kind == ActionType.Dodge)
                    {
                        Assert.That(model.SubmittedCommands, Is.EqualTo(before), "Dodge destination selection only previews.");
                        bool selectedDestination = false; GridPoint destination = default;
                        foreach (var candidate in model.DodgeDestinations(opportunity.ReactionOpportunityId, action))
                            if (presentation.ReactionView.SelectDestination(candidate)) { destination = candidate; selectedDestination = true; break; }
                        if (!selectedDestination) { presentation.CancelConfiguration(); presentation.ResumePlanning(false); continue; }
                        var preview = model.PreviewDodge(opportunity.ReactionOpportunityId, action, destination);
                        if (futureChain)
                        {
                            Assert.That(chainWindow, Is.GreaterThan(0), "The chain must be created by a preceding real hero window.");
                            Assert.That(preview.AffectedPlanIds.Select(id => id.Value), Is.EqualTo(chainIds));

                            var labels = presentation.GetComponentsInChildren(textType, true).Cast<Component>();
                            Assert.That(string.Join(";", labels.Select(l => (string)textType.GetProperty("text").GetValue(l))), Does.Contain("未来移动失效"));
                            Assert.That(chainIds.All(id => model.Decision.OwnPlans.Any(p => p.ActionPlanId == id)), Is.True, "Preview preserves both future Moves.");
                        }
                    }
                    var confirmReaction = presentation.GetComponentsInChildren<UnityEngine.UI.Button>(true)
                        .Single(b => b.name == "ConfirmReaction" && b.transform.parent.name == "Reaction-" + opportunity.ReactionOpportunityId);
                    Click(confirmReaction); Click(confirmReaction);
                    presentation.ResumePlanning(false);
                    if (model.SubmittedCommands != before + 1) continue;
                    Bootstrap.DriveFrameForTests(0, 1f / 60);
                    // The accepted plan is visible through the real controlled-unit projection.
                    var reactionPlan = model.Decision.OwnPlans.FirstOrDefault(p => p.Origin == (int)ActionPlanOrigin.Reaction
                        && model.Decision.FindAction(new ActionSpecId(p.ActionSpecId)).Type == kind);
                    if (reactionPlan != null) { acceptedOpportunity = reactionPlan.ReactionOpportunityId; break; }
                }
                if (frames % 120 == 0) yield return null;
                Bootstrap.DriveFrameForTests(0, 1f / 60);
            }
            if (futureChain) File.WriteAllText("优化任务/执行记录/M1-regression/12C-dodge-chain-trace.txt", chainTrace.ToString());
            Assert.That(acceptedOpportunity, Is.GreaterThan(0), "Real reaction was not accepted: " + kind + " chain=" + chainWindow + " tick=" + model.Decision.Tick
                + " resources=" + string.Join(";", model.Adrenaline) + " rejection=" + model.LastRejection
                + " units=" + string.Join(";", model.Decision.VisibleUnits) + " window=" + model.Window
                + " plans=" + string.Join(";", model.Decision.VisiblePlans)
                + " damage=" + string.Join(";", Bootstrap.NewDriver.RecordedReplay.Records.SelectMany(t => t.Events).OfType<DamageChannelResolvedEvent>())
                + " selected=" + string.Join(";", candidates.OrderByDescending(c => c.Contacts).Take(4)));
            long trigger = model.Reactions.Single(o => o.ReactionOpportunityId == acceptedOpportunity).SourceImpactTick;
            while (model.Decision.Tick <= trigger + 35 && !model.Decision.BattleEnd.IsEnded) Bootstrap.DriveFrameForTests(0, 1f / 60);
            var replay = Bootstrap.NewDriver.RecordedReplay;
            var facts = feedbackFacts.ToArray();
            Assert.That(facts.OfType<ReactionTriggeredEvent>().Count(e => e.ReactionOpportunityId == acceptedOpportunity), Is.EqualTo(1),
                "opportunity=" + acceptedOpportunity + " trigger=" + trigger + " concurrent=" + concurrent + " facts="
                + string.Join(";", facts.Where(e => e.Tick >= trigger - 60)));
            Assert.That(facts.OfType<DamageChannelResolvedEvent>().Any(e => e.TargetUnitId == hero), Is.True, "Resource came from real damage.");
            Assert.That(concurrent, Is.True, "The real main-scene Concurrent button must activate hero authorization in an AI window.");
            if (futureChain)
            {
                var terminated = model.Timeline.Where(p => chainIds.Contains(p.ActionPlanId)).OrderBy(p => p.ActionPlanId).ToArray();
                Assert.That(terminated.Select(e => e.ActionPlanId), Is.EqualTo(chainIds));
                Assert.That(terminated.All(e => e.State == (int)ActionPlanState.Terminated
                    && e.TerminationReason == (int)ActionTerminationReason.MovementOriginInvalidatedByDodge && e.TerminalTick == trigger), Is.True);
                foreach (var id in chainIds)
                    Assert.That(replay.Records.SelectMany(r => r.Events).Select(ReplayEventComparison.Canonical).Count(text =>
                        text.StartsWith(typeof(ActionPlanTerminatedEvent).FullName + "{", StringComparison.Ordinal)
                        && text.Contains("ActionPlanId=" + id + ";")), Is.EqualTo(1), "One authoritative terminal event per cancelled Move.");
                Assert.That(model.Decision.OwnPlans.Single(p => p.ActionPlanId == guardId).StartTick, Is.EqualTo(guardStart));
                var snapshot = Bootstrap.NewDriver.CurrentSnapshot;
                Assert.That(snapshot.MovementSegments.Any(s => chainIds.Contains(s.ActionPlanId)), Is.False);
                Assert.That(snapshot.Reservations.Any(s => chainIds.Contains(s.ActionPlanId)), Is.False);
                Assert.That(trigger, Is.LessThan(sourceEnd), "Both Editable Moves must be cancelled before their source window expires.");
                TestContext.WriteLine("Source window=" + chainWindow + "; invalidated=" + string.Join(",", chainIds) + "; unrelated Guard preserved.");
            }
            if (kind == ActionType.Block)
                Assert.That(facts.OfType<BlockResolvedEvent>().Any(e => e.DefenderUnitId == hero
                    && e.AfterBlockDamageQ10 == 0 && e.AfterBlockMomentumUnits == 0), Is.True);
            using (var file = new MemoryStream())
            {
                ReplayFile.Save(file, replay); file.Position = 0;
                if (futureChain) File.WriteAllBytes(Path.GetFullPath("优化任务/执行记录/M1-regression/12C-11-scene-dodge-chain.heroReplay"), file.ToArray());
                var loaded = ReplayFile.Load(file, model.Decision.Definition);
                using (var player = new ReplayPlayer(model.Decision.Definition,
                    h => ProductionBattleComposition.Create(model.Decision.Definition, h.EncounterId, h.RuntimeInputs)))
                {
                    player.Load(loaded);
                    for (int run = 0; run < 100; run++)
                    {
                        if (run != 0) player.Restart(); player.Play();
                        while (!player.IsComplete && player.Deviation == null) player.AdvanceOneTick();
                        Assert.That(player.Deviation, Is.Null, kind + " replay run=" + run + ":" + player.Deviation);
                        Assert.That(player.IsComplete, Is.True);
                    }
                }
                TestContext.WriteLine((futureChain ? "Canvas fixture " : "Actual main ") + kind + " file replay restarts=100; ticks=" + replay.Records.Count + "; bytes=" + file.Length);
            }
            TestContext.WriteLine((futureChain ? "Canvas fixture " : "Real main ") + kind + ": damage-earned resource, published opportunity, Player UI input, one trigger, hero concurrent authorization; tick=" + model.Decision.Tick);
            Bootstrap.StopBattle("reaction-complete"); Bootstrap.ReleaseBattle(); yield return null;
        }
        private string WaitForWindowExpiry(BattlePresentationModel model)
        {
            long end = model.Window?.EndTick ?? model.Decision.Tick + 1;
            while (model.Decision.Tick < end && !model.Decision.BattleEnd.IsEnded)
                Bootstrap.DriveFrameForTests(0, 1f / 60);
            return null;
        }

    }
}
