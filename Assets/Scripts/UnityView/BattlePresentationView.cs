using System;
using System.Collections.Generic;
using System.Text;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ProjectHero.Core.Compatibility.Runtime;
using ProjectHero.Core.Compatibility.Runtime.Input;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Events;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Snapshots;
using ProjectHero.Logic.Timeline;
using ProjectHero.Logic.Turns;
using ProjectHero.UnityView.Replay;
using TMPro;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

namespace ProjectHero.UnityView
{
    /// <summary>Explicitly authored Canvas consumer and input routing. Never owns the battle clock.</summary>
    public sealed class BattlePresentationView : MonoBehaviour, IBattleViewConsumer, IBattleInputConsumer, IBattleViewLifetimeConsumer, IBattleDiagnosticFrameConsumer
    {
        private static readonly ProfilerMarker ConsumeMarker = new ProfilerMarker("ProjectHero.Presentation.Consume");
        private static readonly ProfilerMarker LateUpdateMarker = new ProfilerMarker("ProjectHero.HUD.LateUpdate");
        private static readonly ProfilerMarker RenderMarker = new ProfilerMarker("ProjectHero.HUD.Render");
        internal long? LastHudRefreshTick { get; private set; }

        [SerializeField] private MonoBehaviour _bootstrap;
        private IBattleRuntimeHost Runtime => _bootstrap as IBattleRuntimeHost;
        [SerializeField] private BattleViewRegistry _registry;
        [SerializeField] private GridView _grid;
        [SerializeField] private Camera _camera;
        [SerializeField] private string _controllerId;
        [SerializeField] private GameObject _panel;
        [SerializeField] private RectTransform _actions, _targets, _timeline, _reactions;
        [SerializeField] private TMP_Text _status, _previewText, _debug;
        [SerializeField] private TMP_FontAsset _font;
        [SerializeField] private BattleFeedbackPlayer _feedbackPlayer;
        [SerializeField] private BattleFootprintView _footprints;
        [SerializeField] private UnityEngine.UI.Button _actionToggle;
        [SerializeField] private UnityEngine.UI.Button _confirm, _cancel, _concurrent, _pause, _rotate;
        [SerializeField, Min(1)] private float _timelinePixelsPerSecond = 240f;
        public float TimelinePixelsPerSecond => TimelineView != null ? TimelineView.PixelsPerSecond : _timelinePixelsPerSecond;
        public M2TimelineView TimelineView { get; private set; }
        public M3ReactionView ReactionView { get; private set; }
        public M4SpatialView SpatialView { get; private set; }
        public SpatialAttackPreview ConfiguredAttack => _candidate == null || CandidatePreview?.Succeeded != true
            || Model.Decision.FindAction(_selectedAction)?.Type != ActionType.Attack ? null
            : Model.HudPreviews.PreviewSpace(PlanningTick(), SpaceOperations(true), ReactionView?.PreviewPlacements).Attacks
                .FirstOrDefault(a => a.TemporaryPlanKey == (_editingDraft != 0 ? _editingDraft : long.MaxValue));
        public IReadOnlyList<ScheduleEditOperation> SpaceOperations(bool includeCandidate = false)
        {
            var operations = Model.Drafts.State == ScheduleDraftState.Stale ? new List<ScheduleEditOperation>() : Model.Drafts.Operations.ToList();
            if (includeCandidate && _candidate != null && _editingDraft == 0)
                operations.Add(_candidate with { TemporaryPlanKey = long.MaxValue });
            return operations;
        }
        public bool ResumeChoiceVisible => _hud?.ResumeChoiceVisible == true;
        public Vector3 GridWorld(GridPoint point) => _grid.GridToWorld(point);
        public void PlaceThreatMarker(RectTransform marker, long unitId, int index)
        {
            var unit = Model.Decision.VisibleUnits.FirstOrDefault(u => u.UnitId == unitId);
            if (unit == null || _camera == null) return;
            var screen = _camera.WorldToScreenPoint(GridWorld(new GridPoint(unit.X, unit.Y)));
            var canvas = (RectTransform)_panel.transform;
            RectTransformUtility.ScreenPointToLocalPointInRectangle(canvas, screen, null, out var local);
            marker.anchorMin = marker.anchorMax = new Vector2(.5f, .5f); marker.pivot = new Vector2(0, 0);
            marker.sizeDelta = new Vector2(380, 28);
            marker.anchoredPosition = new Vector2(Mathf.Clamp(local.x + 12, -canvas.rect.width * .2f, canvas.rect.width * .2f - 380),
                Mathf.Clamp(local.y + 24 + index * 30, 8, canvas.rect.height * .37f));
        }
        public TrackSelectionModel TrackSelection { get; } = new TrackSelectionModel();
        public bool IsAwaitingWorldSelection => ReactionView?.AwaitingDestination == true || (!string.IsNullOrEmpty(_selectedAction.Value)
            && (Model.Decision.FindAction(_selectedAction)?.Type == ActionType.Attack || Model.Decision.FindAction(_selectedAction)?.Type == ActionType.Move));
        public bool CanConfigurePrimary => Model.Decision != null && Model.Decision.ControlledUnitIds.Contains(_owner);
        // R1：窗口不能被主动结束。旧场景里序列化的"End turn"按钮只在绑定时隐藏，不再接任何命令。
        [SerializeField, UnityEngine.Serialization.FormerlySerializedAs("_close")] private UnityEngine.UI.Button _retiredCloseButton;
        private readonly Dictionary<long, TimelinePlanView> _rows = new Dictionary<long, TimelinePlanView>();
        private readonly List<GameObject> _actionButtons = new List<GameObject>(), _targetButtons = new List<GameObject>(), _reactionButtons = new List<GameObject>();
        private readonly Queue<string> _debugLines = new Queue<string>();
        private bool _bound, _hooked;
        private UnitId _owner, _target;
        private ActionSpecId _selectedAction;
        private GridDirection _facing = GridDirection.EastNorth;
        private string _reactionKey;
        private float _refreshElapsed;
        private TMP_Text _pauseLabel;
        private float _originalCameraSize;
        private Rect _originalCameraRect;
        private Camera _backplateCamera;
        private InputAction _pauseShortcut, _systemShortcut, _trackShortcut;
        private string _autoFocusSignature;
        public void SetHudBattleViewport(bool planning)
        {
            if (_camera != null && _cameraConfigured)
                _camera.rect = planning ? new Rect(.28f, .44f, .42f, .45f) : new Rect(.02f, .36f, .68f, .53f);
        }
        private bool _cameraConfigured;
        private string _lastDamageDebug = string.Empty;
        [SerializeField] private TMP_InputField _replayPath;
        [SerializeField] private TMP_Text _replayStatus;
        [SerializeField] private UnityEngine.UI.Button _replaySave, _replayLoad, _replayPlay, _replayPause, _replayRestart, _replaySpeed;
        private DeveloperReplayControls _replayControls;
        private bool _replayLoaded, _replayHooks;
        private string _replayError;
        private double _replayPlaybackSpeed = 1;
        [SerializeField] private GameObject _developerReplayPanel;
        [SerializeField] private UnityEngine.UI.Button _replayToggle;
        private GridPoint? _draftDestination;
        private ProjectHero.Logic.Movement.DodgeCancellationPreview _selectedDodgePreview;
        private M1HudView _hud;
        private AddOrdinaryPlanOperation _candidate;
        private long _editingDraft;
        private long? _requestedStart;
        public ScheduleEditTransactionResult CandidatePreview { get; private set; }
        public bool HasCandidate => _candidate != null;
        public void ResumeSystemPause() => Runtime.SetPaused(false);
        public BattleClockController Clock => Runtime.Clock;
        public BattlePresentationModel Model { get; } = new BattlePresentationModel();
        public string PlayerControllerId => _controllerId;
        public BattleViewRegistry Registry => _registry;
        public UnitId SelectedActingUnit => _owner;
        internal bool CanShowCombatTrack(long id)
            => Model.Decision?.VisibleUnits.Any(unit => unit.UnitId == id && unit.IsAlive && unit.Traits.IsCombatant) == true;

        public string UnitLabel(long id)
        {
            if (Model.Decision == null) return "单位 " + id;
            var unit = Model.Decision.VisibleUnits.FirstOrDefault(u => u.UnitId == id);
            if (unit == null) return "预计单位 " + id;
            if (unit.Traits.Kind == UnitKind.Wall) return "墙 " + id;
            if (unit.Traits.Kind == UnitKind.Object) return "物件 " + id;
            string group = TrackSelectionModel.Group(Model.Decision, id) switch { 0 => "我方", 1 => "友方", 3 => "敌方", _ => "中立" };
            var definition = Model.Decision.Definition.FindUnit(new UnitDefinitionId(unit.DefinitionId));
            string[] temperaments = { "", "迟缓", "审慎", "从容", "果决", "急躁" };
            string trait = definition.BaseInitiative > 0 && definition.BaseInitiative < temperaments.Length
                ? $" · {temperaments[definition.BaseInitiative]}（先攻 {definition.Initiative}）" : "";
            return group + " · 单位 " + id + trait;
        }
        public void SelectTrack(long id, bool control)
        {
            if (IsAwaitingWorldSelection || Clock.State == BattleClockState.SystemPaused || Clock.State == BattleClockState.Ended) return;
            if (!CanShowCombatTrack(id)) return;
            TrackSelection.Click(id, control); SyncPrimary();
        }
        public void FocusTrack(long id)
        {
            if (IsAwaitingWorldSelection || Clock.State == BattleClockState.SystemPaused || !CanShowCombatTrack(id)) return;
            TrackSelection.Focus(id); SyncPrimary();
        }
        public void AddContactTrack(long id)
        { if (!TrackSelection.Contains(id)) SelectTrack(id, true); else FocusTrack(id); }
        public void RemoveTrack(long id)
        { if (IsAwaitingWorldSelection || Clock.State == BattleClockState.SystemPaused) return; TrackSelection.Remove(id); SyncPrimary(); }
        public void CyclePrimary(bool reverse)
        {
            if (IsAwaitingWorldSelection || InputFieldFocused() || Clock.State == BattleClockState.SystemPaused) return;
            TrackSelection.Cycle(Model.Decision, reverse); SyncPrimary();
        }
        public void RefreshPlanningHud() { _hud?.Refresh(); RenderPreview(); }
        private void SyncPrimary()
        {
            var next = new UnitId(TrackSelection.Primary);
            if (_owner != next)
            {
                _owner = next; CancelConfiguration(); RebuildOwnerActions();
            }
            TimelineView?.Refresh(); _hud?.Refresh();
        }
        public void CancelConfiguration()
        {
            ReactionView?.CancelSelection();
            _candidate = null; CandidatePreview = null; _editingDraft = 0; _selectedAction = default; _selectedReaction = 0;
            _selectedDodgePreview = null; _target = default; _grid?.ClearTargetPreview(); RenderPreview();
        }
        public void ConfigureFeedback(BattleFeedbackPlayer player) => _feedbackPlayer = player;
        public void ConfigureFootprints(BattleFootprintView footprints) => _footprints = footprints;
        public void ConfigureActionToggle(UnityEngine.UI.Button button) => _actionToggle = button;
        public void ConfigureReplay(GameObject panel, UnityEngine.UI.Button toggle, TMP_InputField path, TMP_Text status, UnityEngine.UI.Button save, UnityEngine.UI.Button load,
            UnityEngine.UI.Button play, UnityEngine.UI.Button pause, UnityEngine.UI.Button restart, UnityEngine.UI.Button speed)
        { _developerReplayPanel = panel; _replayToggle = toggle; _replayPath = path; _replayStatus = status; _replaySave = save; _replayLoad = load; _replayPlay = play; _replayPause = pause; _replayRestart = restart; _replaySpeed = speed; }
        public void AdvanceDiagnostics(double unscaledSeconds)
        {
            if (_bound && _replayLoaded) _replayControls.AdvanceFrame(unscaledSeconds);
        }
        private void ReplayAction(Action operation)
        {
            try { operation(); _replayError = null; }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ProjectHero.Logic.LogicDefinitionException
                || error is InvalidOperationException || error is ArgumentException)
            { _replayError = error.Message; }
            RenderReplayStatus();
        }
        private void BindReplay()
        {
            _replayControls?.Dispose(); _replayControls = new DeveloperReplayControls(Model.Decision.Definition);
            _replayLoaded = false; _replayError = null; _replayPlaybackSpeed = 1;
            if (_replayPath == null) return;
            _developerReplayPanel.SetActive(false);
            _replayToggle.gameObject.SetActive(Debug.isDebugBuild || Application.isEditor);
            if (string.IsNullOrEmpty(_replayPath.text)) _replayPath.text = Path.Combine(Application.persistentDataPath, "developer-battle.phr");
            if (_replayHooks) return;
            _replayToggle.onClick.AddListener(() => _developerReplayPanel.SetActive(!_developerReplayPanel.activeSelf));
            _replaySave.onClick.AddListener(() => ReplayAction(() => {
                var replay = Runtime.NewDriver.RecordedReplay;
                if (replay == null) throw new InvalidOperationException(Runtime.NewDriver.ReplayRecordingError ?? "REPLAY_RECORDING_UNAVAILABLE");
                using (var stream = File.Create(_replayPath.text)) ProjectHero.Logic.Replay.ReplayFile.Save(stream, replay);
            }));
            _replayLoad.onClick.AddListener(() => ReplayAction(() => {
                _replayLoaded = false; _replayControls.Pause();
                using (var stream = File.OpenRead(_replayPath.text)) _replayControls.Load(stream);
                _replayLoaded = true; _replayControls.SetSpeed(_replayPlaybackSpeed);
            }));
            _replayPlay.onClick.AddListener(() => ReplayAction(() => _replayControls.Play()));
            _replayPause.onClick.AddListener(() => ReplayAction(() => _replayControls.Pause()));
            _replayRestart.onClick.AddListener(() => ReplayAction(() => _replayControls.Restart()));
            _replaySpeed.onClick.AddListener(() => ReplayAction(() => { _replayPlaybackSpeed = _replayPlaybackSpeed >= 64 ? 1 : _replayPlaybackSpeed * 2; _replayControls.SetSpeed(_replayPlaybackSpeed); }));
            _replayHooks = true;
        }
        private void RenderReplayStatus()
        {
            if (_replayStatus == null || _replayControls == null) return;
            var player = _replayControls.Player;
            _replayStatus.text = "Developer replay  " + _replayPlaybackSpeed + "x  Tick " + (player.CurrentSnapshot?.Tick ?? -1)
                + (_replayLoaded ? player.IsComplete ? "  complete" : player.IsPaused ? "  paused" : "  playing" : "  no file loaded")
                + (player.Deviation == null ? "" : "\nFirst mismatch: " + player.Deviation.Tick + "  " + player.Deviation.ReasonCode
                    + "  event " + player.Deviation.EventIndex + "\nExpected: " + player.Deviation.Expected + "\nActual: " + player.Deviation.Actual)
                + (_replayError == null ? "" : "\n" + _replayError);
        }
        public void SetActionPanelVisible(bool visible)
        { Model.SetActionPanelVisible(visible); _actions.parent.gameObject.SetActive(visible); }
        public void Configure(MonoBehaviour bootstrap, BattleViewRegistry registry, GridView grid, Camera camera,
            string controller, GameObject panel, RectTransform actions, RectTransform targets, RectTransform timeline,
            RectTransform reactions, TMP_Text status, TMP_Text preview, TMP_Text debug, TMP_FontAsset font,
            UnityEngine.UI.Button confirm, UnityEngine.UI.Button cancel,
            UnityEngine.UI.Button concurrent, UnityEngine.UI.Button pause, UnityEngine.UI.Button rotate)
        {
            _bootstrap = bootstrap; _registry = registry; _grid = grid; _camera = camera; _controllerId = controller;
            _panel = panel; _actions = actions; _targets = targets; _timeline = timeline; _reactions = reactions;
            _status = status; _previewText = preview; _debug = debug; _font = font;
            _confirm = confirm; _cancel = cancel; _concurrent = concurrent; _pause = pause; _rotate = rotate;
        }
        public void Bind(BattleInitializationResult mapping, LogicSnapshot snapshot)
        {
            if (_registry == null || Runtime == null || _panel == null) throw new InvalidOperationException("VIEW_PRESENTATION_BINDING_MISSING");
            _registry.Bind(mapping, snapshot, _grid, Runtime.NewDriver.PresentationSeed);
            TrackSelection.Layout.Bind(mapping);
            _feedbackPlayer?.Bind();
            if (_camera != null && _camera.orthographic && !_cameraConfigured)
            { _originalCameraSize = _camera.orthographicSize; _originalCameraRect = _camera.rect; _camera.orthographicSize = 12; _cameraConfigured = true; }
            if (_cameraConfigured && _backplateCamera == null)
            {
                var background = new GameObject("HudBackplateCamera", typeof(Camera)); background.transform.SetParent(transform, false);
                _backplateCamera = background.GetComponent<Camera>(); _backplateCamera.depth = _camera.depth - 1;
                _backplateCamera.cullingMask = 0; _backplateCamera.clearFlags = CameraClearFlags.SolidColor;
                _backplateCamera.backgroundColor = new Color(.015f, .025f, .04f, 1);
            }
            _panel.SetActive(true); _debugLines.Clear(); _lastDamageDebug = string.Empty; _reactionKey = null;
            _pauseLabel = _pause.GetComponentInChildren<TMP_Text>();
            if (_retiredCloseButton != null) _retiredCloseButton.gameObject.SetActive(false);
            if (!_hooked)
            {
                _registry.Feedback.FeedbackRequested += OnFeedback;
                _confirm.onClick.AddListener(() => { if (_selectedReaction != 0) ConfirmSelectedReaction(); else Model.ConfirmDraft(); RenderPreview(); });
                _cancel.onClick.AddListener(() => { Model.CancelDraft(); _candidate = null; CandidatePreview = null; _editingDraft = 0; _selectedAction = default; _selectedReaction = 0; _selectedDodgePreview = null; RenderPreview(); });
                _concurrent.onClick.AddListener(() => { Model.ActivateConcurrent(); Render(); });
                _pause.onClick.AddListener(ToggleTacticalPause);
                // Facing is an action parameter selected on the battlefield, not a unit rotation command.
                if (_actionToggle != null) _actionToggle.onClick.AddListener(() => SetActionPanelVisible(!Model.ActionPanelVisible));
                _hooked = true;
            }
            if (_rotate != null) _rotate.gameObject.SetActive(false);
        }
        public void ReleaseVisuals()
        {
            LastHudRefreshTick = null;
            _bound = false; Model.Drafts.Reset(); Model.CancelDraft(); _candidate = null; _editingDraft = 0; _selectedReaction = 0; _selectedAction = default; _selectedDodgePreview = null;
            if (_hud != null) _hud.Release();
            ReactionView?.Release();
            SpatialView?.Release();
            Clock.Changed -= OnClockChanged;
            _pauseShortcut?.Dispose(); _systemShortcut?.Dispose(); _trackShortcut?.Dispose(); _pauseShortcut = _systemShortcut = _trackShortcut = null;
            TimelineView?.ClearSnap(); TrackSelection.Reset(); _autoFocusSignature = null;
            if (_backplateCamera != null) { Destroy(_backplateCamera.gameObject); _backplateCamera = null; }
            _replayControls?.Dispose(); _replayControls = null; _replayLoaded = false;
            if (_developerReplayPanel != null) _developerReplayPanel.SetActive(false);
            foreach (var row in _rows.Values) if (row != null) Destroy(row.gameObject);
            _rows.Clear(); Clear(_reactionButtons); Clear(_actionButtons); Clear(_targetButtons); _debugLines.Clear();
            if (_feedbackPlayer != null) _feedbackPlayer.Unbind();
            if (_footprints != null) _footprints.ReleaseVisuals();
            _grid?.ReleaseBackdrop();
            if (_registry != null) _registry.ReleaseVisuals();
            if (_panel != null) _panel.SetActive(false);
            if (_cameraConfigured && _camera != null) { _camera.orthographicSize = _originalCameraSize; _camera.rect = _originalCameraRect; }
            _cameraConfigured = false;
        }
        public void BindInput(ViewInputPorts ports)
        {
            Model.BindClock(Clock); Model.Bind(ports); _bound = true; _owner = Model.Decision.ControlledUnitIds[0];
            Runtime.NewDriver.EnableHudClock(new ControllerId(_controllerId));
            _hud = GetComponent<M1HudView>() ?? gameObject.AddComponent<M1HudView>();
            _hud.Bind(this, (RectTransform)_panel.transform, _font, _actions, _targets, _timeline, _reactions, _status, _previewText);
            _font = _hud.HudFont;
            TrackSelection.Reset(); TrackSelection.Focus(_owner.Value, false); _autoFocusSignature = null;
            TimelineView = GetComponent<M2TimelineView>() ?? gameObject.AddComponent<M2TimelineView>();
            TimelineView.Bind(this, _timeline, _font, _status);
            ReactionView = GetComponent<M3ReactionView>() ?? gameObject.AddComponent<M3ReactionView>();
            ReactionView.Bind(this, (RectTransform)_panel.transform, _font, _reactions);
            SpatialView = GetComponent<M4SpatialView>() ?? gameObject.AddComponent<M4SpatialView>();
            SpatialView.Bind(this, _grid, _camera, (RectTransform)_panel.transform, _font);
            Clock.Changed -= OnClockChanged; Clock.Changed += OnClockChanged; OnClockChanged();
            _pauseShortcut = new InputAction("Tactical pause", InputActionType.Button, "<Keyboard>/space");
            _pauseShortcut.performed += _ =>
            {
                if (_bound && !InputFieldFocused() && !Keyboard.current.shiftKey.isPressed
                    && !Keyboard.current.ctrlKey.isPressed && !Keyboard.current.altKey.isPressed) ToggleTacticalPause();
            };
            _systemShortcut = new InputAction("System pause", InputActionType.Button, "<Keyboard>/escape");
            _systemShortcut.performed += _ =>
            {
                if (!_bound || InputFieldFocused()) return;
                var drag = GetComponentsInChildren<TimelinePlanView>(true).FirstOrDefault(row => row.IsDragging);
                if (drag != null) { drag.CancelDrag(); return; }
                if (ReactionView?.CancelSelection() == true) { _hud.Refresh(); return; }
                if (IsAwaitingWorldSelection) { CancelConfiguration(); _hud.Refresh(); return; }
                Runtime.SetPaused(Clock.State != BattleClockState.SystemPaused); Render();
            };
            _trackShortcut = new InputAction("Cycle primary track", InputActionType.Button, "<Keyboard>/tab");
            _trackShortcut.performed += _ => CyclePrimary(Keyboard.current?.shiftKey.isPressed == true);
            _pauseShortcut.Enable(); _systemShortcut.Enable(); _trackShortcut.Enable();
            BindReplay();
            var encounter = Model.Decision.Definition.FindEncounter(Runtime.NewDriver.ReplayHeader.EncounterId);
            _useTriangleOccupancy = encounter.UseTriangleOccupancy;
            _grid.FormationRadius = encounter.FormationRadius;
            _grid.BindBoundary(encounter.GridBoundary);
            _footprints?.Bind(Model.Decision.Definition); _footprints?.Consume(Model.Decision.VisibleUnits);
            RebuildOwnerActions();
            Render();
        }
        private void OnClockChanged()
        {
            _registry.SetPresentationPaused(Clock.IsPaused); _feedbackPlayer?.SetPresentationPaused(Clock.IsPaused);
            string focus = Model.Decision?.Tick + ":" + Clock.FocusUnitId + ":" + Clock.PauseReason;
            if (Clock.State == BattleClockState.TacticalPlanning && CanShowCombatTrack(Clock.FocusUnitId) && focus != _autoFocusSignature)
            {
                _autoFocusSignature = focus; TrackSelection.Focus(Clock.FocusUnitId, false);
                if (Clock.PauseReason == "发现可响应的公开威胁")
                    foreach (var opportunity in Model.Reactions.Where(r => r.DefenderUnitId == Clock.FocusUnitId && r.SourceImpactTick > Model.Decision.Tick))
                    {
                        var attack = Model.Timeline.FirstOrDefault(p => p.ActionPlanId == opportunity.SourceAttackPlanId);
                        if (attack != null) TrackSelection.AddTemporary(attack.OwnerUnitId);
                    }
                SyncPrimary();
            }
            if (Clock.State == BattleClockState.SystemPaused || Clock.State == BattleClockState.Ended) TimelineView?.ClearSnap();
            if (_bound) { _hud?.Refresh(); ReactionView?.Refresh(); SpatialView?.Refresh(); }
        }
        private void RebuildOwnerActions()
        {
            Clear(_actionButtons); Clear(_targetButtons);
            if (!CanConfigurePrimary) return;
            foreach (var action in Model.Decision.ActionSetOf(_owner))
            {
                var spec = Model.Decision.FindAction(action);
                if (spec.Type == ActionType.Block || spec.Type == ActionType.Dodge) continue;
                var captured = action;
                var words = action.Value.Split('.');
                var label = words.Length > 1 ? words[1].Replace('_', ' ') : spec.Type.ToString();
                label = M1HudView.ActionName(action.Value);
                var button = CreateButton(_actions, label, () => SelectAction(captured));
                var size = button.GetComponent<UnityEngine.UI.LayoutElement>(); size.minHeight = size.preferredHeight = 28;
                _actionButtons.Add(button);
            }
            if (_grid.FormationRadius <= 0) return;
            _actionButtons.Add(CreateButton(_actions, "强制结组", () => {
                Model.RequestFormation(WindowCommandKind.ForceFormation, _owner); RenderPreview();
            }));
            _actionButtons.Add(CreateButton(_actions, "挑战 · 1 肾上腺素", () => {
                CancelConfiguration(); Clear(_targetButtons);
                foreach (var unit in Model.Decision.VisibleUnits.Where(u => u.IsAlive && u.Traits.IsCombatant))
                {
                    var id = new UnitId(unit.UnitId);
                    if (Model.Decision.Classify(_owner, id) != ProjectHero.Logic.Factions.UnitRelation.Hostile) continue;
                    _targetButtons.Add(CreateButton(_actions, "挑战 " + UnitLabel(id.Value), () => {
                        Model.RequestFormation(WindowCommandKind.Challenge, _owner, id); Clear(_targetButtons); RenderPreview();
                    }));
                }
            }));
        }
        public void Consume(EventBatch events, LogicSnapshot snapshot)
        {
            if (this == null || _registry == null) return;
            using var sample = ConsumeMarker.Auto();
            _registry.Consume(events, snapshot);
            if (_bound) _footprints?.Consume(snapshot.Units);
            if (_bound)
            {
                Model.Synchronize(events);
                if (Model.PauseForConcurrentReceipt)
                { Model.AcknowledgeConcurrentPause(); Clock.PauseTactically("介入授权已接受，可追加普通动作"); }
                TrackSelection.Layout.Consume(events);
                TrackSelection.Prune(Model.Decision);
                TrackSelection.SyncTemporary(Model.Reactions.Where(r => r.SourceImpactTick > Model.Decision.Tick)
                    .Select(r => Model.Timeline.FirstOrDefault(p => p.ActionPlanId == r.SourceAttackPlanId)?.OwnerUnitId ?? 0));
                SyncPrimary();
                if (_selectedReaction != 0)
                {
                    _selectedDodgePreview = Model.PreviewDodge(_selectedReaction, _reactionAction, _reactionDestination);
                    if (_selectedDodgePreview.RejectionCode != null) { _selectedReaction = 0; _selectedDodgePreview = null; }
                }
                RenderTimeline(); if (Clock.State != BattleClockState.Running) RenderReactions(); RenderPreview();
            }
        }
        public void SelectAction(ActionSpecId action)
        {
            if (!CanConfigurePrimary) return;
            ReactionView?.CancelSelection();
            _grid?.ClearTargetPreview();
            _candidate = null; CandidatePreview = null; _editingDraft = 0; _requestedStart = null; _draftDestination = null;
            _selectedAction = action; _selectedReaction = 0; _selectedDodgePreview = null; _target = default; Clear(_targetButtons);
            _hud?.ResetStart();
            var spec = Model.Decision.FindAction(action);
            if (spec.Type == ActionType.Guard) DraftAction(null);
            RenderPreview();
        }
        public void DraftAction(GridPoint? destination, long? startTick = null)
        {
            if (string.IsNullOrEmpty(_selectedAction.Value)) return;
            _draftDestination = destination;
            var spec = Model.Decision.FindAction(_selectedAction);
            _requestedStart = startTick;
            _candidate = new AddOrdinaryPlanOperation(1, _owner, _selectedAction,
                startTick, PrimaryTargetUnitId: spec.Type == ActionType.Attack && _target.IsValid ? _target : (UnitId?)null, Facing: _facing, Destination: destination);
            if (_editingDraft != 0) Model.EditDraft(_editingDraft, _candidate);
            CandidatePreview = _editingDraft != 0 ? Model.Preview : Model.PreviewCandidate(_candidate);
            RenderPreview(); SpatialView?.Refresh();
        }
        public void AddConfiguredDraft()
        {
            if (_candidate == null || !Model.CanPlan) return;
            if (_editingDraft == 0) Model.AppendDraft(_candidate);
            _editingDraft = 0; _candidate = null; CandidatePreview = null; _selectedAction = default;
            _grid?.ClearTargetPreview();
            _hud?.Refresh(); RenderPreview();
        }
        public void EditConfiguredDraft(long id)
        {
            foreach (var entry in Model.Drafts.Entries)
                if (entry.Id == id && entry.Operation is AddOrdinaryPlanOperation add)
                {
                    SelectAction(add.ActionSpecId); _editingDraft = id; _owner = add.OwnerUnitId;
                    _target = add.PrimaryTargetUnitId ?? default; _facing = add.Facing;
                    _draftDestination = add.Destination; _requestedStart = add.RequestedStartTick;
                    DraftAction(add.Destination, add.RequestedStartTick); _hud?.SetStart(add.RequestedStartTick); return;
                }
        }
        public void SetCandidateStart(long? tick) { _requestedStart = tick; if (_candidate != null) DraftAction(_draftDestination, tick); }
        public void ToggleTacticalPause()
        {
            if (Clock.State == BattleClockState.Running) Clock.PauseTactically();
            else if (Clock.State == BattleClockState.TacticalPlanning)
            {
                if (Model.Decision.OwnWindow is { Partner: > 0, OwnerSealed: false }) ResumePlanning(true);
                else if (Model.HasDraft && Model.Drafts.State != ScheduleDraftState.AwaitingResume) _hud.ShowResumeChoice();
                else ResumePlanning(false);
            }
            Render();
        }
        public void ResumePlanning(bool apply)
        {
            if (Clock.State != BattleClockState.TacticalPlanning || Model.IsAwaitingAiDecision) return;
            if (apply && Model.HasDraft && Model.ConfirmDraft() != null) return;
            if (Model.PrepareDuelOnPause() != null) { RenderPreview(); return; }
            Runtime.NewDriver.ResumeTactically();
            string code = Model.SubmitOnResume();
            if (code != null) Clock.PauseTactically("排程未提交，请调整");
            _hud?.HideResumeChoice(); Render();
        }
        private bool _useTriangleOccupancy;

        private bool TryPickFootprint(Ray ray, out GridPoint cell, out TrianglePoint? triangle)
        {
            triangle = null;
            if (!_useTriangleOccupancy) return _grid.TryPick(ray, out cell);
            cell = default;
            if (!_grid.TryPickTriangle(ray, out var area)) return false;
            triangle = area;
            return true;
        }

        private void LateUpdate()
        {
            if (!_bound) return;
            using var sample = LateUpdateMarker.Auto();
            _refreshElapsed += Time.unscaledDeltaTime;
            if (_refreshElapsed >= 0.1f) { _refreshElapsed = 0; Render(); }
            if (ReactionView?.AwaitingDestination == true)
            {
                ClearMoveHover();
                _grid?.ClearTargetPreview();
                if (Model.CanPlan && !_hud.ResumeChoiceVisible && Mouse.current?.leftButton.wasPressedThisFrame == true && _camera != null
                    && _camera.pixelRect.Contains(Mouse.current.position.ReadValue()) && !(EventSystem.current?.IsPointerOverGameObject() ?? false)
                    && _grid.TryPick(_camera.ScreenPointToRay(Mouse.current.position.ReadValue()), out var landing)) ReactionView.SelectDestination(landing);
                return;
            }
            if (!IsAwaitingWorldSelection && Mouse.current != null && _camera != null && Clock.State != BattleClockState.SystemPaused
                && Clock.State != BattleClockState.Ended && !_hud.ResumeChoiceVisible && Mouse.current.leftButton.wasPressedThisFrame
                && _camera.pixelRect.Contains(Mouse.current.position.ReadValue()) && !(EventSystem.current?.IsPointerOverGameObject() ?? false)
                && TryPickFootprint(_camera.ScreenPointToRay(Mouse.current.position.ReadValue()), out var selectedCell, out var selectedTriangle))
            {
                foreach (var unit in Model.Decision.VisibleUnits.Where(u => u.IsAlive && u.Traits.IsCombatant).OrderBy(u => u.UnitId))
                    if (FootprintContains(unit, new GridPoint(unit.X, unit.Y), (GridDirection)unit.Facing, selectedCell, selectedTriangle))
                    { SelectTrack(unit.UnitId, M2TimelineView.ControlPressed()); break; }
            }
            if (!Model.CanPlan || !Model.ActionPanelVisible || string.IsNullOrEmpty(_selectedAction.Value)
                || _hud.ResumeChoiceVisible || Mouse.current == null || _camera == null)
            { ClearMoveHover(); _grid?.ClearTargetPreview(); return; }
            var spec = Model.Decision.FindAction(_selectedAction);
            var pointer = Mouse.current.position.ReadValue();
            if (!_camera.pixelRect.Contains(pointer) || (EventSystem.current?.IsPointerOverGameObject() ?? false))
            { ClearMoveHover(); _grid.ClearTargetPreview(); return; }
            Ray ray = _camera.ScreenPointToRay(pointer);
            if (spec.Type == ActionType.Attack)
            {
                ClearMoveHover();
                if (!TryPickFootprint(ray, out var cell, out var triangle)) { _grid.ClearTargetPreview(); return; }
                PreviewAttackCell(cell, triangle);
                if (Mouse.current.leftButton.wasPressedThisFrame) SelectAttackTarget(cell, triangle);
            }
            else if (spec.Type == ActionType.Move && _grid.TryPick(ray, out var destination))
            {
                _grid.ShowFormationRadius(destination);
                PreviewInitiative(destination);
                if (Mouse.current.leftButton.wasPressedThisFrame) DraftAction(destination, _requestedStart);
            }
            else { ClearMoveHover(); _grid.ClearTargetPreview(); }
        }

        private LogicSnapshot _hoverSnapshot;
        private InitiativeMovePreview _initiativePreview;
        private (long Owner, GridPoint Point)? _hoverCell;
        private string _hoverHint;
        private Task<IReadOnlyList<InitiativeChange>> _hoverTask;
        private LogicSnapshot _submittedSnapshot;
        private (long Owner, GridPoint Point) _submittedCell;

        private void ClearMoveHover()
        {
            if (!_hoverCell.HasValue) return;
            _hoverCell = null;
            _hoverHint = null;
            RenderPreview();
        }

        private void PreviewInitiative(GridPoint destination)
        {
            var snapshot = Runtime.NewDriver.CurrentSnapshot;
            var manager = snapshot.WindowManager;
            if (manager.Round == null) return;
            if (_hoverSnapshot != snapshot)
            {
                _hoverSnapshot = snapshot;
                _hoverCell = null;
                var members = Model.Decision.VisibleUnits.Where(u => u.IsAlive && u.Traits.Control != UnitControl.Passive)
                    .Select(u => new InitiativeMember(u.UnitId, new GridPoint(u.X, u.Y),
                        Model.Decision.Definition.FindUnit(new UnitDefinitionId(u.DefinitionId)).Initiative)).ToArray();
                _initiativePreview = members.Length <= 12
                    ? new InitiativeMovePreview(members, _grid.FormationRadius, manager.Round, manager.FormationLocks)
                    : null;
            }
            var key = (_owner.Value, destination);
            if (_hoverCell != key)
            {
                _hoverCell = key;
                _hoverHint = null;
                RenderPreview();
            }
            if (_hoverTask != null)
            {
                if (!_hoverTask.IsCompleted) return;
                var result = _hoverTask.GetAwaiter().GetResult();
                _hoverTask = null;
                if (_submittedSnapshot == snapshot && _submittedCell == key)
                {
                    _hoverHint = string.Join("，", result.Select(change => $"单位 {change.UnitId} {(change.Earlier ? "↑" : "↓")}"));
                    RenderPreview();
                }
            }
            if (_hoverHint != null || _initiativePreview == null) return;
            var preview = _initiativePreview;
            _submittedCell = key;
            _submittedSnapshot = snapshot;
            _hoverTask = Task.Run(() => preview.ChangesFor(key.Value, destination));
        }

        private bool FootprintContains(UnitSnapshot unit, GridPoint position, GridDirection facing, GridPoint cell, TrianglePoint? triangle)
        {
            var directions = Model.Decision.Definition.VolumeDirectionsOf(new UnitDefinitionId(unit.DefinitionId));
            return triangle.HasValue ? VolumeFootprint.ResolveTriangles(directions, position, facing).Contains(triangle.Value)
                : VolumeFootprint.ResolveCells(directions, position, facing).Contains(cell);
        }
        private UnitSnapshot ActingUnit()
        {
            foreach (var unit in Model.Decision.VisibleUnits) if (unit.UnitId == _owner.Value) return unit;
            return null;
        }
        private void PreviewAttackCell(GridPoint cell, TrianglePoint? triangle)
        {
            if (!(Model.Decision.FindAction(_selectedAction)?.Payload is AttackPayloadSpec attack)) return;
            var owner = ActingUnit();
            if (owner == null) { _grid.ClearAttackPreview(); return; }
            var pose = PlanningOrigin();
            if (pose == null) { _grid.ClearAttackPreview(); return; }
            var origin = pose.Position;
            if (!triangle.HasValue && origin == cell) { _grid.ClearAttackPreview(); return; }
            var facing = triangle.HasValue ? GridView.DirectionTo(origin, triangle.Value) : GridView.DirectionTo(origin, cell);
            _grid.ShowAttackPreview(VolumeFootprint.ResolveTriangles(attack.Pattern.Directions, origin, facing));
        }
        /// <summary>One battlefield click selects both the primary target (if present) and attack direction.
        /// Only local configuration changes here; the existing draft transaction performs authoritative validation.</summary>
        public bool SelectAttackCell(GridPoint cell) => SelectAttackTarget(cell, null);

        public bool SelectAttackTriangle(TrianglePoint triangle) => SelectAttackTarget(default, triangle);

        private bool SelectAttackTarget(GridPoint cell, TrianglePoint? triangle)
        {
            if (!Model.CanPlan || !(Model.Decision.FindAction(_selectedAction)?.Payload is AttackPayloadSpec)) return false;
            var owner = ActingUnit();
            var pose = PlanningOrigin();
            if (owner == null || pose == null || (!triangle.HasValue && pose.Position == cell)) return false;
            _facing = triangle.HasValue ? GridView.DirectionTo(pose.Position, triangle.Value) : GridView.DirectionTo(pose.Position, cell);
            _target = default;
            var targetSpace = Model.HudPreviews.PreviewSpace(PlanningTick(), SpaceOperations());
            foreach (var target in Model.Targets(_owner, _selectedAction))
            {
                var projected = targetSpace.Units.FirstOrDefault(u => u.UnitId == target.UnitId);
                var position = projected?.Position ?? new GridPoint(target.X, target.Y);
                if (FootprintContains(target, position, projected?.Facing ?? (GridDirection)target.Facing, cell, triangle)
                    && (!_target.IsValid || target.UnitId < _target.Value)) _target = new UnitId(target.UnitId);
            }
            // A fixed-target attack keeps an invalid configuration visible when the clicked cell is empty.
            DraftAction(null, _requestedStart);
            PreviewAttackCell(cell, triangle);
            return true;
        }
        private long PlanningTick()
        {
            long id = _editingDraft != 0 ? Model.PreviewPlanFor(_editingDraft)?.ActionPlanId ?? 0
                : CandidatePreview?.AppliedEdits?.LastOrDefault()?.PlanId.Value ?? 0;
            var candidate = CandidatePreview?.Succeeded == true ? CandidatePreview.PreviewPlans.FirstOrDefault(p => p.Plan.ActionPlanId == id)?.Plan : null;
            return candidate?.StartTick ?? Model.HudPreviews.PreviewPlanningStart(_owner, _requestedStart, SpaceOperations()) ?? Model.Decision.Tick + 1;
        }
        private SpatialUnitPreview PlanningOrigin() => Model.HudPreviews.PreviewSpace(PlanningTick(), SpaceOperations()).Units.FirstOrDefault(u => u.UnitId == _owner.Value);
        private static bool InputFieldFocused()
        {
            var selected = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            return selected != null && selected.TryGetComponent<TMP_InputField>(out var input) && input != null && input.isFocused;
        }
        private void Render()
        {
            if (!_bound) return;
            using var sample = RenderMarker.Auto();
            var decision = Model.Decision;
            var text = new StringBuilder();
            if (Runtime.NewDriver.CurrentSnapshot.WindowManager.Round is { } round)
            {
                text.Append("第 ").Append(round.Number).Append(" 轮　");
                text.AppendLine(string.Join(" → ", round.Groups.Select(g => string.Join(g.Duel ? "＝" : "·", g.Members))));
            }
            foreach (var unit in decision.VisibleUnits)
            {
                if (!unit.Traits.IsCombatant) continue;
                text.Append(UnitLabel(unit.UnitId)).Append("  生命 ").Append(unit.HealthQ10 / 1024f)
                    .Append("  ").Append(unit.StateValue);
                foreach (var ledger in Model.Adrenaline)
                    if (ledger.UnitId == unit.UnitId)
                        text.Append("  肾上腺素 ").Append(ledger.AvailableAdrenaline).Append("  预留 ").Append(ledger.ReservedTotal);
                text.Append('\n');
            }
            var window = Model.Window;
            if (window != null) text.Append("窗口拥有者 ").Append(window.OwnerUnitId).Append(" · 剩余 ")
                .Append((Math.Max(0L, window.EndTick - decision.Tick - 1L)
                    / (double)decision.Definition.TicksPerSecond).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" s\n");
            if (decision.BattleEnd.IsEnded) text.Append(decision.BattleEnd.ResultCode);
            _status.text = text.ToString();
            _confirm.interactable = ((Model.HasDraft && Model.Preview?.Succeeded == true && Model.Drafts.State != ScheduleDraftState.Stale)
                || (_selectedReaction != 0 && _selectedDodgePreview?.RejectionCode == null)) && Model.CanPlan;
            _cancel.interactable = Model.CanPlan && Model.Drafts.State != ScheduleDraftState.AwaitingAcceptance;
            _concurrent.interactable = Model.CanPlan && Model.Facts.Permission == HudSubmissionPermission.CanIntervene && !Model.ConcurrentPending;
            _concurrent.GetComponentInChildren<TMP_Text>().text = Model.ConcurrentPending ? Model.ConcurrentStatus : Model.Facts.Permission == HudSubmissionPermission.Intervened ? "已介入" : "介入";
            if (_pauseLabel != null) _pauseLabel.text = Model.Decision.OwnWindow is { Partner: > 0, OwnerSealed: false }
                ? "确认整窗并继续" : Clock.State == BattleClockState.TacticalPlanning ? "继续时间" : "暂停并规划";
            _debug.transform.parent.gameObject.SetActive((Debug.isDebugBuild || Application.isEditor)
                && _developerReplayPanel != null && _developerReplayPanel.activeSelf && _debugLines.Count > 0);
            _debug.overflowMode = TextOverflowModes.Truncate;
            _debug.text = string.Join("\n", _debugLines) + _lastDamageDebug;
            RenderReplayStatus();
            RenderPreview();
            _hud?.Refresh();
            RenderTimeline();
            ReactionView?.Refresh();
            SpatialView?.Refresh();
            LastHudRefreshTick = decision.Tick;
        }
        private void RenderPreview()
        {
            _previewText.overflowMode = TextOverflowModes.Truncate;
            if (Model.Decision.BattleEnd.IsEnded)
            { _previewText.text = "Battle finished: " + Model.Decision.BattleEnd.ResultCode; return; }
            var text = new StringBuilder();
            if (Model.Decision.OwnWindow is { Partner: > 0 } duel)
            {
                text.Append("决斗对手 ").Append(duel.Partner).AppendLine();
                var mine = Model.Decision.VisibleUnits.First(u => u.UnitId == duel.OwnerUnitId);
                var other = Model.Decision.VisibleUnits.First(u => u.UnitId == duel.Partner);
                bool revealed = duel.PartnerSealed && (duel.OwnerSealed ||
                    Model.Decision.Definition.FindUnit(new UnitDefinitionId(mine.DefinitionId)).Initiative >
                    Model.Decision.Definition.FindUnit(new UnitDefinitionId(other.DefinitionId)).Initiative);
                if (revealed)
                {
                    var hand = Model.Decision.VisiblePlans.Where(p => p.OwnerUnitId == duel.Partner && p.SubmittedWindowId == duel.WindowId)
                        .OrderBy(p => p.StartTick).ToArray();
                    if (hand.Length == 0) text.AppendLine("对手本窗无剩余动作");
                    foreach (var p in hand)
                    {
                        text.Append($"{p.StartTick}–{p.EndTick}　{M1HudView.ActionName(p.ActionSpecId)}");
                        if (p.HasDestination) text.Append($"　落点 ({p.DestinationX}, {p.DestinationY})");
                        if (p.PrimaryTargetUnitId != 0) text.Append($"　目标 {p.PrimaryTargetUnitId}");
                        text.AppendLine($"　方向 {(GridDirection)p.Facing}");
                    }
                }
                else text.AppendLine("对手规划尚未亮出");
            }
            if (!string.IsNullOrEmpty(_selectedAction.Value) && Model.Decision.FindAction(_selectedAction)?.Type == ActionType.Attack)
                text.Append("战场指向显示红色攻击范围，点击确定方向与目标。\n");
            if (_selectedReaction != 0 && _selectedDodgePreview != null)
            {
                text.Append("If Dodge relocates: cancel ").Append(_selectedDodgePreview.AffectedPlanIds.Count).Append(" future moves.");
            }
            else if (_candidate != null)
            {
                text.Append(CandidatePreview?.Succeeded == true ? "配置就绪，可添加至草稿" : "配置不可用：" + M1HudView.Explain(CandidatePreview?.RejectionCode));
                if (CandidatePreview?.Succeeded == true)
                    foreach (var projection in CandidatePreview.PreviewPlans ?? Array.Empty<SchedulePlanPreview>())
                        text.Append($"\n{M1HudView.ActionName(projection.Plan.ActionSpecId)}  {projection.Plan.StartTick / 60d:0.000}s → {projection.Plan.EndTick / 60d:0.000}s");
            }
            else if (!Model.HasDraft) text.Append("选择动作，再选择目标或战场落点。\n添加多条草稿后应用排程。");
            else if (Model.Preview?.Succeeded != true) text.Append("无法应用：").Append(M1HudView.Explain(Model.Preview?.RejectionCode));
            else foreach (var projection in Model.Preview.PreviewPlans ?? Array.Empty<ProjectHero.Logic.Timeline.SchedulePlanPreview>())
            {
                var plan = projection.Plan;
                text.Append($"{M1HudView.ActionName(plan.ActionSpecId)}  {plan.StartTick / 60d:0.000}s → {plan.EndTick / 60d:0.000}s\n");
            }
            if (Model.LastRejection != null) text.Append("\n").Append(M1HudView.Explain(Model.LastRejection));
            if (_target.IsValid && Model.Decision.VisibleUnits.FirstOrDefault(unit => unit.UnitId == _target.Value)
                is { IsAlive: true } target && !target.Traits.IsCombatant)
                text.Append($"\n{UnitLabel(target.UnitId)} · 耐久 {target.HealthQ10 / 1024d:0.##}");
            if (_candidate != null && CandidatePreview?.Succeeded == true && Clock.State == BattleClockState.TacticalPlanning
                && Model.Decision.FindAction(_selectedAction)?.Type == ActionType.Attack)
            {
                long key = _editingDraft != 0 ? _editingDraft : long.MaxValue;
                var result = Model.HudPreviews.PreviewSpatialResults(SpaceOperations(true), ReactionView?.PreviewPlacements);
                text.Append("\n条件预测（公开信息，无新增输入）");
                if (result.RejectionCode != null) text.Append(" · 无法预测");
                else
                {
                    var hits = result.Damage.Where(d => d.TemporaryPlanKey == key).ToArray();
                    var outcomes = result.Contacts.Where(c => c.TemporaryPlanKey == key).ToArray();
                    if (outcomes.Length == 0) text.Append(ConfiguredAttack != null && result.KnownHorizonTick.HasValue && ConfiguredAttack.ImpactTick >= result.KnownHorizonTick
                        ? "\n命中时刻超出已知视界 · 结果未知" : "\n视界内无预计接触");
                    foreach (var outcome in outcomes) text.Append($"\n◆ {outcome.Outcome} · {UnitLabel(outcome.TargetUnitId)}");
                    foreach (var hit in hits)
                        text.Append($"\n{UnitLabel(hit.TargetUnitId)} · {(hit.IsWallImpact ? "撞墙伤害" : "伤害")} {hit.DamageQ10 / 1024d:0.##}");
                    var rewards = result.AdrenalineRewards.Where(reward => hits.Any(hit =>
                        hit.Tick == reward.Tick && hit.TargetUnitId == reward.DamagedUnitId.Value));
                    foreach (var group in rewards.GroupBy(reward => reward.RecipientUnitId))
                        text.Append($"\n{UnitLabel(group.Key.Value)} · 同刻预计肾上腺素 +{group.Sum(reward => reward.Points)}");
                    foreach (var stop in result.Knockbacks.Where(k => k.TemporaryPlanKeys.Contains(key)))
                        text.Append($"\n击退 → ({stop.To.X},{stop.To.Y}) · {M4StopReason(stop.StopReason)} {stop.AppliedSteps}/{stop.RequestedSteps}格");
                    foreach (var control in result.Controls.Where(c => c.TemporaryPlanKeys.Contains(key)))
                    {
                        double impact = control.ImpactUnits / (double)ProjectHero.Logic.Combat.MomentumQuantizer.MomentumUnitsPerLegacyMomentum;
                        text.Append($"\n{UnitLabel(control.TargetUnitId)} · 合击冲击 {impact:0.##}");
                        text.Append(control.RiseTick is long riseTick ? $" · {riseTick / 60d:0.000}s 起身" : " · 打断");
                    }
                }
            }
            foreach (var capability in Model.HudPreviews?.OpponentCapabilities ?? Array.Empty<OpponentReactionCapability>())
            {
                if (!capability.IsWithinKnownHorizon || !CanShowCombatTrack(capability.TargetUnitId)) continue;
                text.Append("\nAttack ").Append(capability.AttackPlanId).Append(" -> Unit ").Append(capability.TargetUnitId).Append(": ");
                if (!capability.CanBlock && !capability.CanDodge) text.Append("Opponent cannot react");
                else text.Append(capability.CanBlock ? "Can Block " : "").Append(capability.CanDodge ? "Can Dodge " : "");
                if (capability.IsInRecovery) text.Append(" (in recovery)");
            }
            if (_hoverCell.HasValue && _selectedAction.Value != null && Model.Decision.FindAction(_selectedAction)?.Type == ActionType.Move
                && !string.IsNullOrEmpty(_hoverHint)) text.Append("\n按当前站位，下轮可能变动　").Append(_hoverHint);
            _previewText.text = text.ToString();
        }
        private static string M4StopReason(ProjectHero.Logic.Combat.ForcedDisplacementStopReason reason) => reason switch
        {
            ProjectHero.Logic.Combat.ForcedDisplacementStopReason.Completed => "完整距离",
            ProjectHero.Logic.Combat.ForcedDisplacementStopReason.Boundary => "边界阻挡",
            ProjectHero.Logic.Combat.ForcedDisplacementStopReason.StaticObstacle => "障碍阻挡",
            ProjectHero.Logic.Combat.ForcedDisplacementStopReason.WallUnit => "墙体阻挡",
            ProjectHero.Logic.Combat.ForcedDisplacementStopReason.OccupiedUnit => "单位阻挡",
            _ => "同批位移冲突"
        };
        private void RenderTimeline()
        {
            TimelineView?.Refresh();
        }
        private void RenderReactions()
        {
            if (ReactionView != null) { ReactionView.Refresh(); return; }
            var key = new StringBuilder();
            foreach (var opportunity in Model.Reactions)
                foreach (var option in opportunity.Options ?? Array.Empty<ReactionOptionSnapshot>())
                    if (option.IsOpen && option.IsPublished && Model.LockLine <= option.ResponseDeadlineTick)
                    {
                        key.Append(opportunity.ReactionOpportunityId).Append(':').Append(option.ActionSpecId).Append(':').Append(option.ResponseDeadlineTick).Append(';');
                        if (Model.Decision.FindAction(new ActionSpecId(option.ActionSpecId)).Type == ActionType.Dodge)
                            foreach (var cell in Model.DodgeDestinations(opportunity.ReactionOpportunityId, new ActionSpecId(option.ActionSpecId)))
                                key.Append(cell.X).Append(',').Append(cell.Y).Append(';');
                    }
            _reactions.parent.parent.gameObject.SetActive(key.Length > 0);
            if (key.ToString() == _reactionKey) return;
            _reactionKey = key.ToString(); Clear(_reactionButtons);
            foreach (var opportunity in Model.Reactions)
                foreach (var option in opportunity.Options ?? Array.Empty<ReactionOptionSnapshot>())
                {
                    if (!option.IsOpen || !option.IsPublished || Model.LockLine > option.ResponseDeadlineTick) continue;
                    long id = opportunity.ReactionOpportunityId; var action = new ActionSpecId(option.ActionSpecId);
                    var spec = Model.Decision.FindAction(action);
                    string label = spec.Type + "  cost " + spec.AdrenalineCost + "  deadline " + option.ResponseDeadlineTick + "  default start " + opportunity.SourceImpactTick;
                    if (spec.Type == ActionType.Block)
                        _reactionButtons.Add(CreateButton(_reactions, label, () => Model.ConfirmReaction(id, action, null)));
                    else foreach (var destination in Model.DodgeDestinations(id, action))
                    {
                        var captured = destination;
                        _reactionButtons.Add(CreateButton(_reactions, label + " -> " + destination, () =>
                        {
                            var preview = Model.PreviewDodge(id, action, captured);
                            // Selecting a destination is a local preview. A separate confirm click sends the reaction.
                            _selectedDodgePreview = preview;
                            _selectedReaction = id; _reactionAction = action; _reactionDestination = captured;
                            RenderPreview(); _confirm.interactable = preview.RejectionCode == null;
                        }));
                    }
                }
        }
        private long _selectedReaction;
        private ActionSpecId _reactionAction;
        private GridPoint _reactionDestination;
        private void ConfirmSelectedReaction()
        {
            Model.ConfirmReaction(_selectedReaction, _reactionAction, _reactionDestination);
            _selectedReaction = 0; _selectedDodgePreview = null;
        }
        private void OnFeedback(CombatFeedbackCue cue)
        {
            if (!Debug.isDebugBuild && !Application.isEditor) return;
            _debugLines.Enqueue("T" + cue.Fact.Tick + "  Unit " + cue.UnitId + "  " + cue.Kind);
            while (_debugLines.Count > 4) _debugLines.Dequeue();
            if (cue.Fact is DamageChannelResolvedEvent damage)
            {
                var text = new StringBuilder("\nDamage Q10: raw / after passive / after action");
                foreach (var channel in damage.Channels ?? Array.Empty<DamageChannelEntry>())
                    text.Append('\n').Append(channel.ChannelId.Value).Append(": ").Append(channel.RawQ10).Append(" / ")
                        .Append(channel.AfterPassiveResistanceQ10).Append(" / ").Append(channel.AfterActionResistanceQ10);
                text.Append("\nMomentum: ").Append(damage.IncomingMomentumUnits).Append(" -> ").Append(damage.AfterMomentumResistanceUnits)
                    .Append("; final damage: ").Append(damage.AfterBlockDamageQ10);
                _lastDamageDebug = text.ToString();
            }
            else if (cue.Fact is WallImpactDamageEvent impact)
                _lastDamageDebug = $"\nWall impact Q10: {impact.AppliedDamageQ10} / {impact.RawDamageQ10}";
        }
        private GameObject CreateButton(RectTransform parent, string label, UnityEngine.Events.UnityAction click)
        {
            var go = new GameObject("BattleButton", typeof(RectTransform), typeof(UnityEngine.UI.Image), typeof(UnityEngine.UI.Button), typeof(UnityEngine.UI.LayoutElement));
            go.transform.SetParent(parent, false); var layout = go.GetComponent<UnityEngine.UI.LayoutElement>(); layout.preferredHeight = 38; layout.minHeight = 38;
            go.GetComponent<UnityEngine.UI.Image>().color = new Color(0.12f, 0.19f, 0.27f, 0.98f);
            go.GetComponent<UnityEngine.UI.Button>().onClick.AddListener(click);
            var textGo = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI)); textGo.transform.SetParent(go.transform, false);
            var rect = (RectTransform)textGo.transform; rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.offsetMin = new Vector2(8, 2); rect.offsetMax = new Vector2(-8, -2);
            var text = textGo.GetComponent<TextMeshProUGUI>(); text.font = _font; text.fontSize = 16; text.enableAutoSizing = false; text.raycastTarget = false; text.text = label;
            text.alignment = TextAlignmentOptions.MidlineLeft;
            return go;
        }
        private void Clear(List<GameObject> objects) { foreach (var go in objects) if (go != null) Destroy(go); objects.Clear(); }
    }
}
