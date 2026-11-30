using System.Linq;
using NUnit.Framework;
using ProjectHero.Authoring.Compatibility;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Logic.Actions;
using ProjectHero.Logic.Combat;
using ProjectHero.Logic.Commands;
using ProjectHero.Logic.Factions;
using ProjectHero.Logic.Grid;
using ProjectHero.Logic.Ids;
using ProjectHero.Logic.Initialization;
using ProjectHero.Logic.Simulation;
using ProjectHero.UnityView;
using UnityEditor;
using UnityEngine;

namespace ProjectHero.Authoring.Tests
{
    public sealed class BattleUnitAuthoringTests
    {
        private const string BattleUnitAssetFolder = "Assets/Resources/BattleUnits/";

        [TestCase("LongSpear", "spear_thrust", 31.25f)]
        [TestCase("Warhammer", "heavy_smash", 60f)]
        public void EquippedAttackUsesTheBodyVariantAndMatchesTheActualHit(string weaponAsset, string key, float expectedDamage)
        {
            var weapon = Resources.Load<WeaponBattleProfile>("BattleWeapons/" + weaponAsset);
            var hero = Object.Instantiate(Resources.Load<BattleUnitProfile>("BattleUnits/Player"));
            var enemy = Object.Instantiate(Resources.Load<BattleUnitProfile>("BattleUnits/Enemy"));
            try
            {
                Assert.That(weapon, Is.Not.Null);
                hero.MainHand = weapon;
                hero.Strength = 5;
                hero.Agility = 3;
                enemy.HitPoints = 100;
                var stats = new LegacyUnitStatInputs(10, 10, 10, 10, 0, 0, false);
                var baseline = BattleDefinitionBuilder.BuildThresholdAdrenalineBattleDefinition(new LegacyBattleUnitSource(stats, stats),
                    true, System.Array.Empty<GridPoint>(), true, BattleDefinitionBuilder.MainBattleTempo.Action20Move30);
                Assert.That(baseline.Succeeded, Is.True, string.Join(", ", baseline.ErrorKeys()));
                var encounterId = baseline.Definition.Encounters.Single().EncounterId;
                var heroSlot = new BattleUnitScenePlacement { SlotId = LegacyIdMigrationManifest.SlotHero, Profile = hero, Controller = BattleUnitController.Player };
                var enemySlot = new BattleUnitScenePlacement { SlotId = LegacyIdMigrationManifest.SlotEnemy, Profile = enemy,
                    Faction = BattleUnitFaction.Monster, Controller = BattleUnitController.EnemyAi };
                var playerId = new ControllerId(LegacyIdMigrationManifest.ControllerPlayer);
                var inputs = new BattleRuntimeInputs(23, 0);
                for (int radius = 1; radius <= 3; radius++)
                {
                    hero.CustomVolume = Resources.Load<ProjectHero.Core.Grid.UnitVolume>($"Unit Volume/Radius_{radius}");
                    enemySlot.Position = new Vector2Int(2 * (radius + 3), 0);
                    var assembled = BattleDefinitionBuilder.WithAuthoredUnits(baseline.Definition, encounterId,
                        new[] { heroSlot.Read(), enemySlot.Read() }, replaceRoster: true);
                    Assert.That(assembled.Succeeded, Is.True, string.Join(", ", assembled.ErrorKeys()));
                    var definition = assembled.Definition;
                    var encounter = definition.FindEncounter(encounterId);
                    var unit = definition.FindUnit(encounter.Slots.Single(slot => slot.SlotId.Value == heroSlot.SlotId).DefinitionId);
                    var set = definition.FindActionSet(unit.ActionSetId);
                    var available = set.ActionSpecIds.Select(definition.FindAction).ToArray();
                    Assert.That(available.Length, Is.EqualTo(5));
                    var attack = available.Single(spec => spec.Type == ActionType.Attack);
                    Assert.That(attack.ActionSpecId.Value, Does.StartWith($"action.{key}.equipped."));
                    var payload = (AttackPayloadSpec)attack.Payload;
                    string basisId = radius < 3 ? $"action.{key}.radius_{radius}" : $"action.{key}.authored.starter.unit_volume.hex.radius_3";
                    var basis = (AttackPayloadSpec)definition.FindAction(new ActionSpecId(basisId)).Payload;
                    Assert.That(payload.Pattern, Is.SameAs(basis.Pattern));
                    Assert.That(payload.DamageComponents.Single().RawAmount, Is.EqualTo(expectedDamage));

                    var initial = BattleInitializer.BuildInitialState(definition, encounterId, inputs);
                    using var simulation = ProductionBattleComposition.Create(definition, encounterId, inputs);
                    var owner = initial.SlotToUnitId[new EncounterSlotId(heroSlot.SlotId)];
                    var target = initial.SlotToUnitId[new EncounterSlotId(enemySlot.SlotId)];
                    simulation.Step(0, simulation.CommandIngress.FreezeTick(0));
                    var ops = new ScheduleEditOperation[] { new AddOrdinaryPlanOperation(1, owner, attack.ActionSpecId,
                        RequestedStartTick: 2, PrimaryTargetUnitId: target, Facing: GridDirection.East) };
                    var forecast = simulation.HudPreviewFor(playerId).PreviewSpatialResults(ops);
                    Assert.That(forecast.RejectionCode, Is.Null);
                    var hit = forecast.Damage.First(item => item.TargetUnitId == target.Value && !item.IsWallImpact);
                    long before = simulation.CurrentSnapshot.Units.Single(item => item.UnitId == target.Value).HealthQ10;
                    Assert.That(simulation.CommandIngress.FindEntry(playerId).Submit(new CommandRequest(1,
                        new ScheduleEditScope(simulation.ScheduleRevision, simulation.CurrentTurnWindow.WindowId), new ScheduleEditPayload(ops))), Is.Null);
                    for (long tick = 1; tick <= hit.Tick; tick++) simulation.Step(tick, simulation.CommandIngress.FreezeTick(tick));
                    long after = simulation.CurrentSnapshot.Units.Single(item => item.UnitId == target.Value).HealthQ10;
                    Assert.That(before - after, Is.EqualTo(hit.DamageQ10));
                }
            }
            finally { Object.DestroyImmediate(hero); Object.DestroyImmediate(enemy); }
        }

        [Test]
        public void UnitsWithOneSkillSetResolveTheirOwnVolumeVariant()
        {
            var skillSet = AssetDatabase.LoadAssetAtPath<BattleSkillSetProfile>(
                "Assets/Resources/ActionLibrary/StarterBattleSkillSet.asset");
            Assert.That(skillSet, Is.Not.Null);
            var stats = new LegacyUnitStatInputs(10, 10, 10, 10, 0, 0, false);
            var source = BattleDefinitionBuilder.BuildMainBattleDefinition(new LegacyBattleUnitSource(stats, stats)).Definition;
            var encounter = source.Encounters.Single();
            var small = ScriptableObject.CreateInstance<BattleUnitProfile>();
            var large = ScriptableObject.CreateInstance<BattleUnitProfile>();
            try
            {
                small.DefinitionId = "unit.test.skill_small";
                large.DefinitionId = "unit.test.skill_large";
                var profiles = new[] { small, large };
                var placements = new BattleUnitPlacement[profiles.Length];
                for (int i = 0; i < profiles.Length; i++)
                {
                    var profile = profiles[i];
                    profile.Kind = UnitKind.Combatant;
                    profile.Control = UnitControl.AiOnly;
                    profile.SkillSet = skillSet;
                    profile.CustomVolume = skillSet.Variants[i].Volume;
                    placements[i] = new BattleUnitScenePlacement
                    {
                        SlotId = i == 0 ? "fighter.small" : "fighter.large", Profile = profile,
                        Position = new Vector2Int(i == 0 ? -10 : 10, 0), Faction = BattleUnitFaction.Monster,
                        Controller = BattleUnitController.EnemyAi
                    }.Read();
                }

                var built = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, placements);
                Assert.That(built.Succeeded, Is.True, string.Join(", ", built.ErrorKeys()));
                var inputs = new BattleRuntimeInputs(23, 0);
                var initial = BattleInitializer.BuildInitialState(built.Definition, encounter.EncounterId, inputs);
                using var simulation = ProductionBattleComposition.Create(built.Definition, encounter.EncounterId, inputs);
                var ai = simulation.DecisionSnapshotFor(new ControllerId(LegacyIdMigrationManifest.ControllerEnemyAi));
                var smallActions = ai.ActionSetOf(initial.SlotToUnitId[placements[0].SlotId]);
                var largeActions = ai.ActionSetOf(initial.SlotToUnitId[placements[1].SlotId]);
                var smallThrust = new ActionSpecId(LegacyIdMigrationManifest.ActionSpearThrustR1);
                var largeThrust = new ActionSpecId(LegacyIdMigrationManifest.ActionSpearThrustR2);
                Assert.That(smallActions, Does.Contain(smallThrust));
                Assert.That(largeActions, Does.Contain(largeThrust));
                Assert.That(smallActions.Contains(largeThrust), Is.False);
                Assert.That(largeActions.Contains(smallThrust), Is.False);
                var smallRange = ((AttackPayloadSpec)ai.FindAction(smallThrust).Payload).Pattern;
                var largeRange = ((AttackPayloadSpec)ai.FindAction(largeThrust).Payload).Pattern;
                Assert.That(smallRange.Directions[0].Triangles, Is.Not.EqualTo(largeRange.Directions[0].Triangles));
                var reordered = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, placements.Reverse().ToArray());
                Assert.That(reordered.Definition?.BattleDefinitionHashValue, Is.EqualTo(built.Definition.BattleDefinitionHashValue));

                small.CustomVolume = AssetDatabase.LoadAssetAtPath<ProjectHero.Core.Grid.UnitVolume>(
                    "Assets/Resources/Unit Volume/SingleTriangle.asset");
                Assert.That(small.CustomVolume, Is.Not.Null);
                var unsupported = new BattleUnitScenePlacement { SlotId = "fighter.unsupported", Profile = small }.Read();
                var rejected = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, new[] { unsupported });
                Assert.That(rejected.ErrorCodes(), Does.Contain("SKILL_SET_VOLUME_VARIANT_MISSING"));
            }
            finally
            {
                Object.DestroyImmediate(small);
                Object.DestroyImmediate(large);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Radius3FighterResolvesFiveAttacksOutsideItsFootprintWithRadius2CombatValues(bool scalar)
        {
            var profile = AssetDatabase.LoadAssetAtPath<BattleUnitProfile>(BattleUnitAssetFolder + "Radius3Fighter.asset");
            Assert.That(profile, Is.Not.Null);
            var stats = new LegacyUnitStatInputs(10, 10, 10, 10, 0, 0, false);
            var source = new LegacyBattleUnitSource(stats, stats);
            var walls = System.Array.Empty<GridPoint>();
            const BattleDefinitionBuilder.MainBattleTempo tempo = BattleDefinitionBuilder.MainBattleTempo.Action20Move30;
            var baseline = scalar ? BattleDefinitionBuilder.BuildScalarImpactBattleDefinition(source, walls, tempo, new ScalarImpactRules())
                : BattleDefinitionBuilder.BuildThresholdAdrenalineBattleDefinition(source, true, walls, true, tempo);
            Assert.That(baseline.Succeeded, Is.True, string.Join(", ", baseline.ErrorKeys()));
            var encounter = baseline.Definition.Encounters.Single();
            var placement = new BattleUnitScenePlacement { SlotId = "fighter.radius3", Profile = profile,
                Position = new Vector2Int(-8, 0), Faction = BattleUnitFaction.Monster, Controller = BattleUnitController.EnemyAi }.Read();
            var built = BattleDefinitionBuilder.WithAuthoredUnits(baseline.Definition, encounter.EncounterId, new[] { placement });
            Assert.That(built.Succeeded, Is.True, string.Join(", ", built.ErrorKeys()));

            var definition = built.Definition;
            var unit = definition.FindUnit(placement.Unit.UnitDefinitionId);
            var footprint = definition.FindVolume(unit.VolumeSpecId);
            var set = definition.FindActionSet(unit.ActionSetId);
            var expected = new[] { ("quick_slash", 5), ("heavy_smash", 6), ("wide_cleave", 5), ("spear_thrust", 8), ("whirlwind", 5) };
            var attacks = set.ActionSpecIds.Select(definition.FindAction).Where(spec => spec.Type == ActionType.Attack)
                .ToDictionary(spec => spec.ActionSpecId.Value.Split('.')[1]);
            Assert.That(unit.VolumeSpecId.Value, Is.EqualTo("unit_volume.hex.radius_3"));
            Assert.That(footprint.Directions.All(facing => facing.Triangles.Count == 54), Is.True);
            Assert.That(attacks.Count, Is.EqualTo(expected.Length));
            foreach (var (name, outerRing) in expected)
            {
                var radius3 = attacks[name];
                var radius2 = definition.FindAction(new ActionSpecId($"action.{name}.radius_2"));
                var attack = (AttackPayloadSpec)radius3.Payload;
                var prior = (AttackPayloadSpec)radius2.Payload;
                Assert.That(radius3.Timing, Is.EqualTo(radius2.Timing), name);
                Assert.That(attack.DamageComponents, Is.EqualTo(prior.DamageComponents), name);
                Assert.That(attack.ScalarImpactUnits, Is.EqualTo(prior.ScalarImpactUnits), name);
                Assert.That(attack.ControlEffects, Is.EqualTo(prior.ControlEffects), name);
                for (int direction = 0; direction < GridDirectionInfo.DirectionCount; direction++)
                {
                    var triangles = attack.Pattern.Directions[direction].Triangles;
                    Assert.That(triangles.Intersect(footprint.Directions[direction].Triangles), Is.Empty, name);
                    long Ring(TrianglePoint cell) => SpatialShapeRange.RingOf(new ProjectHero.Core.Grid.TrianglePoint(cell.X, cell.Y, cell.T));
                    Assert.That(triangles.Min(Ring), Is.EqualTo(4), name);
                    Assert.That(triangles.Max(Ring), Is.EqualTo(outerRing), name);
                    if (name == "whirlwind") Assert.That(triangles.Count, Is.EqualTo(96));
                }
            }
        }

        [Test]
        public void NewSkillUsesAnExplicitRangeAdaptedToItsVolume()
        {
            var volume = AssetDatabase.LoadAssetAtPath<ProjectHero.Core.Grid.UnitVolume>("Assets/Resources/Unit Volume/SingleTriangle.asset");
            var otherVolume = AssetDatabase.LoadAssetAtPath<ProjectHero.Core.Grid.UnitVolume>("Assets/Resources/Unit Volume/Radius_2.asset");
            var pattern = Object.Instantiate(AssetDatabase.LoadAssetAtPath<ProjectHero.Core.Combat.AttackPattern>(
                "Assets/Resources/GeneratedActions/Pattern_Thrust_R1_0.asset"));
            var skillSet = ScriptableObject.CreateInstance<BattleSkillSetProfile>();
            var library = ScriptableObject.CreateInstance<ProjectHero.Core.Actions.ActionLibrarySO>();
            var fighter = ScriptableObject.CreateInstance<BattleUnitProfile>();
            try
            {
                const string slot = "fighter.new_attack";
                library.Actions.Add(new ProjectHero.Core.Actions.ActionLibrarySO.ActionEntry
                {
                    ID = "short_thrust", Impact = 15, ControlEffects = AttackControlEffects.Interrupt,
                    Data = new ProjectHero.Core.Actions.Action("Short Thrust", ProjectHero.Core.Actions.ActionType.Attack,
                        0.4f, 10f, ProjectHero.Core.Physics.ImpactType.Pierce, 0f, pattern: pattern)
                });
                skillSet.ConfigurationId = "new_skills";
                skillSet.Variants = new[] { new BattleSkillSetProfile.VolumeVariant { Volume = volume, Actions = library } };
                fighter.DefinitionId = "unit.test.new_attack";
                fighter.Kind = UnitKind.Combatant;
                fighter.Control = UnitControl.AiOnly;
                fighter.CustomVolume = volume;
                fighter.SkillSet = skillSet;
                var placement = new BattleUnitScenePlacement { SlotId = slot, Profile = fighter, Position = new Vector2Int(-10, 0),
                    Faction = BattleUnitFaction.Monster, Controller = BattleUnitController.EnemyAi };
                var stats = new LegacyUnitStatInputs(10, 10, 10, 10, 0, 0, false);
                var source = BattleDefinitionBuilder.BuildScalarImpactBattleDefinition(new LegacyBattleUnitSource(stats, stats),
                    System.Array.Empty<GridPoint>(), BattleDefinitionBuilder.MainBattleTempo.Action20Move30, new ScalarImpactRules()).Definition;
                var encounter = source.Encounters.Single();

                pattern.AuthoringVolume = otherVolume;
                var rejected = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, new[] { placement.Read() });
                Assert.That(rejected.ErrorCodes(), Does.Contain("SKILL_SET_ATTACK_VOLUME_MISMATCH"));
                pattern.AuthoringVolume = volume;
                var loaded = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, new[] { placement.Read() });
                Assert.That(loaded.Succeeded, Is.True, string.Join(", ", loaded.ErrorKeys()));
                var inputs = new BattleRuntimeInputs(23, 0);
                var initial = BattleInitializer.BuildInitialState(loaded.Definition, encounter.EncounterId, inputs);
                using var simulation = ProductionBattleComposition.Create(loaded.Definition, encounter.EncounterId, inputs);
                var ai = simulation.DecisionSnapshotFor(new ControllerId(LegacyIdMigrationManifest.ControllerEnemyAi));
                var unit = initial.SlotToUnitId[new EncounterSlotId(slot)];
                var action = ai.ActionSetOf(unit).Select(ai.FindAction).Single(spec => spec.Type == ActionType.Attack);
                var attack = (AttackPayloadSpec)action.Payload;
                var converted = LegacyGridDefinitionConverter.ConvertPattern(attack.Pattern.AttackPatternId.Value, pattern);
                Assert.That(attack.Pattern.Directions[0].Triangles, Is.EqualTo(converted.Directions[0].Triangles));
                Assert.That(attack.ScalarImpactUnits, Is.EqualTo(MomentumQuantizer.QuantizeLegacyMomentumUnits(15)));
                Assert.That(attack.ControlEffects, Is.EqualTo(AttackControlEffects.Interrupt));
                Assert.That(loaded.Definition.AttackPatterns, Does.Contain(attack.Pattern));
            }
            finally
            {
                Object.DestroyImmediate(pattern);
                Object.DestroyImmediate(skillSet);
                Object.DestroyImmediate(library);
                Object.DestroyImmediate(fighter);
            }
        }

        [TestCase("SingleTriangle", 1)]
        [TestCase("WallStrip", 2)]
        public void SharedVolumesCanBindToEitherKindOfUnit(string triangleAssetName, int triangleCount)
        {
            const string volumeFolder = "Assets/Resources/Unit Volume/";
            var triangle = AssetDatabase.LoadAssetAtPath<ProjectHero.Core.Grid.UnitVolume>(
                volumeFolder + triangleAssetName + ".asset");
            var hex = AssetDatabase.LoadAssetAtPath<ProjectHero.Core.Grid.UnitVolume>(volumeFolder + "Radius_1.asset");
            Assert.That(triangle, Is.Not.Null);
            Assert.That(hex, Is.Not.Null);
            var stats = new LegacyUnitStatInputs(10, 10, 10, 10, 0, 0, false);
            var baseline = BattleDefinitionBuilder.BuildMainBattleDefinition(new LegacyBattleUnitSource(stats, stats));
            Assert.That(baseline.Succeeded, Is.True, string.Join(", ", baseline.ErrorKeys()));
            Assert.That(baseline.Definition.FindVolume(new VolumeSpecId(triangle.ConfigurationId)), Is.Null);

            var fighter = ScriptableObject.CreateInstance<BattleUnitProfile>();
            var wall = ScriptableObject.CreateInstance<BattleUnitProfile>();
            try
            {
                fighter.DefinitionId = "unit.test.triangle_fighter";
                fighter.Kind = UnitKind.Combatant;
                fighter.Control = UnitControl.AiOnly;
                fighter.CustomVolume = triangle;
                wall.DefinitionId = "unit.test.hex_wall";
                wall.CustomVolume = hex;
                var placements = new[]
                {
                    new BattleUnitScenePlacement { SlotId = "test.fighter", Profile = fighter, Position = new Vector2Int(-10, 0),
                        Faction = BattleUnitFaction.Monster, Controller = BattleUnitController.EnemyAi }.Read(),
                    new BattleUnitScenePlacement { SlotId = "test.wall", Profile = wall, Position = new Vector2Int(0, 8) }.Read()
                };
                var encounterId = baseline.Definition.Encounters.Single().EncounterId;
                var battle = BattleDefinitionBuilder.WithAuthoredUnits(baseline.Definition, encounterId, placements);
                Assert.That(battle.Succeeded, Is.True, string.Join(", ", battle.ErrorKeys()));
                var fighterVolume = battle.Definition.FindVolume(placements[0].Unit.VolumeSpecId);
                var wallVolume = battle.Definition.FindVolume(placements[1].Unit.VolumeSpecId);
                Assert.That(fighterVolume.VolumeSpecId.Value, Is.EqualTo(triangle.ConfigurationId));
                Assert.That(fighterVolume.Directions.All(direction => direction.Triangles.Count == triangleCount), Is.True);
                Assert.That(wallVolume.VolumeSpecId.Value, Is.EqualTo("unit_volume.hex.radius_1"));
                Assert.That(wallVolume.Directions.All(direction => direction.Triangles.Count == 6), Is.True);
            }
            finally
            {
                Object.DestroyImmediate(fighter);
                Object.DestroyImmediate(wall);
            }
        }

        [Test]
        public void CustomVolumesPlaceAndPickTwoCratesOnOppositeSidesOfOneEdge()
        {
            var crate = AssetDatabase.LoadAssetAtPath<BattleUnitProfile>(BattleUnitAssetFolder + "SmallWoodenCrate.asset");
            var wall = AssetDatabase.LoadAssetAtPath<BattleUnitProfile>(BattleUnitAssetFolder + "NarrowStoneWall.asset");
            Assert.That(crate?.CustomVolume, Is.Not.Null);
            Assert.That(wall?.CustomVolume, Is.Not.Null);
            var stats = new LegacyUnitStatInputs(10, 10, 10, 10, 0, 0, false);
            var source = BattleDefinitionBuilder.BuildMainBattleDefinition(new LegacyBattleUnitSource(stats, stats)).Definition;
            var encounterId = source.Encounters.Single().EncounterId;
            var first = new BattleUnitScenePlacement { SlotId = "crate.first", Profile = crate, Position = new Vector2Int(0, -8) };
            var second = new BattleUnitScenePlacement { SlotId = "crate.second", Profile = crate, Position = first.Position,
                Facing = GridDirection.EastNorth };
            var strip = new BattleUnitScenePlacement { SlotId = "wall.strip", Profile = wall, Position = new Vector2Int(0, 8) };
            var authored = BattleDefinitionBuilder.WithAuthoredUnits(source, encounterId, new[] { first.Read(), second.Read(), strip.Read() });
            Assert.That(authored.Succeeded, Is.True, string.Join(", ", authored.ErrorKeys()));
            Assert.That(authored.Definition.FindEncounter(encounterId).UseTriangleOccupancy, Is.True);
            Assert.That(authored.Definition.FindVolume(wall.BuildDefinition().VolumeSpecId).Directions.All(shape => shape.Triangles.Count == 2), Is.True);

            using var simulation = ProductionBattleComposition.Create(authored.Definition, encounterId, new BattleRuntimeInputs(23, 0));
            var grid = simulation.LogicGrid;
            var anchor = new GridPoint(0, -8);
            var touching = grid.UnitsInCellsOrdered(new[] { anchor });
            Assert.That(touching.Count, Is.EqualTo(2));
            var go = new GameObject("Triangle picking");
            try
            {
                var view = go.AddComponent<GridView>();
                foreach (var id in touching)
                {
                    var triangle = grid.TrianglesOf(id).Single();
                    var center = (view.GridToWorld(new GridPoint(triangle.X - 1, triangle.Y))
                        + view.GridToWorld(new GridPoint(triangle.X + 1, triangle.Y))
                        + view.GridToWorld(new GridPoint(triangle.X, triangle.Y + triangle.T))) / 3;
                    Assert.That(view.TryPickTriangle(new Ray(center + Vector3.up, Vector3.down), out var picked), Is.True);
                    Assert.That(picked, Is.EqualTo(triangle));
                    Assert.That(grid.UnitsInTrianglesOrdered(new[] { picked }).Single(), Is.EqualTo(id));
                }
            }
            finally { Object.DestroyImmediate(go); }

            second.Facing = first.Facing;
            var overlap = BattleDefinitionBuilder.WithAuthoredUnits(source, encounterId, new[] { first.Read(), second.Read() });
            Assert.That(overlap.ErrorCodes(), Does.Contain(LogicGridCodes.LOGIC_GRID_OCCUPIED_BY_OTHER));
        }

        [Test]
        public void ProfilesCanBeReusedAndTheirTraitsDriveTargetingAndControl()
        {
            var stats = new LegacyUnitStatInputs(10, 10, 10, 10, 0, 0, false);
            var built = BattleDefinitionBuilder.BuildMainBattleDefinition(new LegacyBattleUnitSource(stats, stats));
            Assert.That(built.Succeeded, Is.True, string.Join(", ", built.ErrorKeys()));
            var source = built.Definition;
            var encounter = source.Encounters.Single();
            var inputs = new BattleRuntimeInputs(23, 0);
            var profile = ScriptableObject.CreateInstance<BattleUnitProfile>();
            try
            {
                var first = new BattleUnitScenePlacement { SlotId = "wall.a", Profile = profile, Position = new Vector2Int(0, -8) };
                var second = new BattleUnitScenePlacement { SlotId = "wall.b", Profile = profile, Position = new Vector2Int(0, 8) };
                var placements = new[] { first.Read(), second.Read() };
                var authored = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, placements);
                Assert.That(authored.Succeeded, Is.True, string.Join(", ", authored.ErrorKeys()));
                Assert.That(authored.Definition.Units.Count, Is.EqualTo(source.Units.Count + 1));
                Assert.That(authored.Definition.BattleDefinitionHashValue, Is.Not.EqualTo(source.BattleDefinitionHashValue));
                var reordered = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, placements.Reverse().ToArray());
                Assert.That(reordered.Definition?.BattleDefinitionHashValue, Is.EqualTo(authored.Definition.BattleDefinitionHashValue));

                using var simulation = ProductionBattleComposition.Create(authored.Definition, encounter.EncounterId, inputs);
                var initial = BattleInitializer.BuildInitialState(authored.Definition, encounter.EncounterId, inputs);
                var hero = initial.SlotToUnitId[new EncounterSlotId(LegacyIdMigrationManifest.SlotHero)];
                var wall = initial.SlotToUnitId[new EncounterSlotId(first.SlotId)];
                Assert.That(initial.ControllerToUnitIds.Values.SelectMany(ids => ids).Contains(wall), Is.False);
                Assert.That(simulation.FactionResolver.Allows(TargetRelationMask.Environment, hero, wall), Is.True);
                Assert.That(simulation.LogicGrid.TryGetAnchor(wall, out _), Is.True);
                Assert.That(simulation.CurrentSnapshot.Units.Single(unit => unit.UnitId == wall.Value).HealthQ10, Is.EqualTo(5000 * 1024));

                first.Controller = BattleUnitController.EnemyAi;
                var invalid = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, new[] { first.Read() });
                Assert.That(invalid.ErrorCodes(), Does.Contain(UnitDefinitionCodes.UNIT_CONTROLLER_NOT_ALLOWED));

                first.Controller = BattleUnitController.None;
                profile.Kind = UnitKind.Object;
                profile.HitPoints = 12;
                var box = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, new[] { first.Read() });
                Assert.That(box.Succeeded, Is.True, string.Join(", ", box.ErrorKeys()));
                var boxState = BattleInitializer.BuildInitialState(box.Definition, encounter.EncounterId, inputs);
                var boxId = boxState.SlotToUnitId[new EncounterSlotId(first.SlotId)];
                var attack = box.Definition.Actions.Select(action => action.Payload).OfType<AttackPayloadSpec>().First();
                var legacyAttack = source.Actions.Select(action => action.Payload).OfType<AttackPayloadSpec>().First();
                Assert.That(legacyAttack.ScalarImpactUnits, Is.Null);
                Assert.That(attack.ScalarImpactUnits, Is.GreaterThan(0));
                Assert.That(boxState.FactionResolver.Allows(attack.AllowedTargetRelations, hero, boxId), Is.True);
                Assert.That(boxState.InitialUnits[(int)boxId.Value - 1].InitialHealth, Is.EqualTo(12f));

                profile.Kind = UnitKind.Combatant;
                profile.Control = UnitControl.AiOnly;
                first.Controller = BattleUnitController.EnemyAi;
                var guard = BattleDefinitionBuilder.WithAuthoredUnits(source, encounter.EncounterId, new[] { first.Read() });
                Assert.That(guard.Succeeded, Is.True, string.Join(", ", guard.ErrorKeys()));
                var aiId = new ControllerId(LegacyIdMigrationManifest.ControllerEnemyAi);
                var guardState = BattleInitializer.BuildInitialState(guard.Definition, encounter.EncounterId, inputs);
                var guardId = guardState.SlotToUnitId[new EncounterSlotId(first.SlotId)];
                Assert.That(guardState.ControllerToUnitIds[aiId], Does.Contain(guardId));
                using var guardSimulation = ProductionBattleComposition.Create(guard.Definition, encounter.EncounterId, inputs);
                var decision = guardSimulation.DecisionSnapshotFor(aiId);
                Assert.That(decision.ActionSetOf(guardId).Any(id => decision.FindAction(id).Type == ActionType.Move), Is.True);
            }
            finally
            {
                Object.DestroyImmediate(profile);
            }
        }

        [TestCase("StoneWall", UnitKind.Wall, 5000f, 5000f)]
        [TestCase("WoodenCrate", UnitKind.Object, 12f, 40f)]
        public void StarterProfilesImportWithExpectedValues(string assetName, UnitKind kind, float hp, float resistance)
        {
            var profile = AssetDatabase.LoadAssetAtPath<BattleUnitProfile>(BattleUnitAssetFolder + assetName + ".asset");
            Assert.That(profile, Is.Not.Null);
            var definition = profile.BuildDefinition();
            Assert.That(UnitDefinitionValidation.Validate(definition), Is.Null);
            Assert.That(definition.Traits.Kind, Is.EqualTo(kind));
            Assert.That(definition.InitialHealth, Is.EqualTo(hp));
            Assert.That(definition.ScalarControlResistanceUnits, Is.EqualTo(MomentumQuantizer.QuantizeLegacyMomentumUnits(resistance)));
        }
    }
}
