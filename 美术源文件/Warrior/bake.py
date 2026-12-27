"""Bake evaluated Blender bones in Unity model coordinates, no root motion."""
import bpy, json
from pathlib import Path
from mathutils import Matrix
C=Matrix(((1,0,0),(0,0,1),(0,1,0))).to_4x4()
D=Matrix.Diagonal((1,1,-1,1))
result=[]
for scene in bpy.data.scenes:
    if not scene.name.startswith(('Sword','Hammer','Spear')):continue
    bpy.context.window.scene=scene
    rig=next(o for o in scene.objects if o.type=='ARMATURE')
    bones=[b for b in rig.data.bones if 'basis_fix' in b]
    fix={b.name:Matrix([b['basis_fix'][i:i+4] for i in range(0,16,4)]).inverted() for b in bones}
    clip=dict(name=scene.name,names=list(fix),fps=scene.render.fps,frames=[])
    if 'Hold end' in scene.timeline_markers:
        clip['holdStart']=scene.timeline_markers['Impact'].frame
        clip['holdEnd']=scene.timeline_markers['Hold end'].frame
    result.append(clip)
    for t in range(scene.frame_end+1):
        scene.frame_set(t)
        pose=rig.evaluated_get(bpy.context.evaluated_depsgraph_get()).pose.bones
        frame=[]
        for n in fix:
            m=C@pose[n].matrix@fix[n]@D
            p=m.translation
            q=m.to_quaternion()
            frame.append(dict(s=m.to_scale().x,p=dict(zip('xyz',p)),q=dict(zip('wxyz',q))))
        clip['frames'].append(dict(bones=frame))
    print('Baked',scene.name,len(clip['frames']),flush=True)
out=Path(bpy.data.filepath).parents[2]/'Logs'/'WarriorBake.json'
out.parent.mkdir(parents=True, exist_ok=True)
out.write_text(json.dumps(dict(clips=result),allow_nan=False))


