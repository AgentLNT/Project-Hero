using System;
using System.Collections.Generic;
using ProjectHero.Logic;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Movement;
using ProjectHero.Logic.Simulation;
using ProjectHero.Logic.Snapshots;
using ProjectHero.Logic.Timeline;

namespace ProjectHero.Core.Compatibility.Runtime.Input
{
    /// <summary>Player port with a fixed registered identity, read projections, and the single ingress.</summary>
    public sealed class RuntimeViewLogicPort : IViewLogicPort, IViewPreviewPort, IViewCommandReceiptPort
    {
        private readonly BattleSimulation _simulation;
        private readonly CommandIngressEntry _entry;
        private readonly Func<bool> _paused;
        private LogicSnapshot _projectedSnapshot;
        private DecisionSnapshot _decision;
        private IReadOnlyList<AdrenalineLedgerSnapshot> _adrenaline;
        private IReadOnlyList<ReactionOpportunitySnapshot> _reactions;
        private LogicSnapshot _heldSnapshot;
        private HudPreviewService _heldPreviews;
        private long _heldTick;

        internal void HoldCommittedProjection()
        {
            RefreshProjection();
            _heldTick = _simulation.Tick;
            _heldPreviews = _simulation.HudPreviewFor(ControllerId);
            _heldSnapshot = _projectedSnapshot;
        }

        internal void ReleaseCommittedProjection()
        {
            _heldSnapshot = null;
            _heldPreviews = null;
        }

        public bool IsAwaitingAiDecision => _heldSnapshot != null;
        private LogicSnapshot Snapshot => _heldSnapshot ?? _simulation.CurrentSnapshot;

        private void RefreshProjection()
        {
            if (IsAwaitingAiDecision) return;
            if (ReferenceEquals(_projectedSnapshot, _simulation.CurrentSnapshot) && _decision != null) return;
            var current = _simulation.CurrentSnapshot;
            var decision = _simulation.DecisionSnapshotFor(ControllerId);
            _adrenaline = decision.AdrenalineLedgers;
            var reactions = new List<ReactionOpportunitySnapshot>();
            foreach (var opportunity in current.ReactionOpportunities)
                if (_simulation.CommandAuthority.CanControl(ControllerId, new UnitId(opportunity.DefenderUnitId))) reactions.Add(opportunity);
            _reactions = reactions.AsReadOnly();
            _decision = decision; _projectedSnapshot = current;
        }
        internal RuntimeViewLogicPort(BattleSimulation simulation, ControllerId controller, Func<bool> paused)
        {
            _simulation = simulation;
            _entry = simulation.CommandIngress.FindEntry(controller);
            if (_entry == null || _entry.SourceKind != ProjectHero.Logic.Definitions.CommandSourceKind.Player)
                throw new LogicDefinitionException("VIEW_PLAYER_CONTROLLER_INVALID", controller.Value);
            ControllerId = controller; _paused = paused;
        }
        public long CurrentTick => IsAwaitingAiDecision ? _heldTick : _simulation.Tick;
        public long ScheduleRevision => IsAwaitingAiDecision ? _decision.ScheduleRevision : _simulation.ScheduleRevision;
        public bool IsBattleEnded => IsAwaitingAiDecision ? _heldSnapshot.BattleEnd.IsEnded : _simulation.IsEnded || _simulation.IsDisposed;
        public bool IsPaused => IsAwaitingAiDecision || _paused();
        public ControllerId ControllerId { get; }
        public DecisionSnapshot DecisionSnapshot { get { RefreshProjection(); return _decision; } }
        public HudPreviewService HudPreviews => _heldPreviews ?? _simulation.HudPreviewFor(ControllerId);
        public ConcurrentActionSnapshot ConcurrentAction => Snapshot.ConcurrentAction;
        public long LastSubmittedOrdinal { get; private set; }
        internal string PrepareDuelCommit(CommandRequest request) => IsAwaitingAiDecision ? "VIEW_AI_THINKING"
            : _simulation.PrepareDuelCommit(ControllerId, request);
        public ViewCommandReceipt ReceiptFor(long targetTick, long ordinal, ProjectHero.Logic.Events.EventBatch events)
        {
            if (IsAwaitingAiDecision || events.Tick != targetTick) return null;
            foreach (var rejected in _simulation.LastCommandSet.IngressRejections)
                if (rejected.ControllerId == ControllerId && rejected.ProducerOrdinal == ordinal)
                    return new ViewCommandReceipt(targetTick, ordinal, false, rejected.ReasonCode);
            foreach (var envelope in _simulation.LastCommandSet.Envelopes)
            {
                if (envelope.ControllerId != ControllerId || envelope.ProducerOrdinal != ordinal) continue;
                foreach (var fact in events.Events)
                    if (fact is ProjectHero.Logic.Events.CommandRejectedEvent rejected && rejected.CommandSequence == envelope.CommandSequence)
                        return new ViewCommandReceipt(targetTick, ordinal, false, rejected.ReasonCode);
                return new ViewCommandReceipt(targetTick, ordinal, true, null);
            }
            return null;
        }
        public WindowId? OpenWindowId => Snapshot.WindowManager.Windows.FindOpenWindow();
        public TurnWindowSnapshot CurrentWindow
        {
            get
            {
                foreach (var window in Snapshot.WindowManager.Windows)
                    if (window.IsOpen) return window.Partner != 0 && DecisionSnapshot.OwnWindow != null
                        ? DecisionSnapshot.OwnWindow : window;
                return null;
            }
        }
        public IReadOnlyList<AdrenalineLedgerSnapshot> AllAdrenaline
        {
            get
            {
                RefreshProjection(); return _adrenaline;
            }
        }
        public bool TryGetOwnTerminalPlan(ActionPlanId id, out ActionPlanSnapshot snapshot)
        {
            if (IsAwaitingAiDecision) { snapshot = null; return false; }
            var plan = _simulation.ScheduleAuthority.Registry.Find(id);
            if (plan == null || !plan.IsTerminal || !_simulation.CommandAuthority.CanControl(ControllerId, plan.OwnerUnitId))
            { snapshot = null; return false; }
            snapshot = _simulation.ScheduleAuthority.Registry.FindFrozenTerminal(id); return snapshot != null;
        }
        public IReadOnlyList<GridPoint> DodgeDestinations(ReactionOpportunityId opportunity, ActionSpecId action)
        {
            if (IsAwaitingAiDecision) return Array.Empty<GridPoint>();
            foreach (var unit in DecisionSnapshot.ControlledUnitIds)
                foreach (var candidate in _simulation.AiReactionOpportunities.PublishedOpportunitiesFor(unit, CurrentTick))
                    if (candidate.ReactionOpportunityId == opportunity)
                        foreach (var option in candidate.Options)
                            if (option.ActionSpecId == action)
                                return candidate.DodgeDestinations?.Candidates ?? Array.Empty<GridPoint>();
            return Array.Empty<GridPoint>();
        }
        public DodgeCancellationPreview PreviewDodge(ReactionOpportunityId id, ActionSpecId action, GridPoint destination, long? startTick = null)
        {
            if (IsAwaitingAiDecision) return new DodgeCancellationPreview("VIEW_AI_THINKING", Array.Empty<ActionPlanId>());
            ReactionOpportunitySnapshot opportunity = null;
            foreach (var item in ReactionOpportunitiesOf(ControllerId))
                if (item.ReactionOpportunityId == id.Value) opportunity = item;
            var spec = _simulation.Definition.FindAction(action);
            if (opportunity == null || !(spec?.Timing is DodgeReactionTimingSpec timing))
                return new DodgeCancellationPreview("REACTION_OPPORTUNITY_CLOSED", Array.Empty<ActionPlanId>());
            bool offered = false;
            foreach (var option in opportunity.Options ?? Array.Empty<ReactionOptionSnapshot>())
                if (option.ActionSpecId == action.Value && option.IsOpen && option.IsPublished
                    && _simulation.CommandIngress.NextDefaultTargetTick <= option.ResponseDeadlineTick) offered = true;
            if (!offered) return new DodgeCancellationPreview("REACTION_OPPORTUNITY_CLOSED", Array.Empty<ActionPlanId>());
            var interval = _simulation.ReactionOpportunities.PreviewStart(id,action,_simulation.CommandIngress.NextDefaultTargetTick,startTick);
            if (!interval.Succeeded) return new DodgeCancellationPreview(interval.RejectionCode,Array.Empty<ActionPlanId>());
            string error = EvaluateDodgeDestination(opportunity, action, destination, interval.EndTick);
            if (error != null) return new DodgeCancellationPreview(error, Array.Empty<ActionPlanId>());
            var ids = new List<ActionPlanId>();
            foreach (var move in _simulation.DodgeMovementInvalidation.QueryFutureEditableMoves(
                new UnitId(opportunity.DefenderUnitId), interval.StartTick))
            {
                ids.Add(move.ActionPlanId);
            }
            return new DodgeCancellationPreview(null, ids.AsReadOnly());
        }

        public CommandIngressRejection SubmitCommand(CommandRequest request)
        {
            if (IsPaused) throw new LogicDefinitionException("VIEW_INPUT_PAUSED", "");
            if (request.TargetTick != _simulation.CommandIngress.NextDefaultTargetTick)
                throw new LogicDefinitionException("VIEW_REQUEST_TARGET_NOT_NEXT_BOUNDARY", "");
            long ordinal = _entry.NextProducerOrdinal;
            var error = _entry.Submit(request);
            if (error == null) LastSubmittedOrdinal = ordinal;
            return error;
        }
        public bool TryGetPlanSnapshot(ActionPlanId id, out ActionPlanSnapshot plan)
        {
            foreach (var p in DecisionSnapshot.VisiblePlans)
                if (p.ActionPlanId == id.Value) { plan = p; return true; }
            plan = null; return false;
        }
        public bool TryFindEditablePlan(ActionPlanId id, out ActionPlanSnapshot plan)
        {
            foreach (var p in DecisionSnapshot.EditablePlansOf(ControllerId))
                if (p.ActionPlanId == id.Value) { plan = p; return true; }
            plan = null; return false;
        }
        public IReadOnlyList<ActionPlanSnapshot> EditablePlansOf(ControllerId controller)
            => controller == ControllerId ? DecisionSnapshot.EditablePlansOf(controller) : Array.Empty<ActionPlanSnapshot>();
        public bool TryGetActionType(string id, out ActionType type)
        {
            var spec = _simulation.Definition.FindAction(new ActionSpecId(id));
            type = spec == null ? default : spec.Type; return spec != null;
        }
        public IReadOnlyList<ReactionOpportunitySnapshot> ReactionOpportunitiesOf(ControllerId controller)
        {
            if (controller != ControllerId) return Array.Empty<ReactionOpportunitySnapshot>();
            RefreshProjection(); return _reactions;
        }
        public string DescribeDodgeDestinationRejection(UnitId defender, ActionSpecId specId, GridPoint destination)
        {
            if (IsAwaitingAiDecision) return "VIEW_AI_THINKING";
            if (!_simulation.CommandAuthority.CanControl(ControllerId, defender)) return "ISSUER_CANNOT_CONTROL_UNIT";
            var spec = _simulation.Definition.FindAction(specId);
            if (!(spec?.Payload is DodgePayloadSpec)) return "REACTION_ACTION_NOT_DODGE";
            foreach (var opportunity in ReactionOpportunitiesOf(ControllerId))
                if (opportunity.DefenderUnitId == defender.Value && opportunity.Options != null)
                    foreach (var option in opportunity.Options)
                        if (option.ActionSpecId == specId.Value && option.IsOpen)
                            return EvaluateDodgeDestination(opportunity, specId, destination);
            return "REACTION_OPPORTUNITY_CLOSED";
        }
        public string DescribeDodgeDestinationRejectionForOpportunity(ReactionOpportunityId id,
            UnitId defender, ActionSpecId specId, GridPoint destination)
        {
            if (IsAwaitingAiDecision) return "VIEW_AI_THINKING";
            foreach (var opportunity in ReactionOpportunitiesOf(ControllerId))
            {
                if (opportunity.ReactionOpportunityId != id.Value || opportunity.DefenderUnitId != defender.Value) continue;
                foreach (var option in opportunity.Options ?? Array.Empty<ReactionOptionSnapshot>())
                    if (option.ActionSpecId == specId.Value && option.IsOpen && option.IsPublished
                        && _simulation.CommandIngress.NextDefaultTargetTick <= option.ResponseDeadlineTick)
                        return EvaluateDodgeDestination(opportunity, specId, destination);
            }
            return "REACTION_OPPORTUNITY_CLOSED";
        }
        private string EvaluateDodgeDestination(ReactionOpportunitySnapshot opportunity, ActionSpecId specId, GridPoint destination, long? endTick = null)
        {
            var defender = new UnitId(opportunity.DefenderUnitId);
            if (!_simulation.CommandAuthority.CanControl(ControllerId, defender)) return "ISSUER_CANNOT_CONTROL_UNIT";
            if (!(_simulation.Definition.FindAction(specId)?.Payload is DodgePayloadSpec dodge)) return "REACTION_ACTION_NOT_DODGE";
            if (!_simulation.LogicGrid.TryGetAnchor(defender, out var from)
                || !_simulation.LogicGrid.TryGetFacing(defender, out var facing)) return "LOGIC_GRID_UNIT_UNKNOWN";
            return _simulation.DodgeRelocation.EvaluateDestination(new DodgeDestinationReservation(
                new ReactionOpportunityId(opportunity.ReactionOpportunityId), default, defender, facing,
                from, destination, dodge.MaxDistanceSteps, dodge.Pattern.Directions,
                opportunity.SourceImpactTick, _simulation.CommandIngress.NextDefaultTargetTick, 0,
                endTick ?? checked(opportunity.SourceImpactTick + ((DodgeReactionTimingSpec)_simulation.Definition.FindAction(specId).Timing).DurationTicks)));
        }
        public ScheduleEditTransactionResult Preview(IReadOnlyList<ScheduleEditOperation> operations)
        {
            if (IsAwaitingAiDecision) return ScheduleEditTransactionResult.Rejected("VIEW_AI_THINKING", ScheduleRevision);
            foreach (var operation in operations)
            {
                UnitId owner;
                if (operation is AddOrdinaryPlanOperation add) owner = add.OwnerUnitId;
                else if (TryFindEditablePlan(operation.PlanId, out var plan)) owner = new UnitId(plan.OwnerUnitId);
                else return ScheduleEditTransactionResult.Rejected("PLAN_NOT_EDITABLE", ScheduleRevision);
                if (!_simulation.CommandAuthority.CanControl(ControllerId, owner))
                    return ScheduleEditTransactionResult.Rejected("ISSUER_CANNOT_EDIT_PLAN", ScheduleRevision);
            }
            return _simulation.ScheduleEditor.Apply(operations, _simulation.CommandIngress.NextDefaultTargetTick,
                ScheduleRevision, ScheduleRevision, preview: true, expectedWindowId: OpenWindowId, issuer: ControllerId);
        }
    }
    internal static class ViewWindowLookup
    {
        internal static WindowId? FindOpenWindow(this IReadOnlyList<TurnWindowSnapshot> windows)
        {
            foreach (var window in windows)
                if (window.IsOpen && window.IsAcceptingSubmissions) return new WindowId(window.WindowId);
            return null;
        }
    }
}
