"""Run in Blender from the project directory after exporting WarriorRig.json."""
from pathlib import Path
from math import radians, sin, pi, sqrt
import json
import bpy
from mathutils import Matrix as M, Vector as V, Quaternion as Q

ROOT = Path.cwd()
SRC = Path(__file__).resolve().parent
rig = json.loads((ROOT/'Logs/WarriorRig.json').read_text())
names = rig['names']
parents = {n:names[i] if i>=0 else None for n,i in zip(names,rig['parents'])}
C = M(((1,0,0),(0,0,1),(0,1,0))).to_4x4()
D = M.Diagonal((1,1,-1,1))

def decode(frame):
    out = {}
    for n,b in zip(names,frame['bones']):
        q = b['q']
        out[n] = M.Translation(V(tuple(b['p'][k] for k in 'xyz'))) @ Q(tuple(q[k] for k in 'wxyz')).to_matrix().to_4x4()
    return out

def local(a,n):
    p=parents[n]
    return a[p].inverted() @ a[n] if p else a[n]

def rot(x=0,y=0,z=0):
    return M.Rotation(radians(y),4,'Y') @ M.Rotation(radians(x),4,'X') @ M.Rotation(radians(z),4,'Z')

def around(a,n,r):
    pivot=a[n].translation
    delta=M.Translation(pivot) @ r @ M.Translation(-pivot)
    chain={n}
    for child in names:
        if parents[child] in chain: chain.add(child)
        if child in chain: a[child]=delta @ a[child]

def sample(src,t):
    i=min(len(src)-2,int(t))
    return {n:src[i][n].lerp(src[i+1][n],t-i) for n in names}

# Monotone cubic timing. Keep velocity through intermediate keys and
# flatten extrema, particularly at the top of the arc and at foot plants.
def spline(t,keys):
    if t<=keys[0][0]: return keys[0][1:]
    if t>=keys[-1][0]: return keys[-1][1:]
    i=next(i for i,k in enumerate(keys) if k[0]>t)-1
    dt=keys[i+1][0]-keys[i][0]
    u=(t-keys[i][0])/dt
    def slope(j,k):
        if j==0 or j==len(keys)-1: return 0
        def rate(l): return (keys[l+1][k]-keys[l][k])/(keys[l+1][0]-keys[l][0])
        a,b=rate(j-1),rate(j)
        return 2*a*b/(a+b) if a*b>0 else 0
    return [keys[i][k]+(keys[i+1][k]-keys[i][k])*u*u*(3-2*u)+
            dt*u*(1-u)*((1-u)*slope(i,k)-u*slope(i+1,k)) for k in range(1,len(keys[0]))]

def leg(a,s,p,bend):
    x,y,z='UpperLeg.'+s,'LowerLeg.'+s,'LowerLeg.'+s+'_end'
    hip,knee,ankle=[a[n].translation for n in (x,y,z)]
    l,h=(knee-hip).length,(ankle-knee).length
    d=min((p-hip).length,l+h-.0001)
    axis=(p-hip).normalized()
    k=(l*l-h*h+d*d)/(2*d)
    out=(bend-axis*bend.dot(axis)).normalized()
    new=axis*k+out*sqrt(max(0,l*l-k*k))
    around(a,x,(knee-hip).rotation_difference(new).to_matrix().to_4x4())
    around(a,y,(a[z].translation-a[y].translation).rotation_difference(axis*d-new).to_matrix().to_4x4())
    a['Foot.'+s].translation=hip+axis*d

# Frame, source frame, pelvis height, forward, weight shift, pelvic turn,
# spine pitch, side bend, chest turn, head counter, lead and rear step.
HAMMER=[
 (0,0,1.118,.13,0,0,0,0,0,0,0,0),
 (10,5,.99,-.03,.07,6,9,4,4,-6,0,0),
 (23,25,1.02,-.14,.12,14,-8,-4,4,4,0,0),
 (34,38,1.08,-.16,.13,11,-29,3,-2,18,0,0),
 (40,40,1.01,-.11,.10,4,-37,6,-4,25,.03,0),
 (46,42,.96,.10,.06,-5,-28,6,4,17,.37,0),
 (51,46,1.01,.55,-.04,-9,-13,4,7,8,.85,.28),
 (54,50,.99,.89,-.09,-8,1,1,6,-2,1,.67),
 (58,58,.87,1.23,-.08,-2,16,0,2,-11,1,.94),
 (61,65,.81,1.29,-.07,-3,18,3,1,-14,1,1),
 (65,67,.85,1.25,-.07,-3,16,2,1,-11,1,1),
 (70,69,.88,1.15,-.07,-2,13,1,0,-10,1,.97),
 (78,79,.95,.61,.02,3,6,-4,-1,-5,.80,.23),
 (85,85,1.12,.21,.02,2,-3,-2,0,2,.13,0),
 (90,90,1.118,.13,0,0,0,0,0,0,0,0)]
SPEAR=[
 (0,0,1.118,.13,0,0,0,0,0,0,0,0),
 (9,6,1.03,.04,.05,-6,3,-4,-6,-2,0,0),
 (18,19,.86,-.24,.14,-14,-6,-12,-13,5,0,0),
 (22,22,.82,-.27,.15,-12,-9,-14,-16,6,.06,0),
 (25,23,.90,.05,.09,-2,-6,-11,-14,3,.51,.03),
 (28,27,.96,.96,-.06,4,1,-4,-6,0,1,.58),
 (30,30,.89,1.53,-.12,2,2,0,-2,-2,1,.95),
 (32,31,.85,1.60,-.13,2,3,0,-2,-2,1,1),
 (36,34,.89,1.51,-.12,1,1,0,-1,-1,1,1),
 (41,43,.93,1.18,-.08,-4,-2,-1,-1,2,1,.84),
 (50,53,1.01,.34,.05,-3,-3,-4,-3,2,.48,.10),
 (60,60,1.118,.13,0,0,0,0,0,0,0,0)]

def attack(src,t,hammer):
    phase,height,fwd,side,twist,pitch,roll,turn,look,lead,trail=spline(t,HAMMER if hammer else SPEAR)
    a=sample(src,phase)
    if t==0 or t==len(src)-1:return a
    # Extra lateral coil and drive for the distant battle camera.
    power,=spline(t,[(0,0),(40,0),(52,.62),(58,1),(64,1),(88,0)] if hammer else
                    [(0,0),(22,0),(27,.42),(30,1),(35,1),(55,0)])
    fwd+=power*(.29 if hammer else .38)
    if hammer:
        pitch+=spline(t,[(0,0),(28,-3),(40,-8),(50,-6),(58,0)])[0]
        # Keep the raised head of the hammer outside the helmet silhouette.
        roll+=spline(t,[(24,0),(39,4),(47,5),(55,0)])[0]
    else:
        turn+=spline(t,[(0,0),(22,-16),(26,-9),(30,0)])[0]
        # Pull back through the front shoulder before driving straight ahead.
        side+=spline(t,[(10,0),(22,.06),(27,0)])[0]
    delta=V((side,height,fwd))-a['Body'].translation
    for n in names[names.index('Body'):names.index('Foot.L')]:
        a[n].translation+=delta
    around(a,'Hips',rot(y=twist))
    around(a,'Abdomen',rot(pitch*.62,0,roll*.60))
    around(a,'Torso',rot(pitch*.38,turn,roll*.40))
    around(a,'Neck',rot(look,-.65*(twist+turn),-.52*roll))
    for s,step,travel,sign in [('L',lead,1.39 if hammer else 1.86,-1),('R',trail,1.09 if hammer else 1.43,1)]:
        lift=sin(pi*step)
        target=src[0]['Foot.'+s].translation+V((sign*.085*step,.20*lift,step*travel))
        leg(a,s,target,V((sign*.33,0,1)))
        around(a,'Foot.'+s,rot(lift*(-13 if s=='L' else 28),sign*8*step,0))
    # Author travel on Root. Unity transfers it to the visual child only.
    drive,=spline(t,[(0,0),(40,0),(51,.27),(58,.60),(65,.60),(78,.24),(90,0)] if hammer else
                     [(0,0),(22,0),(27,.32),(30,.82),(36,.82),(44,.43),(55,0),(60,0)])
    a['Root'].translation.z+=drive+power*(.29 if hammer else .38)
    return a

# The game stretches 0..14 to the first displacement, 14..23 through
# the slide and 23..40 through the rise. Never cross those boundaries.
# Frame, source time, height offset, lateral drift, twist, upper curl,
# head lag, left/right heel offsets and weapon follow-through.
FALL=[
 (0,0,0,0,0,0,0,0,0,0),
 (2,1.9,-.04,.02,-4,6,7,0,0,4),
 (4,4,.015,.045,-8,1,2,.035,0,2),
 (6,6.8,.045,.085,-12,-6,-8,.09,.01,-6),
 (9,10,.08,.13,-14,-8,-7,.12,.01,-13),
 (12,12.3,.07,.14,-10,-3,4,.12,.08,-8),
 (14,14,-.045,.13,-6,0,3,.07,.09,0),
 (15.5,15.8,-.035,.115,-4,3,5,.08,.07,3),
 (17,17.3,-.02,.10,-3,6,5,.11,.04,6),
 (19,19,0,.07,0,6,4,.14,.01,10),
 (20,20,.01,.05,0,1,1,.12,0,5),
 (21,21,-.01,.04,0,0,0,.07,0,-4),
 (23,23,0,.03,0,0,0,0,0,-9),
 (25,25,0,.06,4,4,2,0,0,-6),
 (28,28,-.02,.13,7,5,3,0,0,3),
 (31,31,-.02,.14,8,2,3,0,0,7),
 (34,34,-.03,.06,4,5,0,0,0,4),
 (37,37,.02,-.03,-3,-2,-3,0,0,-3),
 (40,40,0,0,0,0,0,0,0,0)]
def fall(src,t,style):
    phase,dy,dx,twist,curl,look,L,R,lag=spline(t,FALL)
    dy+=spline(t,[(0,0),(4,0),(9,.12),(14,.025),(19,0)])[0]
    L+=spline(t,[(0,0),(8,.18),(15,.13),(20,0)])[0]
    if t<=14:dx*=.25
    elif t<19:dx*=.25+.75*(t-14)/5
    a=sample(src,phase)
    if t in (0,40):return a
    for n in names[names.index('Body'):names.index('Foot.L')]:
        a[n].translation+=V((dx,dy,0))
    around(a,'Hips',rot(y=twist))
    around(a,'Abdomen',rot(curl*.65))
    around(a,'Torso',rot(curl*.35,-twist*.5))
    around(a,'Neck',rot(look,-twist*.5))
    # Absorb the landing through the neck without pulling either hand off
    # the shaft. The slide and rise still meet at the original frame 23.
    settle,=spline(t,[(19,0),(20,-.025),(21,-.075),(23,0)])
    shift(a,'Neck',V((0,settle,0)))
    for s,dh,side in [('L',L,-1),('R',R,1)]:
        foot='Foot.'+s
        target=a[foot].translation+V((dh*side,dh,0))
        hip,knee,ankle=[a[n].translation for n in ('UpperLeg.'+s,'LowerLeg.'+s,'LowerLeg.'+s+'_end')]
        leg(a,s,target,knee-hip+V((side*.015,0,0)))
        around(a,foot,rot(-110*dh,side*40*dh))
    if style=='Sword':
        around(a,'UpperArm.L',rot(lag,lag,-lag))
        around(a,'UpperArm.R',rot(-lag*.4,lag))
    else:
        # Roll the polearm across the chest as the back meets the floor.
        # Keep the rear ferrule above ground and both targets in reach.
        bank,=spline(t,[(0,0),(8,0),(14,18),(18,52),(21,59),(24,53),(29,9),(34,0),(40,0)])
        if style=='Hammer':bank*=.24
        pivot=a['Fist.R'].translation
        r=M.Translation(pivot) @ rot(lag*.65,0,bank) @ M.Translation(-pivot)
        grip=['Fist.L','Fist.R','Fist1.L','Fist1.R','Weapon.R']
        for n in grip:a[n]=r@a[n]
        if style=='Spear':
            clearance,=spline(t,[(23,0),(25,.08),(27,.24),(28,.22),(30,.04),(32,0)])
            for n in grip:a[n].translation.y+=clearance
        for i in range(6):
            for s in ('L','R'):
                top,elbow,wrist=[a[j+s].translation for j in ('UpperArm.','LowerArm.','Fist.')]
                length=(top-elbow).length+(src[0]['LowerArm.'+s].translation-src[0]['Fist.'+s].translation).length
                excess=(wrist-top).length-length+.005
                if excess>0:
                    for n in grip:a[n].translation+=excess*(top-wrist).normalized()
    return a

# Release, contact, end. Author the contact pose in model space. Only the
# visual pivot travels. The combat anchor is owned by the simulation.
SWORD={'SwordQuick':(10,14,40),'SwordAttack':(24,33,60),
       'SwordCleave':(10,15,64),'SwordThrust':(18,26,96),'SwordWhirlwind':(16,30,64)}

# Recovery is mapped to the action's remaining ticks. These flat sections
# each cover three ticks of a 30-tick recovery, without delaying the hit.
CUT_HOLD={'SwordQuick':3,'SwordCleave':5,'SwordAttack':3}

def motion_frame(title,t):
    # The hammer arrests at the floor before the shoulders settle. The spear
    # continues through contact and only slows down near full extension.
    if title=='HammerAttack' and t>58:
        return spline(t,[(58,58),(60,58),(63,61),(69,67.8),(80,80),(90,90)])[0]
    if title=='SpearAttack' and t>30:
        return spline(t,[(30,30),(33,31.65),(36,34.6),(43,43),(60,60)])[0]
    if title.endswith('DrivenFall') and t>23:
        # Roll onto the hip, bring the planted leg under the body, then
        # stand. Give the fast forward weight transfer more frames.
        return spline(t,[(23,23),(25,24.95),(28,27.65),(31,29.95),
                         (34,32.35),(37,35.5),(40,40)])[0]
    if title not in CUT_HOLD:return t
    _,hit,end=SWORD[title]
    if t<=hit:return t
    hold=CUT_HOLD[title]
    age=max(0,t-hit-hold)
    # The wide swing traverses almost two source frames per game tick.
    # Ease out of the plateau before catching up during the slower recovery.
    ramp=6 if title=='SwordCleave' else 0
    if age<ramp:return hit+age*age/(2*ramp)
    u=min(1,(age-ramp)/((end-hit-hold)*.65-ramp))
    return hit+age-ramp*.5+(hold+ramp*.5)*u*u*(3-2*u)

def shift(a,root,delta):
    chain={root}
    for n in names:
        if parents[n] in chain:chain.add(n)
        if n in chain:a[n].translation+=delta

def sword(src,t,title):
    release,hit,end=SWORD[title]
    quick=title=='SwordQuick'
    sweep=title=='SwordCleave'
    spin=title=='SwordWhirlwind'
    thrust=title=='SwordThrust'
    r,h=release,hit
    # Delay the wrist until late in the windup. Accelerate into impact
    # and linger briefly beyond it, then recover from the outside.
    if spin:
        phase,yaw,drop,tilt=spline(t,[(0,0,0,0,0),(10,6,-24,.09,4),(16,10,-47,.22,9),
            (23,12,8,.14,3),(30,15,104,.025,-3),(38,23,215,.065,0),
            (45,36,310,.17,8),(51,48,361,.18,12),(58,57,370,.065,4),(64,64,360,0,0)])
        a=sample(src,phase)
        shift(a,'Body',V((0,-drop,0)))
        around(a,'Abdomen',rot(tilt))
        # Keep the free hand clear of the waist through the back half of
        # the turn. The pivot and the blade keep rotating without a stop.
        bank,=spline(t,[(10,0),(19,-5),(30,0),(39,6),(49,0)])
        around(a,'Torso',rot(z=bank))
        around(a,'Neck',rot(z=-bank*.75))
        around(a,'UpperArm.L',rot(0,0,-48*sin(pi*t/end)+bank*1.35))
        for s,sign in [('L',-1),('R',1)]:
            lift=sin(pi*max(0,min(1,(t-(14 if s=='L' else 32))/20)))
            leg(a,s,a['Foot.'+s].translation+V((0,.17*lift,0)),V((sign*.4,0,1)))
        around(a,'Root',rot(y=yaw))
        return a
    over=h+(3 if quick else 5)
    tail=h+.54*(end-h)
    phase,coil,follow,load,step=spline(t,[
        (0,0,0,0,0,0),(r*.45,r*.32,.41,0,.57,0),
        (r,r,1,0,1,.08),(r+(h-r)*.48,r+(h-r)*.27,.63,0,.48,.62),
        (h,h,0,0,0,1),(over,h+(3 if quick else 6),0,1,.43,1),
        (tail,h+.42*(end-h),0,.56,.29,.85),
        (h+.82*(end-h),h+.78*(end-h),0,-.1,.1,.13),(end,end,0,0,0,0)])
    a=sample(src,phase)
    if t==0 or t==end:return a
    travel=(.70 if thrust else .60 if quick else .54 if sweep else .65)
    drive=travel*step
    shift(a,'Body',V((-.09*coil+.10*follow,-.23*load,drive-.28*coil+.10*follow)))
    turn=(-31 if sweep else -17 if quick else -23)*coil + (32 if sweep else 19)*follow
    pitch=(-10 if thrust else -14 if quick else -23)*coil+13*follow
    around(a,'Hips',rot(y=turn*.42))
    around(a,'Abdomen',rot(pitch*.55,turn*.23,-10*coil+5*follow))
    around(a,'Torso',rot(pitch*.45,turn*.35))
    around(a,'Neck',rot(-.65*pitch,-.78*turn))
    around(a,'UpperArm.L',rot(16*coil,-26*follow,-46*coil-32*follow))
    if not thrust:
        around(a,'UpperArm.R',rot(-10*coil,(-23 if sweep else -8)*coil,8*coil))
    for s,sign in [('R',1),('L',-1)]:
        lead=s=='R'
        pace,=spline(t,[(0,0),(r*.59 if lead else r,0),(h-1 if lead else h+2,1),
                        (tail if lead else over,1),(end if lead else tail+.25*(end-h),0)])
        lift=sin(pi*pace)
        pos=src[0]['Foot.'+s].translation+V((.12*sign*pace,.18*lift,pace*(travel+(.23 if lead else -.03))))
        leg(a,s,pos,V((sign*.45,0,1)))
        around(a,'Foot.'+s,rot((-15 if lead else 26)*lift,sign*12*pace))
    a['Root'].translation.z+=drive
    return a

# No horizontal root travel in these clips. At frame 11 the game can
# hold the braced pose for further grid steps without replaying the hit.
def recoil(src,t,style):
    phase,drop,back,lean,turn,chin,brace,lift=spline(t,[
        (0,0,0,0,0,0,0,0,0),(2,2,-.07,.012,4,-4,5,.04,0),
        (4,4.1,-.07,-.062,-7,-9,1,.29,.035),
        (6,6.4,-.035,-.145,-20,-14,-4,.67,.08),
        (8,8.35,-.074,-.17,-22,-14,5,.94,.06),
        (10,10,-.13,-.14,-15,-10,9,1,.011),
        (11,11,-.14,-.14,-14,-9,9,1,0),
        (13,12,-.155,-.16,-15,-10,10,1,0),
        (15,14,-.19,-.15,-12,-9,12,1,0),
        (16,15.5,-.20,-.12,-8,-7,11,1,0),
        (20,20,-.09,.005,6,3,1,.73,.045),
        (24,25,0,.015,2,1,-2,.12,.015),(27,27,0,0,0,0,0,0,0)])
    a=sample(src,phase)
    if t in (0,27):return a
    shift(a,'Body',V((.09*brace,drop,back)))
    around(a,'Hips',rot(y=turn*.5))
    around(a,'Abdomen',rot(lean*.58,0,6*brace))
    around(a,'Torso',rot(lean*.42,turn*.5))
    around(a,'Neck',rot(chin,-turn*.7,-4*brace))
    if style=='Sword':
        around(a,'UpperArm.L',rot(-12*brace,15*brace,-57*brace))
        around(a,'UpperArm.R',rot(-12*brace,31*brace,8*brace))
    for s,sign in [('L',-1),('R',1)]:
        target=src[0]['Foot.'+s].translation+V((sign*.15*brace,lift if s=='L' else 0,(.17 if s=='L' else -.34)*brace))
        leg(a,s,target,V((.37*sign,0,1)))
        around(a,'Foot.'+s,rot(-12*brace if s=='L' else 0,sign*17*brace))
    return a

# Positive compression broadens the silhouette, negative compression
# lengthens it. Scale is absolute in rig space, so grips, feet and the
# blade remain rigid. Change segment spacing independently of thickness.
def shape(a,t,title):
    if title.endswith('Knockback'):
        keys=[(0,0),(2,.68),(7,-.62),(11,.56),(13,.63),(16,1),(21,-.37),(27,0)]
    elif title.endswith('DrivenFall'):
        keys=[(0,0),(2,.77),(8,-.95),(14,-.72),(17,-.45),(19,1),(21,.34),
              (23,.21),(27,.85),(32,.56),(36,-.55),(40,0)]
    elif title=='HammerAttack':
        keys=[(0,0),(10,.72),(31,-.34),(40,.72),(46,1),(53,-1),(58,-.26),
              (61,1),(66,.64),(78,.28),(84,-.28),(90,0)]
    elif title=='SpearAttack':
        keys=[(0,0),(10,.32),(22,1),(25,.65),(29,-1),(32,-.8),(36,-.18),
              (43,.62),(54,-.24),(60,0)]
    else:
        r,h,end=SWORD[title]
        keys=[(0,0),(r*.55,.37),(r,1),(h-1,-1),(h,-.68),(h+4,.68),
              (h+.50*(end-h),.23),(h+.8*(end-h),-.17),(end,0)]
    amount,=spline(t,keys)
    # Distribute the axial change over two vertebral joints.
    spine=(a['Neck'].translation-a['Hips'].translation).normalized()
    down=title.endswith('DrivenFall')
    length=amount*(.065 if down else .145)
    if title in SWORD and title!='SwordWhirlwind':
        # Pin the weapon to the authored impact, even on very short windups.
        length*=min(1,abs(t-SWORD[title][1])/2)
    if title=='HammerAttack' and 58<=t<=70:length*=.22
    if title=='HammerAttack' and t>70:length*=min(1,.22+(t-70)*.12)
    shift(a,'Torso',-spine*(length*.62))
    shift(a,'Neck',-spine*(length*.38))
    # Upper body expands across the action line during a strike.
    scales={'Torso':1+.17*amount,'Abdomen':1+.15*amount,'Hips':1+.095*amount,
            'Head':1+.045*amount,'Neck':1+.04*amount}
    for s in ('L','R'):
        scales['Shoulder.'+s]=1+.15*amount
        scales['UpperLeg.'+s]=1+.085*amount
        scales['LowerLeg.'+s]=1+.04*amount
        if title.startswith('Sword'):
            scales['UpperArm.'+s]=1+.10*amount
            scales['LowerArm.'+s]=1+.09*abs(amount)
    return scales


# Impulses in clip frames. The long preparation is independent of this
# short deformation window; the contact keys still match the combat clock.
# (frame, arm extension, leg drive, torso follow-through)
BURST = {
    'SwordQuick': [(9,0,0,0),(11,.16,.50,0),(13,.97,.97,.68),(14,1,1,1),
                   (16,.78,.95,.88),(19,.12,.35,.23),(22,0,0,0)],
    'SwordCleave': [(9,0,0,0),(12,.18,.65,.08),(14,.90,.98,.64),(15,1,1,1),
                    (20,.94,.88,.86),(25,.51,.56,.48),(31,0,0,0)],
    'SwordWhirlwind': [(15,0,0,0),(22,.46,.73,.28),(28,1,1,.94),(32,1,.94,1),
                       (39,.91,.84,.92),(46,.43,.50,.35),(52,0,0,0)],
    'SwordAttack': [(23,0,0,0),(27,.25,.54,.06),(31,.98,.95,.68),(33,1,1,1),
                    (36,.79,.88,.80),(40,.16,.27,.28),(44,0,0,0)],
    'SwordThrust': [(17,0,0,0),(21,.17,.62,.04),(25,.93,.97,.67),(26,1,1,1),
                    (32,.86,.86,.91),(42,.15,.30,.27),(50,0,0,0)],
    'HammerAttack': [(44,0,0,0),(49,.29,.43,.01),(54,1,.94,.54),(58,.96,1,1),
                     (61,.61,.95,1),(65,.17,.46,.45),(70,0,0,0)],
    'SpearAttack': [(22,0,0,0),(25,.12,.37,0),(28,.93,.92,.61),(30,1,1,1),
                    (33,.95,.94,.94),(36,.28,.58,.62),(40,0,0,0)]
}

def extend_chain(a,scale,bones,target,upper,lower):
    # Retain the bend plane of the source pose. Re-solve the joint with
    # the new segment lengths, holding the wrist or ankle at its target.
    top,joint,end=bones
    p,q,r=[a[n].translation.copy() for n in bones]
    u,v=q-p,r-q
    pole=u-u.project(r-p)
    axis=(target-p).normalized()
    d=(target-p).length
    reach=u.length*upper+v.length*lower
    correction=max(1,(d+.002)/reach)
    upper*=correction
    lower*=correction
    if max(upper,lower)>=1.49:
        raise ValueError((top,upper,lower))
    along=(d*d+(u.length*upper)**2-(v.length*lower)**2)/(2*d)
    across=sqrt(max(0,(u.length*upper)**2-along**2))
    new_joint=p+axis*along+(pole-pole.project(axis)).normalized()*across
    for n,x,y in [(top,u,new_joint-p),(joint,v,target-new_joint)]:
        turn=x.rotation_difference(y).to_matrix().to_4x4()
        a[n]=M.Translation(p if n==top else new_joint)@turn@a[n].to_quaternion().to_matrix().to_4x4()
    shift(a,end,target-r)
    scale[top]=upper
    scale[joint]=lower

# (frame, coil, opening). The back opens before contact and stays broad
# through the follow-through. A cleave recovers more slowly than a slash.
SHOULDERS = {
    'SwordQuick': [(2,0,0),(7,.65,0),(10,1,0),(12,.43,.18),(14,0,1),
                   (16,0,.94),(19,0,.48),(23,0,0)],
    'SwordCleave': [(2,0,0),(7,.72,0),(10,1,0),(12,.66,.09),(15,0,1),
                    (20,0,1),(25,0,.62),(32,0,0)],
    'SwordAttack': [(6,0,0),(19,.72,0),(24,1,0),(28,.53,.14),(33,0,1),
                    (36,0,.95),(40,0,.56),(46,0,0)],
    'SwordWhirlwind': [(3,0,0),(12,.73,0),(16,1,0),(23,.21,.49),
                       (30,0,1),(39,0,.89),(46,0,.42),(53,0,0)],
    'SwordThrust': [(4,0,0),(18,.81,0),(22,.41,.1),(26,0,.76),(32,0,.68),(45,0,0)],
    'HammerAttack': [(23,0,0),(40,.67,0),(45,.84,0),(51,.17,.31),(58,0,.81),
                     (61,0,.66),(69,0,0)],
    'SpearAttack': [(10,0,0),(22,.72,0),(25,.46,.12),(30,0,.69),(33,0,.58),(39,0,0)]
}

def shoulder_pose(a,scale,title,coil,opening,forward,two):
    # Change the distance between the arm sockets independently of chest
    # thickness. Work in the turning torso's own frame, including the spin.
    across=a['UpperArm.R'].translation-a['UpperArm.L'].translation
    spine=(a['Neck'].translation-a['Hips'].translation).normalized()
    up=V((0,1,0))
    crouch=-up*(.135*coil)
    shift(a,'Body',crouch)
    shift(a,'Torso',spine*(.052*opening-.062*coil))
    shift(a,'Neck',spine*(.044*opening-.054*coil)+forward*(.105*coil))
    around(a,'Neck',rot(12*coil-4*opening))
    def blend(n,target,w):
        scale[n]+=(target-scale[n])*w
    blend('Torso',.85,coil)
    blend('Torso',1.32,opening)
    blend('Abdomen',1.18,coil)
    blend('Abdomen',1.06,opening)
    for s,sign in [('L',-1),('R',1)]:
        # The sword arm drives ahead as the free shoulder draws back.
        spread=across*(sign*(.245*opening-.105*coil))
        if not two:
            spread+=forward*(sign*.115*opening)+up*(sign*.042*opening)
        shift(a,'Shoulder.'+s,spread*.43)
        shift(a,'UpperArm.'+s,spread*.57)
        blend('Shoulder.'+s,.88,coil)
        blend('Shoulder.'+s,1.39,opening)
        scale['ShoulderPad.'+s]=1+.29*opening-.09*coil
    # Both wrists track the crouch. At contact the original weapon targets
    # remain fixed in model space even as the shoulder girdle expands.
    return crouch-spine*(.062*coil)

def extend_strike(a,scale,title,t):
    if title not in BURST:return
    arm,legs,body=spline(t,BURST[title])
    coil,opening=spline(t,SHOULDERS[title])
    if max(arm,legs,body,coil,opening)==0:return
    spin=title=='SwordWhirlwind'
    hammer=title=='HammerAttack'
    spear=title=='SpearAttack'
    two=hammer or spear
    contact=58 if hammer else 30 if spear else SWORD[title][1]
    # The lead foot plants before the wrist accelerates. Let the rear leg
    # trail the hips to make a longer diagonal, then pull it in on recovery.
    forward=V((0,0,1))
    hands={s:a['Fist.'+s].translation.copy() for s in 'LR'}
    if spin:
        forward=(hands['R']-a['Body'].translation)
        forward.y=0
        forward.normalize()
    else:
        shift(a,'Body',V((0,-.085*legs,(.29 if two else .21)*legs)))
    shift(a,'Torso',forward*(.17*body)+V((0,.075*arm,0)))
    shift(a,'Neck',forward*(.085*body))
    scale['Torso']-=.055*arm
    scale['Shoulder.L']+=.15*arm
    scale['Shoulder.R']+=.15*arm
    scale['Hips']+=.085*legs
    if coil or opening:
        offset=shoulder_pose(a,scale,title,coil,opening,forward,two)
        for s in 'LR':hands[s]+=offset
    # Separate the returning elbow from the waist and draw a diagonal from
    # the rear shoulder to the cutting hand. Leave the contact target fixed.
    fan=0
    if title in CUT_HOLD:
        r,h,_=SWORD[title]
        wide=title=='SwordCleave'
        lift,fan=spline(t,[(r,0,0),(h-2,.76,.29),(h-1,1,.70),(h,0,1),
                           (h+(5 if wide else 3),0,.84),(SHOULDERS[title][-1][0],0,0)])
        hands['R']+=V((-.085,.10 if wide else .19,.025))*lift
        shift(a,'Shoulder.L',V((-.06,.105,-.055))*fan)
        shift(a,'Shoulder.R',V((.042,-.065,.035))*fan)
        shift(a,'Neck',V((-.065,.015,.06))*fan)
        scale['ShoulderPad.R']+=.11*lift
    for s in 'LR':
        front=s==('L' if two else 'R')
        foot=a['Foot.'+s].translation.copy()
        leg_power=(.09 if front else .215)*legs if not spin else .07*legs
        extend_chain(a,scale,('UpperLeg.'+s,'LowerLeg.'+s,'LowerLeg.'+s+'_end'),
                     foot,1+leg_power*.85,1+leg_power)
    # Use one translation for both IK controls. For single-handed attacks
    # the open arm counters the arc and the free hand follows the elbow.
    if two:
        push=forward*((.73 if spear else .65)*arm)
        if hammer:
            lift,=spline(t,[(44,0),(50,.28),(53,.41),(56,.16),(58,0),(70,0)])
            push.y=lift
        else:
            push.y=.045*arm
    else:
        reach=.49 if title=='SwordCleave' else .43
        radial=(hands['R']-a['Body'].translation).normalized()
        blend=1 if spin else min(1,abs(t-contact)/3)
        push=forward*(reach*arm*(1-.72*blend))+radial*(.41*arm*blend)
        if not spin:
            # The visual pivot travels with the cut, preserving the local
            # contact pose and keeping the grid anchor completely separate.
            a['Root'].translation.z+=push.z
    for s in 'LR':
        top='UpperArm.'+s
        elbow='LowerArm.'+s
        wrist='Fist.'+s
        if s=='L' and not two:
            away=(hands[s]-a[top].translation).normalized()
            goal=a[wrist].translation+away*(.17*arm-.14*coil)-forward*(.04*body+.17*opening)
            if fan:
                goal+=V((-.36,.28 if wide else .39,-.13))*fan
            amount=.75*arm
        else:
            goal=hands[s]+push
            amount=arm
        if not two:
            # Cap the outside of the sweep to avoid snapping the elbow straight.
            bound=(a[elbow].translation-a[top].translation).length*(1+.29*amount)
            bound+=(a[wrist].translation-a[elbow].translation).length*(1+.405*amount)
            aim=goal-a[top].translation
            if aim.length>bound-.012:
                goal=a[top].translation+aim.normalized()*(bound-.012)
        extend_chain(a,scale,(top,elbow,wrist),goal,1+.29*amount,1+.405*amount)
        # The thumb and fist are siblings on this rig. A displaced wrist
        # must carry both subtrees, even when the forearm changes length.
        thumb='Thumb1.'+s
        shift(a,thumb,a[wrist].translation-a[thumb].translation)

rest=decode(rig['rest'])
bpy.ops.wm.read_factory_settings(use_empty=True)
weapons={'Sword':'Warrior_Sword','Spear':'LongSpear','Hammer':'Warhammer'}

def material(name,c):
    mat=bpy.data.materials.get(name)
    if not mat:
        mat=bpy.data.materials.new(name)
        mat.diffuse_color=(*c,1)
    return mat

def skin(obj,part):
    name=part['name']
    mesh=bpy.data.meshes.new(name)
    verts=[(v['x'],v['z'],v['y']) for v in part['verts']]
    tri=part['tris']
    mesh.from_pydata(verts,[],[tri[i:i+3] for i in range(0,len(tri),3)])
    mesh.update()
    child=bpy.data.objects.new(name,mesh)
    bpy.context.scene.collection.objects.link(child)
    child.parent=obj
    for i,c in enumerate(part['colors']):
        rgb=tuple(c[k]**2.2 for k in 'rgb')
        if len(part['colors'])==1:
            rgb={'Warrior_Body':(.11,.28,.49),'Face':(.78,.52,.33),'Warrior_Sword':(.68,.8,.94)}.get(name,(.64,.40,.12))
        mesh.materials.append(material(name+str(i),rgb))
    for f,idx in zip(mesh.polygons,part['groups']):f.material_index=idx
    ids,w=part['idx'],part['weights']
    groups={i:child.vertex_groups.new(name=names[i]) for i in set(ids) if i>=0}
    if len(ids)==1:
        groups[ids[0]].add(list(range(len(verts))),1,'REPLACE')
    else:
        for j,weight in enumerate(w):
            if weight>0:groups[ids[j]].add([j//4],weight,'REPLACE')
    child.modifiers.new("Warrior","ARMATURE").object=obj

# Direction names describe the attacker in the victim's local frame.
# Local +Z is forward. X is the sword side. Neither Root nor the facing
# of the armature changes. Key the loaded leg, hips, spine and arms separately.
def directional_reaction(src,t,style,side,down):
    a=sample(src,0)
    if t==0 or t==(40 if down else 27):return a
    axis=V((side,0,0)) if side else V((0,0,1))
    lateral=side!=0
    # Travel, pelvis height, pitch/roll, torso follow-through, counterbend,
    # foot separation, trailing foot height, upper-body brace.
    if down:
        travel,y,angle,bend,neck,step,lift,brace=spline(t,[
            (0,0,1.12,0,0,0,0,0,0),(2,.04,1.02,1,6,-5,.06,0,.12),
            (4,.23,1.12,12,8,-11,.22,.17,.34),
            (7,.49,1.42,35,9,-14,.55,.59,.68),
            (9,.61,1.46,47,5,-10,.72,.73,.83),
            (14,.86,1.04,63,2,-10,.98,.69,.97),
            (16,.96,.78,71,1,-9,1,.49,1),
            (19,1.04,.41,89,-2,-6,1,.26,1),
            (21,1.05,.405,90,-2,-6,1,.13,1),
            (23,1.05,.40,90,-2,-6,1,.055,1),
            (26,.97,.46,76,-8,-14,.94,.035,.99),
            (29,.74,.61,54,-14,-12,.76,.02,.89),
            (32,.40,.75,30,-9,-8,.49,.01,.63),
            (36,.09,1.01,4,6,-6,.14,0,.21),(40,0,1.12,0,0,0,0,0,0)])
    else:
        travel,y,angle,bend,neck,step,lift,brace=spline(t,[
            (0,0,1.12,0,0,0,0,0,0),(2,.02,1.05,-2,4,-3,0,0,.08),
            (4,.11,1.03,9,9,-7,.23,.06,.36),
            (7,.23,1.04,21,12,-10,.81,.13,.88),
            (10,.26,.95,16,8,-7,1,.012,1),
            (11,.25,.94,15,7,-6,1,0,1),(14,.27,.93,16,7,-6,1,0,1),
            (16,.23,.88,12,6,-6,1,0,.95),
            (20,.08,1.01,-3,1,2,.66,.07,.64),
            (24,-.01,1.12,-2,0,2,.15,.025,.12),(27,0,1.12,0,0,0,0,0,0)])
    pivot=a['Body'].translation
    goal=axis*travel+V((0,y,pivot.z*(1-brace)))
    shift(a,'Body',goal-pivot)
    def tilt(angle):return rot(z=-side*angle) if lateral else rot(x=angle)
    around(a,'Body',tilt(angle))
    around(a,'Abdomen',tilt(bend*.6))
    around(a,'Torso',tilt(bend*.4))
    around(a,'Neck',tilt(neck))
    # Stagger the knees on a side landing. For a rear blow the left knee
    # folds first, then both feet push under the hips to stand back up.
    for s,sign in [('L',-1),('R',1)]:
        foot='Foot.'+s
        plant=sign==(side or -1)
        start=src[0][foot].translation
        if down:
            end=V((.05*side,.09 if plant else .39,-.21 if plant else .23)) if lateral else V((.31*sign,.08,.07))
            target=start.lerp(end,step)
            target.y+=lift*(.68 if plant else 1)
            if t>23:
                gather,=spline(t,[(23,0),(29,.35),(33,.25),(39,0)])
                target+=axis*gather*(1 if plant else .25)
            around(a,foot,tilt(angle*.84))
        else:
            target=start+axis*step*(.41 if plant else -.06)
            target.y+=lift if plant or t>=16 else 0
            around(a,foot,rot(-68*lift,sign*13*step))
        leg(a,s,target,tilt(angle)@V((.25*sign,0,1)))
    # Keep the shaft across the forearms for a face-first landing. Side
    # falls lead with the lower elbow, leaving the far hand above the chest.
    mid=(a['UpperArm.L'].translation+a['UpperArm.R'].translation)*.5
    grip=['Fist.L','Fist.R','Fist1.L','Fist1.R','Weapon.R']
    base=(src[0]['Fist.R'].translation+src[0]['Fist.L'].translation)*.5
    shoulders=(src[0]['UpperArm.L'].translation+src[0]['UpperArm.R'].translation)*.5
    if style!='Sword':
        yaw=(side*14 if lateral else -48) if down else (side*15 if lateral else -22)
        bank=(-9 if side>0 else 38) if lateral and down else 3
        r=rot((6 if side>0 and down else -4)*brace,yaw*brace,bank*brace)
        protected=V((-.15*side,.16,.43)) if lateral else V((0,.03,.51))
        if not down:protected=V((-.15*side,-.39,.49))
        center=mid+(base-shoulders).lerp(protected,brace)
        trans=M.Translation(center)@r@M.Translation(-base)
        for n in grip:a[n]=trans@src[0][n]
        for _ in range(5):
            for s in ('L','R'):
                top,elbow,wrist=[a[j+s].translation for j in ('UpperArm.','LowerArm.','Fist.')]
                reach=(top-elbow).length+(src[0]['LowerArm.'+s].translation-src[0]['Fist.'+s].translation).length
                excess=(wrist-top).length-reach+.01
                if excess>0:
                    for n in grip:a[n].translation+=excess*(top-wrist).normalized()
    else:
        for s,sign in [('L',-1),('R',1)]:
            top,elbow,wrist=['UpperArm.'+s,'LowerArm.'+s,'Fist.'+s]
            start=src[0][wrist].translation-src[0][top].translation
            block=V((sign*.28,.14 if lateral else .02,.44 if lateral else .58))
            if side*sign>0:block.y=.32
            if not down:block=V((sign*.41-side*.19,-.28,.43 if s=='R' else .16))
            target=a[top].translation+start.lerp(block,brace)
            extend_chain(a,{},(top,elbow,wrist),target,1,1)
            r=rot(-12*brace,(-28 if not side else 18*side)*brace,-12*brace)
            trans=M.Translation(target)@r@M.Translation(-src[0][wrist].translation)
            for n in names:
                if n.endswith('.'+s) and n.startswith(('Fist','Thumb')) or n=='Weapon.R' and s=='R':
                    a[n]=trans@src[0][n]
    return a

def make(clip,index,direction=''):
    title=clip['name']
    style=next(s for s in weapons if title.startswith(s))
    title=style+direction+title[len(style):]
    two=style!='Sword'
    scene=bpy.context.scene if index==0 else bpy.data.scenes.new(title)
    scene.name=title
    bpy.context.window.scene=scene
    src=list(map(decode,clip['frames']))
    scene.frame_start=0
    scene.frame_end=len(src)-1
    scene.render.fps=60
    scene.render.engine='BLENDER_WORKBENCH'
    scene.render.resolution_x=800
    scene.render.resolution_y=640
    scene.display.shading.color_type='MATERIAL'
    scene.display.shading.show_cavity=True
    scene.display.shading.show_object_outline=True
    scene.display.shading.background_type='WORLD'
    scene.world=bpy.data.worlds.new(title)
    scene.world.color=(.078,.105,.15)
    for f,label in ([(40, 'Release'),(58,'Impact'),(60,'Hold end'),(63,'Compression'),(78,'Recover')] if title=='HammerAttack' else
                   [(22,'Release'),(30,'Impact'),(33,'Extend'),(41,'Recover')] if title=='SpearAttack' else
                   [(SWORD[title][0],'Release'),(SWORD[title][1],'Impact')] if title in SWORD else
                   [(2,'Compress'),(7,'Recoil'),(11,'Brace'),(16,'Brake'),(21,'Recover')] if title.endswith('Knockback') else
                   [(3,'Recoil'),(9,'Apex'),(14,'Travel'),(19,'Contact'),(23,'Settle'),(31,'Rise')]):
        scene.timeline_markers.new(label,frame=f)
    if title in CUT_HOLD:
        scene.timeline_markers.new('Hold end',frame=SWORD[title][1]+CUT_HOLD[title])
    cam=bpy.data.cameras.new(title)
    cam.type='ORTHO'
    # Keep the entire swing visible, from the backswing to the extended tip.
    center,width={
        'SpearAttack':(2.3,8.1), 'HammerAttack':(1.2,7.5),
        'SwordWhirlwind':(.2,7.6), 'SwordThrust':(1.3,6.8)
    }.get(title, (1,6.8) if title in SWORD else (0,7.2))
    cam.ortho_scale=width
    camera=bpy.data.objects.new('Game 45° · '+title,cam)
    scene.collection.objects.link(camera)
    scene.camera=camera
    camera.location=(center,-10,11.45 if title in SWORD else 11.75)
    camera.rotation_euler=(pi/4,0,0)
    arm=bpy.data.armatures.new(title)
    arm.display_type='STICK'
    obj=bpy.data.objects.new('Warrior · '+title,arm)
    scene.collection.objects.link(obj)
    bpy.context.view_layer.objects.active=obj
    obj.select_set(True)
    obj.rotation_euler.z=radians(-90)
    bpy.ops.object.mode_set(mode='EDIT')
    ctrls={'CTRL.Shaft':None,'CTRL.Grip.L':'CTRL.Shaft','CTRL.Grip.R':'CTRL.Shaft'} if two else {}
    for n in names+list(ctrls):
        bone=arm.edit_bones.new(n)
        bone.tail=(0,.12,0)
        par=parents.get(n,ctrls.get(n))
        if par:bone.parent=arm.edit_bones[par]
        if n in ctrls:
            bone.use_deform=False
            bone.length=.48 if n=='CTRL.Shaft' else .12
        else:
            bone.matrix=C@rest[n]@D
            children=[k for k in names if parents[k]==n]
            if children:
                diff=rest[children[0]].translation-rest[n].translation
                bone.length=max(.04,min(.55,diff.length))
                if n.startswith(('UpperArm.','LowerArm.')):
                    bone.tail=C@rest[children[0]].translation
    bpy.ops.object.mode_set(mode='OBJECT')
    deform=arm.collections.new('Deform')
    control=arm.collections.new('Two-hand IK')
    for b in arm.bones:
        (control if b.name in ctrls else deform).assign(b)
        if b.name in ctrls:b.color.palette='THEME03'
    deform.is_visible=False
    pb=obj.pose.bones
    correction={n:(C@rest[n]@D).inverted()@arm.bones[n].matrix_local for n in names}
    for n in names: arm.bones[n]['basis_fix']=list(sum((list(row) for row in correction[n]),[]))
    for part in rig['parts']:
        if part['name'] not in weapons.values() or part['name']==weapons[style]:skin(obj,part)
    if two:
        for s in ('L','R'):
            target='CTRL.Grip.'+s
            ik=pb['LowerArm.'+s].constraints.new('IK')
            ik.name='Wrist · '+s
            ik.target=obj
            ik.subtarget=target
            ik.chain_count=2
            ik.use_stretch=False
            lock=pb['Fist.'+s].constraints.new('COPY_ROTATION')
            lock.target=obj
            lock.subtarget=target
            lock.owner_space=lock.target_space='POSE'
    prev={}
    for frame in range(len(src)):
        t=motion_frame(title,frame)
        if direction:a=directional_reaction(src,t,style,{'Back':0,'Left':1,'Right':-1}[direction],title.endswith('DrivenFall'))
        elif title in SWORD:a=sword(src,t,title)
        elif title.endswith('Attack'):a=attack(src,t,style=='Hammer')
        elif title.endswith('Knockback'):a=recoil(src,t,style)
        else:a=fall(src,t,style)
        scale=shape(a,t,title)
        extend_strike(a,scale,title,t)
        w={n:C@a[n]@D@correction[n]@M.Scale(scale.get(n,1),4) for n in names}
        if two:
            w['CTRL.Shaft']=w['Weapon.R']
            for s in ('L','R'):w['CTRL.Grip.'+s]=w['Fist.'+s]
        for n,m in w.items():
            b=pb[n]
            P=b.parent
            base=b.bone.matrix_local
            delta=base.inverted() @ (P.bone.matrix_local@w[P.name].inverted()@m if P else m)
            q=delta.to_quaternion()
            if n in prev and prev[n].dot(q)<0:q.negate()
            prev[n]=q
            b.rotation_quaternion=q
            b.location=delta.translation
            b.scale=delta.to_scale()
            if two and n in ('Fist.L','Fist.R'):
                b.location=V((0,0,0))
            for prop in ('location','rotation_quaternion','scale'):
                b.keyframe_insert(prop,frame=frame,group=n)
    obj.animation_data.action.name=title
    scene.frame_set(SWORD[title][0] if title in SWORD else 7 if title.endswith('Knockback') else
                    40 if title=='HammerAttack' else 22 if title=='SpearAttack' else 14)
    print('Built',title,flush=True)

rig['clips'].append(dict(next(c for c in rig['clips'] if c['name']=='SwordCleave'),name='SwordWhirlwind'))
for index,c in enumerate(rig['clips']):
    make(c,index)
    if c['name'].endswith(('Knockback','DrivenFall')):
        for direction in ('Back','Left','Right'):make(c,index+1,direction)
bpy.context.window.scene=bpy.data.scenes['SwordQuick']
for area in bpy.context.screen.areas:
    if area.type=='VIEW_3D':
        sp=area.spaces.active
        sp.region_3d.view_perspective='CAMERA'
        sp.overlay.show_overlays=False
        sp.shading.color_type='MATERIAL'
bpy.context.preferences.filepaths.save_version=0
bpy.ops.wm.save_as_mainfile(filepath=str(SRC/'Warrior.blend'))
exec((SRC/'bake.py').read_text(encoding='utf8'))








