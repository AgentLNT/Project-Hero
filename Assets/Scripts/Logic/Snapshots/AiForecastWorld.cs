using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using ProjectHero.Logic.AI;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Interactions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Movement;
using ProjectHero.Logic.Resources;
using ProjectHero.Logic.Simulation;

namespace ProjectHero.Logic.Simulation
{
    public sealed partial class BattleSimulation
    {
        // Stage 18 is a decision boundary, before _tick/_currentSnapshot are committed in stage 19.
        // Reuse the HUD sanitizer with this explicit boundary; never hand AI a live simulation.
        internal IAiForecast CreateAiForecast(Snapshots.DecisionSnapshot decision)
        {
            if (decision == null || string.IsNullOrEmpty(decision.ControllerId.Value) || decision.Tick != _eventTick)
                throw new InvalidOperationException("AI_FORECAST_BOUNDARY_MISMATCH");
            var visible = new HashSet<long>(decision.VisiblePlans.Concat(decision.OwnPlans).Select(p => p.ActionPlanId));
            var template = CopyHudWorld(visible, decision.Tick);
            template._logicGrid.ForecastGeometry = new LogicGrid.ForecastFootprints();
            return new Snapshots.AiForecastWorld(decision, template, () => template.CopyHudWorld(visible, aiFork: true));
        }

        internal IReadOnlyList<UnitId> ForecastControlledUnits(ControllerId controller)
            => _controllerUnitAuthority.ControlledUnitsOf(controller);

        internal IReadOnlyList<Snapshots.UnitSnapshot> ProjectIdleUnitsThrough(long horizon)
        {
            // Keep the final window-driven resource resets without building a full snapshot at each idle Tick.
            while (_tick < horizon) AdvanceIdleWindow(horizon);
            return BuildUnitSnapshots();
        }

        // A private forecast consumes just the committed events, units and plans. Sampling
        // and continuation forecasts use the full Step path, as does the reference evaluator.
        internal readonly struct ForecastFrame
        {
            internal readonly EventBatch Events;
            internal readonly IReadOnlyList<Snapshots.UnitSnapshot> Units;
            internal readonly IReadOnlyList<Snapshots.ActionPlanSnapshot> Plans;

            internal ForecastFrame(EventBatch events, IReadOnlyList<Snapshots.UnitSnapshot> units,
                IReadOnlyList<Snapshots.ActionPlanSnapshot> plans)
            {
                Events = events;
                Units = units;
                Plans = plans;
            }
        }

        internal ForecastFrame StepForecast(bool compact, ForecastInteractionWorkspace workspace = null)
        {
            if (!_isHudCopy) throw new InvalidOperationException("Forecast steps require an isolated copy.");
            long tick = _tick + 1;
            var batch = _ingress.FreezeTick(tick);
            using var lease = workspace == null ? default : workspace.Enter();
            var output = AdvanceTick(tick, batch, forecastOnly: compact, workspace: lease.Workspace);
            return new ForecastFrame(output.Events, _currentSnapshot?.Units ?? BuildUnitSnapshots(),
                _currentSnapshot?.Plans ?? BuildActionPlanSnapshots());
        }

        internal IReadOnlyList<Snapshots.StatusEffectSnapshot> ForecastEffects
            => _currentSnapshot?.Effects ?? BuildEffectSnapshots();

        private bool HasQuietForecastWindow => _isHudCopy && HudHasRecurringWindows && !IsEnded
            && _dynamicSpawns.Count == 0 && _windowManager.ScheduledWindowCount == 0
            && CurrentTurnWindow != null && !CurrentTurnWindow.Partner.IsValid
            && CurrentTurnWindow.IsAcceptingSubmissions && ActiveEffectCount == 0 && !_buffSystem.HasPendingOperations
            && !_ingress.HasFutureCommands;

        // Use the current plan, not the timing inferred from the original request. Interrupted,
        // delayed and unresolved attacks must not inherit the recovery shortcut.
        internal bool CanSkipAttackRecovery(long planId)
        {
            var plan = _scheduleAuthority.Registry.Find(new ActionPlanId(planId));
            return plan != null && plan.ActionType == ActionType.Attack && (plan.IsRunning || plan.IsCompleted)
                && plan.ImpactTick > 0 && _tick > plan.ImpactTick && plan.ClashResolvedAtTick < 0
                && !_reactionSystem.ActiveOpportunities.Any(o => o.IsOpen);
        }

        // Only isolated, command-free intervals qualify. A caller observing reply opportunities
        // must also execute the preceding tick used by the admission predicates.
        internal void SkipQuietForecastTicks(long limit, bool keepObservationTick = true, bool settledBranch = false)
        {
            if (limit <= _tick + 1 || !HasQuietForecastWindow || _outbox.PendingCount != 0) return;
            long next = Math.Min(limit, CurrentTurnWindow.EndTick - 1);
            void Boundary(long tick)
            {
                if (tick <= _tick) return;
                next = Math.Min(next, keepObservationTick && tick > _tick + 1 ? tick - 1 : tick);
            }
            foreach (var unit in _units)
            {
                // Use the death phase's predicate. A resolved, nonlethal hit cannot by itself
                // cause a change on a later tick.
                if (unit.IsKillable) return;
                var machine = unit.StateMachine;
                if (unit.ForcedMotion != null || machine.Knockdown != null || IsControlState(machine.CurrentState))
                {
                    // Only a committed dodge or a settled attack can skip between control boundaries.
                    if (!settledBranch || keepObservationTick || _reactionSystem.ActiveOpportunities.Any(o => o.IsOpen))
                        return;
                    if (unit.ForcedMotion is { } motion)
                    {
                        if (motion.NextStepTick <= _tick) return;
                        Boundary(motion.NextStepTick);
                    }
                    if (machine.Knockdown is { } down)
                    {
                        if (down.NextSegmentTick <= _tick) return;
                        Boundary(down.NextSegmentTick);
                    }
                    if (IsControlState(machine.CurrentState) && (!machine.HasFiniteEndTick
                        || _scheduleAuthority.Registry.ActivePlans.Any(p => p.OwnerUnitId == unit.UnitId))) return;
                }
                if (unit.StateMachine.HasFiniteEndTick) Boundary(unit.StateMachine.StateEndTick);
            }
            foreach (var plan in _scheduleAuthority.Registry.ActivePlans)
            {
                if (plan.ClashResolvedAtTick >= 0 || plan.ImpactTick == _tick) return;
                Boundary(plan.StartTick);
                Boundary(plan.ImpactTick);
                Boundary(plan.EndTick);
                Boundary(plan.SourceImpactTick);
                if (plan.HasSourceImpactTick) Boundary(plan.SourceImpactTick + 1);
            }
            foreach (var segment in _currentSnapshot?.MovementSegments ?? BuildMovementSegmentSnapshots()) Boundary(segment.EndTick);
            foreach (var opportunity in _reactionSystem.ActiveOpportunities)
                foreach (var option in opportunity.Options)
                    if (option.IsOpen)
                    {
                        Boundary(option.ResponseDeadlineTick);
                        Boundary(option.ResponseDeadlineTick + 1);
                    }
            if (next <= _tick + 1) return;
            // This copy is consumed only by the immediately following Step, never by a live driver.
            _eventTick = _tick = next - 1;
            _ingress.AdvanceCurrentTick(_tick);
        }

        // One synchronous observation of a published attack. Siblings never share a simulator,
        // a mutable grid index, or the live battle's snapshot. Discard on the next Step.
        internal sealed class DefenseBranchPoint
        {
            private readonly BattleSimulation _parent;
            private readonly long _boundary;
            private readonly HashSet<long> _visible;
            private readonly bool _canPrecheck;
            internal BattleInitializationResult Initial { get; }
            internal Snapshots.LogicSnapshot Snapshot { get; set; }
            private IReadOnlyList<DodgeSpaceUnitEntry> _spaceUnits;
            internal IReadOnlyList<DodgeSpaceUnitEntry> SpaceUnits =>
                _spaceUnits ??= _parent._dodgeRelocation.CaptureSpaceUnits();

            internal DefenseBranchPoint(BattleSimulation parent)
            {
                if (!parent._isHudCopy) throw new InvalidOperationException("Defense branches require a filtered forecast.");
                _parent = parent;
                _boundary = parent.Tick;
                _visible = new HashSet<long>(parent._scheduleAuthority.Registry.ActivePlans.Select(p => p.ActionPlanId.Value));
                if (parent._dynamicSpawns.Count == 0)
                    Initial = BattleInitializer.BuildInitialState(parent._definition, parent._encounterId, new BattleRuntimeInputs(0, 0));
                _canPrecheck = parent.CanPrecheckDodge();
            }

            private bool IsCurrent => _parent.Tick == _boundary;

            internal BattleSimulation Fork()
            {
                if (!IsCurrent) throw new InvalidOperationException("Defense branch point expired.");
                return _parent.CopyHudWorld(_visible, branch: Initial != null ? this : null, aiFork: true);
            }

            internal string DodgeRejection(ControllerId controller, CommandRequest request)
                => _canPrecheck && IsCurrent && request.TargetTick == _parent.Tick + 1
                    ? _parent.PreviewDodgeRejection(controller, request) : null;
        }

        // Step applies movement, deaths, state expiry and window resets before accepting commands.
        // If anything can change admission, run the ordinary branch instead.
        private bool CanPrecheckDodge()
        {
            long tick = _tick + 1;
            if (!HasQuietForecastWindow || CurrentTurnWindow.EndTick <= tick || IsStopRequested
                || _pendingLifecycleCleanup.Count != 0 || !(_assembly.UnitStateAdvance is NoUnitStateAdvanceSystem)
                || _assembly.PreCommandVictoryGate != null || _reactionSystem.PreparationPort != null
                || _reactionSystem.DestinationReservationPort != _dodgeRelocation
                || _reactionSystem.AdrenalinePort != _adrenaline) return false;
            foreach (var unit in _units)
                if (unit.ForcedMotion != null || unit.IsKillable || unit.StateMachine.Knockdown != null
                    || unit.StateMachine.StateEndTick <= tick) return false;
            foreach (var segment in _currentSnapshot?.MovementSegments ?? BuildMovementSegmentSnapshots())
                if (segment.EndTick <= tick) return false;
            foreach (var plan in _scheduleAuthority.Registry.ActivePlans)
                if (plan.EndTick <= tick || plan.ClashResolvedAtTick >= 0) return false;
            return true;
        }

        // A null result always falls through to authoritative submission. Preserve the real
        // reservation order: an occupied destination takes precedence over insufficient funds.
        private string PreviewDodgeRejection(ControllerId controller, CommandRequest request)
        {
            if (!(request.Payload is ReactionCommandPayload reaction) || reaction.ReactionKind != ReactionCommandKind.Dodge
                || !reaction.DodgeDestination.HasValue || !(request.Scope is ReactionCommandScope scope)) return null;
            var opportunity = _reactionSystem.FindOpportunity(scope.ReactionOpportunityId);
            if (opportunity == null || !opportunity.IsOpen || opportunity.SourceImpactTick <= request.TargetTick
                || !_commandAuthority.CanControl(controller, opportunity.DefenderUnitId)
                || _scheduleAuthority.Registry.Find(opportunity.SourceAttackPlanId)?.IsTerminal != false
                || _dodgeRelocation.TryGetReservation(opportunity.Id, out _)) return null;
            var spec = _definition.FindAction(reaction.ReactionActionSpecId);
            if (spec?.Type != ActionType.Dodge || !(spec.Payload is DodgePayloadSpec rules)) return null;
            var interval = _reactionSystem.PreviewStart(opportunity.Id, spec.ActionSpecId, request.TargetTick, reaction.StartTick);
            if (interval.RejectionCode != null || interval.EndTick <= opportunity.SourceImpactTick) return null;
            var defender = opportunity.DefenderUnitId;
            if (!_logicGrid.TryGetAnchor(defender, out var from) || !_logicGrid.TryGetFacing(defender, out var facing)) return null;
            var dodge = new DodgeDestinationRequest(opportunity.Id, default, defender, facing, from,
                reaction.DodgeDestination.Value, opportunity.SourceImpactTick, 0L, interval.EndTick);
            string error = _dodgeRelocation.PreviewDependencies(dodge, DodgeDestinationRules.FromPayload(rules),
                Array.Empty<ActionPlanId>(), request.TargetTick).Code;
            if (error != null)
                return error.StartsWith(LogicGridCodes.LOGIC_GRID_OCCUPIED_BY_OTHER, StringComparison.Ordinal) ? error : null;
            return AdrenalineLedgerOf(defender)?.AvailableAdrenaline < spec.AdrenalineCost
                ? AdrenalineLedgerCodes.INSUFFICIENT_ADRENALINE : null;
        }

        // Called only on an already sanitized forecast world. Admit the proposed reply through
        // a real next Step, including window resets, without replaying the whole attack prefix.
        internal BattleSimulation CopyAiDefenseBoundary()
        {
            var visible = new HashSet<long>(_scheduleAuthority.Registry.ActivePlans.Select(p => p.ActionPlanId.Value));
            return CopyHudWorld(visible, aiFork: true);
        }

        internal string PreviewAiDefenseReply(ControllerId controller, CommandRequest request)
        {
            using var preview = CopyAiDefenseBoundary();
            var entry = preview.CommandIngress.FindEntry(controller);
            if (entry == null || entry.Submit(request) != null) return "AI_DEFENSE_INGRESS_REJECTED";
            long tick = preview.Tick + 1;
            var result = preview.Step(tick, preview.CommandIngress.FreezeTick(tick));
            return result.Events.Events.OfType<CommandRejectedEvent>().FirstOrDefault()?.ReasonCode;
        }
    }
}

namespace ProjectHero.Logic.Snapshots
{
    internal sealed class AiForecastWorld : IAiSequenceForecast
    {
        internal const int LookaheadTicks = 120;
        private readonly DecisionSnapshot _decision;
        private readonly BattleSimulation _template;
        private readonly Func<BattleSimulation> _fork;
        private ForecastInteractionWorkspace _interactions;
        private readonly HashSet<long> _hostile;
        public AiForecastWorld(DecisionSnapshot decision, BattleSimulation template, Func<BattleSimulation> fork)
        {
            _decision = decision;
            _template = template;
            _fork = fork;
            _hostile = new HashSet<long>(decision.VisibleUnits.Where(u => decision.ControlledUnitIds.Any(id =>
                decision.Classify(id, new UnitId(u.UnitId)) == Factions.UnitRelation.Hostile)).Select(u => u.UnitId));
        }
        public void Dispose()
        {
            _interactions = null;
            _template.Dispose();
        }

        internal bool UseFastForecast { get; set; } = true;

        public AiActionForecast Evaluate(CommandRequest request, AiForecastSettings settings = null)
            => Run(request, settings);

        public AiActionForecast EvaluateSequence(CommandRequest first,AiFollowUpAttack followUp,AiForecastSettings settings)
            => Run(first,settings,followUp:followUp ?? throw new ArgumentNullException(nameof(followUp)));

        // Capture only facts used by the defense protocol. The world advances after collection,
        // so neither mutable opportunities nor their options can be kept in the lookup key.
        internal sealed class DefenseAdmissionKey : IEquatable<DefenseAdmissionKey>
        {
            private readonly List<long> _fields;
            private readonly List<string> _names = new();
            private int _hash;

            internal DefenseAdmissionKey(BattleSimulation world, DecisionSnapshot snapshot, ControllerId controller,
                long planId, bool lastBeforeImpact, UnitId[] hostile)
            {
                _fields = new List<long>(48 + 9 * snapshot.VisibleUnits.Count + 4 * snapshot.AdrenalineLedgers.Count);
                long next = snapshot.Tick + 1;
                Add(controller.Value);
                Add(snapshot.ScheduleRevision);
                Add(snapshot.OwnWindow != null);
                Add(snapshot.OwnWindow?.WindowId ?? 0);
                Add(snapshot.OwnWindow?.IsAcceptingSubmissions == true);
                Add(lastBeforeImpact);

                Add(snapshot.VisibleUnits.Count);
                foreach (var u in snapshot.VisibleUnits.OrderBy(u => u.UnitId))
                {
                    Add(u.UnitId); Add(u.IsAlive); Add(u.HealthQ10);
                    Add(u.X); Add(u.Y); Add(u.Facing); Add(u.State);
                    Add(u.StateEndTick); Add(u.StateEndTick <= next);
                }
                // DecisionSnapshot freezes ledgers in unit ID order.
                Add(snapshot.AdrenalineLedgers.Count);
                foreach (var ledger in snapshot.AdrenalineLedgers)
                {
                    Add(ledger.UnitId); Add(ledger.CycleId);
                    Add(ledger.AvailableAdrenaline); Add(ledger.ReservedTotal);
                }
                var effects = world.ForecastEffects;
                Add(effects.Count);
                foreach (var effect in effects.OrderBy(e => e.EffectId))
                {
                    Add(effect.EffectId); Add(effect.UnitId); Add(effect.SpecId);
                    Add(effect.EndTick); Add(effect.EndTick <= next);
                }
                var plans = snapshot.VisiblePlans.Concat(snapshot.OwnPlans).GroupBy(p => p.ActionPlanId)
                    .Select(g => g.First()).OrderBy(p => p.ActionPlanId).ToArray();
                Add(plans.Length);
                foreach (var plan in plans)
                {
                    Add(plan.ActionPlanId); Add(plan.State);
                    Add(plan.StartTick); Add(plan.ImpactTick); Add(plan.EndTick);
                    Add(plan.EndTick <= next); Add(plan.SourceImpactTick < next);
                }
                foreach (var opportunity in world.ReactionOpportunities.ActiveOpportunities
                    .Where(o => o.SourceAttackPlanId.Value == planId && hostile.Contains(o.DefenderUnitId))
                    .OrderBy(o => o.Id.Value))
                {
                    var options = opportunity.Options.Where(p => p.IsPublished)
                        .OrderBy(p => p.ReactionActionSpecId.Value, StringComparer.Ordinal).ToArray();
                    if (options.Length == 0) continue;
                    Add(opportunity.Id.Value); Add((int)opportunity.State); Add(options.Length);
                    foreach (var option in options)
                    {
                        Add(option.ReactionActionSpecId.Value);
                        Add(option.IsOpen); Add(option.ResponseDeadlineTick >= next);
                    }
                }
            }

            private void Add(bool value) => Add(value ? 1L : 0L);
            private void Add(string value)
            {
                _names.Add(value);
                Add(value?.Length ?? -1);
            }
            private void Add(long value)
            {
                _fields.Add(value);
                _hash = unchecked(_hash * 31 + value.GetHashCode());
            }

            public override int GetHashCode() => _hash;
            public override bool Equals(object obj) => Equals(obj as DefenseAdmissionKey);
            public bool Equals(DefenseAdmissionKey other)
            {
                if (other == null || _hash != other._hash || _fields.Count != other._fields.Count
                    || _names.Count != other._names.Count) return false;
                for (int i = 0; i < _fields.Count; i++)
                    if (_fields[i] != other._fields[i]) return false;
                for (int i = 0; i < _names.Count; i++)
                    if (!string.Equals(_names[i], other._names[i], StringComparison.Ordinal)) return false;
                return true;
            }
        }

        private sealed record Reply(string Key, ControllerId Controller, long Boundary, CommandRequest Request, string RejectionCode,
            long DefenderUnitId,long SourcePlanId,bool IsOrdinaryEvasion=false)
        {
            public AiActionForecast Outcome { get; init; }
        }

        // The observer consumes this synchronously. Every reply owns a private copy of the public
        // world and of the scoring accumulators, never the mutable control branch itself.
        private sealed record AttackPrefix(BattleSimulation World, long PlanId, long Start, long Impact, long End,
            long FirstHit, HashSet<long> Interrupted, HashSet<long> Clashes)
        {
            private BattleSimulation.DefenseBranchPoint _branches;
            public BattleSimulation.DefenseBranchPoint Branches => _branches ??= new BattleSimulation.DefenseBranchPoint(World);
        }

        public IReadOnlyList<AiDefenseForecast> EvaluateDefenses(CommandRequest attack, AiForecastSettings settings)
            => EvaluateDefenseProtocol(attack, settings, null, out _);

        public IReadOnlyList<AiDefenseForecast> EvaluateSequenceDefenses(CommandRequest first,AiFollowUpAttack followUp,AiForecastSettings settings)
            => EvaluateDefenseProtocol(first, settings, followUp, out _);

        // Only the ordinary builder calls this method, with one validated, immediately requested
        // attack. Once an area attack has actually started, the primary ID has no effect on its
        // geometry or telegraph. Delayed gates can lose their target and must stay distinct.
        // A partial result is valid only in the same search, whose incumbent can only improve.
        private readonly Dictionary<(AddOrdinaryPlanOperation, AiForecastSettings, AiTacticalPolicy.DefenseSearch, int),
            (AiActionForecast Attack, IReadOnlyList<AiDefenseForecast> Replies, AiDefenseCutoff Cutoff)> _area = new();

        internal (AiActionForecast Attack, IReadOnlyList<AiDefenseForecast> Replies, AiDefenseCutoff Cutoff)
            EvaluateOrdinaryAttack(AiTacticalCandidate candidate, AiForecastSettings settings, AiTacticalPolicy.DefenseSearch search)
        {
            var request = candidate.Request;
            var add = (AddOrdinaryPlanOperation)((ScheduleEditPayload)request.Payload).Operations.Single();
            var key = (add with { PrimaryTargetUnitId = null }, settings, search, candidate.Cost);
            bool area = add.RequestedStartTick == null && request.TargetTick == _decision.Tick + 1
                && _decision.FindAction(add.ActionSpecId)?.Payload is AttackPayloadSpec { TargetPolicy: TargetPolicy.AllTargetsInArea }
                && _template.CurrentSnapshot.Effects.Count == 0 && _template.CurrentSnapshot.Units.All(u => u.ForcedMotion == null);
            if (area && _area.TryGetValue(key, out var prior) && PreviewSubmission(request) == null) return prior;
            AiDefenseCutoff cutoff = null;
            bool Stop(string replyKey, AiActionForecast outcome)
            {
                cutoff = search.Check(candidate, replyKey, outcome);
                return cutoff != null;
            }

            var replies = EvaluateDefenseProtocol(request, settings, null, out var attack,
                search?.CanPrune == true ? Stop : null);
            if (area && attack.RejectionCode == null && attack.PlanStartTick == request.TargetTick)
                _area[key] = (attack, replies, cutoff);
            return (attack, replies, cutoff);
        }

        private IReadOnlyList<AiDefenseForecast> EvaluateDefenseProtocol(CommandRequest attack,AiForecastSettings settings,
            AiFollowUpAttack followUp, out AiActionForecast noDefense,
            Func<string, AiActionForecast, bool> stopAfterReply = null)
        {
            bool stopped = false;
            if (settings == null || settings.Validate() != null) throw new LogicDefinitionException("AI_FORECAST_SETTINGS_INVALID");
            var replies = new List<Reply>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var contexts = new HashSet<DefenseAdmissionKey>();
            var evasionContexts = new HashSet<(DefenseAdmissionKey Admission, long PlanId)>();
            var evasionCounts = new Dictionary<long,int>();
            var control = Run(attack, settings, observe: Collect,followUp:followUp);
            noDefense = control;
            if (control.RejectionCode != null || control.Coverage != AiForecastCoverage.Complete) return Array.Empty<AiDefenseForecast>();
            if(followUp?.AttackPrefix==true)
            {
                var leaves=new List<AiDefenseForecast>();
                var firstReplies=AiContinuationSettings.Replies(replies.Where(r=>r.SourcePlanId==control.FirstPlanId && r.RejectionCode==null),r=>r.Request,r=>r.Key);
                foreach(var first in new Reply[]{null}.Concat(firstReplies))
                {
                    AiActionForecast branch;
                    if(first==null)branch=control;
                    else
                    {
                        replies.Clear();seen.Clear();contexts.Clear();
                        branch=Run(attack,settings,first,Collect,followUp);
                        leaves.Add(new AiDefenseForecast(first.Key,first.Controller,first.Boundary,first.Request,branch){DefenderUnitId=first.DefenderUnitId});
                    }
                    if(branch.RejectionCode!=null || branch.Coverage!=AiForecastCoverage.Complete)continue;
                    var seconds=AiContinuationSettings.Replies(replies.Where(r=>r.SourcePlanId==branch.FollowUpPlanId && r.RejectionCode==null),r=>r.Request,r=>r.Key);
                    foreach(var second in seconds)
                    {
                        var outcome=Run(attack,settings,first,followUp:followUp,secondReply:second);
                        leaves.Add(new AiDefenseForecast((first?.Key??"NO_FIRST_REPLY")+"/THEN/"+second.Key,second.Controller,second.Boundary,second.Request,outcome)
                            {DefenderUnitId=second.DefenderUnitId});
                    }
                }
                return leaves;
            }
            var selectedReplies=settings.Continuations==null?replies.OrderBy(r=>r.Key,StringComparer.Ordinal).ToArray()
                :AiContinuationSettings.Replies(replies.Where(r=>r.RejectionCode==null),r=>r.Request,r=>r.Key);
            return selectedReplies.Select(r =>
            {
                var outcome = r.RejectionCode != null ? new AiActionForecast(r.RejectionCode, control.HorizonTick,
                    Array.Empty<UnitSnapshot>(), -1, 0, 0, Coverage: AiForecastCoverage.Rejected, ObservedThroughTick: r.Boundary + 1)
                    : r.Outcome ?? Run(attack, settings, r,followUp:followUp);
                if (r.RejectionCode == null && outcome.RejectionCode != null && !r.IsOrdinaryEvasion)
                    throw new LogicDefinitionException("AI_DEFENSE_ADMISSION_MISMATCH");
                return new AiDefenseForecast(r.Key,r.Controller,r.Boundary,r.Request,outcome)
                    {DefenderUnitId=r.DefenderUnitId,IsOrdinaryEvasion=r.IsOrdinaryEvasion};
            }).ToArray();

            void Collect(BattleSimulation world, long planId, AttackPrefix prefix)
            {
                // Finish the no-defense run even after a cut. Its timing still generates aligned attacks.
                if (stopped) return;
                var plan = world.AiActionPlanLookup.FindPlan(new ActionPlanId(planId));
                if (plan == null || plan.ActionType != ActionType.Attack || plan.IsTerminal || world.Tick >= plan.ImpactTick) return;
                foreach (var binding in world.Definition.FindEncounter(world.EncounterId).Controllers.OrderBy(c => c.ControllerId.Value, StringComparer.Ordinal))
                {
                    // Use the same live binding as DecisionSnapshotFor, including reinforcements.
                    var hostile = world.ForecastControlledUnits(binding.ControllerId).Where(id =>
                        _decision.ControlledUnitIds.Any(own => _decision.Classify(own, id) == Factions.UnitRelation.Hostile)).ToArray();
                    if (hostile.Length == 0) continue;
                    var snapshot = world.DecisionSnapshotFor(binding.ControllerId);
                    // A reply can be prompted only by the candidate's genuinely published attack.
                    if (!snapshot.VisiblePlans.Any(p => p.ActionPlanId == planId && DecisionSnapshot.IsPubliclyRevealed(p))) continue;
                    // Building public Dodge destinations is expensive. Reuse identical admission
                    // contexts before calling that port, while retaining next-Tick expiry boundaries.
                    var admission = new DefenseAdmissionKey(world, snapshot, binding.ControllerId, planId,
                        world.Tick == plan.ImpactTick - 1, hostile);
                    bool collectDefenses = contexts.Add(admission);
                    bool collectEvasion=settings.ShortPlans?.ConsiderOrdinaryEvasion==true
                        && snapshot.OwnWindow is TurnWindowSnapshot window && window.IsOpen && window.IsAcceptingSubmissions
                        && world.Tick%AiTacticalPolicy.OrdinaryThinkInterval==0 && world.Tick+1<window.EndTick
                        && hostile.Any(id=>id.Value==window.OwnerUnitId) && evasionCounts.GetValueOrDefault(planId)<2
                        && evasionContexts.Add((admission, planId));
                    if (!collectDefenses && !collectEvasion) continue;
                    var context = AiDecisionContextFactory.Build(snapshot, binding.ControllerId, world.AiReactionOpportunities,
                        world.AiActionPlanLookup, world.MovementPathCalculator);
                    if(collectEvasion)
                    {
                        int used=evasionCounts.GetValueOrDefault(planId);
                        foreach(var escape in FindOrdinaryEvasions(world,context,plan,2-used))
                        {
                            var add=(AddOrdinaryPlanOperation)((ScheduleEditPayload)escape.Request.Payload).Operations[0];
                            string key=FormattableString.Invariant($"MOVE/{binding.ControllerId.Value}/{planId}/{world.Tick}/{escape.Key}");
                            replies.Add(new Reply(key,binding.ControllerId,world.Tick,escape.Request,null,add.OwnerUnitId.Value,planId,true));
                            used++;
                        }
                        evasionCounts[planId]=used;
                    }
                    if(!collectDefenses)continue;
                    context = context with { Opportunities = context.Opportunities.Where(o => o.SourceAttackPlanId.Value == planId
                        && hostile.Contains(o.DefenderUnitId)).ToArray() };
                    var candidates = new List<AiTacticalCandidate>(AiTacticalCandidateBuilder.Reactions(context));
                    foreach (var guard in AiTacticalCandidateBuilder.Ordinary(context, guardsOnly: true))
                    {
                        var add = ((ScheduleEditPayload)guard.Request.Payload).Operations.OfType<AddOrdinaryPlanOperation>().Single();
                        if (!hostile.Contains(add.OwnerUnitId)) continue;
                        // Latest start permitted by this real window. The kernel resolves duration, lane and coverage.
                        long start = Math.Min(plan.ImpactTick, context.OwnWindow.EndTick - 1);
                        if (start < context.NextTick) continue;
                        candidates.Add(guard with { Key = guard.Key + "/at/" + start.ToString(CultureInfo.InvariantCulture),
                            Request = guard.Request with { Payload = new ScheduleEditPayload(new ScheduleEditOperation[] { add with { RequestedStartTick = start } }) } });
                    }
                    if (candidates.Count == 0) continue;
                    // Public diagnostic keys keep their original text and order.
                    string resources = string.Join(";", snapshot.AdrenalineLedgers.Select(l =>
                        FormattableString.Invariant($"{l.UnitId}:{l.CycleId}:{l.AvailableAdrenaline}:{l.ReservedTotal}")));
                    string facts = string.Join(";", snapshot.VisibleUnits.Where(u => hostile.Any(id => id.Value == u.UnitId))
                        .OrderBy(u => u.UnitId).Select(u => FormattableString.Invariant($"{u.UnitId}:{u.State}:{u.StateEndTick}:{u.X}:{u.Y}")));
                    foreach (var candidate in candidates.OrderBy(c => c.Key, StringComparer.Ordinal))
                    {
                        // Retry only when public admission facts change, not at every identical boundary.
                        // This bounds a one-reply protocol; it is not a search over every legal submission time.
                        string key = FormattableString.Invariant($"{binding.ControllerId.Value}/{candidate.Key}/w{context.OwnWindow?.WindowId}/r{snapshot.ScheduleRevision}/{facts}/resources/{resources}");
                        long defender = candidate.Request.Scope is ReactionCommandScope scope
                            ? context.Opportunities.First(o => o.ReactionOpportunityId == scope.ReactionOpportunityId).DefenderUnitId.Value
                            : ((ScheduleEditPayload)candidate.Request.Payload).Operations.OfType<AddOrdinaryPlanOperation>().Single().OwnerUnitId.Value;
                        if (!seen.Add(key)) continue;
                        var reply = new Reply(key, binding.ControllerId, world.Tick, candidate.Request, null, defender, planId);
                        if (prefix != null)
                        {
                            // Keep rejected candidates in the same order, with the same public
                            // result built by selectedReplies, without allocating a suffix world.
                            string rejection = prefix.Branches.DodgeRejection(reply.Controller, reply.Request);
                            if (rejection != null)
                            {
                                replies.Add(reply with { RejectionCode = rejection });
                                continue;
                            }
                            // Submit once through the real ingress. The first suffix Step doubles as admission.
                            var outcome = Run(attack, settings, reply, prefix: prefix);
                            replies.Add(reply with { RejectionCode = outcome.RejectionCode, Outcome = outcome });
                            if (stopAfterReply != null && stopAfterReply(reply.Key, outcome))
                            {
                                stopped = true;
                                return;
                            }
                        }
                        else replies.Add(reply with { RejectionCode = world.PreviewAiDefenseReply(binding.ControllerId, candidate.Request) });
                    }
                }
            }
        }

        // Geometry only proposes destinations. The schedule editor bounds the number of actual
        // branches; each reply goes through ingress and is scored only from a replayed outcome.
        static IEnumerable<AiTacticalCandidate> FindOrdinaryEvasions(BattleSimulation world,AiDecisionContext context,ActionPlan threatenedBy,int limit)
        {
            var defender=context.Snapshot.VisibleUnits.FirstOrDefault(u=>u.IsAlive && u.UnitId==context.OwnWindow.OwnerUnitId);
            if(defender==null || context.Snapshot.OwnPlans.Any(p=>p.OwnerUnitId==defender.UnitId && p.Origin==(int)ActionPlanOrigin.Ordinary)
                || !world.LogicGrid.TryGetAnchor(threatenedBy.OwnerUnitId,out var origin)
                || !(context.Snapshot.FindAction(threatenedBy.ActionSpecId)?.Payload is AttackPayloadSpec attack)
                || (attack.TargetPolicy==TargetPolicy.PrimaryTargetOnly && threatenedBy.PrimaryTargetUnitId?.Value!=defender.UnitId))yield break;
            var volumes=world.Definition.VolumeDirectionsOf(new UnitDefinitionId(defender.DefinitionId));
            if(volumes==null)yield break;
            var from=new GridPoint(defender.X,defender.Y);
            var area=attack.Pattern.Directions[(int)threatenedBy.Facing].GetTranslated(origin).ToHashSet();
            if(!VolumeFootprint.ResolveTriangles(volumes,from,(GridDirection)defender.Facing).Any(area.Contains))yield break;
            var exits=AiTacticalCandidateBuilder.Ordinary(context).Where(c=>c.Type==ActionType.Move)
                .Select(c=>(Candidate:c,Add:(AddOrdinaryPlanOperation)((ScheduleEditPayload)c.Request.Payload).Operations[0]))
                .Where(x=>x.Add.Destination.HasValue && world.LogicGrid.Boundary.Contains(x.Add.Destination.Value)
                    && !VolumeFootprint.ResolveTriangles(volumes,x.Add.Destination.Value,x.Add.Facing).Any(area.Contains))
                .OrderBy(x=>world.Definition.Rules.PathCostRules.HeuristicWeightUnits(from,x.Add.Destination.Value))
                .ThenBy(x=>x.Candidate.Key,StringComparer.Ordinal).Take(8);
            var used=new HashSet<GridPoint>();
            foreach(var exit in exits)
            {
                if(used.Contains(exit.Add.Destination.Value))continue;
                var cmd=exit.Candidate.Request;
                var scope=(ScheduleEditScope)cmd.Scope;
                var trial=world.ScheduleEditor.Apply(((ScheduleEditPayload)cmd.Payload).Operations,cmd.TargetTick,
                    scope.ExpectedScheduleRevision,world.ScheduleRevision,preview:true,expectedWindowId:scope.ExpectedWindowId,issuer:context.ControllerId);
                if(!trial.Succeeded || trial.AppliedEdits.Count!=1)continue;
                long moveId=trial.AppliedEdits[0].PlanId.Value;
                var move=trial.PreviewPlans?.SingleOrDefault(p=>p.Plan.ActionPlanId==moveId)?.Plan;
                if(move==null || move.EndTick>threatenedBy.ImpactTick
                    || world.PreviewAiDefenseReply(context.ControllerId,cmd)!=null)continue;
                used.Add(exit.Add.Destination.Value);
                yield return exit.Candidate;
                if(used.Count>=limit)yield break;
            }
        }

        private string PreviewSubmission(CommandRequest request)
        {
            string error = request.ValidateStaticStructure();
            if (error != null) return error;
            if (request.TargetTick != _decision.Tick + 1) return "AI_FORECAST_TARGET_TICK";

            if (request.Scope is ScheduleEditScope schedule && request.Payload is ScheduleEditPayload edit)
                return _template.ScheduleEditor.Apply(edit.Operations, request.TargetTick,
                    schedule.ExpectedScheduleRevision, _template.ScheduleRevision, preview: true,
                    expectedWindowId: schedule.ExpectedWindowId, issuer: _decision.ControllerId).RejectionCode;

            if (!(request.Scope is ReactionCommandScope scope) || !(request.Payload is ReactionCommandPayload reaction))
                return CommandCodes.SCOPE_PAYLOAD_MISMATCH;
            var opportunity = _template.ReactionOpportunities.FindOpportunity(scope.ReactionOpportunityId);
            if (opportunity == null || !_decision.ControlledUnitIds.Contains(opportunity.DefenderUnitId))
                return Timeline.ReactionCodes.OPPORTUNITY_NOT_OPEN;
            var interval = _template.ReactionOpportunities.PreviewStart(scope.ReactionOpportunityId,
                reaction.ReactionActionSpecId, request.TargetTick, reaction.StartTick);
            if (interval.RejectionCode != null) return interval.RejectionCode;

            var defender = opportunity.DefenderUnitId;
            var spec = _template.Definition.FindAction(reaction.ReactionActionSpecId);
            if ((_template.AdrenalineLedgerOf(defender)?.AvailableAdrenaline ?? 0) < spec.AdrenalineCost)
                return AdrenalineLedgerCodes.INSUFFICIENT_ADRENALINE;
            if (reaction.ReactionKind == ReactionCommandKind.Block)
                return spec.Type == ActionType.Block ? null : CommandCodes.SCOPE_PAYLOAD_MISMATCH;
            if (!(spec.Payload is DodgePayloadSpec rules) || !reaction.DodgeDestination.HasValue)
                return CommandCodes.SCOPE_PAYLOAD_MISMATCH;

            if (!_template.LogicGrid.TryGetAnchor(defender, out var from)
                || !_template.LogicGrid.TryGetFacing(defender, out var facing)) return LogicGridCodes.LOGIC_GRID_UNIT_UNKNOWN;
            var dodge = new DodgeDestinationRequest(scope.ReactionOpportunityId, default, defender, facing, from,
                reaction.DodgeDestination.Value, opportunity.SourceImpactTick, 0L, interval.EndTick);
            return _template.DodgeRelocation.PreviewDependencies(dodge,
                DodgeDestinationRules.FromPayload(rules), Array.Empty<ActionPlanId>(), request.TargetTick).Code;
        }

        private AiActionForecast Run(CommandRequest request, AiForecastSettings settings, Reply reply = null,
            Action<BattleSimulation, long, AttackPrefix> observe = null,AiFollowUpAttack followUp=null,Reply secondReply=null,
            AttackPrefix prefix = null)
        {
            if (settings?.Validate() is string invalid) throw new LogicDefinitionException(invalid);
            long horizon = checked(_decision.Tick + (settings?.LookaheadTicks ?? LookaheadTicks));
            if (prefix == null && request != null && settings?.RequireSubmissionPreflight == true && PreviewSubmission(request) is string rejection)
                return new AiActionForecast(rejection, horizon, Array.Empty<UnitSnapshot>(), -1, 0, 0,
                    Coverage: AiForecastCoverage.Rejected, ObservedThroughTick: _decision.Tick);

            using var world = prefix == null ? _fork() : prefix.Branches.Fork();
            string error = null;
            long start = 0, impact = 0, end = 0;
            long candidatePlanId = 0;
            long coveragePlanId = 0;
            long replyPlanId = 0;
            long firstPlanId=0,firstEnd=0,followPlanId=0,followRequestTick=-1,followStart=-1;
            bool pressure=followUp?.AttackPrefix==true,stopped=false;
            long bridgePlanId=0,bridgeRequestTick=-1;
            var responsePlans=new List<long>();
            var responses=new[]{reply,secondReply}.Where(r=>r!=null).ToArray();
            var exchanges=new List<AiResourceExchange>();
            var hostile = _hostile;
            if (prefix != null)
            {
                candidatePlanId = coveragePlanId = prefix.PlanId;
                start = prefix.Start; impact = prefix.Impact; end = prefix.End;
                var entry = world.CommandIngress.FindEntry(reply.Controller);
                if (entry == null || entry.Submit(reply.Request) != null) error = "AI_DEFENSE_INGRESS_REJECTED";
            }
            else if (request != null)
            {
                error = request.ValidateStaticStructure();
                if(error==null && followUp!=null && (!(request.Payload is ScheduleEditPayload sequenceEdit)
                    || sequenceEdit.Operations.Count!=1 || !(sequenceEdit.Operations[0] is AddOrdinaryPlanOperation firstAdd)
                    || _decision.FindAction(firstAdd.ActionSpecId)?.Type!=(pressure?ActionType.Attack:ActionType.Move)))error="AI_SEQUENCE_FIRST_STEP_NOT_MOVE";
                if(error==null && pressure && settings?.Continuations?.EnablePlans!=true)error="AI_CONTINUATION_DISABLED";
                if (error == null && request.TargetTick != _decision.Tick + 1) error = "AI_FORECAST_TARGET_TICK";
                if (error == null && !(request.Payload is ScheduleEditPayload) && !(request.Payload is ReactionCommandPayload))
                    error = CommandCodes.SCOPE_PAYLOAD_MISMATCH;
                if (error == null)
                {
                    // A candidate is a real next-tick submission in this isolated world. Directly
                    // applying it before Step misses window/resource resets and command-batch claims.
                    var entry = world.CommandIngress.FindEntry(_decision.ControllerId);
                    if (entry == null) error = "AI_FORECAST_CONTROLLER_MISSING";
                    else if (entry.Submit(request) != null) error = "AI_FORECAST_INGRESS_REJECTED";
                }
            }
            if (error != null) return new AiActionForecast(error, horizon, Array.Empty<UnitSnapshot>(), -1, 0, 0,
                Coverage: AiForecastCoverage.Rejected, ObservedThroughTick: world.Tick);
            var threats = _decision.VisiblePlans.Where(p => hostile.Contains(p.OwnerUnitId)
                && _decision.FindAction(new ActionSpecId(p.ActionSpecId))?.Type == ActionType.Attack)
                .ToDictionary(p => p.ActionPlanId, p => p.ImpactTick);
            var interrupted = new HashSet<long>(); var clashes = new HashSet<long>();
            int scalarInterruptions = 0, knockdownWindowTicks = 0;
            bool valueControl = settings?.ValueScalarControl == true && world.Definition.Rules.ScalarImpact != null;
            long firstHit = prefix?.FirstHit ?? -1;
            if (prefix != null)
            {
                interrupted.UnionWith(prefix.Interrupted);
                clashes.UnionWith(prefix.Clashes);
            }
            var expiries = new Dictionary<long, long>();
            bool compact = UseFastForecast && followUp == null && settings?.Sampling == null;
            bool dodgeSuffix = prefix != null && reply?.Request.Payload is ReactionCommandPayload
                { ReactionKind: ReactionCommandKind.Dodge };
            var finalUnits = world.CurrentSnapshot.Units;
            while (!world.IsEnded && world.Tick < horizon)
            {
                // Sequence and sampling forecasts still need Tick-level outputs. A pending reply can
                // also add a future plan; wait until all scheduled commands have been processed.
                if (followUp == null && settings?.Sampling == null && (request == null || world.Tick >= request.TargetTick)
                    && responsePlans.Count == responses.Length && world.CanProjectIdleWindows)
                {
                    finalUnits = world.ProjectIdleUnitsThrough(horizon);
                    break;
                }
                var before = finalUnits.Where(u => hostile.Contains(u.UnitId)).Sum(u => (long)u.HealthQ10);
                if (compact && !valueControl && world.Tick > _decision.Tick && (reply == null || world.Tick != reply.Boundary))
                {
                    // Observers may discover a reply at the last moment. Only committed
                    // branches with no remaining submission can go directly to the event.
                    bool pendingReply = responsePlans.Count != responses.Length;
                    long limit = reply != null && world.Tick < reply.Boundary ? reply.Boundary : horizon;
                    bool recovery = observe != null && reply == null && !pendingReply && candidatePlanId != 0
                        && world.Tick > impact && world.CanSkipAttackRecovery(candidatePlanId);
                    world.SkipQuietForecastTicks(limit, keepObservationTick: pendingReply || (observe != null && !recovery),
                        settledBranch: recovery || (dodgeSuffix && !pendingReply && world.Tick > impact));
                }
                long tick = world.Tick + 1;
                var result = world.StepForecast(compact,
                    compact ? (_interactions ??= new ForecastInteractionWorkspace()) : null);
                finalUnits = result.Units;
                if (valueControl && world.CurrentTurnWindow is { } controlWindow && hostile.Contains(controlWindow.OwnerUnitId.Value)
                    && result.Units.Any(u => u.UnitId == controlWindow.OwnerUnitId.Value && u.Knockdown != null))
                    knockdownWindowTicks++;
                if(pressure)foreach(var e in result.Events.Events.OfType<AdrenalineLedgerChangedEvent>())
                    exchanges.Add(new AiResourceExchange(tick,e.UnitId.Value,(int)e.ChangeKind,e.AvailableBefore,e.AvailableAfter,e.ReservationAmount));
                if (settings?.Sampling != null)
                    foreach (var ledger in world.CurrentSnapshot.Resources.AdrenalineLedgers ?? Array.Empty<AdrenalineLedgerSnapshot>())
                        if (!expiries.ContainsKey(ledger.UnitId) && _decision.AdrenalineLedgers.Any(l => l.UnitId == ledger.UnitId && l.CycleId != ledger.CycleId))
                            expiries.Add(ledger.UnitId, tick);
                if (request != null && tick == request.TargetTick)
                {
                    var rejected = result.Events.Events.OfType<CommandRejectedEvent>().FirstOrDefault();
                    if (rejected != null)
                        return new AiActionForecast(rejected.ReasonCode, horizon, Array.Empty<UnitSnapshot>(), -1, 0, 0,
                            Coverage: AiForecastCoverage.Rejected, ObservedThroughTick: world.Tick);
                    var accepted = result.Events.Events.OfType<ActionPlanCreatedEvent>().LastOrDefault();
                    if (accepted != null) coveragePlanId = accepted.ActionPlanId;
                    if (accepted != null && settings?.Sampling != null && request.Payload is ReactionCommandPayload)
                    { candidatePlanId = accepted.ActionPlanId; start = accepted.StartTick; end = accepted.EndTick; }
                    if (request.Payload is ScheduleEditPayload)
                    {
                        var created = result.Events.Events.OfType<ActionPlanCreatedEvent>().LastOrDefault(e => e.Origin == (int)ActionPlanOrigin.Ordinary);
                        if (created != null)
                        {
                            candidatePlanId = created.ActionPlanId; start = created.StartTick; end = created.EndTick;
                            if(followUp!=null){firstPlanId=created.ActionPlanId;firstEnd=created.EndTick;}
                            var timing = world.Definition.FindAction(new ActionSpecId(created.ActionSpecId)).Timing as AttackTimingSpec;
                            impact = timing == null ? 0 : end - timing.RecoveryTicks;
                        }
                    }
                }
                if(followUp!=null && tick==followRequestTick)
                {
                    var rejected=result.Events.Events.OfType<CommandRejectedEvent>().FirstOrDefault();
                    if(rejected!=null)return new AiActionForecast(rejected.ReasonCode,horizon,Array.Empty<UnitSnapshot>(),-1,0,0,
                        Coverage:AiForecastCoverage.Rejected,ObservedThroughTick:world.Tick);
                    var created=result.Events.Events.OfType<ActionPlanCreatedEvent>().LastOrDefault(e=>e.Origin==(int)ActionPlanOrigin.Ordinary);
                    if(created==null)throw new LogicDefinitionException("AI_SEQUENCE_FOLLOW_UP_NOT_CREATED");
                    followPlanId=coveragePlanId=candidatePlanId=created.ActionPlanId;followStart=created.StartTick;
                }
                if(pressure && tick==bridgeRequestTick)
                {
                    var rejected=result.Events.Events.OfType<CommandRejectedEvent>().FirstOrDefault();
                    if(rejected!=null)return new AiActionForecast(rejected.ReasonCode,horizon,Array.Empty<UnitSnapshot>(),-1,0,0,
                        Coverage:AiForecastCoverage.Rejected,ObservedThroughTick:world.Tick);
                    var created=result.Events.Events.OfType<ActionPlanCreatedEvent>().LastOrDefault(e=>e.Origin==(int)ActionPlanOrigin.Ordinary);
                    if(created==null)throw new LogicDefinitionException("AI_CONTINUATION_MOVE_NOT_CREATED");
                    bridgePlanId=coveragePlanId=candidatePlanId=created.ActionPlanId;
                }
                if (candidatePlanId != 0)
                {
                    var plan = result.Plans.FirstOrDefault(p => p.ActionPlanId == candidatePlanId);
                    if (plan != null) { if(followPlanId==0 && (!pressure || candidatePlanId==firstPlanId))start = plan.StartTick;else if(followPlanId!=0)followStart=plan.StartTick; impact = plan.ImpactTick; end = plan.EndTick; }
                }
                long after = result.Units.Where(u => hostile.Contains(u.UnitId)).Sum(u => (long)u.HealthQ10);
                if (firstHit < 0 && after < before) firstHit = tick;
                foreach (var fact in result.Events.Events)
                {
                    if (fact is ActionPlanTerminatedEvent terminated && threats.TryGetValue(terminated.ActionPlanId, out long due)
                        && terminated.Tick < due && interrupted.Add(terminated.ActionPlanId)
                        && valueControl && terminated.Reason == (int)ActionTerminationReason.InterruptedByControl)
                        scalarInterruptions++;
                    if (fact is ClashParticipantResolvedEvent clash && hostile.Contains(clash.OwnerUnitId.Value))
                        clashes.Add(clash.ActionPlanId.Value);
                }
                foreach(var response in responses.Where(r=>tick==r.Request.TargetTick))
                {
                    var rejected = result.Events.Events.OfType<CommandRejectedEvent>().FirstOrDefault();
                    if (rejected != null) return new AiActionForecast(rejected.ReasonCode, horizon, Array.Empty<UnitSnapshot>(), -1, 0, 0,
                        Coverage: AiForecastCoverage.Rejected, ObservedThroughTick: world.Tick);
                    replyPlanId = result.Events.Events.OfType<ActionPlanCreatedEvent>().LastOrDefault()?.ActionPlanId ?? 0;
                    if (replyPlanId == 0) throw new LogicDefinitionException("AI_DEFENSE_REPLY_NOT_CREATED");
                    responsePlans.Add(replyPlanId);
                }
                foreach(var response in responses.Where(r=>tick==r.Boundary))
                {
                    var entry = world.CommandIngress.FindEntry(response.Controller);
                    if (entry == null || entry.Submit(response.Request) != null)
                        return new AiActionForecast("AI_DEFENSE_INGRESS_REJECTED", horizon, Array.Empty<UnitSnapshot>(), -1, 0, 0,
                            Coverage: AiForecastCoverage.Rejected, ObservedThroughTick: world.Tick);
                }
                if(followUp!=null && firstPlanId!=0 && followRequestTick<0 && !world.IsEnded && !stopped)
                {
                    var first=world.AiActionPlanLookup.FindPlan(new ActionPlanId(firstPlanId));
                    firstEnd=first.EndTick;
                    var prerequisite=bridgePlanId==0?first:world.AiActionPlanLookup.FindPlan(new ActionPlanId(bridgePlanId));
                    if(prerequisite.IsTerminal && !(bridgeRequestTick>=0 && bridgePlanId==0))
                    {
                        if(prerequisite.State!=ActionPlanState.Completed)
                        {
                            if(pressure){stopped=true;continue;}
                            return new AiActionForecast("AI_SEQUENCE_FIRST_STEP_TERMINATED",horizon,
                                Array.Empty<UnitSnapshot>(),-1,0,0,Coverage:AiForecastCoverage.Rejected,ObservedThroughTick:world.Tick);
                        }
                        var snapshot=world.DecisionSnapshotFor(_decision.ControllerId);
                        var window=snapshot.OwnWindow;
                        if(tick%AiTacticalPolicy.OrdinaryThinkInterval==0 && window!=null && window.IsOpen && window.IsAcceptingSubmissions && tick+1<window.EndTick)
                        {
                            var edit=((ScheduleEditPayload)request.Payload).Operations.OfType<AddOrdinaryPlanOperation>().Single();
                            var actor=snapshot.VisibleUnits.FirstOrDefault(u=>u.UnitId==edit.OwnerUnitId.Value && u.IsAlive);
                            var target=snapshot.VisibleUnits.FirstOrDefault(u=>u.UnitId==followUp.TargetUnitId.Value && u.IsAlive);
                            if(actor==null || target==null)
                            {
                                if(pressure){stopped=true;continue;}
                                return new AiActionForecast("AI_SEQUENCE_TARGET_UNAVAILABLE",horizon,
                                    Array.Empty<UnitSnapshot>(),-1,0,0,Coverage:AiForecastCoverage.Rejected,ObservedThroughTick:world.Tick);
                            }
                            var next=new CommandRequest(tick+1,new ScheduleEditScope(snapshot.ScheduleRevision,new WindowId(window.WindowId)),
                                new ScheduleEditPayload(new ScheduleEditOperation[]{new AddOrdinaryPlanOperation(1,edit.OwnerUnitId,followUp.ActionSpecId,
                                    PrimaryTargetUnitId:followUp.TargetUnitId,Facing:AiTacticalCandidateBuilder.Aim(target.X-actor.X,target.Y-actor.Y))}));
                            if(pressure)
                            {
                                var payload=world.Definition.FindAction(followUp.ActionSpecId)?.Payload as AttackPayloadSpec;
                                if(payload==null){stopped=true;continue;}
                                var area=payload.Pattern.Directions[(int)AiTacticalCandidateBuilder.Aim(target.X-actor.X,target.Y-actor.Y)]
                                    .GetTranslated(new Grid.GridPoint(actor.X,actor.Y));
                                var footprint=VolumeFootprint.ResolveTriangles(world.Definition.VolumeDirectionsOf(new UnitDefinitionId(target.DefinitionId)),
                                    new Grid.GridPoint(target.X,target.Y),(Grid.GridDirection)target.Facing);
                                if(!area.Intersect(footprint).Any())
                                {
                                    if(bridgeRequestTick>=0){stopped=true;continue;}
                                    var context=AiDecisionContextFactory.Build(snapshot,_decision.ControllerId,world.AiReactionOpportunities,
                                        world.AiActionPlanLookup,world.MovementPathCalculator) with {ForecastSettings=settings,NormalPreview=(issuer,command)=>
                                        {
                                            var scope=(ScheduleEditScope)command.Scope;
                                            return world.ScheduleEditor.Apply(((ScheduleEditPayload)command.Payload).Operations,command.TargetTick,
                                                scope.ExpectedScheduleRevision,world.ScheduleRevision,preview:true,expectedWindowId:scope.ExpectedWindowId,issuer:issuer).RejectionCode;
                                        }};
                                    var attackCandidate=new AiTacticalCandidate("CONTINUATION",ActionType.Attack,next,false,0);
                                    var bridge=AiShortPlanCandidateBuilder.ApproachesFor(context,attackCandidate).FirstOrDefault();
                                    if(bridge==null){stopped=true;continue;}
                                    next=bridge.Request;bridgeRequestTick=tick+1;
                                }
                            }
                            var entry=world.CommandIngress.FindEntry(_decision.ControllerId);
                            if(entry==null || entry.Submit(next)!=null)return new AiActionForecast("AI_SEQUENCE_INGRESS_REJECTED",horizon,
                                Array.Empty<UnitSnapshot>(),-1,0,0,Coverage:AiForecastCoverage.Rejected,ObservedThroughTick:world.Tick);
                            if(bridgeRequestTick!=tick+1)followRequestTick=tick+1;
                        }
                    }
                }
                if (!world.IsEnded && candidatePlanId != 0 && observe != null)
                {
                    bool canBranch = UseFastForecast && followUp == null && settings?.Sampling == null
                        && !valueControl && world.Tick < impact && world.ActiveEffectCount == 0
                        && result.Units.All(u => u.ForcedMotion == null && u.Knockdown == null);
                    observe(world, candidatePlanId, canBranch
                        ? new AttackPrefix(world, candidatePlanId, start, impact, end, firstHit, interrupted, clashes) : null);
                }
            }
            var candidatePlan = coveragePlanId == 0 ? null : world.AiActionPlanLookup.FindPlan(new ActionPlanId(coveragePlanId));
            bool complete = request == null || world.IsEnded || candidatePlan?.IsTerminal == true;
            if(followUp!=null)complete &= followPlanId!=0 && candidatePlan?.IsTerminal==true;
            if(pressure && (stopped || world.IsEnded))complete=true;
            var replyPlan = replyPlanId == 0 ? null : world.AiActionPlanLookup.FindPlan(new ActionPlanId(replyPlanId));
            if (reply != null && !world.IsEnded) complete &= replyPlan?.IsTerminal == true;
            if(pressure && !world.IsEnded)complete &= responsePlans.Count==responses.Length && responsePlans.All(id=>world.AiActionPlanLookup.FindPlan(new ActionPlanId(id))?.IsTerminal==true);
            return new AiActionForecast(null, horizon, finalUnits, firstHit, interrupted.Count, clashes.Count, start, impact, end,
                complete ? AiForecastCoverage.Complete : AiForecastCoverage.Uncovered, world.Tick,
                Math.Max(candidatePlan?.EndTick ?? 0, replyPlan?.EndTick ?? 0), candidatePlan == null ? 0 : (int)candidatePlan.TerminationReason)
                { ResourceExpiries = expiries.OrderBy(p => p.Key).Select(p => new AiResourceExpiry(p.Key, p.Value)).ToArray(),
                    HasAdmittedPlan = coveragePlanId != 0,
                    FirstStepEndTick=firstEnd,FollowUpRequestTick=followRequestTick,FollowUpStartTick=followStart,
                    SequenceCompleted=followUp!=null && complete && followPlanId!=0,
                    FirstPlanId=firstPlanId,FollowUpPlanId=followPlanId,BridgePlanId=bridgePlanId,ResourceExchanges=exchanges.ToArray(),
                    ScalarInterruptions = scalarInterruptions, KnockdownWindowTicks = knockdownWindowTicks };
        }
    }
}
