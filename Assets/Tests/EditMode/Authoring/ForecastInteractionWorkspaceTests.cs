using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ProjectHero.Logic;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Damage;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Factions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Interactions;
using ProjectHero.Logic.Movement;
using ProjectHero.Logic.Simulation;
using ProjectHero.Logic.Snapshots;
using ProjectHero.Logic.Turns;
using ProjectHero.Logic.Units;
using ProjectHero.Logic.Resources;

namespace ProjectHero.Authoring.Tests
{
    public sealed class ForecastInteractionWorkspaceTests
    {
        private static StagedResolutionContext DefenseContext(ActionType defense, bool ineffective = false,
            bool committed = true, bool undodgeable = false, bool reverse = false, int attacks = 1,
            bool clash = false, bool beforeCovered = true, int passive = 0, bool separated = false,
            Action<ConflictGraphInput> capture = null)
        {
            var definition = BattleDefinitionFixture.Definition;
            var defender = new UnitId(2);
            var intents = new List<CombatIntent>(); var facts = new List<InteractionPlanFacts>();
            var specs = new List<PlanSpecEntry>();
            var pattern = new AttackPatternSpec(new AttackPatternId("attack.pattern.t08.staged"),
                Enumerable.Range(0, 12).Select(f => new DirectionalTriangleSet((GridDirection)f,
                    new[] { new TrianglePoint(9, 0, 1) })).ToArray());
            for (int i = 0; i < attacks; i++)
            {
                var p = new ActionPlanId(i + 1); var u = new UnitId(i == 0 ? 1 : 4);
                var dir = clash && i > 0 ? GridDirection.West : GridDirection.East;
                intents.Add(CombatIntentFactory.Create(new AttackIntentRequest(p, new ActionSpecId("action.t08.staged.attack"),
                    u, TargetPolicy.PrimaryTargetOnly, defender, TargetRelationMask.Hostile,
                    ineffective ? AttackTagMask.Dodgeable : undodgeable ? AttackTagMask.Blockable : AttackTagMask.Blockable | AttackTagMask.Dodgeable,
                    dir, pattern, new GridPoint(separated && i > 0 ? -40 : 0, 0), 11, 6, i + 1,
                    new[] { new DamageComponentSpec(DamageChannels.PhysicalBlunt, 10f, ineffective
                        ? DamageTagMask.BypassActionResistance : DamageTagMask.Blockable | DamageTagMask.Guardable) },
                    MomentumPacket.Require(dir, 100, ImpactProfiles.Blunt), 0, null)));
                facts.Add(new InteractionPlanFacts(p, u, ActionType.Attack, 1, 13, 11, 0, defender, false));
                specs.Add(new PlanSpecEntry(p, "action.t08.staged.attack"));
            }
            var defensePlan = new ActionPlanId(10);
            facts.Add(new InteractionPlanFacts(defensePlan, defender, defense,
                defense == ActionType.Guard ? 10 : 1, defense == ActionType.Guard ? 12 : 15, 0, 11, null, false));
            specs.Add(new PlanSpecEntry(defensePlan, "action.t08.staged.defense"));
            var before = new[] { new UnitOccupancy(new UnitId(1), new[] { new TrianglePoint(3, 0, 1) }, default),
                new UnitOccupancy(defender, new[] { new TrianglePoint(9, beforeCovered ? 0 : 4, 1) }, default),
                new UnitOccupancy(new UnitId(4), new[] { new TrianglePoint(25, 0, 1) }, default) };
            var after = before.Select(u => u.UnitId == defender && committed && defense == ActionType.Dodge
                ? new UnitOccupancy(defender, new[] { new TrianglePoint(9, 2, 1) }, default) : u).ToArray();
            var resolver = new FactionRelationResolver(definition.FactionModel,
                new Dictionary<UnitId, FactionId> { { new UnitId(1), FactionIds.Hero },
                    { defender, FactionIds.Monster }, { new UnitId(4), FactionIds.Hero } });
            if (reverse) { intents.Reverse(); facts.Reverse(); specs.Reverse(); Array.Reverse(before); Array.Reverse(after); }
            var input = new ConflictGraphInput(11, intents, facts, before, after, resolver);
            capture?.Invoke(input);
            var graph = ConflictGraphBuilder.Build(input);
            var dodgeReport = defense != ActionType.Dodge ? DodgeCommitReport.Empty(11)
                : new DodgeCommitReport(11, DodgeSpaceSnapshot.Empty,
                    committed ? new[] { new DodgeCommitResult(defensePlan, new ReactionOpportunityId(1), defender,
                        new GridPoint(6, 0), new GridPoint(6, 2), true, null, ActionTerminationReason.None, 11) }
                        : Array.Empty<DodgeCommitResult>(), DodgeSpaceSnapshot.Empty);
            var units = Enumerable.Range(0, 2).Select(i => new UnitSnapshot(i + 1, definition.Units[i].UnitDefinitionId.Value,
                i == 1 ? FactionIds.Monster.Value : FactionIds.Hero.Value,
                0, 0, 0, 2000 * 1024, true, 0, 0, CanReceiveDirectHit: true)).ToArray();
            var defs = definition.Units.Select(u => u with { BaseDamageResistanceQ10 =
                new Dictionary<DamageChannelId, int> { { DamageChannels.PhysicalBlunt, passive } } }).ToArray();
            return new StagedResolutionContext(graph, null, 0, facts, before, after, dodgeReport, units, defs, specs,
                new[] { new BlockPayloadEntry("action.t08.staged.defense", new BlockPayloadSpec(DefenseTagMask.Blockable)) },
                new[] { new GuardPayloadEntry("action.t08.staged.defense", new GuardPayloadSpec(
                    new Dictionary<DamageChannelId, int> { { DamageChannels.PhysicalBlunt, 512 } }, 512, DefenseTagMask.Guardable)) },
                new MomentumClashQuota(InteractionCodes.CONFLICT_GROUP_LIMIT_EXCEEDED, 256, 32640));
        }

        private static string Serialize(StagedConflictResolution result)
            => ProjectHero.Logic.Replay.ReplayEventComparison.CanonicalValue(result);

        [Test]
        public void DecisionWorkspaceResetsDefenseAndClashStateWithoutMutatingPreviousResults()
        {
            var contexts = new[]
            {
                DefenseContext(ActionType.Dodge, attacks: 2),
                DefenseContext(ActionType.Dodge, committed: false),
                DefenseContext(ActionType.Block, attacks: 2, reverse: true),
                DefenseContext(ActionType.Guard, passive: 512),
                DefenseContext(ActionType.Dodge, undodgeable: true, attacks: 2, clash: true),
                DefenseContext(ActionType.Dodge, beforeCovered: false),
                DefenseContext(ActionType.Block, ineffective: true),
                DefenseContext(ActionType.Dodge, attacks: 2, reverse: true)
            };
            var workspace = new ForecastInteractionWorkspace();
            var results = new List<StagedConflictResolution>();
            foreach (var context in contexts)
            {
                using var lease = workspace.Enter();
                results.Add(StagedConflictResolver.Resolve(context, lease.Workspace));
            }
            for (int i = 0; i < contexts.Length; i++)
                Assert.That(Serialize(results[i]), Is.EqualTo(Serialize(StagedConflictResolver.Resolve(contexts[i]))));
        }

        [Test]
        public void DecisionWorkspaceIsolatesNestedCallsAndIndependentDecisions()
        {
            var first = new ForecastInteractionWorkspace();
            var second = new ForecastInteractionWorkspace();
            using var outer = first.Enter();
            var context = DefenseContext(ActionType.Block, attacks: 2);
            StagedConflictResolver.Resolve(context, outer.Workspace);
            Assert.That(first.BlockedKeys, Is.Not.Empty);
            using (var nested = first.Enter())
            using (var independent = second.Enter())
            {
                Assert.That(nested.Workspace, Is.Null);
                Assert.That(independent.Workspace, Is.SameAs(second));
                var dodge = DefenseContext(ActionType.Dodge);
                Assert.That(Serialize(StagedConflictResolver.Resolve(dodge, nested.Workspace)),
                    Is.EqualTo(Serialize(StagedConflictResolver.Resolve(dodge, independent.Workspace))));
            }
            Assert.That(first.BlockedKeys, Is.Not.Empty);
            Assert.That(first.DodgedKeys, Is.Empty);
            using var stillNested = first.Enter();
            Assert.That(stillNested.Workspace, Is.Null);
        }

        [Test]
        public void DecisionWorkspaceRecoversFromPartiallyIndexedInvalidPlan()
        {
            var workspace = new ForecastInteractionWorkspace();
            var valid = DefenseContext(ActionType.Block);
            var duplicate = new StagedResolutionContext(valid.Graph, null, 0,
                new[] { valid.Plans[0], valid.Plans[0] }, null, null, null, null, null, null, null, null, valid.ClashQuota);
            Assert.Throws<LogicDefinitionException>(() =>
            {
                using var lease = workspace.Enter();
                StagedConflictResolver.Resolve(duplicate, lease.Workspace);
            });
            using var next = workspace.Enter();
            Assert.That(next.Workspace, Is.SameAs(workspace));
            Assert.That(Serialize(StagedConflictResolver.Resolve(valid, next.Workspace)),
                Is.EqualTo(Serialize(StagedConflictResolver.Resolve(valid))));
        }

        [Test]
        public void ForecastLedgerCopiesIsolateLazyReservationsAndThresholdClaims()
        {
            var owner = new UnitId(1);
            var target = new UnitId(2);
            var plan = new ActionPlanId(7);
            AdrenalineLedger Create() => new AdrenalineLedger(owner, AdrenalineRules.FrozenV1);
            var source = Create();
            var empty = Create();
            source.CopyPublicFactsTo(empty);
            Assert.That(empty.BuildReservationSnapshots(), Is.Empty);
            Assert.That(empty.BuildDealtThresholdClaims(), Is.Null);
            Assert.That(source.ClaimDamageDealt(target, 100, 50, 100), Is.EqualTo(1));
            Assert.That(source.TryReserveForReaction(plan, 1), Is.Null);
            var first = Create();
            var second = Create();
            source.CopyPublicFactsTo(first);
            source.CopyPublicFactsTo(second);
            first.ReleaseForSourceThreatCancelled(plan);
            Assert.That(first.ReservationCount, Is.Zero);
            Assert.That(first.ClaimDamageDealt(target, 100, 50, 100), Is.Zero);
            Assert.That(first.ClaimDamageDealt(target, 50, 0, 100), Is.EqualTo(1));
            foreach (var ledger in new[] { source, second })
            {
                Assert.That(ledger.ReservationCount, Is.EqualTo(1));
                Assert.That(ledger.ClaimDamageDealt(target, 50, 0, 100), Is.EqualTo(1));
            }
            Assert.That(empty.ReservationCount, Is.Zero);
            Assert.That(empty.BuildDealtThresholdClaims(), Is.Null);
        }

        [Test]
        public void DecisionWorkspaceRetainsEarlierGraphsAcrossResizeAndDodge()
        {
            var workspace = new ForecastInteractionWorkspace();
            var inputs = new List<ConflictGraphInput>();
            DefenseContext(ActionType.Guard, capture: inputs.Add);
            DefenseContext(ActionType.Dodge, attacks: 2, reverse: true, capture: inputs.Add);
            var disjoint = DefenseContext(ActionType.Block, attacks: 2, separated: true, capture: inputs.Add);
            Assert.That(disjoint.Graph.Groups.Count, Is.EqualTo(2));
            DefenseContext(ActionType.Block, attacks: 2, capture: inputs.Add);
            var single = inputs[0];
            var same = new ConflictGraphInput(11, single.FrozenIntents, single.Plans,
                single.UnitsBefore, single.UnitsBefore, single.Factions);
            inputs.Add(new ConflictGraphInput(11, Array.Empty<CombatIntent>(), Array.Empty<InteractionPlanFacts>(),
                Array.Empty<UnitOccupancy>(), Array.Empty<UnitOccupancy>(), single.Factions));
            inputs.Add(same);
            inputs.Add(inputs[2]);
            inputs.Add(inputs[1]);
            inputs.Add(single);
            var graphs = new List<ConflictGraph>();
            foreach (var input in inputs)
            {
                using var lease = workspace.Enter();
                Assert.That(lease.Workspace, Is.SameAs(workspace));
                Assert.That(ConflictGraphBuilder.TryBuild(input, out var graph, lease.Workspace).Succeeded, Is.True);
                graphs.Add(graph);
            }
            // Delay the first read so cached serialization cannot hide overwritten members.
            for (int i = 0; i < inputs.Count; i++)
                Assert.That(graphs[i].CanonicalText, Is.EqualTo(ConflictGraphBuilder.Build(inputs[i]).CanonicalText));
        }
    }
}
