using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using ProjectHero.UnityView;

public static class WarriorMotionImport
{
    const string Folder = "Assets/QuaterniusRPGTest/";
    [System.Serializable] class Pose { public float s; public Vector3 p; public Quaternion q; }
    [System.Serializable] class Frame { public Pose[] bones; }
    [System.Serializable] class Clip
    {
        public string name;
        public string[] names;
        public float fps;
        public Frame[] frames;
        public int holdStart, holdEnd;
    }
    [System.Serializable] class Export { public Clip[] clips; }

    public static void Run()
    {
        var root = AssetDatabase.LoadAssetAtPath<CombatAnimationProfile>(Folder + "WarriorMotion.asset");
        var export = JsonUtility.FromJson<Export>(File.ReadAllText("Logs/WarriorBake.json"));
        var model = Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "Warrior.fbx"));
        try
        {
            model.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            var bones = model.GetComponentsInChildren<Transform>(true).ToDictionary(t => t.name);
            var restScale = bones.ToDictionary(k => k.Key, k => k.Value.localScale);
            var template = AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "Arms/HammerAttack.anim");
            // Build all three channel groups from the skeleton. Some source clips
            // contain position keys only for the pelvis and foot targets.
            var paths = AnimationUtility.GetCurveBindings(template).Select(b => b.path).Distinct().ToArray();
            if (!paths.Contains("CharacterArmature/Root")) throw new InvalidDataException("Missing travel root");
            var channels = paths.SelectMany(path => new[] { "m_LocalPosition.", "m_LocalRotation.", "m_LocalScale." }
                .SelectMany(prop => (prop == "m_LocalRotation." ? "xyzw" : "xyz").Select(axis =>
                    EditorCurveBinding.FloatCurve(path, typeof(Transform), prop + axis)))).ToArray();
            var baked = new Dictionary<string, AnimationClip>();
            var grips = new Dictionary<string, Vector3>();
            foreach (var data in export.clips)
            {
                if (data.frames.Length < 2 || data.fps != 60) throw new InvalidDataException(data.name);
                // These two unweighted, root-relative helpers are independent
                // of both shoulder chains. Blend the evaluated grip targets in
                // model space alongside the local bone rotations.
                if (!data.name.StartsWith("Sword") && data.name.EndsWith("DrivenFall"))
                {
                    foreach (string side in new[] { "L", "R" })
                    {
                        int target = System.Array.IndexOf(data.names, "PoleTarget." + side);
                        int hand = System.Array.IndexOf(data.names, "Fist1." + side);
                        foreach (var frame in data.frames) frame.bones[target] = frame.bones[hand];
                    }
                    var right = data.frames[0].bones[System.Array.IndexOf(data.names, "Fist1.R")];
                    var left = data.frames[0].bones[System.Array.IndexOf(data.names, "Fist1.L")];
                    grips[data.name] = Quaternion.Inverse(right.q) * (left.p - right.p);
                }
                float duration = (data.frames.Length - 1) / data.fps;
                var bindings = channels;
                var absolute = new Dictionary<Transform, float>();
                var nodes = bindings.Select(b => model.transform.Find(b.path)).ToArray();
                var curves = bindings.Select(_ => new AnimationCurve()).ToArray();
                var previous = new Dictionary<Transform,Quaternion>();
                for (int i = 0; i < data.frames.Length; i++)
                {
                    var frame = data.frames[i];
                    for (int j = 0; j < data.names.Length; j++)
                    {
                        var t = bones[data.names[j]];
                        var pose = frame.bones[j];
                        // Blender supplies absolute isotropic scale. Compensate each child
                        // separately so the hand socket and the weapon stay rigid.
                        float s = Mathf.Abs(pose.s - 1) < .0001f ? 1 : pose.s;
                        if (!(s > .5f && s < 1.5f)) throw new InvalidDataException(t.name);
                        float parent = t.parent == model.transform ? 1 : absolute[t.parent];
                        absolute[t] = s;
                        t.localScale = restScale[t.name] * (s / parent);
                        t.SetPositionAndRotation(pose.p, pose.q.normalized);
                        var q = t.localRotation;
                        if (previous.TryGetValue(t, out var last) && Quaternion.Dot(q,last) < 0)
                            q = new Quaternion(-q.x,-q.y,-q.z,-q.w);
                        previous[t] = q;
                    }
                    for (int j = 0; j < nodes.Length; j++)
                    {
                        var prop = bindings[j].propertyName;
                        var axis = "xyzw".IndexOf(prop[prop.Length-1]);
                        var t = nodes[j];
                        float value = prop.StartsWith("m_LocalPosition.") ? t.localPosition[axis]
                            : prop.StartsWith("m_LocalRotation.") ? previous[t][axis]
                            : prop.StartsWith("m_LocalScale.") ? t.localScale[axis]
                            : throw new InvalidDataException(prop);
                        curves[j].AddKey(i / data.fps, value);
                    }
                }
                for (int j = 0; j < curves.Length; j++)
                {
                    var keys = curves[j].keys;
                    if (keys.All(k => Mathf.Abs(k.value - keys[0].value) < .000001f))
                        curves[j] = AnimationCurve.Constant(0, duration, keys[0].value);
                    else
                        for (int i = 0; i < keys.Length; i++)
                        {
                            // The game samples fractional frames during recovery. Flat
                            // tangents prevent overshoot at either end of a held pose.
                            if (data.holdEnd > data.holdStart && i >= data.holdStart && i <= data.holdEnd)
                                curves[j].MoveKey(i, new Keyframe(keys[i].time, keys[i].value, 0, 0));
                            else curves[j].SmoothTangents(i, 0);
                        }
                }
                var clip = new AnimationClip { name = data.name + "Blender", frameRate = data.fps };
                // Omit scale curves on rigid subtrees and retain the complete pose channels.
                var selected = Enumerable.Range(0, bindings.Length).Where(j =>
                    !bindings[j].propertyName.StartsWith("m_LocalScale.") || curves[j].length > 2).ToArray();
                AnimationUtility.SetEditorCurves(clip, selected.Select(j => bindings[j]).ToArray(),
                    selected.Select(j => curves[j]).ToArray());
                // Sign continuity is already enforced above. Unity's additional
                // pass recomputes rotation tangents across the contact plateau.
                if (data.holdEnd <= data.holdStart) clip.EnsureQuaternionContinuity();
                if (Mathf.Abs(clip.length - duration) > .00001f) throw new InvalidDataException(clip.name);
                var path = Folder + "Arms/" + clip.name + ".anim";
                var existing = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                if (existing)
                {
                    EditorUtility.CopySerialized(clip, existing);
                    Object.DestroyImmediate(clip);
                    clip = existing;
                    EditorUtility.SetDirty(existing);
                }
                else AssetDatabase.CreateAsset(clip, path);
                baked.Add(data.name, clip);
            }
            AnimatorController Reactions(string style)
            {
                var path = Folder + "Arms/" + style + "Reactions.controller";
                var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
                if (!controller)
                {
                    controller = AnimatorController.CreateAnimatorControllerAtPath(path);
                    controller.AddParameter("HitAngle", AnimatorControllerParameterType.Float);
                }
                var machine = controller.layers[0].stateMachine;
                foreach (var action in new[] { "Knockback", "DrivenFall" })
                {
                    var state = machine.states.Select(s => s.state).SingleOrDefault(s => s.name == action)
                        ?? machine.AddState(action, new Vector3(300, action == "Knockback" ? 60 : 160));
                    var tree = state.motion as BlendTree;
                    if (!tree)
                    {
                        tree = new BlendTree { name = action + " by source angle" };
                        AssetDatabase.AddObjectToAsset(tree, controller);
                        state.motion = tree;
                    }
                    tree.blendType = BlendTreeType.Simple1D;
                    tree.blendParameter = "HitAngle";
                    tree.useAutomaticThresholds = false;
                    tree.minThreshold = -180;
                    tree.maxThreshold = 180;
                    // Existing unsuffixed reactions are the front hit. Repeat the
                    // rear clip at both ends for a seamless -180 / +180 wrap.
                    tree.children = new[] { "Back", "Left", "", "Right", "Back" }
                        .Select((side, i) => new ChildMotion { motion = baked[style + side + action],
                            threshold = (i - 2) * 90, timeScale = 1 }).ToArray();
                    state.speed = 0; // The combat clock supplies the normalized time.
                    EditorUtility.SetDirty(tree);
                    EditorUtility.SetDirty(state);
                }
                EditorUtility.SetDirty(controller);
                return controller;
            }
            void Bind(CombatAnimationProfile profile, string style)
            {
                profile.DirectionalReactions = Reactions(style);
                profile.ReactionGrip = grips.TryGetValue(style + "DrivenFall", out var grip) ? grip : Vector3.zero;
                profile.DrivenFall = baked[style + "DrivenFall"];
                profile.Knockback = baked[style + "Knockback"];
                profile.Attack = baked[style + "Attack"];
                profile.FullBodyAttack = true;
                profile.Release = style == "Hammer" ? 40f/90 : style == "Spear" ? 22f/60 : 24f/60;
                profile.Contact = style == "Hammer" ? 58f/90 : style == "Spear" ? 30f/60 : 33f/60;
                EditorUtility.SetDirty(profile);
            }
            var variants = root.Variants.ToList();
            void Variant(string id, string name, int release, int impact)
            {
                var clip = baked[name];
                float frames = clip.length * clip.frameRate;
                var v = new CombatAnimationProfile.AttackVariant
                    { ActionId = "action." + id, Clip = clip, Release = release / frames, Contact = impact / frames };
                int index = variants.FindIndex(old => old.ActionId == v.ActionId);
                if (index < 0) variants.Add(v);
                else variants[index] = v;
            }
            Variant("quick_slash", "SwordQuick", 10, 14);
            Variant("wide_cleave", "SwordCleave", 10, 15);
            Variant("whirlwind", "SwordWhirlwind", 16, 30);
            Variant("spear_thrust", "SwordThrust", 18, 26);
            root.Variants = variants.ToArray();
            var sword = model.GetComponentsInChildren<MeshFilter>(true).Single(m => m.name == "Warrior_Sword");
            root.NativeWeaponNode = sword.name;
            root.StrikePoint = sword.sharedMesh.vertices.OrderByDescending(v => v.sqrMagnitude).First();
            Bind(root, "Sword");
            foreach (var w in root.Weapons) Bind(w.Motion, w.Motion.Style.ToString());
            AssetDatabase.SaveAssets();
        }
        finally { Object.DestroyImmediate(model); }
    }
}
