"""Convert the supplied readable skn_class_1223_1 Unity asset to Godot particle tracks.

Run from any working directory with Python 3, UnityPy, numpy and Pillow.
The archive contains geometry, original PNGs and sampled per-particle parameters.
No screen-space frames are baked. Coordinate and shader conversion is in LeaderWaterImpact.cs.
"""
from __future__ import annotations

import hashlib
import json
import math
import random
import struct
import warnings
import zipfile
from collections import Counter
from pathlib import Path

import numpy as np
import UnityPy
from PIL import Image
from UnityPy.helpers.MeshHelper import MeshHandler

GAME = Path(__file__).resolve().parents[1]
SOURCE = GAME.parent / "assets/影之诗素材/05b-主战者演出"
TIMELINE = SOURCE / "Battle/Timeline"
EFFECT = SOURCE / "_skn_class_1223_1"
ORIGINAL = EFFECT / "skn_class_1223_1.bundle"
TEXTURES = EFFECT / "export/Battle/Effect/Prefab"
OUTPUT = GAME / "build/leaders/effects/skn_class_1223_1.zip"
FPS = 120
UNITY_VERSION = "2022.3.62f2"


def load(path):
    return json.loads(path.read_text("utf-8-sig"))


def asset_id(ref):
    return ref["m_PathID"]


def resolve_timeline():
    prefab = load(GAME / "leaders/spine/gen2_battle_prefab_exact.json")["rows"]["class_1223"]
    director, = (t["fields"] for t in prefab["timeline"] if t["type"] == "PlayableDirector")
    timeline = load(TIMELINE / "Evolve_1223.json")
    tracks = {asset_id(t) for t in timeline["m_Tracks"]}
    track, = (d for f in TIMELINE.glob("*.json") if (d := load(f)).get("m_Clips")
              and str(asset_id(d["m_Parent"])) == director["m_PlayableAsset"]["pathId"]
              and asset_id(d["m_Clips"][0]["m_ParentTrack"]) in tracks)
    clip, = track["m_Clips"]
    assert not track["m_Muted"] and clip["m_DisplayName"] == "skn_1223_1"
    assert clip["m_ClipIn"] == 0 and clip["m_TimeScale"] == 1
    refs = dict(director["m_ExposedReferences"]["m_References"])
    scale = next(t for t in prefab["rigs"]["front"]["chain"] if t["name"] == "Scale")
    playable, = (d for f in TIMELINE.glob("ControlPlayableAsset*.json") if
                 refs.get((d := load(f))["sourceGameObject"]["exposedName"]["id"], {}).get("pathId")
                 == scale["gameObjectId"])
    assert playable["active"] and playable["updateParticle"]
    assert timeline["m_EditorSettings"]["m_Framerate"] == 60
    return clip, playable, prefab["rigs"]["front"]["skeletonTextAssetSha256"]


def curve(keys, t):
    """Unity AnimationCurve with weighted cubic tangents. Time is also a Bezier."""
    if len(keys) == 1 or t <= keys[0]["time"]:
        return keys[0]["value"]
    if t >= keys[-1]["time"]:
        return keys[-1]["value"]
    for a, b in zip(keys, keys[1:]):
        if b["time"] >= t:
            break
    span = b["time"] - a["time"]
    if not math.isfinite(a["outSlope"]) or not math.isfinite(b["inSlope"]):
        return a["value"]
    u = (t - a["time"]) / span
    w0 = a["outWeight"] if a["weightedMode"] & 2 else 1 / 3
    w1 = b["inWeight"] if b["weightedMode"] & 1 else 1 / 3
    if w0 != 1 / 3 or w1 != 1 / 3:
        lo, hi = 0.0, 1.0
        for _ in range(22):
            mid = (lo + hi) * 0.5
            x = 3 * mid * (1-mid) * ((1-mid) * w0 + mid * (1-w1)) + mid**3
            if x < u:
                lo = mid
            else:
                hi = mid
        u = (lo + hi) / 2
    v = 1 - u
    y1 = a["value"] + span * a["outSlope"] * w0
    y2 = b["value"] - span * b["inSlope"] * w1
    return v**3 * a["value"] + 3*v*u*(v*y1 + u*y2) + u**3 * b["value"]


def value(param, t, factor):
    state, scale = param["minMaxState"], param["scalar"]
    if state == 0:
        return scale
    if state == 3:
        return param["minScalar"] * (1-factor) + scale * factor
    high = curve(param["maxCurve"]["m_Curve"], t)
    if state == 1:
        return high * scale
    assert state == 2
    low = curve(param["minCurve"]["m_Curve"], t)
    return scale * (low * (1-factor) + high * factor)


def gradient(g, t):
    def channel(key):
        is_alpha = key == "a"
        prefix = "atime" if is_alpha else "ctime"
        n = g["m_NumAlphaKeys" if is_alpha else "m_NumColorKeys"]
        times = [g[f"{prefix}{i}"] / 65535 for i in range(n)]
        return np.interp(t, times, [g[f"key{i}"][key] for i in range(n)])
    return np.array([channel(c) for c in "rgba"])


def rgba(col):
    return np.array([col[c] for c in "rgba"])


def emissions(p):
    e = p["EmissionModule"]
    assert not p["looping"] and p["simulationSpeed"] == 1 and e["enabled"]
    delay = value(p["startDelay"], 0, 0)
    for burst in e["m_Bursts"]:
        assert burst["probability"] == 1
        for i in range(burst["cycleCount"]):
            start = burst["time"] + i * burst["repeatInterval"]
            for _ in range(int(value(burst["countCurve"], 0, 0))):
                yield delay + start, start / p["lengthInSec"]
    rate = value(e["rateOverTime"], 0, 0)
    for i in range(1, int(rate * p["lengthInSec"] + 0.0001) + 1):
        yield delay + i / rate, i / rate / p["lengthInSec"]


def particle(p, renderer, birth, rand):
    """One deterministic realization of the authored distributions, in Unity local units."""
    initial, size, color, custom = (p[k+"Module"] for k in ("Initial", "Size", "Color", "CustomData"))
    def start(key):
        return value(initial[key], birth, rand.random())
    life = start("startLifetime")
    samples = math.ceil(life * FPS) + 1
    width = start("startSize")
    height = start("startSizeY") if initial["size3D"] else width
    angle = start("startRotation")
    shade = initial["startColor"]
    col = rgba(shade["maxColor"])
    if shade["minMaxState"] == 2:
        col += (rgba(shade["minColor"]) - col) * rand.random()
    else:
        assert shade["minMaxState"] == 0
    factors = [rand.random() for _ in range(10)]
    x = y = vx = vy = 0.0
    shape, vel = p["ShapeModule"], p["VelocityModule"]
    if shape["enabled"]:
        phi = math.radians(shape["arc"]["value"]) * rand.random()
        radius = shape["radius"]["value"]
        r = math.sqrt(rand.uniform((1 - shape["radiusThickness"])**2, 1))
        # Donut emission uses the major radius plus a point on the tube.
        # The tube's Z component drops out in the orthographic projection.
        distance = (radius + shape["donutRadius"] * r * math.cos(rand.random()*math.tau)
                    if shape["type"] == 17 else radius * r)
        x = shape["m_Position"]["x"] + distance * math.cos(phi) * shape["m_Scale"]["x"]
        y = shape["m_Position"]["y"] + distance * math.sin(phi) * shape["m_Scale"]["y"]
        if shape["type"] == 4:  # cone, X-rotation 180 degrees
            speed = start("startSpeed") * math.sin(r * math.radians(shape["angle"]))
            vx, vy = speed * math.cos(phi), -speed * math.sin(phi)
            force, limit, noise = p["ForceModule"], p["ClampVelocityModule"], p["NoiseModule"]
            ax = value(force["x"], 0, rand.random())
            ay = value(force["y"], 0, rand.random())
            vmax = value(limit["magnitude"], 0, 0)
            # Integrate Unity's dampening per reference tick at a finer step.
            damping = (1 - limit["dampen"]) ** (60 / FPS)
            freq = noise["frequency"]
            amplitude = value(noise["strength"], 0, 0) / freq
            phase = rand.random() * math.tau
            scroll = value(noise["scrollSpeed"], 0, 0)
        else:
            assert shape["type"] == 17 and vel["enabled"]
            vy = value(vel["y"], 0, rand.random())
    flip = renderer["m_Flip"]
    mirror_x = -1 if flip["x"] and rand.random() < flip["x"] else 1
    mirror_y = -1 if flip["y"] and rand.random() < flip["y"] else 1
    rows = []
    for i in range(samples):
        t = min(i / (life * FPS), 1.0)
        cx, cy, w, h, rot = x, y, width, height, angle
        if size["enabled"]:
            w *= value(size["curve"], t, factors[0])
            h *= value(size["y"], t, factors[1]) if size["separateAxes"] else w / width
        if shape["enabled"] and vel["enabled"]:
            speed = vy * value(vel["speedModifier"], t, factors[2])
            # Downward stretched drops, vertical in camera space.
            h = abs(renderer["m_LengthScale"] * h) + abs(renderer["m_VelocityScale"] * speed)
            rot = 0
            y += speed / FPS
        elif shape["enabled"]:
            speed = math.hypot(vx, vy)
            rot = math.atan2(vy, vx) - math.pi / 2
            h = h * renderer["m_LengthScale"] + speed * renderer["m_VelocityScale"]
            # Low amplitude, deterministic turbulence for Unity's native noise module.
            wave = t * life * scroll + phase
            cx += amplitude * math.sin(wave) * math.sin(t*math.pi)
            cy += amplitude * math.cos(1.4*wave) * math.sin(t*math.pi)
            if speed > vmax:
                k = (vmax + (speed-vmax) * damping) / speed
                vx, vy = vx*k, vy*k
            x += vx / FPS
            y += vy / FPS
            vx += ax / FPS
            vy += ay / FPS
        tint = col * gradient(color["gradient"]["maxGradient"], t) if color["enabled"] else col
        vectors = [0.0] * 8
        if custom["enabled"]:
            for s in range(2):
                if custom[f"mode{s}"] != 1:
                    continue
                for c in range(custom[f"vectorComponentCount{s}"]):
                    idx = s*4+c
                    vectors[idx] = value(custom[f"vector{s}_{c}"], t, factors[idx+2])
        if rows:
            rot = rows[-1][4] + math.remainder(rot - rows[-1][4], math.tau)
        rows.append((cx, cy, w * mirror_x, h * mirror_y, rot, *tint, *vectors))
    assert np.isfinite(rows).all()
    return life, rows


def mesh_data(obj):
    mesh = MeshHandler(obj.read())
    mesh.process()
    verts = []
    for i, (pos, uv) in enumerate(zip(mesh.m_Vertices, mesh.m_UV0)):
        alpha = mesh.m_Colors[i][3] / 255 if mesh.m_Colors else 1
        verts += [round(q, 7) for q in (*pos, *uv, alpha)]
    inds = [v for faces in mesh.get_triangles() for face in faces for v in face]
    assert len(verts) == 6 * mesh.m_VertexCount and max(inds) < mesh.m_VertexCount
    return {"Vertices": verts, "Indices": inds}


def export():
    clip, playable, skel_sha = resolve_timeline()
    UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_VERSION
    b = UnityPy.load(ORIGINAL.read_bytes())
    tables = {}
    for obj in b.objects:
        kind = obj.type.name
        if kind in ("Mesh", "Texture2D"):
            data = obj.read().m_Name
        elif kind in ("AssetBundle", "MonoScript"):
            continue
        else:
            data = obj.read_typetree()
        tables.setdefault(kind, {})[obj.path_id] = data
    def by_game_object(kind):
        return {asset_id(v["m_GameObject"]): v for v in tables[kind].values()}
    systems = by_game_object("ParticleSystem")
    renderers = by_game_object("ParticleSystemRenderer")
    transforms = by_game_object("Transform")
    objects = tables["GameObject"]
    root = asset_id(playable["prefabGameObject"])
    assert objects[root]["m_Name"] == "skn_class_1223_1"
    assert not renderers[root]["m_Enabled"] and systems[root]["lengthInSec"] == clip["m_Duration"]
    pos_ref, = transforms[root]["m_Children"]
    position = tables["Transform"][asset_id(pos_ref)]
    children = [asset_id(tables["Transform"][asset_id(t)]["m_GameObject"]) for t in position["m_Children"]]
    assert len(children) == 10 and set(children) | {root} == set(renderers) == set(systems)
    assert all(objects[c]["m_IsActive"] and renderers[c]["m_Enabled"] for c in children)
    # Draw distortion before the colored layers, then follow native sorting layers and order.
    def sort_key(c):
        r = renderers[c]
        return (r["m_SortingLayer"], r["m_SortingOrder"], -r["m_SortingFudge"], systems[c]["startDelay"]["scalar"])
    materials = {}
    for mid, mat in tables["Material"].items():
        props = mat["m_SavedProperties"]
        textures = {key: tables["Texture2D"][asset_id(ref["m_Texture"])]
                    for key, ref in props["m_TexEnvs"] if asset_id(ref["m_Texture"])}
        materials[mat["m_Name"]] = textures
    meshes = {tables["Mesh"][o.path_id]: mesh_data(o) for o in b.objects if o.type.name == "Mesh"}
    meshes["billboard"] = {"Vertices": [-.5,-.5,0,0,0,1, .5,-.5,0,1,0,1, .5,.5,0,1,1,1, -.5,.5,0,0,1,1],
                           "Indices": [0,1,2,2,3,0]}
    tracks, frames = [], bytearray()
    for c in sorted(children, key=sort_key):
        r, p, tr = renderers[c], systems[c], transforms[c]
        mesh = tables["Mesh"].get(asset_id(r["m_Mesh"]), "billboard")
        material = tables["Material"][asset_id(r["m_Materials"][0])]["m_Name"]
        random_source = random.Random(playable["particleRandomSeed"] + children.index(c))
        assert tr["m_LocalPosition"] == dict(x=0,y=0,z=0)
        for start, birth in emissions(p):
            duration, rows = particle(p, r, birth, random_source)
            # The only non-identity 3D orientations are 180 degrees about X or Y.
            x_sign = -1 if p["InitialModule"]["rotation3D"] and abs(p["InitialModule"]["startRotationY"]["scalar"]) > 3 else 1
            y_sign = -1 if abs(tr["m_LocalRotation"]["x"]) > .99 else 1
            for row in rows:
                x,y,w,h,a,*channels = row
                frames += struct.pack("<17f", x, y, w*x_sign*tr["m_LocalScale"]["x"],
                                      h*y_sign*tr["m_LocalScale"]["y"], a*y_sign, *channels)
            tracks.append(dict(Name=objects[c]["m_Name"], Id=str(c), Start=start, Life=duration,
                               Mesh=mesh, Material=material, Count=len(rows), Custom=bool(p["CustomDataModule"]["enabled"])))
    start, length = clip["m_Start"], clip["m_Duration"]
    last = max(x["Start"] + x["Life"] for x in tracks)
    assert math.isclose(last, 1.5, abs_tol=1e-4) and start + last < 3.033
    assert Counter(t["Name"] for t in tracks)["Drop_blo"] == 23
    metadata = dict(Leader="class_1223", Source=hashlib.sha256(ORIGINAL.read_bytes()).hexdigest(),
                    Skeleton=skel_sha, Root=str(root), Seed=playable["particleRandomSeed"], Start=start,
                    Duration=length, LastVisible=last, X=position["m_LocalPosition"]["x"],
                    Y=position["m_LocalPosition"]["y"], Rate=FPS, Materials=materials, Meshes=meshes, Tracks=tracks)
    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    def put(z, key, value):
        entry = zipfile.ZipInfo(key)
        entry.compress_type = zipfile.ZIP_DEFLATED
        z.writestr(entry, value)
    with zipfile.ZipFile(OUTPUT.with_suffix(".tmp"), "w") as z:
        put(z, "effect.json", json.dumps(metadata, allow_nan=False, separators=(",", ":")).encode())
        put(z, "tracks.bin", frames)
        for obj in sorted((q for q in b.objects if q.type.name == "Texture2D"),key=lambda q:q.path_id):
            pic = obj.read()
            path = TEXTURES / (pic.m_Name + ".png")
            with Image.open(path) as image:
                assert image.size == (pic.m_Width, pic.m_Height) and image.mode == "RGBA"
            put(z, path.name, path.read_bytes())
    with zipfile.ZipFile(OUTPUT.with_suffix(".tmp")) as z:
        assert z.testzip() is None and len(z.namelist()) == 19
    OUTPUT.with_suffix(".tmp").replace(OUTPUT)
    print("Systems",len(children),"particles",len(tracks),"last",start+last,"size",OUTPUT.stat().st_size)
    print(Counter(t["Name"] for t in tracks))


if __name__ == "__main__":
    with warnings.catch_warnings():
        warnings.filterwarnings("ignore", message="No valid Unity version found.*")
        export()
