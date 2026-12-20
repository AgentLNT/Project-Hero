using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NUnit.Framework;
using ProjectHero.Authoring.Compatibility;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Simulation;
using ProjectHero.Logic.Turns;

namespace ProjectHero.Authoring.Tests
{
    public sealed class InitiativeRoundTests
    {
        [Test]
        public void ChoosesTwoTriadsOverTheCheapestSingleTriadAndKeepsPreviousTies()
        {
            var units = new[] {0, 6, 8, 10, 14, 16}.Select((x, i) =>
                new InitiativeMember(i + 1, new GridPoint(x, 0), i + 1)).ToArray();
            var round = InitiativeRounds.Build(units, 8);
            Assert.That(round.Groups.Select(g => string.Join(",", g.Members)), Is.EqualTo(new[] {"6,5,4", "3,2,1"}));
            var tied = units.Select(u => u with { Anchor = new GridPoint(0, 0) }).ToArray();
            var previous = new InitiativeRound(4, new[] { new InitiativeGroup(new long[]{1,4,5}, 0),
                new InitiativeGroup(new long[]{2,3,6}, 0) });
            var retained = InitiativeRounds.Build(tied.Reverse(), 8, previous);
            Assert.That(retained.Groups.Select(g => string.Join(",", g.Members)), Is.EqualTo(new[] {"6,3,2", "5,4,1"}));
        }

        [Test]
        public void MovePreviewReportsOnlyChangedUnitsAndRespectsNextRoundLocks()
        {
            var members = new[]
            {
                new InitiativeMember(1, new GridPoint(0, 0), 5),
                new InitiativeMember(2, new GridPoint(2, 0), 2),
                new InitiativeMember(3, new GridPoint(4, 0), 1),
                new InitiativeMember(4, new GridPoint(20, 0), 4)
            };
            var round = InitiativeRounds.Build(members, 8);
            var preview = new InitiativeMovePreview(members, 8, round, Array.Empty<FormationLock>());
            var destination = new GridPoint(1, 1);
            Assert.That(preview.ChangesFor(4, destination), Is.EqualTo(new[]
            {
                new InitiativeChange(2, false), new InitiativeChange(3, false), new InitiativeChange(4, true)
            }));
            Assert.That(preview.ChangesFor(4, members[3].Anchor), Is.Empty);
            var locked = new FormationLock(round.Groups[0], 0, round.Number + 1);
            Assert.That(new InitiativeMovePreview(members, 8, round, new[] { locked }).ChangesFor(4, destination), Is.Empty);
        }

        [Test]
        public void DenseTwelveUnitSolveTiming()
        {
            var units = Enumerable.Range(0, 12).Select(i => new InitiativeMember(i + 1,
                new GridPoint(2 * (i % 3), 2 * (i / 3)), i % 5 + 1)).ToArray();
            var samples = new double[200];
            var timer = new Stopwatch();
            for (int i = -16; i < samples.Length; i++)
            {
                timer.Restart();
                var round = InitiativeRounds.Build(units, 8);
                timer.Stop();
                Assert.That(round.Groups.Count, Is.EqualTo(4));
                if (i >= 0) samples[i] = timer.Elapsed.TotalMilliseconds;
            }
            Array.Sort(samples);
            TestContext.WriteLine($"12 units, 200 solves: median {samples[99]:F3} ms, P99 {samples[197]:F3} ms, max {samples.Last():F3} ms");
        }

        [TestCase("knockdown")]
        [TestCase("simultaneous")]
        [TestCase("wall")]
        [TestCase("window")]
        public void CommittedDodgeForecastKeepsControlAndMotionBoundaries(string scenario)
        {
            var definition = CreateDefinition();
            var encounter = definition.Encounters.Single();
            if (scenario == "wall")
            {
                var slot = encounter.Slots.OrderBy(s => s.InitialPosition.X).First();
                var directions = definition.FindVolume(definition.FindUnit(slot.DefinitionId).VolumeSpecId).Directions;
                var occupied = VolumeFootprint.ResolveCells(directions, slot.InitialPosition, slot.InitialFacing);
                var wallPoint = VolumeFootprint.ResolveCells(directions, new GridPoint(-6, 0), slot.InitialFacing)
                    .Except(occupied).OrderBy(point => point.X).First();
                encounter = encounter with { StaticWalls = new[] { wallPoint } };
                definition = definition with { Encounters = new[] { encounter } };
            }
            using var live = ProductionBattleComposition.Create(definition, encounter.EncounterId, new BattleRuntimeInputs(1, 0));
            live.Step(0, live.CommandIngress.FreezeTick(0));
            using var reference = live.CopyAiDefenseBoundary();
            using var fork = live.CopyAiDefenseBoundary();
            var left = new UnitId(live.CurrentSnapshot.Units.OrderBy(u => u.X).First().UnitId);
            var right = new UnitId(live.CurrentSnapshot.Units.OrderBy(u => u.X).Last().UnitId);
            // Seed the isolated copies at a post-impact boundary. The actual displacement solver,
            // wall collision, segment expiry and window transitions run during the steps below.
            foreach (var world in new[] { reference, fork })
            {
                if (scenario == "knockdown" || scenario == "window")
                {
                    int segment = scenario == "window" ? 12 : 5;
                    Assert.That(world.FindUnitStateMachine(left).StartScalarKnockdown(20, 10,
                        new ScalarImpactRules(segment, 2), world.Tick).Applied, Is.True);
                }
                else
                {
                    var states = (System.Collections.IDictionary)typeof(BattleSimulation).GetField("_unitsById",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(world);
                    void Push(UnitId id, GridDirection direction)
                    {
                        var row = states[id.Value];
                        row.GetType().GetField("ForcedMotion").SetValue(row,
                            new ForcedDisplacementMotion(direction, 10, 10, 5, 5, id.Value, new ActionPlanId(id.Value)));
                    }
                    Push(left, GridDirection.West);
                    if (scenario == "simultaneous") Push(right, GridDirection.East);
                }
            }
            var visited = new HashSet<long>();
            bool wall = false;
            while (fork.Tick < 25)
            {
                if (fork.Tick == 0)
                {
                    fork.SkipQuietForecastTicks(25, keepObservationTick: true, settledBranch: true);
                    Assert.That(fork.Tick, Is.Zero, "A reply observer must retain the intermediate ticks.");
                    fork.SkipQuietForecastTicks(25, keepObservationTick: false);
                    Assert.That(fork.Tick, Is.Zero, "Ordinary branches must retain the intermediate ticks.");
                }
                fork.SkipQuietForecastTicks(25, keepObservationTick: false, settledBranch: true);
                // The manually seeded knockdown still has its transition event to deliver.
                bool transition = scenario == "window" || scenario == "knockdown";
                if (reference.Tick == 0 && transition)
                    Assert.That(fork.Tick, Is.Zero);
                if (reference.Tick == (transition ? 1 : 0))
                    Assert.That(fork.Tick, Is.EqualTo(scenario == "window" ? 10 : 4));
                var actual = fork.StepForecast(true);
                visited.Add(fork.Tick);
                while (reference.Tick < fork.Tick)
                {
                    long tick = reference.Tick + 1;
                    var expected = reference.Step(tick, reference.CommandIngress.FreezeTick(tick));
                    if (tick < fork.Tick)
                        Assert.That(expected.Events.Events, Is.Empty, $"Skipped event at {tick}");
                    else
                        Assert.That(actual.Events.Events.Select(e => ProjectHero.Logic.Replay.ReplayEventComparison.Canonical(e)),
                            Is.EqualTo(expected.Events.Events.Select(e => ProjectHero.Logic.Replay.ReplayEventComparison.Canonical(e))));
                }
                wall |= actual.Events.Events.Any(e => e is ProjectHero.Logic.Events.WallContactEvent);
                Assert.That(fork.CurrentSnapshot.ComputeHash(), Is.EqualTo(reference.CurrentSnapshot.ComputeHash()), $"Tick {fork.Tick}");
                if (fork.Tick == 5 && scenario == "simultaneous")
                    Assert.That(fork.CurrentSnapshot.Units.Count(u => Math.Abs(u.X) > 4), Is.EqualTo(2));
            }
            Assert.That(wall, Is.EqualTo(scenario == "wall"));
            Assert.That(visited, Is.SupersetOf(new long[] { 11, 12, 23, 24 }));
            if (scenario != "window") Assert.That(visited.Contains(5), Is.True);
            if (scenario == "knockdown") Assert.That(visited.Contains(10), Is.True);
        }

        [TestCase("duel")]
        [TestCase("triad")]
        [TestCase("speed")]
        [TestCase("spawnBefore")]
        [TestCase("spawnAfter")]
        public void ForecastScheduleForkMatchesFreshScheduleAcrossRounds(string scenario)
        {
            var definition = CreateDefinition(withAi: true);
            var encounter = definition.Encounters.Single();
            var source = encounter.Slots[0];
            if (scenario == "triad")
            {
                var extra = source with { SlotId = new EncounterSlotId("reserve"), InitialPosition = new GridPoint(0, 0) };
                encounter = encounter with
                {
                    Slots = encounter.Slots.Append(extra).ToArray(),
                    Controllers = encounter.Controllers.Select(c => c.ControlledSlots.Contains(source.SlotId)
                        ? c with { ControlledSlots = c.ControlledSlots.Append(extra.SlotId).ToArray() } : c).ToArray()
                };
            }
            if (scenario == "speed") encounter = encounter with { FormationRadius = 0 };
            if (scenario == "spawnBefore" || scenario == "spawnAfter")
                encounter = encounter with { DynamicSpawns = new[] { new DynamicUnitSpawnDefinition("reinforcement",
                    2, source.SlotId, source.DefinitionId, new GridPoint(0, 0), source.InitialFacing,
                    DynamicSpawnFactionPolicy.InheritSource()) } };
            definition = definition with { Encounters = new[] { encounter } };
            var inputs = new BattleRuntimeInputs(1, 0);
            var schedule = new ProductionBattleComposition(definition, encounter.EncounterId, inputs);
            using var live = BattleSimulation.Create(definition, encounter.EncounterId, inputs,
                new BattleSimulationAssembly(turnWindowSchedule: schedule));
            schedule.Attach(live);
            Assert.That(schedule.AiControllers, Is.Not.Empty);
            void Advance(BattleSimulation world)
            {
                long tick = world.Tick + 1;
                world.Step(tick, world.CommandIngress.FreezeTick(tick));
            }
            Advance(live);
            if (scenario == "duel" || scenario == "triad")
            {
                var actor = live.CurrentTurnWindow.OwnerUnitId;
                var target = new UnitId(live.CurrentSnapshot.Units.First(u => u.UnitId != actor.Value).UnitId);
                live.AdrenalineLedgerOf(actor).ClaimDamageReceived(100, 74, 100);
                var kind = scenario == "duel" ? WindowCommandKind.Challenge : WindowCommandKind.ForceFormation;
                Assert.That(schedule.LockFormation(new WindowCommandPayload(kind, actor, target),
                    live.CurrentTurnWindow.WindowId), Is.Null);
                Advance(live);
            }
            if (scenario == "spawnAfter") while (live.Tick < 3) Advance(live);

            // The live-to-public sanitizer always reconstructs the schedule from the definition.
            using var reference = live.CopyAiDefenseBoundary();
            using var parent = live.CopyAiDefenseBoundary();
            using var fork = parent.CopyAiDefenseBoundary();
            using var sibling = parent.CopyAiDefenseBoundary();
            var frozen = parent.CurrentSnapshot.ComputeHash();
            Assert.That(fork.CurrentSnapshot.ComputeHash(), Is.EqualTo(reference.CurrentSnapshot.ComputeHash()));
            bool sawPartner = false;
            var owners = new HashSet<long>();
            while (fork.Tick < 62)
            {
                Advance(reference);
                Advance(fork);
                Assert.That(fork.CurrentSnapshot.ComputeHash(), Is.EqualTo(reference.CurrentSnapshot.ComputeHash()),
                    $"fork diverged at {fork.Tick}");
                if (fork.CurrentTurnWindow == null) continue;
                owners.Add(fork.CurrentTurnWindow.OwnerUnitId.Value);
                sawPartner |= fork.CurrentTurnWindow.Partner.IsValid;
            }
            Assert.That(sawPartner, Is.EqualTo(scenario == "duel"));
            Assert.That(owners.Count, Is.EqualTo(scenario is "duel" or "speed" ? 2 : 3));
            if (scenario != "speed") Assert.That(fork.CurrentSnapshot.WindowManager.Round.Number, Is.GreaterThan(1));
            Assert.That(parent.CurrentSnapshot.ComputeHash(), Is.EqualTo(frozen));
            while (sibling.Tick < fork.Tick) Advance(sibling);
            Assert.That(sibling.CurrentSnapshot.ComputeHash(), Is.EqualTo(fork.CurrentSnapshot.ComputeHash()));
        }

        private static BattleDefinition CreateDefinition(bool tied = false, bool withAi = false)
        {
            var stats = new LegacyUnitStatInputs(10, 10, 10, 10, 0, 0, false);
            var baseDef = BattleDefinitionBuilder.BuildScalarImpactBattleDefinition(new LegacyBattleUnitSource(stats, stats),
                Array.Empty<GridPoint>(), BattleDefinitionBuilder.MainBattleTempo.Action24Move20, new ScalarImpactRules()).Definition;
            var encounter = baseDef.Encounters.Single();
            var slots = encounter.Slots.Select((s,i) => s with { InitialPosition = new GridPoint(8 * i - 4, 0) }).ToArray();
            var controllers = encounter.Controllers.Select(c => withAi ? c : c with { SourceKind = CommandSourceKind.Player }).ToArray();
            encounter = encounter with { Slots = slots, FormationRadius = 8, Controllers = controllers, UseTriangleOccupancy = true,
                TurnSubmission = encounter.TurnSubmission with { WindowDurationTicks = 12 } };
            return baseDef with { Encounters = new[]{encounter},
                Units = baseDef.Units.Select(u => u with { VolumeSpecId = baseDef.FindUnit(slots.Single(s => s.SlotId.Value == "hero").DefinitionId).VolumeSpecId,
                    BaseInitiative = tied || u.UnitDefinitionId == slots[0].DefinitionId ? 4 : 2 }).ToArray() };
        }

        [Test]
        public void IdleProjectionWaitsForDeathResolutionThenMatchesTwoMoreRounds()
        {
            var definition = CreateDefinition();
            var encounter = definition.Encounters.Single();
            var source = encounter.Slots[0];
            var extra = source with { SlotId = new EncounterSlotId("reserve"), InitialPosition = new GridPoint(0, 0) };
            encounter = encounter with {
                Slots = encounter.Slots.Append(extra).ToArray(),
                Controllers = encounter.Controllers.Select(c => c.ControlledSlots.Contains(source.SlotId)
                    ? c with { ControlledSlots = c.ControlledSlots.Append(extra.SlotId).ToArray() } : c).ToArray()
            };
            definition = definition with { Encounters = new[] { encounter } };
            using var sim = ProductionBattleComposition.Create(definition, encounter.EncounterId, new BattleRuntimeInputs(1, 0));
            void Step() { long tick = sim.Tick + 1; sim.Step(tick, sim.CommandIngress.FreezeTick(tick)); }
            Step();
            var casualty = sim.CurrentSnapshot.Units.Single(u => u.X == 0);
            ((IResolutionDamageApplier)sim).ApplyDamageQ10(new UnitId(casualty.UnitId), casualty.HealthQ10);
            Assert.That(sim.CanProjectIdleWindows, Is.False);
            Step();
            Assert.That(sim.CurrentSnapshot.Units.Single(u => u.UnitId == casualty.UnitId).IsAlive, Is.False);
            Assert.That(sim.CanProjectIdleWindows, Is.True);
            var decision = sim.DecisionSnapshotFor(encounter.Controllers[0].ControllerId);
            using var forecast = sim.CreateAiForecast(decision);
            const int ticks = 60;
            var projected = forecast.Evaluate(null, new ProjectHero.Logic.AI.AiForecastSettings(ticks));
            for (int i = 0; i < ticks; i++) Step();
            Assert.That(sim.CurrentSnapshot.WindowManager.Round.Number, Is.GreaterThanOrEqualTo(3));
            Assert.That(projected.Units, Is.EqualTo(sim.CurrentSnapshot.Units));
        }

        [Test]
        public void ReinforcementsJoinNextRoundAndFirstLockKeepsTheNearestTwo()
        {
            var definition = CreateDefinition();
            var encounter = definition.Encounters.Single();
            var source = encounter.Slots[0];
            DynamicUnitSpawnDefinition Spawn(string name, int x, int y) => new(name, 1, source.SlotId,
                source.DefinitionId, new GridPoint(x, y), source.InitialFacing, DynamicSpawnFactionPolicy.InheritSource());
            encounter = encounter with { DynamicSpawns = new[] { Spawn("left", -4, 4), Spawn("middle", 0, 0) } };
            definition = definition with { Encounters = new[] { encounter } };
            using var sim = ProductionBattleComposition.Create(definition, encounter.EncounterId, new BattleRuntimeInputs(1, 0));
            void Step() { long t = sim.Tick + 1; sim.Step(t, sim.CommandIngress.FreezeTick(t)); }
            Step();
            var actor = sim.CurrentTurnWindow.OwnerUnitId;
            var target = new UnitId(sim.CurrentSnapshot.Units.Single(u => u.UnitId != actor.Value).UnitId);
            Step();
            Assert.That(sim.CurrentSnapshot.Units.Count, Is.EqualTo(4));
            var initial = sim.CurrentSnapshot.WindowManager.Round;
            Assert.That(initial.Groups.SelectMany(g => g.Members).Count(), Is.EqualTo(2));
            var controller = encounter.Controllers.Single(c => sim.CommandAuthority.CanControl(c.ControllerId, actor));
            var entry = sim.CommandIngress.FindEntry(controller.ControllerId);
            var scope = new WindowCommandScope(sim.CurrentTurnWindow.WindowId);
            sim.AdrenalineLedgerOf(actor).ClaimDamageReceived(100, 74, 100);
            Assert.That(entry.SubmitAtDefaultTick(scope, new WindowCommandPayload(WindowCommandKind.ForceFormation, actor)), Is.Null);
            Assert.That(entry.SubmitAtDefaultTick(scope, new WindowCommandPayload(WindowCommandKind.Challenge, actor, target)), Is.Null);
            Step();
            var locked = sim.CurrentSnapshot.WindowManager.FormationLocks.Single().Group;
            Assert.That(locked.Members, Is.EquivalentTo(sim.CurrentSnapshot.Units.Select(u => u.UnitId).Where(id => id != target.Value)));
            Assert.That(sim.AdrenalineLedgerOf(actor).AvailableAdrenaline, Is.EqualTo(1));
            while (sim.Tick < 24) Step();
            var next = sim.CurrentSnapshot.WindowManager.Round;
            Assert.That(next.Number, Is.EqualTo(initial.Number + 1));
            Assert.That(next.Groups[0].Members, Is.EquivalentTo(locked.Members));
            Assert.That(next.Groups[1].Members, Is.EqualTo(new[] { target.Value }));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DuelWithAiPreparesAtFrozenBoundaryAndSealsBothOnResume(bool playerFirst)
        {
            var definition = CreateDefinition(withAi: true);
            var encounter = definition.Encounters.Single();
            var controller = encounter.Controllers.Single(c => c.SourceKind == CommandSourceKind.Player);
            var hero = encounter.Slots.Single(s => controller.ControlledSlots.Contains(s.SlotId));
            definition = definition with { Units = definition.Units.Select(u => u with
                { BaseInitiative = (u.UnitDefinitionId == hero.DefinitionId) == playerFirst ? 4 : 2 }).ToArray() };
            using var sim = ProductionBattleComposition.Create(definition, encounter.EncounterId, new BattleRuntimeInputs(1, 0));
            void Step() { long t = sim.Tick + 1; sim.Step(t, sim.CommandIngress.FreezeTick(t)); }
            Step();
            var player = sim.DecisionSnapshotFor(controller.ControllerId).ControlledUnitIds.Single();
            var ai = new UnitId(sim.CurrentSnapshot.Units.Single(u => u.UnitId != player.Value).UnitId);
            while (sim.Tick < 12 && sim.CurrentTurnWindow?.OwnerUnitId != player) Step();
            sim.AdrenalineLedgerOf(player).ClaimDamageReceived(100, 74, 100);
            var entry = sim.CommandIngress.FindEntry(controller.ControllerId);
            Assert.That(entry.SubmitAtDefaultTick(new WindowCommandScope(sim.CurrentTurnWindow.WindowId),
                new WindowCommandPayload(WindowCommandKind.Challenge, player, ai)), Is.Null);
            while (sim.Tick < 24) Step();
            var window = sim.CurrentTurnWindow;
            Assert.That(window.Owns(player) && window.Owns(ai), Is.True);
            Assert.That(window.IsSealed(ai), Is.EqualTo(playerFirst));
            var request = new CommandRequest(25, new WindowCommandScope(window.WindowId),
                new WindowCommandPayload(WindowCommandKind.CommitDuel, player));
            Assert.That(sim.PrepareDuelCommit(controller.ControllerId, request), Is.Null);
            Assert.That(sim.Tick, Is.EqualTo(24));
            Assert.That(window.IsSealed(player), Is.False);
            Assert.That(entry.SubmitAtDefaultTick(request.Scope, request.Payload), Is.Null);
            Step();
            Assert.That(window.IsSealed(player) && window.IsSealed(ai), Is.True);
        }

        [TestCase(23, true, false, 1)]
        [TestCase(2, false, false, 0)]
        [TestCase(2, true, true, 0)]
        [TestCase(24, true, false, 0)]
        [TestCase(25, true, false, 0)]
        public void OnlySurvivorOfThirdPartyKillBeforeOpeningReceivesFee(int deathTick, bool thirdParty, bool mutual, int expected)
        {
            var definition = CreateDefinition();
            var encounter = definition.Encounters.Single();
            var inputs = new BattleRuntimeInputs(1, 0);
            var schedule = new ProductionBattleComposition(definition, encounter.EncounterId, inputs);
            using var sim = BattleSimulation.Create(definition, encounter.EncounterId, inputs, schedule.Assembly);
            schedule.Attach(sim);
            void Step() { long t = sim.Tick + 1; sim.Step(t, sim.CommandIngress.FreezeTick(t)); }
            Step();
            var actor = sim.CurrentTurnWindow.OwnerUnitId;
            var target = new UnitId(sim.CurrentSnapshot.Units.Single(u => u.UnitId != actor.Value).UnitId);
            sim.AdrenalineLedgerOf(actor).ClaimDamageReceived(100, 74, 100);
            Assert.That(schedule.LockFormation(new WindowCommandPayload(WindowCommandKind.Challenge, actor, target),
                sim.CurrentTurnWindow.WindowId), Is.Null);
            while (sim.Tick < deathTick - 1) Step();
            var opening = schedule.DuelDueAtOpen(deathTick);
            Assert.That(opening != null, Is.EqualTo(deathTick == 24));
            Assert.That(sim.LogicGrid.UnregisterUnit(target), Is.Null);
            var sources = new Dictionary<long, UnitId> { [target.Value] = thirdParty ? new UnitId(99) : actor };
            schedule.ResolveDeaths(sources, opening);
            if (mutual) Assert.That(sim.LogicGrid.UnregisterUnit(actor), Is.Null);
            sim.SettleCancelledChallenges();
            sim.SettleCancelledChallenges();
            Assert.That(sim.AdrenalineLedgerOf(actor).AvailableAdrenaline, Is.EqualTo(expected));
            Assert.That(schedule.Locks, Is.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ChallengeChargesOnceAndRevealsOnlyToEntitledDuelist(bool tied)
        {
            var definition = CreateDefinition(tied);
            var encounter = definition.Encounters.Single();
            var controllers = encounter.Controllers;
            using var sim = ProductionBattleComposition.Create(definition, encounter.EncounterId, new BattleRuntimeInputs(1, 0));
            void Step() { long t = sim.Tick + 1; sim.Step(t, sim.CommandIngress.FreezeTick(t)); }
            Step();
            var high = sim.CurrentTurnWindow.OwnerUnitId;
            var low = new UnitId(sim.CurrentSnapshot.Units.Single(u => u.UnitId != high.Value).UnitId);
            ControllerId Controller(UnitId id) => controllers.Single(c => sim.CommandAuthority.CanControl(c.ControllerId, id)).ControllerId;
            void Send(UnitId actor, WindowCommandPayload cmd)
            {
                var entry = sim.CommandIngress.FindEntry(Controller(actor));
                Assert.That(entry.SubmitAtDefaultTick(new WindowCommandScope(sim.CurrentTurnWindow.WindowId), cmd), Is.Null);
            }
            sim.AdrenalineLedgerOf(high).ClaimDamageReceived(100, 74, 100);
            Assert.That(sim.AdrenalineLedgerOf(high).AvailableAdrenaline, Is.EqualTo(1));
            var challenge = new WindowCommandPayload(WindowCommandKind.Challenge, high, low);
            Send(high, challenge);
            Send(high, challenge);
            Step();
            Assert.That(sim.CurrentSnapshot.WindowManager.FormationLocks.Count, Is.EqualTo(1));
            Assert.That(sim.AdrenalineLedgerOf(high).AvailableAdrenaline, Is.Zero);
            while (sim.Tick < 24) Step();
            var window = sim.CurrentTurnWindow;
            Assert.That(window.Owns(high) && window.Owns(low), Is.True);
            var lowView = sim.DecisionSnapshotFor(Controller(low));
            var guard = lowView.ActionSetOf(low).First(a => lowView.FindAction(a).Type == ActionType.Guard);
            var plan = new AddOrdinaryPlanOperation(1, low, guard, 32);
            Send(low, new WindowCommandPayload(WindowCommandKind.CommitDuel, low) { DuelPlan = new[]{plan} });
            Step();
            Assert.That(window.IsSealed(low), Is.True);
            bool SeesLow(ControllerId id) => sim.DecisionSnapshotFor(id).VisiblePlans.Any(p => p.OwnerUnitId == low.Value && p.StartTick == 32);
            Assert.That(SeesLow(Controller(high)), Is.EqualTo(!tied));
            Assert.That(SeesLow(new ControllerId("observer")), Is.False);
            Send(high, new WindowCommandPayload(WindowCommandKind.CommitDuel, high));
            Step();
            Assert.That(SeesLow(Controller(high)), Is.True);
            Assert.That(SeesLow(new ControllerId("observer")), Is.False);
            var rejection = sim.ScheduleEditor.Apply(new[]{plan}, sim.Tick+1, sim.ScheduleRevision, sim.ScheduleRevision,
                preview: true, expectedWindowId: window.WindowId, issuer: Controller(low)).RejectionCode;
            Assert.That(rejection, Is.EqualTo("DUEL_PLAN_SEALED"));
        }
    }
}
