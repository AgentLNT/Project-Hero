using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ProjectHero.Authoring.Compatibility;
using ProjectHero.Authoring.Legacy;
using ProjectHero.Core.Combat;
using ProjectHero.Core.Grid;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace ProjectHero.Authoring.Tests
{
    public sealed class SpatialShapeConfigurationTests
    {
        private static List<TrianglePoint> Even => new List<TrianglePoint>
        {
            new TrianglePoint(3, 0, 1), new TrianglePoint(1, 0, -1), new TrianglePoint(1, 0, 1)
        };
        private static List<TrianglePoint> Odd => new List<TrianglePoint>
        {
            new TrianglePoint(2, 1, 1), new TrianglePoint(0, 1, -1)
        };

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void RangeFillMatchesTheExistingRadiusVolumeInBothBases(int radius)
        {
            var asset = AssetDatabase.LoadAssetAtPath<UnitVolume>($"Assets/Resources/Unit Volume/Radius_{radius}.asset");
            Assert.That(asset, Is.Not.Null);
            var triangles = SpatialShapeRange.Apply(Array.Empty<TrianglePoint>(), radius, 0, SpatialShapeRange.Edit.FillInside);
            Assert.That(triangles.Count, Is.EqualTo(6 * radius * radius));
            Assert.That(triangles.All(triangle => SpatialShapeRange.RingOf(triangle) <= radius), Is.True);
            foreach (var facing in new[] { GridDirection.East, GridDirection.EastNorth })
                CollectionAssert.AreEquivalent(asset.GetVolumeFor(facing), triangles);
        }

        [Test]
        public void RangeEditsIncludeBothIntervalEndsAndPreserveCellsOutsideTheEdit()
        {
            var empty = Array.Empty<TrianglePoint>();
            var ring1 = SpatialShapeRange.Apply(empty, 1, 0, SpatialShapeRange.Edit.FillRing);
            var ring2 = SpatialShapeRange.Apply(empty, 2, 0, SpatialShapeRange.Edit.FillRing);
            var ring3 = SpatialShapeRange.Apply(empty, 3, 0, SpatialShapeRange.Edit.FillRing);
            var ring4 = SpatialShapeRange.Apply(empty, 4, 0, SpatialShapeRange.Edit.FillRing);
            Assert.That(ring2.Count, Is.EqualTo(18));
            Assert.That(ring3.Count, Is.EqualTo(30));

            var selection = ring1.Concat(ring4).ToArray();
            var filled = SpatialShapeRange.Apply(selection, 3, 2, SpatialShapeRange.Edit.FillBetween);
            CollectionAssert.AreEquivalent(selection.Concat(ring2).Concat(ring3), filled);
            CollectionAssert.AreEqual(filled, SpatialShapeRange.Apply(filled, 2, 3, SpatialShapeRange.Edit.FillBetween));
            CollectionAssert.AreEquivalent(selection, SpatialShapeRange.Apply(filled, 2, 3, SpatialShapeRange.Edit.ClearBetween));
            CollectionAssert.AreEquivalent(ring1.Concat(ring2), SpatialShapeRange.Apply(filled, 2, 0, SpatialShapeRange.Edit.ClearOutside));
            CollectionAssert.AreEquivalent(ring3.Concat(ring4), SpatialShapeRange.Apply(filled, 2, 0, SpatialShapeRange.Edit.ClearInside));
            CollectionAssert.AreEquivalent(ring2, SpatialShapeRange.Apply(empty, 2, 2, SpatialShapeRange.Edit.FillBetween));
        }

        [UnityTest]
        public IEnumerator CanvasLayoutStaysFixedWhileHovering()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("Opening the shape editor window requires a graphics device.");
            var editorType = Type.GetType("ProjectHero.EditorTools.SpatialShapeEditorWindow, Assembly-CSharp-Editor", true);
            var window = (EditorWindow)ScriptableObject.CreateInstance(editorType);
            try
            {
                window.ShowUtility();
                yield return null;
                var root = window.rootVisualElement;
                var canvas = root.Q(className: "shape-canvas");
                var status = root.Q<Label>(className: "status");
                var sidebar = root.Q<ScrollView>(className: "sidebar");
                window.SendEvent(new Event { type = EventType.MouseMove, mousePosition = sidebar.worldBound.center });
                yield return null;
                var initialBounds = canvas.worldBound;
                Assert.That(initialBounds.height, Is.GreaterThan(0));

                window.SendEvent(new Event { type = EventType.MouseMove, mousePosition = initialBounds.center });
                yield return null;
                Assert.That(status.text, Does.StartWith("三角格"));
                Assert.That(canvas.worldBound, Is.EqualTo(initialBounds));

                window.SendEvent(new Event { type = EventType.MouseMove, mousePosition = sidebar.worldBound.center });
                yield return null;
                Assert.That(status.text, Is.EqualTo("就绪"));
                Assert.That(canvas.worldBound, Is.EqualTo(initialBounds));
            }
            finally { window.Close(); }
        }

        [UnityTest]
        public IEnumerator ExistingAssetFieldHandlesSuccessiveSelections()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("Opening the shape editor window requires a graphics device.");
            var editorType = Type.GetType("ProjectHero.EditorTools.SpatialShapeEditorWindow, Assembly-CSharp-Editor", true);
            var window = (EditorWindow)ScriptableObject.CreateInstance(editorType);
            try
            {
                window.ShowUtility();
                yield return null;
                var root = window.rootVisualElement;
                var field = root.Query<ObjectField>().ToList().Single(element => element.label == "现有资产");
                var status = root.Q<Label>(className: "status");
                var legend = root.Q<Label>(className: "canvas-legend");
                const string firstVolume = "Assets/Resources/Unit Volume/Radius_1.asset";
                const string pattern = "Assets/Resources/GeneratedActions/Pattern_Slash_R1_0.asset";
                const string secondVolume = "Assets/Resources/Unit Volume/Radius_2.asset";
                foreach (string path in new[] { firstVolume, pattern, secondVolume })
                {
                    var asset = AssetDatabase.LoadAssetAtPath<ScriptableObject>(path);
                    Assert.That(asset, Is.Not.Null, path);
                    field.value = asset;
                    Assert.That(field.panel, Is.SameAs(root.panel));
                    Assert.That(field.value, Is.SameAs(asset));
                    Assert.That(status.text, Is.EqualTo("已载入 " + path));
                    Assert.That(legend.text, Does.StartWith(asset is AttackPattern ? "橙色：技能范围" : "蓝色：单位体积"));
                }
            }
            finally
            {
                Undo.ClearUndo(window);
                window.Close();
            }
        }

        [UnityTest]
        public IEnumerator RangeToolbarEditsOnlyTheActiveBasisAndUndoesAsOneOperation()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("Opening the shape editor window requires a graphics device.");
            var editorType = Type.GetType("ProjectHero.EditorTools.SpatialShapeEditorWindow, Assembly-CSharp-Editor", true);
            var window = (EditorWindow)ScriptableObject.CreateInstance(editorType);
            try
            {
                window.ShowUtility();
                yield return null;
                var root = window.rootVisualElement;
                var x = root.Q<IntegerField>("range-x");
                var y = root.Q<IntegerField>("range-y");
                Assert.That(x, Is.Not.Null);
                Assert.That(y, Is.Not.Null);
                var showRanges = root.Q<Toggle>("show-range-lines");
                Assert.That(showRanges.value, Is.True);
                var boundaries = root.Query<Label>(className: "range-label--boundary").ToList();
                Assert.That(boundaries.Single(label => label.text == "1").style.color.value,
                    Is.EqualTo((Color)new Color32(219, 255, 115, 255)));
                Assert.That(boundaries.Single(label => label.text == "2").style.color.value,
                    Is.EqualTo((Color)new Color32(99, 255, 212, 255)));
                showRanges.value = false;
                yield return null;
                Assert.That(root.Query<Label>(className: "range-label").ToList().All(label => label.resolvedStyle.display == DisplayStyle.None), Is.True);
                showRanges.value = true;
                x.value = 3;
                y.value = 2;
                yield return null;
                Assert.That(root.Query<Label>(className: "range-label--boundary").ToList()
                    .Any(label => label.text == "2" && label.resolvedStyle.display == DisplayStyle.Flex), Is.True);
                var fill = root.Query<Button>().ToList().Single(button => button.text == "填充 X–Y");
                var clear = root.Query<Button>().ToList().Single(button => button.text == "清除 X–Y");
                var counts = root.Query<Label>().ToList().Single(label => label.text.StartsWith("0°：", StringComparison.Ordinal));
                Submit(fill);
                Assert.That(counts.text, Does.Contain("0°：54 格   |   30°：6 格"));
                Undo.PerformUndo();
                Assert.That(counts.text, Does.Contain("0°：6 格   |   30°：6 格"));
                Undo.PerformRedo();
                Submit(clear);
                Assert.That(counts.text, Does.Contain("0°：6 格   |   30°：6 格"));
                root.Q<SliderInt>().value = 2;
                Assert.That(fill.enabledInHierarchy, Is.False);
                Assert.That(clear.enabledInHierarchy, Is.False);
            }
            finally
            {
                Undo.ClearUndo(window);
                window.DiscardChanges();
                window.Close();
            }
        }

        private static void Submit(Button button)
        {
            using var submit = NavigationSubmitEvent.GetPooled();
            submit.target = button;
            button.SendEvent(submit);
        }

        [TestCase(SpatialShapeKind.UnitVolume)]
        [TestCase(SpatialShapeKind.AttackPattern)]
        public void JsonRoundTrip_PreservesAllTwelveCanonicalDirections(SpatialShapeKind kind)
        {
            var even = Even;
            even.Add(even[0]);
            var config = SpatialShapeConfiguration.Create("test.shape", kind, even, Odd);
            string json = JsonUtility.ToJson(config);
            var restored = SpatialShapeConfiguration.Parse(json);
            Assert.That(restored.Validate(), Is.EqualTo(kind));
            Assert.That(restored.directions.Length, Is.EqualTo(12));
            Assert.That(restored.directions[0].triangles.Length, Is.EqualTo(3));
            Assert.That(JsonUtility.ToJson(restored), Is.EqualTo(json));
        }

        [Test]
        public void Export_RejectsMissingBasisAndIllegalTriangle()
        {
            Assert.Throws<ProjectHero.Logic.LogicDefinitionException>(() =>
                SpatialShapeConfiguration.Create("test", SpatialShapeKind.UnitVolume, Even, new List<TrianglePoint>()));
            Assert.Throws<ProjectHero.Logic.LogicDefinitionException>(() =>
                SpatialShapeConfiguration.Create("test", SpatialShapeKind.UnitVolume,
                    new[] { new TrianglePoint(0, 0, 1) }, Odd));
        }

        [Test]
        public void Import_RejectsTamperedGeneratedDirection()
        {
            var config = SpatialShapeConfiguration.Create("test", SpatialShapeKind.UnitVolume, Even, Odd);
            config.directions[4].triangles[0] = new TrianglePoint(99, 0, 1);
            Assert.Throws<ArgumentException>(() => SpatialShapeConfiguration.Parse(JsonUtility.ToJson(config)));
        }

        [Test]
        public void Import_RejectsWrongVersionMissingDirectionAndUnknownKind()
        {
            var config = SpatialShapeConfiguration.Create("test", SpatialShapeKind.UnitVolume, Even, Odd);
            config.version = 2;
            Assert.Throws<ArgumentException>(() => config.Validate());
            config.version = 1; config.kind = "0";
            Assert.Throws<ArgumentException>(() => config.Validate());
            config.kind = "UnitVolume"; config.directions[11] = null;
            Assert.Throws<ArgumentException>(() => config.Validate());
        }

        [Test]
        public void Apply_InvalidConfigurationDoesNotModifyAsset()
        {
            var asset = ScriptableObject.CreateInstance<AttackPattern>();
            try
            {
                asset.RelativeTriangles = Even;
                var before = JsonUtility.ToJson(asset);
                var config = SpatialShapeConfiguration.Create("test", SpatialShapeKind.AttackPattern, Even, Odd);
                config.directions[9].direction = 1;
                Assert.Throws<ArgumentException>(() => config.ApplyTo(asset));
                Assert.That(JsonUtility.ToJson(asset), Is.EqualTo(before));
            }
            finally { Object.DestroyImmediate(asset); }
        }

        [Test]
        public void SavedAssets_AreConsumedByExistingConverters()
        {
            var volume = ScriptableObject.CreateInstance<UnitVolume>();
            var pattern = ScriptableObject.CreateInstance<AttackPattern>();
            try
            {
                SpatialShapeConfiguration.Create("test.volume", SpatialShapeKind.UnitVolume, Even, Odd).ApplyTo(volume);
                SpatialShapeConfiguration.Create("test.pattern", SpatialShapeKind.AttackPattern, Even, Odd).ApplyTo(pattern);
                var actualVolume = LegacyGridDefinitionConverter.ConvertVolume("test.volume", volume);
                var actualPattern = LegacyGridDefinitionConverter.ConvertPattern("test.pattern", pattern);
                var expected = SpatialShapeConfiguration.Expand(Even, Odd);
                Assert.That(volume.Volumes.Count, Is.EqualTo(12));
                Assert.That(volume.ConfigurationId, Is.EqualTo("test.volume"));
                Assert.That(pattern.ConfigurationId, Is.EqualTo("test.pattern"));
                for (int i = 0; i < 12; i++)
                {
                    CollectionAssert.AreEqual(expected[i].Triangles, actualVolume.Directions[i].Triangles);
                    CollectionAssert.AreEqual(expected[i].Triangles, actualPattern.Directions[i].Triangles);
                }
                Assert.Throws<ArgumentException>(() =>
                    SpatialShapeConfiguration.Create("test", SpatialShapeKind.UnitVolume, Even, Odd).ApplyTo(pattern));
            }
            finally { Object.DestroyImmediate(volume); Object.DestroyImmediate(pattern); }
        }

        [Test]
        public void ReferenceVolume_JsonRoundTripPreservesIdAndDoesNotAddVolumeCellsToAttack()
        {
            var config = SpatialShapeConfiguration.Create("test.attack", SpatialShapeKind.AttackPattern,
                Even, Odd, "unit_volume.test");
            var restored = SpatialShapeConfiguration.Parse(JsonUtility.ToJson(config));
            Assert.That(restored.referenceVolumeId, Is.EqualTo("unit_volume.test"));
            CollectionAssert.AreEqual(SpatialShapeConfiguration.Expand(Even, Odd)[0].Triangles,
                SpatialShapeConfiguration.ToLogic(restored.directions[0].triangles));
        }

        [Test]
        public void ReferenceVolume_AssetPersistsReferenceAndConverterUsesOnlyAttackGeometry()
        {
            string volumePath = AssetDatabase.GenerateUniqueAssetPath("Assets/Tests/EditMode/Authoring/SpatialShapeVolumeProbe.asset");
            string patternPath = AssetDatabase.GenerateUniqueAssetPath("Assets/Tests/EditMode/Authoring/SpatialShapePatternProbe.asset");
            var volume = ScriptableObject.CreateInstance<UnitVolume>();
            var pattern = ScriptableObject.CreateInstance<AttackPattern>();
            try
            {
                SpatialShapeConfiguration.Create("unit_volume.test", SpatialShapeKind.UnitVolume, Odd, Even).ApplyTo(volume);
                AssetDatabase.CreateAsset(volume, volumePath);
                var config = SpatialShapeConfiguration.Create("test.attack", SpatialShapeKind.AttackPattern, Even, Odd, "unit_volume.test");
                config.ApplyTo(pattern, volume);
                AssetDatabase.CreateAsset(pattern, patternPath);
                AssetDatabase.SaveAssetIfDirty(pattern);
                Resources.UnloadAsset(pattern);
                pattern = AssetDatabase.LoadAssetAtPath<AttackPattern>(patternPath);
                Assert.That(pattern.AuthoringVolume, Is.EqualTo(volume));
                var converted = LegacyGridDefinitionConverter.ConvertPattern("test.attack", pattern);
                CollectionAssert.AreEqual(SpatialShapeConfiguration.Expand(Even, Odd)[0].Triangles, converted.Directions[0].Triangles);
            }
            finally
            {
                AssetDatabase.DeleteAsset(patternPath);
                AssetDatabase.DeleteAsset(volumePath);
                if (pattern != null && !AssetDatabase.Contains(pattern)) Object.DestroyImmediate(pattern);
                if (volume != null && !AssetDatabase.Contains(volume)) Object.DestroyImmediate(volume);
            }
        }

        [Test]
        public void ExistingAssetCatalog_CanRoundTripWithoutChangingGeometry()
        {
            foreach (var entry in LegacyIdMigrationManifest.Patterns)
            {
                var asset = AssetDatabase.LoadAssetAtPath<AttackPattern>(AssetDatabase.GUIDToAssetPath(entry.AssetGuid));
                Assert.That(asset, Is.Not.Null, entry.AssetName);
                var expected = LegacyGridDefinitionConverter.ConvertPattern(entry.FinalAttackPatternId, asset);
                var file = SpatialShapeConfiguration.Create(entry.FinalAttackPatternId, SpatialShapeKind.AttackPattern,
                    asset.RelativeTriangles, asset.RelativeTrianglesOdd);
                AssertTable(file, expected.Directions);
            }
            foreach (var entry in LegacyIdMigrationManifest.Volumes)
            {
                var asset = AssetDatabase.LoadAssetAtPath<UnitVolume>(AssetDatabase.GUIDToAssetPath(entry.AssetGuid));
                Assert.That(asset, Is.Not.Null, entry.AssetName);
                var expected = LegacyGridDefinitionConverter.ConvertVolume(entry.FinalVolumeSpecId, asset);
                var file = SpatialShapeConfiguration.Create(entry.FinalVolumeSpecId, SpatialShapeKind.UnitVolume,
                    SpatialShapeConfiguration.ToLegacy(expected.Directions[0].Triangles),
                    SpatialShapeConfiguration.ToLegacy(expected.Directions[1].Triangles));
                AssertTable(file, expected.Directions);
            }
        }

        private static void AssertTable(SpatialShapeConfiguration config,
            IReadOnlyList<ProjectHero.Logic.Grid.DirectionalTriangleSet> table)
        {
            var restored = SpatialShapeConfiguration.Parse(JsonUtility.ToJson(config));
            for (int i = 0; i < 12; i++)
                CollectionAssert.AreEqual(table[i].Triangles, SpatialShapeConfiguration.ToLogic(restored.directions[i].triangles));
        }
    }
}
