using System;
using System.Collections.Generic;
using System.Linq;
using ProjectHero.Authoring.Compatibility;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Core.Actions;
using ProjectHero.Logic;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Factions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ActionType = ProjectHero.Logic.Actions.ActionType;
using LegacyActionType = ProjectHero.Core.Actions.ActionType;

namespace ProjectHero.Authoring
{
    public static partial class BattleDefinitionBuilder
    {
        private static ActionSetId BuildAuthoredSkillSet(BattleDefinition source, BattleUnitPlacement placement,
            IReadOnlyDictionary<string, VolumeSpec> volumes, IDictionary<string, BattleSkillSetProfile> profiles,
            IDictionary<string, ActionSetDefinition> sets, IDictionary<string, ActionSpec> actions,
            IDictionary<string, AttackPatternSpec> patterns, DefinitionErrorCollector errors)
        {
            var profile = placement.SkillSet;
            var unit = placement.Unit;
            string origin = placement.SlotId.Value;
            string profileId = profile.ConfigurationId;
            if (unit.Traits.Control == UnitControl.Passive || !IsSkillIdSegment(profileId))
            {
                errors.Add("SKILL_SET_PROFILE_INVALID", profileId, origin);
                return default;
            }
            if (profiles.TryGetValue(profileId, out var existingProfile) && existingProfile != profile)
            {
                errors.Add("SKILL_SET_PROFILE_ID_DUPLICATE", profileId, origin);
                return default;
            }
            profiles[profileId] = profile;

            string volumeId = unit.VolumeSpecId.Value;
            var setId = new ActionSetId($"action_set.authored.{profileId}.{volumeId}");
            if (sets.ContainsKey(setId.Value)) return setId;
            if (source.FindActionSet(setId) != null)
            {
                errors.Add("SKILL_SET_ID_DUPLICATE", setId.Value, origin);
                return default;
            }
            BattleSkillSetProfile.VolumeVariant selected = null;
            var variantIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var variant in profile.Variants ?? Array.Empty<BattleSkillSetProfile.VolumeVariant>())
            {
                string id = variant?.Volume != null ? BattleSkillSetProfile.ResolveVolumeId(variant.Volume) : null;
                if (!DefinitionIdValidation.IsValidFormat(id) || !variantIds.Add(id) || variant.Actions == null)
                {
                    errors.Add("SKILL_SET_VOLUME_VARIANT_INVALID", $"{profileId}: {id}", origin);
                    continue;
                }
                if (id == volumeId) selected = variant;
            }
            if (selected == null || !volumes.TryGetValue(volumeId ?? string.Empty, out var volume))
            {
                errors.Add("SKILL_SET_VOLUME_VARIANT_MISSING", $"{profileId}: {volumeId}", origin);
                return default;
            }
            try
            {
                if (!SameVolume(volume, LegacyGridDefinitionConverter.ConvertVolume(volumeId, selected.Volume)))
                {
                    errors.Add("SKILL_SET_VOLUME_GEOMETRY_MISMATCH", volumeId, origin);
                    return default;
                }
            }
            catch (LogicDefinitionException ex)
            {
                errors.Add(ex.ErrorCode, ex.Message, origin);
                return default;
            }

            var library = selected.Actions;
            string libraryGuid = LegacyAssetResolver.ResolveGuid(library);
            string registeredVolume = LegacyIdMigrationManifest.FinalVolumeSpecIdForLibrary(libraryGuid);
            if (registeredVolume != null && registeredVolume != volumeId)
            {
                errors.Add("SKILL_SET_LIBRARY_VOLUME_MISMATCH", $"{library.name}: {registeredVolume} / {volumeId}", origin);
                return default;
            }
            if (library.Actions == null || library.Actions.Count == 0)
            {
                errors.Add("SKILL_SET_LIBRARY_EMPTY", library.name, origin);
                return default;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var attackIds = new List<ActionSpecId>();
            foreach (var entry in library.Actions)
            {
                if (string.IsNullOrEmpty(entry?.ID) || !seen.Add(entry.ID)
                    || entry.Data?.Type != LegacyActionType.Attack || entry.Data.Pattern == null)
                {
                    errors.Add("SKILL_SET_ATTACK_INVALID", entry?.ID, origin);
                    continue;
                }
                var attack = entry.Data.Pattern;
                var migrated = LegacyIdMigrationManifest.FindAction(libraryGuid, entry.ID);
                bool legacyPattern = migrated != null && LegacyAssetResolver.ResolveGuid(attack) == migrated.PatternAssetGuid;
                if (attack.AuthoringVolume != selected.Volume && (attack.AuthoringVolume != null || !legacyPattern))
                {
                    errors.Add("SKILL_SET_ATTACK_VOLUME_MISMATCH", $"{entry.ID}: {volumeId}", origin);
                    continue;
                }
                if (legacyPattern)
                {
                    var id = new ActionSpecId(migrated.FinalActionSpecId);
                    if (source.FindAction(id)?.Type == ActionType.Attack) attackIds.Add(id);
                    else errors.Add("SKILL_SET_ATTACK_INVALID", id.Value, origin);
                    continue;
                }
                if (!IsSkillIdSegment(entry.ID) || entry.DisplacementDirectionOffset is < -11 or > 11)
                {
                    errors.Add("SKILL_SET_ATTACK_INVALID", entry.ID, origin);
                    continue;
                }

                string actionId = $"action.{entry.ID}.authored.{profileId}.{volumeId}";
                string patternId = $"pattern.{entry.ID}.authored.{profileId}.{volumeId}";
                if (source.FindAction(new ActionSpecId(actionId)) != null || actions.ContainsKey(actionId)
                    || source.AttackPatterns.Any(pattern => pattern.AttackPatternId.Value == patternId) || patterns.ContainsKey(patternId))
                {
                    errors.Add("SKILL_SET_ATTACK_ID_DUPLICATE", actionId, origin);
                    continue;
                }
                var spec = BuildSkillAttack(entry, actionId, patternId, source.Rules, errors, origin);
                if (spec == null) continue;
                actions.Add(actionId, spec);
                patterns.Add(patternId, ((AttackPayloadSpec)spec.Payload).Pattern);
                attackIds.Add(spec.ActionSpecId);
            }

            sets.Add(setId.Value, BattleDefinitionAssembler.BuildActionSet(setId.Value, attackIds));
            return setId;
        }

        private static ActionSpec BuildSkillAttack(ActionLibrarySO.ActionEntry entry, string actionId, string patternId,
            BattleRules rules, DefinitionErrorCollector errors, string origin)
        {
            try
            {
                var pattern = LegacyGridDefinitionConverter.ConvertPattern(patternId, entry.Data.Pattern);
                var spec = LegacyTypeConversion.BuildAttackSpec(actionId, entry.Data, pattern, TargetRelationMask.Hostile, rules);
                var payload = (AttackPayloadSpec)spec.Payload;
                var impact = entry.Impact == 0
                    ? MomentumQuantizer.QuantizeMomentumUnits(1f, 1f, payload.ForceMultiplier, payload.ImpactProfileId)
                    : MomentumQuantizer.QuantizeLegacyMomentumUnits(entry.Impact);
                spec = spec with
                {
                    Payload = payload with
                    {
                        ScalarImpactUnits = impact,
                        ControlEffects = entry.ControlEffects,
                        MomentumDirectionOffsetSteps = (entry.ControlEffects & AttackControlEffects.Displacement) != 0
                            ? entry.DisplacementDirectionOffset : 0
                    }
                };
                string error = ActionDefinitionValidation.ValidateActionSpec(spec, rules, null, null);
                if (error == null) return spec;
                errors.Add(error, entry.ID, origin);
            }
            catch (LogicDefinitionException ex)
            {
                errors.Add(ex.ErrorCode, ex.Message, $"{origin}/{entry.ID}");
            }
            return null;
        }

        private static bool IsSkillIdSegment(string id) => DefinitionIdValidation.IsValidFormat(id) && !id.Contains('.');
    }
}
