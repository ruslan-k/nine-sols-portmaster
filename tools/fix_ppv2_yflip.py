#!/usr/bin/env python3
"""
Fix Unity shaders translated from Direct3D 11 bytecode to OpenGL ES 3.00 by pmhlslcc:

1. Unity PostProcessing Stack v2 (`Hidden/PostProcessing/*` in sharedassets0.assets):
   Fullscreen-triangle UVs flipped vertically (`y = 1 - y`), inverting both camera output
   and `Lut2DBaker`'s 2D LUT green channel.
2. GrabPass / ComputeGrabScreenPos shaders (`BlendModes/*`, `Henry/SpriteDefault/YiCloak`,
   `QFSW/Blur`, `2DxFX/Standard/Water*` in resources.assets):
   `_GrabTexture` / `_BMSharedGT` sampled with `1.0 - y` instead of `y`, vertically mirroring
   additive/multiply/overlay light layers and water/blur effects on OpenGL ES 3.00.
3. 2DxFX unclamped negative alpha (`2DxFX/Standard/*` in resources.assets):
   Computes `alpha = tex.a * color.a - _Alpha` without clamping at `0.0`. On HDR FP16
   cameras (e.g. `AltarAnimaitonCamera` during the Apemen ritual cutscene), GLES3 does not
   clamp negative `SrcAlpha`, turning hidden speech bubbles (`_Alpha = 1.0`, `Blend SrcAlpha One`)
   into subtractive black outlines around semi-transparent sprite edges. Clamping `max(..., 0.0)`
   fixes all 50 `2DxFX/Standard/*` shaders.

Each replacement preserves the EXACT byte length of the GLSL source string so all Unity
ShaderSubProgram offsets, string lengths, and 4-byte alignments stay 100% unchanged.
"""
import re
import sys
import lz4.block
import UnityPy

PPV2_REPLACEMENTS = [
    (
        b"u_xlat0.xy * vec2(0.5, -0.5) + vec2(0.0, 1.0);",
        b"u_xlat0.xy * vec2(0.5,  0.5) + vec2(0.0, 0.0);",
    ),
    (
        b"in_POSITION0.xy * vec2(0.5, -0.5) + vec2(0.5, 0.5);",
        b"in_POSITION0.xy * vec2(0.5,  0.5) + vec2(0.5, 0.5);",
    ),
    (
        b"in_TEXCOORD0.xy * vec2(1.0, -1.0) + vec2(0.0, 1.0);",
        b"in_TEXCOORD0.xy * vec2(1.0,  1.0) + vec2(0.0, 0.0);",
    ),
    (
        b"u_xlat0 * vec4(0.5, -0.5, 0.5, -0.5) + vec4(0.0, 1.0, 0.0, 1.0);",
        b"u_xlat0 * vec4(0.5,  0.5, 0.5,  0.5) + vec4(0.0, 0.0, 0.0, 0.0);",
    ),
]

GRAB_REPLACEMENTS = [
    (
        b"(-u_xlat0.y) * 0.5 + 1.0;",
        b"( u_xlat0.y) * 0.5 + 0.0;",
    ),
    (
        b"(-u_xlat1.y) * 0.5 + 1.0;",
        b"( u_xlat1.y) * 0.5 + 0.0;",
    ),
    (
        b"(-u_xlat2.y) * 0.5 + 1.0;",
        b"( u_xlat2.y) * 0.5 + 0.0;",
    ),
    (
        b"u_xlat0.xy * vec2(1.0, -1.0) + u_xlat0.ww;",
        b"u_xlat0.xy * vec2(1.0,  1.0) + u_xlat0.ww;",
    ),
    (
        b"u_xlat0.xwy * vec3(0.5, 0.5, -0.5);",
        b"u_xlat0.xwy * vec3(0.5, 0.5,  0.5);",
    ),
]

for old, new in PPV2_REPLACEMENTS + GRAB_REPLACEMENTS:
    assert len(old) == len(new), f"Length mismatch: {len(old)} != {len(new)}"

GRAB_PREFIXES = (
    "BlendModes/",
    "Henry/SpriteDefault/YiCloak",
    "QFSW/Blur",
    "2DxFX/Standard/Water",
)

# Match `    SV_Target0.w = <expr> + (-_Alpha);` or `    u_xlatN.w = <expr> + (-_Alpha);`
# (and PlasmaShield's `u_xlat0.x = u_xlat0.x * u_xlat1.w + (-_Alpha);` feeding SV_Target0.w).
ALPHA_SUB_RE = re.compile(
    rb"    (SV_Target0\.w|u_xlat\d+\.w) = ([^\n;]+) \+ \(-_Alpha\);"
)
PLASMA_SHIELD_RE = re.compile(
    rb"    u_xlat0\.x = u_xlat0\.x \* u_xlat1\.w \+ \(-_Alpha\);"
)


def clamp_2dxfx_alpha(shader_name: str, raw: bytes) -> tuple[bytes, int]:
    if not shader_name.startswith("2DxFX/Standard/"):
        return raw, 0
    count = 0

    def repl(m: re.Match) -> bytes:
        nonlocal count
        orig = m.group(0)
        lhs = m.group(1)
        rhs = m.group(2).replace(b" * ", b"*")
        body = lhs + b"=max(" + rhs + b"-_Alpha,0.0);"
        pad = len(orig) - len(body)
        if pad < 0:
            body = lhs + b"=max(" + rhs + b"-_Alpha,0.);"
            pad = len(orig) - len(body)
        assert pad >= 0, f"Cannot fit exact-length clamp for {orig!r}"
        count += 1
        return (b" " * pad) + body

    patched = ALPHA_SUB_RE.sub(repl, raw)
    if shader_name == "2DxFX/Standard/PlasmaShield":
        def repl_ps(m: re.Match) -> bytes:
            nonlocal count
            orig = m.group(0)
            body = b"u_xlat0.x=max(u_xlat0.x*u_xlat1.w-_Alpha,0.0);"
            pad = len(orig) - len(body)
            assert pad >= 0
            count += 1
            return (b" " * pad) + body
        patched = PLASMA_SHIELD_RE.sub(repl_ps, patched)
    return patched, count


def replacements_for(shader_name: str):
    if shader_name.startswith("Hidden/PostProcessing/"):
        return PPV2_REPLACEMENTS
    if shader_name.startswith(GRAB_PREFIXES):
        return GRAB_REPLACEMENTS
    return None


def fix_assets(path: str) -> None:
    env = UnityPy.load(path)
    shaders_fixed = 0
    total_subs = 0

    for o in env.objects:
        if o.type.name != "Shader":
            continue
        t = o.read_typetree()
        nm = t.get("m_ParsedForm", {}).get("m_Name", "")
        reps = replacements_for(nm)
        is_2dxfx = nm.startswith("2DxFX/Standard/")
        if not reps and not is_2dxfx:
            continue
        plats = t.get("platforms", [])
        if 9 not in plats:
            continue

        blob = bytes(t["compressedBlob"])
        offsets = list(t["offsets"])
        clens = list(t["compressedLengths"])
        ulens = list(t["decompressedLengths"])

        new_blob = bytearray()
        new_offsets = []
        new_clens = []
        changed_shader = False

        for pi, plat in enumerate(plats):
            off_entry = offsets[pi]
            cl_entry = clens[pi]
            ul_entry = ulens[pi]
            is_list = isinstance(off_entry, list)
            offs_l = off_entry if is_list else [off_entry]
            cls_l = cl_entry if is_list else [cl_entry]
            uls_l = ul_entry if is_list else [ul_entry]

            out_offs, out_cls = [], []
            for off, cl, ul in zip(offs_l, cls_l, uls_l):
                chunk = blob[off:off + cl]
                if plat == 9:
                    raw = lz4.block.decompress(chunk, uncompressed_size=ul)
                    patched = raw
                    if reps:
                        for old, new in reps:
                            cnt = patched.count(old)
                            if cnt:
                                patched = patched.replace(old, new)
                                total_subs += cnt
                                changed_shader = True
                    if is_2dxfx:
                        patched, acnt = clamp_2dxfx_alpha(nm, patched)
                        if acnt:
                            total_subs += acnt
                            changed_shader = True
                    if patched != raw:
                        assert len(patched) == len(raw) == ul
                        chunk = lz4.block.compress(patched, store_size=False)
                out_offs.append(len(new_blob))
                out_cls.append(len(chunk))
                new_blob.extend(chunk)

            new_offsets.append(out_offs if is_list else out_offs[0])
            new_clens.append(out_cls if is_list else out_cls[0])

        if changed_shader:
            t["compressedBlob"] = bytes(new_blob)
            t["offsets"] = new_offsets
            t["compressedLengths"] = new_clens
            o.save_typetree(t)
            shaders_fixed += 1

    if shaders_fixed:
        data = env.file.save()
        with open(path, "wb") as f:
            f.write(data)
    print(f"[fix_ppv2_yflip] {path}: fixed {shaders_fixed} shaders ({total_subs} GLES3 patches applied)")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print(f"Usage: {sys.argv[0]} <assets_file> [...]", file=sys.stderr)
        sys.exit(2)
    for arg in sys.argv[1:]:
        fix_assets(arg)
