using System;
using System.Collections.Generic;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using UnityEngine;

namespace ProjectHero.UnityView
{
    // Resolve the actual final action set, including pre-battle overrides. Index
    // -1 is the native weapon of the model. No gameplay data is rewritten.
    internal sealed class CombatAttackLoadout
    {
        private readonly Dictionary<string, (int Slot, AttackPayloadSpec Attack)> _attacks = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Id, int Facing), float> _depths = new();
        public int Initial { get; private set; } = -1;
        public MeshFilter Socket { get; private set; }
        public bool TryResolve(string id, int facing, GridView grid, out int index, out float depth)
        {
            index = -1;
            depth = float.PositiveInfinity;
            if (!_attacks.TryGetValue(id, out var entry)) return false;
            index = entry.Slot;
            if (!grid || (uint)facing >= 12) return true;
            var key = (id, facing);
            if (_depths.TryGetValue(key, out depth)) return true;

            // ResolveCells supplies the actual triangle vertices used by the overlay.
            var origin = grid.GridToWorld(default);
            var forward = grid.transform.rotation * Quaternion.Euler(0, -30 * facing, 0) * Vector3.right;
            depth = 0;
            foreach (var point in VolumeFootprint.ResolveCells(entry.Attack.Pattern.Directions, default, (GridDirection)facing))
                depth = Mathf.Max(depth, Vector3.Dot(grid.GridToWorld(point) - origin, forward));
            if (depth <= 0) depth = float.PositiveInfinity;
            _depths.Add(key, depth);
            return true;
        }

        public static string Build(BattleDefinition definition, string unitId, CombatAnimationProfile profile,
            Animator animator, out CombatAttackLoadout result)
        {
            result = null;
            if (definition == null || !profile) return null;
            var unit = definition.FindUnit(new UnitDefinitionId(unitId));
            var set = unit == null ? null : definition.FindActionSet(unit.ActionSetId);
            if (set?.ActionSpecIds == null) return "VIEW_ATTACK_SET_MISSING|" + unitId;
            if (!animator || !profile.Ready) return "VIEW_ANIMATOR_INCOMPLETE|" + unitId;
            var slots = new Dictionary<string, int>(StringComparer.Ordinal);
            var bindings = profile.Weapons ?? Array.Empty<CombatAnimationProfile.WeaponBinding>();
            for (int i = -1; i < bindings.Length; i++)
            {
                var ids = i < 0 ? profile.DefaultAttacks : bindings[i].Attacks;
                if (ids == null || ids.Length == 0) continue;
                foreach (var id in ids)
                {
                    if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("action.", StringComparison.Ordinal)
                        || id.Length <= 7 || id.IndexOf('.', 7) >= 0) return "VIEW_ATTACK_ID_INVALID|" + unitId + "|" + id;
                    if (!slots.TryAdd(id, i)) return "VIEW_ATTACK_MAPPING_DUPLICATE|" + unitId + "|" + id;
                }
            }
            var loadout = new CombatAttackLoadout();
            foreach (var id in set.ActionSpecIds)
            {
                var spec = definition.FindAction(id);
                if (spec == null) return "VIEW_ACTION_MISSING|" + unitId + "|" + id.Value;
                if (spec.Payload is not AttackPayloadSpec attack) continue;
                int end = id.Value.Length > 7 ? id.Value.IndexOf('.', 7) : -1;
                string key = end < 0 ? id.Value : id.Value.Substring(0, end);
                if (!slots.TryGetValue(key, out int index)) return "VIEW_ATTACK_UNMAPPED|" + unitId + "|" + id.Value;
                if (index >= 0)
                {
                    var binding = bindings[index];
                    if (!binding.Mesh || !binding.Motion || !binding.Motion.Ready || binding.Motion.Style == CombatAnimationProfile.WeaponStyle.Default
                        || binding.Materials == null || binding.Materials.Length != binding.Mesh.subMeshCount
                        || Array.Exists(binding.Materials, m => !m))
                        return "VIEW_ATTACK_WEAPON_INVALID|" + unitId + "|" + key;
                    string node = binding.MeshNode;
                    var sockets = Array.FindAll(animator.GetComponentsInChildren<MeshFilter>(true), f => f.name == node);
                    if (sockets.Length != 1 || !sockets[0].sharedMesh || !sockets[0].TryGetComponent<MeshRenderer>(out _))
                        return "VIEW_WEAPON_SOCKET_INVALID|" + unitId + "|" + node;
                    if (loadout.Socket && loadout.Socket != sockets[0]) return "VIEW_WEAPON_SOCKET_CONFLICT|" + unitId + "|" + node;
                    if (!loadout.Socket)
                    {
                        var names = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var bone in animator.GetComponentsInChildren<Transform>(true)) names.Add(bone.name);
                        foreach (string bone in new[] { "Body", "Abdomen", "Head" })
                            if (!names.Contains(bone)) return "VIEW_ATTACK_BONE_MISSING|" + unitId + "|" + bone;
                    }
                    loadout.Socket = sockets[0];
                }
                if (loadout._attacks.Count == 0 || index == -1) loadout.Initial = index;
                loadout._attacks[id.Value] = (index, attack);
            }
            result = loadout;
            return null;
        }
    }
}
