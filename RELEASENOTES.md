# 1.2.0.0-zscript.6

Built on Helion `1.2.0.0` (upstream through `#1900`), fixing `SBARINFO` fullscreen visor overlay alignment, mugshot deduplication, classic status-bar fit, and `Graphics` HUD overlay edge clamping across all HUD layouts.

## Highlights Since `1.2.0.0-zscript.5`

### `SBARINFO` Visor Overlay & Fullscreen HUD Overlay Fixes
- **Visor-Aware Top-Edge Docking**: Added `SBarInfoDefinition.LastRenderedVisorOverlay` and disabled `HudOccupiedRegions.CompactTopEdge` while an `SBARINFO` fullscreen visor overlay is rendered, keeping top-right mod HUD widgets (such as Doom EXP's Power Node, XP, and Rank Up counters) centered inside the visor's metallic frame on `Detailed*` and other stats-covering layouts while keeping non-visor behavior unchanged.
- **Mugshot Deduplication (`StatusBarCoverage.Face`)**: Added `StatusBarCoverage.Face` in `StatusBarRenderer` and suppressed `SBARINFO`'s secondary visor mugshot in `RenderVisorOnly` whenever the active status bar (`Detailed*`, `Full`, `FullNoBackground`, or classic `STBAR`) already draws a player face.
- **Classic Status Bar Visor Height Fit**: Passed `statusBarTop` / `acsStatusBarTop` as `viewHeight` into `SBarInfoDefinition.RenderVisorOnly` so visor overlays scale to match `AcsHudState.Render`'s play-view height above classic bottom status bars (keeping lower rows clear of the visor frame and keeping the bottom visor curve visible above `STBAR`).
- **`Graphics` Namespace Edge Clamping**: Added `ResourceNamespace.Graphics` to `ClampX | ClampY` in `LegacyGLTextureManager.GetFlagsForNamespace` to eliminate 1-pixel opposite-edge wrap seams on fullscreen HUD overlays under Bilinear/Trilinear texture filtering.

## Included from Earlier `1.2.0.0-zscript` Releases
- Late-run slaughtermap simulation & ZScript VM optimizations (2.0× faster steady-state ticks, 7.6× lower GC churn, 8.5× faster ceiling crushers, 8.6× faster looping sounds, ~13× faster monster closets).
- Powerup HUD overlays, general `Powerup.Colormap` shaders across all 7 render pipelines, multi-powerup `R_AddBlend`, `+INVENTORY.NOSCREENBLINK`, Palette-mode partial PNG alpha, PSprite `PSPF_POWDOUBLE` timing parity, HUD texture cache fixes, weapon-removal auto-switch & `A_DropItem` parity, and `PlaytestBot` store fixes.
- Slaughtermap frame-pacing optimizations, 3D voxel rendering optimizations (3D neighbor culling, 2D greedy meshing, automatic LOD1, static-mode 2D BSP occlusion), `Stencil`/`Shaded`/`Subtract`/direct additive sprite & voxel VFX, native Windows HDR (FP16 scRGB), DXGI 1.6 flip-model presentation, Solo-Net cooperative progression, full ZScript compiler/VM/bindings/HUD drawer, KVX 3D voxels, extended ZDoom DECORATE/ACS/UI support, and built-in 35 Hz autonomous `PlaytestBot`.
