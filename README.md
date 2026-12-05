# TerrariaHighFPS

A standalone patcher for vanilla **Terraria 1.4.5** (tested against 1.4.5.8) that adds high-FPS interpolation — identical in effect to the [HighFPSSupport](https://steamcommunity.com/sharedfiles/filedetails/?id=3119712528) tModLoader mod, but without tModLoader, so **Steam achievements stay enabled**.

## Compatible Platforms

| Platform | Supported |
|---|---|
| 🪟 Windows | ✅ |
| 🍎 macOS | ✅(Partially) |
| 🐧 Linux | ✅ |

## How it works

The patcher uses Mono.Cecil to inject IL code directly into `Terraria.exe`. It hooks into the game's draw loop to interpolate entity positions between 60 Hz logic ticks, making movement appear smooth at any framerate. The game's own `UpdateTimeAccumulator` is used as the interpolation factor, so it works with whatever FPS your machine can push.

Interpolated: players (including weapon swing), NPCs, projectiles, dropped items, gore and dust — position for all of them, plus rotation for NPCs, projectiles, gore and dust.

### Motion smoothing

By default the patch samples each entity's real position once per logic tick and draws between the last two samples.

The alternative — used when the option is off — reconstructs the previous position as `position - velocity`. That is exact while an entity is in free motion, but wrong whenever a tick does anything else to it: a collision zeroing velocity, a floor clamping the position, a hook or slope repositioning it. In those cases the reconstructed point isn't where the entity actually was, and it visibly snaps.

Both modes draw across the same span — between the previous tick and the current one — so **motion smoothing does not add input latency**. It only makes the path accurate.

Teleports are never interpolated: a step larger than 300px, or a gap of more than one tick between frames, snaps straight to the new position.

Stepping onto blocks, stairs and slopes is handled specially. Terraria snaps `position.Y` up instantly on a step and sets `gfxOffY` to cancel it visually, decaying that over the following ticks — so it is `position.Y + gfxOffY` the game keeps smooth, not `position.Y` alone. Both are interpolated together; interpolating only the position draws the entity a full block below the step and lifts it back, which reads as a bounce on every stair.

### Lighting cadence

Terraria's lighting engine is a four-stage pipeline (minimap export, scene metrics, tile scan, blur), and the game runs one stage per *drawn frame*. The stage it lands on also decides which cached world layer — walls and tiles, water, or background — gets redrawn on the next frame. Vanilla at 60 FPS therefore relights and redraws the world 15 times a second. Unpatched at 180 FPS it does it 45 times a second, and uncapped it does it hundreds of times, all on the main thread, while the world itself only changes 60 times a second.

The patch hands lighting stages out at a fixed rate instead (default 15 full relights per second, the same as vanilla at 60 FPS), at most one per frame. Above 60 FPS it also keeps them off the frame that ran the logic tick, so the tick, the lighting stage, and the layer redraw land on different frames instead of piling onto one. At 180 FPS that is a third of the lighting and world-redraw work. Below 60 FPS, nothing changes. Only the default Color lighting mode is affected.

> **Frame Skip must be set to OFF** in Terraria's video settings for this to do anything.

## Requirements

- Terraria 1.4.5 (Steam) — tested on 1.4.5.8
- Python 3 with `tkinter` (usually bundled)
- **Windows:** nothing extra
- **macOS:** `mono` runtime (`brew install mono` or equivalent)
- **Linux:** `mono` runtime (`sudo apt install mono-runtime` or equivalent)

## Setup

1. Clone or download this repository.
2. Run the launcher:

   ```
   python Launcher.py
   ```

3. If your Terraria folder isn't found automatically, you'll be prompted to locate it.
4. Click **Update/Create Patch** to generate the patched executable.
5. Click **Launch High FPS (True Smooth)** to play.

The launcher backs up your original `Terraria.exe` as `Terraria.exe.vanilla` before doing anything, so you can always restore it.

## Buttons

| Button | What it does |
|---|---|
| Launch High FPS (True Smooth) | Applies the patch and launches Terraria |
| Launch Vanilla (60 FPS) | Restores the original exe and launches |
| Update/Create Patch | Re-runs the patcher (use after a game update) |
| Change Game Directory | Manually select your Terraria folder |

| Option | What it does |
|---|---|
| Max FPS | Software frame cap (0 = unlimited, default 500) |
| Motion smoothing | Interpolate between real logic ticks. Off falls back to velocity reconstruction. Default on. |
| Lighting refresh | Full relights per second: 15 (vanilla, fastest, default), 30, 60, or every frame (old behaviour). Raise it if moving light looks steppy. |
| Bigger GC nursery | Linux/macOS only. Launches with `MONO_GC_PARAMS=nursery-size=16m`. Mono's default 4 MB nursery promotes per-frame garbage into the old generation, which forces full collections over Terraria's huge tile heap (millions of objects). Those collections are hitches. A bigger nursery collects less often, but each pause grows with it. On an 11.5M-object heap: 4 MB → 0.55 ms, 16 MB → 0.85 ms, 64 MB → 2.0 ms. 16 MB means 4× fewer collections with every pause under a millisecond. Ignored if you set `MONO_GC_PARAMS` yourself. Default on. |
| Graphics backend | Linux only. **Vulkan** (default) or **OpenGL + threaded driver** (`FNA3D_FORCE_DRIVER=OpenGL`, `mesa_glthread=true`). The threaded driver moves the graphics driver's CPU work off Terraria's main thread. Whether that beats Vulkan depends on your GPU, so compare the two with F7. Never applied to GPU Batch launches. |

## Diagnosing lag

Terraria 1.4.5 has a built-in profiler:

| Key | Shows |
|---|---|
| F7 | Frame-time graph, with garbage-collection markers |
| F7 again | Per-system timing table (lighting passes, tile rendering, NPCs, projectiles, GC pauses, …) |
| Alt+F7 | Records 600 frames of per-system timings to `TerrariaDrawLog.7z` in your save folder (`~/.local/share/Terraria` on Linux). It is gzip despite the name. |
| F10 | FPS counter |

With the lighting cadence on, F7's table files frames that ran no lighting stage under "Total Draw, Render Now". That's just a label; nothing is being force-rendered.

The "Flush …" rows time how long it takes to hand batched sprites to the graphics driver. If they are a big share of the frame, try the OpenGL + threaded driver backend.

Note that Terraria forces vsync on, so the frame rate tops out at your monitor's refresh rate. **Max FPS** only matters when it is set below that.

## Config

The launcher saves your Terraria installation path to `config.json` in the same folder as the launcher:

```json
{
  "game_dir": "/path/to/your/Terraria",
  "max_fps": 500,
  "motion_smoothing": true,
  "lighting_hz": 15,
  "gc_nursery": true,
  "graphics_backend": "vulkan"
}
```

The launcher passes these to the game as the environment variables `TERRARIA_MAX_FPS`, `TERRARIA_MOTION_SMOOTHING` (`0` disables smoothing, anything else enables it), `TERRARIA_LIGHTING_HZ` (`0` = every frame), `MONO_GC_PARAMS`, and, for the OpenGL backend, `FNA3D_FORCE_DRIVER` and `mesa_glthread`.

You can edit this manually if needed. The launcher looks for `Terraria.exe` inside the specified directory to validate it.

Default paths it tries automatically:

- **Windows:** `C:\Program Files (x86)\Steam\steamapps\common\Terraria`
- **macOS:** `~/Library/Application Support/Steam/steamapps/common/Terraria/Terraria.app/Contents/Resources`
- **Linux:** `/data/SteamLibrary/steamapps/common/Terraria`

## Steam Integration

You can wire the launcher into Steam so that clicking **Play** in your library automatically applies the patch and launches through Steam (keeping the overlay, playtime tracking, etc.).

> **NOTICE:** This is currently broken for macOS

1. In Steam, right-click **Terraria → Properties → General → Launch Options** and set:

   ```
   python /path/to/Launcher.py %command%
   ```

   On Windows:

   ```
   python "C:\path\to\Launcher.py" %command%
   ```

2. Click **Play** in Steam. Steam passes its launch command to the launcher via `%command%`, the launcher patches the exe if needed, and then hands the command back to Steam to actually start the game.

In this mode the launcher window closes itself immediately after launching, and the Steam overlay works normally.

## After a Terraria update

Handled automatically. Steam overwrites `Terraria.exe` on every game update, so before patching or launching the launcher checks whether `Terraria.exe` matches the vanilla backup or any patch output it wrote. If it matches none of them, and it isn't a patched build either, Steam must have replaced it: the backup is retaken from the new build and the stale patch outputs are dropped so they get rebuilt.

"Patched build" is detected from the file itself. Every exe the patcher writes references the `HighFPSLogic` (or `GpuBatchLogic`) assembly, and vanilla never does. Checksums alone weren't enough: any change to the patcher or the logic DLL changes the output, so after re-patching with new code, the exe installed from the *previous* build matched nothing. It was then taken for a Steam update and copied over the vanilla backup, and the next patch was built on top of it, so every hook ran twice. A patched exe is now never copied into the backup, and the patcher refuses an already-patched input outright.

If your `Terraria.exe.vanilla` was corrupted this way, the launcher will tell you when you patch. Verify the game files in Steam once and patch again; the backup is retaken automatically.

Click **Update/Create Patch** after an update and you will get a patch built against the new version.

> Earlier versions took the vanilla backup exactly once and always patched from it. After a game update that meant rebuilding the patch from the *old* exe and copying it back over Steam's new one — silently pinning the install to whatever version was first backed up. If you were running one of those builds, verify your game files in Steam once (Properties → Installed Files → Verify integrity) to get the current `Terraria.exe` back.

## Building from source

```bash
# Compile the logic DLL (needs FNA.dll and Terraria.exe in path)
mcs -r:FNA.dll -r:Terraria.exe HighFPSLogic.cs -out:HighFPSLogic.dll -target:library

# Compile the patcher
mcs -r:Mono.Cecil.dll -r:/usr/lib/mono/4.8-api/Facades/netstandard.dll Patcher.cs -out:Patcher.exe

# Run the patcher manually
mono Patcher.exe Terraria.exe Terraria.exe.highfps HighFPSLogic.dll
```
