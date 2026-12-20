using System;
using System.Collections.Generic;
using System.Linq;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Definitions;
using ProjectHero.Logic.Encounter;
using ProjectHero.Logic.Factions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;

namespace ProjectHero.Authoring
{
    public static partial class BattleDefinitionBuilder
    {
        private static readonly FactionId EnvironmentFaction = new("environment");

        public static BattleDefinitionBuildResult WithAuthoredUnits(BattleDefinition source,
            EncounterDefinitionId encounterId, IReadOnlyList<BattleUnitPlacement> placements, bool replaceRoster = false,
            bool useSmallCombatValues = false)
        {
            if (placements == null || placements.Count == 0)
            {
                if (!replaceRoster) return BattleDefinitionBuildResult.Success(source, null);
                var missing = new DefinitionErrorCollector();
                missing.Add(DefinitionCodes.ENCOUNTER_EMPTY, "authored roster", encounterId.Value);
                return BattleDefinitionBuildResult.Failed(missing, null);
            }

            var errors = new DefinitionErrorCollector();
            var encounter = source.FindEncounter(encounterId);
            if (encounter == null)
            {
                errors.Add(DefinitionCodes.ENCOUNTER_NOT_FOUND, encounterId.Value);
                return BattleDefinitionBuildResult.Failed(errors, null);
            }

            var displacedUnits = new HashSet<UnitDefinitionId>();
            if (replaceRoster)
            {
                displacedUnits.UnionWith(encounter.Slots.Select(slot => slot.DefinitionId));
                foreach (var other in source.Encounters)
                {
                    if (other.EncounterId != encounterId) displacedUnits.ExceptWith(other.Slots.Select(slot => slot.DefinitionId));
                    if (other.DynamicSpawns != null) displacedUnits.ExceptWith(other.DynamicSpawns.Select(spawn => spawn.DefinitionId));
                }
            }
            var units = new SortedDictionary<string, UnitDefinition>(StringComparer.Ordinal);
            foreach (var unit in source.Units)
            {
                if (displacedUnits.Contains(unit.UnitDefinitionId)) continue;
                units.Add(unit.UnitDefinitionId.Value, unit.ScalarControlResistanceUnits.HasValue || unit.CombatAttributes != null
                    ? unit : unit with { ScalarControlResistanceUnits = MomentumQuantizer.QuantizeControlResistanceUnits(unit.Mass, unit.MomentumSpeed) });
            }
            var slots = replaceRoster ? new List<EncounterUnitSlot>() : new List<EncounterUnitSlot>(encounter.Slots);
            var controllers = (encounter.Controllers ?? Array.Empty<ControllerBinding>()).ToDictionary(binding => binding.ControllerId,
                binding => replaceRoster ? binding with { ControlledSlots = Array.Empty<EncounterSlotId>() } : binding);
            var addedSlots = new HashSet<EncounterSlotId>();
            var volumes = new SortedDictionary<string, VolumeSpec>(StringComparer.Ordinal);
            foreach (var volume in source.Volumes) volumes.Add(volume.VolumeSpecId.Value, volume);
            var skillProfiles = new Dictionary<string, BattleSkillSetProfile>(StringComparer.Ordinal);
            var skillSets = new SortedDictionary<string, ActionSetDefinition>(StringComparer.Ordinal);
            var skillActions = new SortedDictionary<string, ActionSpec>(StringComparer.Ordinal);
            var skillPatterns = new SortedDictionary<string, AttackPatternSpec>(StringComparer.Ordinal);
            bool triangleOccupancy = encounter.UseTriangleOccupancy;
            bool hasObjects = false;

            foreach (var placement in placements)
            {
                var unit = placement?.Unit;
                if (unit == null)
                {
                    errors.Add(DefinitionCodes.DEFINITION_REFERENCE_DANGLING, "unit profile", placement?.SlotId.Value);
                    continue;
                }
                string unitError = UnitDefinitionValidation.Validate(unit);
                if (!unit.ScalarControlResistanceUnits.HasValue && unit.CombatAttributes == null)
                    unitError ??= "UNIT_IMPACT_RESISTANCE_REQUIRED";
                if (unitError != null)
                {
                    errors.Add(unitError, unit.UnitDefinitionId.Value, placement.SlotId.Value);
                    continue;
                }
                if (placement.Volume is { } volume)
                {
                    string volumeId = volume.VolumeSpecId.Value;
                    triangleOccupancy = true;
                    if (volume.VolumeSpecId != unit.VolumeSpecId || DefinitionIdValidation.ValidateFormat(volumeId) != null
                        || VolumeFootprint.ValidateDirectionsTable(volume.Directions) != null)
                        errors.Add("UNIT_PROFILE_VOLUME_INVALID", volumeId, placement.SlotId.Value);
                    else if (volumes.TryGetValue(volumeId, out var existing) && !SameVolume(existing, volume))
                        errors.Add("UNIT_PROFILE_VOLUME_ID_DUPLICATE", volumeId, placement.SlotId.Value);
                    else volumes[volumeId] = volume;
                }
                if (placement.SkillSet != null)
                {
                    var skillSetId = BuildAuthoredSkillSet(source, placement, volumes, skillProfiles,
                        skillSets, skillActions, skillPatterns, errors);
                    if (!DefinitionIdValidation.IsValidFormat(skillSetId.Value)) continue;
                    unit = unit with { ActionSetId = skillSetId };
                }
                if (units.TryGetValue(unit.UnitDefinitionId.Value, out var prior) && prior != unit)
                    errors.Add("UNIT_PROFILE_ID_DUPLICATE", unit.UnitDefinitionId.Value, placement.SlotId.Value);
                else
                    units[unit.UnitDefinitionId.Value] = unit;

                hasObjects |= !unit.Traits.IsCombatant;
                var faction = unit.Traits.IsCombatant ? placement.FactionId : EnvironmentFaction;
                slots.Add(new EncounterUnitSlot(placement.SlotId, unit.UnitDefinitionId, faction, placement.Position, placement.Facing));
                addedSlots.Add(placement.SlotId);

                if (string.IsNullOrEmpty(placement.ControllerId.Value))
                {
                    if (unit.Traits.Control != UnitControl.Passive)
                        errors.Add(UnitDefinitionCodes.UNIT_CONTROLLER_NOT_ALLOWED, "controller required", placement.SlotId.Value);
                    continue;
                }
                if (!controllers.TryGetValue(placement.ControllerId, out var binding)
                    || !unit.Traits.AllowsController(binding.SourceKind))
                {
                    errors.Add(UnitDefinitionCodes.UNIT_CONTROLLER_NOT_ALLOWED, placement.ControllerId.Value, placement.SlotId.Value);
                    continue;
                }
                controllers[binding.ControllerId] = binding with
                {
                    ControlledSlots = Array.AsReadOnly((binding.ControlledSlots ?? Array.Empty<EncounterSlotId>()).Append(placement.SlotId)
                        .OrderBy(id => id.Value, StringComparer.Ordinal).ToArray())
                };
            }

            var factions = source.FactionModel;
            if (hasObjects && !factions.ContainsFaction(EnvironmentFaction))
            {
                factions = new FactionModelDefinition(
                    BattleDefinitionAssembler.CanonicalizeFactions(factions.Factions.Append(new FactionDefinition(EnvironmentFaction))).AsReadOnly(),
                    BattleDefinitionAssembler.CanonicalizeRelations(factions.Relations.Concat(factions.Factions.Select(faction =>
                        new FactionRelationDefinition(FactionPairs.CanonicalFirst(faction.FactionId, EnvironmentFaction),
                            FactionPairs.CanonicalSecond(faction.FactionId, EnvironmentFaction), FactionDisposition.Neutral)))).AsReadOnly());
            }
            encounter = encounter with
            {
                Slots = BattleDefinitionAssembler.CanonicalizeSlots(slots).AsReadOnly(),
                Controllers = BattleDefinitionAssembler.CanonicalizeControllers(controllers.Values
                    .Where(binding => !replaceRoster || binding.ControlledSlots is { Count: > 0 })).AsReadOnly(),
                UseTriangleOccupancy = triangleOccupancy
            };
            BattleDefinitionValidator.ValidateFactionModel(factions.Factions, factions.Relations, errors);
            var actionSets = source.ActionSets.ToDictionary(set => set.ActionSetId.Value, StringComparer.Ordinal);
            foreach (var pair in skillSets) actionSets.Add(pair.Key, pair.Value);
            BattleDefinitionValidator.ValidateUnits(units, actionSets, errors, volumes);
            BattleDefinitionValidator.ValidateEncounter(encounter, factions, errors);
            if (errors.HasErrors) return BattleDefinitionBuildResult.Failed(errors, null);

            var grid = new LogicGrid(encounter.GridBoundary, encounter.StaticWalls, encounter.UseTriangleOccupancy);
            long unitId = 0;
            foreach (var slot in encounter.Slots)
            {
                var directions = volumes[units[slot.DefinitionId.Value].VolumeSpecId.Value].Directions;
                var id = new UnitId(++unitId);
                string registration = grid.RegisterUnit(id, slot.InitialPosition, slot.InitialFacing, directions);
                if (registration == null && addedSlots.Contains(slot.SlotId)
                    && grid.CellsOf(id).Any(cell => !encounter.GridBoundary.Contains(cell)))
                    registration = LogicGridCodes.LOGIC_GRID_OUT_OF_BOUNDS;
                AddIfError(errors, registration, slot.SlotId.Value);
            }
            if (errors.HasErrors) return BattleDefinitionBuildResult.Failed(errors, null);

            var actions = BuildAuthoredUnitActions(source, hasObjects, errors);
            if (errors.HasErrors) return BattleDefinitionBuildResult.Failed(errors, null);
            var orderedActionSets = source.ActionSets;
            var orderedPatterns = source.AttackPatterns;
            if (skillSets.Count > 0)
            {
                IEnumerable<ActionSpec> additions = hasObjects ? skillActions.Values.Select(AddEnvironmentAttackTarget) : skillActions.Values;
                var actionCatalog = actions.Concat(additions)
                    .ToDictionary(action => action.ActionSpecId.Value, StringComparer.Ordinal);
                BattleDefinitionValidator.ValidateActionSets(actionSets, actionCatalog, errors);
                if (errors.HasErrors) return BattleDefinitionBuildResult.Failed(errors, null);
                actions = Array.AsReadOnly(actionCatalog.Values.OrderBy(action => action.ActionSpecId.Value, StringComparer.Ordinal).ToArray());
                orderedActionSets = Array.AsReadOnly(actionSets.Values.OrderBy(set => set.ActionSetId.Value, StringComparer.Ordinal).ToArray());
                orderedPatterns = Array.AsReadOnly(source.AttackPatterns.Concat(skillPatterns.Values)
                    .OrderBy(pattern => pattern.AttackPatternId.Value, StringComparer.Ordinal).ToArray());
            }
            var orderedUnits = ToUnitList(units).AsReadOnly();
            var orderedVolumes = ToValueList(volumes).AsReadOnly();
            var encounters = Array.AsReadOnly(source.Encounters.Select(value => value.EncounterId == encounterId ? encounter : value).ToArray());
            var definition = source with
            {
                Units = orderedUnits, Actions = actions, Encounters = encounters, FactionModel = factions, Volumes = orderedVolumes,
                ActionSets = orderedActionSets, AttackPatterns = orderedPatterns,
                PriorReplayDefinition = source,
                BattleDefinitionHashValue = BattleDefinitionHash.Compute(source.RulesVersion, source.TicksPerSecond,
                    LegacyIdMigrationManifest.LibraryVolumes.Count, source.Rules, source.ConcurrentAction, source.ReactionRules,
                    source.AdrenalineRules, factions, source.DamageChannels, source.ImpactProfiles, orderedUnits,
                    actions, orderedPatterns, orderedVolumes, source.MovementPatterns, orderedActionSets,
                    source.StatusEffects, encounters, source.DefaultDynamicSpawnPolicy)
            };
            AddIfError(errors, DynamicUnitSpawnDefinition.ValidateAll(definition, encounter), encounterId.Value);
            if (errors.HasErrors) return BattleDefinitionBuildResult.Failed(errors, null);
            return WithMainHandEquipment(WithPreviousScalarRules(definition), encounter, placements, errors, useSmallCombatValues);
        }

        private static bool SameVolume(VolumeSpec first, VolumeSpec second)
        {
            for (int i = 0; i < first.Directions.Count; i++)
                if (!first.Directions[i].Triangles.SequenceEqual(second.Directions[i].Triangles)) return false;
            return true;
        }

        private static ActionSpec AddEnvironmentAttackTarget(ActionSpec action) => action.Payload is AttackPayloadSpec attack
            ? action with { Payload = attack with { AllowedTargetRelations = attack.AllowedTargetRelations | TargetRelationMask.Environment } }
            : action;

        private static IReadOnlyList<ActionSpec> BuildAuthoredUnitActions(BattleDefinition source,
            bool hasObjects, DefinitionErrorCollector errors)
        {
            // Import the old per-loadout impact once. Actions shared by newly authored units use this explicit value.
            var imported = new Dictionary<ActionSpecId, int>();
            foreach (var unit in source.Units)
            {
                var set = source.FindActionSet(unit.ActionSetId);
                if (set == null) continue;
                foreach (var id in set.ActionSpecIds)
                {
                    if (source.FindAction(id)?.Payload is not AttackPayloadSpec attack
                        || attack.Strength != null || attack.ScalarImpactUnits.HasValue) continue;
                    int value = MomentumQuantizer.QuantizeMomentumUnits(unit.Mass, unit.MomentumSpeed,
                        attack.ForceMultiplier, attack.ImpactProfileId);
                    if (imported.TryGetValue(id, out int existing) && existing != value)
                        errors.Add("UNIT_ATTACK_IMPACT_AMBIGUOUS", id.Value, unit.UnitDefinitionId.Value);
                    else imported[id] = value;
                }
            }

            return Array.AsReadOnly(source.Actions.Select(action =>
            {
                if (action.Payload is not AttackPayloadSpec attack) return action;
                return action with
                {
                    Payload = attack with
                    {
                        ScalarImpactUnits = imported.TryGetValue(action.ActionSpecId, out int value) ? value : attack.ScalarImpactUnits,
                        AllowedTargetRelations = hasObjects ? attack.AllowedTargetRelations | TargetRelationMask.Environment : attack.AllowedTargetRelations
                    }
                };
            }).ToArray());
        }
    }
}
