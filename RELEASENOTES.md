# 1.2.0.0-zscript.2

Built on Helion `1.2.0.0` (upstream through `#1900`), adding native Windows HDR (FP16 scRGB) presentation, slaughter-map PlaytestBot/DECORATE performance optimizations, Solo-Net cooperative single-player mod compatibility, and full ZScript/3D voxel/Doom EXP support.

## Highlights Since `1.2.0.0-zscript.1`

### Native Windows HDR & DXGI 1.6 Flip-Model Presentation
- Add DXGI 1.6 DirectComposition flip-model presentation (`WinDxgiHdrPresenter` / `WinHdrDisplay`) with native FP16 scRGB HDR output, eliminating Windows desktop contrast/gamma flashes on fullscreen, Alt+Tab, and Alt+Enter transitions.
- Upgrade OpenGL framebuffers, OIT/plane-clip buffers, transitions, and world/HUD shaders for extended linear HDR color headroom with configurable paper white, peak brightness, highlight boost, and `hdrinfo` console diagnostics.
- Fix frozen frames on Alt+Tab and Alt+Enter fullscreen toggles under DXGI presentation.

### Slaughter-Map Performance & PlaytestBot Optimizations
- Eliminate per-tic DECORATE/ACS `FrameArgs` hot-path allocations (~94% reduction in Doom EXP per-tic GC allocations).
- Replace per-tic projectile blockmap scans with an O(1) incremental active projectile cache, cache navigation pathfinding with sector-move version invalidation, and offload PlaytestBot telemetry writes asynchronously (`PlaytestBot()` average 5.48 ms → 0.44 ms with 0 logic spikes > 16 ms on Okuplok + Doom EXP).

### Solo-Net Cooperative Single-Player Mod Support
- Suppress looping `LOADACS` `DEATH` screen fade/overlay scripts (such as Doom EXP's "You are dead" screen) in Solo-Net cooperative mode while preserving them in normal single player.
- Retain mod progression inventory (XP, Rank, Power Nodes, Extra Lives, upgrades), script overrides, slotted weapons, ammo floors, player TID, and ZScript `ScriptInventory` across Solo-Net death and respawn while preserving vanilla Coop key-drop and pistol-start behavior.
- Rebind running ACS `ENTER` HUD and gameplay scripts to respawned player entities (persisted across save/load) and enable single-player-gated `LOADACS` progression libraries in Solo-Net.

### Cross-Platform CI & Packaging
- Gracefully handle missing native `zmusic` libraries during audio format fallback decoding so Linux `.NET Tests` CI passes without optional native audio packages.
- Update `Make Tagged Release` workflow to use `macos-latest` with `fail-fast: false` for multi-platform release builds (`win-x64`, `linux-x64`, `osx-arm64`).

## Included from `1.2.0.0-zscript.1`
- ZScript compiler, register-based bytecode VM, native engine bindings, ZScript HUD drawer, and v3 savegame serializer.
- KVX 3D voxel loader, greedy mesher, and OpenGL world & HUD weapon voxel renderer.
- Extended ZDoom DECORATE/ACS/`CVARINFO`/`MENUDEF`/`SBARINFO`/`SBARDEF`/`SNDINFO`/`VOXELDEF`/`FON2` compatibility (verified with Doom EXP v2.5.1a).
- Built-in 35 Hz autonomous `PlaytestBot` (`-bot` / `playtestbot`) verified across Doom II + Doom EXP MAP01–MAP29.
