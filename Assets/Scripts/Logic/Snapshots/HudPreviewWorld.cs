using System;
using System.Collections.Generic;
using System.Linq;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Factions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Movement;
using ProjectHero.Logic.Snapshots;
using ProjectHero.Logic.Timeline;
using ProjectHero.Logic.Turns;
using ProjectHero.Logic.Units;

// These internal copy seams are exclusively for the Logic read port. They never restore a live
// battle, expose a simulation to View/AI, or copy ingresses, AI state, hidden plans or RNG state.
namespace ProjectHero.Logic.Units
{
    public sealed partial class UnitStateMachine
    {
        internal UnitStateMachine CopyForHud(LogicEventOutbox outbox) => new UnitStateMachine(_unitId, outbox)
        { CurrentState = CurrentState, PreviousState = PreviousState, StateStartTick = StateStartTick,
            StateEndTick = StateEndTick, NextOnExpire = NextOnExpire, Knockdown = Knockdown };
    }
}
namespace ProjectHero.Logic.Resources
{
    public sealed partial class AdrenalineLedger
    {
        internal void CopyPublicFactsTo(AdrenalineLedger target)
        {
            target.AvailableAdrenaline = AvailableAdrenaline; target.CycleId = CycleId;
            if (ReservationCount != 0)
            {
                target.PrepareReservations();
                foreach (var planId in _orderedPlanIds)
                {
                    var reservation = _reservations[planId.Value];
                    target._reservations.Add(planId.Value, new ReactionReservation(reservation.Amount, reservation.CycleId));
                    target._orderedPlanIds.Add(planId);
                }
            }
            target.ReceivedThresholdClaims = ReceivedThresholdClaims;
            if (_dealtThresholdClaims != null)
                target._dealtThresholdClaims = new SortedDictionary<long, int>(_dealtThresholdClaims);
        }
    }
}
namespace ProjectHero.Logic.Status
{
    public sealed partial class BuffSystem
    {
        internal void CopyPublicEffectsTo(BuffSystem target)
        {
            // Active effect instances/specifications are immutable public combat facts.
            foreach (var pair in _effectsById) target._effectsById.Add(pair.Key, pair.Value);
            foreach (var pair in _effectsByUnit) target._effectsByUnit.Add(pair.Key, new List<StatusEffectInstance>(pair.Value));
        }
    }
}
namespace ProjectHero.Logic.Movement
{
    public sealed partial class LogicGridMovementAuthority
    {
        internal void CopyVisiblePathsTo(LogicGridMovementAuthority target, HashSet<long> visible)
        {
            foreach (var segment in AllSegmentsOrdered())
                if (visible.Contains(segment.ActionPlanId.Value)) target._segments.Add(new ReservationKey(segment.ActionPlanId, segment.StepIndex), segment);
            foreach (var reservation in _grid.AllReservationsOrdered())
                if (visible.Contains(reservation.ActionPlanId.Value))
                {
                    string error = target._grid.TryReserve(reservation);
                    if (error != null) throw new LogicDefinitionException(error);
                }
        }
    }
    public sealed partial class DodgeRelocationAuthority
    {
        internal void CopyVisibleDestinationsTo(DodgeRelocationAuthority target, HashSet<long> visible)
        {
            foreach (var pair in _reservations)
                if (visible.Contains(pair.Value.ReactionPlanId.Value)) target._reservations.Add(pair.Key, pair.Value);
        }
    }
}
namespace ProjectHero.Logic.Timeline
{
    public sealed partial class ReactionOpportunitySystem
    {
        internal IReadOnlyList<UnitId> HudTargets(ActionPlan sourcePlan)
            => _definition.FindAction(sourcePlan.ActionSpecId)?.Payload is AttackPayloadSpec attack
                ? CollectDefenders(sourcePlan, attack, sourcePlan.StartTick) : Array.Empty<UnitId>();

        internal void CopyVisibleOpportunitiesTo(ReactionOpportunitySystem target, HashSet<long> visible)
        {
            foreach (var source in _active)
            {
                if (!visible.Contains(source.SourceAttackPlanId.Value) && !visible.Contains(source.BoundActionPlanId.Value)) continue;
                var options = source.Options.Select(o => new ReactionOptionRuntime(o.Option, o.IsPublished)
                    { IsOpen = o.IsOpen, OutcomeCode = o.OutcomeCode }).ToList();
                target._active.Add(new ReactionOpportunityRuntime(source.Id, source.SourceAttackPlanId,
                    source.DefenderUnitId, source.TelegraphTick, source.SourceImpactTick, options)
                { State = source.State, CloseReason = source.CloseReason, ClosedAtTick = source.ClosedAtTick,
                    BoundActionPlanId = source.BoundActionPlanId, AcceptedActionSpecId = source.AcceptedActionSpecId });
            }
        }
    }
}
namespace ProjectHero.Logic.Turns
{
    public sealed partial class ConcurrentActionSystem
    {
        internal void CopyPublicAuthorizationTo(ConcurrentActionSystem target)
        { target.HeroUnitId = HeroUnitId; target.IsActive = IsActive;
            target.ActiveWindowId = ActiveWindowId; target.ActivePlayerUnitId = ActivePlayerUnitId; }
    }
    public sealed partial class TurnWindowManager
    {
        internal void CopyPublicWindowsTo(TurnWindowManager target)
        {
            TurnWindow Copy(TurnWindow w)
            {
                var copy = new TurnWindow(w.WindowId, w.OwnerUnitId, w.OpenedAtTick, w.DurationTicks, w.Partner);
                if (w.OwnerSealed) copy.Seal(w.OwnerUnitId);
                if (w.PartnerSealed) copy.Seal(w.Partner);
                if (!w.IsAcceptingSubmissions) copy.RequestClose(w.CloseReason.Value);
                if (!w.IsOpen) copy.FinalizeClose();
                return copy;
            }
            target.CurrentWindow = CurrentWindow == null ? null : Copy(CurrentWindow);
            target.LastClosedWindowId = LastClosedWindowId; target.LastClosedAtTick = LastClosedAtTick;
            target.LastClosedOwnerUnitId = LastClosedOwnerUnitId; target._nextWindowOrdinal = _nextWindowOrdinal;
            foreach (var pair in _closedIndex) target._closedIndex.Add(pair.Key, Copy(pair.Value));
            foreach (var w in _closedWindows) target._closedWindows.Add(target._closedIndex[w.WindowId.Value]);
            foreach (var pair in _futureSchedule) target._futureSchedule.Add(pair.Key, new List<ScheduledTurnWindowRequest>(pair.Value));
            target.RefreshNextWindowTick();
        }
    }
}
namespace ProjectHero.Logic.Simulation
{
    public sealed partial class BattleSimulation
    {
        internal void CloseHudScheduleTransaction(ProjectHero.Logic.Timeline.ScheduleEditTransactionResult result, long tick)
        { TerminateRemovedPlans(result, tick); SyncScheduleRevision(); }
        private LogicSnapshot _hudCacheSnapshot;
        private readonly bool _isHudCopy;
        private readonly Dictionary<ControllerId, HudPreviewService> _hudServices = new Dictionary<ControllerId, HudPreviewService>();

        /// <summary>Read port, available only at committed boundaries. No Step system calls this port.</summary>
        public HudPreviewService HudPreviewFor(ControllerId controller)
        {
            if (_eventTick != _tick || (_tick >= 0 && CurrentSnapshot.Tick != _tick)) throw new InvalidOperationException("HUD_REQUIRES_COMMITTED_SNAPSHOT");
            if (!ReferenceEquals(_hudCacheSnapshot, _currentSnapshot))
            { _hudServices.Clear(); _hudCacheSnapshot = _currentSnapshot; }
            if (!_hudServices.TryGetValue(controller, out var service))
            {
                if (string.IsNullOrEmpty(controller.Value)) throw new ArgumentException("HUD requires a controller");
                var decision = DecisionSnapshotFor(controller);
                var visible = new HashSet<long>(decision.VisiblePlans.Concat(decision.OwnPlans).Select(p => p.ActionPlanId));
                // Freeze the sanitized input once. Later queries on this service remain about this boundary.
                var template = CopyHudWorld(visible);
                service = new HudPreviewService(decision, template, () => template.CopyHudWorld(visible));
                _hudServices.Add(controller, service);
            }
            return service;
        }

        private bool CanCopyForecastOccupancy(BattleSimulation copy)
        {
            if (_logicGrid.UseTriangleOccupancy != copy._logicGrid.UseTriangleOccupancy) return false;
            int alive = 0;
            foreach (var unit in _units)
            {
                if (!unit.IsAlive) continue;
                alive++;
                if (!_logicGrid.MatchesOccupant(unit.UnitId, unit.Position, unit.Facing,
                    copy._unitVolumeTables.VolumeDirectionsOf(unit.DefinitionId))) return false;
            }
            return alive == _logicGrid.OccupantCount;
        }

        private BattleSimulation CopyHudWorld(HashSet<long> visible, long? decisionBoundary = null,
            DefenseBranchPoint branch = null, bool aiFork = false)
        {
            var initial = branch != null ? branch.Initial.ForkForPreview()
                : BattleInitializer.BuildInitialState(_definition, _encounterId, new BattleRuntimeInputs(0, 0));
            var production = _assembly.TurnWindowSchedule as ProductionBattleComposition;
            bool filteredFork = aiFork && _isHudCopy && _dynamicSpawns.Count == 0;
            // Dynamic units are registered below while rebuilding the public world. Copying
            // their schedule as well would insert them twice.
            bool copySchedule = filteredFork && production != null && _units.Count == initial.InitialUnits.Count
                && _assembly.DecisionObservers.Count == 0 && _assembly.AiRuntimeStates == null;
            var composition = copySchedule ? new ProductionBattleComposition(production)
                : production != null ? new ProductionBattleComposition(_definition, initial) : null;
            var assembly = copySchedule ? composition.Assembly : new BattleSimulationAssembly(turnWindowSchedule: composition);
            var copy = new BattleSimulation(_definition, _encounterId, initial.RuntimeInputs,
                assembly, previewInitialization: initial, aiFork: aiFork);
            if (aiFork) copy._logicGrid.ForecastGeometry = _logicGrid.ForecastGeometry;
            composition?.Attach(copy);
            if (_displacementSolver is ProjectHero.Logic.Interactions.ForcedDisplacementSolver geometry
                && copy._displacementSolver is ProjectHero.Logic.Interactions.ForcedDisplacementSolver targetGeometry)
                geometry.CopyStaticGeometryTo(targetGeometry);
            // BuildUnitSnapshots replaces changed records without mutating its prior projection.
            // Reuse only data from the already sanitized attack, never the live world's projection.
            if (branch != null) copy._unitProjection = _unitProjection;
            bool copiedOccupancy = filteredFork && CanCopyForecastOccupancy(copy);
            if (copiedOccupancy)
            {
                _logicGrid.CopyOccupancyTo(copy._logicGrid);
                if (branch != null) copy._dodgeRelocation.SeedSpaceUnits(branch.SpaceUnits);
            }
            foreach (var source in _units)
            {
                var unit = new UnitRuntimeState { UnitId = source.UnitId, DefinitionId = source.DefinitionId,
                    FactionId = source.FactionId, Traits = source.Traits, Position = source.Position, Facing = source.Facing,
                    HealthQ10 = source.HealthQ10, IsAlive = source.IsAlive, DeathProcessed = !source.IsAlive,
                    AvailableAdrenaline = source.AvailableAdrenaline, AdrenalineCycleId = source.AdrenalineCycleId,
                    ForcedMotion = source.ForcedMotion,
                    StateMachine = source.StateMachine.CopyForHud(copy._outbox) };
                copy._units.Add(unit); copy._unitsById.Add(unit.UnitId.Value, unit);
                if (copy._adrenaline.Find(unit.UnitId) == null)
                {
                    ((FactionRelationResolver)copy._factionResolver).RegisterCreatedUnit(unit.UnitId, unit.FactionId, unit.Traits);
                    copy._adrenaline.Register(unit.UnitId, 0, 0);
                    var controller = ControllerOf(unit.UnitId);
                    if (!string.IsNullOrEmpty(controller.Value)) copy.RegisterControllerBinding(controller, new[] { unit.UnitId });
                    composition?.RegisterCreatedUnit(unit.UnitId, _definition.FindUnit(unit.DefinitionId), controller);
                }
                _adrenaline.Find(unit.UnitId).CopyPublicFactsTo(copy._adrenaline.Find(unit.UnitId));
                if (!unit.IsAlive) { copy._notifiedLifecycleUnitIds.Add(unit.UnitId.Value); continue; }
                if (copiedOccupancy) continue;
                var directions = copy._unitVolumeTables.VolumeDirectionsOf(unit.DefinitionId);
                string error = directions == null ? copy._logicGrid.RegisterUnitWithPointFootprint(unit.UnitId, unit.Position, unit.Facing)
                    // Reuse only the published footprint, never pending destinations or reservations.
                    : copy._logicGrid.RegisterUnit(unit.UnitId, unit.Position, unit.Facing, directions, _logicGrid);
                if (error != null) throw new LogicDefinitionException(error);
            }
            foreach (var source in _scheduleAuthority.Registry.ActivePlans)
                if (visible.Contains(source.ActionPlanId.Value)) copy._scheduleAuthority.RegisterPlan(source.CopyForPreview());
            foreach (var lane in _scheduleAuthority.Lanes)
                if (lane.IsSubmissionLocked)
                    copy._scheduleAuthority.LockLaneSubmissions(lane.UnitId, lane.SubmissionLockReason);
            _movementAuthority.CopyVisiblePathsTo(copy._movementAuthority, visible);
            _dodgeRelocation.CopyVisibleDestinationsTo(copy._dodgeRelocation, visible);
            _reactionSystem.CopyVisibleOpportunitiesTo(copy._reactionSystem, visible);
            _windowManager.CopyPublicWindowsTo(copy._windowManager);
            production?.CopyRoundTo(composition);
            _concurrentAction.CopyPublicAuthorizationTo(copy._concurrentAction);
            _buffSystem.CopyPublicEffectsTo(copy._buffSystem);
            // Independent counters are derived solely from visible identifiers; never copy live ID/RNG/AI state.
            while (copy._idGenerator.NextUnitIdValue <= _units.Max(u => u.UnitId.Value)) copy._idGenerator.NextUnitId();
            long latestPlanId = Math.Max(visible.DefaultIfEmpty().Max(),
                copy._units.Max(u => u.ForcedMotion?.SourcePlanId.Value ?? 0));
            while (copy._idGenerator.NextActionPlanIdValue <= latestPlanId) copy._idGenerator.NextActionPlanId();
            long opportunityMax = copy._reactionSystem.ActiveOpportunities.Select(o => o.Id.Value).DefaultIfEmpty().Max();
            while (copy._idGenerator.NextReactionOpportunityIdValue <= opportunityMax) copy._idGenerator.NextReactionOpportunityId();
            long windowMax = Math.Max(_windowManager.LastClosedWindowId, _windowManager.CurrentWindow?.WindowId.Value ?? 0);
            while (copy._idGenerator.NextWindowIdValue <= windowMax) copy._idGenerator.NextWindowId();
            long boundary = decisionBoundary ?? _tick;
            copy._tick = boundary; copy._eventTick = boundary; copy._battleEnd = _battleEnd;
            copy._scheduleRevision = _scheduleRevision; copy._scheduleAuthority.SetRevision(_scheduleRevision);
            if (boundary >= 0) copy._ingress.FreezeTick(boundary);
            copy._currentSnapshot = branch?.Snapshot ?? copy.BuildSnapshot(Math.Max(0, boundary));
            if (branch != null) branch.Snapshot = copy._currentSnapshot;
            return copy;
        }
        internal bool HudHasRecurringWindows => _assembly.TurnWindowSchedule is ProductionBattleComposition;

        // On an isolated forecast copy, only window phases can change the result in this idle state.
        internal bool CanProjectIdleWindows => HudHasRecurringWindows
            && _dynamicSpawns.Count == 0 && _windowManager.ScheduledWindowCount == 0
            && _scheduleAuthority.Registry.ActivePlans.Count == 0 && _reactionSystem.ActiveOpportunities.Count == 0
            // A fully resolved death is also stationary. Pending deaths still require an actual Step.
            && _units.All(unit => ((unit.IsCombatEffective && unit.StateMachine.CurrentState == UnitState.Idle)
                    || (unit.DeathProcessed && !unit.IsAlive && unit.StateMachine.CurrentState == UnitState.Dead))
                && !unit.StateMachine.HasFiniteEndTick && unit.ForcedMotion == null && _buffSystem.ActiveEffectsOf(unit.UnitId).Count == 0)
            && EvaluateConfiguredResultCode() == null;

        internal void AdvanceIdleWindow(long limit)
        {
            long tick = _tick + 1;
            // While a window accepts submissions, the next change is its expiry at EndTick - 1.
            if (_windowManager.CurrentWindow is { IsAcceptingSubmissions: true } current)
                tick = Math.Min(limit, Math.Max(tick, current.EndTick - 1));
            _eventTick = tick;
            OpenDueWindows(tick);
            CloseRequestedWindowAndScheduleNext(tick);
            _tick = tick;
        }
    }
}
