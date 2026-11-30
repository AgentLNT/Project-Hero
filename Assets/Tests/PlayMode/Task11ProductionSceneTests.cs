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
using ProjectHero.Logic.Definitions;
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
                Assert.That(presentation.Model.Decision.ControlledUnitIds.Single(), Is.EqualTo(hero.UnitId));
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
                var player = hud.Model.Decision.ControlledUnitIds.Single();
                var actions = hud.Model.Decision.ActionSetOf(player).Select(hud.Model.Decision.FindAction).ToArray();
                Assert.That(actions.Single(action => action.Type == ActionType.Attack).ActionSpecId.Value,
                    Does.StartWith($"action.{move}.equipped."));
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
            Assert.That(Bootstrap.NewDriver.ReplayHeader.RulesVersion, Is.EqualTo("battle-def-v11-calibrated-tempo-utility-ai"));
            Assert.That(UnityEngine.Object.FindObjectsByType<MigrationBattleHost>(FindObjectsInactive.Include), Is.Empty);

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var scripts = scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<MonoBehaviour>(true)).ToArray();
            var seed = scripts.OfType<IBattleSimulationSource>().Single().BuildSeed();
            var definition = seed.Definition;
            Assert.That(definition.Rules.UseExplicitControlEffects, Is.True);
            Assert.That(definition.AdrenalineRules.UseHealthThresholds, Is.True);
            Assert.That(definition.Units.All(unit => unit.InitialHealth == 50 && unit.ActionSpeed == 20 && unit.MoveSpeed == 30), Is.True);
            var enemy = definition.Encounters.Single().Controllers.Single(controller => controller.SourceKind == CommandSourceKind.Ai);
            Assert.That(enemy.AiExecution, Is.EqualTo(AiExecutionKind.UtilityBehaviorTree));
            Assert.That(enemy.AiForecast.RequireSubmissionPreflight, Is.True);
            var encounter = definition.FindEncounter(seed.EncounterId);
            Assert.That(encounter.Slots.Count, Is.EqualTo(2));
            Assert.That(definition.Units.Count, Is.EqualTo(2));
            Assert.That(enemy.ControlledSlots.Single().Value, Is.EqualTo(LegacyIdMigrationManifest.SlotEnemy));
            Assert.That(encounter.Controllers.Single(controller => controller.SourceKind == CommandSourceKind.Player)
                .ControlledSlots.Single().Value, Is.EqualTo(LegacyIdMigrationManifest.SlotHero));
            AssertProfile("Player", LegacyIdMigrationManifest.SlotHero, "unit_volume.hex.radius_1", LegacyIdMigrationManifest.ActionSpearThrustR1);
            AssertProfile("Enemy", LegacyIdMigrationManifest.SlotEnemy, "unit_volume.hex.radius_2", LegacyIdMigrationManifest.ActionSpearThrustR2);

            var oldProduction = definition.PriorReplayDefinition;
            Assert.That(oldProduction.RulesVersion, Is.EqualTo(definition.RulesVersion));
            Assert.That(oldProduction.BattleDefinitionHashValue, Is.Not.EqualTo(definition.BattleDefinitionHashValue));
            using (var historical = ProductionBattleComposition.Create(oldProduction, seed.EncounterId, seed.RuntimeInputs))
            using (var stream = new MemoryStream())
            {
                ReplayFile.Save(stream, new ReplayRecorder(historical).BuildReplay());
                stream.Position = 0;
                ReplayFile.Load(stream, definition, out var matched);
                Assert.That(matched, Is.SameAs(oldProduction));
            }
            var prior = oldProduction.PriorReplayDefinition;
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

            void AssertProfile(string asset, string slotId, string volumeId, string thrust)
            {
                var profile = Resources.Load<BattleUnitProfile>("BattleUnits/" + asset);
                Assert.That(profile, Is.Not.Null);
                Assert.That(profile.SkillSet, Is.Not.Null);
                var slot = encounter.Slots.Single(value => value.SlotId.Value == slotId);
                var unit = definition.FindUnit(slot.DefinitionId);
                Assert.That(unit.UnitDefinitionId.Value, Is.EqualTo(profile.DefinitionId));
                Assert.That(unit.VolumeSpecId.Value, Is.EqualTo(volumeId));
                Assert.That(unit.ActionSetId.Value, Does.StartWith("action_set.authored."));
                Assert.That(definition.FindActionSet(unit.ActionSetId).ActionSpecIds, Does.Contain(new ActionSpecId(thrust)));
            }
        }

        [UnityTest] public IEnumerator EditingPlayerProfileChangesTheMainSlotBodyAndSkills()
        {
            yield return LoadMainScene();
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
                changed.HitPoints = 61;
                hero.Profile = changed;
                rosterField.SetValue(source, roster);
                sourceSlot.SetValue(Bootstrap, source);
                Assert.That(Bootstrap.StartBattle(BattleRuntimeMode.New), Is.True, Bootstrap.StartupRejection);
                var seed = ((IBattleSimulationSource)source).BuildSeed();
                var encounter = seed.Definition.FindEncounter(seed.EncounterId);
                Assert.That(encounter.Slots.Count, Is.EqualTo(2));
                var player = seed.Definition.FindUnit(encounter.Slots.Single(slot => slot.SlotId.Value == hero.SlotId).DefinitionId);
                Assert.That(player.InitialHealth, Is.EqualTo(61));
                Assert.That(player.VolumeSpecId.Value, Is.EqualTo("unit_volume.hex.radius_3"));
                var actions = seed.Definition.FindActionSet(player.ActionSetId).ActionSpecIds;
                Assert.That(actions, Does.Contain(new ActionSpecId("action.spear_thrust.authored.starter.unit_volume.hex.radius_3")));
                Assert.That(actions.Contains(new ActionSpecId(LegacyIdMigrationManifest.ActionSpearThrustR1)), Is.False);
            }
            finally
            {
                Bootstrap.StopBattle("authored-roster-complete"); Bootstrap.ReleaseBattle();
                Object.DestroyImmediate(changed);
            }
        }
    }
}
