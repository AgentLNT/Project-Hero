using System;
using System.Collections.Generic;
using System.Linq;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Logic;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Damage;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Ids;

namespace ProjectHero.Authoring
{
    public static partial class BattleDefinitionBuilder
    {
        private static BattleDefinitionBuildResult WithMainHandEquipment(BattleDefinition source, EncounterDefinition encounter,
            IReadOnlyList<BattleUnitPlacement> placements, DefinitionErrorCollector errors, bool useSmallCombatValues)
        {
            var configured = placements.Where(placement => placement.MainHand != null
                || (useSmallCombatValues && placement.Unit.Traits.IsCombatant)).ToDictionary(placement => placement.SlotId);
            if (configured.Count == 0) return BattleDefinitionBuildResult.Success(source, null);

            var weapons = new Dictionary<string, WeaponBattleProfile>(StringComparer.Ordinal);
            var units = source.Units.ToDictionary(unit => unit.UnitDefinitionId);
            var sets = source.ActionSets.ToDictionary(set => set.ActionSetId);
            var actions = source.Actions.ToDictionary(action => action.ActionSpecId);
            var slots = encounter.Slots.ToArray();
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                if (!configured.TryGetValue(slot.SlotId, out var placement)) continue;
                var unit = units[slot.DefinitionId];
                var weapon = placement.MainHand;
                var attributes = placement.WeaponAttributes ?? new CombatAttributesV05();
                if (placement.SkillSet == null || attributes.Validate() != null || (weapon != null
                    && (!IsSkillIdSegment(weapon.ConfigurationId) || weapon.Techniques == null || weapon.Techniques.Length == 0
                        || !Enum.IsDefined(typeof(AttackGrowthAttribute), weapon.GrowthAttribute))))
                {
                    errors.Add("MAIN_HAND_CONFIG_INVALID", weapon?.name ?? unit.UnitDefinitionId.Value, slot.SlotId.Value);
                    continue;
                }
                if (weapon != null && weapons.TryGetValue(weapon.ConfigurationId, out var existingWeapon) && existingWeapon != weapon)
                {
                    errors.Add("MAIN_HAND_ID_DUPLICATE", weapon.ConfigurationId, slot.SlotId.Value);
                    continue;
                }
                if (weapon != null) weapons[weapon.ConfigurationId] = weapon;

                int rank = weapon?.GrowthAttribute == AttackGrowthAttribute.Strength ? attributes.Strength : attributes.Agility;
                string suffix = weapon == null ? $"small_values.str_{attributes.Strength}.agi_{attributes.Agility}"
                    : $"equipped.{weapon.ConfigurationId}.rank_{rank}";
                var setId = new ActionSetId($"action_set.{suffix}.{unit.ActionSetId.Value}");
                if (source.FindActionSet(setId) != null)
                {
                    errors.Add("MAIN_HAND_ID_DUPLICATE", setId.Value, slot.SlotId.Value);
                    continue;
                }
                if (!sets.ContainsKey(setId))
                {
                    var set = BuildMainHandActionSet(source, unit.ActionSetId, setId, placement, attributes, rank,
                        useSmallCombatValues, errors);
                    if (set == null) continue;
                    sets.Add(setId, BattleDefinitionAssembler.BuildActionSet(setId.Value, set.Select(action => action.ActionSpecId).ToArray()));
                    foreach (var action in set) actions.Add(action.ActionSpecId, action);
                }

                var unitId = new UnitDefinitionId($"{unit.UnitDefinitionId.Value}.{suffix}");
                var resolved = unit with { UnitDefinitionId = unitId, ActionSetId = setId };
                if (useSmallCombatValues && unit.Traits.IsCombatant)
                    resolved = resolved with
                    {
                        InitialHealth = attributes.MaximumHealth,
                        ScalarControlResistanceUnits = LegacyImpactUnits(attributes.StabilityQ10),
                        ActionSpeed = 20f,
                        MoveSpeed = attributes.MoveSpeed
                    };
                if (units.TryGetValue(unitId, out var previous) && previous != resolved)
                {
                    errors.Add("MAIN_HAND_ID_DUPLICATE", unitId.Value, slot.SlotId.Value);
                    continue;
                }
                units[unitId] = resolved;
                slots[i] = slot with { DefinitionId = unitId };
            }
            if (errors.HasErrors) return BattleDefinitionBuildResult.Failed(errors, null);

            var encounters = Array.AsReadOnly(source.Encounters.Select(value => value.EncounterId == encounter.EncounterId
                ? encounter with { Slots = Array.AsReadOnly(slots) } : value).ToArray());
            var used = new HashSet<UnitDefinitionId>(encounters.SelectMany(value => value.Slots).Select(slot => slot.DefinitionId));
            foreach (var value in encounters)
                if (value.DynamicSpawns != null) used.UnionWith(value.DynamicSpawns.Select(spawn => spawn.DefinitionId));
            foreach (var slot in encounter.Slots)
                if (configured.ContainsKey(slot.SlotId) && !used.Contains(slot.DefinitionId)) units.Remove(slot.DefinitionId);

            var orderedUnits = Array.AsReadOnly(units.Values.OrderBy(unit => unit.UnitDefinitionId.Value, StringComparer.Ordinal).ToArray());
            var orderedSets = Array.AsReadOnly(sets.Values.OrderBy(set => set.ActionSetId.Value, StringComparer.Ordinal).ToArray());
            var orderedActions = Array.AsReadOnly(actions.Values.OrderBy(action => action.ActionSpecId.Value, StringComparer.Ordinal).ToArray());
            return BattleDefinitionBuildResult.Success(WithPreviousScalarRules(source with
            {
                Units = orderedUnits, Actions = orderedActions, ActionSets = orderedSets, Encounters = encounters,
                PriorReplayDefinition = source,
                BattleDefinitionHashValue = BattleDefinitionHash.Compute(source.RulesVersion, source.TicksPerSecond,
                    LegacyIdMigrationManifest.LibraryVolumes.Count, source.Rules, source.ConcurrentAction, source.ReactionRules,
                    source.AdrenalineRules, source.FactionModel, source.DamageChannels, source.ImpactProfiles, orderedUnits,
                    orderedActions, source.AttackPatterns, source.Volumes, source.MovementPatterns, orderedSets,
                    source.StatusEffects, encounters, source.DefaultDynamicSpawnPolicy)
            }), null);
        }

        private static List<ActionSpec> BuildMainHandActionSet(BattleDefinition source, ActionSetId bodySetId,
            ActionSetId setId, BattleUnitPlacement placement, CombatAttributesV05 attributes, int rank,
            bool useSmallCombatValues, DefinitionErrorCollector errors)
        {
            var weapon = placement.MainHand;
            string origin = placement.SlotId.Value;
            var defaults = placement.SkillSet.SmallValueTechniques ?? Array.Empty<BattleSkillSetProfile.SmallValueTechnique>();
            var techniques = weapon == null
                ? defaults.Select(technique => (technique?.ActionId, technique?.BaseStrengthQ10 ?? 0,
                    technique?.Recipe ?? default, technique?.GrowthAttribute ?? default))
                : weapon.Techniques.Select(technique => (technique?.ActionId, technique?.BaseStrengthQ10 ?? -1,
                    technique?.Recipe ?? default, weapon.GrowthAttribute));
            var body = source.FindActionSet(bodySetId);
            var result = new List<ActionSpec>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, configuredStrength, configuredRecipe, growth) in techniques)
            {
                if (!IsSkillIdSegment(key) || !seen.Add(key) || configuredStrength < 0)
                {
                    errors.Add("MAIN_HAND_TECHNIQUE_INVALID", key, origin);
                    return null;
                }
                string prefix = "action." + key + ".";
                var matches = body.ActionSpecIds.Where(id => id.Value.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(source.FindAction).Where(action => action.Type == ActionType.Attack).ToArray();
                if (matches.Length != 1)
                {
                    errors.Add("MAIN_HAND_TECHNIQUE_VARIANT_MISSING_OR_AMBIGUOUS", key, origin);
                    return null;
                }
                var basis = matches[0];
                var attack = (AttackPayloadSpec)basis.Payload;
                try
                {
                    int strength = configuredStrength;
                    var recipe = configuredRecipe;
                    if (useSmallCombatValues && strength == 0)
                    {
                        var matchesById = defaults.Where(item => item?.ActionId == key).ToArray();
                        if (matchesById.Length != 1 || matchesById[0].BaseStrengthQ10 <= 0)
                            throw new LogicDefinitionException("SMALL_COMBAT_STRENGTH_REQUIRED");
                        strength = matchesById[0].BaseStrengthQ10;
                        recipe = matchesById[0].Recipe;
                    }
                    attack = GrowMainHandAttack(attack, recipe, strength, growth, attributes, rank);
                    string loadout = weapon == null ? "small_values" : "equipped";
                    var id = new ActionSpecId($"action.{key}.{loadout}.{setId.Value}");
                    var action = basis with { ActionSpecId = id, Payload = attack };
                    string error = ActionDefinitionValidation.ValidateActionSpec(action, source.Rules, null, null);
                    if (error != null || source.FindAction(id) != null)
                    {
                        errors.Add(error ?? "MAIN_HAND_ID_DUPLICATE", key, origin);
                        return null;
                    }
                    result.Add(action);
                }
                catch (LogicDefinitionException ex)
                {
                    errors.Add(ex.ErrorCode, key, origin);
                    return null;
                }
            }
            if (result.Count == 0)
            {
                errors.Add("SMALL_COMBAT_STRENGTH_REQUIRED", placement.SkillSet.ConfigurationId, origin);
                return null;
            }
            return result;
        }

        private static AttackPayloadSpec GrowMainHandAttack(AttackPayloadSpec attack, PhysicalRecipe recipe,
            int baseStrengthQ10, AttackGrowthAttribute growth, CombatAttributesV05 attributes, int rank)
        {
            if (baseStrengthQ10 > 0)
            {
                var strength = new AttackStrengthV05(recipe, baseStrengthQ10, growth);
                return attack with
                {
                    DamageComponents = Array.AsReadOnly(new[] { CombatValuesV05.Damage(attributes, strength) }),
                    ScalarImpactUnits = LegacyImpactUnits(CombatValuesV05.MomentumUnits(attributes, strength))
                };
            }
            if (!attack.ScalarImpactUnits.HasValue) throw new LogicDefinitionException("MAIN_HAND_IMPACT_MISSING");
            if (rank == 1) return attack;

            int Scale(int amount) => checked((int)TickQuantization.RoundHalfUpDivide((long)amount * (7 + rank), 8));
            return attack with
            {
                DamageComponents = Array.AsReadOnly(attack.DamageComponents.Select(damage => new DamageComponentSpec(damage.ChannelId,
                    Scale(MomentumQuantizer.QuantizeDamageQ10(damage.RawAmount)) / (float)MomentumQuantizer.HealthQ10PerLifePoint, damage.Tags)).ToArray()),
                ScalarImpactUnits = Scale(attack.ScalarImpactUnits.Value)
            };
        }
    }
}
