using System;
using ProjectHero.Core.Compatibility.Runtime;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Snapshots;
using ProjectHero.Logic.Units;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace ProjectHero.UnityView
{
    // Only the optional visual child turns. The grid anchor and the simulation keep their committed facing.
    internal sealed class CombatUnitAnimation : IDisposable
    {
        private readonly Animator _animator;
        private readonly RuntimeAnimatorController _controller;
        private readonly CombatAnimationProfile _baseProfile;
        private readonly CombatAttackLoadout _loadout;
        private readonly GridView _grid;
        private CombatAnimationProfile _profile;
        private AnimationPlayableOutput _output;
        private int _equipped = int.MinValue;
        private sealed class Bank
        {
            public AnimationMixerPlayable Mixer;
            public AnimationClipPlayable[] Inputs;
            public AnimatorControllerPlayable Reactions;
            public CombatWeaponPose Pose;
            public CombatAttackStep Step;
        }
        private readonly System.Collections.Generic.Dictionary<int, Bank> _banks = new();
        private readonly Transform _body;
        private readonly Quaternion _baseRotation;
        private readonly Vector3 _basePosition;
        private readonly double _idleOffset;
        private PlayableGraph _graph;
        private AnimationMixerPlayable _mixer;
        private AnimationClipPlayable _idle, _attack, _run, _hit;
        private AnimationClipPlayable _rise, _guard, _block, _roll, _death;
        private AnimationClipPlayable _knockback, _drivenFall;
        private long _travelTick, _settleTick;
        private readonly AnimatorCullingMode _originalCulling;
        private readonly Transform _abdomen;
        private readonly (Transform Bone, Vector3 Scale)[] _initialScales;
        private long _downStart = -1, _controlEnd, _riseAt, _finishRise, _impulseTick = -1;
        private long _contactTick = -1, _contactStrength;
        private GridDirection _contactDirection, _pushDirection;
        private GridDirection? _fallDirection;
        internal CombatWeaponPose Pose { get; private set; }
        internal bool SamplingReaction { get; private set; }
        private CombatAttackStep _attackStep;
        private long _knockbackTick = -1;
        private bool _inForcedMotion;
        private long _lastActionTick = -1, _interruptedAt = -1;
        private (Vector3 Position, Quaternion Rotation, Vector3 Scale)[] _interruptedPose;
        private Vector3 _entryOffset;
        private Quaternion _entryRotation;
        private const int ReactionInput = 11, VariantStart = ReactionInput + 1;
        private static readonly int HitAngle = Animator.StringToHash("HitAngle");
        private static readonly int RecoilState = Animator.StringToHash("Base Layer.Knockback");
        private static readonly int FallState = Animator.StringToHash("Base Layer.DrivenFall");
        private AnimatorControllerPlayable _reactions;
        private readonly MeshFilter _weapon;
        private readonly MeshRenderer _weaponRenderer;
        private readonly Mesh _originalMesh;
        private readonly Material[] _originalMaterials;
        private CombatAnimationProfile.AttackVariant[] _variants;
        private AnimationClipPlayable[] _inputs;
        private int _activeVariant = -1;
        private long _blockTick = -1, _rollTick = -1, _deathTick = -1;
        private Vector3 _rollOffset;
        private int _rollDirection, _deathFacing;
        private float _deathSeconds;
        private long _hitTick = -1, _moveId;
        private int _step;
        private float _distance, _stepLength;

        public CombatUnitAnimation(Animator animator, Transform body, CombatAnimationProfile profile, UnitSnapshot unit, CombatAttackLoadout loadout, GridView grid)
        {
            _animator = animator;
            _body = body;
            _baseRotation = body.localRotation;
            _basePosition = body.localPosition;
            _baseProfile = profile;
            _loadout = loadout;
            _grid = grid;
            int initial = loadout?.Initial ?? -1;
            _weapon = loadout?.Socket;
            // Standalone previews can bind without a simulation definition.
            for (int i = 0; loadout == null && i < (profile.Weapons?.Length ?? 0); i++)
            {
                var binding = profile.Weapons[i];
                if (!binding.Matches(unit.DefinitionId)) continue;
                foreach (var filter in animator.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (filter.name != binding.MeshNode || !filter.TryGetComponent<MeshRenderer>(out _)) continue;
                    _weapon = filter;
                    initial = i;
                    break;
                }
                break;
            }
            if (!_weapon && !string.IsNullOrEmpty(profile.NativeWeaponNode))
                foreach (var filter in animator.GetComponentsInChildren<MeshFilter>(true))
                    if (filter.name == profile.NativeWeaponNode && filter.TryGetComponent<MeshRenderer>(out _))
                    { _weapon = filter; break; }
            if (_weapon)
            {
                _weaponRenderer = _weapon.GetComponent<MeshRenderer>();
                _originalMesh = _weapon.sharedMesh;
                _originalMaterials = _weaponRenderer.sharedMaterials;
            }
            var bones = animator.GetComponentsInChildren<Transform>(true);
            _initialScales = new (Transform, Vector3)[bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                _initialScales[i] = (bones[i], bones[i].localScale);
                if (bones[i].name == "Abdomen") _abdomen = bones[i];
            }
            _originalCulling = animator.cullingMode;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            _idleOffset = unit.UnitId * .381966 % 1;
            _controller = animator.runtimeAnimatorController;
            animator.runtimeAnimatorController = null;
            _graph = PlayableGraph.Create("Combat unit " + unit.UnitId);
            _graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            _output = AnimationPlayableOutput.Create(_graph, "Body", animator);
            Equip(initial);
            _graph.Play();
        }

        // Cache each rig's mixer on first use. Switching techniques does not
        // restart the unit's graph, hit timer, displacement or attack clock.
        private void Equip(int index)
        {
            if (_equipped == index) return;
            Pose?.ResetAttack();
            _equipped = index;
            _activeVariant = -1;
            var binding = index >= 0 ? _baseProfile.Weapons[index] : default;
            _profile = index >= 0 ? binding.Motion : _baseProfile;
            if (_weapon)
            {
                _weapon.sharedMesh = index >= 0 ? binding.Mesh : _originalMesh;
                _weaponRenderer.sharedMaterials = index >= 0 ? binding.Materials : _originalMaterials;
            }
            _variants = _profile.Variants ?? Array.Empty<CombatAnimationProfile.AttackVariant>();
            if (!_banks.TryGetValue(index, out var bank))
            {
                int count = VariantStart + _variants.Length;
                bank = new Bank
                {
                    Mixer = AnimationMixerPlayable.Create(_graph, count),
                    Inputs = new AnimationClipPlayable[count],
                    Step = CombatAttackStep.Create(_animator.transform, _body, _profile),
                    Pose = !_weapon || (index < 0 && string.IsNullOrEmpty(_profile.NativeWeaponNode))
                        ? null : new CombatWeaponPose(_animator, _weapon, _profile)
                };
                var clips = new[] { _profile.Idle, _profile.Attack, _profile.Run, _profile.Hit, _profile.Rise,
                    _profile.Guard, _profile.BlockRecoil, _profile.Roll, _profile.Death, _profile.Knockback, _profile.DrivenFall };
                for (int i = 0; i < count; i++)
                {
                    if (i == ReactionInput) continue;
                    if (_profile.DirectionalReactions && (i == 9 || i == 10)) continue;
                    var clip = i < VariantStart ? clips[i] : _variants[i - VariantStart].Clip;
                    if (!clip) continue;
                    bank.Inputs[i] = AnimationClipPlayable.Create(_graph, clip);
                    _graph.Connect(bank.Inputs[i], 0, bank.Mixer, i);
                }
                if (_profile.DirectionalReactions)
                {
                    bank.Reactions = AnimatorControllerPlayable.Create(_graph, _profile.DirectionalReactions);
                    _graph.Connect(bank.Reactions, 0, bank.Mixer, ReactionInput);
                }
                _banks.Add(index, bank);
            }
            _reactions = bank.Reactions;
            _mixer = bank.Mixer;
            _inputs = bank.Inputs;
            for (int i = 0; i < _inputs.Length; i++) _mixer.SetInputWeight(i, 0);
            _idle = _inputs[0]; _attack = _inputs[1]; _run = _inputs[2]; _hit = _inputs[3];
            _rise = _inputs[4]; _guard = _inputs[5]; _block = _inputs[6]; _roll = _inputs[7];
            _death = _inputs[8]; _knockback = _inputs[9]; _drivenFall = _inputs[10];
            Pose = bank.Pose;
            _attackStep = bank.Step;
            _output.SetSourcePlayable(_mixer);
        }

        public void Hit(long tick) => _hitTick = tick;
        public void Contact(long tick, GridDirection direction, long strength)
        {
            // Knockdown without displacement can have no resultant push vector.
            if (tick == _contactTick && strength <= _contactStrength) return;
            _contactTick = tick;
            _contactStrength = strength;
            _contactDirection = direction;
        }

        public void Impulse(long tick, GridDirection direction)
        {
            _impulseTick = tick;
            _pushDirection = direction;
            Contact(tick, direction, long.MaxValue);
        }

        // Grid directions describe the force, counterclockwise from east. The
        // trees use its source, clockwise from the victim's forward direction.
        private int SampleDirection(int facing, GridDirection force, bool fall, float phase)
        {
            if (!_reactions.IsValid())
            {
                if (fall) _drivenFall.SetTime(phase * _profile.DrivenFall.length);
                else _knockback.SetTime(phase * _profile.Knockback.length);
                return fall ? 10 : 9;
            }
            _reactions.SetFloat(HitAngle, Mathf.DeltaAngle(0, (facing - (int)force - 6) * 30));
            _reactions.Play(fall ? FallState : RecoilState, 0, Mathf.Clamp01(phase));
            return ReactionInput;
        }

        // An interrupted lunge may be well outside the idle pose. Save the
        // outgoing pose once, before the playable and its visual travel reset.
        private void CaptureInterruption(long tick)
        {
            _interruptedAt = tick;
            _entryOffset = _body.localPosition;
            _entryRotation = _body.localRotation;
            _interruptedPose ??= new (Vector3, Quaternion, Vector3)[_initialScales.Length];
            for (int i = 0; i < _initialScales.Length; i++)
            {
                var bone = _initialScales[i].Bone;
                _interruptedPose[i] = (bone.localPosition, bone.localRotation, bone.localScale);
            }
        }

        private void BlendInterruption(float weight)
        {
            _body.localPosition = Vector3.Lerp(_entryOffset, _basePosition, weight);
            _body.localRotation = Quaternion.Slerp(_entryRotation, _body.localRotation, weight);
            for (int i = 0; i < _initialScales.Length; i++)
            {
                var bone = _initialScales[i].Bone;
                var from = _interruptedPose[i];
                bone.localPosition = Vector3.Lerp(from.Position, bone.localPosition, weight);
                bone.localRotation = Quaternion.Slerp(from.Rotation, bone.localRotation, weight);
                bone.localScale = Vector3.Lerp(from.Scale, bone.localScale, weight);
            }
        }

        private void Lean(GridDirection direction, int facing, float degrees, bool brace = false)
        {
            if (!_abdomen || degrees == 0) return;
            var force = _body.parent.rotation * Quaternion.Euler(0, (facing - (int)direction) * 30, 0) * Vector3.right;
            var lean = Quaternion.AngleAxis(degrees, Vector3.Cross(_body.parent.up, force));
            if (brace && Pose != null) Pose.BraceFall(_abdomen, lean);
            else _abdomen.rotation = lean * _abdomen.rotation;
        }

        private void SettleDiagonalFall(int facing, GridDirection force, float frame)
        {
            if ((facing - (int)force) % 3 == 0) return;
            // Between two orthogonal falls the blended spine is too upright.
            // Transfer the weight through the abdomen, leaving the root fixed.
            Lean(force, facing, 16 * Fade(frame - 3, 11) * Fade(37 - frame, 12), brace: true);
        }

        public void Knockback(long tick, GridDirection direction)
        {
            _pushDirection = direction;
            if (!_inForcedMotion && _profile.Knockback) _knockbackTick = tick;
        }
        public void Block(long tick) => _blockTick = tick;
        public void CancelRoll()
        {
            _rollTick = -1;
            _body.localPosition = _basePosition;
        }

        public void Roll(long tick, GridPoint from, GridPoint to, Vector3 worldOffset)
        {
            if (!_profile.Roll || from == to) return;
            _rollTick = tick;
            _rollDirection = (int)GridView.DirectionTo(from, to);
            // Dodge is committed atomically. Offset only the model, never the destination anchor.
            _rollOffset = _body.parent.InverseTransformVector(worldOffset);
        }

        public void Die(long tick, int facing)
        {
            if (!_profile.Death || _deathTick >= 0) return;
            _deathTick = tick;
            _deathFacing = facing;
            Pose?.ResetAttack();
            CancelRoll();
        }

        public void SampleDeath(long tick, float extraSeconds = 0)
        {
            if (_deathTick < 0) { _body.gameObject.SetActive(false); return; }
            _deathSeconds = Mathf.Max(_deathSeconds, (tick - _deathTick) / (float)UnityBattleDriver.TicksPerSecond) + extraSeconds;
            if (_deathSeconds >= _profile.Death.length)
            {
                if (_body.gameObject.activeSelf) _body.gameObject.SetActive(false);
                return;
            }
            _death.SetTime(_deathSeconds);
            float weight = Fade(_deathSeconds * UnityBattleDriver.TicksPerSecond, _profile.BlendTicks);
            _body.localRotation = Quaternion.Slerp(_body.localRotation, _baseRotation, weight);
            float frame = Mathf.Min(23, _deathSeconds * UnityBattleDriver.TicksPerSecond);
            int input = _contactTick == _deathTick && _reactions.IsValid()
                ? SampleDirection(_deathFacing, _contactDirection, true, frame / 40f)
                : 8;
            for (int i = 1; i < _mixer.GetInputCount(); i++) _mixer.SetInputWeight(i, 0);
            _mixer.SetInputWeight(0, 1 - weight);
            _mixer.SetInputWeight(input, weight);
            _graph.Evaluate(0);
            if (input == ReactionInput && weight >= 1) SettleDiagonalFall(_deathFacing, _contactDirection, frame);
        }

        private bool SampleKnockdown(long tick, UnitSnapshot unit, long slideEnd, bool hasPlan, float fraction)
        {
            if (!_profile.Rise || !_profile.Death) return false;
            bool down = unit.StateValue == UnitState.KnockedDown;
            if (down)
            {
                if (_downStart != unit.StateStartTick)
                {
                    _downStart = unit.StateStartTick;
                    _riseAt = _downStart;
                    _fallDirection = unit.ForcedMotion?.Direction ?? (_contactTick == _downStart ? _contactDirection : (GridDirection?)null);
                    _travelTick = _settleTick = -1;
                    if (_profile.DrivenFall && (unit.ForcedMotion != null || _impulseTick == _downStart || slideEnd > tick))
                    {
                        // Launch and land within the first step, even if the
                        // displacement is blocked. Keep the legacy event fallback.
                        _settleTick = Math.Max(_downStart + 2, unit.ForcedMotion?.NextStepTick ?? _downStart + 7);
                        _travelTick = unit.ForcedMotion == null ? _downStart + 1
                            : _downStart + (_settleTick - _downStart) * 2 / 3;
                    }
                }
                long duration = unit.StateEndTick - _downStart;
                long normalRise = Math.Max(1, Math.Min(30, duration / 2));
                _riseAt = Math.Max(_riseAt, unit.StateEndTick - normalRise);
                _controlEnd = _finishRise = unit.StateEndTick;
            }
            else if (_downStart < 0 || unit.StateValue != UnitState.Idle || hasPlan || _rollTick >= 0
                     || _hitTick >= _controlEnd || _impulseTick >= _controlEnd || tick >= _finishRise)
            {
                _downStart = -1;
                return false;
            }

            // Only the first step drives the fall. Additional steps can extend
            // the grounded hold, never restart the impact or repeat the bounce.
            if (_travelTick >= 0)
            {
                if (slideEnd > _travelTick && tick <= _travelTick)
                    _settleTick = slideEnd;
                _riseAt = Math.Max(_riseAt, _settleTick);
            }
            if (unit.ForcedMotion != null) _riseAt = Math.Max(_riseAt, tick + 1);
            _riseAt = Math.Max(_riseAt, slideEnd);
            _finishRise = Math.Max(_finishRise, _riseAt + 11);
            _knockbackTick = -1;
            _inForcedMotion = false;
            Pose?.ResetAttack();
            float elapsed = tick - _downStart + fraction;
            float remaining = _finishRise - tick - fraction;
            float fallTicks = Mathf.Clamp((_controlEnd - _downStart) * .4f, 1, 24);
            bool rising = tick >= _riseAt;
            int input;
            float frame = 0;
            if (_travelTick >= 0 || (_fallDirection.HasValue && _reactions.IsValid()))
            {
                frame = rising ? 23 + 17f * (tick - _riseAt + fraction) / (_finishRise - _riseAt)
                    : _travelTick < 0 ? 23f * Mathf.Clamp01(elapsed / fallTicks)
                    : tick < _travelTick ? 14f * elapsed / (_travelTick - _downStart)
                    : 14 + 9f * Mathf.Clamp01((tick - _travelTick + fraction) / (_settleTick - _travelTick));
                input = SampleDirection(unit.Facing, _fallDirection ?? _pushDirection, true, frame / 40f);
            }
            else if (rising)
            {
                _rise.SetTime((tick - _riseAt + fraction) * _profile.Rise.length / (_finishRise - _riseAt));
                input = 4;
            }
            else
            {
                _death.SetTime(Mathf.Clamp01(elapsed / fallTicks) * _profile.Death.length);
                input = 8;
            }
            float weight = Fade(Math.Min(elapsed, remaining), _profile.BlendTicks);
            _body.localRotation = _baseRotation;
            bool interrupted = _interruptedAt == _downStart && elapsed < _profile.BlendTicks;
            float clipWeight = interrupted ? 1 : weight;
            SampleIdleTime(tick + (double)fraction);
            for (int i = 1; i < _mixer.GetInputCount(); i++) _mixer.SetInputWeight(i, 0);
            _mixer.SetInputWeight(0, 1 - clipWeight);
            _mixer.SetInputWeight(input, clipWeight);
            _graph.Evaluate(0);
            if (input == ReactionInput && clipWeight >= 1)
                SettleDiagonalFall(unit.Facing, _fallDirection ?? _pushDirection, frame);
            if (interrupted) BlendInterruption(weight);
            return true;
        }

        private void SampleIdleTime(double tick) =>
            _idle.SetTime((tick / (double)UnityBattleDriver.TicksPerSecond + _idleOffset * _profile.Idle.length) % _profile.Idle.length);

        private bool SampleKnockback(long tick, UnitSnapshot unit, bool busy, int slideTicks, float fraction,
            out float weight, out int input)
        {
            weight = 0;
            input = 9;
            if (!_profile.Knockback) return false;
            bool moving = unit.ForcedMotion != null;
            if (moving && _knockbackTick < 0) Knockback(tick, unit.ForcedMotion.Direction);
            if (_knockbackTick < 0) return false;
            // Hold the off-balance pose through consecutive grid steps. Only recover after the last one.
            int clipTicks = Mathf.Max(1, Mathf.RoundToInt(_profile.Knockback.length * UnityBattleDriver.TicksPerSecond));
            int hold = Mathf.RoundToInt(clipTicks * 11f / 27);
            int brake = hold + slideTicks;
            // Stretch the plant to cover the slide without borrowing those
            // frames from the recovery, which would accelerate the return.
            int duration = brake + Mathf.Max(1, clipTicks - Mathf.RoundToInt(clipTicks * 16f / 27));
            if (moving || _inForcedMotion)
                _knockbackTick = Math.Max(_knockbackTick, tick - hold);
            _inForcedMotion = moving;
            long age = tick - _knockbackTick;
            if (!moving && (age >= duration || busy))
                _knockbackTick = -1;
            if (_knockbackTick < 0 || age < 0 || busy) return false;
            float elapsed = Mathf.Min(age + fraction, moving ? hold : duration);
            Pose?.ResetAttack();
            // Frame 11 braces; 16 is the deepest plant. Spend the actual
            // displacement interval bracing, then let the front foot recover.
            float phase = elapsed / clipTicks;
            if (elapsed > hold)
            {
                phase = elapsed <= brake
                    ? Mathf.Lerp(hold / (float)clipTicks, 16f / 27, Mathf.InverseLerp(hold, brake, elapsed))
                    : Mathf.Lerp(16f / 27, 1, Mathf.InverseLerp(brake, duration, elapsed));
            }
            input = SampleDirection(unit.Facing, _pushDirection, false, phase);
            SampleIdleTime(tick + (double)fraction);
            weight = Fade(Math.Min(elapsed, duration - elapsed), _profile.BlendTicks);
            _body.localRotation = _baseRotation;
            for (int i = 1; i < _mixer.GetInputCount(); i++) _mixer.SetInputWeight(i, 0);
            _mixer.SetInputWeight(0, 1 - weight);
            _mixer.SetInputWeight(input, weight);
            _graph.Evaluate(0);
            return true;
        }

        public void Sample(long tick, UnitSnapshot unit, ActionPlanSnapshot plan = null,
            MovementSegmentSnapshot step = null, float length = 0, float fraction = 0, long slideEnd = -1, int slideTicks = 8)
        {
            if (!_animator.isActiveAndEnabled || !_graph.IsValid()) return;
            if (unit.StateValue == UnitState.KnockedDown && tick == unit.StateStartTick
                && _lastActionTick >= 0 && _lastActionTick == tick - 1 && _interruptedAt != tick)
                CaptureInterruption(tick);
            if (plan != null || _rollTick >= 0 || unit.StateValue is UnitState.Guarding or UnitState.Blocking)
                _lastActionTick = tick;
            if (_rollTick < 0) _body.localPosition = _basePosition;
            float attack = 0, run = 0, hit = 0, guard = 0, roll = 0, block = 0;
            if (_activeVariant >= 0) _mixer.SetInputWeight(VariantStart + _activeVariant, 0);
            _activeVariant = -1;
            int facing = unit.Facing;
            int direction = facing;
            if (_rollTick >= 0 && (plan != null || tick - _rollTick >= _profile.RollTicks
                || unit.StateValue is UnitState.Staggered or UnitState.KnockedDown or UnitState.Guarding or UnitState.Blocking))
                CancelRoll();
            SamplingReaction = SampleKnockdown(tick, unit, slideEnd, plan != null, fraction);
            if (SamplingReaction) return;
            float depth = float.PositiveInfinity;
            bool striking = plan != null && step == null;
            if (striking && _loadout != null && !string.IsNullOrEmpty(plan.ActionSpecId)
                && _loadout.TryResolve(plan.ActionSpecId, plan.Facing, _grid, out var weaponIndex, out depth)) Equip(weaponIndex);
            // Both layers sample the same reaction clock. On the last recovery
            // tick the full body is already in the moving brace, not idle.
            bool canLayer = striking && _reactions.IsValid() && _attackStep != null && _profile.FullBodyAttack;
            bool busy = !canLayer && (plan != null || _rollTick >= 0 || unit.StateValue != UnitState.Idle);
            bool pushing = SampleKnockback(tick, unit, busy, slideTicks, fraction, out float push, out int pushInput);
            // AdvanceVisual must sample the same recoil phase on both sides
            // of the handoff. Attack timing itself stays on simulation ticks.
            SamplingReaction = pushing;
            if (pushing && !canLayer)
            {
                Pose?.AlignSupportHand();
                return;
            }
            float fullBrace = 0, upperBody = 0;
            if (pushing)
            {
                _attackStep.CaptureBrace();
                float edge = Mathf.Min(tick - plan.StartTick, plan.EndTick - tick - 1);
                float awayFromContact = Fade(Math.Abs(tick - plan.ImpactTick), 6);
                fullBrace = push * (1 - Fade(edge, 11)) * awayFromContact;
                upperBody = (push - fullBrace) * awayFromContact;
            }
            if (step != null)
            {
                if (_moveId != step.ActionPlanId) _distance = 0;
                else if (_step != step.StepIndex) _distance += _stepLength;
                _moveId = step.ActionPlanId;
                _step = step.StepIndex;
                _stepLength = length;
                float progress = Mathf.Clamp01((tick - step.StartTick + fraction) / Math.Max(1, step.EndTick - step.StartTick));
                float stride = _profile.Stride * Mathf.Max(.001f, _animator.transform.lossyScale.x);
                _run.SetTime(((_distance + progress * length) / stride % 1) * _profile.Run.length);
                direction = (int)GridView.DirectionTo(new GridPoint(step.FromX, step.FromY), new GridPoint(step.ToX, step.ToY));
                long finish = plan.StartTick + plan.MoveDurationTicks;
                run = Fade(Math.Min(tick - plan.StartTick + fraction, finish - tick - fraction),
                    Math.Min(_profile.BlendTicks, plan.MoveDurationTicks * .5f));
            }
            else if (plan != null)
            {
                // Both halves meet at the sampled contact pose, including after speed changes or deferral.
                long windup = plan.ImpactTick - plan.StartTick;
                long recovery = plan.EndTick - plan.ImpactTick;
                var motion = new CombatAnimationProfile.AttackVariant
                    { Clip = _profile.Attack, Release = _profile.Release, Contact = _profile.Contact };
                for (int i = 0; i < _variants.Length; i++)
                {
                    if (!_variants[i].Matches(plan.ActionSpecId)) continue;
                    motion = _variants[i];
                    _activeVariant = i;
                    break;
                }
                float phase = tick <= plan.ImpactTick
                    ? CombatAnimationProfile.WindupPhase(tick - plan.StartTick, windup, motion)
                    : Mathf.Lerp(motion.Contact, 1, (tick - plan.ImpactTick) / (float)Math.Max(1, recovery));
                var playable = _activeVariant >= 0 ? _inputs[VariantStart + _activeVariant] : _attack;
                playable.SetTime(phase * motion.Clip.length);
                attack = tick <= plan.ImpactTick
                    ? Fade(tick - plan.StartTick, Math.Min(_profile.BlendTicks, windup))
                    : Fade(plan.EndTick - tick, Math.Min(_profile.BlendTicks, recovery));
                attack = Mathf.Min(attack, 1 - fullBrace);
                direction = plan.Facing;
            }
            else if (_rollTick >= 0)
            {
                long elapsed = tick - _rollTick;
                float phase = elapsed / (float)_profile.RollTicks;
                _roll.SetTime(phase * _profile.Roll.length);
                roll = Fade(Math.Min(elapsed, _profile.RollTicks - elapsed), _profile.BlendTicks);
                direction = _rollDirection;
                _body.localPosition = _basePosition + _rollOffset * (1 - Mathf.SmoothStep(0, 1, phase));
            }
            else if (_profile.Guard && unit.StateValue is UnitState.Guarding or UnitState.Blocking)
            {
                long elapsed = tick - unit.StateStartTick;
                _guard.SetTime(elapsed / (double)UnityBattleDriver.TicksPerSecond % _profile.Guard.length);
                guard = Fade(Math.Min(elapsed + 1, unit.StateEndTick - tick), _profile.BlendTicks);
            }

            long sinceHit = tick - _hitTick;
            if (_hitTick >= 0 && sinceHit >= 0 && sinceHit < _profile.HitTicks
                && !(pushing && _hitTick == _impulseTick))
            {
                _hit.SetTime(sinceHit * _profile.Hit.length / _profile.HitTicks);
                hit = Fade(sinceHit, 2) * Fade(_profile.HitTicks - sinceHit, _profile.BlendTicks);
                // A hit that did not interrupt the plan must not mask the attacker's own contact.
                if (attack > 0) hit *= .35f * Fade(Math.Abs(tick - plan.ImpactTick), 4);
                else if (run > 0 || roll > 0) hit *= .4f;
            }
            long sinceBlock = tick - _blockTick;
            if (_profile.BlockRecoil && _blockTick >= 0 && sinceBlock >= 0 && sinceBlock < _profile.HitTicks
                && _blockTick > _hitTick && plan == null && _rollTick < 0)
            {
                _block.SetTime(sinceBlock * _profile.BlockRecoil.length / _profile.HitTicks);
                block = .75f * Fade(sinceBlock + 1, 3) * Fade(_profile.HitTicks - sinceBlock, _profile.BlendTicks);
            }
            SampleIdleTime(tick);
            _body.localRotation = Quaternion.Euler(0, Mathf.DeltaAngle(0, (facing - direction) * 30) * (attack + run + roll), 0) * _baseRotation;
            float main = (1 - hit) * (1 - block);
            _mixer.SetInputWeight(0, Mathf.Max(0, 1 - attack - run - guard - roll - fullBrace) * main);
            _mixer.SetInputWeight(1, _activeVariant >= 0 ? 0 : attack * main);
            if (_activeVariant >= 0) _mixer.SetInputWeight(VariantStart + _activeVariant, attack * main);
            _mixer.SetInputWeight(2, run * main);
            _mixer.SetInputWeight(3, hit);
            _mixer.SetInputWeight(4, 0);
            _mixer.SetInputWeight(5, guard * main);
            _mixer.SetInputWeight(6, block * (1 - hit));
            _mixer.SetInputWeight(7, roll * main);
            _mixer.SetInputWeight(8, 0);
            _mixer.SetInputWeight(9, 0);
            _mixer.SetInputWeight(10, 0);
            _mixer.SetInputWeight(ReactionInput, 0);
            if (pushing) _mixer.SetInputWeight(pushInput, fullBrace * main);
            _graph.Evaluate(0);
            if (plan != null && step == null)
            {
                Pose?.Apply(plan, tick, attack * main);
                _attackStep?.Apply(plan, tick, attack * main, Pose, depth);
            }
            else Pose?.ResetAttack();
            if (pushing)
            {
                var force = _body.parent.rotation * Quaternion.Euler(0, (facing - (int)_pushDirection) * 30, 0) * Vector3.right;
                float feet = (push - fullBrace) * Mathf.Lerp(.16f, .62f, Fade(Math.Abs(tick - plan.ImpactTick), 9));
                _attackStep.ApplyBrace(feet, force * (.11f * upperBody));
                if (upperBody > 0)
                    Pose?.BraceStrike(_abdomen, Quaternion.AngleAxis(13 * upperBody,
                        Vector3.Cross(_body.parent.up, force)));
                if (fullBrace > 0) Pose?.AlignSupportHand();
            }
            else if (_impulseTick >= 0 && tick >= _impulseTick && tick - _impulseTick < 15)
            {
                float age = tick - _impulseTick;
                float preserveContact = attack > 0 ? Fade(Math.Abs(tick - plan.ImpactTick), 5) : 1;
                Lean(_pushDirection, unit.Facing, 14 * Fade(age, 4) * Fade(15 - age, 10) * preserveContact);
            }
        }

        private static float Fade(float elapsed, float duration) => Mathf.SmoothStep(0, 1, elapsed / Mathf.Max(1, duration));

        public void Dispose()
        {
            if (_graph.IsValid()) _graph.Destroy();
            foreach (var (bone, scale) in _initialScales)
                if (bone) bone.localScale = scale;
            if (_weapon)
            {
                Pose?.ResetAttack();
                _weapon.sharedMesh = _originalMesh;
            }
            if (_weaponRenderer) _weaponRenderer.sharedMaterials = _originalMaterials;
            if (_body) { _body.localRotation = _baseRotation; _body.localPosition = _basePosition; }
            if (_animator)
            {
                _animator.cullingMode = _originalCulling;
                _animator.runtimeAnimatorController = _controller;
            }
        }
    }
}
