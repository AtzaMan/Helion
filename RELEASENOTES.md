# 1.2.0.0-zscript.4

Built on Helion `1.2.0.0` (upstream through `#1900`), adding major slaughtermap frame-pacing and 3D voxel rendering optimizations (up to 30× FPS improvement on heavy voxel maps), 4- and 5-digit status bar auto-fit, VoxelDoom/Cosmogenesis/Doom EXP compatibility fixes, and upgraded sprite/voxel VFX rendering (`Stencil`/`Shaded`/`Subtract`/direct additive pass, flat/wall/XY-billboard sprites, and screen-blend color parsing).

## Highlights Since `1.2.0.0-zscript.3`

### Slaughtermap Frame-Pacing, Sleeping/Scheduled Ticks & Zero-Leak ACS `PrintBuf`
- Add an active/sleeping entity tick list, L1 timing wheel, `IdleLookSleep`, stationary physics skip, dead-floater `MoveZ` early-out, fast `FrameState` action dispatch, and conditional monster-closet support — cutting late-run active ticked entities by ~98.6% (`54,817 → 753`) and `TickEntities()` by ~9.8×.
- Cache blocking 1-sided/closed-2-sided lines and across-tick stationary `CheckLineOfSight` results (automatically invalidated by `SectorMoveVersion + SectorPlane.GlobalZVersion`) along with look-angle and pickup-player fast paths.
- Replace the dense `EntityLookup` array with a sparse `Dictionary<int, Entity>` to avoid large LOH allocations on high `EntityId`s, negative-cache missing fonts in `ArchiveCollection`, and index active/waiting sound sources in O(1).
- Rewrite non-`StrParam` looping ACS `Print`/`HudMessage`/`Log` blocks in-place to reusable C# `StringBuilder` opcodes and add `AcsStateCompactor` to strip leaked native `PrintBuf` blobs from existing saves (compacting bloated 99 MB `AcsState` saves down to ~70 KB with zero ongoing growth).

### 3D Voxel Meshing, LOD1 & Static-Mode 2D BSP Visibility Optimization
- Upgrade `VoxelMeshBuilder` with pooled 3D occupancy-grid neighbor hidden-face culling, 6-direction 2D greedy quad merging, and automatic half-resolution LOD1 mesh generation (`5.2×` smaller unique voxel geometry).
- Add static-mode 2D BSP wall-occlusion culling (`BuildStaticVisibility`) reusing `ViewClipper` to cull occluded entities behind solid walls and closed doors before voxel/sprite submission.
- Add distance LOD1 switching (`> 900u`), far sprite fallback (`> 2,400u`), live 3D frustum culling, static non-tick batch caching, and per-batch generation upload caching in `VoxelRenderer` and `GLVoxelMesh` (`33 FPS → 1,019 FPS` on Cosmogenesis MAP01 with VoxelDoom + DoomXP Voxels).

### Sprite & Voxel VFX Rendering (`Stencil`, `Shaded`, `Subtract`, Direct Blend & Flat/Wall Sprites)
- Add `Stencil`, `AddStencil`, `Shaded`, `AddShaded`, and `Subtract` render styles across DECORATE, ACS, ZScript, `FrameArgs`, and OpenGL renderers while preserving pure black (`0x000000`) stencil colors.
- Render `Add`, `ColorAdd`, and `Subtract` (`FuncReverseSubtract`) sprites and voxels directly onto the main framebuffer after OIT compositing (`EntityDirectBlendProgram` / `VoxelDirectBlendProgram`), fading sector fog toward black to eliminate OIT darkening and fog-box artifacts on additive explosions and voxel shields/frost domes.
- Implement pre-lighting `Stencil` and `Shaded` (luminance-to-alpha) fragment modes, skip flat additive spotlight sheen on `Stencil`/`Shaded` sprites so black floor decals stay black and light-grey smoke does not wash out to white under the flashlight, and preserve smooth PNG alpha via `Image.HasPartialAlpha`.
- Support `FLATSPRITE`, `WALLSPRITE`, `ROLLSPRITE`, `ROLLCENTER`, `FORCEXYBILLBOARD`, `FORCEYBILLBOARD`, `INTERPOLATEANGLES`, and `XFLIP`/`YFLIP` per-instance sprite orientation with double-sided flat/wall rendering and floor/ceiling anti-z-fighting lift.
- Remove the `0.01f` clamp in `A_FadeOut`/`A_FadeIn` and fix `A_SetBlend` space-separated hex color parsing (e.g., `"FF 00 00"`) via `ZScriptColor.Parse`.

### VoxelDoom, Cosmogenesis, Doom EXP & HUD Compatibility
- Auto-fit 4- and 5-digit health, armor, and ammo counters across all SBARDEF and SBARINFO HUD layouts without high-digit truncation or slot overlap.
- Parse `ANIMDEFS CANVASTEXTURE`, isolate PK3 `materials/`/`models/`/`shaders/` into `ResourceNamespace.Materials` (fixing heightmaps shadowing Cosmogenesis flats/walls), bind `NullHeightmapTexture` on non-parallax geometry, honor `GLDEFS` parallax toggle canvases, and add missing ZScript VoxelDoom API bindings (`TexMan.GetCanvas`, `Canvas.Clear`, `Wads` lump queries, `F3DFloor`, `SphericalCoords`, `NextLowestFloorAt`/`NextHighestCeilingAt`, `Screen.GetClipRect`, `OptionMenu`/`OptionFont`/`Ticker`, `StaticEventHandler.PlayerSpawned`, `STYLE_None`, raised `WorldLoaded` instruction limit).
- Fix `PlayerSprite` weapon `A_JumpIf` label resolution (fixing `PerkSuperShotgun` `AltFire` upgrades), resolve `RandomSpawner`-replaced pickups via `ResolveInventoryDefinition`, exempt mod DECORATE pickups from vanilla DeHackEd sprite hijacking (fixing floor rocket ammo pickups), persist `ScriptCheatsMask`, prevent player/pickup weapon switches under `CF_INSTANTWEAPSWITCH` from aborting active uninterruptible animations, and nudge `PlaytestBot` off zero-distance stacked pickups at map start.

## Included from Earlier `1.2.0.0-zscript` Releases
- Native Windows HDR (FP16 scRGB) and DXGI 1.6 DirectComposition flip-model presentation.
- Solo-Net cooperative single-player mod progression, HUD, respawn continuity, upgraded max health (`UpgradeStamina`), and shotgun grapple hook/TID/high-FPS input fixes.
- ZScript compiler, register-based bytecode VM, native engine bindings, ZScript HUD drawer, KVX 3D voxels, extended ZDoom DECORATE/ACS/`MENUDEF`/`SBARINFO`/`SBARDEF`/`CVARINFO`/`SNDINFO`/`VOXELDEF`/`FON2` compatibility, and built-in 35 Hz autonomous `PlaytestBot`.
