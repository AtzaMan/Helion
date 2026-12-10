# 1.2.0.0-zscript.5

Built on Helion `1.2.0.0` (upstream through `#1900`), adding a complete powerup HUD overlay & shader colormap overhaul, late-run slaughtermap simulation & ZScript VM optimizations (2.0× faster steady-state ticks and 7.6× lower GC churn on a 161,602-entity Cosmogenesis MAP05 savegame), PSprite double-firing-speed timing parity, HUD texture cache fixes, weapon-removal auto-switch fixes, and `PlaytestBot` overcap/Pay-2-Win store improvements.

## Highlights Since `1.2.0.0-zscript.4`

### Late-Run Slaughtermap Simulation & ZScript VM Optimizations
- **ZScript VM & `TickEntityInventory` Acceleration**: Added `IsNoOp` short-circuiting for empty native hooks (`Thinker.Tick`, `Inventory.DoEffect`), pre-resolved `CachedDoEffectMethod`/`CachedTickMethod`, `ZScriptNativeFieldFastKind` direct dispatch (`Inventory.Owner`, `EntityFlags` bitmasks, `Actor.angle`/`health`, cached `CVarInfo` primitives), local register-pool references, local instruction counting, direct native `CallStatic` dispatch, and cached `IsType` checks — speeding up `TickEntityInventory` by **2.2–3.1×** across 3,170 active scripted items.
- **Zero-Allocation Transient Event Wrappers**: Pre-filtered `WorldThingSpawned`/`WorldThingDestroyed` handler lists and added an escape-tracked reusable plain-`Actor` wrapper for pure DECORATE/native entities (automatically promoted permanently if retained by script fields, containers, native calls, or `ScriptInventory`) — cutting per-tick GC allocations by **7.6×** (`65.2 KB/tick → 8.62 KB/tick`, zero GCs over 140 ticks).
- **Ceiling `MoveSectorZ` Fast Path**: Kept stationary grounded floor entities well below non-3D moving ceilings asleep with exact `LowestCeilingZ` tracking (still entering full crushing/gibbing parity once reached) and limited `NoBlockmap` sector-move waking to missiles — speeding up perpetual ceiling crushers by **8.5×** (`2.16 ms → 0.26 ms/tick`).
- **Stationary `+NOGRAVITY` Physics, Looping Sounds, Monster Closets & Static Self-Loop Sleep**: Enabled `CanSkipStationaryPhysics()` for stationary floating `+NOGRAVITY` actors, filtered `SoundManager.UpdateWaitingSounds` by distance before sorting with per-source/channel deduplication (**8.6× faster**), precomputed `EntityDefinition.IsRandomSpawner`, cached `A_SpawnItemEx` lookups and skipped unnecessary trig, allowed `A_ChangeFlag("SOLID"/"SHOOTABLE", TRUE)` preambles in monster closets with `A_ChaseCore → A_ClosetChase` upgrade, direction deduplication, and bounded stuck backoff (**~13× faster**), and slept static no-action self-loops while preserving self-destructing `Stop` frames.
- **Measured Result (`quicksave3.hsg`, Cosmogenesis MAP05, 161,602 entities)**: `World.Tick()` avg `13.54 ms → 6.76 ms` (**2.0× faster**), p95 `23.82 ms → 9.03 ms` (**2.6× faster**), max `36.90 ms → 26.15 ms` (under 35 Hz budget).

### Powerup HUD Overlays, General `Powerup.Colormap` & Palette Alpha Preservation
- **General `Powerup.Colormap` Shaders & Persistence**: Implemented named colormaps (`GoldMap`, `BlueMap`, `RedMap`, `GreenMap`, `InverseMap`) and arbitrary RGB gradient colormaps across all 7 OpenGL world, voxel, flood-fill, sky, and HUD shader programs, with `PowerupModel` save/load persistence.
- **Multi-Powerup `R_AddBlend`, `+INVENTORY.NOSCREENBLINK` & LightAmp/Invulnerability Parity**: Implemented ZDoom `R_AddBlend` color blending across simultaneous powerups, `+INVENTORY.NOSCREENBLINK` in DECORATE and ZScript, accurate `DrawFullBright`/`HasLightAmp` blink-off behavior, custom duration handling in `StatusBarConditionResolver`, and `Graphics`-first lookup in `AcsHudState`.
- **Palette-Mode Partial PNG Alpha**: Preserved smooth partial alpha on PNG HUD/overlay textures in Palette mode (`PaletteUtil` / `Image`).

### Weapon Timing, Auto-Switch, Texture Cache & `PlaytestBot` Fixes
- **PSprite Double-Firing-Speed Parity (`PSPF_POWDOUBLE`)**: Matched GZDoom `PSprite::Tick` so 1-tic frames are never skipped and odd-tic weapon frames remain symmetrical (fixing Crucible block rapid pulsing).
- **HUD Texture Cache Hygiene**: Checked `TextureTrackerClamp` for `Sprites`/`Brightmaps` in `GLTextureManager.TryGet` and evicted clamped entries in `RemoveTexture`.
- **Weapon-Removal Auto-Switch & `A_DropItem` Parity**: Tracked the player's previous weapon and retained/re-raised the owned weapon when a transient pending weapon is removed (preferring ranged weapons over melee fallback instead of switching to Chainsaw), and aligned ZScript `A_DropItem` drop flags, toss velocity, and `ScriptDropAmount` with ZDoom.
- **`PlaytestBot` Overcap & Pay-2-Win Store Fixes**: Enforced overcap health/ammo ceilings and skipped already-owned weapons and upgrades in Doom EXP Pay 2 Win menus.

## Included from Earlier `1.2.0.0-zscript` Releases
- Slaughtermap frame-pacing optimizations (active/sleeping ticks, L1 timing wheel, `IdleLookSleep`, LOS blocker caching, O(1) sound tracking, zero-leak ACS `PrintBuf` rewriter & save compactor) and 3D voxel rendering optimizations (3D neighbor culling, 2D greedy meshing, automatic LOD1, static-mode 2D BSP occlusion — up to 30× FPS improvement).
- `Stencil`/`Shaded`/`Subtract`/direct additive sprite & voxel VFX rendering, flat/wall/XY-billboard orientation, 4/5-digit HUD auto-fit, and VoxelDoom/Cosmogenesis/Doom EXP compatibility.
- Native Windows HDR (FP16 scRGB), DXGI 1.6 flip-model presentation, Solo-Net cooperative progression, full ZScript compiler/VM/bindings/HUD drawer, KVX 3D voxels, extended ZDoom DECORATE/ACS/UI support, and built-in 35 Hz autonomous `PlaytestBot`.
