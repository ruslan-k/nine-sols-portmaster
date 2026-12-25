# Nine Sols — Native ARM64 PortMaster Port

Native 64-bit ARM (`aarch64`) Linux PortMaster port of **Nine Sols** (Red Candle Games, Steam Windows build, Unity `2022.3.62f3` Mono) built on top of [`wild1walker/portmaster-unity`](https://github.com/wild1walker/portmaster-unity).

Tested live on **Anbernic RG Vita PRO** (RK3576, Mali-G52 MP2, 1920×1080 60 Hz OLED, 4 GB RAM, ROCKNIX Wayland/Sway).

> **No game assets or proprietary engine binaries are included in this repository.**
> You must supply your own legitimately purchased Steam (Windows) copy of **Nine Sols** (`AppID 1809540`). The build script fetches the official Unity `2022.3.62f3` Android player directly from Unity's servers and extracts Wwise Vorbis codebooks locally from your own copy's `AkSoundEngine.dll`.

---

## Highlights & Technical Notes

- **Native ARM64 Unity 2022.3.62f3 Mono Execution:** Runs natively on `aarch64` via `ua_host` + `libil2cpp_mono.so` + ARM64 `unity-2022.3-mbe` (`libmonobdwgc-2.0.so`, patched with `tools/patches/thread-exit-2022.3.patch` to prevent Boehm GC `GC_destroy_thread_local` double-unregister crashes when idle .NET Thread Pool Workers exit) and the official Unity `2022.3.62f3` Android ARM64 player (zero Box64/Wine overhead).
- **Full Wwise 2022.1 (`bank_version = 145`) Open-Source Audio (`tools/patches/wwise-v145.patch`):**
  - Extends `portmaster-unity`'s `pmu wwise` converter to parse Wwise 2022.1 (`v145`) `STMG` & `HIRC` soundbanks byte-for-byte, decode Wwise `0x8311` Platinum ADPCM (`PTADPCM`), resolve loose `Media/*.wem` files, and deduplicate all 251 shared streamed media tracks into `Init.uaww.pak`.
  - Converts and verifies all **203 soundbanks** (3,969 events, 9,384 nodes, 0 unresolved; Vorbis codebooks read locally from your `AkSoundEngine.dll`).
  - Plays dynamic music, ambience, voices, and SFX at 48 kHz stereo through `ua_host`'s built-in open-source `wwplay` mixer (~1.8% of one CPU core).
- **GLES 3.00 Shader, Post-Processing v2, GrabPass & 2DxFX Fixes (`tools/fix_ppv2_yflip.py`):**
  - Translates 928/934 Direct3D 11 shaders to GLES 3.00 (`7,836` programs).
  - Strips baked D3D11 `#if UNITY_UV_STARTS_AT_TOP` vertical UV flips from all 18 `Hidden/PostProcessing/*` shaders in `sharedassets0.assets` (153 flips) — fixing upside-down camera rendering and inverted `Lut2DBaker` 2D LUT green-channel corruption — and all 21 GrabPass / `ComputeGrabScreenPos` shaders in `resources.assets` (`BlendModes/*`, `Henry/SpriteDefault/YiCloak`, `QFSW/Blur`, `2DxFX/Standard/Water*`, 408 flips), fixing vertically mirrored light/color-blend overlay layers and water/blur grab effects.
  - Clamps unclamped `alpha - _Alpha` outputs to `max(..., 0.0)` across all 50 `2DxFX/Standard/*` shaders in `resources.assets` (including `2DxFX/Standard/Mystic_Distortion`), preventing negative `SrcAlpha` on HDR FP16 cameras (such as `AltarAnimaitonCamera`) from subtracting RGB and drawing black outlines around hidden speech bubbles.
- **Mali-G52 Texture & Memory Optimization:**
  - Converts all 4,144 textures (`27.9 GB → 3.26 GB`) to native Mali **ASTC 6×6 at `0.5×` scale**, reducing Nine Sols' `16384×8192` sprite atlases to `8192×4096` (required for Mali-G52's `GL_MAX_TEXTURE_SIZE = 16383`) while remapping 32,303 `SpriteAtlas` entries and 12,217 `Sprite`s automatically.
  - Preserves UI/SDF fonts and `AmplifyColor` LUT textures (`LUT_VintageRed`, `LUT_FoggyNight`, `GeneralLUT_Dark`, `GeneralLUT_Light`, `Blind`) at `1.0×` full resolution (`ASTC 4×4`).
- **Targeted Managed Patches (`tools/NineSolsPatcher`):**
  - Guards all 23 Wwise `Ak*.CopyTo(T)` methods against `null` SWIG sub-struct pointers so `AkWwiseInitializationSettings.InitializeSoundEngine()` completes cleanly and loads `Init.bnk` (42 buses + 251 streamed tracks).
  - Keeps `RCGUI.QualityRotateSelector.GetDefaultGPULevel()` at `2` (`globalTextureMipmapLimit = 0`) so pre-scaled `0.5×` ASTC textures are never halved a second time on `<1080p` render targets.
  - Hides the top-right beta/staging `VersionText` watermark (`IsAlwaysShow == false`), matching retail Steam behavior.
  - Enables Unity Post-Processing v2's mobile-optimized 4-tap `Bloom.fastMode` (`BLOOM_LOW`), switches `RuntimeUtilities.defaultHDRRenderTextureFormat` and Tier2/3 `CameraHDRMode` to 32-bit `R11G11B10` (`RGB111110Float`, halving HDR LPDDR4X bandwidth vs 64-bit `ARGBHalf`), disables `Camera.allowMSAA` on post-processed cameras, pins PPv2 `Dithering` blue-noise texture index `0`, switches `AmplifyColorBase` to `Quality.Mobile` (`ApplyDithering = false`), and renders soft diffuse `LightMask` (`CameraCore.maskTexture` & `StartMenuLogic.maskTexture`) at half resolution (`width/2 × height/2`, Bilinear).
  - Disables Mono script stack-trace unwinding for `Log` and `Warning` messages (`PlayerSettings.m_StackTraceTypes`) while keeping `Error`/`Assert`/`Exception` stack traces intact.
  - Fixes `Physics2D.autoSyncTransforms = false` object-pooling and culling edge cases: normalizes `default(Quaternion)` `(0,0,0,0)` spawns in `PoolObject.OverrideTransformSetting()` and `RandomEmitPoolObj.EmitObj()` to `Quaternion.identity`, snapshots and restores `BouncingSprite` soft-body rest poses/meshes across pool reuse and scene culling (preserving rotated scene-resident instances), and zeroes/syncs `Rigidbody2D` velocity & pose in `TransformResetter.EnterLevelReset()`, `PoolObject.TransformReset()`, and `Collider2DHitGroundOnceDetector.OnBorrowFromPoolOnEnable()`.
  - Fixes Windows-compiled `InControl.dll` on the Android player: patches `InControl.Utility.GetPlatformName(bool)` to read `UnityEngine.SystemInfo.operatingSystem` (instead of the `#if UNITY_STANDALONE_WIN` `GetWindowsVersion()` path, which bypassed all Android profiles and fell back to `XboxOneWinUnityProfile` with mismatched Windows DirectInput axes/buttons), remaps `XboxOneBluetoothAndroidUnityProfile` triggers from Bluetooth-only `Analog 12/11` to standard Android `AXIS_LTRIGGER`/`AXIS_RTRIGGER` (`Analog 6/7`), and disables `InControl.UnityKeyboardProvider` so Unity Android's built-in gamepad-to-keyboard synthesis (`L1` → `LeftShift`, `Start` → `Return`) cannot double-trigger keyboard bindings (`LB` parrying + dashing) or flicker UI prompts to keyboard keys.
- **Native Gamepad Support:** Uses `UA_PAD_NAME="Xbox Wireless Controller"` with Nine Sols' patched `InControl` Android Xbox profile (`A/B/X/Y`, `LB/RB`, `LT/RT`, `Start/Select`, dual sticks, full D-Pad, and native Xbox button glyphs).
- **16:9 Display Support:** Nine Sols enforces 16:9 aspect ratios in `ResolutionSetting`. `NineSolsPatcher` syncs `ResolutionSetting` to `Display.main.systemWidth × systemHeight`, and `port.env` defaults to `UA_RENDER_SIZE=960x540` (exact `0.5×` integer divisor of `1920×1080`, GPU-scaled cleanly to 1080p with sharp UI/text; override to `1024x576` or `1280x720` in `port.env` if desired).

---

## Verified Live Metrics (Anbernic RG Vita PRO / ROCKNIX)

| Metric | Result |
|---|---|
| Render Resolution | `960×540` (`0.5×` exact integer scale to `1920×1080`, `UA_RENDER_SIZE=960x540`) |
| Opening Cutscenes (1080p VP8 WebM) | **60.0 FPS** locked (`16.7 ms` avg) |
| Gameplay Uncapped (`UA_FRAME_LOCK=` unset) | **60.0 FPS** (`16.67 ms` avg / `16.46 ms` p50, vs 54.4 FPS before optimizations) |
| Gameplay Default (`UA_FRAME_LOCK=45`) | **45.0 FPS** locked (`22.20 ms` avg / `22.20 ms` p50 / `22.31 ms` p99, 0 hitch) |
| Sustained 5-Min Thermal Soak (9V PD) | `package` **74.8–75.8°C** (`>7°C` below `83°C` trip), `ddr` **81.3°C** (down from `86.8°C`) |
| Idle / Dialogue (`UA_IDLE_FPS=20:60`) | Drops to **20 FPS** after 60 s without input (`-47%` CPU, `+0.0°C` thermal rise), instant 1-frame wakeup |
| Audio (Wwise 2022.1 v145) | 48 kHz stereo via `wwplay` + PipeWire (42 buses, all 203 banks) |
| Disk Footprint | ~8.0 GB (`5.4 GB` APK + 2 OBBs + `2.6 GB` `wwise/`) |

---

## Requirements (Build Machine)

- Linux x86_64 or arm64 host with ~40 GB temporary free disk space (`data.unity3d` unpacks to ~29 GB during build)
- `git`, `curl`, `zip`, `tar`, Rust/Cargo (to build `pmu`), `.NET 8 SDK` (`dotnet`), and Python 3 with `UnityPy` and `lz4` (`pip install UnityPy lz4`)
- Steam Windows installation of **Nine Sols** (`NineSols_Data/` containing `data.unity3d`, `Managed/`, `Plugins/x86_64/AkSoundEngine.dll`, `StreamingAssets/`)
- Optionally, the prebuilt open-source ARM64 runtime zip (`Nine-Sols-ARM64-Runtime-v1.2.0.zip`) from the [GitHub Releases](https://github.com/ruslan-k/nine-sols-portmaster/releases) page to skip cross-compiling `ua_host` and Mono `unity-2022.3-mbe`

---

## Building the Port

1. Clone this repository and (optionally) extract the open-source ARM64 runtime release archive:

   ```bash
   git clone https://github.com/ruslan-k/nine-sols-portmaster.git
   cd nine-sols-portmaster
   mkdir -p prebuilt
   unzip Nine-Sols-ARM64-Runtime-v1.2.0.zip -d prebuilt
   ```

2. Run `build.sh` pointing to your Steam Windows **Nine Sols** install directory:

   ```bash
   ./build.sh --game "/path/to/Nine Sols"
   ```

   (`build.sh` automatically clones `portmaster-unity`, applies `tools/patches/wwise-v145.patch`, converts shaders/textures/Wwise banks, patches assemblies, fetches Unity `2022.3.62f3` Android runtime + Unix BCL, and packs `out/portmaster/`.)

3. Copy `out/portmaster/Nine Sols.sh` and `out/portmaster/ninesols/` into your handheld's `ports/` folder (e.g. `/storage/roms/ports/` on ROCKNIX).

---

## Controls (Default Xbox Layout)

| Button | Action |
|---|---|
| Left Stick | Move / Navigate |
| Right Stick | Camera / Map Pan |
| D-Pad Up | Medicine Pipe (Heal) |
| D-Pad Left / Right | Switch Item / Navigate |
| `A` | Jump / Confirm |
| `B` | Hack / Interact / Cancel |
| `X` | Slash / Attack |
| `Y` | Bow / Special Weapon |
| `LB` / `RB` | Parry / Talisman (`FooAttack`) |
| `LT` / `RT` | Mystic Nymph (Drone) / Dash (Dodge) |
| `Start` | Pause Menu |
| `Select` | Map |
| `Select + Start` | Exit port (`gptokeyb2`) |

---

## Runtime Configuration (`ninesols/port.env`)

- `UA_RENDER_SIZE=960x540` — Render swapchain resolution (`960x540` exact `0.5×` divisor of `1080p`; set `1024x576` or `1280x720` on stronger GPUs).
- `UA_FRAME_LOCK=45` — Smooth hardware-paced 45.0 FPS lock (`22.2 ms`) for cool sustained play while fast-charging; set empty (`UA_FRAME_LOCK=`) for full 60 FPS.
- `UA_IDLE_FPS=20:60` — Drops to 20 FPS after 60 s without controller input (idle menus, pause, long dialogues, keeping hands-off in-engine cutscenes at full 45 FPS) and restores full FPS on the very next button press.
- `UA_AFFINITY` — On 8-core RK3576 (`4×A53` + `4×A72`), pins `UnityMain`, `UnityGfxDeviceW`, `Job.Worker*`, `mali*`, and `ua_present` to the big A72 cluster (`4-7`).
- `UA_MONO64_ASSEMBLIES=scripting` — Loads only `ScriptingAssemblies.json` at startup (202 instead of 224 assemblies).
- `UA_PAD_NAME="Xbox Wireless Controller"` — Selects native Xbox ABXY prompts and Android `InControl` mapping.
- `UA_FPS=0` — Set to `1` or `5` to log FPS and frame-time telemetry in `ninesols/log.txt`.
- `UA_PRESENT_THREAD=1`, `UA_GL_ARENA_MB=16`, `UA_GL_MEMO=0` — Dedicated Wayland present thread, 16 MB GLES3 dynamic vertex arena (0 arena overflows), and disabled draw-state memoization.

---

## License & Credits

- Port scripts, `NineSolsPatcher`, `fix_ppv2_yflip.py`, and `wwise-v145.patch` are licensed under the **MIT License** (see [LICENSE](LICENSE)).
- Built on [`wild1walker/portmaster-unity`](https://github.com/wild1walker/portmaster-unity); Wwise v145 format details cross-checked against [`bnnm/wwiser`](https://github.com/bnnm/wwiser) and PTADPCM (`0x8311`) table from [`vgmstream`](https://github.com/vgmstream/vgmstream).
- **Nine Sols** is © Red Candle Games. All game assets remain the property of their respective owners.
