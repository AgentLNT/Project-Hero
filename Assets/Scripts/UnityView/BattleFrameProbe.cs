using ProjectHero.Core.Compatibility.Runtime;
using UnityEngine;
using UnityEngine.InputSystem;

namespace ProjectHero.UnityView
{
    [DisallowMultipleComponent, RequireComponent(typeof(BattleRuntimeBootstrap))]
    public sealed class BattleFrameProbe : MonoBehaviour
    {
        [SerializeField] private BattlePresentationView _presentation;

        private const float RefreshSeconds = .25f;
        private const float SlowFrameSeconds = .05f;
        private BattleRuntimeBootstrap _runtime;
        private InputAction _shortcut;
        private bool _visible;
        private int _openedFrame, _sampleFrames, _slowFrames, _clicks;
        private float _sampleSeconds, _peakSeconds;
        private string _summary;

        private void OnEnable()
        {
            if (!Application.isEditor && !Debug.isDebugBuild)
            {
                enabled = false;
                return;
            }

            useGUILayout = false;
            _runtime = GetComponent<BattleRuntimeBootstrap>();
            _shortcut = new InputAction("Toggle frame probe", InputActionType.Button, "<Keyboard>/f8");
            _shortcut.performed += Toggle;
            _shortcut.Enable();
        }

        private void OnDisable()
        {
            _shortcut?.Dispose();
            _shortcut = null;
            _visible = false;
        }

        private void Toggle(InputAction.CallbackContext context)
        {
            _visible = !_visible;
            if (!_visible) return;

            _openedFrame = Time.frameCount;
            _sampleFrames = _slowFrames = _clicks = 0;
            _sampleSeconds = _peakSeconds = 0;
            _summary = "Sampling frames...";
        }

        private void LateUpdate()
        {
            if (!_visible || Time.frameCount == _openedFrame) return;

            float seconds = Time.unscaledDeltaTime;
            _sampleFrames++;
            _sampleSeconds += seconds;
            _peakSeconds = Mathf.Max(_peakSeconds, seconds);
            if (seconds >= SlowFrameSeconds) _slowFrames++;
            if (Mouse.current?.leftButton.wasPressedThisFrame == true) _clicks++;
            if (_sampleSeconds < RefreshSeconds) return;

            string state = _runtime.NewDriver.IsAwaitingAiDecision ? "AI thinking"
                : _runtime.BattleCreated ? _runtime.Clock.State.ToString() : "No battle";
            long? tick = _runtime.NewDriver.CurrentSnapshot?.Tick;
            long? hudTick = _presentation != null ? _presentation.LastHudRefreshTick : null;
            _summary = $"{_sampleFrames / _sampleSeconds:0} FPS    {_sampleSeconds * 1000f / _sampleFrames:0.0} ms avg    {_peakSeconds * 1000f:0.0} ms max\n"
                + $"Frames >= 50 ms: {_slowFrames}    Left clicks: {_clicks}\n"
                + $"{state}    Tick: {tick?.ToString() ?? "-"}    HUD refresh: {hudTick?.ToString() ?? "-"}";
            _sampleFrames = 0;
            _sampleSeconds = 0;
        }

        private void OnGUI()
        {
            // Draw outside the battle Canvas and leave all pointer events to the game.
            if (!_visible || Event.current.type != EventType.Repaint) return;

            float width = Mathf.Min(355, Screen.width - 16);
            var panel = new Rect(Screen.width - width - 8, 8, width, 89);
            int oldDepth = GUI.depth;
            Color oldColor = GUI.color;
            GUI.depth = -100;
            GUI.color = new Color(.05f, .08f, .12f, .96f);
            GUI.DrawTexture(panel, Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(new Rect(panel.x + 8, panel.y + 2, width - 16, 20), "Frame probe [F8]");
            GUI.Label(new Rect(panel.x + 8, panel.y + 20, width - 16, 53), _summary);
            float travel = Mathf.PingPong(Time.unscaledTime * 2f, 1f) * (width - 32);
            GUI.color = Color.cyan;
            GUI.DrawTexture(new Rect(panel.x + 8 + travel, panel.y + 77, 16, 4), Texture2D.whiteTexture);
            GUI.color = oldColor;
            GUI.depth = oldDepth;
        }
    }
}
