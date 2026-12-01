# CuProf — Casualties Unknown profiler

In-game performance profiler for **Casualties Unknown 1.0.2** (Unity 2022.3, BepInEx 5) with native support for the
**Casualties Together** multiplayer mod (CasualtiesMP 5.5.x). Everything is written to local files; nothing is uploaded.

## Install
Copy `CuProf.dll` to `BepInEx/plugins/CuProf/`. Casualties Together is optional — without it the network panel is simply disabled.

| Key (configurable) | Action |
|---|---|
| **F3** | Toggle HUD (shown by default) |
| **F4** | Export the last `DumpSeconds` (default 60 s) |
| **F5** | Start / stop a streaming recording |

Console (in-game `~` console): `cuprof help | hud | top [n] [filter] | engine | loop | census | net | msgs [n] | logs | targets [all] | time <Type:Method>[;...] | dump [s] | rec start|stop | reset | open`

Scripts / other mods: `CuProf.Api.Execute("top 20")`, `Api.Time("UnityEngine.Graphics:Blit")`, `Api.Dump(30)`, `Api.StartRecording()`, `Api.Mark("boss fight")`.

## What is measured
| Area | How |
|---|---|
| Frame | Own frame-to-frame timing at the end of `PostLateUpdate`, FrameTimingManager CPU/GPU (if enabled in the player), Mono heap, GC count, draw calls/batches/SetPass (ProfilerRecorder) |
| Engine stages | Markers inserted into the PlayerLoop: Update/LateUpdate/FixedUpdate scripts, coroutines, Physics2D, animation, rendering, UI, audio, present, **vsync/present wait** — works in release players. A stage includes native work and GC Unity performs inside it (e.g. `TilemapCollider2D` rebuilds land in `Engine/LateUpdate.Scripts`). `EngineStagesDetail = true` additionally times every PlayerLoop subsystem as `Loop/<Phase>.<System>` (`cuprof loop`) |
| Game hot paths | `Body.Update`, `ChunkScript.Update`, fluids, moodles, `PlayerCamera` + 37 `Handle*`, `WorldGeneration` + 8 sub-methods; entity count (sum of `ChunkScript.containedEntities`), visible chunks |
| Enemy census | `CensusTypes` (Spider, CrystalEnemy, LaserDrone, Guard, turrets, Elder Thornback, Drone, Trader): Update calls/frame = active count, OnWillRenderObject calls = render callbacks, time per type, plus a FindObjectsOfType scan every 5 s |
| Other mods | Every plugin's MonoBehaviour `Update/LateUpdate/FixedUpdate`, per plugin (or per type) |
| Logging | Time and lines per log source (console logging can cost several ms per line) |
| Together | Session state, role, transport, players, ping, LiteNetLib/Steam transport totals; **per message type** count / bytes / handler time for received, sent and host-loopback traffic; entity-sync (`LiteEntitySystem`) timing |
| Extra targets | `ExtraTargets = "Namespace.Type:Method;..."` at startup, or `cuprof time Type:Method` at runtime — time any method without recompiling (see below) |

Timing uses one prefix + finalizer per method (closed-generic slot per section, no per-call lookup, no allocation):
**≈0.1 µs per timed call**; total self-cost measured in a 2-player session ≈0.25 ms/frame (HUD 0.14 ms, frame commit 0.03 ms).
Self-cost is visible as `CuProf/*` sections. A section counts and times only its outermost call (recursion and
overloads that call each other are not double counted).

### Extra targets
- `Namespace.Type:Method` times **all overloads** of the method into one section `Extra/Type.Method`.
- Iterator and async methods (coroutines) also get their state machine's `MoveNext` timed, so the section shows the
  work done per step, not just the creation of the enumerator.
- `extern`/native methods have no body to patch; time their managed wrapper (most public Unity APIs such as
  `Graphics.Blit`, `Texture2D.ReadPixels` are wrappers) or a caller. `cuprof targets` lists what was timed and why
  something was skipped.
- Runtime patching (`cuprof time`) works for most methods, but Mono may already have inlined very small methods into
  callers compiled earlier; for tiny wrappers use `ExtraTargets` in the config and restart.

### Spike diagnostics

Enable these startup options under `[Probes]`, then export with F4, F5, or auto-dump:

| Option | What `--worst N` reports |
|---|---|
| `FrameBreakdown = true` | Wall time across Unity subsystems and the gaps between their markers, including the longest gap. Works without `EngineStagesDetail`. |
| `MainThreadCpuTimes = true` | Windows main-thread CPU time for the frame and, with a valid breakdown, before the first phase. Low CPU time does not distinguish waiting, being ready to run, or a GPU stall. |
| `ModCallbackTargets = CasualtiesMP\|Together.Plugin` | Total wall time, call count, and longest single call for each selected callback. Separate multiple targets with `;`. Requires `ModProfiler`; callback time overlaps `Mod/*` and `Loop/*`. |
| `EtwSpikeMarkers = true` | Optional Windows x64 ETW marker identity and frame endpoint offsets. Requires `CuProf.Etw.dll` next to `CuProf.dll`. |

These probes are off by default. A gap describes time between observed markers, not necessarily time outside Unity.
Use `--worst N --json` for structured diagnostics.

For scheduler evidence, build the optional helper from an x64 Native Tools Command Prompt:

```bat
cl /nologo /O2 /MT /LD /D_WIN32_WINNT=0x0A00 /Fo"%TEMP%\cuprof-etw.obj" /Fe"%TEMP%\CuProf.Etw.dll" tools\windows\cuprof-etw.cpp advapi32.lib /link /IMPLIB:"%TEMP%\CuProf.Etw.lib"
```

After placing the helper alongside `CuProf.dll`, enable `EtwSpikeMarkers` and restart the game.
From an administrator prompt in the repo, check `wpr -status` and leave any existing recording alone.
Run `wpr -start CPU -start "%CD%\tools\windows\CuProf.wprp!CuProf" -filemode`, reproduce the spike and export,
then run `wpr -stop "%TEMP%\cuprof-spikes.etl"`. In WPA **Generic Events**, match `CuProf/FrameSpike` by
PID, TID, frame number, and `frameEndTick`. Subtract the midpoint of each reported offset range from the
event time to locate the frame in **CPU Usage (Precise)**; the range bounds are the alignment uncertainty.
CuProf records a send attempt, not proof that the event reached the trace.

## Output
Each export is a folder in `BepInEx/CuProf/<date-time>_<sp|host|client>_<dump|rec|spike>/`:

| File | Content |
|---|---|
| `manifest.json` | versions, system info, config, section names, message names, column schemas, trigger |
| `frames.bin(.gz)` | one variable-length binary record per frame: fixed columns + sparse `(u16 section, f32 ms, u32 calls)` (format v1 used u16 calls) |
| `net.bin(.gz)` | one record per second: session/transport state + per-message `(id, direction, count, bytes, handler ms)` |
| `events.jsonl` | spikes, scene loads, net state changes, census scans, recording start/stop, custom marks |

Typical size: ~4 KB/s compressed in the menu, ~14 KB/s in a multiplayer world.

**Triggers:** manual recording (unlimited length, streamed by a background thread), dump of the rolling buffer
(`BufferSeconds`, default 120 s), and automatic spike snapshots (frame ≥ 200 ms → 20 s before the spike frame started + 5 s after,
cooldown 60 s, max 10 per run, ignored for 10 s after scene loads). Every threshold-crossing frame is flagged and
logged, even when auto-dump is disabled or a snapshot is pending. Auto-dumps identify the triggering frame separately.
The census scan counts one type per frame to avoid a hitch.

### Reading the data
```
uv run tools/cuprof.py <session>               # summary: fps, 1% low, top sections, top messages
uv run tools/cuprof.py <session> --worst 3     # slowest frames with sections and available spike diagnostics
uv run tools/cuprof.py <session> --csv         # frames.csv, sections.csv, net.csv, net_msgs.csv, section_summary.csv
uv run --with pandas --with pyarrow tools/cuprof.py <session> --parquet
```
`tools/cuprof.py` uses only the standard library; `load_dataframes()` returns pandas DataFrames when pandas is installed.
It tolerates sessions cut off by a crash (`truncated=True`).

## Building
```
dotnet build -c Release                                   # GameDir defaults to the Steam install
dotnet build -c Release "-p:GameDir=X:\path\to\Casualties Unknown"
```
References the game's `Assembly-CSharp`, BepInEx, and (compile-time only) Together's `CasualtiesMP`, `LiteNetLib`, `LiteEntitySystem`.
Together types are only touched inside `src/Probes/Together/` after the plugin is detected.

## Layout
```
src/Plugin.cs              entry, Runner (hotkeys, per-frame ticks)
src/Core/                  Sections + TimingPatcher (slot patches), FrameRecorder, RecordRing, EngineStages (PlayerLoop)
src/Probes/                GameHotspots, EntityCensus, ExtraTargets, ModProfiler, LogProbe, NetHook (shared net state)
src/Probes/Together/       TogetherProbe (only loaded when Together is installed)
src/Export/                Exporter (writer thread, dump/rec/spike), Manifest
src/UI/                    HUD (IMGUI), console commands
tools/cuprof.py            reader / CSV export
```

## Known limitations
- `GC Allocated In Frame` is not exposed by the release player; Unity's Boehm GC is not generational, so one GC count is shown.
- Section times are inclusive; nested sections (e.g. `Game/PlayerCamera.Update` and `Cam/*`, `Mod/Together` and `Extra/*`) overlap.
- Census "render" counts OnWillRenderObject callbacks (per camera), not unique visible objects.
- Message bytes are payload sizes; transport totals additionally include LiteNetLib/Steam headers, acks and merging.
- The Steam transport path is implemented but has only been tested with LiteNetLib locally.
