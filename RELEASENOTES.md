# 1.2.0.0-zscript.1

Built on Helion `1.2.0.0` (upstream through `#1900`), adding ZScript, 3D KVX voxel rendering, extended ZDoom DECORATE/ACS/HUD/audio/savegame compatibility, and a built-in 35 Hz `PlaytestBot`.

## ZScript, DECORATE & ACS
- Add ZScript compiler, register-based bytecode VM, native engine bindings, ZScript HUD drawer, and v3 savegame serializer.
- Expand DECORATE parser, expression evaluator, ZDoom flags, and `A_*` action functions (including `A_Chase` custom melee/missile/flag arguments, safe re-entrant state action invokers, and state recursion protection).
- Add extended ZDoom ACS runtime, HUD state renderer, and GDCC rewriter.
- Add thread-safe PK3 loading, `FON2`/`FON1` bitmap font support, and ZDoom definition parsers (`CVARINFO`, `MENUDEF`, `SBARINFO`, `SBARDEF`, `SNDINFO`, `VOXELDEF`).

## Voxels, Rendering & HUD
- Add KVX 3D voxel loader, greedy mesher, and OpenGL world & HUD weapon voxel renderer.
- Upgrade OpenGL renderer with dynamic lights, `Shape2D` triangles, particles, entity shade-color/script-sprite visibility, brightmap archive lookup fixes, and thread-safe texture disposal.
- Add ZDoom `MENUDEF`/`SBARINFO`/`SBARDEF` HUD layers, isolated ACS HUD layouts, aspect-aware HUD scaling, custom crosshairs, console aliases, and high-refresh frame pacing.

## Gameplay, Audio & Savegames
- Integrate ZDoom gameplay physics, missiles, inventory, non-player inventory, powerups, particles, and monster count semantics (verified with Doom EXP v2.5.1a).
- Harden OpenAL/ZMusic audio decoding, fix looping/channel playback (`CHAN_AUTO`/`CHAN_OVERLAP`), gain scaling, and silent sound suppression.
- Serialize saves through a thread-safe FIFO queue and persist server CVars, crash state, and script player properties.

## Built-in PlaytestBot
- Add built-in 35 Hz autonomous `PlaytestBot` with CLI (`-bot`) and console (`playtestbot`) integration, preserving session upgrades across toggle/restart.
- Includes real-time combat, hazard avoidance, lift/switch/door/chasm/balcony navigation, key hunting, and exit routing (verified across Doom II + Doom EXP MAP01–MAP27).

## Base Helion 1.2.0.0 Highlights
- Pack textures into 2D arrays for faster rendering, especially on older iGPUs, plus shader optimizations for sector color and fog.
- Add chase/death camera (`freecam`), tabbed options menu, updated save/load menu styling, profiler view (`profiler.*`), and HUD font options.
- Significant line-of-sight and blockmap traversal improvements, live video/colormap toggles without restart, and upstream Doom/Boom/UMAPINFO bug fixes.
