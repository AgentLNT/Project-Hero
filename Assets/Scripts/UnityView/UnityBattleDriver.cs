using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ProjectHero.Logic;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.AI;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Simulation;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Replay;
using ProjectHero.Logic.Snapshots;
using Unity.Profiling;
using UnityEngine;

namespace ProjectHero.Core.Compatibility.Runtime
{
    /// <summary>
    /// 最小 New 被调用适配器（任务 03B「必须产出」5）。
    ///
    /// <list type="bullet">
    /// <item>由 Bootstrap 显式调用，<strong>自身没有 <c>Update()</c></strong>、
    /// 没有协程、没有定时器（反射断言）。</item>
    /// <item>用 Bootstrap 传入的 <c>Time.unscaledDeltaTime</c> 累积固定 Tick
    /// （<see cref="TicksPerSecond"/> = 60，与旧 <c>BattleTimeline.TicksPerSecond</c> 同量纲），
    /// 再调用任务 03 唯一的 <c>BattleSimulation.Step(long, FrozenCommandBatch)</c>。</item>
    /// <item>用任务 02B 的真实定义、Encounter 与 <c>BattleRuntimeInputs</c> 新建模拟；
    /// 本任务不绑定正式 View / UI / 完整反馈。</item>
    /// <item>时间来源与 <c>Time.timeScale</c> <strong>无关</strong>（视觉时间缩放隔离用例）。</item>
    /// </list>
    /// </summary>
    public sealed class UnityBattleDriver : IBattleFrameAdapter
    {
        /// <summary>与旧时间线同量纲的固定 Tick 率（主方案：60 Ticks/s）。</summary>
        public const int TicksPerSecond = 60;

        /// <summary>单帧最多推进的固定 Tick 数（防止一帧卡顿导致无限推进）。</summary>
        public const int MaxTicksPerFrame = 8;

        private static readonly ProfilerMarker AdvanceFrameMarker = new ProfilerMarker("ProjectHero.Battle.Frame");
        private static readonly ProfilerMarker StepMarker = new ProfilerMarker("ProjectHero.Battle.Step");
        private readonly List<string> _recentEventNames = new List<string>();

        private BattleRuntimeContext _context;
        private BattleSimulationSeed _seed;
        private BattleSimulation _simulation;
        private double _accumulator;
        private bool _initialized;
        private bool _stopped;
        private int _advanceCallCount;
        private int _stopCallCount;
        private int _ticksAdvanced;
        private StepStatus? _lastStatus;
        private IBattleViewConsumer _view;
        private ReplayRecorder _recorder;
        private bool _paused;
        private BattleReplay _releasedReplay;
        private string _replayRecordingError;
        private Input.RuntimeViewLogicPort _hudPort;
        private readonly List<Input.RuntimeViewLogicPort> _playerPorts = new List<Input.RuntimeViewLogicPort>();
        private ControllerId[] _forecastControllers = Array.Empty<ControllerId>();
        private Task<StepResult> _backgroundStep;
        private LogicSnapshot _heldSnapshot;
        private bool _backgroundFailed;
        private bool _stopAfterBackgroundStep;
        private string _deferredStopReason;

        public ProjectHero.UnityView.BattleClockController Clock { get; } = new ProjectHero.UnityView.BattleClockController();
        public void EnableHudClock(ControllerId controller)
        {
            if (_hudPort != null) _playerPorts.Remove(_hudPort);
            _hudPort = CreatePlayerPort(controller);
            Clock.Observe(_hudPort.DecisionSnapshot, _hudPort.CurrentWindow, _hudPort.HudPreviews, null);
        }

        public LogicSnapshot CurrentSnapshot => _heldSnapshot ?? _simulation?.CurrentSnapshot;
        internal BattleSimulationSeed PresentationSeed => _seed;
        public bool IsAwaitingAiDecision => _backgroundStep != null;
        public ReplayHeader ReplayHeader => _recorder?.Header ?? _releasedReplay?.Header;
        public string ReplayRecordingError => _replayRecordingError;
        public BattleReplay RecordedReplay => _replayRecordingError == null && !IsAwaitingAiDecision
            ? _recorder?.BuildReplay() ?? _releasedReplay : null;

        public void ReleaseSimulation()
        {
            (_view as IBattleViewLifetimeConsumer)?.ReleaseVisuals();
            _releasedReplay = RecordedReplay;
            _recorder = null;
            ReleaseSimulationOwnership();
        }

        public Input.ViewInputPorts CreatePlayerInputPorts(ControllerId controller)
        {
            if (_simulation == null) throw new LogicDefinitionException("VIEW_SIMULATION_NOT_CREATED", AdapterName);
            var port = CreatePlayerPort(controller);
            return new Input.ViewInputPorts(port, new Input.ViewCommandFactory(port));
        }

        private Input.RuntimeViewLogicPort CreatePlayerPort(ControllerId controller)
        {
            if (IsAwaitingAiDecision || _backgroundFailed)
                throw new LogicDefinitionException("VIEW_AI_THINKING", AdapterName);
            var port = new Input.RuntimeViewLogicPort(_simulation, controller, () => _paused || Clock.IsPaused || _stopped);
            _playerPorts.Add(port);
            return port;
        }

        // Binding is explicit and can only happen before initialization. Shadow has no such capability.
        public void BindView(IBattleViewConsumer view)
        {
            if (_simulation != null) throw new LogicDefinitionException("VIEW_BINDING_AFTER_BATTLE_START", AdapterName);
            _view = view;
        }

        public void SetPaused(bool paused)
        {
            if (_paused != paused) _accumulator = 0;
            _paused = paused; Clock.SetSystemPaused(paused);
        }
        public void ResumeTactically() { _accumulator = 0; Clock.ResumeTactically(); }

        public string AdapterName => "UnityBattleDriver";

        public string CallbackSite => "UnityBattleDriver.AdvanceFrame";

        /// <summary>恒为 false：本适配器不拥有任何自主 Update。</summary>
        public bool OwnsAutonomousUpdate => false;

        /// <summary>恒为 null：New Driver 不门控任何场景组件。</summary>
        public MonoBehaviour GateTarget => null;

        public bool IsInitialized => _initialized;

        public bool IsStopped => _stopped;

        public int AdvanceCallCount => _advanceCallCount;

        public int StopCallCount => _stopCallCount;

        /// <summary>累积出的固定 Tick 数（= <c>Step</c> 成功调用次数）。</summary>
        public int TicksAdvanced => _ticksAdvanced;

        /// <summary>最近一次 <c>Step</c> 的状态码。</summary>
        public StepStatus? LastStatus => _lastStatus;

        /// <summary>最近一次 Tick 的事件名称（诊断用，不含表现策略）。</summary>
        public IReadOnlyList<string> RecentEventNames => _recentEventNames;

        public bool SimulationCreated => _simulation != null;

        public string InputSummary => _seed != null ? _seed.InputSummary : string.Empty;

        public string BattleDefinitionHash => _seed != null ? _seed.BattleDefinitionHash : string.Empty;

        public void Initialize(BattleRuntimeContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _initialized = true;
            _stopped = false;
            _accumulator = 0f;
        }

        /// <summary>
        /// 用纯数据来源创建新模拟。由 Bootstrap 在 New 模式启动时调用一次；
        /// 重复调用是显式错误（每场战斗只能初始化一次）。
        /// </summary>
        public void CreateSimulation(IBattleSimulationSource source)
        {
            if (_simulation != null)
                throw new LogicDefinitionException("NEW_DRIVER_ALREADY_CREATED", AdapterName);
            if (source == null)
                throw new LogicDefinitionException("NEW_DRIVER_SOURCE_MISSING", AdapterName);

            string error = source.LastConfigurationError;
            if (!string.IsNullOrEmpty(error))
                throw new LogicDefinitionException("NEW_DRIVER_SOURCE_INVALID", error);

            _seed = source.BuildSeed();
            string seedError = _seed != null ? _seed.Validate() : "NEW_DRIVER_SEED_MISSING";
            if (seedError != null)
                throw new LogicDefinitionException(seedError, source.SourceName);

            var assemblySource = source as INewBattleAssemblySource;
            var encounter = _seed.Definition.FindEncounter(_seed.EncounterId);
            _simulation = assemblySource == null
                ? (encounter.TurnSubmission != null
                    ? ProductionBattleComposition.Create(_seed.Definition, _seed.EncounterId, _seed.RuntimeInputs)
                    : BattleSimulation.Create(_seed.Definition, _seed.EncounterId, _seed.RuntimeInputs))
                : BattleSimulation.Create(_seed.Definition, _seed.EncounterId, _seed.RuntimeInputs, assemblySource.BuildNewAssembly(_seed));
            // Only the built-in managed composition is transferred to a worker. A custom source
            // can supply observers and phase adapters that are bound to the Unity thread.
            _forecastControllers = assemblySource == null && encounter.TurnSubmission != null
                ? encounter.Controllers.Where(c => c.SourceKind == CommandSourceKind.Ai && c.AiPolicy != AiPolicyKind.Legacy)
                    .Select(c => c.ControllerId).ToArray()
                : Array.Empty<ControllerId>();
            assemblySource?.AttachNewSimulation(_simulation);
            _recorder = new ReplayRecorder(_simulation);
            try
            {
                _view?.Bind(BattleInitializer.BuildInitialState(_seed.Definition, _seed.EncounterId, _seed.RuntimeInputs),
                    _simulation.CurrentSnapshot);
            }
            catch
            {
                (_view as IBattleViewLifetimeConsumer)?.ReleaseVisuals();
                _simulation.Dispose(); _simulation = null; _recorder = null;
                throw;
            }
        }

        public void AdvanceFrame(BattleFrameDelta delta) => AdvanceFrame(delta, allowBackground: false);

        internal void AdvanceRuntimeFrame(BattleFrameDelta delta) => AdvanceFrame(delta, allowBackground: true);

        private void AdvanceFrame(BattleFrameDelta delta, bool allowBackground)
        {
            if (!_initialized || (_stopped && !IsAwaitingAiDecision) || _simulation == null) return;
            using var frameSample = AdvanceFrameMarker.Auto();

            _advanceCallCount++;
            _context?.Observer?.OnDriverFrame(delta.DeltaTime);

            // New 段的时间来源固定为 Bootstrap 采样的 unscaledDeltaTime；
            // 这里再显式校验一次，防止适配器被喂入受 timeScale 缩放的时间。
            if (!delta.TimeScaleIsolated)
                throw new LogicDefinitionException("NEW_DRIVER_REQUIRES_UNSCALED_DELTA_TIME", delta.ToString());

            int advancedThisFrame = 0;
            if (IsAwaitingAiDecision)
            {
                // The running task owns the simulation. Keep rendering the last published Tick
                // without turning time spent thinking into a burst of catch-up Ticks.
                if (!_backgroundStep.IsCompleted || !PublishBackgroundStep()) return;
                advancedThisFrame = 1;
            }

            if (_stopped || _paused || delta.IsPaused || Clock.IsPaused) { _accumulator = 0; return; }
            if (float.IsNaN(delta.DeltaTime) || float.IsInfinity(delta.DeltaTime) || delta.DeltaTime < 0)
                throw new LogicDefinitionException("NEW_DRIVER_FRAME_TIME_INVALID", delta.ToString());

            _accumulator += delta.DeltaTime;
            const double secondsPerTick = 1d / TicksPerSecond;

            while (_accumulator + 1e-9 >= secondsPerTick && advancedThisFrame < MaxTicksPerFrame)
            {
                _accumulator = Math.Max(0, _accumulator - secondsPerTick);
                advancedThisFrame++;

                long tick = _simulation.Tick + 1;
                _recorder.CaptureBeforeStep();
                var batch = _simulation.CommandIngress.FreezeTick(tick);
                _context?.Observer?.OnFrozenBatch(batch);
                if (allowBackground && MightEvaluateAiForecast(tick, batch))
                {
                    foreach (var port in _playerPorts) port.HoldCommittedProjection();
                    _heldSnapshot = _simulation.CurrentSnapshot;
                    var simulation = _simulation;
                    _backgroundStep = Task.Run(() => RunStep(simulation, tick, batch));
                    return;
                }
                if (!PublishStep(RunStep(_simulation, tick, batch))) break;
            }

            // Retain all accumulated time. Limiting work per frame must not discard elapsed ticks.
        }

        private bool MightEvaluateAiForecast(long tick, FrozenCommandBatch batch)
        {
            if (_forecastControllers.Length == 0) return false;
            // Production opens on a player unit when the scene binds a player HUD.
            if (tick == 0 && _hudPort != null && batch.Count == 0) return false;
            var window = _simulation.CurrentTurnWindow;
            if (tick % AiTacticalPolicy.OrdinaryThinkInterval == 0 && (window == null || IsForecastUnit(window.OwnerUnitId)))
                return true;

            // A new command or a plan starting this Tick can publish a reaction before decision delivery.
            if (batch.Count != 0) return true;
            var snapshot = _simulation.CurrentSnapshot;
            return snapshot.ReactionOpportunities.Any(r => r.OpenOptionCount > 0 && IsForecastUnit(new UnitId(r.DefenderUnitId)))
                || snapshot.Plans.Any(plan => plan.State <= (int)ActionPlanState.Locked && plan.StartTick <= tick
                    && _seed.Definition.FindAction(new ActionSpecId(plan.ActionSpecId))?.Type == ActionType.Attack);
        }

        private bool IsForecastUnit(UnitId unit) => _forecastControllers.Any(id => _simulation.CommandAuthority.CanControl(id, unit));

        private static StepResult RunStep(BattleSimulation simulation, long tick, FrozenCommandBatch batch)
        {
            using var stepSample = StepMarker.Auto();
            return simulation.Step(tick, batch);
        }

        private bool PublishBackgroundStep()
        {
            StepResult result;
            try { result = _backgroundStep.GetAwaiter().GetResult(); }
            catch
            {
                _backgroundFailed = true;
                _replayRecordingError = "REPLAY_BACKGROUND_STEP_FAILED";
                _stopped = true;
                Clock.End();
                throw;
            }
            finally { _backgroundStep = null; }

            foreach (var port in _playerPorts) port.ReleaseCommittedProjection();
            _heldSnapshot = null;
            bool canAdvance = PublishStep(result);
            if (_stopAfterBackgroundStep)
            {
                _stopAfterBackgroundStep = false;
                FinishStop(_deferredStopReason);
                return false;
            }
            return canAdvance;
        }

        private bool PublishStep(StepResult result)
        {
            _lastStatus = result.Status;
            if (result.Status != StepStatus.AlreadyEnded)
            {
                _ticksAdvanced++;
                _recorder.RecordCommittedStep(result);
                _context?.Observer?.OnCommittedStep(_simulation, result.Snapshot.Tick, result);
                CaptureEventNames(result);
                _view?.Consume(result.Events, result.Snapshot);
                if (_hudPort != null) Clock.Observe(_hudPort.DecisionSnapshot, _hudPort.CurrentWindow, _hudPort.HudPreviews, result.Events);
                _context?.Observer?.OnSimulationStep(result.Status);
            }
            if (result.Status == StepStatus.BattleEnded) Clock.End();
            if (result.Status != StepStatus.Advanced) _stopped = true;
            if (!_stopped && !Clock.IsPaused && !_paused) return true;
            _accumulator = 0;
            return false;
        }

        private void CaptureEventNames(StepResult result)
        {
            _recentEventNames.Clear();
            if (result == null || result.Events == null) return;

            var events = result.Events.EventsInSequenceOrder;
            for (int i = 0; i < events.Count; i++)
            {
                LogicEvent logicEvent = events[i];
                if (logicEvent == null) continue;
                if (_recentEventNames.Count >= 16) break;
                _recentEventNames.Add(logicEvent.GetType().Name + "#" + logicEvent.Sequence);
            }
        }

        public void StopBattle(string reason)
        {
            if (_stopCallCount > 0) return;
            _stopCallCount++;
            _stopped = true;
            if (IsAwaitingAiDecision)
            {
                _replayRecordingError = "REPLAY_EXTERNAL_LIFECYCLE_STOP_UNRECORDED";
                _stopAfterBackgroundStep = true;
                _deferredStopReason = reason;
                Clock.End();
                return;
            }
            FinishStop(reason);
        }

        private void FinishStop(string reason)
        {
            if (_backgroundFailed) return;
            if (_simulation != null && !_simulation.IsEnded)
            {
                // Teardown is an external lifecycle request, not a recorded Player command or regenerated AI fact.
                // Keep consuming the final result, but never export a file whose last Tick cannot be reproduced.
                _replayRecordingError = "REPLAY_EXTERNAL_LIFECYCLE_STOP_UNRECORDED";
                _simulation.RequestStop(reason);
                // 请求停止只登记意图；终止由下一个 Step 的阶段 2/16 原子提交。
                long tick = _simulation.Tick + 1;
                _recorder.CaptureBeforeStep();
                var batch = _simulation.CommandIngress.FreezeTick(tick);
                _context?.Observer?.OnFrozenBatch(batch);
                var result = _simulation.Step(tick, batch);
                _lastStatus = result.Status;
                _recorder.RecordCommittedStep(result);
                _context?.Observer?.OnCommittedStep(_simulation, tick, result);
                CaptureEventNames(result);
                _view?.Consume(result.Events, result.Snapshot);
            }
            Clock.End();
        }

        /// <summary>战斗之间重置。</summary>
        public void ResetForNewBattle()
        {
            (_view as IBattleViewLifetimeConsumer)?.ReleaseVisuals();
            _advanceCallCount = 0;
            _stopCallCount = 0;
            _ticksAdvanced = 0;
            _lastStatus = null;
            _accumulator = 0f;
            _initialized = false;
            _stopped = false;
            _seed = null;
            _recorder = null;
            _releasedReplay = null;
            _replayRecordingError = null;
            _paused = false;
            Clock.Reset();
            ReleaseSimulationOwnership();
            _recentEventNames.Clear();
        }

        private void ReleaseSimulationOwnership()
        {
            var simulation = _simulation;
            var pending = _backgroundStep;
            _simulation = null;
            _backgroundStep = null;
            _heldSnapshot = null;
            _backgroundFailed = false;
            _stopAfterBackgroundStep = false;
            _deferredStopReason = null;
            _forecastControllers = Array.Empty<ControllerId>();
            _hudPort = null;
            _playerPorts.Clear();
            if (pending == null) simulation?.Dispose();
            else
            {
                // Scene unload must not join the worker or send its eventual events to a destroyed view.
                _ = pending.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    simulation.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }
    }
}
