using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using TMPro;
using NUnit.Framework;
using ProjectHero.Authoring;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Core.Compatibility.Authoring;
using ProjectHero.Core.Compatibility.Runtime;
using ProjectHero.Logic.AI;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Replay;
using ProjectHero.Logic.Simulation;
using ProjectHero.UnityView;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace ProjectHero.Tests.PlayMode
{
    public sealed class Task11ProductionSceneTests : ProductionRuntimeTestBase
    {
        protected override bool UseLegacyComparisonScene => false;

        [UnityTest, Timeout(420000)] public IEnumerator SixPerSideMovementChangesTheNextRoundOnly()
        {
            yield return LoadMainScene(startBattle: false);
            GameObject.Find("Start equipped battle").GetComponent<Button>().onClick.Invoke();
            Assert.That(Bootstrap.BattleCreated, Is.True, Bootstrap.StartupRejection);
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            var view = Object.FindAnyObjectByType<BattlePresentationView>();
            var model = view.Model;
            var first = Bootstrap.NewDriver.CurrentSnapshot.WindowManager.Round;
            var actor = view.SelectedActingUnit;
            var move = model.Decision.ActionSetOf(actor).Single(a => model.Decision.FindAction(a).Type == ActionType.Move);
            var destination = new GridPoint(-13, 5);
            model.AppendDraft(new AddOrdinaryPlanOperation(1, actor, move, Destination: destination));
            Assert.That(model.Preview.Succeeded, Is.True, model.Preview.RejectionCode);
            view.ResumePlanning(true);
            var observed = new System.Collections.Generic.List<long> { actor.Value };
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            long windowTicks = model.Window.EndTick - model.Window.OpenedAtTick;
            for (int i = 1; i <= first.Groups.Sum(g => g.Members.Count) * windowTicks; i++)
            {
                Bootstrap.Clock.ResumeTactically();
                Bootstrap.DriveFrameForTests(0, 1f / 60);
                var snapshot = Bootstrap.NewDriver.CurrentSnapshot;
                if (snapshot.Tick == 4 * windowTicks)
                {
                    var brain = snapshot.AiControllers.Single().Behavior;
                    Assert.That(brain.ActiveUnitId, Is.EqualTo(model.Window.OwnerUnitId));
                    Assert.That(brain.Ordinary.Cursor, Is.EqualTo(1), "The new actor should submit immediately.");
                    Assert.That(brain.Teammates.Single(m => m.UnitId == observed.Last()).Ordinary.Cursor,
                        Is.EqualTo(2), "Keep tracking the preceding actor during recovery.");
                }
                if (snapshot.Tick == 5 * windowTicks)
                    Assert.That(snapshot.AiControllers.Single().Behavior.Teammates
                        .Single(m => m.UnitId == observed[3]).Ordinary.Cursor, Is.Zero);
                if (i == windowTicks - 1)
                {
                    var moved = snapshot.Units.Single(u => u.UnitId == actor.Value);
                    Assert.That(new GridPoint(moved.X, moved.Y), Is.EqualTo(destination));
                    Assert.That(snapshot.WindowManager.Round, Is.SameAs(first));
                }
                if (snapshot.Tick % windowTicks == windowTicks - 1)
                {
                    TestContext.WriteLine($"Window of {observed.Last()} took {elapsed.ElapsedMilliseconds} ms in batch mode.");
                    elapsed.Restart();
                }
                if (model.Window?.OpenedAtTick != snapshot.Tick) continue;
                if (snapshot.WindowManager.Round.Number == 2) break;
                observed.Add(model.Window.OwnerUnitId);
            }
            var next = Bootstrap.NewDriver.CurrentSnapshot.WindowManager.Round;
            Assert.That(next.Number, Is.EqualTo(2));
            Assert.That(observed, Is.EqualTo(first.Groups.SelectMany(g => g.Members)));
            var regrouped = next.Groups.Single(g => g.Members.Contains(actor.Value));
            Assert.That(regrouped.Members, Is.Not.EquivalentTo(first.Groups[0].Members));
            TestContext.WriteLine("Second round: " + string.Join(" | ", next.Groups.Select(g =>
                g.Initiative + " [" + string.Join(",", g.Members) + "]")));
        }

        [UnityTest] public IEnumerator SixPerSideOpenFourTriadsAndOnlyFightersReceiveWindows()
        {
            yield return LoadMainScene(startBattle: false);
            GameObject.Find("Start equipped battle").GetComponent<Button>().onClick.Invoke();
            Assert.That(Bootstrap.BattleCreated, Is.True, Bootstrap.StartupRejection);
            var view = Object.FindAnyObjectByType<BattlePresentationView>();
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            var snapshot = Bootstrap.NewDriver.CurrentSnapshot;
            var fighters = snapshot.Units.Where(u => u.Traits.IsCombatant).ToArray();
            Assert.That(fighters.GroupBy(u => u.FactionId).Select(g => g.Count()), Is.EquivalentTo(new[] { 6, 6 }));
            var round = snapshot.WindowManager.Round;
            Assert.That(round.Groups.Select(g => g.Initiative), Is.EqualTo(new long[] { 12, 9, 9, 6 }));
            Assert.That(round.Groups.All(g => g.Members.Count == 3), Is.True);
            Assert.That(round.Groups.SelectMany(g => g.Members), Is.EquivalentTo(fighters.Select(u => u.UnitId)));
            Assert.That(round.Groups.Count(g => fighters.Where(u => g.Members.Contains(u.UnitId))
                .Select(u => u.FactionId).Distinct().Count() == 2), Is.EqualTo(2));
            Assert.That(view.Model.Decision.ControlledUnitIds.Count, Is.EqualTo(6));
            Assert.That(view.Clock.State, Is.EqualTo(BattleClockState.TacticalPlanning));
            var actor = view.SelectedActingUnit;
            Assert.That(actor.Value, Is.EqualTo(round.Groups[0].Members[0]));
            Assert.That(view.Model.Decision.OwnWindow.OwnerUnitId, Is.EqualTo(actor.Value));
            var obstacles = snapshot.Units.Where(u => !u.Traits.IsCombatant).ToArray();
            Assert.That(obstacles.Count(u => u.Traits.Kind == UnitKind.Wall), Is.EqualTo(2));
            Assert.That(obstacles.Count(u => u.Traits.Kind == UnitKind.Object), Is.EqualTo(4));
            var sim = (BattleSimulation)typeof(UnityBattleDriver).GetField("_simulation",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Bootstrap.NewDriver);
            foreach (var obstacle in obstacles)
            {
                var id = new UnitId(obstacle.UnitId);
                Assert.That(sim.LogicGrid.TrianglesOf(id), Is.Not.Empty);
                foreach (var triangle in sim.LogicGrid.TrianglesOf(id))
                {
                    Assert.That(sim.LogicGrid.TryGetTriangleOwner(triangle, out var owner), Is.True);
                    Assert.That(owner, Is.EqualTo(id));
                }
                Assert.That(view.Registry.TryGetView(id.Value, out var bound), Is.True);
                Assert.That(bound.GetComponent<BattleObstacle>().Profile.DefinitionId, Is.EqualTo(obstacle.DefinitionId));
                Assert.That(bound.GetComponentInChildren<MeshFilter>().sharedMesh.vertexCount, Is.GreaterThan(0));
            }
            Assert.That(view.Model.RequestFormation(WindowCommandKind.ForceFormation, actor), Is.Null);
            view.ResumePlanning(false);
            Bootstrap.DriveFrameForTests(0, 1f / 60);
            Assert.That(sim.CurrentSnapshot.WindowManager.FormationLocks.Single().Group.Members, Does.Contain(actor.Value));
            Assert.That(sim.CurrentSnapshot.WindowManager.Round.Number, Is.EqualTo(1));
        }

        [UnityTest] public IEnumerator AuthoredSceneViewsBindByReferenceOnBattleRestart()
        {
            yield return LoadMainScene(startBattle: false);
            var source = Object.FindFirstObjectByType<NewBattleSimulationSource>();
            var seed = source.BuildSeed();
            var hero = seed.SceneUnitViews[new EncounterSlotId(LegacyIdMigrationManifest.SlotHero)];
            var enemy = seed.SceneUnitViews[new EncounterSlotId(LegacyIdMigrationManifest.SlotEnemy)];
            Assert.That(hero.gameObject.name, Is.EqualTo("Player"));
            Assert.That(enemy.gameObject.name, Is.EqualTo("Enemy"));
            Assert.That(hero.EncounterSlotId, Is.Null.Or.Empty);
            Assert.That(enemy.EncounterSlotId, Is.Null.Or.Empty);
            hero.gameObject.name = "Renamed player scene object";
            enemy.gameObject.name = "Renamed enemy scene object";
            var initial = BattleInitializer.BuildInitialState(seed.Definition, seed.EncounterId, seed.RuntimeInputs);
            var presentation = Object.FindFirstObjectByType<BattlePresentationView>();
            for (int start = 0; start < 2; start++)
            {
                Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
                Assert.That(presentation.Model.Decision.ControlledUnitIds, Does.Contain(hero.UnitId));
                foreach (var entry in seed.SceneUnitViews)
                {
                    var id = initial.SlotToUnitId[entry.Key];
                    Assert.That(presentation.Registry.TryGetView(id.Value, out var bound), Is.True);
                    Assert.That(bound, Is.SameAs(entry.Value));
                    Assert.That(bound.FactionId, Is.EqualTo(initial.SlotToFaction[entry.Key]));
                }
                Bootstrap.StopBattle("view-reference-test");
                Bootstrap.ReleaseBattle();
                Assert.That(hero.UnitId.IsValid || enemy.UnitId.IsValid, Is.False);
            }
        }

        [UnityTest] public IEnumerator AuthoredRosterRejectsOneSceneViewAssignedToTwoSlots()
        {
            yield return LoadMainScene(startBattle: false);
            var original = Object.FindFirstObjectByType<NewBattleSimulationSource>();
            var source = NewGameObject("DuplicateSceneViewRoster").AddComponent<NewBattleSimulationSource>();
            UnityEditor.EditorUtility.CopySerialized(original, source);
            var authoring = new UnityEditor.SerializedObject(source);
            var roster = authoring.FindProperty("_authoredUnits");
            var heroView = roster.GetArrayElementAtIndex(0).FindPropertyRelative("SceneView");
            var enemyView = roster.GetArrayElementAtIndex(1).FindPropertyRelative("SceneView");
            var hero = (CombatUnitView)heroView.objectReferenceValue;
            enemyView.objectReferenceValue = hero;
            authoring.ApplyModifiedPropertiesWithoutUndo();
            typeof(BattleRuntimeBootstrap).GetField("_simulationSourceSlot", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(Bootstrap, source);

            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.False);
            Assert.That(Bootstrap.StartupRejection, Does.Contain("VIEW_SCENE_REFERENCE_DUPLICATE"));
            Assert.That(hero.UnitId.IsValid, Is.False);
        }

        [UnityTest] public IEnumerator TrialInitiativePointReachesOnlyTheHeroAndLeavesPrimaryAttributesIntact()
        {
            yield return LoadMainScene(startBattle: false);
            var source = Object.FindFirstObjectByType<NewBattleSimulationSource>();
            UnitDefinition ReadSlot(BattleSimulationSeed seed, string slot)
            {
                var encounter = seed.Definition.FindEncounter(seed.EncounterId);
                return seed.Definition.FindUnit(encounter.Slots.Single(s => s.SlotId.Value == slot).DefinitionId);
            }
            var before = source.BuildSeed();
            var hero = ReadSlot(before, LegacyIdMigrationManifest.SlotHero);
            Assert.That(source.TryChooseGrowth(BattleGrowthChoice.先攻), Is.True);
            var after = source.BuildSeed();
            var trained = ReadSlot(after, LegacyIdMigrationManifest.SlotHero);
            Assert.That(trained.Initiative, Is.EqualTo(hero.Initiative + 1));
            Assert.That(trained.CombatAttributes, Is.EqualTo(hero.CombatAttributes));
            Assert.That(ReadSlot(after, LegacyIdMigrationManifest.SlotEnemy).Initiative,
                Is.EqualTo(ReadSlot(before, LegacyIdMigrationManifest.SlotEnemy).Initiative));
            GameObject.Find("Start equipped battle").GetComponent<Button>().onClick.Invoke();
            Assert.That(Bootstrap.BattleCreated, Is.True, Bootstrap.StartupRejection);
            var decision = Object.FindFirstObjectByType<BattlePresentationView>().Model.Decision;
            var player = after.SceneUnitViews[new EncounterSlotId(LegacyIdMigrationManifest.SlotHero)].UnitId;
            var unit = decision.VisibleUnits.Single(u => u.UnitId == player.Value);
            Assert.That(decision.Definition.FindUnit(new UnitDefinitionId(unit.DefinitionId)).Initiative, Is.EqualTo(trained.Initiative));
        }

        [UnityTest] public IEnumerator PreBattleWeaponButtonsEquipThePlayerBeforeTheFirstTick()
        {
            foreach (var (label, move, other) in new[] { ("长枪", "spear_thrust", "heavy_smash"), ("战锤", "heavy_smash", "spear_thrust") })
            {
                yield return LoadMainScene(startBattle: false);
                Assert.That(Bootstrap.BattleCreated, Is.False);
                var menu = GameObject.Find("Battle equipment");
                Assert.That(menu, Is.Not.Null);
                var buttons = menu.GetComponentsInChildren<Button>();
                buttons.Single(button => button.GetComponentInChildren<TMP_Text>().text.StartsWith(label, System.StringComparison.Ordinal)).onClick.Invoke();
                buttons.Single(button => button.name == "Start equipped battle").onClick.Invoke();
                Assert.That(Bootstrap.BattleCreated, Is.True, Bootstrap.StartupRejection);
                Assert.That(menu.activeSelf, Is.False);

                var hud = Object.FindAnyObjectByType<ProjectHero.UnityView.BattlePresentationView>();
                var player = Object.FindAnyObjectByType<NewBattleSimulationSource>().BuildSeed()
                    .SceneUnitViews[new EncounterSlotId(LegacyIdMigrationManifest.SlotHero)].UnitId;
                hud.FocusTrack(player.Value);
                var actions = hud.Model.Decision.ActionSetOf(player).Select(hud.Model.Decision.FindAction).ToArray();
                var attack = actions.Single(action => action.Type == ActionType.Attack);
                Assert.That(attack.ActionSpecId.Value, Does.StartWith($"action.{move}.equipped."));
                var payload = (AttackPayloadSpec)attack.Payload;
                bool spear = move == "spear_thrust";
                Assert.That(payload.DamageComponents.Single().RawAmount, Is.EqualTo(spear ? 5 : 6));
                Assert.That(payload.ScalarImpactUnits, Is.EqualTo(spear ? 100 : 1000));
                Assert.That(payload.ControlEffects, Is.EqualTo(spear ? AttackControlEffects.None : AttackControlEffects.All));
                Assert.That(actions.Any(action => action.ActionSpecId.Value.StartsWith($"action.{other}.")), Is.False);
                Assert.That(actions.Select(action => action.Type), Does.Contain(ActionType.Move));
                var actionPanel = (RectTransform)hud.GetType().GetField("_actions", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(hud);
                Assert.That(actionPanel.GetComponentsInChildren<Button>(true).Any(button => button.GetComponentInChildren<TMP_Text>()?.text
                    == (label == "长枪" ? "突刺" : "重击")), Is.True);
            }
        }
        [UnityTest] public IEnumerator ProductionSceneUsesOnlyNewAndRejectsLegacyStartup()
        {
            yield return LoadMainScene();
            Assert.That(Bootstrap.BattleMode, Is.EqualTo(BattleRuntimeMode.New));
            Assert.That(Bootstrap.NewDriver.SimulationCreated, Is.True);
            Assert.That(Bootstrap.NewDriver.ReplayHeader.RulesVersion, Is.EqualTo("battle-def-v13-initiative"));
            Assert.That(UnityEngine.Object.FindObjectsByType<MigrationBattleHost>(FindObjectsInactive.Include), Is.Empty);

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var scripts = scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<MonoBehaviour>(true)).ToArray();
            var seed = scripts.OfType<IBattleSimulationSource>().Single().BuildSeed();
            var definition = seed.Definition;
            Assert.That(definition.Rules.UseExplicitControlEffects, Is.True);
            Assert.That(definition.AdrenalineRules.UseHealthThresholds, Is.True);
            Assert.That(definition.Rules.ScalarImpact, Is.EqualTo(new ScalarImpactRules(WallDamagePermille: 500)));
            Assert.That(definition.Units.Where(unit => unit.Traits.IsCombatant).All(unit => unit.InitialHealth == 24 && unit.ActionSpeed == 20 && unit.MoveSpeed == 20
                && unit.ScalarControlResistanceUnits == 1000), Is.True);
            var enemy = definition.Encounters.Single().Controllers.Single(controller => controller.SourceKind == CommandSourceKind.Ai);
            Assert.That(enemy.AiExecution, Is.EqualTo(AiExecutionKind.UtilityBehaviorTree));
            Assert.That(enemy.AiForecast.RequireSubmissionPreflight, Is.True);
            var encounter = definition.FindEncounter(seed.EncounterId);
            Assert.That(encounter.Slots.Count, Is.EqualTo(18));
            Assert.That(enemy.ControlledSlots.Count, Is.EqualTo(6));
            Assert.That(enemy.ControlledSlots, Does.Contain(new EncounterSlotId(LegacyIdMigrationManifest.SlotEnemy)));
            var player = encounter.Controllers.Single(controller => controller.SourceKind == CommandSourceKind.Player);
            Assert.That(player.ControlledSlots.Count, Is.EqualTo(6));
            Assert.That(player.ControlledSlots, Does.Contain(new EncounterSlotId(LegacyIdMigrationManifest.SlotHero)));
            AssertProfile("Player", LegacyIdMigrationManifest.SlotHero, "unit_volume.hex.radius_1");
            AssertProfile("Enemy", LegacyIdMigrationManifest.SlotEnemy, "unit_volume.hex.radius_2");

            var oldProduction = definition.PriorReplayDefinition;
            while (oldProduction != null && (oldProduction.RulesVersion != "battle-def-v11-calibrated-tempo-utility-ai"
                || oldProduction.Units.All(unit => unit.UnitDefinitionId.Value != "unit.player")))
                oldProduction = oldProduction.PriorReplayDefinition;
            Assert.That(oldProduction, Is.Not.Null);
            Assert.That(oldProduction.Units.Where(unit => unit.Traits.IsCombatant).All(unit => unit.InitialHealth == 50 && unit.MoveSpeed == 30), Is.True);
            Assert.That(oldProduction.BattleDefinitionHashValue, Is.Not.EqualTo(definition.BattleDefinitionHashValue));
            using (var historical = ProductionBattleComposition.Create(oldProduction, seed.EncounterId, seed.RuntimeInputs))
            using (var stream = new MemoryStream())
            {
                ReplayFile.Save(stream, new ReplayRecorder(historical).BuildReplay());
                stream.Position = 0;
                ReplayFile.Load(stream, definition, out var matched);
                Assert.That(matched, Is.SameAs(oldProduction));
            }
            var prior = oldProduction.PriorReplayDefinition.PriorReplayDefinition;
            Assert.That(prior.RulesVersion, Is.EqualTo("battle-def-v11-calibrated-tempo"));
            Assert.That(prior.Encounters.Single().Controllers.Single(controller => controller.SourceKind == CommandSourceKind.Ai).AiPolicy,
                Is.EqualTo(AiPolicyKind.Legacy));
            Assert.That(prior.PriorReplayDefinition.RulesVersion, Is.EqualTo("battle-def-v10-explicit-control"));
            Assert.That(prior.PriorReplayDefinition.Units.All(unit => unit.InitialHealth == 200), Is.True);
            Assert.That(prior.PriorReplayDefinition.PriorReplayDefinition.RulesVersion, Is.EqualTo("battle-def-v9-threshold-adrenaline"));
            Assert.That(prior.PriorReplayDefinition.PriorReplayDefinition.PriorReplayDefinition.RulesVersion, Is.EqualTo("battle-def-v8-wall-impact"));
            foreach (var action in definition.Actions.Where(action => action.Type == ActionType.Attack))
            {
                var id = action.ActionSpecId.Value;
                var expected = id.Contains(".whirlwind.") ? AttackControlEffects.Displacement
                    : id.Contains(".wide_cleave.") ? AttackControlEffects.Interrupt
                    : id.Contains(".heavy_smash.") ? AttackControlEffects.All : AttackControlEffects.None;
                Assert.That(((AttackPayloadSpec)action.Payload).ControlEffects, Is.EqualTo(expected), id);
            }
            Assert.That(scripts.All(s => s != null), Is.True, "No Missing Script in production hierarchy.");
            Assert.That(scripts.Any(s => s.GetType().Assembly.GetName().Name == "Assembly-CSharp"), Is.False,
                "All retired scene logic/UI belongs to the Editor-only diagnostic assembly and must be removed from production.");
            Bootstrap.StopBattle("production-mode-audit"); Bootstrap.ReleaseBattle();
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.Legacy), Is.False);
            Assert.That(Bootstrap.StartupRejection, Is.EqualTo("PRODUCTION_LEGACY_MODE_REMOVED"));
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.Shadow), Is.False);
            Assert.That(Bootstrap.StartupRejection, Is.EqualTo("PRODUCTION_LEGACY_MODE_REMOVED"));
            Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
            Bootstrap.StopBattle("production-mode-complete"); Bootstrap.ReleaseBattle();

            void AssertProfile(string asset, string slotId, string volumeId)
            {
                var profile = Resources.Load<BattleUnitProfile>("BattleUnits/" + asset);
                Assert.That(profile, Is.Not.Null);
                Assert.That(profile.SkillSet, Is.Not.Null);
                var slot = encounter.Slots.Single(value => value.SlotId.Value == slotId);
                var unit = definition.FindUnit(slot.DefinitionId);
                Assert.That(unit.UnitDefinitionId.Value, Does.StartWith(profile.DefinitionId + ".small_values."));
                Assert.That(unit.VolumeSpecId.Value, Is.EqualTo(volumeId));
                var attacks = definition.FindActionSet(unit.ActionSetId).ActionSpecIds.Select(definition.FindAction)
                    .Where(action => action.Type == ActionType.Attack).ToDictionary(action => action.ActionSpecId.Value.Split('.')[1]);
                Assert.That(attacks.Keys, Is.EquivalentTo(new[] { "quick_slash", "heavy_smash", "wide_cleave", "spear_thrust" }));
                foreach (var (key, damage, impact) in new[] { ("quick_slash", 4, 300), ("heavy_smash", 6, 1000),
                    ("wide_cleave", 3, 225), ("spear_thrust", 5, 100) })
                {
                    var attack = (AttackPayloadSpec)attacks[key].Payload;
                    Assert.That(attack.DamageComponents.Single().RawAmount, Is.EqualTo(damage), key);
                    Assert.That(attack.ScalarImpactUnits, Is.EqualTo(impact), key);
                }
            }
        }

        [UnityTest] public IEnumerator EditingPlayerProfileChangesTheMainSlotBodyAndSkills()
        {
            yield return LoadMainScene(twoFighters: true);
            Bootstrap.StopBattle("authored-roster-prepare"); Bootstrap.ReleaseBattle();
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var sourceSlot = Bootstrap.GetType().GetField("_simulationSourceSlot", fields);
            var original = (MonoBehaviour)sourceSlot.GetValue(Bootstrap);
            var source = (MonoBehaviour)NewGameObject("AuthoredRosterScenario").AddComponent(original.GetType());
            UnityEditor.EditorUtility.CopySerialized(original, source);
            var rosterField = source.GetType().GetField("_authoredUnits", fields);
            var roster = (BattleUnitSceneSlot[])rosterField.GetValue(source);
            var hero = roster.Single(slot => slot.SlotId == LegacyIdMigrationManifest.SlotHero);
            var radius3 = Resources.Load<BattleUnitProfile>("BattleUnits/Radius3Fighter");
            Assert.That(radius3, Is.Not.Null);
            var changed = Object.Instantiate(radius3);
            try
            {
                changed.Constitution = 3;
                changed.Agility = 5;
                hero.Profile = changed;
                rosterField.SetValue(source, roster);
                sourceSlot.SetValue(Bootstrap, source);
                Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
                var seed = ((IBattleSimulationSource)source).BuildSeed();
                var encounter = seed.Definition.FindEncounter(seed.EncounterId);
                Assert.That(encounter.Slots.Count, Is.EqualTo(2));
                var player = seed.Definition.FindUnit(encounter.Slots.Single(slot => slot.SlotId.Value == hero.SlotId).DefinitionId);
                Assert.That(player.InitialHealth, Is.EqualTo(30));
                Assert.That(player.ScalarControlResistanceUnits, Is.EqualTo(1100));
                Assert.That(player.MoveSpeed, Is.EqualTo(22.5f));
                Assert.That(player.VolumeSpecId.Value, Is.EqualTo("unit_volume.hex.radius_3"));
                var actions = seed.Definition.FindActionSet(player.ActionSetId).ActionSpecIds;
                var thrust = (AttackPayloadSpec)actions.Select(seed.Definition.FindAction).Single(action =>
                    action.ActionSpecId.Value.StartsWith("action.spear_thrust.small_values.")).Payload;
                Assert.That(thrust.Pattern.AttackPatternId.Value, Is.EqualTo("pattern.spear_thrust.authored.starter.unit_volume.hex.radius_3"));
                Assert.That(thrust.DamageComponents.Single().RawAmount, Is.EqualTo(7.5f));
            }
            finally
            {
                Bootstrap.StopBattle("authored-roster-complete"); Bootstrap.ReleaseBattle();
                Object.DestroyImmediate(changed);
            }
        }
    }
}
