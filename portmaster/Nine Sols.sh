#!/bin/bash
# PORTMASTER: ninesols.zip, Nine Sols.sh

XDG_DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}

if [ -d "/opt/system/Tools/PortMaster/" ]; then
  controlfolder="/opt/system/Tools/PortMaster"
elif [ -d "/opt/tools/PortMaster/" ]; then
  controlfolder="/opt/tools/PortMaster"
elif [ -d "$HOME/.config/PortMaster/" ]; then
  controlfolder="$HOME/.config/PortMaster"
elif [ -d "$XDG_DATA_HOME/PortMaster/" ]; then
  controlfolder="$XDG_DATA_HOME/PortMaster"
else
  controlfolder="/roms/ports/PortMaster"
fi

[ -f "$controlfolder/control.txt" ] && source "$controlfolder/control.txt"
[ -f "${controlfolder}/mod_${CFW_NAME}.txt" ] && source "${controlfolder}/mod_${CFW_NAME}.txt"
type get_controls >/dev/null 2>&1 && get_controls

SCRIPT_DIR="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
if [ -d "$SCRIPT_DIR/ninesols" ]; then
  GAMEDIR="$SCRIPT_DIR/ninesols"
else
  GAMEDIR="/${directory:-roms}/ports/ninesols"
fi
cd "$GAMEDIR" || exit 1
mv -f "$GAMEDIR/log.txt" "$GAMEDIR/log.prev.txt" 2>/dev/null
exec > "$GAMEDIR/log.txt" 2>&1
echo "Nine Sols: ${CFW_NAME:-linux} on ${DEVICE_NAME:-$(uname -n)} (${DEVICE_ARCH:-$(uname -m)}), ${DISPLAY_WIDTH:-?}x${DISPLAY_HEIGHT:-?}, RAM $(awk '/MemTotal/{print int($2/1024)" MB"}' /proc/meminfo)"

if [ "$(uname -m)" != aarch64 ]; then
  type pm_message >/dev/null 2>&1 && pm_message "Nine Sols requires a 64-bit ARM (aarch64) system (this one: $(uname -m))."
  sleep 8
  type pm_finish >/dev/null 2>&1 && pm_finish
  exit 1
fi

if [ ! -f "$GAMEDIR/ninesols.apk" ] || [ ! -f "$GAMEDIR/lib/libunity.so" ] || [ ! -f "$GAMEDIR/lib/libmonobdwgc-2.0.so" ]; then
  type pm_message >/dev/null 2>&1 && pm_message "Nine Sols game data or runtime libraries are missing in $GAMEDIR."
  sleep 8
  type pm_finish >/dev/null 2>&1 && pm_finish
  exit 1
fi

mkdir -p "$GAMEDIR/data"

# Wayland / Sway defaults (ROCKNIX on RG Vita PRO)
for _wsock in /var/run/0-runtime-dir/wayland-1 /var/run/0-runtime-dir/wayland-0; do
  if [ -S "$_wsock" ]; then
    export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/var/run/0-runtime-dir}"
    export WAYLAND_DISPLAY="${WAYLAND_DISPLAY:-$(basename "$_wsock")}"
    if [ -z "${SWAYSOCK:-}" ]; then
      _ssock="$(ls /var/run/0-runtime-dir/sway-ipc.*.sock 2>/dev/null | head -n 1 || true)"
      [ -n "$_ssock" ] && export SWAYSOCK="$_ssock"
    fi
    export SDL_VIDEODRIVER="${SDL_VIDEODRIVER:-wayland}"
    export SDL_AUDIODRIVER="${SDL_AUDIODRIVER:-pulseaudio}"
    export MALI_WAYLAND_AFBC="${MALI_WAYLAND_AFBC:-0}"
    break
  fi
done

[ -n "${sdl_controllerconfig:-}" ] && export SDL_GAMECONTROLLERCONFIG="${SDL_GAMECONTROLLERCONFIG:-$sdl_controllerconfig}"
if [ -z "${SDL_GAMECONTROLLERCONFIG_FILE:-}" ] && [ -f "$controlfolder/gamecontrollerdb.txt" ]; then
  export SDL_GAMECONTROLLERCONFIG_FILE="$controlfolder/gamecontrollerdb.txt"
fi

export LD_LIBRARY_PATH="$GAMEDIR/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export UA_FPS="${UA_FPS:-0}"
export UA_GL_PROGCACHE=1
export UA_GL_ARENA=1
export UA_PAD_NAME="${UA_PAD_NAME:-Xbox Wireless Controller}"
export UA_TOUCH="${UA_TOUCH:-0}"
[ -d "$GAMEDIR/wwise" ] && export UA_WWISE_DATA="${UA_WWISE_DATA:-$GAMEDIR/wwise}"

# Load per-game runtime overrides
[ -f "$GAMEDIR/port.env" ] && source "$GAMEDIR/port.env"

# Prevent stale Screenmanager / DefaultResolution entries in PlayerPrefs from overriding
# UA_RENDER_SIZE with Unity Android's software-scaling offscreen blit
if [ -n "${UA_RENDER_SIZE:-}" ] && ls "$GAMEDIR"/data/shared_prefs/*.prefs >/dev/null 2>&1; then
  sed -i '/Screenmanager Resolution /d; /DefaultResolution/d; /ResolutionCheckedV2/d' "$GAMEDIR"/data/shared_prefs/*.prefs 2>/dev/null || true
fi

chmod +x "$GAMEDIR/ua_host" 2>/dev/null || true

if [ -n "${GPTOKEYB2:-}" ]; then
  $GPTOKEYB2 "ua_host" -c "$GAMEDIR/gamepad.ini" &
elif [ -n "${GPTOKEYB:-}" ]; then
  $GPTOKEYB "ua_host" &
fi
type pm_platform_helper >/dev/null 2>&1 && pm_platform_helper "$GAMEDIR/ua_host"

./ua_host "$GAMEDIR"
rc=$?
echo "Nine Sols exited ($rc)"

type pm_finish >/dev/null 2>&1 && pm_finish
exit $rc
