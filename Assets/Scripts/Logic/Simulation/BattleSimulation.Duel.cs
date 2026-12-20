using System;
using System.Collections.Generic;
using System.Linq;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Turns;

namespace ProjectHero.Logic.Simulation
{
    public sealed partial class BattleSimulation
    {
        private UnitId _committingDuelist;
        private readonly Dictionary<WindowCommandPayload, IReadOnlyList<ScheduleEditOperation>> _duelReplies = new();
        private long _preparedAt = long.MinValue;

        // The response is derived from the last committed boundary. Replay follows the same path
        // before advancing effects or positions. An unconfirmed hand is never published to another controller.
        public string PrepareDuelCommit(ControllerId issuer, CommandRequest request)
        {
            var window = CurrentTurnWindow;
            if (request?.Payload is not WindowCommandPayload { WindowKind: WindowCommandKind.CommitDuel } payload
                || request.Scope is not WindowCommandScope scope || window == null || !window.Partner.IsValid
                || window.WindowId != scope.ExpectedWindowId || !window.IsAcceptingSubmissions
                || request.TargetTick != _tick + 1 || !window.Owns(payload.Actor)
                || !_controllerUnitAuthority.CanControl(issuer, payload.Actor)) return TurnWindowCodes.STALE_OR_CLOSED_WINDOW;
            var opponent = payload.Actor == window.OwnerUnitId ? window.Partner : window.OwnerUnitId;
            if (!MaySeal(window, payload.Actor, opponent)) return "DUEL_WAIT_OR_SEALED";
            var ops = payload.DuelPlan ?? Array.Empty<ScheduleEditOperation>();
            if (ops.Any(op => op is not AddOrdinaryPlanOperation add || add.OwnerUnitId != payload.Actor)) return "DUEL_PLAN_INVALID";
            if (_preparedAt != _tick) { _duelReplies.Clear(); _preparedAt = _tick; }
            var attacks = Array.Empty<long>();
            if (ops.Count > 0)
            {
                var validated = _scheduleEditor.Apply(ops, request.TargetTick, ScheduleRevision, ScheduleRevision, true,
                    expectedWindowId: window.WindowId, issuer: issuer);
                if (!validated.Succeeded) return validated.RejectionCode;
                attacks = validated.PreviewPlans.Where(p => _definition.FindAction(new ActionSpecId(p.Plan.ActionSpecId)).Type == ActionType.Attack)
                    .Select(p => p.Plan.ImpactTick).ToArray();
            }
            var ai = ControllerOf(opponent);
            if (!window.IsSealed(opponent) && IsUnitAlive(opponent) && _ingress.FindEntry(ai)?.SourceKind == CommandSourceKind.Ai
                && !_duelReplies.ContainsKey(payload))
                _duelReplies[payload] = BuildAiDuelPlan(opponent, payload.Actor, ai, request.TargetTick, attacks);
            return null;
        }

        private string CheckInitiativeReaction(UnitId actor, ActionType reaction, long start)
        {
            if (FindUnitStateMachine(actor)?.CurrentState != Units.UnitState.Idle ||
                _scheduleAuthority.FindLane(actor)?.Plans.Any(p => p.IsRunning && p.StartTick <= _eventTick && _eventTick < p.EndTick) == true)
                return "REACTION_ACTOR_BUSY";
            var window = CurrentTurnWindow;
            if (reaction == ActionType.Dodge && window?.Partner.IsValid == true && window.Owns(actor)
                && window.IsSealed(actor) && DodgeMovementInvalidation.QueryFutureEditableMoves(actor, start)
                    .Any(p => p.SubmittedWindowId == window.WindowId))
                return "DUEL_DODGE_WOULD_CANCEL_MOVE";
            return null;
        }

        private bool DuelEditAllowed(ScheduleEditOperation op, bool preview)
        {
            var window = CurrentTurnWindow;
            if (window == null || !window.Partner.IsValid || op == null) return true;
            var actor = op is AddOrdinaryPlanOperation add ? add.OwnerUnitId
                : _scheduleAuthority.Registry.Find(op.PlanId)?.OwnerUnitId ?? default;
            if (!window.Owns(actor)) return true;
            return !window.IsSealed(actor) && (preview || _committingDuelist == actor || _isHudCopy);
        }

        private int InitiativeOf(UnitId actor) => _definition.FindUnit(_unitsById[actor.Value].DefinitionId).Initiative;

        private bool MaySeal(TurnWindow window, UnitId actor, UnitId opponent)
            => IsUnitAlive(actor) && !window.IsSealed(actor) && (InitiativeOf(actor) <= InitiativeOf(opponent)
                || window.IsSealed(opponent) || !IsUnitAlive(opponent));

        private string CommitDuelFromCommand(WindowCommandPayload payload, WindowId expected, ControllerId issuer, long tick)
        {
            var window = CurrentTurnWindow;
            var actor = payload.Actor;
            if (window == null || !window.Partner.IsValid || !window.Owns(actor) || expected != window.WindowId
                || !window.IsAcceptingSubmissions) return TurnWindowCodes.STALE_OR_CLOSED_WINDOW;
            var opponent = actor == window.OwnerUnitId ? window.Partner : window.OwnerUnitId;
            if (!MaySeal(window, actor, opponent)) return "DUEL_WAIT_OR_SEALED";
            var ops = payload.DuelPlan ?? Array.Empty<ScheduleEditOperation>();
            if (ops.Any(op => !(op is AddOrdinaryPlanOperation add) || add.OwnerUnitId != actor)) return "DUEL_PLAN_INVALID";
            var code = SealPlan(actor, issuer, ops, tick, _batchBaseScheduleRevision);
            if (code == null && !window.IsSealed(opponent) && _duelReplies.TryGetValue(payload, out var reply))
            {
                var ai = ControllerOf(opponent);
                if (SealPlan(opponent, ai, reply, tick, _batchBaseScheduleRevision) != null) window.Seal(opponent);
            }
            else if (code == null) PlanAiDuels(tick, _batchBaseScheduleRevision);
            return code;
        }

        private string SealPlan(UnitId actor, ControllerId issuer, IReadOnlyList<ScheduleEditOperation> ops, long tick, long revision)
        {
            var window = CurrentTurnWindow;
            if (ops.Count > 0)
            {
                _committingDuelist = actor;
                try
                {
                    var result = _scheduleEditor.Apply(ops, tick, revision, revision, false,
                        expectedWindowId: window.WindowId, issuer: issuer);
                    if (!result.Succeeded) return result.RejectionCode;
                    _planCommandProcessor.CommittedTransactionSink?.Invoke(result, _eventTick);
                }
                finally { _committingDuelist = default; }
            }
            window.Seal(actor);
            return null;
        }

        private void PlanAiDuels(long start, long? batchRevision = null)
        {
            // Preview worlds have no decision observers. Hidden hands must never be generated by a forecast.
            if (_assembly.DecisionObservers.Count == 0) return;
            var window = CurrentTurnWindow;
            foreach (var actor in new[] { window.Partner, window.OwnerUnitId })
            {
                var opponent = actor == window.OwnerUnitId ? window.Partner : window.OwnerUnitId;
                var controller = ControllerOf(actor);
                if (!MaySeal(window, actor, opponent)
                    || _ingress.FindEntry(controller)?.SourceKind != CommandSourceKind.Ai) continue;
                long revision = batchRevision ?? _scheduleAuthority.ScheduleRevision;
                var ops = BuildAiDuelPlan(actor, opponent, controller, start);
                if (SealPlan(actor, controller, ops, start, revision) != null)
                    SealPlan(actor, controller, Array.Empty<ScheduleEditOperation>(), start, revision);
            }
        }

        private IReadOnlyList<ScheduleEditOperation> BuildAiDuelPlan(UnitId actor, UnitId opponent, ControllerId issuer, long start,
            IReadOnlyList<long> declaredAttacks = null)
        {
            var window = CurrentTurnWindow;
            var lane = _scheduleAuthority.FindLane(actor);
            long cursor = Math.Max(start, Math.Max(lane?.LaneTailTick ?? start, BlockingUntilTickOf(actor) ?? start));
            var self = _unitsById[actor.Value];
            var target = _unitsById[opponent.Value];
            var set = _definition.FindActionSet(_definition.FindUnit(self.DefinitionId).ActionSetId);
            var actions = set.ActionSpecIds.Select(id => _definition.FindAction(id))
                .Where(a => a.Type == ActionType.Attack || a.Type == ActionType.Guard).ToArray();
            var ops = new List<ScheduleEditOperation>();
            while (cursor < window.EndTick && ops.Count < _scheduleEditor.Limits.MaxBatchOperations)
            {
                bool respond = InitiativeOf(actor) > InitiativeOf(opponent) && (declaredAttacks?.Any(impact => impact >= cursor)
                    ?? (window.IsSealed(opponent) && (_scheduleAuthority.FindLane(opponent)?.Plans.Any(p => p.ActionType == ActionType.Attack
                        && p.SubmittedWindowId == window.WindowId && p.ImpactTick >= cursor) ?? false)));
                bool added = false;
                foreach (var action in actions.OrderBy(a => a.Type == (respond ? ActionType.Guard : ActionType.Attack) ? 0 : 1))
                {
                    GridDirection facing = self.Facing;
                    if (action.Payload is AttackPayloadSpec attack)
                    {
                        bool reaches = false;
                        for (int d = 0; d < GridDirectionInfo.DirectionCount; d++)
                        {
                            var triangles = VolumeFootprint.ResolveTriangles(attack.Pattern.Directions, self.Position, (GridDirection)d);
                            if (!triangles.Intersect(VolumeFootprint.ResolveTriangles(
                                _definition.VolumeDirectionsOf(target.DefinitionId), target.Position, target.Facing)).Any()) continue;
                            facing = (GridDirection)d; reaches = true; break;
                        }
                        if (!reaches) continue;
                    }
                    ops.Add(new AddOrdinaryPlanOperation(ops.Count + 1, actor, action.ActionSpecId, cursor,
                        PrimaryTargetUnitId: action.Type == ActionType.Attack ? opponent : (UnitId?)null, Facing: facing));
                    long revision = _scheduleAuthority.ScheduleRevision;
                    var check = _scheduleEditor.Apply(ops, start, revision, revision, true,
                        expectedWindowId: window.WindowId, issuer: issuer);
                    if (!check.Succeeded) { ops.RemoveAt(ops.Count - 1); continue; }
                    cursor = check.PreviewPlans.Max(p => p.Plan.EndTick);
                    added = true;
                    break;
                }
                if (!added) break;
            }
            return ops.AsReadOnly();
        }
    }
}
