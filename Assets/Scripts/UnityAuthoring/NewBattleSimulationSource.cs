using System;
using System.Collections.Generic;
using System.Linq;
using ProjectHero.Authoring;
using ProjectHero.Authoring.Compatibility;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Core.Compatibility.Runtime;
using ProjectHero.Logic;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.UnityView;
using UnityEngine;

namespace ProjectHero.Core.Compatibility.Authoring
{
    [Serializable]
    public sealed class BattleUnitSceneSlot : BattleUnitScenePlacement
    {
        [Tooltip("场景中预先摆放的单位视图。留空时使用 Battle Unit 的 Visual Prefab。")]
        public CombatUnitView SceneView;
        [Tooltip("仅替换这个场景位置的主手武器。留空时沿用单位配置。")]
        public WeaponBattleProfile MainHandOverride;
    }

    /// <summary>Neutral authoring host. Uses authored values and shared configuration assets, never Legacy units or clocks.</summary>
    public sealed class NewBattleSimulationSource : MonoBehaviour, IBattleSimulationSource
    {
        [Serializable] private sealed class UnitStats
        {
            public float strength, dexterity, constitution, armorWeight, armorDefense, magicResistance;
            public bool isExhausted;
            public UnitStats(LegacyUnitStatInputs value)
            {
                strength = value.Strength; dexterity = value.Dexterity; constitution = value.Constitution;
                armorWeight = value.ArmorWeight; armorDefense = value.ArmorDefense;
                magicResistance = value.MagicResistance; isExhausted = value.IsExhausted;
            }
            public LegacyUnitStatInputs Read() => new LegacyUnitStatInputs(strength, dexterity, constitution,
                armorWeight, armorDefense, magicResistance, isExhausted);
        }
        private static readonly LegacyUnitStatInputs HistoricalSampleStats = new(10, 10, 10, 10, 0, 0, false);
        [SerializeField, HideInInspector] private UnitStats _heroStats;
        [SerializeField, HideInInspector] private UnitStats _enemyStats;
        [SerializeField] private long _initialRngSeed;
        [SerializeField] private int _initialMetaResource;
        [SerializeField, Min(0)] private int _formationRadius;
        [SerializeField] private bool _offerTrialUpgrade;
        private BattleGrowthChoice _growthChoice;
        public bool OffersTrialUpgrade => _offerTrialUpgrade;
        public bool CanChooseGrowth(BattleGrowthChoice choice)
        {
            var hero = PlayerSlot()?.Profile;
            if (!_offerTrialUpgrade || hero == null) return false;
            return choice switch {
                BattleGrowthChoice.力量 => hero.Strength < 5, BattleGrowthChoice.敏捷 => hero.Agility < 5,
                BattleGrowthChoice.体魄 => hero.Constitution < 5, BattleGrowthChoice.先攻 or BattleGrowthChoice.保留 => true,
                _ => false };
        }
        public bool TryChooseGrowth(BattleGrowthChoice choice)
        {
            if (!CanChooseGrowth(choice) || GetComponent<BattleRuntimeBootstrap>()?.BattleCreated == true) return false;
            _growthChoice = choice;
            _seed = null; _error = null; _built = false;
            return true;
        }
        [SerializeField] private bool _enableWallImpact;
        [SerializeField] private bool _useHealthThresholdAdrenaline;
        [SerializeField] private bool _useExplicitControlEffects;
        [SerializeField, Tooltip("历史定义的节奏档。启用出场名单后，当前单位的生命和速度来自 Battle Unit。")]
        private BattleDefinitionBuilder.MainBattleTempo _tempo;
        [SerializeField] private bool _useUtilityEnemyAi;
        [SerializeField] private bool _useScalarImpact;
        [SerializeField, Tooltip("用 v0.5 强度配方和主属性构建出场战斗员。与标量冲击及完整出场名单一起使用。")]
        private bool _useSmallCombatValues;
        [SerializeField, Range(0, 1000)] private int _wallDamagePermille = 1000;
        [SerializeField] private WeaponBattleProfile _heroWeapon;
        [SerializeField] private WeaponBattleProfile _enemyWeapon;
        [SerializeField, HideInInspector] private Vector2Int[] _staticWallCells = Array.Empty<Vector2Int>();
        [SerializeField, Tooltip("用 Authored Units 定义完整的出场名单。主场景需要保留 hero 和 enemy 两个槽位。")]
        private bool _useAuthoredRoster;
        [SerializeField] private BattleUnitSceneSlot[] _authoredUnits = Array.Empty<BattleUnitSceneSlot>();
        [SerializeField, Tooltip("将此网格下启用的 BattleObstacle 预制体按实际摆放位置加入战场。")]
        private GridView _obstacleGrid;
        private BattleSimulationSeed _seed;
        private string _error;
        private bool _built;
        private WeaponBattleProfile _playerMainHand;
        public string SourceName => nameof(NewBattleSimulationSource);
        public string LastConfigurationError { get { Build(); return _error; } }
        public WeaponBattleProfile DefaultPlayerMainHand => PlayerSlot()?.MainHandOverride ?? PlayerSlot()?.Profile.MainHand;

        public void Configure(LegacyUnitStatInputs hero, LegacyUnitStatInputs enemy, ulong rngSeed, int metaResource)
        {
            if (_built) throw new InvalidOperationException("NEW_SOURCE_ALREADY_BUILT");
            _heroStats = new UnitStats(hero); _enemyStats = new UnitStats(enemy);
            _initialRngSeed = unchecked((long)rngSeed); _initialMetaResource = metaResource;
        }
        public BattleSimulationSeed BuildSeed() { Build(); return _seed; }

        public bool TrySetPlayerMainHand(WeaponBattleProfile weapon)
        {
            if (weapon == null || GetComponent<BattleRuntimeBootstrap>()?.BattleCreated == true || PlayerSlot() == null) return false;
            _playerMainHand = weapon;
            _seed = null;
            _error = null;
            _built = false;
            return true;
        }

        private BattleUnitSceneSlot PlayerSlot() => _authoredUnits?.FirstOrDefault(slot => slot?.SlotId == LegacyIdMigrationManifest.SlotHero
            && slot.Controller == BattleUnitController.Player && slot.Profile != null);

        private void Build()
        {
            if (_built) return;
            _built = true;
            if (!_useAuthoredRoster && (_heroStats == null || _enemyStats == null))
            { _error = "NEW_SOURCE_AUTHORED_STATS_MISSING"; return; }
            var inputs = new BattleRuntimeInputs(unchecked((ulong)_initialRngSeed), _initialMetaResource);
            _error = inputs.Validate(); if (_error != null) return;
            try
            {
                var roster = _authoredUnits ?? Array.Empty<BattleUnitSceneSlot>();
                if (_obstacleGrid != null)
                    roster = roster.Concat(_obstacleGrid.GetComponentsInChildren<BattleObstacle>()
                        .Where(obstacle => obstacle.isActiveAndEnabled)
                        .Select(obstacle => obstacle.Read(_obstacleGrid))).ToArray();
                if (_useAuthoredRoster && (!HasSlot(roster, LegacyIdMigrationManifest.SlotHero)
                    || !HasSlot(roster, LegacyIdMigrationManifest.SlotEnemy)))
                { _error = "NEW_SOURCE_AUTHORED_ROSTER_MISSING_SLOT|hero|enemy"; return; }
                if (_useSmallCombatValues && (!_useAuthoredRoster || !_useScalarImpact))
                { _error = "NEW_SOURCE_SMALL_COMBAT_REQUIRES_SCALAR_ROSTER"; return; }

                var units = new LegacyBattleUnitSource(
                    _heroStats?.Read() ?? HistoricalSampleStats, _enemyStats?.Read() ?? HistoricalSampleStats,
                    "Historical sample values for the compatibility definition");
                var walls = Array.ConvertAll(_staticWallCells, p => new GridPoint(p.x, p.y));
                BattleDefinitionBuildResult result;
                if (_useScalarImpact)
                    result = BattleDefinitionBuilder.BuildScalarImpactBattleDefinition(units, walls, _tempo,
                        new ScalarImpactRules(WallDamagePermille: _wallDamagePermille),
                        _heroWeapon, _enemyWeapon, new CombatAttributesV05());
                else if (_useHealthThresholdAdrenaline)
                    result = BattleDefinitionBuilder.BuildThresholdAdrenalineBattleDefinition(units, _enableWallImpact, walls,
                        _useExplicitControlEffects, _tempo);
                else if (_enableWallImpact)
                    result = BattleDefinitionBuilder.BuildWallImpactBattleDefinition(units, walls);
                else
                    result = BattleDefinitionBuilder.BuildMainBattleDefinition(units);
                if (!result.Succeeded) { _error = "NEW_SOURCE_DEFINITION_INVALID|" + string.Join(",", result.ErrorCodes()); return; }
                var encounterId = new EncounterDefinitionId(LegacyIdMigrationManifest.MainEncounterId);
                var definition = _useUtilityEnemyAi ? BattleDefinitionBuilder.WithProductionEnemyAi(result.Definition) : result.Definition;
                var placements = Array.ConvertAll(roster, slot => slot?.Read(slot.SlotId == LegacyIdMigrationManifest.SlotHero
                    ? _playerMainHand ?? slot.MainHandOverride : slot.MainHandOverride,
                    slot.SlotId == LegacyIdMigrationManifest.SlotHero ? _growthChoice : BattleGrowthChoice.保留));
                if (placements.Length > 0)
                {
                    var authored = BattleDefinitionBuilder.WithAuthoredUnits(definition, encounterId, placements,
                        _useAuthoredRoster, _useSmallCombatValues);
                    if (!authored.Succeeded) { _error = "NEW_SOURCE_UNIT_INVALID|" + string.Join(",", authored.ErrorKeys()); return; }
                    definition = authored.Definition;
                    if (_useSmallCombatValues)
                    {
                        // Rebuild the previous authored scene so its recordings can still match the former roster and loadout.
                        var historical = BattleDefinitionBuilder.BuildThresholdAdrenalineBattleDefinition(
                            units, _enableWallImpact, walls, _useExplicitControlEffects, _tempo);
                        if (historical.Succeeded)
                        {
                            var historicalDefinition = _useUtilityEnemyAi
                                ? BattleDefinitionBuilder.WithProductionEnemyAi(historical.Definition) : historical.Definition;
                            var historicalRoster = BattleDefinitionBuilder.WithAuthoredUnits(
                                historicalDefinition, encounterId, placements, _useAuthoredRoster);
                            if (historicalRoster.Succeeded)
                                definition = AppendPriorDefinition(definition, historicalRoster.Definition);
                        }
                    }
                }
                if (_formationRadius > 0)
                    definition = BattleDefinitionBuilder.WithInitiativeRounds(definition, encounterId, _formationRadius,
                        roster.Where(s => s?.Profile != null).ToDictionary(s => s.SlotId, s => s.Profile),
                        _growthChoice == BattleGrowthChoice.先攻 ? new EncounterSlotId(LegacyIdMigrationManifest.SlotHero) : default);
                var visuals = new Dictionary<UnitDefinitionId, GameObject>();
                var sceneViews = new Dictionary<EncounterSlotId, CombatUnitView>();
                var slotDefinitions = definition.FindEncounter(encounterId).Slots.ToDictionary(slot => slot.SlotId.Value, slot => slot.DefinitionId);
                foreach (var slot in roster)
                {
                    var profile = slot?.Profile;
                    if (profile != null && profile.VisualPrefab != null)
                        visuals[slotDefinitions[slot.SlotId]] = profile.VisualPrefab;
                    if (slot?.SceneView != null)
                        sceneViews.Add(new EncounterSlotId(slot.SlotId), slot.SceneView);
                }
                _seed = new BattleSimulationSeed(definition, encounterId, inputs,
                    "Independent New authoring; explicit unit definitions", visuals, sceneViews);
                _error = _seed.Validate();
            }
            catch (Exception error) { _error = "NEW_SOURCE_BUILD_FAILED|" + error.GetType().Name + "|" + error.Message; }
        }

        private static bool HasSlot(BattleUnitSceneSlot[] roster, string slotId)
            => Array.Exists(roster, placement => placement?.SlotId == slotId && placement.Profile != null);

        private static BattleDefinition AppendPriorDefinition(BattleDefinition definition, BattleDefinition historical)
            => definition with
            {
                PriorReplayDefinition = definition.PriorReplayDefinition == null ? historical
                    : AppendPriorDefinition(definition.PriorReplayDefinition, historical)
            };
    }
}
