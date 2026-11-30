using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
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
using UnityEngine;
using UnityEngine.TestTools;

namespace ProjectHero.Tests.PlayMode
{
    public sealed class Task11ProductionSceneTests : ProductionRuntimeTestBase
    {
        protected override bool UseLegacyComparisonScene => false;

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
