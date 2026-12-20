using System.Linq;
using ProjectHero.Authoring;
using ProjectHero.Core.Compatibility.Runtime;
using ProjectHero.Logic.Combat;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace ProjectHero.Core.Compatibility.Authoring
{
    [DisallowMultipleComponent, RequireComponent(typeof(NewBattleSimulationSource), typeof(BattleRuntimeBootstrap))]
    public sealed class BattleEquipmentMenu : MonoBehaviour
    {
        [SerializeField] private WeaponBattleProfile[] _weapons;
        private BattleRuntimeBootstrap _battle;
        private NewBattleSimulationSource _source;
        private GameObject _screen;
        private TMP_FontAsset _dynamicFont;
        private TMP_Text _status;
        private Button[] _buttons;
        private int _selected;
        private static readonly Color PanelColor = new(.07f, .12f, .17f, .98f);
        private static readonly Color OptionColor = new(.13f, .21f, .28f, 1f);
        private static readonly Color Accent = new(.15f, .43f, .39f, 1f);

        private void Start()
        {
            _battle = GetComponent<BattleRuntimeBootstrap>();
            _source = GetComponent<NewBattleSimulationSource>();
            if (_battle.BattleCreated || !_battle.OwnsTopLevelClock || _weapons == null || _weapons.Length == 0) return;

            if (Font.GetOSInstalledFontNames().Contains("Microsoft YaHei"))
                _dynamicFont = TMP_FontAsset.CreateFontAsset("Microsoft YaHei", "Regular", 48);
            _screen = new GameObject("Battle equipment", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            SceneManager.MoveGameObjectToScene(_screen, gameObject.scene);
            var canvas = _screen.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;
            var scaler = _screen.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280, 720);

            var backdrop = new GameObject("Backdrop", typeof(RectTransform), typeof(Image));
            var backdropRect = (RectTransform)backdrop.transform;
            backdropRect.SetParent(_screen.transform, false);
            Stretch(backdropRect, 0);
            backdrop.GetComponent<Image>().color = new Color(.02f, .04f, .06f, .78f);
            var panel = new GameObject("Main hand", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup));
            var panelRect = (RectTransform)panel.transform;
            panelRect.SetParent(backdropRect, false);
            panelRect.sizeDelta = new Vector2(440, 190 + _weapons.Length * 58 + (_source.OffersTrialUpgrade ? 58 : 0));
            panel.GetComponent<Image>().color = PanelColor;
            var layout = panel.GetComponent<VerticalLayoutGroup>();
            layout.padding = new RectOffset(26, 26, 20, 20);
            layout.spacing = 10;
            layout.childForceExpandHeight = false;
            Label(panelRect, "战前配装 · 主手", 28, 38);
            _buttons = new Button[_weapons.Length];
            for (int i = 0; i < _buttons.Length; i++)
            {
                int index = i;
                var weapon = _weapons[i];
                string growth = weapon.GrowthAttribute == AttackGrowthAttribute.Strength ? "力量成长" : "敏捷成长";
                _buttons[i] = MakeButton(panelRect, weapon.DisplayName + "    ·    " + growth, () => Select(index));
            }
            _status = Label(panelRect, "", 16, 30);
            if (_source.OffersTrialUpgrade)
            {
                var choices = System.Enum.GetValues(typeof(BattleGrowthChoice)).Cast<BattleGrowthChoice>()
                    .Where(_source.CanChooseGrowth).ToArray();
                int index = 0;
                Button growthButton = null;
                string GrowthLabel() => "试玩升级 1 点　" + choices[index] + "　›";
                growthButton = MakeButton(panelRect, GrowthLabel(), () => {
                    index = (index + 1) % choices.Length;
                    _source.TryChooseGrowth(choices[index]);
                    growthButton.GetComponentInChildren<TMP_Text>().text = GrowthLabel();
                });
            }
            var start = MakeButton(panelRect, "开始战斗", StartBattle);
            start.name = "Start equipped battle";
            start.image.color = Accent;
            Select(Mathf.Max(0, System.Array.IndexOf(_weapons, _source.DefaultPlayerMainHand)));
            EventSystem.current?.SetSelectedGameObject(_buttons[_selected].gameObject);
        }

        private void Select(int index)
        {
            _selected = index;
            for (int i = 0; i < _buttons.Length; i++) _buttons[i].image.color = i == index ? Accent : OptionColor;
            _status.text = "已选择 " + _weapons[index].DisplayName;
        }

        private void StartBattle()
        {
            if (!_source.TrySetPlayerMainHand(_weapons[_selected])) { _status.text = "当前无法给玩家装备武器"; return; }
            if (!_battle.StartBattle(BattleRuntimeMode.New)) { _status.text = _source.LastConfigurationError ?? _battle.StartupRejection; return; }
            Close();
        }

        private void LateUpdate()
        {
            if (_screen != null && _battle.BattleCreated) Close();
        }

        private void Close()
        {
            _screen.SetActive(false);
            Destroy(_screen);
            _screen = null;
        }

        private void OnDestroy()
        {
            if (_screen != null) Destroy(_screen);
            if (_dynamicFont != null) Destroy(_dynamicFont);
        }

        private TMP_Text Label(Transform parent, string text, float size, float height = 0)
        {
            var label = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI));
            label.transform.SetParent(parent, false);
            if (height > 0) label.AddComponent<LayoutElement>().preferredHeight = height;
            var field = label.GetComponent<TextMeshProUGUI>();
            if (_dynamicFont != null) field.font = _dynamicFont;
            field.fontSize = size;
            field.alignment = TextAlignmentOptions.MidlineLeft;
            field.raycastTarget = false;
            field.text = text;
            return field;
        }

        private Button MakeButton(Transform parent, string text, UnityEngine.Events.UnityAction click)
        {
            var item = new GameObject(text, typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            item.transform.SetParent(parent, false);
            item.GetComponent<LayoutElement>().preferredHeight = 48;
            var button = item.GetComponent<Button>();
            button.targetGraphic = item.GetComponent<Image>();
            button.image.color = OptionColor;
            Stretch(Label(item.transform, text, 20).rectTransform, 14);
            button.onClick.AddListener(click);
            return button;
        }

        private static void Stretch(RectTransform rect, float padding)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.one * padding;
            rect.offsetMax = -rect.offsetMin;
        }
    }
}
