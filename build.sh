#!/usr/bin/env bash
# Build and assemble a native ARM64 PortMaster package for Nine Sols (Steam Windows build,
# Unity 2022.3.62f3 Mono, Wwise 2022.1 v145) targeting 64-bit ARM Linux handhelds
# (e.g. Anbernic RG Vita PRO / ROCKNIX).
#
# Usage:
#   ./build.sh --game <path-to-NineSols-install-dir>
#              [--out <dir>] [--prebuilt <dir-with-arm64-runtimes>] [--pmunity <checkout-dir>] [--release [tag]]
set -euo pipefail

ROOT="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
GAME_SRC=""
OUT_DIR="$ROOT/out/portmaster"
PREBUILT_DIR="${NINESOLS_PREBUILT:-$ROOT/prebuilt/arm64}"
PMUNITY_DIR="${PMUNITY:-$ROOT/vendor/portmaster-unity}"
MONO_WORK="${MONO_WORK:-$ROOT/.mono64}"
UNITY_VER="2022.3.62f3"
UNITYPY_URL="https://files.pythonhosted.org/packages/10/a4/5b1c786cae645d30c882eac7933ab7c8916e13f1a571bf7d0f2cdc942a52/unitypy-1.25.4.tar.gz"
TPK_SHA256="16f1f8b809d1cd3bc3aeebf0cd43ecd3690b326a7a88b2273e57bcd83f5df608"
MAKE_RELEASE=0
RELEASE_TAG="v1.2.0"

while [ $# -gt 0 ]; do
  case "$1" in
    --game)     GAME_SRC="$2"; shift 2 ;;
    --out)      OUT_DIR="$2"; shift 2 ;;
    --prebuilt) PREBUILT_DIR="$2"; shift 2 ;;
    --pmunity)  PMUNITY_DIR="$2"; shift 2 ;;
    --release)
      MAKE_RELEASE=1
      if [ $# -ge 2 ] && [[ "$2" != --* ]]; then
        RELEASE_TAG="$2"; shift 2
      else
        shift
      fi
      ;;
    -h|--help)  sed -n '2,8p' "$0"; exit 0 ;;
    *)          echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

if [ -z "$GAME_SRC" ] || [ ! -d "$GAME_SRC" ]; then
  echo "Error: specify --game <path-to-NineSols-Steam-install-dir>." >&2
  exit 2
fi
GAME_SRC="$(cd -P "$GAME_SRC" && pwd -P)"

DATA_DIR=""
for cand in "$GAME_SRC/NineSols_Data" "$GAME_SRC"; do
  if [ -d "$cand/Managed" ] && { [ -f "$cand/data.unity3d" ] || [ -f "$cand/globalgamemanagers" ]; }; then
    DATA_DIR="$cand"
    break
  fi
done
[ -n "$DATA_DIR" ] || { echo "Error: 'NineSols_Data' not found in $GAME_SRC" >&2; exit 1; }

DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
[ -x "$DOTNET" ] || { echo "Error: .NET 8 SDK ('dotnet') is required." >&2; exit 1; }
if [ -z "${DOTNET_ROOT:-}" ]; then
  _dotnet_dir="$(dirname "$(readlink -f "$DOTNET")")"
  [ -d "$_dotnet_dir/host" ] && export DOTNET_ROOT="$_dotnet_dir"
fi

PYTHON="${PYTHON:-$(command -v python3)}"
[ -x "$PYTHON" ] || { echo "Error: python3 is required." >&2; exit 1; }
"$PYTHON" -c 'import UnityPy, lz4.block' >/dev/null 2>&1 || {
  echo "Error: Python packages 'UnityPy' and 'lz4' are required for Post-Processing v2 shader patching (pip install UnityPy lz4)." >&2
  exit 1
}

WORK="$ROOT/work"
mkdir -p "$WORK/players" "$WORK/winbcl" "$OUT_DIR"

if [ ! -d "$PMUNITY_DIR/.git" ]; then
  PMUNITY_DIR="$ROOT/vendor/portmaster-unity"
  if [ ! -d "$PMUNITY_DIR/.git" ]; then
    echo "==> Cloning wild1walker/portmaster-unity..."
    mkdir -p "$(dirname "$PMUNITY_DIR")"
    git clone --depth 1 --recurse-submodules --shallow-submodules \
      https://github.com/wild1walker/portmaster-unity "$PMUNITY_DIR"
  fi
fi

# Ensure Wwise 2022.1 (bank version 145) + PTADPCM (0x8311) patch is applied to portmaster-unity
WWISE_PATCH="$ROOT/tools/patches/wwise-v145.patch"
if [ -f "$WWISE_PATCH" ]; then
  if git -C "$PMUNITY_DIR" apply --reverse --check "$WWISE_PATCH" >/dev/null 2>&1; then
    echo "==> Wwise v145 patch already applied to $PMUNITY_DIR"
  else
    echo "==> Applying Wwise v145 + PTADPCM patch to $PMUNITY_DIR..."
    git -C "$PMUNITY_DIR" apply "$WWISE_PATCH"
    (cd "$PMUNITY_DIR/setup-rs" && cargo build --release --bin pmu)
  fi
fi

# Ensure Mono 2022.3 bdwgc thread-exit fix is installed so Thread Pool Worker exits never double-unregister
if [ -f "$ROOT/tools/patches/thread-exit-2022.3.patch" ] && [ ! -f "$PMUNITY_DIR/tools/mono64/patches/thread-exit-2022.3.patch" ]; then
  cp -f "$ROOT/tools/patches/thread-exit-2022.3.patch" "$PMUNITY_DIR/tools/mono64/patches/thread-exit-2022.3.patch"
fi

PMU_BIN="$PMUNITY_DIR/setup-rs/target/release/pmu"
[ -x "$PMU_BIN" ] || (cd "$PMUNITY_DIR/setup-rs" && cargo build --release --bin pmu)

PMHLSLCC_BIN="$PMUNITY_DIR/tools/hlslcc/out/pmhlslcc"
[ -x "$PMHLSLCC_BIN" ] || "$PMUNITY_DIR/tools/hlslcc/build.sh"

ASMPATCH_DLL="$PMUNITY_DIR/tools/asmpatch/out/any/asmpatch.dll"
[ -f "$ASMPATCH_DLL" ] || "$DOTNET" build "$PMUNITY_DIR/tools/asmpatch/asmpatch.csproj" \
  -c Release -o "$PMUNITY_DIR/tools/asmpatch/out/any" -v q -nologo

TPK_FILE="${PMU_TPK:-$WORK/lzma.tpk}"
if [ ! -f "$TPK_FILE" ]; then
  curl -fsSL "$UNITYPY_URL" | tar -xzO unitypy-1.25.4/UnityPy/resources/lzma.tpk > "$TPK_FILE"
  echo "$TPK_SHA256  $TPK_FILE" | sha256sum -c -
fi
export PMU_TPK="$TPK_FILE"
export PMHLSLCC="$PMHLSLCC_BIN"

echo "==> Building NineSolsPatcher..."
"$DOTNET" build "$ROOT/tools/NineSolsPatcher/NineSolsPatcher.csproj" -c Release -v q -nologo
PATCHER_DLL="$ROOT/tools/NineSolsPatcher/bin/Release/net8.0/NineSolsPatcher.dll"

# Locate ARM64 open-source runtime components
UA_HOST="$PREBUILT_DIR/ua_host"
LIBIL2CPP_MONO="$PREBUILT_DIR/libil2cpp.so"
MONO_DIR="$PREBUILT_DIR/unity-2022.3-mbe"
[ -x "$UA_HOST" ] || UA_HOST="$PMUNITY_DIR/runtime/host/out/arm64/ua_host"
[ -f "$LIBIL2CPP_MONO" ] || LIBIL2CPP_MONO="$PMUNITY_DIR/runtime/mono64/out/arm64/libil2cpp_mono.so"
[ -f "$MONO_DIR/libmonobdwgc-2.0.so" ] || MONO_DIR="$MONO_WORK/out/unity-2022.3-mbe"

[ -x "$UA_HOST" ] || OPENH264=0 "$PMUNITY_DIR/runtime/build.sh"
[ -f "$LIBIL2CPP_MONO" ] || "$PMUNITY_DIR/runtime/mono64/build.sh"
[ -f "$MONO_DIR/libmonobdwgc-2.0.so" ] || "$PMUNITY_DIR/tools/mono64/build-mono.sh" "$UNITY_VER" "$MONO_WORK"

# Fetch official Unity 2022.3.62f3 Android ARM64 IL2CPP player
PLAYER_DIR="$WORK/players/$UNITY_VER"
if [ ! -f "$PLAYER_DIR/Variations/il2cpp/Release/Libs/arm64-v8a/libunity.so" ]; then
  echo "==> Fetching official Unity $UNITY_VER ARM64 Android player..."
  "$PMU_BIN" player fetch "$UNITY_VER" "$PLAYER_DIR" --backend il2cpp --abi arm64-v8a --managed
fi

# Unpack data.unity3d if present
UNPACKED_DIR="$WORK/unpacked_data"
if [ -f "$DATA_DIR/data.unity3d" ]; then
  echo "==> Unpacking data.unity3d..."
  rm -rf "$UNPACKED_DIR" && mkdir -p "$UNPACKED_DIR"
  "$PMU_BIN" unpack "$DATA_DIR/data.unity3d" --out "$UNPACKED_DIR"
else
  UNPACKED_DIR="$DATA_DIR"
fi

echo "==> Converting DX11 shaders (GLES 3.00), settings, audio, and textures (0.5x ASTC 6x6; sharp fonts & LUTs)..."
cat > "$WORK/convert.json" <<'EOF'
{
  "shaders": {"from": ["d3d11"]},
  "textures": {
    "scale": 0.5,
    "block": [6, 6],
    "quality": "fast",
    "sharp_names": "SDF|tmpro|Font|Shantell|Noto|LUT_|GeneralLUT|^Blind$",
    "scale_sharp": 1.0,
    "sharp_block": [4, 4]
  }
}
EOF
rm -rf "$WORK/converted" && mkdir -p "$WORK/converted"
"$PMU_BIN" convert "$UNPACKED_DIR" "$WORK/converted" \
  --config "$WORK/convert.json" --steps shaders,settings,audio,textures

echo "==> Staging assets, fixing Post-Processing v2 D3D11 UV-flip, and patching Managed DLLs..."
rm -rf "$WORK/staged_data" "$WORK/asmpatch_out"
mkdir -p "$WORK/staged_data"
# Hardlink unpacked data first, then overlay converted shaders/textures/settings
cp -al "$UNPACKED_DIR/." "$WORK/staged_data/"
cp -a "$DATA_DIR/Managed" "$WORK/staged_data/"
[ -d "$DATA_DIR/Resources" ] && cp -a "$DATA_DIR/Resources" "$WORK/staged_data/"
[ -f "$DATA_DIR/RuntimeInitializeOnLoads.json" ] && cp -a "$DATA_DIR/RuntimeInitializeOnLoads.json" "$WORK/staged_data/"
[ -f "$DATA_DIR/ScriptingAssemblies.json" ] && cp -a "$DATA_DIR/ScriptingAssemblies.json" "$WORK/staged_data/"
[ -f "$DATA_DIR/boot.config" ] && cp -a "$DATA_DIR/boot.config" "$WORK/staged_data/"

# Copy StreamingAssets excluding raw Wwise Audio/ (converted separately into ninesols/wwise/)
mkdir -p "$WORK/staged_data/StreamingAssets"
for item in "$DATA_DIR/StreamingAssets"/*; do
  [ -e "$item" ] || continue
  [ "$(basename "$item")" = "Audio" ] && continue
  cp -a "$item" "$WORK/staged_data/StreamingAssets/"
done

# Convert Addressables bundles in StreamingAssets/aa if present
if [ -d "$WORK/staged_data/StreamingAssets/aa" ]; then
  rm -rf "$WORK/converted_aa" && mkdir -p "$WORK/converted_aa"
  "$PMU_BIN" convert "$WORK/staged_data/StreamingAssets/aa" "$WORK/converted_aa" \
    --config "$WORK/convert.json" --steps shaders,textures
  (cd "$WORK/converted_aa" && find . -type f ! -name '.pmunity.json' -print0) | while IFS= read -r -d '' rel; do
    mkdir -p "$WORK/staged_data/StreamingAssets/aa/$(dirname "$rel")"
    cp --remove-destination -f "$WORK/converted_aa/$rel" "$WORK/staged_data/StreamingAssets/aa/$rel"
  done
fi

# Overlay converted core assets
(cd "$WORK/converted" && find . -type f ! -name '.pmunity.json' -print0) | while IFS= read -r -d '' rel; do
  mkdir -p "$WORK/staged_data/$(dirname "$rel")"
  cp --remove-destination -f "$WORK/converted/$rel" "$WORK/staged_data/$rel"
done

# Fix D3D11 UNITY_UV_STARTS_AT_TOP UV flips (PPv2 & GrabPass) and 2DxFX negative-alpha clamp
"$PYTHON" "$ROOT/tools/fix_ppv2_yflip.py" \
  "$WORK/staged_data/sharedassets0.assets" \
  "$WORK/staged_data/resources.assets"

# Switch Tier2/3 HDR targets to 32-bit R11G11B10, disable Log/Warning Mono stack-trace unwinds,
# and enable defaultIsNativeResolution so UA_RENDER_SIZE boots without 1080p software-scaling FBOs
"$PYTHON" "$ROOT/tools/optimize_assets.py" \
  --hdr32 --no-warn-stacktrace --native-res \
  "$WORK/staged_data/globalgamemanagers"

# Patch Managed DLLs (asmpatch streaming-assets + NineSolsPatcher Wwise/Quality fixes)
mkdir -p "$WORK/asmpatch_out"
"$DOTNET" "$ASMPATCH_DLL" --with=streaming-assets "$WORK/staged_data/Managed" "$WORK/asmpatch_out"
if compgen -G "$WORK/asmpatch_out/*.dll" >/dev/null; then
  cp -f "$WORK/asmpatch_out"/*.dll "$WORK/staged_data/Managed/"
fi
"$DOTNET" "$PATCHER_DLL" "$WORK/staged_data/Managed"

echo "==> Fetching Unity $UNITY_VER Unix BCL (winbcl)..."
mkdir -p "$WORK/winbcl"
"$PMU_BIN" winbcl "$WORK/staged_data" "$WORK/winbcl" --player "$PLAYER_DIR" >/dev/null
BCL_ARGS=()
for dll in "$WORK/winbcl"/*.dll; do
  [ -f "$dll" ] && BCL_ARGS+=(--managed-file "$dll")
done

DEST="$OUT_DIR/ninesols"
rm -rf "$DEST" && mkdir -p "$DEST/lib" "$DEST/data"

echo "==> Converting Wwise 2022.1 (v145) soundbanks and loose Media/*.wem..."
WWISE_BANKS="$DATA_DIR/StreamingAssets/Audio/GeneratedSoundBanks/Windows"
WWISE_LIB="$DATA_DIR/Plugins/x86_64/AkSoundEngine.dll"
"$PMU_BIN" wwise --check --wwise-lib "$WWISE_LIB" "$WWISE_BANKS" "$DEST/wwise"

echo "==> Packing Android ARM64 APK + OBBs..."
rm -rf "$WORK/android" && mkdir -p "$WORK/android"
"$PMU_BIN" android-data \
  --src "$WORK/staged_data" \
  --pkg "$PLAYER_DIR" \
  --name "ninesols" \
  --mono64 \
  --no-inline-textures \
  --streaming-assets both \
  "${BCL_ARGS[@]}" \
  --out "$WORK/android" \
  --pack all \
  --package "com.redcandlegames.ninesols" \
  --version-code 1 \
  --zip-dir "$DEST"
cp -f "$WORK/android/plugins.map" "$DEST/plugins.map"

cp -f "$ROOT/portmaster/Nine Sols.sh" "$OUT_DIR/Nine Sols.sh"
chmod 755 "$OUT_DIR/Nine Sols.sh"
cp -f "$ROOT/portmaster/ninesols/port.env" "$DEST/port.env"
cp -f "$ROOT/portmaster/ninesols/gamepad.ini" "$DEST/gamepad.ini"
cp -f "$ROOT/portmaster/ninesols/port.json" "$DEST/port.json"
cp -f "$UA_HOST" "$DEST/ua_host" && chmod 755 "$DEST/ua_host"
cp -f "$PLAYER_DIR/Variations/il2cpp/Release/Libs/arm64-v8a/libmain.so" "$DEST/lib/libmain.so"
cp -f "$PLAYER_DIR/Variations/il2cpp/Release/Libs/arm64-v8a/libunity.so" "$DEST/lib/libunity.so"
cp -f "$LIBIL2CPP_MONO" "$DEST/lib/libil2cpp.so"
cp -f "$MONO_DIR/libmonobdwgc-2.0.so" "$DEST/lib/libmonobdwgc-2.0.so"
[ -f "$MONO_DIR/libMonoPosixHelper.so" ] && cp -f "$MONO_DIR/libMonoPosixHelper.so" "$DEST/lib/libMonoPosixHelper.so"
[ -f "$MONO_DIR/libmono-native.so" ] && cp -f "$MONO_DIR/libmono-native.so" "$DEST/lib/libmono-native.so"

if [ "$MAKE_RELEASE" -eq 1 ]; then
  REL_ZIP="$ROOT/out/Nine-Sols-ARM64-Runtime-${RELEASE_TAG}.zip"
  REL_STAGE="$WORK/rel_stage"
  rm -rf "$REL_STAGE" "$REL_ZIP"
  mkdir -p "$REL_STAGE/arm64/unity-2022.3-mbe"
  cp -f "$UA_HOST" "$REL_STAGE/arm64/ua_host"
  cp -f "$LIBIL2CPP_MONO" "$REL_STAGE/arm64/libil2cpp.so"
  cp -f "$MONO_DIR/libmonobdwgc-2.0.so" "$REL_STAGE/arm64/unity-2022.3-mbe/"
  [ -f "$MONO_DIR/libMonoPosixHelper.so" ] && cp -f "$MONO_DIR/libMonoPosixHelper.so" "$REL_STAGE/arm64/unity-2022.3-mbe/"
  [ -f "$MONO_DIR/libmono-native.so" ] && cp -f "$MONO_DIR/libmono-native.so" "$REL_STAGE/arm64/unity-2022.3-mbe/"
  (cd "$REL_STAGE" && zip -q -r -9 "$REL_ZIP" arm64)
  rm -rf "$REL_STAGE"
  echo "==> Built clean open-source runtime archive: $REL_ZIP ($(du -h "$REL_ZIP" | awk '{print $1}'))"
fi

echo "==> Done! PortMaster package ready in $OUT_DIR (Nine Sols.sh + ninesols/)"
du -sh "$DEST"
