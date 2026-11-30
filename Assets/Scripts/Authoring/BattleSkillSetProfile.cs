using System;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Core.Actions;
using ProjectHero.Core.Grid;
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

        [Tooltip("技能集的稳定 ID，使用小写英文字母、数字和下划线。")]
        public string ConfigurationId;
        [Tooltip("为每种支持的单位体积指定一份动作库。")]
        public VolumeVariant[] Variants = Array.Empty<VolumeVariant>();

        internal static string ResolveVolumeId(UnitVolume volume) =>
            LegacyIdMigrationManifest.FindVolume(LegacyAssetResolver.ResolveGuid(volume))?.FinalVolumeSpecId
            ?? volume.ConfigurationId;
    }
}
