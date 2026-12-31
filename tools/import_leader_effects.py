"""Convert the 9 self-contained UnityFS leader effect bundles (1403, 1502, 1505) to Godot tracks.

Strict PathID verification against Battle/Timeline/*.json and gen2_battle_prefab_exact.json:
- Never converts 64-bit PathIDs to JS Number (pure Python int / string serialization).
- Never guesses bindings by filename.
- Leaves class_1223 (skn_class_1223_1.zip / import_leader_water.py) completely untouched.
- Note: cmn_high_evo_wipe_100000_back references 15 external CAB texture PathIDs whose
  source texture bundles are not present on disk, and cmn_high_evo_wipe_100000_front has
  0 active emitting ParticleSystems; both are intentionally excluded rather than guessed.
"""
from __future__ import annotations

import hashlib
import io
import json
import math
import random
import struct
import warnings
import zipfile
from pathlib import Path

import numpy as np
import UnityPy
from UnityPy.helpers.MeshHelper import MeshHandler

GAME = Path(__file__).resolve().parents[1]
SOURCE = GAME.parent / "assets/影之诗素材/05b-主战者演出"
TIMELINE_DIR = SOURCE / "Battle/Timeline"
BUNDLES_DIR = SOURCE / "_effect_bundles"
TEX_BUNDLES_DIR = SOURCE / "_tex_bundles"
CAB_TEX_MAP_PATH = TEX_BUNDLES_DIR / "_cab_tex_mapping.json"
EXACT_PATH = GAME / "leaders/spine/gen2_battle_prefab_exact.json"
OUTPUT = GAME / "build/leaders/effects/leader_extra_effects.zip"
DEV_OUTPUT = GAME / "leaders/effects/leader_extra_effects.zip"
FPS = 60
UNITY_VERSION = "2022.3.62f2"


def load_json(path: Path):
    return json.loads(path.read_text("utf-8-sig"))


def asset_id(ref) -> int:
    return int(ref["m_PathID"])


def curve(keys, t: float) -> float:
    if not keys:
        return 0.0
    if len(keys) == 1 or t <= keys[0]["time"]:
        return float(keys[0]["value"])
    if t >= keys[-1]["time"]:
        return float(keys[-1]["value"])
    a, b = keys[0], keys[-1]
    for k0, k1 in zip(keys, keys[1:]):
        if k1["time"] >= t:
            a, b = k0, k1
            break
    span = b["time"] - a["time"]
    if span <= 1e-9 or not math.isfinite(a["outSlope"]) or not math.isfinite(b["inSlope"]):
        return float(a["value"])
    u = (t - a["time"]) / span
    wm_a = a.get("weightedMode", 0)
    wm_b = b.get("weightedMode", 0)
    w0 = a["outWeight"] if (wm_a & 2) else 1.0 / 3.0
    w1 = b["inWeight"] if (wm_b & 1) else 1.0 / 3.0
    if w0 != 1.0 / 3.0 or w1 != 1.0 / 3.0:
        lo, hi = 0.0, 1.0
        for _ in range(20):
            mid = (lo + hi) * 0.5
            x = 3.0 * mid * (1.0 - mid) * ((1.0 - mid) * w0 + mid * (1.0 - w1)) + mid ** 3
            if x < u:
                lo = mid
            else:
                hi = mid
        u = (lo + hi) * 0.5
    v = 1.0 - u
    y1 = a["value"] + span * a["outSlope"] * w0
    y2 = b["value"] - span * b["inSlope"] * w1
    return float(v ** 3 * a["value"] + 3.0 * v * u * (v * y1 + u * y2) + u ** 3 * b["value"])


def eval_param(param, t: float, factor: float) -> float:
    if param is None:
        return 0.0
    state = param["minMaxState"]
    scale = float(param["scalar"])
    if state == 0:
        return scale
    if state == 3:
        return float(param["minScalar"]) * (1.0 - factor) + scale * factor
    high = curve(param["maxCurve"]["m_Curve"], t)
    if state == 1:
        return high * scale
    low = curve(param["minCurve"]["m_Curve"], t)
    return scale * (low * (1.0 - factor) + high * factor)


def eval_gradient(g, t: float):
    def channel(key):
        is_alpha = key == "a"
        prefix = "atime" if is_alpha else "ctime"
        n = g["m_NumAlphaKeys" if is_alpha else "m_NumColorKeys"]
        if n <= 0:
            return 1.0
        times = [g[f"{prefix}{i}"] / 65535.0 for i in range(n)]
        vals = [g[f"key{i}"][key] for i in range(n)]
        return float(np.interp(t, times, vals))
    return np.array([channel(c) for c in "rgba"], dtype=np.float64)


def rgba(col):
    return np.array([float(col[c]) for c in "rgba"], dtype=np.float64)


def eval_start_color(shade, t: float, rand: random.Random):
    st = shade["minMaxState"]
    if st == 0:
        return rgba(shade["maxColor"])
    if st == 2:
        cmax = rgba(shade["maxColor"])
        cmin = rgba(shade["minColor"])
        return cmax + (cmin - cmax) * rand.random()
    if st == 1:
        return eval_gradient(shade["maxGradient"], t)
    if st == 3:
        cmax = eval_gradient(shade["maxGradient"], t)
        cmin = eval_gradient(shade["minGradient"], t)
        return cmin + (cmax - cmin) * rand.random()
    return eval_gradient(shade["maxGradient"], rand.random())


def quat_to_z_rad(q) -> float:
    # Extract 2D Z-rotation angle from Unity quaternion (x, y, z, w)
    x, y, z, w = float(q["x"]), float(q["y"]), float(q["z"]), float(q["w"])
    siny = 2.0 * (w * z + x * y)
    cosy = 1.0 - 2.0 * (y * y + z * z)
    return math.atan2(siny, cosy)


def compute_world_2d(tr_pid: int, trs: dict):
    chain = []
    cur = tr_pid
    while cur and cur in trs:
        chain.append(trs[cur])
        cur = asset_id(trs[cur]["m_Father"])
    chain.reverse()
    wx, wy = 0.0, 0.0
    wsx, wsy = 1.0, 1.0
    wrot = 0.0
    for tr in chain:
        lp = tr["m_LocalPosition"]
        ls = tr["m_LocalScale"]
        lr = tr["m_LocalRotation"]
        c, s = math.cos(wrot), math.sin(wrot)
        lx, ly = float(lp["x"]) * wsx, float(lp["y"]) * wsy
        wx += lx * c - ly * s
        wy += lx * s + ly * c
        wsx *= float(ls["x"])
        wsy *= float(ls["y"])
        wrot += quat_to_z_rad(lr)
    return wx, wy, wsx, wsy, wrot


def emissions(p, clip_duration: float):
    e = p["EmissionModule"]
    if not e["enabled"]:
        return
    sim_speed = max(0.01, float(p.get("simulationSpeed", 1.0)))
    length = max(0.01, float(p["lengthInSec"]))
    delay = eval_param(p["startDelay"], 0.0, 0.0) / sim_speed
    for burst in e.get("m_Bursts", []):
        prob = float(burst.get("probability", 1.0))
        if prob <= 0.0:
            continue
        cycles = max(1, int(burst.get("cycleCount", 1)))
        interval = float(burst.get("repeatInterval", 0.01))
        for i in range(cycles):
            start = float(burst["time"]) + i * interval
            if start > length + 1e-4:
                break
            cnt = int(round(eval_param(burst["countCurve"], 0.0, 0.5)))
            for _ in range(max(0, cnt)):
                yield delay + start / sim_speed, min(1.0, start / length)
    rate = eval_param(e["rateOverTime"], 0.0, 0.5)
    if rate > 0.0:
        n = int(rate * length + 1e-4)
        for i in range(1, n + 1):
            t_em = i / rate
            if delay + t_em / sim_speed > clip_duration + 0.05:
                break
            yield delay + t_em / sim_speed, min(1.0, t_em / length)


def simulate_particle(p, renderer, world_tf, birth: float, rand: random.Random):
    wx, wy, wsx, wsy, wrot = world_tf
    initial = p["InitialModule"]
    size_mod = p["SizeModule"]
    color_mod = p["ColorModule"]
    rot_mod = p["RotationModule"]
    custom = p["CustomDataModule"]
    uv_mod = p["UVModule"]
    shape = p["ShapeModule"]
    vel = p["VelocityModule"]
    force = p["ForceModule"]
    limit = p["ClampVelocityModule"]
    noise = p["NoiseModule"]

    sim_speed = max(0.01, float(p.get("simulationSpeed", 1.0)))
    def start(key):
        return eval_param(initial[key], birth, rand.random())

    life = max(1.0 / FPS, start("startLifetime") / sim_speed)
    samples = math.ceil(life * FPS) + 1
    width = start("startSize")
    height = start("startSizeY") if initial.get("size3D") else width
    angle = start("startRotation")
    col = eval_start_color(initial["startColor"], birth, rand)
    factors = [rand.random() for _ in range(16)]

    # Local spawn position & velocity in emitter space
    x, y = 0.0, 0.0
    vx, vy = 0.0, 0.0
    speed0 = start("startSpeed")
    if shape["enabled"]:
        stype = int(shape["type"])
        arc = math.radians(float(shape["arc"]["value"]))
        phi = arc * rand.random()
        radius = float(shape["radius"]["value"])
        rad_thick = float(shape.get("radiusThickness", 1.0))
        r = math.sqrt(rand.uniform((1.0 - rad_thick) ** 2, 1.0))
        sx, sy = float(shape["m_Scale"]["x"]), float(shape["m_Scale"]["y"])
        px, py = float(shape["m_Position"]["x"]), float(shape["m_Position"]["y"])
        if stype == 8:  # Box
            x = px + (rand.random() - 0.5) * sx
            y = py + (rand.random() - 0.5) * sy
            vx, vy = 0.0, speed0
        elif stype == 10:  # Circle
            dist = radius * r
            x = px + dist * math.cos(phi) * sx
            y = py + dist * math.sin(phi) * sy
            vx = speed0 * math.cos(phi)
            vy = speed0 * math.sin(phi)
        elif stype == 0:  # Sphere (orthographic XY projection)
            theta = rand.random() * math.tau
            u_z = rand.uniform(-1.0, 1.0)
            sin_p = math.sqrt(max(0.0, 1.0 - u_z * u_z))
            dist = radius * (r ** (1.0 / 3.0))
            x = px + dist * sin_p * math.cos(theta) * sx
            y = py + dist * sin_p * math.sin(theta) * sy
            vx = speed0 * sin_p * math.cos(theta)
            vy = speed0 * sin_p * math.sin(theta)
        elif stype == 2:  # Hemisphere
            theta = rand.random() * math.tau
            u_z = rand.uniform(0.0, 1.0)
            sin_p = math.sqrt(max(0.0, 1.0 - u_z * u_z))
            dist = radius * r
            x = px + dist * sin_p * math.cos(theta) * sx
            y = py + dist * sin_p * math.sin(theta) * sy
            vx = speed0 * sin_p * math.cos(theta)
            vy = speed0 * sin_p * math.sin(theta)
        elif stype == 4:  # Cone
            dist = radius * r
            x = px + dist * math.cos(phi) * sx
            y = py + dist * math.sin(phi) * sy
            cone_sin = math.sin(r * math.radians(float(shape.get("angle", 25.0))))
            vx = speed0 * cone_sin * math.cos(phi)
            vy = speed0 * cone_sin * math.sin(phi)
        else:
            dist = radius * r
            x = px + dist * math.cos(phi) * sx
            y = py + dist * math.sin(phi) * sy
            vx = speed0 * math.cos(phi)
            vy = speed0 * math.sin(phi)
    else:
        vx, vy = 0.0, speed0

    # Velocity / Force / Clamp / Noise parameters
    vel_x = eval_param(vel["x"], 0.0, rand.random()) if vel["enabled"] else 0.0
    vel_y = eval_param(vel["y"], 0.0, rand.random()) if vel["enabled"] else 0.0
    force_x = eval_param(force["x"], 0.0, rand.random()) if force["enabled"] else 0.0
    force_y = eval_param(force["y"], 0.0, rand.random()) if force["enabled"] else 0.0
    gravity = eval_param(initial["gravityModifier"], 0.0, rand.random()) * -9.81
    vmax = eval_param(limit["magnitude"], 0.0, 0.5) if limit["enabled"] else 1e9
    damping = (1.0 - float(limit.get("dampen", 0.0))) ** (60.0 / FPS) if limit["enabled"] else 1.0
    noise_en = bool(noise["enabled"])
    noise_freq = max(0.01, float(noise.get("frequency", 1.0)))
    noise_amp = eval_param(noise["strength"], 0.0, 0.5) / noise_freq if noise_en else 0.0
    noise_scroll = eval_param(noise["scrollSpeed"], 0.0, 0.5) if noise_en else 0.0
    noise_phase = rand.random() * math.tau

    flip = renderer.get("m_Flip", {"x": 0, "y": 0})
    mirror_x = -1.0 if flip["x"] and rand.random() < flip["x"] else 1.0
    mirror_y = -1.0 if flip["y"] and rand.random() < flip["y"] else 1.0
    render_mode = int(renderer.get("m_RenderMode", 0))

    # UV sheet animation (if enabled, pack tilesX, tilesY, frameIndex into custom2.xyz when CustomData is off)
    uv_en = bool(uv_mod["enabled"])
    uv_tx = int(uv_mod.get("tilesX", 1)) if uv_en else 1
    uv_ty = int(uv_mod.get("tilesY", 1)) if uv_en else 1
    uv_start_f = eval_param(uv_mod["startFrame"], birth, rand.random()) if uv_en else 0.0

    # Hierarchy scale factor
    c_w, s_w = math.cos(wrot), math.sin(wrot)
    x_sign = -1.0 if initial.get("rotation3D") and abs(float(initial["startRotationY"]["scalar"])) > 3.0 else 1.0

    rows = []
    cur_angle = angle
    dt = 1.0 / FPS
    for i in range(samples):
        t = min(i / (life * FPS), 1.0)
        cx, cy = x, y
        w, h = width, height
        if size_mod["enabled"]:
            sw = eval_param(size_mod["curve"], t, factors[0])
            w *= sw
            h *= eval_param(size_mod["y"], t, factors[1]) if size_mod.get("separateAxes") else sw
        if rot_mod["enabled"]:
            ang_vel = eval_param(rot_mod["curve"], t, factors[10])
            cur_angle += ang_vel * dt * sim_speed

        # Velocity step
        spd_mod = eval_param(vel["speedModifier"], t, factors[2]) if vel["enabled"] else 1.0
        tvx = (vx + vel_x) * spd_mod
        tvy = (vy + vel_y) * spd_mod

        rot = cur_angle
        if render_mode == 1:  # StretchedBillboard
            spd = math.hypot(tvx, tvy)
            if spd > 1e-4:
                rot = math.atan2(tvy, tvx) - math.pi * 0.5
            h = abs(float(renderer.get("m_LengthScale", 1.0)) * h) + abs(float(renderer.get("m_VelocityScale", 0.0)) * spd)

        if noise_en:
            wave = t * life * noise_scroll + noise_phase
            cx += noise_amp * math.sin(wave) * math.sin(t * math.pi)
            cy += noise_amp * math.cos(1.4 * wave) * math.sin(t * math.pi)

        # Transform particle position from emitter local space to prefab root space
        rx = (cx * wsx) * c_w - (cy * wsy) * s_w + wx
        ry = (cx * wsx) * s_w + (cy * wsy) * c_w + wy

        tint = col * eval_gradient(color_mod["gradient"]["maxGradient"], t) if color_mod["enabled"] else col
        vectors = [0.0] * 8
        if custom["enabled"]:
            for s_idx in range(2):
                if custom.get(f"mode{s_idx}") != 1:
                    continue
                for c_idx in range(int(custom.get(f"vectorComponentCount{s_idx}", 0))):
                    idx = s_idx * 4 + c_idx
                    vectors[idx] = eval_param(custom[f"vector{s_idx}_{c_idx}"], t, factors[(idx + 2) % len(factors)])
        if uv_en and not custom["enabled"]:
            total_frames = max(1, uv_tx * uv_ty)
            f_val = uv_start_f + eval_param(uv_mod["frameOverTime"], t, factors[11])
            frame_idx = int(math.floor(f_val * total_frames)) % total_frames
            vectors[4] = float(uv_tx)
            vectors[5] = float(uv_ty)
            vectors[6] = float(frame_idx)

        final_rot = rot + wrot
        if rows:
            final_rot = rows[-1][4] + math.remainder(final_rot - rows[-1][4], math.tau)
        rows.append((rx, ry, w * mirror_x * x_sign * wsx, h * mirror_y * wsy, final_rot, *tint, *vectors))

        # Advance simulation
        x += tvx * dt * sim_speed
        y += tvy * dt * sim_speed
        vx += force_x * dt * sim_speed
        vy += (force_y + gravity) * dt * sim_speed
        if limit["enabled"]:
            spd = math.hypot(vx, vy)
            if spd > vmax and spd > 1e-6:
                k = (vmax + (spd - vmax) * damping) / spd
                vx *= k
                vy *= k

    assert np.isfinite(rows).all()
    return life, rows


def mesh_data(obj):
    mesh = MeshHandler(obj.read())
    mesh.process()
    verts = []
    for i, (pos, uv) in enumerate(zip(mesh.m_Vertices, mesh.m_UV0)):
        alpha = mesh.m_Colors[i][3] / 255.0 if mesh.m_Colors else 1.0
        verts += [round(float(q), 6) for q in (*pos, *uv, alpha)]
    inds = [int(v) for faces in mesh.get_triangles() for face in faces for v in face]
    assert len(verts) == 6 * mesh.m_VertexCount and max(inds) < mesh.m_VertexCount
    return {"Vertices": verts, "Indices": inds}


def resolve_timeline_bindings():
    """Verify exact 64-bit PathID bindings from Battle/Timeline/*.json."""
    all_tl = {f.name: load_json(f) for f in TIMELINE_DIR.glob("*.json")}
    ctrl_by_prefab = {}
    for fname, d in all_tl.items():
        if fname.startswith("ControlPlayableAsset"):
            pid = asset_id(d.get("prefabGameObject", {"m_PathID": 0}))
            if pid != 0:
                ctrl_by_prefab[pid] = (fname, d)

    def find_clips(timeline_name: str):
        tl = all_tl[timeline_name]
        track_ids = {asset_id(t) for t in tl["m_Tracks"]}
        out = []
        for fname, d in all_tl.items():
            clips = d.get("m_Clips")
            if not clips:
                continue
            pt = asset_id(clips[0]["m_ParentTrack"])
            if pt in track_ids and not d.get("m_Muted"):
                for c in clips:
                    out.append((d["m_Name"], c))
        return out

    # Explicit verified clip specs: (leader, mode, layer_z, bundle_stem, timeline_file, track_name, expected_root_pid)
    specs = [
        ("class_1403", "evolve", 3, "skn_class_1403_1", "Evolve_1403.json", "Control Track", 3923765171894633673),
        ("class_1403", "evolve", 3, "skn_class_1403_2", "Evolve_1403.json", "Control Track (1)", -2809850673008762748),
        ("class_1502", "evolve", 1, "skn_class_1502_2_back", "skin_class_1502_Evolve.json", "1502_2_back", 4659311205538899482),
        ("class_1502", "evolve", 3, "skn_class_1502_2_front", "skin_class_1502_Evolve.json", "1502_2_front", 6443898101021576579),
        ("class_1505", "evolve", 1, "skn_class_1505_1_back", "Evolve_1505.json", "1505_1_back", -2847909107597760839),
        ("class_1505", "evolve", 1, "skn_class_1505_2_back", "Evolve_1505.json", "1505_2_back", 7068797169935943338),
        ("class_1505", "evolve", 3, "skn_class_1505_2_front", "Evolve_1505.json", "1505_2_front", 5045954040167623601),
        ("class_1505", "excite", 1, "skn_class_1505_back_Excite", "Excite_1505.json", "back", -7365888098357389624),
        ("class_1505", "excite", 3, "skn_class_1505_front_Excite", "Excite_1505.json", "front", -1418372024136729919),
    ]

    resolved = []
    for leader, mode, zindex, stem, tl_file, track_name, expected_pid in specs:
        clips = [c for tn, c in find_clips(tl_file) if tn == track_name]
        assert len(clips) == 1, f"Expected 1 clip for {tl_file}/{track_name}, got {len(clips)}"
        clip = clips[0]
        seed = 8411
        if expected_pid in ctrl_by_prefab:
            _, cp = ctrl_by_prefab[expected_pid]
            seed = int(cp.get("particleRandomSeed", 8411))
        resolved.append({
            "leader": leader,
            "mode": mode,
            "zindex": zindex,
            "stem": stem,
            "root_pid": expected_pid,
            "start": float(clip["m_Start"]),
            "duration": float(clip["m_Duration"]),
            "seed": seed,
            "timeline": tl_file,
            "track": track_name,
            "unit_scale": 1.0,
            "offset_x": 0.0,
            "offset_y": 0.0,
        })

    # Also include class_100000 back wipe effect (EvolveVfx.cs:1605 GetEvolveBackEffectObject,
    # BackEffectOffset=(0,5,0), Ally t=0, back layer Z=1, 15 external CAB textures resolved via _cab_tex_mapping.json).
    if CAB_TEX_MAP_PATH.exists():
        resolved.append({
            "leader": "class_100000",
            "mode": "evolve",
            "zindex": 1,
            "stem": "cmn_high_evo_wipe_100000_back",
            "root_pid": -3843169243740971317,
            "start": 0.0,
            "duration": 3.033,
            "seed": 100000,
            "timeline": "EvolveVfx.GetEvolveBackEffectObject",
            "track": "BackEffect",
            "unit_scale": 0.06,
            "offset_x": 0.0,
            "offset_y": 0.75,
        })
    return resolved


def load_cab_texture_map():
    if not CAB_TEX_MAP_PATH.exists():
        return {}
    data = load_json(CAB_TEX_MAP_PATH)
    return {entry["cab"]: entry for entry in data.get("mapping", [])}


def extract_bundle_externals(env):
    for sf in env.files.values():
        if hasattr(sf, "files"):
            for f in sf.files.values():
                if hasattr(f, "externals"):
                    return [e.path for e in f.externals]
    return []


def resolve_external_texture(file_id: int, externals: list[str], cab_map: dict, all_textures: dict[str, bytes]) -> str:
    assert 0 < file_id <= len(externals), f"External file_id {file_id} out of range (len={len(externals)})"
    ext_path = externals[file_id - 1]
    cab = ext_path.split("/")[-1]
    assert cab in cab_map, f"CAB {cab} missing from _cab_tex_mapping.json"
    entry = cab_map[cab]
    tex_bundle = TEX_BUNDLES_DIR / entry["file"]
    assert tex_bundle.exists(), f"Missing external texture bundle {tex_bundle}"
    tex_name = entry["tex_names"][0]
    if tex_name not in all_textures:
        tenv = UnityPy.load(tex_bundle.read_bytes())
        found = False
        for o in tenv.objects:
            if o.type.name == "Texture2D":
                pic = o.read()
                if pic.m_Name == tex_name:
                    buf = io.BytesIO()
                    pic.image.convert("RGBA").save(buf, format="PNG", optimize=True)
                    all_textures[tex_name] = buf.getvalue()
                    found = True
                    break
        assert found, f"Texture2D {tex_name} not found inside {tex_bundle.name}"
    return tex_name


def export_all():
    UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_VERSION
    exact = load_json(EXACT_PATH)["rows"]
    bindings = resolve_timeline_bindings()
    cab_map = load_cab_texture_map()

    all_textures: dict[str, bytes] = {}
    all_meshes: dict[str, dict] = {
        "billboard": {
            "Vertices": [-0.5, -0.5, 0, 0, 0, 1, 0.5, -0.5, 0, 1, 0, 1, 0.5, 0.5, 0, 1, 1, 1, -0.5, 0.5, 0, 0, 1, 1],
            "Indices": [0, 1, 2, 2, 3, 0],
        }
    }
    all_materials: dict[str, dict] = {}
    clip_entries = []
    track_blobs: dict[str, bytes] = {}

    for spec in bindings:
        bp = BUNDLES_DIR / f"{spec['stem']}.bundle"
        raw_bytes = bp.read_bytes()
        env = UnityPy.load(raw_bytes)
        externals = extract_bundle_externals(env)
        gos, trs, pss, prs, mats, tex_names, mesh_names = {}, {}, {}, {}, {}, {}, {}
        for o in env.objects:
            t = o.type.name
            if t == "GameObject":
                gos[o.path_id] = o.read_typetree()
            elif t == "Transform":
                trs[o.path_id] = o.read_typetree()
            elif t == "ParticleSystem":
                d = o.read_typetree()
                pss[asset_id(d["m_GameObject"])] = d
            elif t == "ParticleSystemRenderer":
                d = o.read_typetree()
                prs[asset_id(d["m_GameObject"])] = d
            elif t == "Material":
                mats[o.path_id] = o.read_typetree()
            elif t == "Texture2D":
                pic = o.read()
                tex_names[o.path_id] = pic.m_Name
                if pic.m_Name not in all_textures:
                    buf = io.BytesIO()
                    pic.image.convert("RGBA").save(buf, format="PNG", optimize=True)
                    all_textures[pic.m_Name] = buf.getvalue()
            elif t == "Mesh":
                m_obj = o.read()
                mesh_names[o.path_id] = m_obj.m_Name
                if m_obj.m_Name not in all_meshes:
                    all_meshes[m_obj.m_Name] = mesh_data(o)

        # Verify root GameObject PathID matches exactly
        root_trs = [tr for tr in trs.values() if asset_id(tr["m_Father"]) == 0]
        assert len(root_trs) == 1
        actual_root_pid = asset_id(root_trs[0]["m_GameObject"])
        assert actual_root_pid == spec["root_pid"], f"PathID mismatch for {spec['stem']}: {actual_root_pid} != {spec['root_pid']}"

        # Collect materials with textures + tint/emission colors
        for mpid, m in mats.items():
            mname = m["m_Name"]
            if mname in all_materials:
                continue
            props = m["m_SavedProperties"]
            tex_map = {}
            for tk, tv in props["m_TexEnvs"]:
                tref = tv["m_Texture"]
                tpid = asset_id(tref)
                tfid = int(tref.get("m_FileID", 0))
                if tpid != 0:
                    if tfid == 0:
                        assert tpid in tex_names, f"Embedded texture missing in {spec['stem']} mat {mname}: {tpid}"
                        tex_map[tk] = tex_names[tpid]
                    else:
                        tex_map[tk] = resolve_external_texture(tfid, externals, cab_map, all_textures)
            colors = {}
            for ck, cv in props["m_Colors"]:
                if ck in ("_TintColor", "_Color", "_EmissionColor", "_BaseColor"):
                    colors[ck] = [round(float(cv[c]), 4) for c in "rgba"]
            floats = {}
            for fk, fv in props["m_Floats"]:
                if fk in ("_EmissionIntensity", "_Cutoff"):
                    floats[fk] = round(float(fv), 4)
            all_materials[mname] = {"Textures": tex_map, "Colors": colors, "Floats": floats}

        # Map GameObject -> Transform PathID
        tr_pid_by_go = {asset_id(tr["m_GameObject"]): tpid for tpid, tr in trs.items()}

        active_children = [
            gid for gid in pss
            if gid != actual_root_pid
            and gos[gid]["m_IsActive"]
            and prs.get(gid, {}).get("m_Enabled", False)
            and prs[gid]["m_Materials"]
            and asset_id(prs[gid]["m_Materials"][0]) in mats
        ]

        def sort_key(gid):
            r = prs[gid]
            return (int(r["m_SortingLayer"]), int(r["m_SortingOrder"]), -float(r["m_SortingFudge"]), float(pss[gid]["startDelay"]["scalar"]))

        tracks = []
        frames = bytearray()
        for idx_c, gid in enumerate(sorted(active_children, key=sort_key)):
            r = prs[gid]
            p = pss[gid]
            mesh_key = mesh_names.get(asset_id(r["m_Mesh"]), "billboard") if int(r["m_RenderMode"]) == 4 else "billboard"
            mat_name = mats[asset_id(r["m_Materials"][0])]["m_Name"]
            world_tf = compute_world_2d(tr_pid_by_go[gid], trs)
            rng = random.Random(spec["seed"] + idx_c * 31)
            use_custom = bool(p["CustomDataModule"]["enabled"] or p["UVModule"]["enabled"])
            unit_scale = float(spec.get("unit_scale", 1.0))
            off_x = float(spec.get("offset_x", 0.0))
            off_y = float(spec.get("offset_y", 0.0))
            for start_t, birth in emissions(p, spec["duration"]):
                dur, rows = simulate_particle(p, r, world_tf, birth, rng)
                for row in rows:
                    rx, ry, rw, rh, *rest = row
                    frames += struct.pack("<17f", rx * unit_scale + off_x, ry * unit_scale + off_y, rw * unit_scale, rh * unit_scale, *rest)
                tracks.append({
                    "Name": gos[gid]["m_Name"],
                    "Id": str(gid),
                    "Start": round(start_t, 5),
                    "Life": round(dur, 5),
                    "Mesh": mesh_key,
                    "Material": mat_name,
                    "Count": len(rows),
                    "Custom": use_custom,
                    "UvSheet": bool(p["UVModule"]["enabled"] and not p["CustomDataModule"]["enabled"]),
                })

        last_vis = max((t["Start"] + t["Life"] for t in tracks), default=0.0)
        row = exact.get(spec["leader"], {})
        front_rig = (row.get("rigs") or {}).get("front") or {}
        skel_sha = front_rig.get("skeletonTextAssetSha256") or ""

        blob_name = f"tracks_{spec['stem']}.bin"
        track_blobs[blob_name] = bytes(frames)
        clip_entries.append({
            "Leader": spec["leader"],
            "Mode": spec["mode"],
            "ZIndex": spec["zindex"],
            "Name": spec["stem"],
            "Skeleton": skel_sha,
            "Root": str(actual_root_pid),
            "Source": hashlib.sha256(raw_bytes).hexdigest(),
            "Seed": spec["seed"],
            "Start": spec["start"],
            "Duration": spec["duration"],
            "LastVisible": round(last_vis, 5),
            "Rate": FPS,
            "Blob": blob_name,
            "Tracks": tracks,
        })
        print(f"EXPORTED {spec['stem']:28s} leader={spec['leader']} mode={spec['mode']} z={spec['zindex']} ps={len(active_children):2d} particles={len(tracks):3d} start={spec['start']:.3f}s dur={spec['duration']:.3f}s lastVis={last_vis:.3f}s")

    manifest = {
        "Version": 1,
        "Materials": all_materials,
        "Meshes": all_meshes,
        "Clips": clip_entries,
    }
    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    tmp = OUTPUT.with_suffix(".tmp")

    def put(z, key, val):
        entry = zipfile.ZipInfo(key)
        entry.compress_type = zipfile.ZIP_DEFLATED
        z.writestr(entry, val)

    with zipfile.ZipFile(tmp, "w") as z:
        put(z, "manifest.json", json.dumps(manifest, allow_nan=False, separators=(",", ":")).encode("utf-8"))
        for bname, bdata in track_blobs.items():
            put(z, bname, bdata)
        for tname, tdata in sorted(all_textures.items()):
            put(z, f"tex/{tname}.png", tdata)
    with zipfile.ZipFile(tmp, "r") as z:
        assert z.testzip() is None
    tmp.replace(OUTPUT)
    if DEV_OUTPUT.parent.parent.exists():
        DEV_OUTPUT.parent.mkdir(parents=True, exist_ok=True)
        DEV_OUTPUT.write_bytes(OUTPUT.read_bytes())
    print(f"\nWROTE {OUTPUT} size={OUTPUT.stat().st_size:,} bytes | clips={len(clip_entries)} textures={len(all_textures)} meshes={len(all_meshes)} materials={len(all_materials)}")


if __name__ == "__main__":
    with warnings.catch_warnings():
        warnings.filterwarnings("ignore", message="No valid Unity version found.*")
        export_all()
