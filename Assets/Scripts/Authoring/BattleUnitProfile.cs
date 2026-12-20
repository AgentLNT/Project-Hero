using System;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Factions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using UnityEngine;

namespace ProjectHero.Authoring
{
    [CreateAssetMenu(menuName = "Project Hero/Battle Unit")]
    public sealed class BattleUnitProfile : ScriptableObject
    {
        public string DefinitionId = "unit.wall.stone";
        public UnitKind Kind = UnitKind.Wall;
        public UnitControl Control = UnitControl.Passive;
        [Tooltip("从共享单位体积中选择形状。")]
        public ProjectHero.Core.Grid.UnitVolume CustomVolume;
        [Tooltip("按此单位的体积选择技能集中的动作库。")]
        public BattleSkillSetProfile SkillSet;
        [Tooltip("单位进入战斗时默认装备的主手武器。")]
        public WeaponBattleProfile MainHand;
        [Range(1, 5)] public int Strength = 1;
        [Range(1, 5)] public int Agility = 1;
        [Range(1, 5)] public int Constitution = 1;
        public InitiativeTemperament Temperament = InitiativeTemperament.从容;
        [Min(0)] public int InitiativeTraining;
        [Tooltip("场景中的视觉模型。")]
        public GameObject VisualPrefab;
        public string VolumeId = "unit_volume.hex.radius_1";
        [Tooltip("未配置技能集时使用的旧动作集 ID。")]
        public string ActionSetId = LegacyIdMigrationManifest.ActionSetRadius1;
        [Min(0.01f)] public float HitPoints = 5000f;
        [Min(0.01f)] public float ImpactResistance = 5000f;
        [Min(0)] public float ActionSpeed = 20f;
        [Min(0)] public float MoveSpeed = 20f;

        private VolumeIdMigration RegisteredVolume => CustomVolume == null ? null
            : LegacyIdMigrationManifest.FindVolume(LegacyAssetResolver.ResolveGuid(CustomVolume));

        public UnitDefinition BuildDefinition()
        {
            string volumeId = CustomVolume == null ? VolumeId
                : BattleSkillSetProfile.ResolveVolumeId(CustomVolume);
            return new UnitDefinition(new UnitDefinitionId(DefinitionId), 1f, 1f, ActionSpeed, MoveSpeed,
                null, HitPoints,
                Control == UnitControl.Passive || SkillSet != null ? default : new ActionSetId(ActionSetId),
                new VolumeSpecId(volumeId))
            {
                Traits = new UnitTraits(Kind, Control),
                ScalarControlResistanceUnits = MomentumQuantizer.QuantizeLegacyMomentumUnits(ImpactResistance)
            };
        }

        internal VolumeSpec BuildCustomVolume() => CustomVolume == null || RegisteredVolume != null ? null
            : Compatibility.LegacyGridDefinitionConverter.ConvertVolume(CustomVolume.ConfigurationId, CustomVolume);
    }

    public sealed class BattleUnitPlacement
    {
        public BattleUnitPlacement(EncounterSlotId slotId, UnitDefinition unit, GridPoint position,
            GridDirection facing, FactionId factionId = default, ControllerId controllerId = default, VolumeSpec volume = null,
            BattleSkillSetProfile skillSet = null, WeaponBattleProfile mainHand = null, CombatAttributesV05 weaponAttributes = null)
        {
            SlotId = slotId;
            Unit = unit;
            Position = position;
            Facing = facing;
            FactionId = factionId;
            ControllerId = controllerId;
            Volume = volume;
            SkillSet = skillSet;
            MainHand = mainHand;
            WeaponAttributes = weaponAttributes;
        }

        public EncounterSlotId SlotId { get; }
        public UnitDefinition Unit { get; }
        public GridPoint Position { get; }
        public GridDirection Facing { get; }
        public FactionId FactionId { get; }
        public ControllerId ControllerId { get; }
        public VolumeSpec Volume { get; }
        public BattleSkillSetProfile SkillSet { get; }
        public WeaponBattleProfile MainHand { get; }
        public CombatAttributesV05 WeaponAttributes { get; }
    }

    public enum InitiativeTemperament { 迟缓 = 1, 审慎, 从容, 果决, 急躁 }
    public enum BattleGrowthChoice { 保留, 力量, 敏捷, 体魄, 先攻 }
    public enum BattleUnitController { None, Player, EnemyAi }
    public enum BattleUnitFaction { Hero, Monster }

    [Serializable]
    public class BattleUnitScenePlacement
    {
        public string SlotId;
        public BattleUnitProfile Profile;
        public Vector2Int Position;
        public GridDirection Facing = GridDirection.East;
        public BattleUnitFaction Faction;
        public BattleUnitController Controller;

        public BattleUnitPlacement Read(WeaponBattleProfile mainHandOverride = null, BattleGrowthChoice growth = BattleGrowthChoice.保留)
            => new(new EncounterSlotId(SlotId), Profile == null ? null : Profile.BuildDefinition(),
                new GridPoint(Position.x, Position.y), Facing,
                Faction == BattleUnitFaction.Monster ? FactionIds.Monster : FactionIds.Hero,
                Controller switch
                {
                    BattleUnitController.Player => new ControllerId(LegacyIdMigrationManifest.ControllerPlayer),
                    BattleUnitController.EnemyAi => new ControllerId(LegacyIdMigrationManifest.ControllerEnemyAi),
                    _ => default
                }, Profile == null ? null : Profile.BuildCustomVolume(), Profile == null ? null : Profile.SkillSet,
                mainHandOverride != null ? mainHandOverride : Profile?.MainHand,
                Profile == null ? null : new CombatAttributesV05(Profile.Strength + (growth == BattleGrowthChoice.力量 ? 1 : 0),
                    Profile.Agility + (growth == BattleGrowthChoice.敏捷 ? 1 : 0),
                    Profile.Constitution + (growth == BattleGrowthChoice.体魄 ? 1 : 0)));
    }
}
