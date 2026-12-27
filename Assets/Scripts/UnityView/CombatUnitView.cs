using System;
using System.Collections.Generic;
using ProjectHero.Logic;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Interactions;
using ProjectHero.Logic.Snapshots;
using ProjectHero.Logic.Units;
using ProjectHero.Core.Compatibility.Runtime;
using UnityEngine;

namespace ProjectHero.UnityView
{
    /// <summary>Applies the snapshots and events of the assigned runtime unit to its scene model.</summary>
    public sealed class CombatUnitView : MonoBehaviour
    {
        // Serialized for the legacy comparison scene. Authored views receive their runtime unit directly.
        [SerializeField, HideInInspector]
        private string _encounterSlotId;
        [SerializeField] private GridView _grid;
        [SerializeField, Min(0.001f)] private float _displacementSeconds = 0.12f;
        [SerializeField] private float _heightOffset;
        [SerializeField] private Transform _bodyVisual;
        [SerializeField] private Animator _animator;
        [SerializeField] private CombatAnimationProfile _animationProfile;
        private CombatUnitAnimation _animation;
        private ActionPlanSnapshot _motion;
        private MovementSegmentSnapshot _step;
        private FootprintModelView _footprintModel;
        private readonly HashSet<string> _animationTriggers = new HashSet<string>(StringComparer.Ordinal);
        private Vector3 _bodyScale;
        private Vector3 _originalPosition;
        private Quaternion _originalRotation;
        private bool _originalBodyActive;
        private float _bounceRemaining;
        private Vector3 _from, _to;
        private float _elapsed;
        private bool _interpolating;
        private long _movementPlanId, _battleTick, _segmentStart, _segmentEnd;
        private float _visualFraction;
        private bool _forced;
        private long _slideEnd = -1;
        private long _scheduledEnd = -1, _blockedEnd = -1;
        internal CombatWeaponPose WeaponPose => _animation?.Pose;
        internal ActionPlanSnapshot Attack => _step == null ? _motion : null;
        private bool _paused;
        private bool _battleEnded;
        private float _animatorSpeed = 1;
        public void SetPresentationPaused(bool paused)
        {
            if (_paused == paused) return;
            _paused = paused;
            if (_animation == null && _animator != null)
            { if (paused) { _animatorSpeed = _animator.speed; _animator.speed = 0; } else _animator.speed = _animatorSpeed; }
        }
        public string EncounterSlotId => _encounterSlotId;
        public UnitId UnitId { get; private set; }
        public FactionId FactionId { get; private set; }
        public UnitSnapshot LatestSnapshot { get; private set; }
        public bool IsInterpolating => _interpolating;

        // Emit a trail only for distance already covered by the visual anchor.
        public bool TryGetKnockbackTrail(out Vector3 from, out Vector3 head)
        {
            from = _from;
            head = transform.position;
            return _forced && _interpolating && (head - from).sqrMagnitude > .000001f;
        }

        public void Configure(string slot, GridView grid, float heightOffset = 0)
        {
            if (UnitId.IsValid) throw new InvalidOperationException("View is already bound");
            _encounterSlotId = slot; _grid = grid; _heightOffset = heightOffset;
        }
        private Vector3 CellWorld(GridPoint point) => _grid.GridToWorld(point) + Vector3.up * _heightOffset;
        public void ConfigureBody(Transform body, Animator animator) { _bodyVisual = body; _animator = animator; }
        internal void ConfigureFootprintModel(FootprintModelView model, VolumeSpec volume)
        {
            _footprintModel = model;
            _footprintModel.Configure(volume, _grid.SideLength);
        }

        public void PlayFeedback(string kind)
        {
            if (_animation != null) return; // Committed snapshots and damage facts drive this model.
            if (_footprintModel == null && (kind == "Damage" || kind == "Clash" || kind == "WallImpact" || kind == "Interrupted"))
                _bounceRemaining = .12f;
            if (_animator != null && _animationTriggers.Contains(kind)) _animator.SetTrigger(kind);
        }

        public string ValidateAttackModels(BattleDefinition definition, string unitId)
            => CombatAttackLoadout.Build(definition, unitId, _animationProfile, _animator, out _);

        public void Bind(BattleInitializationResult mapping, UnitSnapshot snapshot, BattleDefinition definition = null)
        {
            var slot = new EncounterSlotId(_encounterSlotId);
            if (!mapping.SlotToUnitId.TryGetValue(slot, out var unit)
                || !mapping.SlotToFaction.TryGetValue(slot, out var faction))
                throw new LogicDefinitionException("VIEW_SLOT_BINDING_INVALID", _encounterSlotId);
            Bind(unit, faction, snapshot, definition);
        }

        internal void Bind(UnitId unit, FactionId faction, UnitSnapshot snapshot, BattleDefinition definition = null)
        {
            if (_grid == null || snapshot == null || snapshot.UnitId != unit.Value || snapshot.FactionId != faction.Value)
                throw new LogicDefinitionException("VIEW_SLOT_BINDING_INVALID", name + "|" + unit.Value);
            if (!UnitId.IsValid)
            {
                _originalPosition = transform.position; _originalRotation = transform.rotation;
                _originalBodyActive = _bodyVisual != null && _bodyVisual.gameObject.activeSelf;
            }
            UnitId = unit; FactionId = faction; LatestSnapshot = snapshot;
            _interpolating = false;
            _movementPlanId = 0; _forced = false;
            _bounceRemaining = 0;
            if (_bodyVisual != null) { _bodyScale = _bodyVisual.localScale; _bodyVisual.gameObject.SetActive(snapshot.IsAlive); }
            BindAnimation(definition);
            transform.position = CellWorld(new GridPoint(snapshot.X, snapshot.Y));
        }

        private void BindAnimation(BattleDefinition definition)
        {
            ReleaseAnimation();
            var error = CombatAttackLoadout.Build(definition, LatestSnapshot.DefinitionId, _animationProfile, _animator, out var loadout);
            if (error != null) throw new LogicDefinitionException("VIEW_ATTACK_BINDING_INVALID", error);
            _animationTriggers.Clear();
            if (_animationProfile != null && _animationProfile.Ready && _animator != null && _bodyVisual != null)
            {
                _animation = new CombatUnitAnimation(_animator, _bodyVisual, _animationProfile, LatestSnapshot, loadout, _grid);
                _animation.Sample(0, LatestSnapshot);
                return;
            }
            if (_animator != null && _animator.runtimeAnimatorController != null)
                foreach (var parameter in _animator.parameters)
                    if (parameter.type == AnimatorControllerParameterType.Trigger) _animationTriggers.Add(parameter.name);
        }

        private void ReleaseAnimation()
        {
            _slideEnd = -1;
            _scheduledEnd = _blockedEnd = -1;
            _animation?.Dispose();
            _animation = null;
            _battleEnded = false;
            _motion = null;
            _step = null;
        }

        private void OnDestroy() => ReleaseAnimation();

        public void Unbind()
        {
            SetPresentationPaused(false);
            ReleaseAnimation();
            if (!UnitId.IsValid) return;
            transform.position = _originalPosition; transform.rotation = _originalRotation;
            if (_bodyVisual != null) { _bodyVisual.localScale = _bodyScale; _bodyVisual.gameObject.SetActive(_originalBodyActive); }
            UnitId = default; FactionId = default; LatestSnapshot = null;
            _interpolating = false; _forced = false; _movementPlanId = 0; _bounceRemaining = 0;
        }

        internal void BindCreated(UnitSnapshot snapshot, BattleDefinition definition)
        {
            if (_grid == null || snapshot == null || snapshot.UnitId <= 0 || string.IsNullOrEmpty(snapshot.FactionId))
                throw new LogicDefinitionException("VIEW_CREATED_BINDING_INVALID", "");
            UnitId = default; _encounterSlotId = string.Empty;
            _originalPosition = transform.position; _originalRotation = transform.rotation;
            _originalBodyActive = _bodyVisual != null && _bodyVisual.gameObject.activeSelf;
            UnitId = new UnitId(snapshot.UnitId); FactionId = new FactionId(snapshot.FactionId);
            LatestSnapshot = snapshot; _interpolating = false; _movementPlanId = 0; _forced = false;
            _bounceRemaining = 0;
            if (_bodyVisual != null) _bodyScale = _bodyVisual.localScale;
            BindAnimation(definition);
            ApplySnapshot(snapshot);
        }

        public void Consume(LogicEvent fact)
        {
            if (_animation != null)
            {
                switch (fact)
                {
                    case DamageChannelResolvedEvent contact when contact.TargetUnitId == UnitId:
                        _animation.Contact(contact.Tick, contact.IncomingDirection, contact.AfterMomentumResistanceUnits);
                        break;
                    case TargetAggregateResolvedEvent result when result.TargetUnitId == UnitId && result.IsKnockedDown
                            && result.ResultantDirection.HasValue:
                        _animation.Contact(result.Tick, result.ResultantDirection.Value, long.MaxValue);
                        break;
                    case ForcedDisplacementStartedEvent push when push.TargetUnitId == UnitId:
                        _animation.Impulse(push.Tick, push.Motion.Direction);
                        break;
                    case DodgeResolvedEvent dodge when dodge.DefenderUnitId == UnitId && dodge.DestinationCommitted:
                        _animation.Roll(dodge.Tick, dodge.From, dodge.To, CellWorld(dodge.From) - CellWorld(dodge.To));
                        break;
                    case BlockResolvedEvent block when block.DefenderUnitId == UnitId && block.Outcome != BlockContactOutcome.BlockIneffective:
                        _animation.Block(block.Tick);
                        break;
                    case GuardPartiallyResistedEvent guard when guard.DefenderUnitId == UnitId && guard.PartiallyResistedQ10 > 0:
                        _animation.Block(guard.Tick);
                        break;
                    case UnitDiedEvent death when death.UnitId == UnitId:
                        _animation.Die(death.Tick, LatestSnapshot.Facing);
                        break;
                }
            }
            if (_animation != null && (fact is DamageChannelResolvedEvent damage && damage.TargetUnitId == UnitId && damage.AfterBlockDamageQ10 > 0
                || fact is WallImpactDamageEvent wall && wall.TargetUnitId == UnitId && wall.AppliedDamageQ10 > 0))
                _animation.Hit(fact.Tick);
            if (fact is ForcedDisplacementResolvedEvent displacement && displacement.TargetUnitId == UnitId)
            {
                // Walking momentum has already traversed this step. Reconcile once,
                // including a collision, without replaying it as a legacy slide.
                if (_scheduledEnd == displacement.Tick)
                {
                    _scheduledEnd = _slideEnd = _blockedEnd = -1;
                    _forced = _interpolating = false;
                    transform.position = CellWorld(displacement.To);
                    return;
                }
                if (displacement.AppliedSteps > 0) _animation?.Knockback(displacement.Tick, displacement.Direction);
                _slideEnd = -1;
                _segmentStart = displacement.Tick;
                _interpolating = displacement.AppliedSteps > 0;
                _forced = true;
                _movementPlanId = 0;
                _elapsed = 0;
                _from = CellWorld(displacement.From);
                _to = CellWorld(displacement.To);
                transform.position = _from;
            }
            else if (fact is ActionPlanTerminatedEvent terminated)
            {
                if (terminated.ActionPlanId == _movementPlanId) _interpolating = false;
                if (terminated.ActionPlanId == _motion?.ActionPlanId) { _motion = null; _step = null; }
            }
        }

        public void ApplyMovementSnapshot(LogicSnapshot snapshot)
        {
            _battleTick = snapshot.Tick; _visualFraction = 0;
            _battleEnded = snapshot.BattleEnd.IsEnded;
            _motion = null; _step = null;
            bool sliding = _forced && _interpolating && (_slideEnd < 0 || _battleTick < _slideEnd);
            if (!sliding && _forced)
            {
                _interpolating = false;
                transform.position = _to;
            }
            // A slide owns only the anchor. Sample the concurrent action at its original tick.
            _forced = sliding; _movementPlanId = 0;
            foreach (var plan in snapshot.Plans)
            {
                if (plan.OwnerUnitId != UnitId.Value || plan.State != (int)ActionPlanState.Running) continue;
                // Non-attack plans have no impact tick.
                if (_animation != null && plan.ImpactTick > plan.StartTick && snapshot.Tick >= plan.StartTick && snapshot.Tick < plan.EndTick)
                {
                    _motion = plan;
                    break;
                }
                foreach (var segment in snapshot.MovementSegments)
                {
                    if (segment.ActionPlanId != plan.ActionPlanId) continue;
                    if (segment.EndTick > snapshot.Tick)
                    {
                        if (sliding)
                        {
                            if (_animation != null && segment.StartTick <= snapshot.Tick)
                            { _motion = plan; _step = segment; }
                            return;
                        }
                        _movementPlanId = plan.ActionPlanId;
                        _segmentStart = segment.StartTick; _segmentEnd = segment.EndTick;
                        _from = CellWorld(new GridPoint(segment.FromX, segment.FromY));
                        _to = CellWorld(new GridPoint(segment.ToX, segment.ToY));
                        if (_animation != null && segment.StartTick <= snapshot.Tick)
                        {
                            _motion = plan;
                            _step = segment;
                        }
                        _interpolating = true; return;
                    }
                }
            }
            _interpolating = sliding;
        }

        internal void BlockProjectedStep(long endTick) => _blockedEnd = endTick;

        private bool SampleForcedStep(UnitSnapshot unit, Vector3 committed)
        {
            var motion = unit.ForcedMotion;
            if (!unit.IsAlive || motion == null || motion.StepTicks <= 0 || _battleTick >= motion.NextStepTick)
            {
                if (_scheduledEnd >= 0)
                {
                    _scheduledEnd = _slideEnd = _blockedEnd = -1;
                    if (_forced) _forced = _interpolating = false;
                }
                return false;
            }

            // Authoritative occupancy changes at the end of the step. Move the
            // model over that same interval, starting on the triggering hit.
            long start = motion.NextStepTick - motion.StepTicks;
            var delta = GridNeighborTable.OffsetPoint(motion.Direction);
            var destination = CellWorld(new GridPoint(unit.X + delta.X, unit.Y + delta.Y));
            if (_scheduledEnd != motion.NextStepTick || _to != destination)
                _from = _scheduledEnd > _battleTick && start == _battleTick ? transform.position : committed;
            _segmentStart = start;
            _scheduledEnd = _slideEnd = motion.NextStepTick;
            _movementPlanId = 0;
            _forced = _interpolating = true;
            _to = destination;
            if (_blockedEnd == _scheduledEnd)
            {
                _from = _to = committed;
                _interpolating = false;
            }
            SampleSlide();
            return true;
        }

        public void ApplySnapshot(UnitSnapshot snapshot)
        {
            if (snapshot == null || snapshot.UnitId != UnitId.Value || snapshot.FactionId != FactionId.Value)
                throw new LogicDefinitionException("VIEW_SNAPSHOT_BINDING_MISMATCH", name + "|" + UnitId.Value);
            LatestSnapshot = snapshot;
            transform.rotation = _grid.transform.rotation * Quaternion.Euler(0, -30 * snapshot.Facing, 0);
            if (snapshot.IsAlive) _footprintModel?.ShowFacing((GridDirection)snapshot.Facing);
            if (_bodyVisual != null && (snapshot.IsAlive || _animation == null)) _bodyVisual.gameObject.SetActive(snapshot.IsAlive);
            Vector3 committed = CellWorld(new GridPoint(snapshot.X, snapshot.Y));
            bool scheduled = SampleForcedStep(snapshot, committed);
            if (!scheduled && (!_interpolating || (_forced && (_to - committed).sqrMagnitude > 0.000001f)))
            { _interpolating = false; transform.position = committed; }
            if (_animation != null)
            {
                if (!scheduled && _forced && _interpolating && snapshot.StateValue == UnitState.KnockedDown)
                {
                    // This interpolation shares the animation clock, including fast-forward and pause.
                    _slideEnd = _segmentStart + Math.Min(SlideTicks, Math.Max(1, snapshot.StateEndTick - _segmentStart));
                    SampleSlide();
                }
                if (!snapshot.IsAlive) _animation.SampleDeath(_battleTick);
                else if (_step != null && _forced)
                    _animation.Sample(_battleTick, snapshot, _motion, _step,
                        Vector3.Distance(CellWorld(new GridPoint(_step.FromX, _step.FromY)), CellWorld(new GridPoint(_step.ToX, _step.ToY))));
                else if (_step != null) SampleMovement();
                else _animation.Sample(_battleTick, snapshot, _motion, slideEnd: _slideEnd, slideTicks: SlideTicks);
            }
        }

        private void LateUpdate()
        {
            AdvanceVisual(Time.unscaledDeltaTime);
            if (_paused) return;
            if (_bodyVisual != null && _bounceRemaining > 0)
            {
                _bounceRemaining = Mathf.Max(0, _bounceRemaining - Time.unscaledDeltaTime);
                _bodyVisual.localScale = _bodyScale * (1 + .08f * Mathf.Sin(_bounceRemaining / .12f * Mathf.PI));
            }
        }
        private int SlideTicks => Mathf.Max(1, Mathf.CeilToInt(_displacementSeconds * UnityBattleDriver.TicksPerSecond));

        public void AdvanceVisual(float seconds)
        {
            // Ended battles have no further ticks. Let only the final fall finish.
            if (_battleEnded && _animation != null && !LatestSnapshot.IsAlive && _bodyVisual.gameObject.activeSelf)
                _animation.SampleDeath(_battleTick, Mathf.Max(0, seconds));
            if (_paused) return;
            // Use one continuous sample clock before, during and after a slide.
            // Advancing bones only while the anchor moves skips the first
            // in-between pose and repeats the final one.
            bool reaction = _animation?.SamplingReaction == true && LatestSnapshot.IsAlive;
            bool tickMovement = _interpolating && (_movementPlanId != 0 || (_forced && _slideEnd >= 0));
            if (reaction || tickMovement)
            {
                float previous = _visualFraction;
                _visualFraction = Mathf.Min(1, _visualFraction + Mathf.Max(0, seconds) * UnityBattleDriver.TicksPerSecond);
                if (reaction && previous != _visualFraction)
                    _animation.Sample(_battleTick, LatestSnapshot, _motion, fraction: _visualFraction,
                        slideEnd: _slideEnd, slideTicks: SlideTicks);
                if (tickMovement)
                {
                    if (_forced) SampleSlide();
                    else if (_animation == null || previous != _visualFraction) SampleMovement();
                    return;
                }
            }
            if (!_interpolating) return;
            _elapsed += Mathf.Max(0, seconds);
            float alpha = Mathf.Clamp01(_elapsed / _displacementSeconds);
            transform.position = Vector3.Lerp(_from, _to, Mathf.SmoothStep(0, 1, alpha));
            if (alpha >= 1) _interpolating = false;
        }

        private void SampleSlide()
        {
            float t = Mathf.Clamp01((_battleTick - _segmentStart + _visualFraction) / (_slideEnd - _segmentStart));
            // Give impact an immediate velocity. Keep speed continuous between
            // full steps, then brake over the last one.
            var motion = LatestSnapshot.ForcedMotion;
            bool continuing = motion != null && motion.RemainingMomentumUnits / 2 >= motion.ControlResistanceUnits;
            float progress = _scheduledEnd < 0 ? t * (1 + t * (1 - t)) : continuing ? t : t * (2 - t);
            transform.position = Vector3.Lerp(_from, _to, progress);
            if (t >= 1) _interpolating = false;
        }

        private void SampleMovement()
        {
            double alphaTick = (_battleTick - _segmentStart + _visualFraction) / Math.Max(1d, _segmentEnd - _segmentStart);
            transform.position = Vector3.Lerp(_from, _to, Mathf.Clamp01((float)alphaTick));
            if (_step != null)
                _animation.Sample(_battleTick, LatestSnapshot, _motion, _step, Vector3.Distance(_from, _to), _visualFraction);
        }
    }
}
