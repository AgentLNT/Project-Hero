using UnityEngine;

namespace ProjectHero.UnityView
{
    [CreateAssetMenu(menuName = "Project Hero/Combat Animation Profile")]
    public sealed class CombatAnimationProfile : ScriptableObject
    {
        public AnimationClip Idle, Attack, Run, Hit;
        public AnimationClip Guard, BlockRecoil, Roll, Death, Rise, Knockback;
        [Tooltip("Continuous forced fall. Frames 14, 23 and 40 mark travel, settling and recovery.")]
        public AnimationClip DrivenFall;
        [Tooltip("四向击退和击飞混合树。受击来源角度为正前方 0°，右侧 90°，背后 ±180°。")]
        public RuntimeAnimatorController DirectionalReactions;
        [HideInInspector] public Vector3 ReactionGrip;
        public enum WeaponStyle { Default, Spear, Hammer }
        public WeaponStyle Style;
        [Tooltip("攻击片段已包含重心转移、双手握持和跨步，不再叠加程序姿势。")]
        public bool FullBodyAttack;
        [Tooltip("原配武器节点，供单手剑的剑尖轨迹采样。留空时关闭。")]
        public string NativeWeaponNode;
        [Tooltip("Local point on the weapon mesh used by the attack trail.")]
        public Vector3 StrikePoint;
        [Tooltip("使用角色原武器的攻击模组 ID，例如 action.quick_slash。")]
        public string[] DefaultAttacks = System.Array.Empty<string>();
        [System.Serializable]
        public struct WeaponBinding
        {
            public string ConfigurationId;
            [Tooltip("切换到该武器与动作的攻击模组 ID。派生招式沿用基础 ID。")]
            public string[] Attacks;
            public string MeshNode;
            public Mesh Mesh;
            public Material[] Materials;
            public CombatAnimationProfile Motion;

            // The definition builder appends .equipped.<configuration>.rank_<n> to the unit ID.
            internal bool Matches(string definitionId) => !string.IsNullOrEmpty(ConfigurationId)
                && definitionId != null && definitionId.Contains(".equipped." + ConfigurationId + ".rank_")
                && Mesh && Motion && Motion.Ready && Materials != null && Materials.Length == Mesh.subMeshCount;
        }
        public WeaponBinding[] Weapons = System.Array.Empty<WeaponBinding>();
        [System.Serializable]
        public struct AttackVariant
        {
            public string ActionId;
            public AnimationClip Clip;
            [Range(0, 1)] public float Release;
            [Range(.01f, .99f)] public float Contact;

            internal bool Matches(string id) => Clip && !string.IsNullOrEmpty(ActionId)
                && (id == ActionId || (id != null && id.Length > ActionId.Length && id[ActionId.Length] == '.'
                    && id.StartsWith(ActionId, System.StringComparison.Ordinal)));
        }
        public AttackVariant[] Variants = System.Array.Empty<AttackVariant>();
        [Min(2)] public int RollTicks = 30;
        [Tooltip("Normalized frame where the weapon starts its forward swing.")]
        [Range(0, 1)] public float Release = .4f;
        [Tooltip("Normalized contact frame of the attack clip.")]
        [Range(.01f, .99f)] public float Contact = .55f;
        [Tooltip("Distance travelled per full run cycle at model scale 1.")]
        [Min(.01f)] public float Stride = 3.8f;
        [Min(1)] public int BlendTicks = 4;
        [Min(2)] public int HitTicks = 18;

        internal bool Ready => Idle && Attack && Run && Hit && Stride > 0 && BlendTicks > 0 && HitTicks > 1;

        internal static float WindupPhase(float elapsed, float windup, AttackVariant motion)
        {
            // Stretch preparation for slow attacks, but keep the final swing at least as fast as the clip.
            float contact = Mathf.Clamp(motion.Contact, .01f, .99f);
            float release = Mathf.Min(motion.Release, contact);
            float swing = (contact - release) * Mathf.Min(windup / contact,
                motion.Clip.length * Core.Compatibility.Runtime.UnityBattleDriver.TicksPerSecond);
            float start = windup - swing;
            if (elapsed < start) return Mathf.Lerp(0, release, elapsed / start);
            return swing > 0 ? Mathf.Lerp(release, contact, (elapsed - start) / swing) : contact;
        }
    }
}
