using System;
using System.Collections.Generic;
using System.Linq;
using ProjectHero.Logic.AI;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Snapshots;
using ProjectHero.Logic.Turns;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Combat;

namespace ProjectHero.Logic.Simulation
{
    /// <summary>Production windows and AI use only validated definitions and this world's readonly facts.</summary>
    public sealed class ProductionBattleComposition : ITurnWindowSchedule, IAiRuntimeStateSource
    {
        private readonly EncounterDefinition _encounter;
        private readonly List<AiControllerLogic> _ai = new List<AiControllerLogic>();
        private readonly List<UnitId> _order = new List<UnitId>();
        private readonly HashSet<long> _playerUnits = new HashSet<long>();
        private readonly Dictionary<long, float> _speed = new Dictionary<long, float>();
        private BattleSimulation _simulation;
        private readonly Dictionary<UnitId, int> _initiative = new();
        public InitiativeRound Round { get; private set; }
        internal int NextMember { get; private set; }
        private long[] _roundOrder = Array.Empty<long>();
        private readonly List<FormationLock> _locks = new();
        internal IReadOnlyList<FormationLock> Locks => _locks.AsReadOnly();

        internal string LockFormation(WindowCommandPayload command, WindowId expectedWindow)
        {
            var window = _simulation.CurrentTurnWindow;
            if (Round == null || window == null || window.WindowId != expectedWindow || !window.IsAcceptingSubmissions)
                return TurnWindowCodes.STALE_OR_CLOSED_WINDOW;
            var actor = command.Actor;
            if (!window.Owns(actor)) return TurnWindowCodes.NO_SUBMISSION_AUTHORITY;
            if (!_simulation.LogicGrid.TryGetAnchor(actor, out var origin)) return "FORMATION_ACTOR_UNAVAILABLE";
            var occupied = new HashSet<long>(_locks.Where(l => l.RoundNumber == Round.Number + 1)
                .SelectMany(l => l.Group.Members));
            if (occupied.Contains(actor.Value)) return "FORMATION_ALREADY_LOCKED";
            var near = new List<(long Id, long Distance)>();
            foreach (var member in _initiative.Keys)
            {
                if (member == actor || occupied.Contains(member.Value) || !_simulation.LogicGrid.TryGetAnchor(member, out var pos)) continue;
                long distance = InitiativeRounds.Distance(origin, pos);
                if (distance <= 8) near.Add((member.Value, distance));
            }
            bool duel = command.WindowKind == WindowCommandKind.Challenge;
            long[] members;
            int fee = 0;
            if (duel)
            {
                if (!near.Any(m => m.Id == command.Target.Value) || !_simulation.AreHostile(actor, command.Target))
                    return "CHALLENGE_TARGET_UNAVAILABLE";
                members = new[] { actor.Value, command.Target.Value };
                var error = _simulation.PayChallenge(actor, out fee);
                if (error != null) return error;
            }
            else
            {
                if (near.Count < 2) return "FORMATION_NEEDS_TWO";
                members = new[] { actor.Value }.Concat(near.OrderBy(m => m.Distance).ThenBy(m => m.Id).Take(2).Select(m => m.Id)).ToArray();
            }
            _locks.Add(new FormationLock(new InitiativeGroup(Array.AsReadOnly(members), 0, duel), fee, Round.Number + 1));
            return null;
        }

        private InitiativeRound BuildNextRound()
        {
            var members = new List<InitiativeMember>();
            foreach (var entry in _initiative)
                if (_simulation.LogicGrid.TryGetAnchor(entry.Key, out var position))
                    members.Add(new InitiativeMember(entry.Key.Value, position, entry.Value));
            return members.Count == 0 ? null : InitiativeRounds.Build(members, _encounter.FormationRadius, Round,
                _locks.Select(l => l.Group).ToArray());
        }

        // Check the scheduled opening before the pre-command death phase removes the participants.
        internal FormationLock DuelDueAtOpen(long tick)
        {
            if (_simulation.CurrentTurnWindow != null || tick <= _simulation.WindowManager.LastClosedAtTick ||
                !_locks.Any(l => l.Group.Duel)) return null;
            long owner = _roundOrder.Skip(NextMember).FirstOrDefault(id => _simulation.LogicGrid.TryGetAnchor(new UnitId(id), out _));
            int round = Round?.Number ?? 0;
            if (owner == 0)
            {
                var next = BuildNextRound();
                if (next == null) return null;
                owner = next.Groups[0].Members[0];
                round = next.Number;
            }
            return _locks.Find(l => l.RoundNumber == round && l.Group.Duel && l.Group.Members.Contains(owner));
        }

        internal void ResolveDeaths(IReadOnlyDictionary<long, UnitId> killers, FormationLock opening = null)
        {
            for (int i = _locks.Count - 1; i >= 0; i--)
            {
                var pending = _locks[i];
                var ids = pending.Group.Members;
                if (ids.All(id => _simulation.LogicGrid.TryGetAnchor(new UnitId(id), out _))) continue;
                _locks.RemoveAt(i);
                if (!pending.Group.Duel || pending == opening) continue;
                foreach (long id in ids)
                {
                    if (!killers.TryGetValue(id, out var killer) || !killer.IsValid || ids.Contains(killer.Value)) continue;
                    var survivor = new UnitId(ids.First(other => other != id));
                    if (_simulation.LogicGrid.TryGetAnchor(survivor, out _))
                        _simulation.QueueCancelledChallenge(survivor, new UnitId(id), pending.Fee);
                }
            }
        }

        // An AI fork only schedules windows. Do not create nested AI controllers, observers,
        // or a concurrent command source. Mutable schedule collections belong to this fork.
        internal ProductionBattleComposition(ProductionBattleComposition source)
        {
            _encounter = source._encounter;
            _order.AddRange(source._order);
            _playerUnits.UnionWith(source._playerUnits);
            foreach (var pair in source._speed) _speed.Add(pair.Key, pair.Value);
            foreach (var pair in source._initiative) _initiative.Add(pair.Key, pair.Value);
            Assembly = new BattleSimulationAssembly(turnWindowSchedule: this);
        }

        internal void CopyRoundTo(ProductionBattleComposition other)
        {
            other.Round = Round;
            other.NextMember = NextMember;
            other._roundOrder = _roundOrder;
            other._locks.AddRange(_locks);
        }
        public BattleSimulationAssembly Assembly { get; }
        public IReadOnlyList<AiControllerLogic> AiControllers => _ai.AsReadOnly();

        public ProductionBattleComposition(BattleDefinition definition, EncounterDefinitionId encounterId, BattleRuntimeInputs inputs,
            StepPhaseTimingRecorder phaseTiming = null)
            : this(definition, encounterId, inputs, phaseTiming, null) { }

        // A preview's simulation can take ownership of this fresh initialization. The composition
        // reads its bindings only and never retains the mutable counters or faction resolver.
        internal ProductionBattleComposition(BattleDefinition definition, BattleInitializationResult initial)
            : this(definition, initial.EncounterId, initial.RuntimeInputs, null, initial) { }

        private ProductionBattleComposition(BattleDefinition definition, EncounterDefinitionId encounterId, BattleRuntimeInputs inputs,
            StepPhaseTimingRecorder phaseTiming, BattleInitializationResult initial)
        {
            _encounter = definition.FindEncounter(encounterId);
            if (_encounter?.TurnSubmission == null) throw new LogicDefinitionException("PRODUCTION_TURN_SUBMISSION_MISSING", encounterId.Value);
            initial ??= BattleInitializer.BuildInitialState(definition, encounterId, inputs);
            var playerUnits = _playerUnits;
            foreach (var binding in _encounter.Controllers)
            {
                if (binding.SourceKind == CommandSourceKind.Player)
                    foreach (var id in initial.ControllerToUnitIds[binding.ControllerId]) playerUnits.Add(id.Value);
                if (binding.SourceKind != CommandSourceKind.Ai) continue;
                var ai = new AiControllerLogic(inputs.InitialRngSeed); ai.RegisterController(binding); _ai.Add(ai);
            }
            var speed = _speed;
            foreach (var slot in _encounter.Slots)
            {
                var unit = definition.FindUnit(slot.DefinitionId);
                if (unit.Traits.Control == UnitControl.Passive) continue;
                UnitId id = initial.SlotToUnitId[slot.SlotId];
                _order.Add(id);
                _initiative[id] = unit.Initiative;
                speed.Add(id.Value, unit.ActionSpeed);
            }
            _order.Sort((a, b) =>
            {
                int rank = (playerUnits.Contains(a.Value) ? 0 : 1).CompareTo(playerUnits.Contains(b.Value) ? 0 : 1);
                if (rank != 0) return rank;
                int actionSpeed = speed[b.Value].CompareTo(speed[a.Value]);
                return actionSpeed != 0 ? actionSpeed : a.Value.CompareTo(b.Value);
            });
            _ai.Sort((a, b) => StringComparer.Ordinal.Compare(a.RegisteredControllerIds[0], b.RegisteredControllerIds[0]));
            var observers = new IDecisionObserver[_ai.Count];
            for (int i = 0; i < observers.Length; i++) observers[i] = _ai[i];
            Assembly = new BattleSimulationAssembly(turnWindowSchedule: this, decisionObservers: observers,
                aiRuntimeStates: this, concurrentHeroUnitId: initial.SlotToUnitId[_encounter.TurnSubmission.ConcurrentHeroSlot], phaseTiming: phaseTiming);
        }

        public void Attach(BattleSimulation simulation)
        {
            if (_simulation != null) throw new InvalidOperationException("Composition is already attached");
            _simulation = simulation;
            foreach (var ai in _ai) ai.AttachPorts(simulation.AiReactionOpportunities, simulation.AiActionPlanLookup,
                simulation.MovementPathCalculator, PreviewNormalCommand, simulation.CreateAiForecast, simulation.AiExecutionFeedback);
        }

        internal void RegisterCreatedUnit(UnitId id, UnitDefinition definition, ControllerId controller)
        {
            if (definition.Traits.Control == UnitControl.Passive) return;
            _order.Add(id); _speed.Add(id.Value, definition.ActionSpeed);
            _initiative[id] = definition.Initiative;
            foreach (var binding in _encounter.Controllers)
                if (binding.ControllerId == controller && binding.SourceKind == CommandSourceKind.Player)
                    _playerUnits.Add(id.Value);
            _order.Sort((a, b) => {
                int rank = (_playerUnits.Contains(a.Value) ? 0 : 1).CompareTo(_playerUnits.Contains(b.Value) ? 0 : 1);
                if (rank != 0) return rank;
                int speed = _speed[b.Value].CompareTo(_speed[a.Value]);
                return speed != 0 ? speed : a.Value.CompareTo(b.Value);
            });
        }

        private string PreviewNormalCommand(ControllerId issuer, CommandRequest request)
        {
            if (!(request?.Scope is ScheduleEditScope scope) || !(request.Payload is ScheduleEditPayload payload))
                return CommandCodes.SCOPE_PAYLOAD_MISMATCH;
            return _simulation.ScheduleEditor.Apply(payload.Operations, request.TargetTick,
                scope.ExpectedScheduleRevision, _simulation.ScheduleRevision, preview: true,
                expectedWindowId: scope.ExpectedWindowId, issuer: issuer).RejectionCode;
        }

        public WindowOpenRequest TryOpenDue(long tick)
        {
            if (_simulation == null || _simulation.IsEnded || _simulation.CurrentTurnWindow != null) return null;
            var manager = _simulation.WindowManager;
            if (tick <= manager.LastClosedAtTick) return null;
            if (_encounter.FormationRadius > 0)
            {
                while (true)
                {
                    if (NextMember >= _roundOrder.Length)
                    {
                        var next = BuildNextRound();
                        if (next == null) return null;
                        Round = next;
                        _locks.RemoveAll(l => !l.Group.Duel || l.RoundNumber < Round.Number);
                        _roundOrder = Round.Groups.SelectMany(group => group.Members).ToArray();
                        NextMember = 0;
                    }
                    var owner = new UnitId(_roundOrder[NextMember++]);
                    if (!_simulation.LogicGrid.TryGetAnchor(owner, out _)) continue;
                    var duel = _locks.Find(l => l.RoundNumber == Round.Number && l.Group.Duel && l.Group.Members.Contains(owner.Value));
                    UnitId partner = default;
                    if (duel != null)
                    {
                        _locks.Remove(duel);
                        partner = new UnitId(_roundOrder[NextMember++]);
                    }
                    return new WindowOpenRequest(owner, _encounter.TurnSubmission.WindowDurationTicks, partner);
                }
            }
            // The latest closed window is already captured in the authoritative window history.
            // Advance from its actual owner; skipped dead slots must not cause repeated turns.
            int first = manager.LastClosedWindowId == 0 ? 0
                : (_order.IndexOf(manager.LastClosedOwnerUnitId) + 1) % _order.Count;
            for (int i = 0; i < _order.Count; i++)
            {
                UnitId id = _order[(first + i) % _order.Count];
                var state = _simulation.FindUnitStateMachine(id);
                if (state != null && state.CurrentState != Units.UnitState.Dead)
                    return new WindowOpenRequest(id, _encounter.TurnSubmission.WindowDurationTicks);
            }
            return null;
        }
        public IReadOnlyList<AiControllerRuntimeState> CaptureRuntimeStatesOrdered()
        {
            var states = new List<AiControllerRuntimeState>();
            foreach (var ai in _ai) states.AddRange(ai.CaptureRuntimeStatesOrdered());
            return states.AsReadOnly();
        }
        public static BattleSimulation Create(BattleDefinition definition, EncounterDefinitionId encounterId, BattleRuntimeInputs inputs,
            StepPhaseTimingRecorder phaseTiming = null)
        {
            var composition = new ProductionBattleComposition(definition, encounterId, inputs, phaseTiming);
            var simulation = BattleSimulation.Create(definition, encounterId, inputs, composition.Assembly);
            composition.Attach(simulation); return simulation;
        }
    }
}
