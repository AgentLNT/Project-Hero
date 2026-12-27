using UnityEngine;
using UnityEditor;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using ProjectHero.UnityView;
public static class WarriorMotionExport
{
    const string Folder = "Assets/QuaterniusRPGTest/";
    [System.Serializable] class Pose { public Vector3 p; public Quaternion q; }
    [System.Serializable] class Frame { public Pose[] bones; }
    [System.Serializable] class Clip { public string name; public float fps; public Frame[] frames; }
    [System.Serializable] class Part {
        public string name; public Vector3[] verts; public int[] tris, groups, idx; public float[] weights;
        public Color[] colors;
    }
    [System.Serializable] class Rig {
        public string[] names; public int[] parents; public Frame rest;
        public List<Part> parts = new(); public List<Clip> clips = new();
    }
    public static void Run(){
        var profile=AssetDatabase.LoadAssetAtPath<CombatAnimationProfile>(Folder+"WarriorMotion.asset");
        var model=Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(Folder+"Warrior.fbx"));
        model.transform.SetPositionAndRotation(Vector3.zero,Quaternion.identity);
        var bones=model.GetComponentsInChildren<Transform>(true).Single(t=>t.name=="CharacterArmature").GetComponentsInChildren<Transform>(true);
        int Index(Transform t)=>System.Array.IndexOf(bones,t);
        Frame Sample()=>new Frame{bones=bones.Select(t=>new Pose{p=t.position,q=t.rotation}).ToArray()};
        var rig=new Rig{names=bones.Select(t=>t.name).ToArray(),parents=bones.Select(t=>Index(t.parent)).ToArray(),rest=Sample()};
        void Export(string name, Mesh m, Transform node, Material[] materials,Transform[] skin=null){
            var part = new Part{name=name, verts=m.vertices.Select(v=>node.TransformPoint(v)).ToArray(),tris=m.triangles,
                groups=Enumerable.Range(0,m.subMeshCount).SelectMany(i=>Enumerable.Repeat(i,(int)m.GetIndexCount(i)/3)).ToArray(),
                colors=materials.Select(mat=>mat && mat.HasProperty("_Color")?mat.GetColor("_Color"):Color.gray).ToArray()};
            if(skin!=null){
                var bind=m.bindposes;
                var matrices=skin.Select((t,i)=>t.localToWorldMatrix*bind[i]).ToArray();
                var positions=m.vertices;
                var bw=m.boneWeights;
                for(int j=0;j<positions.Length;j++){
                    var w=bw[j];var pos=positions[j];
                    part.verts[j]=matrices[w.boneIndex0].MultiplyPoint3x4(pos)*w.weight0+
                        matrices[w.boneIndex1].MultiplyPoint3x4(pos)*w.weight1+
                        matrices[w.boneIndex2].MultiplyPoint3x4(pos)*w.weight2+
                        matrices[w.boneIndex3].MultiplyPoint3x4(pos)*w.weight3;
                }
                int Bone(int i)=>i<skin.Length?Index(skin[i]):-1;
                part.idx=m.boneWeights.SelectMany(w=>new[]{Bone(w.boneIndex0),Bone(w.boneIndex1),Bone(w.boneIndex2),Bone(w.boneIndex3)}).ToArray();
                part.weights=m.boneWeights.SelectMany(w=>new[]{w.weight0,w.weight1,w.weight2,w.weight3}).ToArray();
            }else{part.idx=new[]{Index(node.parent)};part.weights=new[]{1f};}
            rig.parts.Add(part);
        }
        foreach(var r in model.GetComponentsInChildren<SkinnedMeshRenderer>(true)) Export(r.name,r.sharedMesh,r.transform,r.sharedMaterials,r.bones);
        foreach(var f in model.GetComponentsInChildren<MeshFilter>(true)){
            Export(f.name,f.sharedMesh,f.transform,f.GetComponent<MeshRenderer>().sharedMaterials);
            if(f.name=="Warrior_Sword")foreach(var w in profile.Weapons)Export(w.Mesh.name,w.Mesh,f.transform,w.Materials);
        }
        // Read the source clips by stable file ID even after the profile has been rebound.
        AnimationClip Source(long id) => AssetDatabase.LoadAllAssetsAtPath(Folder+"Warrior.fbx")
            .OfType<AnimationClip>().Single(c => AssetDatabase.TryGetGUIDAndLocalFileIdentifier(c, out string _, out long fileId) && fileId == id);
        void Extract(string name, AnimationClip c, int frames) {
            Debug.Log($"Source {name}: {c.name} {c.length} {c.frameRate}");
            var a=new Clip{name=name,fps=60,frames=new Frame[frames+1]};
            for(int i=0;i<a.frames.Length;i++){
                profile.Idle.SampleAnimation(model,0);
                c.SampleAnimation(model,c.length*i/frames);
                a.frames[i]=Sample();
            }
            rig.clips.Add(a);
        }
        foreach(var name in new[]{"HammerAttack","SpearAttack","HammerDrivenFall","SpearDrivenFall","SwordDrivenFall",
                "HammerKnockback","SpearKnockback","SwordKnockback"}) {
            var c=AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder+"Arms/"+name+".anim");
            Extract(name,c,Mathf.RoundToInt(c.length*60));
        }
        Extract("SwordAttack", Source(-1108164523259347411L), 60);
        Extract("SwordQuick", Source(1158634745205866218L), 40);
        Extract("SwordCleave", AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder+"KayKitMotion/WarriorCleave.anim"), 64);
        Extract("SwordThrust", AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder+"KayKitMotion/WarriorThrust.anim"), 96);
        File.WriteAllText("Logs/WarriorRig.json",JsonUtility.ToJson(rig));
        Object.DestroyImmediate(model);
    }
}
