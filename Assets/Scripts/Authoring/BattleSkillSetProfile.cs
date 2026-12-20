using System;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Core.Actions;
using ProjectHero.Core.Grid;
using ProjectHero.Logic.Combat;
using UnityEngine;

namespace ProjectHero.Authoring
{
    [CreateAssetMenu(menuName = "Project Hero/Battle Skill Set")]
    public sealed class BattleSkillSetProfile : ScriptableObject
    {
        [Serializable]
        public sealed class VolumeVariant
        {
            public UnitVolume Volume;
            public ActionLibrarySO Actions;
        }

        [Serializable]
        public sealed class SmallValueTechnique
        {
            public string ActionId;
            public PhysicalRecipe Recipe;
            [Min(1)] public int BaseStrengthQ10 = 1024;
            public AttackGrowthAttribute GrowthAttribute;
        }

        [Tooltip("技能集的稳定 ID，使用小写英文字母、数字和下划线。")]
        public string ConfigurationId;
        [Tooltip("为每种支持的单位体积指定一份动作库。")]
        public VolumeVariant[] Variants = Array.Empty<VolumeVariant>();
        [Tooltip("小数值战斗的基础招式。各体积共用强度，范围与控制读取对应动作库。")]
        public SmallValueTechnique[] SmallValueTechniques = Array.Empty<SmallValueTechnique>();

        internal static string ResolveVolumeId(UnitVolume volume) =>
            LegacyIdMigrationManifest.FindVolume(LegacyAssetResolver.ResolveGuid(volume))?.FinalVolumeSpecId
            ?? volume.ConfigurationId;
    }
}
