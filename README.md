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

Console (in-game `~` console): `cuprof help | hud | top [n] [filter] | engine | census | net | msgs [n] | logs | targets | dump [s] | rec start|stop | reset | open`

Scripts / other mods: `CuProf.Api.Execute("top 20")`, `Api.Dump(30)`, `Api.StartRecording()`, `Api.Mark("boss fight")`.

## What is measured
| Area | How |
|---|---|
| Frame | Own frame-to-frame timing at the end of `PostLateUpdate`, FrameTimingManager CPU/GPU (if enabled in the player), Mono heap, GC count, draw calls/batches/SetPass (ProfilerRecorder) |
| Engine stages | Markers inserted into the PlayerLoop: Update/LateUpdate/FixedUpdate scripts, coroutines, Physics2D, animation, rendering, UI, audio, present, **vsync/present wait** — works in release players |
| Game hot paths | `Body.Update`, `ChunkScript.Update`, fluids, moodles, `PlayerCamera` + 37 `Handle*`, `WorldGeneration` + 8 sub-methods; entity count (sum of `ChunkScript.containedEntities`), visible chunks |
| Enemy census | `CensusTypes` (Spider, CrystalEnemy, LaserDrone, Guard, turrets, Elder Thornback, Drone, Trader): Update calls/frame = active count, OnWillRenderObject calls = render callbacks, time per type, plus a FindObjectsOfType scan every 5 s |
| Other mods | Every plugin's MonoBehaviour `Update/LateUpdate/FixedUpdate`, per plugin (or per type) |
| Logging | Time and lines per log source (console logging can cost several ms per line) |
| Together | Session state, role, transport, players, ping, LiteNetLib/Steam transport totals; **per message type** count / bytes / handler time for received, sent and host-loopback traffic; entity-sync (`LiteEntitySystem`) timing |
| Extra targets | `ExtraTargets = "Namespace.Type:Method;..."` — time any method without recompiling |

Timing uses one prefix + finalizer per method (closed-generic slot per section, no per-call lookup, no allocation):
**≈0.1 µs per timed call**; total self-cost measured in a 2-player session ≈0.25 ms/frame (HUD 0.14 ms, frame commit 0.03 ms).
Self-cost is visible as `CuProf/*` sections.

## Output
Each export is a folder in `BepInEx/CuProf/<date-time>_<sp|host|client>_<dump|rec|spike>/`:

| File | Content |
|---|---|
| `manifest.json` | versions, system info, config, section names, message names, column schemas, trigger |
| `frames.bin(.gz)` | one variable-length binary record per frame: fixed columns + sparse `(section, ms, calls)` |
| `net.bin(.gz)` | one record per second: session/transport state + per-message `(id, direction, count, bytes, handler ms)` |
| `events.jsonl` | spikes, scene loads, net state changes, census scans, recording start/stop, custom marks |

Typical size: ~4 KB/s compressed in the menu, ~14 KB/s in a multiplayer world.

**Triggers:** manual recording (unlimited length, streamed by a background thread), dump of the rolling buffer
(`BufferSeconds`, default 120 s), and automatic spike snapshots (frame > 200 ms → 20 s before + 5 s after, cooldown 60 s,
max 10 per run, ignored for 10 s after scene loads).

### Reading the data
```
uv run tools/cuprof.py <session>               # summary: fps, 1% low, top sections, top messages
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
