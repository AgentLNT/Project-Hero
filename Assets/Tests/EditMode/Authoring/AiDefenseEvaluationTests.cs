using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using ProjectHero.Logic.AI;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Determinism;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Interactions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Movement;
using ProjectHero.Logic.Simulation;
using ProjectHero.Logic.Replay;
using ProjectHero.Logic.Snapshots;

namespace ProjectHero.Authoring.Tests
{
    public sealed class AiDefenseEvaluationTests
    {
        sealed class Rig : IDisposable
        {
            public readonly BattleSimulation Sim;
            public readonly AiDecisionContext Context;
            public readonly ProductionBattleComposition Composition;
            public readonly List<(ControllerId controller, CommandRequest request)> Prefix = new();
            static readonly Dictionary<(long, bool), List<(ControllerId, CommandRequest)>> Prefixes = new();
            public Rig(bool defenses, bool mirror = false, int lookahead = 360, long checkpoint = 0, bool near = true,
                bool pairedTargets = false)
            {
                var sourceDefinition = BattleDefinitionFixture.Definition;
                if (pairedTargets)
                {
                    var encounter = sourceDefinition.Encounters.Single();
                    EncounterSlotId Extra(EncounterSlotId id) => new("zz_" + id.Value);
                    encounter = encounter with
                    {
                        GridBoundary = new GridBoundaryDefinition(new GridPoint(-32, -16), new GridPoint(32, 16)),
                        Slots = encounter.Slots.SelectMany(s =>
                        {
                            int side = s.SlotId.Value == "hero" ? -1 : 1;
                            var front = s with { InitialPosition = new GridPoint(4 * side, 0),
                                InitialFacing = side < 0 ? GridDirection.East : GridDirection.West };
                            return new[] { front, front with { SlotId = Extra(s.SlotId), InitialPosition = new GridPoint(20 * side, 0) } };
                        }).ToArray(),
                        Controllers = encounter.Controllers.Select(c => c with
                        {
                            ControlledSlots = c.ControlledSlots.Concat(c.ControlledSlots.Select(Extra)).ToArray()
                        }).ToArray()
                    };
                    sourceDefinition = sourceDefinition with { Encounters = new[] { encounter } };
                }
                var d = FormalAiBaseline.Build(sourceDefinition, AiPolicyKind.SustainedOffense,
                    AiExecutionKind.UtilityBehaviorTree, near && !pairedTargets, mirror, new AiForecastSettings(lookahead, defenses));
                var runtime = new BattleRuntimeInputs(20260922, 10);
                var composition = new ProductionBattleComposition(d, d.Encounters[0].EncounterId, runtime);
                Composition = composition;
                Sim = BattleSimulation.Create(d, d.Encounters[0].EncounterId, runtime,
                    new BattleSimulationAssembly(turnWindowSchedule: composition));
                composition.Attach(Sim);
                if (checkpoint > 0)
                {
                    Assert.That(near, Is.True, "Recorded prefix fixtures cover the near layout.");
                    if (!Prefixes.TryGetValue((checkpoint, mirror), out var cached))
                    {
                        cached = new List<(ControllerId, CommandRequest)>();
                        var original = FormalAiBaseline.Build(BattleDefinitionFixture.Definition, AiPolicyKind.SustainedOffense,
                            AiExecutionKind.UtilityBehaviorTree, true, mirror, new AiForecastSettings(360));
                        using var source = ProductionBattleComposition.Create(original, original.Encounters[0].EncounterId, runtime);
                        for (long tick = 0; tick <= checkpoint; tick++)
                        {
                            source.Step(tick, source.CommandIngress.FreezeTick(tick));
                            cached.AddRange(source.LastCommandSet.Envelopes.Select(e => (e.ControllerId, e.Request)));
                        }
                        Prefixes.Add((checkpoint, mirror), cached);
                    }
                    Prefix.AddRange(cached);
                }
                for (long tick = 0; tick <= checkpoint; tick++)
                {
                    foreach (var command in Prefix.Where(c => c.request.TargetTick == tick))
                        Assert.That(Sim.CommandIngress.FindEntry(command.controller).Submit(command.request), Is.Null);
                    Sim.Step(tick, Sim.CommandIngress.FreezeTick(tick));
                }
                Context = composition.AiControllers.Select(ai =>
                {
                    var id = new ControllerId(ai.RegisteredControllerIds[0]);
                    return ai.BuildContext(Sim.DecisionSnapshotFor(id), id);
                }).Single(c => c.HasSubmissionWindow);
            }
            public void Dispose() => Sim.Dispose();
            public AiTacticalCandidate Attack(string name) => AiTacticalCandidateBuilder.Ordinary(Context)
                .Single(c => c.Type == ActionType.Attack && c.Key.Contains(name));
        }

        [Test]
        public void CompactForecastKeepsPublicSnapshotsCompleteAndIndependent()
        {
            using var rig = new Rig(true);
            Assert.Throws<InvalidOperationException>(() => rig.Sim.StepForecast(true));
            using var fast = rig.Sim.CopyAiDefenseBoundary();
            using var full = rig.Sim.CopyAiDefenseBoundary();
            var attack = rig.Attack("heavy_smash");
            var id = new UnitId(fast.CurrentSnapshot.Units.First(u => u.IsAlive).UnitId);
            Assert.That(fast.LogicGrid.TrianglesOf(id), Is.SameAs(rig.Sim.LogicGrid.TrianglesOf(id)));
            Assert.Throws<NotSupportedException>(() => ((IList<GridPoint>)fast.LogicGrid.CellsOf(id))[0] = default);
            Assert.Throws<NotSupportedException>(() => ((IList<TrianglePoint>)fast.LogicGrid.TrianglesOf(id))[0] = default);
            foreach (var world in new[] { fast, full })
                Assert.That(world.CommandIngress.FindEntry(rig.Context.ControllerId).Submit(attack.Request), Is.Null);
            for (int tick = 1; tick <= 3; tick++)
            {
                var frame = fast.StepForecast(true);
                var step = full.Step(tick, full.CommandIngress.FreezeTick(tick));
                Assert.That(frame.Units, Is.EqualTo(step.Snapshot.Units));
                Assert.That(frame.Plans, Is.EqualTo(step.Snapshot.Plans));
                Assert.That(frame.Events.Events.Select(e => e.GetType()), Is.EqualTo(step.Events.Events.Select(e => e.GetType())));
                if (tick != 2) Assert.That(fast.CurrentSnapshot.ComputeHash(), Is.EqualTo(step.SnapshotHash));
            }
            fast.RequestStop();
            full.RequestStop();
            fast.StepForecast(true);
            var terminal = full.Step(4, full.CommandIngress.FreezeTick(4));
            Assert.That(fast.FinalSnapshot, Is.SameAs(fast.CurrentSnapshot));
            Assert.That(fast.FinalSnapshot.ComputeHash(), Is.EqualTo(terminal.SnapshotHash));
        }

        [TestCase("attack")]
        [TestCase("move")]
        [TestCase("window")]
        public void DirectForecastJumpMatchesEveryBoundaryOfFullSteps(string scenario)
        {
            using var rig = new Rig(true);
            using var fast = rig.Sim.CopyAiDefenseBoundary();
            using var full = rig.Sim.CopyAiDefenseBoundary();
            if (scenario != "window")
            {
                using var forecast = rig.Context.ForecastFactory(rig.Context.Snapshot);
                var candidate = scenario == "attack" ? rig.Attack("heavy_smash")
                    : AiTacticalCandidateBuilder.Ordinary(rig.Context).First(c => c.Type == ActionType.Move
                        && forecast.Evaluate(c.Request, rig.Context.ForecastSettings).RejectionCode == null);
                foreach (var world in new[] { fast, full })
                    Assert.That(world.CommandIngress.FindEntry(rig.Context.ControllerId).Submit(candidate.Request), Is.Null);
            }
            fast.SkipQuietForecastTicks(50, keepObservationTick: false);
            if (scenario != "window") Assert.That(fast.Tick, Is.Zero, "Do not jump over an incoming command.");
            else Assert.That(fast.Tick, Is.EqualTo(49));

            var visited = new HashSet<long>();
            var required = new HashSet<long>();
            var workspace = new ForecastInteractionWorkspace();
            bool skipped = false;
            long limit = full.CurrentTurnWindow.EndTick + 1;
            required.Add(limit - 2);
            required.Add(limit - 1);
            while (!fast.IsEnded && fast.Tick < limit)
            {
                long previous = fast.Tick;
                if (previous > 0) fast.SkipQuietForecastTicks(limit, keepObservationTick: false);
                skipped |= fast.Tick > previous;
                var actual = fast.StepForecast(true, workspace);
                visited.Add(fast.Tick);
                while (full.Tick < fast.Tick)
                {
                    long next = full.Tick + 1;
                    var expected = full.Step(next, full.CommandIngress.FreezeTick(next));
                    if (next < fast.Tick)
                        Assert.That(expected.Events.Events, Is.Empty, $"Skipped event at {next}");
                    else Assert.That(actual.Events.Events.Select(e => e.GetType()),
                        Is.EqualTo(expected.Events.Events.Select(e => e.GetType())), $"Events at {next}");
                }
                Assert.That(fast.CurrentSnapshot.ComputeHash(), Is.EqualTo(full.CurrentSnapshot.ComputeHash()), $"Tick {fast.Tick}");
                if (fast.Tick != 1) continue;
                var snapshot = full.CurrentSnapshot;
                var plan = snapshot.Plans.Single(p => p.Origin == (int)ActionPlanOrigin.Ordinary);
                required.Add(plan.EndTick);
                limit = Math.Max(limit, plan.EndTick + 1);
                if (scenario == "move")
                {
                    Assert.That(snapshot.MovementSegments, Is.Not.Empty);
                    foreach (var segment in snapshot.MovementSegments) required.Add(segment.EndTick);
                }
                else
                {
                    required.Add(plan.ImpactTick);
                    var options = full.ReactionOpportunities.ActiveOpportunities.SelectMany(o => o.Options)
                        .Where(o => o.IsOpen && o.IsPublished).ToArray();
                    Assert.That(options, Is.Not.Empty);
                    foreach (var option in options)
                    {
                        required.Add(option.ResponseDeadlineTick);
                        required.Add(option.ResponseDeadlineTick + 1);
                    }
                }
            }
            Assert.That(skipped, Is.True);
            Assert.That(visited, Is.SupersetOf(required));
        }

        [TestCase("heavy_smash", 0)]
        [TestCase("heavy_smash", 24)]
        [TestCase("spear_thrust", 12)]
        public void ObservedAttackThroughRecoveryMatchesFullTicksIncludingDelayedStart(string name, int delay)
        {
            using var rig = new Rig(true);
            var candidate = rig.Attack(name);
            var op = (AddOrdinaryPlanOperation)((ScheduleEditPayload)candidate.Request.Payload).Operations.Single();
            if (delay != 0)
                candidate = candidate with { Request = candidate.Request with {
                    Payload = new ScheduleEditPayload(new ScheduleEditOperation[] { op with { RequestedStartTick = delay } })
                } };
            var context = rig.Context;
            using var full = (AiForecastWorld)context.ForecastFactory(context.Snapshot);
            using var fast = (AiForecastWorld)context.ForecastFactory(context.Snapshot);
            full.UseFastForecast = false;
            var expected = full.EvaluateOrdinaryAttack(candidate, context.ForecastSettings, null);
            var actual = fast.EvaluateOrdinaryAttack(candidate, context.ForecastSettings, null);
            Assert.That(expected.Attack.RejectionCode, Is.Null);
            Assert.That(expected.Attack.PlanStartTick, Is.GreaterThanOrEqualTo(delay));
            Assert.That(expected.Attack.PlanEndTick, Is.GreaterThan(expected.Attack.PlanImpactTick));
            Assert.That(expected.Replies, Is.Not.Empty);
            Assert.That(ReplayEventComparison.CanonicalValue(actual.Attack),
                Is.EqualTo(ReplayEventComparison.CanonicalValue(expected.Attack)));
            Assert.That(ReplayEventComparison.CanonicalValue(actual.Replies),
                Is.EqualTo(ReplayEventComparison.CanonicalValue(expected.Replies)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AttackRecoveryAndInterruptPreserveEveryControlAndWindowBoundary(bool interrupt)
        {
            using var rig = new Rig(true);
            using var fast = rig.Sim.CopyAiDefenseBoundary();
            using var full = rig.Sim.CopyAiDefenseBoundary();
            var request = rig.Attack("spear_thrust").Request;
            var op = (AddOrdinaryPlanOperation)((ScheduleEditPayload)request.Payload).Operations.Single();
            foreach (var world in new[] { fast, full })
            {
                Assert.That(world.CommandIngress.FindEntry(rig.Context.ControllerId).Submit(request), Is.Null);
                world.StepForecast(false);
            }
            var id = new ActionPlanId(full.CurrentSnapshot.Plans.Single().ActionPlanId);
            var plan = fast.AiActionPlanLookup.FindPlan(id);
            long impact = plan.ImpactTick;
            long limit = fast.CurrentTurnWindow.EndTick + 2;
            bool jumped = false, recoveryObserved = false;
            while (fast.Tick < limit && !fast.IsEnded)
            {
                var recovery = fast.CanSkipAttackRecovery(id.Value);
                if (interrupt || fast.Tick <= impact) Assert.That(recovery, Is.False);
                recoveryObserved |= recovery;
                if (fast.Tick == (interrupt ? 1 : impact + 1))
                    foreach (var world in new[] { fast, full })
                        Assert.That(world.FindUnitStateMachine(interrupt ? op.OwnerUnitId : op.PrimaryTargetUnitId.Value)
                            .StartScalarKnockdown(20, 10, new ScalarImpactRules(5, 2), world.Tick).Applied, Is.True);
                long before = fast.Tick;
                if (recovery)
                {
                    fast.SkipQuietForecastTicks(limit, keepObservationTick: false, settledBranch: true);
                    jumped |= fast.Tick > before;
                }
                var frame = fast.StepForecast(true);
                while (full.Tick < fast.Tick)
                {
                    var reference = full.StepForecast(false);
                    if (full.Tick < fast.Tick) Assert.That(reference.Events.Events, Is.Empty, $"Tick {full.Tick}");
                    else Assert.That(frame.Events.Events.Select(ReplayEventComparison.Canonical),
                        Is.EqualTo(reference.Events.Events.Select(ReplayEventComparison.Canonical)));
                }
                Assert.That(fast.CurrentSnapshot.ComputeHash(), Is.EqualTo(full.CurrentSnapshot.ComputeHash()), $"Tick {fast.Tick}");
                if (interrupt && fast.Tick == 2) Assert.That(plan.TerminationReason, Is.EqualTo(ActionTerminationReason.InterruptedByControl));
            }
            Assert.That(recoveryObserved, Is.EqualTo(!interrupt));
            Assert.That(jumped, Is.EqualTo(!interrupt));
            Assert.That(fast.Tick, Is.EqualTo(limit));
        }

        [Test]
        public void DodgeJumpWaitsForOpenReactionsEvenDuringKnockdown()
        {
            using var rig = new Rig(true);
            using var world = rig.Sim.CopyAiDefenseBoundary();
            var request = rig.Attack("heavy_smash").Request;
            Assert.That(world.CommandIngress.FindEntry(rig.Context.ControllerId).Submit(request), Is.Null);
            world.StepForecast(true);
            var opportunity = world.ReactionOpportunities.ActiveOpportunities.First(o => o.IsOpen);
            Assert.That(world.FindUnitStateMachine(opportunity.DefenderUnitId)
                .StartScalarKnockdown(20, 10, new ScalarImpactRules(), world.Tick).Applied, Is.True);
            world.StepForecast(true);
            Assert.That(opportunity.IsOpen, Is.True);
            world.SkipQuietForecastTicks(world.Tick + 10, keepObservationTick: false, settledBranch: true);
            Assert.That(world.Tick, Is.EqualTo(2));
        }

        [Test]
        public void ReplyObserverStillSeesTheTickBeforeTheNextAttackBoundary()
        {
            using var rig = new Rig(true);
            using var observer = rig.Sim.CopyAiDefenseBoundary();
            using var committed = rig.Sim.CopyAiDefenseBoundary();
            var request = rig.Attack("spear_thrust").Request;
            foreach (var world in new[] { observer, committed })
            {
                Assert.That(world.CommandIngress.FindEntry(rig.Context.ControllerId).Submit(request), Is.Null);
                world.StepForecast(true);
            }
            long impact = observer.CurrentSnapshot.Plans.Single().ImpactTick;
            Assert.That(impact, Is.LessThan(observer.CurrentTurnWindow.EndTick - 1));
            observer.SkipQuietForecastTicks(impact + 1);
            committed.SkipQuietForecastTicks(impact + 1, keepObservationTick: false);
            Assert.That(committed.Tick, Is.GreaterThan(1).And.LessThan(impact));
            Assert.That(observer.Tick, Is.EqualTo(committed.Tick - 1));
            observer.StepForecast(true);
            observer.StepForecast(true);
            committed.StepForecast(true);
            Assert.That(observer.CurrentSnapshot.ComputeHash(), Is.EqualTo(committed.CurrentSnapshot.ComputeHash()));
        }

        [Test]
        public void GuardOnlyCandidatesMatchTheFilteredOrdinarySet()
        {
            using var rig = new Rig(true, pairedTargets: true);
            var all = AiTacticalCandidateBuilder.Ordinary(rig.Context);
            var guards = AiTacticalCandidateBuilder.Ordinary(rig.Context, guardsOnly: true);
            Assert.That(guards, Is.Not.Empty);
            Assert.That(all.Count, Is.GreaterThan(guards.Count));
            Assert.That(guards.Select(c => c.Key), Is.EqualTo(all.Where(c => c.Type == ActionType.Guard).Select(c => c.Key)));
        }

        [Test]
        public void CachedScoreMatchesReferenceAndRejectsChangedRoster()
        {
            using var rig = new Rig(true, pairedTargets: true);
            var context = rig.Context;
            using var forecast = context.ForecastFactory(context.Snapshot);
            var baseline = forecast.Evaluate(null, context.ForecastSettings);
            var basis = new AiTacticalPolicy.ScoreBasis(context, baseline);
            var units = baseline.Units.ToArray();
            var candidate = AiTacticalCandidateBuilder.Ordinary(context).First(c => c.Type == ActionType.Attack);
            for (int i = 0; i < units.Length; i++)
            {
                var saved = units[i];
                units[i] = saved with { HealthQ10 = 0, IsAlive = false, X = saved.X + 2 };
                var original = AiTacticalPolicy.Evaluate(context, AiPolicyKind.SustainedOffense,
                    candidate, baseline, baseline with { Units = units });
                Assert.That(basis.TryCompare(baseline, units, out var damage, out var incoming, out var progress), Is.True);
                Assert.That(damage, Is.EqualTo(original.DamageDeltaQ10));
                Assert.That(incoming, Is.EqualTo(original.IncomingDeltaQ10));
                Assert.That(progress, Is.EqualTo(original.PositionProgress));
                units[i] = saved;
            }
            Assert.That(basis.TryCompare(baseline, units.Reverse().ToArray(), out _, out _, out _), Is.False);
            Assert.That(basis.TryCompare(baseline, units.Skip(1).ToArray(), out _, out _, out _), Is.False);
            Assert.That(basis.TryCompare(baseline with { }, units, out _, out _, out _), Is.False);
        }

        [Test]
        public void DeferredHistoryFreezesPayloadAndRejectsDuplicatesBeforeFirstRead()
        {
            var deferred = new HistoryArchive();
            var immediate = new HistoryArchive();
            var bytes = new byte[] { 12, 34 };
            var first = new HistoryArchiveCandidate(1, HistoryRecordKind.WindowLedger, "one", bytes, HistorySealProof.Sealed);
            immediate.AppendFinalizedOrdered(1, new[] { first });
            deferred.AppendFinalizedOrdered(1, new[] { first }, true);
            bytes[0] = 0;
            var second = new HistoryArchiveCandidate(2, HistoryRecordKind.WindowLedger, "two", bytes, HistorySealProof.Sealed);
            Assert.Throws<ProjectHero.Logic.LogicDefinitionException>(() =>
                deferred.AppendFinalizedOrdered(2, new[] { second, first }, true));
            Assert.That(deferred.BuildDiagnosticView(1).Digest, Is.EqualTo(immediate.Summary.Digest));
            Assert.That(deferred.Summary, Is.EqualTo(immediate.Summary));
            immediate.AppendFinalizedOrdered(2, new[] { second });
            deferred.AppendFinalizedOrdered(2, new[] { second }, true);
            Assert.That(deferred.RecomputeFullDigestForDiagnostics(), Is.EqualTo(immediate.Summary.DigestValue));
            Assert.That(deferred.Summary, Is.EqualTo(immediate.Summary));
            Assert.That(deferred.AccessCounters.TotalAppends, Is.EqualTo(2));
        }

        [Test]
        public void CompactHistoryMatchesFullStepAfterUnreadTicksAndFurtherAppends()
        {
            using var rig = new Rig(true);
            using var fast = rig.Sim.CopyAiDefenseBoundary();
            using var full = rig.Sim.CopyAiDefenseBoundary();
            var attack = rig.Attack("heavy_smash").Request;
            foreach (var world in new[] { fast, full })
                Assert.That(world.CommandIngress.FindEntry(rig.Context.ControllerId).Submit(attack), Is.Null);
            long firstCount = -1;
            for (int tick = 1; tick <= 360 && !full.IsEnded; tick++)
            {
                fast.StepForecast(true);
                full.Step(tick, full.CommandIngress.FreezeTick(tick));
                if (tick % 37 != 0 && tick < 360 && !full.IsEnded) continue;
                Assert.That(fast.History, Is.EqualTo(full.History));
                Assert.That(fast.RecomputeHistoryDigestForDiagnostics(), Is.EqualTo(full.History.DigestValue));
                Assert.That(fast.CurrentSnapshot.ComputeHash(), Is.EqualTo(full.CurrentSnapshot.ComputeHash()));
                if (firstCount < 0) firstCount = fast.History.RecordCount;
            }
            Assert.That(fast.History.RecordCount, Is.GreaterThan(firstCount));
            var a = fast.ReadHistoryForDiagnostics();
            var b = full.ReadHistoryForDiagnostics();
            Assert.That(a.Select(r => r.Kind), Has.Member(HistoryRecordKind.ActionPlanTerminal));
            for (int i = 0; i < a.Count; i++) Assert.That(a[i].PayloadCopy(), Is.EqualTo(b[i].PayloadCopy()));
        }

        [Test]
        public void AdmissionComparesFieldsEvenWhenNameHashesCollideAndHonorsExpiry()
        {
            using var rig = new Rig(true);
            var decision = rig.Context.Snapshot;
            var units = decision.VisibleUnits.ToArray();
            units[0] = units[0] with { StateEndTick = 10 };
            AiForecastWorld.DefenseAdmissionKey Key(long tick, string controller, bool last = false)
            {
                var snapshot = new DecisionSnapshot(tick, "", "", units, Array.Empty<ActionPlanSnapshot>(),
                    0, null, decision.FactionResolver, decision.AdrenalineLedgers);
                return new AiForecastWorld.DefenseAdmissionKey(rig.Sim, snapshot, new ControllerId(controller),
                    1, last, Array.Empty<UnitId>());
            }
            var first = Key(7, "aa");
            Array.Reverse(units);
            Assert.That(Key(8, "aa"), Is.EqualTo(first));
            Assert.That(Key(9, "aa"), Is.Not.EqualTo(first));
            Assert.That(Key(7, "aa", true), Is.Not.EqualTo(first));
            var collision = Key(7, "bb");
            Assert.That(collision.GetHashCode(), Is.EqualTo(first.GetHashCode()));
            Assert.That(collision, Is.Not.EqualTo(first));
            units[0] = units[0] with { HealthQ10 = units[0].HealthQ10 - 1 };
            Assert.That(Key(7, "aa"), Is.Not.EqualTo(first));
        }

        [Test]
        public void ForecastDoesNotInheritUnpublishedReservationsOrStaleGridRows()
        {
            using var rig = new Rig(true);
            using var parent = rig.Sim.CopyAiDefenseBoundary();
            var unit = parent.CurrentSnapshot.Units.First(u => u.IsAlive);
            var owner = new UnitId(unit.UnitId);
            var reservation = new Reservation(new ReservationKey(new ActionPlanId(999), 0),
                owner, new GridPoint(0, 0), 1, 3);
            Assert.That(parent.LogicGrid.TryReserve(reservation), Is.Null);
            using var fork = parent.CopyAiDefenseBoundary();
            Assert.That(fork.LogicGrid.AllReservationsOrdered(), Is.Empty);
            Assert.That(parent.LogicGrid.ReleaseReservation(reservation.Key), Is.True);
            Assert.That(parent.LogicGrid.UnregisterUnit(owner), Is.Null);
            Assert.That(fork.LogicGrid.Contains(owner), Is.True);
            Assert.That(fork.LogicGrid.VerifyConsistency(), Is.Null);

            // The unit state remains authoritative if the parent's occupancy is incomplete.
            using var rebuilt = parent.CopyAiDefenseBoundary();
            Assert.That(rebuilt.LogicGrid.TryGetAnchor(owner, out var anchor), Is.True);
            Assert.That(anchor, Is.EqualTo(new GridPoint(unit.X, unit.Y)));
            Assert.That(rebuilt.LogicGrid.VerifyConsistency(), Is.Null);
        }

        [Test]
        public void DefenseSiblingsReuseGeometryButKeepIndependentOccupancyAndHealth()
        {
            using var rig = new Rig(true);
            Assert.Throws<InvalidOperationException>(() => new BattleSimulation.DefenseBranchPoint(rig.Sim));
            using var parent = rig.Sim.CopyAiDefenseBoundary();
            var owner = new UnitId(parent.CurrentSnapshot.Units.First(u => u.IsAlive).UnitId);
            parent.LogicGrid.SetPendingDestination(owner, new GridPoint(2, 2));
            var point = new BattleSimulation.DefenseBranchPoint(parent);
            using var first = point.Fork();
            using var second = point.Fork();
            Assert.That(rig.Sim.AiExecutionFeedback, Is.Not.Null);
            Assert.That(first.AiExecutionFeedback, Is.Null);
            var original = parent.CurrentSnapshot.Units.First(u => u.IsAlive);
            var id = new UnitId(original.UnitId);
            Assert.That(first.LogicGrid.TryGetPendingDestination(owner, out _), Is.False);
            Assert.That(parent.LogicGrid.TryGetPendingDestination(owner, out _), Is.True);
            parent.LogicGrid.SetPendingDestination(owner, null);
            Assert.That(first.CurrentSnapshot, Is.SameAs(second.CurrentSnapshot));
            Assert.That(first.CurrentSnapshot, Is.Not.SameAs(parent.CurrentSnapshot));
            Assert.That(first.LogicGrid.CellsOf(id), Is.SameAs(parent.LogicGrid.CellsOf(id)));
            Assert.That(second.LogicGrid.TrianglesOf(id), Is.SameAs(first.LogicGrid.TrianglesOf(id)));
            Assert.That(first.AdrenalineLedgerOf(id), Is.Not.SameAs(second.AdrenalineLedgerOf(id)));
            var frozen = point.SpaceUnits;
            Assert.That(first.DodgeRelocation.CaptureSpaceSnapshot(first.Tick).Units, Is.SameAs(frozen));
            Assert.That(second.DodgeRelocation.CaptureSpaceSnapshot(second.Tick).Units, Is.SameAs(frozen));

            ((IResolutionDamageApplier)first).ApplyDamageQ10(id, 1);
            first.Step(1, first.CommandIngress.FreezeTick(1));
            Assert.That(first.CurrentSnapshot.Units.Single(u => u.UnitId == id.Value).HealthQ10,
                Is.EqualTo(original.HealthQ10 - 1));
            first.LogicGrid.SetPendingDestination(id, new GridPoint(1, 1));
            Assert.That(second.LogicGrid.TryGetPendingDestination(id, out _), Is.False);
            Assert.That(first.LogicGrid.UnregisterUnit(id), Is.Null);
            Assert.That(first.DodgeRelocation.CaptureSpaceUnits().Any(u => u.UnitId == id), Is.False);
            Assert.That(frozen.Any(u => u.UnitId == id), Is.True);
            Assert.That(second.DodgeRelocation.CaptureSpaceUnits(), Is.SameAs(frozen));
            foreach (var world in new[] { parent, second })
            {
                Assert.That(world.CurrentSnapshot.Units.Single(u => u.UnitId == id.Value), Is.EqualTo(original));
                Assert.That(world.LogicGrid.Contains(id), Is.True);
                Assert.That(world.LogicGrid.VerifyConsistency(), Is.Null);
            }
            parent.Step(1, parent.CommandIngress.FreezeTick(1));
            Assert.Throws<InvalidOperationException>(() => point.Fork());
        }

        [Test]
        public void PreviewSkipsAfterNonlethalDamageButStopsForPendingDeath()
        {
            using var rig = new Rig(true);
            using var fast = rig.Sim.CopyAiDefenseBoundary();
            using var reference = rig.Sim.CopyAiDefenseBoundary();
            var original = rig.Sim.CurrentSnapshot.Units.First(u => u.IsAlive);
            var id = new UnitId(original.UnitId);
            Assert.That(original.HealthQ10, Is.GreaterThan(1));

            void Step(BattleSimulation world)
            {
                long tick = world.Tick + 1;
                world.Step(tick, world.CommandIngress.FreezeTick(tick));
            }

            foreach (var world in new[] { fast, reference })
            {
                ((IResolutionDamageApplier)world).ApplyDamageQ10(id, 1);
                Step(world);
            }
            long limit = fast.Tick + 8;
            fast.SkipQuietForecastTicks(limit);
            Assert.That(fast.Tick, Is.EqualTo(limit - 1));
            Step(fast);
            while (reference.Tick < limit) Step(reference);
            Assert.That(fast.CurrentSnapshot.Units, Is.EqualTo(reference.CurrentSnapshot.Units));
            Assert.That(fast.CurrentSnapshot.Units.Single(u => u.UnitId == id.Value).HealthQ10,
                Is.EqualTo(original.HealthQ10 - 1));

            ((IResolutionDamageApplier)fast).ApplyDamageQ10(id, original.HealthQ10 - 1);
            fast.SkipQuietForecastTicks(limit + 8, keepObservationTick: false, settledBranch: true);
            Assert.That(fast.Tick, Is.EqualTo(limit));
            fast.SkipQuietForecastTicks(limit + 8);
            Assert.That(fast.Tick, Is.EqualTo(limit));
            Step(fast);
            Assert.That(fast.CurrentSnapshot.Units.Single(u => u.UnitId == id.Value).IsAlive, Is.False);
            Assert.That(rig.Sim.CurrentSnapshot.Units.Single(u => u.UnitId == id.Value), Is.EqualTo(original));
            Assert.That(reference.CurrentSnapshot.Units.Single(u => u.UnitId == id.Value).IsAlive, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LegalGuardChangesHeavyVersusThrustChoice(bool mirror)
        {
            using var old = new Rig(false, mirror);
            using var revised = new Rig(true, mirror);
            var before = revised.Sim.CurrentSnapshot.ComputeHash();
            var original = AiTacticalPolicy.Decide(old.Context, 20260922, AiPolicyKind.SustainedOffense);
            var decision = AiTacticalPolicy.Decide(revised.Context, 20260922, AiPolicyKind.SustainedOffense);
            Assert.That(original.Evaluations.Single(e => e.Chosen).Key, Does.Contain("heavy_smash"));
            Assert.That(decision.Evaluations.Single(e => e.Chosen).Key, Does.Contain("spear_thrust"));
            Assert.That(decision.Evaluations.Single(e => e.Key.Contains("heavy_smash")).DamageDeltaQ10, Is.EqualTo(20 * 1024));
            Assert.That(decision.Evaluations.Single(e => e.Key.Contains("spear_thrust")).DamageDeltaQ10, Is.EqualTo(25 * 1024));
            Assert.That(revised.Sim.CurrentSnapshot.ComputeHash(), Is.EqualTo(before), "Forecasts must not mutate the source world or ingress.");
        }

        [Test]
        public void DefenseSettingHasIndependentHashAndKeepsFormalContent()
        {
            using var old = new Rig(false);
            using var revised = new Rig(true);
            Assert.That(revised.Sim.Definition.BattleDefinitionHashValue, Is.Not.EqualTo(old.Sim.Definition.BattleDefinitionHashValue));
            Assert.That(revised.Sim.Definition.Actions, Is.EqualTo(old.Sim.Definition.Actions));
            Assert.That(revised.Sim.Definition.Units, Is.EqualTo(old.Sim.Definition.Units));
            Assert.That(revised.Sim.Definition.AdrenalineRules, Is.EqualTo(old.Sim.Definition.AdrenalineRules));
        }

        [TestCase(0, false)]
        [TestCase(240, false)]
        [TestCase(426, false)]
        [TestCase(0, true)]
        public void OptimizedDecisionMatchesEveryCandidateAndDefenseOfFullTickReplay(long checkpoint, bool pairedTargets)
        {
            using var rig = new Rig(true, checkpoint: checkpoint, pairedTargets: pairedTargets);
            var reference = rig.Context with { ForecastFactory = snapshot =>
            {
                var world = (AiForecastWorld)rig.Context.ForecastFactory(snapshot);
                world.UseFastForecast = false;
                return world;
            } };
            var full = AiTacticalPolicy.Decide(reference, 20260922, AiPolicyKind.SustainedOffense);
            var fast = AiTacticalPolicy.Decide(rig.Context, 20260922, AiPolicyKind.SustainedOffense);
            Assert.That(fast.Evaluations.Count, Is.EqualTo(full.Evaluations.Count).And.Positive);
            if (pairedTargets)
                Assert.That(fast.Evaluations.Any(a => a.DefenseResponses.Count > 0 && fast.Evaluations.Any(b =>
                    a.Key != b.Key && ReferenceEquals(a.DefenseResponses, b.DefenseResponses))), Is.True,
                    "Distinct targets should share the immutable area-defense diagnostics.");
            for (int i = 0; i < fast.Evaluations.Count; i++)
            {
                var a = full.Evaluations[i];
                var b = fast.Evaluations[i];
                Assert.That(b.DefenseResponses, Is.EqualTo(a.DefenseResponses), a.Key);
                Assert.That(b with { DefenseResponses = a.DefenseResponses }, Is.EqualTo(a), a.Key);
            }
        }

        [TestCase(0)]
        [TestCase(240)]
        [TestCase(426)]
        public void DefenseRepliesMatchRealCommandsAndResourceAdmission(long checkpoint)
        {
            using var rig = new Rig(true, checkpoint: checkpoint);
            var attack = rig.Attack("heavy_smash");
            using var forecast = rig.Context.ForecastFactory(rig.Context.Snapshot);
            var before = rig.Sim.CurrentSnapshot.ComputeHash();
            var ingress = rig.Sim.CommandIngress.CaptureSnapshot();
            var replies = ((IAiDefenseForecast)forecast).EvaluateDefenses(attack.Request, rig.Context.ForecastSettings);
            Assert.That(rig.Sim.CurrentSnapshot.ComputeHash(), Is.EqualTo(before));
            Assert.That(rig.Sim.CommandIngress.CaptureSnapshot().Entries, Is.EqualTo(ingress.Entries));
            var accepted = replies.Where(r => r.Outcome.RejectionCode == null).ToArray();
            if (checkpoint == 0)
            {
                Assert.That(accepted.Any(r => r.Request.Payload is ScheduleEditPayload), Is.True);
                Assert.That(accepted.Any(r => r.Request.Payload is ReactionCommandPayload), Is.False);
                Assert.That(replies.Any(r => r.Request.Payload is ReactionCommandPayload && r.Outcome.RejectionCode != null), Is.True);
            }
            if (checkpoint == 426)
                foreach (var kind in new[] { ReactionCommandKind.Block, ReactionCommandKind.Dodge })
                    Assert.That(accepted.Any(r => r.Request.Payload is ReactionCommandPayload p && p.ReactionKind == kind), Is.True, kind.ToString());
            foreach (var reply in accepted)
            {
                using var actual = new Rig(true, checkpoint: checkpoint);
                Assert.That(actual.Sim.CommandIngress.FindEntry(actual.Context.ControllerId).Submit(attack.Request), Is.Null);
                long attackId = 0;
                while (!actual.Sim.IsEnded && actual.Sim.Tick < reply.Outcome.HorizonTick)
                {
                    long tick = actual.Sim.Tick + 1;
                    var result = actual.Sim.Step(tick, actual.Sim.CommandIngress.FreezeTick(tick));
                    Assert.That(result.Events.Events.OfType<CommandRejectedEvent>(), Is.Empty, reply.Key);
                    if (tick == attack.Request.TargetTick) attackId = result.Events.Events.OfType<ActionPlanCreatedEvent>().Single().ActionPlanId;
                    if (tick != reply.SubmittedAfterTick) continue;
                    Assert.That(actual.Sim.DecisionSnapshotFor(reply.Defender).VisiblePlans.Any(p => p.ActionPlanId == attackId
                        && DecisionSnapshot.IsPubliclyRevealed(p)), Is.True, "Never respond to an unpublished attack.");
                    var request = reply.Request;
                    if (request.Payload is ReactionCommandPayload)
                    {
                        var opportunities = actual.Sim.DecisionSnapshotFor(reply.Defender).ControlledUnitIds
                            .SelectMany(id => actual.Sim.AiReactionOpportunities.PublishedOpportunitiesFor(id, tick))
                            .Single(o => o.SourceAttackPlanId.Value == attackId);
                        request = request with { Scope = new ReactionCommandScope(opportunities.ReactionOpportunityId) };
                    }
                    Assert.That(actual.Sim.CommandIngress.FindEntry(reply.Defender).Submit(request), Is.Null);
                }
                Assert.That(reply.Outcome.Coverage, Is.EqualTo(AiForecastCoverage.Complete), reply.Key);
                Assert.That(reply.Outcome.Units, Is.EqualTo(actual.Sim.CurrentSnapshot.Units), reply.Key);
            }
        }

        [Test]
        public void UncoveredAttackCannotAcquireAComparableDefenseScore()
        {
            using var rig = new Rig(true, lookahead: 180);
            var decision = AiTacticalPolicy.Decide(rig.Context, 20260922, AiPolicyKind.SustainedOffense);
            var heavy = decision.Evaluations.Single(e => e.Key.Contains("heavy_smash"));
            Assert.That(heavy.Score, Is.Null); Assert.That(heavy.DefenseResponses, Is.Empty);
            Assert.That(heavy.Coverage, Is.EqualTo(AiForecastCoverage.Uncovered));
        }

        sealed class ForecastWithoutDefense : IAiForecast
        {
            readonly IAiForecast _inner;
            public ForecastWithoutDefense(IAiForecast inner) => _inner = inner;
            public AiActionForecast Evaluate(CommandRequest request, AiForecastSettings settings = null) => _inner.Evaluate(request, settings);
            public void Dispose() => _inner.Dispose();
        }
        [Test]
        public void MissingDefenseCapabilityCannotSilentlyUseUnopposedAttackScore()
        {
            using var rig = new Rig(true);
            var context = rig.Context with { ForecastFactory = s => new ForecastWithoutDefense(rig.Context.ForecastFactory(s)) };
            var decision = AiTacticalPolicy.Decide(context, 20260922, AiPolicyKind.SustainedOffense);
            Assert.That(decision.Evaluations.Where(e => e.Type == ActionType.Attack).All(e => !e.Chosen &&
                (e.Score == null && e.Reason == "DEFENSE_FORECAST_UNAVAILABLE" || e.Score <= 0)), Is.True);
        }

        sealed class IncompleteDefenseForecast : IAiDefenseForecast
        {
            readonly IAiForecast _inner;
            readonly bool _mismatchedHorizon;
            public IncompleteDefenseForecast(IAiForecast inner, bool mismatchedHorizon)
            { _inner = inner; _mismatchedHorizon = mismatchedHorizon; }
            public AiActionForecast Evaluate(CommandRequest request, AiForecastSettings settings = null) => _inner.Evaluate(request, settings);
            public IReadOnlyList<AiDefenseForecast> EvaluateDefenses(CommandRequest request, AiForecastSettings settings)
            {
                var outcome = _inner.Evaluate(request, settings);
                outcome = _mismatchedHorizon ? outcome with { HorizonTick = outcome.HorizonTick + 1 }
                    : outcome with { Coverage = AiForecastCoverage.Uncovered, RequiredThroughTick = outcome.HorizonTick + 1 };
                return new[] { new AiDefenseForecast("contract-probe", new ControllerId("opponent"), request.TargetTick, request, outcome) };
            }
            public void Dispose() => _inner.Dispose();
        }
        [TestCase(false)]
        [TestCase(true)]
        public void ReplyNeedsCompleteCoverageAndTheSameComparisonEndpoint(bool mismatchedHorizon)
        {
            using var rig = new Rig(true);
            var context = rig.Context with { ForecastFactory = s => new IncompleteDefenseForecast(rig.Context.ForecastFactory(s), mismatchedHorizon) };
            if (mismatchedHorizon)
                Assert.Throws<ProjectHero.Logic.LogicDefinitionException>(() => AiTacticalPolicy.Decide(context, 20260922, AiPolicyKind.SustainedOffense));
            else
            {
                var decision = AiTacticalPolicy.Decide(context, 20260922, AiPolicyKind.SustainedOffense);
                Assert.That(decision.Evaluations.Where(e => e.Type == ActionType.Attack && e.NoDefenseScore > 0).All(e => e.Score == null && !e.Chosen
                    && e.Reason == "DEFENSE_OUTCOME_NOT_COVERED" && e.RequiredThroughTick == 361), Is.True);
            }
        }

        [Test]
        public void ForecastIgnoresPendingInputWithoutConsumingIt()
        {
            using var rig = new Rig(true);
            var first = AiTacticalPolicy.Decide(rig.Context, 20260922, AiPolicyKind.SustainedOffense);
            Assert.That(rig.Sim.CommandIngress.FindEntry(rig.Context.ControllerId).Submit(rig.Attack("heavy_smash").Request with { TargetTick = 10 }), Is.Null);
            var before = rig.Sim.CommandIngress.CaptureSnapshot();
            var second = AiTacticalPolicy.Decide(rig.Context, 20260922, AiPolicyKind.SustainedOffense);
            var after = rig.Sim.CommandIngress.CaptureSnapshot();
            Assert.That(second.Evaluations.Select(e => (e.Key, e.Score, e.Chosen, e.WorstDefenseKey)),
                Is.EqualTo(first.Evaluations.Select(e => (e.Key, e.Score, e.Chosen, e.WorstDefenseKey))));
            Assert.That(after.Entries, Is.EqualTo(before.Entries));
            Assert.That(after.FutureBuckets.Select(b => (b.TargetTick, b.PendingCount, string.Join("|", b.CanonicalRequests))),
                Is.EqualTo(before.FutureBuckets.Select(b => (b.TargetTick, b.PendingCount, string.Join("|", b.CanonicalRequests)))));
            Assert.That(after.FrozenThroughTick, Is.EqualTo(before.FrozenThroughTick));
        }

        [TestCase(0, false, false, true, 360)]
        [TestCase(0, true, false, true, 360)]
        [TestCase(0, false, true, true, 360)]
        [TestCase(0, false, false, false, 360)]
        [TestCase(0, true, false, false, 360)]
        [TestCase(240, false, false, true, 360)]
        [TestCase(426, false, false, true, 360)]
        [TestCase(0, false, false, true, 24)]
        [TestCase(0, false, false, true, 120)]
        public void PruningPreservesChoiceStableTiesApproachAndCompleteEvaluations(
            long checkpoint, bool mirror, bool pairedTargets, bool near, int horizon)
        {
            using var rig = new Rig(true, mirror, horizon, checkpoint, near, pairedTargets);
            foreach (var policy in new[] { AiPolicyKind.SustainedOffense, AiPolicyKind.CautiousDefense, AiPolicyKind.SeekInterrupt })
            foreach (bool approach in new[] { false, true })
            {
                var context = rig.Context with { ForecastSettings = new AiForecastSettings(horizon, true, approach) };
                var full = AiTacticalPolicy.Decide(context, 20260922, policy);
                var fast = AiTacticalPolicy.Decide(context with { PruneDominatedAttacks = true }, 20260922, policy);
                Assert.That(full.Evaluations.All(e => e.DefenseCutoff == null), Is.True);
                Assert.That(fast.Evaluations.Select(e => e.Key), Is.EqualTo(full.Evaluations.Select(e => e.Key)));
                var normalized = fast.Evaluations.ToArray();
                for (int i = 0; i < normalized.Length; i++)
                {
                    var actual = normalized[i];
                    var cutoff = actual.DefenseCutoff;
                    if (cutoff == null) continue;
                    var expected = full.Evaluations[i];
                    Assert.That(expected.Chosen || actual.Chosen, Is.False);
                    Assert.That(actual.Score, Is.Null);
                    Assert.That(actual.WorstDefenseKey, Is.Null);
                    Assert.That(actual.Reason, Is.EqualTo("DEFENSE_BOUND_CUTOFF"));
                    Assert.That(actual.Coverage, Is.EqualTo(AiForecastCoverage.Unspecified));
                    Assert.That(actual.NoDefenseScore, Is.EqualTo(expected.NoDefenseScore));
                    Assert.That(actual.NoDefenseDamageDeltaQ10, Is.EqualTo(expected.NoDefenseDamageDeltaQ10));
                    Assert.That(cutoff.ScoreUpperBound, Is.LessThan(cutoff.BestCompletedScore));
                    Assert.That(full.Evaluations.Any(e => e.Score == cutoff.BestCompletedScore && !e.IsReaction), Is.True);
                    if (expected.Score.HasValue) Assert.That(expected.Score.Value, Is.LessThanOrEqualTo(cutoff.ScoreUpperBound));
                    var witness = actual.DefenseResponses.Single(r => r.Key == cutoff.ReplyKey);
                    Assert.That(witness.Score, Is.EqualTo(cutoff.ScoreUpperBound));
                    Assert.That(witness.Coverage, Is.EqualTo(AiForecastCoverage.Complete));
                    Assert.That(witness.RejectionCode, Is.Null);
                    Assert.That(actual.DefenseResponses, Is.SubsetOf(expected.DefenseResponses));
                    normalized[i] = expected;
                }
                Assert.That(ReplayEventComparison.CanonicalValue(fast with { Evaluations = normalized }),
                    Is.EqualTo(ReplayEventComparison.CanonicalValue(full)));
            }
        }

        [Test]
        public void DefenseBoundRequiresStrictLossAndCannotHideAnApproachDecision()
        {
            using var rig = new Rig(true);
            var context = rig.Context with { ForecastSettings = new AiForecastSettings(360, true, true) };
            using var forecast = context.ForecastFactory(context.Snapshot);
            var baseline = forecast.Evaluate(null, context.ForecastSettings);
            var candidate = rig.Attack("heavy_smash");
            const AiPolicyKind policy = AiPolicyKind.SustainedOffense;
            var search = new AiTacticalPolicy.DefenseSearch(context, policy, baseline,
                new AiTacticalPolicy.ScoreBasis(context, baseline));
            var reply = baseline with { PlanEndTick = context.NextTick + 100 };
            var tied = AiTacticalPolicy.Evaluate(context, policy, candidate, baseline, reply);
            Assert.That(tied.Score, Is.LessThan(0));
            search.Observe(tied);
            Assert.That(search.CanPrune, Is.False);
            search.Observe(tied with { Score = 0, Coverage = AiForecastCoverage.Uncovered });
            Assert.That(search.CanPrune, Is.False);
            search.Observe(tied with { NoDefenseDamageDeltaQ10 = 1 });
            Assert.That(search.CanPrune, Is.True);
            Assert.That(search.Check(candidate, "tie", reply), Is.Null);
            var worse = reply with { PlanEndTick = reply.PlanEndTick + 1 };
            Assert.That(search.Check(candidate, "rejected", worse with { RejectionCode = "TEST" }), Is.Null);
            Assert.That(search.Check(candidate, "uncovered", worse with { Coverage = AiForecastCoverage.Uncovered }), Is.Null);
            Assert.That(search.Check(candidate, "loss", worse), Is.Not.Null);
        }

        [Test]
        public void CutAreaRepliesCannotLeakIntoFullDiagnosticsOrADifferentSearch()
        {
            using var rig = new Rig(true, pairedTargets: true);
            var context = rig.Context;
            using var world = (AiForecastWorld)context.ForecastFactory(context.Snapshot);
            var settings = context.ForecastSettings;
            var baseline = world.Evaluate(null, settings);
            var basis = new AiTacticalPolicy.ScoreBasis(context, baseline);
            const AiPolicyKind policy = AiPolicyKind.SustainedOffense;
            var search = new AiTacticalPolicy.DefenseSearch(context, policy, baseline, basis);
            var attacks = AiTacticalCandidateBuilder.Ordinary(context).Where(c => c.Type == ActionType.Attack).ToArray();
            search.Observe(AiTacticalPolicy.Evaluate(context, policy, attacks[0], baseline, baseline) with { Score = long.MaxValue });
            foreach (var attack in attacks)
            {
                var partial = world.EvaluateOrdinaryAttack(attack, settings, search);
                if (partial.Cutoff == null) continue;
                var shared = world.EvaluateOrdinaryAttack(attack, settings, search);
                if (!ReferenceEquals(shared.Replies, partial.Replies)) continue;
                var full = world.EvaluateOrdinaryAttack(attack, settings, null);
                Assert.That(full.Cutoff, Is.Null);
                Assert.That(full.Replies, Is.Not.SameAs(partial.Replies));
                var other = new AiTacticalPolicy.DefenseSearch(context, policy, baseline, basis);
                Assert.That(world.EvaluateOrdinaryAttack(attack, settings, other).Cutoff, Is.Null);
                var changed = world.EvaluateOrdinaryAttack(attack with { Cost = 1 }, settings, search);
                Assert.That(changed.Replies, Is.Not.SameAs(partial.Replies));
                return;
            }
            Assert.Fail("The fixture must exercise a shared partial area forecast.");
        }

        [Test]
        public void NonpositiveAttacksStillHaveCoherentDefenseScores()
        {
            using var rig = new Rig(true, near: false);
            var decision = AiTacticalPolicy.Decide(rig.Context, 20260922, AiPolicyKind.SustainedOffense);
            var attacks = decision.Evaluations.Where(e => e.Type == ActionType.Attack).ToArray();
            Assert.That(attacks, Is.Not.Empty);
            Assert.That(attacks.All(e => e.NoDefenseScore <= 0 && e.Score <= e.NoDefenseScore), Is.True);
            Assert.That(decision.Selected, Is.Not.Null);
        }

        [Test]
        public void KnownDamageIncomeReopensDefenseWithoutAStateOrWindowChange()
        {
            var source = BattleDefinitionFixture.Definition;
            var encounter = source.Encounters[0];
            var enemy = encounter.Slots.Single(s => s.SlotId.Value != "hero");
            var hero = encounter.Slots.Single(s => s.SlotId.Value == "hero");
            var ally = enemy with { SlotId = new EncounterSlotId("zz_ally"), InitialPosition = new GridPoint(-12, 0), InitialFacing = GridDirection.East };
            encounter = encounter with { GridBoundary = new GridBoundaryDefinition(new GridPoint(-32, -16), new GridPoint(32, 16)),
                Slots = encounter.Slots.Select(s => s with { InitialPosition = new GridPoint(s.SlotId == hero.SlotId ? -4 : 4, 0) })
                    .Concat(new[] { ally }).ToArray(),
                Controllers = encounter.Controllers.Select(c => c.ControlledSlots.Contains(enemy.SlotId)
                    ? c with { ControlledSlots = c.ControlledSlots.Concat(new[] { ally.SlotId }).ToArray() } : c).ToArray() };
            source = source with { Encounters = new[] { encounter },
                Units = source.Units.Select(u => u.UnitDefinitionId == hero.DefinitionId
                    ? u with { Mass = 10000, MomentumSpeed = 1 } : u with { ActionSpeed = source.Rules.ReferenceActionSpeed }).ToArray(),
                Actions = source.Actions.Select(a => a.ActionSpecId.Value.Contains("heavy_smash")
                    ? a with { Timing = new AttackTimingSpec(90, 30) } : a).ToArray() };
            var d = FormalAiBaseline.Build(source, AiPolicyKind.SustainedOffense, AiExecutionKind.UtilityBehaviorTree,
                false, false, new AiForecastSettings(360, true));
            var inputs = new BattleRuntimeInputs(20260922, 10);
            var initial = BattleInitializer.BuildInitialState(d, encounter.EncounterId, inputs);
            var attacker = initial.SlotToUnitId[enemy.SlotId]; var helper = initial.SlotToUnitId[ally.SlotId];
            var defender = initial.SlotToUnitId[hero.SlotId];
            var controller = d.Encounters[0].Controllers.Single(c => c.ControlledSlots.Contains(enemy.SlotId)).ControllerId;
            var composition = new ProductionBattleComposition(d, encounter.EncounterId, inputs);
            using var sim = BattleSimulation.Create(d, encounter.EncounterId, inputs, new BattleSimulationAssembly());
            composition.Attach(sim); sim.WindowManager.ScheduleWindow(0, helper, 60); sim.WindowManager.ScheduleWindow(61, attacker, 180);
            sim.Step(0, sim.CommandIngress.FreezeTick(0));
            var action = d.Actions.Single(a => a.ActionSpecId.Value.Contains("heavy_smash.radius_2")).ActionSpecId;
            Assert.That(sim.CommandIngress.FindEntry(controller).Submit(new CommandRequest(1,
                new ScheduleEditScope(sim.ScheduleRevision, sim.CurrentTurnWindow.WindowId),
                new ScheduleEditPayload(new ScheduleEditOperation[] { new AddOrdinaryPlanOperation(1, helper, action,
                    PrimaryTargetUnitId: defender, Facing: GridDirection.East) }))), Is.Null);
            for (long tick = 1; tick <= 61; tick++) sim.Step(tick, sim.CommandIngress.FreezeTick(tick));
            var context = composition.AiControllers.Single(a => a.IsRegistered(controller)).BuildContext(sim.DecisionSnapshotFor(controller), controller);
            Assert.That(sim.AdrenalineLedgerOf(defender).AvailableAdrenaline, Is.Zero);
            var request = new CommandRequest(62, new ScheduleEditScope(sim.ScheduleRevision, sim.CurrentTurnWindow.WindowId),
                new ScheduleEditPayload(new ScheduleEditOperation[] { new AddOrdinaryPlanOperation(1, attacker, action,
                    PrimaryTargetUnitId: defender, Facing: GridDirection.West) }));
            using var forecast = context.ForecastFactory(context.Snapshot);
            var replies = ((IAiDefenseForecast)forecast).EvaluateDefenses(request, context.ForecastSettings);
            using var reference = (AiForecastWorld)context.ForecastFactory(context.Snapshot);
            reference.UseFastForecast = false;
            var fullReplies = reference.EvaluateDefenses(request, context.ForecastSettings);
            Assert.That(ReplayEventComparison.CanonicalValue(replies),
                Is.EqualTo(ReplayEventComparison.CanonicalValue(fullReplies)), "Overlapping attack and resource reset");
            bool Block(AiDefenseForecast r) => r.Request.Payload is ReactionCommandPayload p && p.ReactionKind == ReactionCommandKind.Block;
            Assert.That(replies.Any(r => Block(r) && r.SubmittedAfterTick < 91 && r.Outcome.RejectionCode != null), Is.True);
            Assert.That(replies.Any(r => Block(r) && r.SubmittedAfterTick >= 91 && r.Outcome.RejectionCode == null), Is.True,
                "Known damage can fund a later reply even while the defender remains idle in the same window context.");
            var before = sim.CurrentSnapshot.Units.Single(u => u.UnitId == defender.Value);
            for (long tick = 62; tick <= 93; tick++) sim.Step(tick, sim.CommandIngress.FreezeTick(tick));
            var after = sim.CurrentSnapshot.Units.Single(u => u.UnitId == defender.Value);
            Assert.That(after.State, Is.EqualTo(before.State)); Assert.That((after.X, after.Y), Is.EqualTo((before.X, before.Y)));
            Assert.That(sim.AdrenalineLedgerOf(defender).AvailableAdrenaline, Is.GreaterThanOrEqualTo(2));
        }

        [TestCase(AiPolicyKind.SustainedOffense)]
        [TestCase(AiPolicyKind.SeekInterrupt)]
        [TestCase(AiPolicyKind.CautiousDefense)]
        public void RevisedHybridSerializesAndReplaysAndRejectsOldDefinition(AiPolicyKind policy)
        {
            var d = FormalAiBaseline.Build(BattleDefinitionFixture.Definition, policy, AiExecutionKind.UtilityBehaviorTree,
                true, false, new AiForecastSettings(360, true));
            using var sim = ProductionBattleComposition.Create(d, d.Encounters[0].EncounterId, new BattleRuntimeInputs(20260922, 10));
            var recorder = new ReplayRecorder(sim);
            for (long tick = 0; tick < 480 && !sim.IsEnded; tick++)
            {
                recorder.CaptureBeforeStep(); var result = sim.Step(tick, sim.CommandIngress.FreezeTick(tick)); recorder.RecordCommittedStep(result);
                Assert.That(result.Events.Events.OfType<CommandRejectedEvent>(), Is.Empty);
            }
            using var disk = new MemoryStream(); ReplayFile.Save(disk, recorder.BuildReplay()); disk.Position = 0;
            var replay = ReplayFile.Load(disk, d); Assert.That(replay.Submissions, Is.Empty);
            using var player = new ReplayPlayer(d); player.Load(replay); player.Play();
            while (!player.IsComplete && player.Deviation == null) player.AdvanceOneTick();
            Assert.That(player.Deviation, Is.Null);
            var old = FormalAiBaseline.Build(BattleDefinitionFixture.Definition, policy, AiExecutionKind.UtilityBehaviorTree,
                true, false, new AiForecastSettings(360));
            using var wrong = new ReplayPlayer(old);
            Assert.Throws<ProjectHero.Logic.LogicDefinitionException>(() => wrong.Load(replay));
        }
    }
}
