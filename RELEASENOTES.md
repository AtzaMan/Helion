# 1.2.0.0-zscript.8

Built on Helion `1.2.0.0` (upstream through `#1911`), fixing synthesized LOD1 voxel face culling, resolution-aware voxel LOD/fallback thresholds, and voxel-only far sprite fallback safety.

## Highlights Since `1.2.0.0-zscript.7`

### Voxel LOD & Distant Rendering Fixes
- **Watertight Synthesized LOD1 Voxels (`VoxelMeshBuilder.BuildDownsampledLod1`)**: Removed the overly strict sub-cell parity checks (`ix == x0` / `ix == xEnd - 1`, etc.) that previously dropped ~48% of outward surface faces (up to 61.7%) on KVX models without embedded `mip1` levels (such as all 573 custom models in `DoomXP_Voxels_Addon_v1.1.pk3`). Synthesized LOD1 meshes now preserve 100% of exposed outward faces while keeping hollow-shell interior culling and ~4× face reduction, and select each 2×2×2 macro-voxel's palette color from exposed surface sub-voxels.
- **Resolution-Aware LOD1 & Far Sprite Fallback Thresholds (`VoxelRenderer.ComputeLodDistances`)**: Replaced the fixed `900`-unit LOD1 and `2,400`-unit sprite fallback thresholds with viewport-scaled distances (`1,400`–`2,800` units for LOD1 and `3,600`–`6,160` units for far sprite fallback across 720p–4K), keeping midground and scoped distant enemies razor-sharp.
- **Safe Far Sprite Fallback**: Guarded far 2D sprite fallback so it only triggers when a real 2D sprite frame exists (`HasValidFallbackSprite`), `voxelDef.Scale ≈ 1.0`, and the voxel has no active spin, pitch, or roll flags — preventing voxel-only actors (`VEGA`, `VOUL`, `VINV`, `VINS`, `VISL`) from disappearing at long range.

## Included from Earlier `1.2.0.0-zscript` Releases
- Albedo-modulated pre-gamma spotlight lighting across world, entity, and voxel shaders (eliminating post-gamma additive white washout), GZDoom `8192`-unit default ZDoom hitscan & railgun ranges (`A_FireBullets`, `A_RailAttack`, `A_CustomRailgun`, player `A_LineAttack`), and upstream Helion fixes `#1901`–`#1911`.
- `SBARINFO` fullscreen visor alignment, mugshot deduplication (`StatusBarCoverage.Face`), classic status-bar visor height fit, and `Graphics` namespace edge clamping.
- Late-run slaughtermap simulation & ZScript VM optimizations (2.0× faster steady-state ticks, 7.6× lower GC churn, 8.5× faster ceiling crushers, 8.6× faster looping sounds, ~13× faster monster closets).
- Powerup HUD overlays, general `Powerup.Colormap` shaders across all 7 render pipelines, multi-powerup `R_AddBlend`, `+INVENTORY.NOSCREENBLINK`, Palette-mode partial PNG alpha, PSprite `PSPF_POWDOUBLE` timing parity, HUD texture cache fixes, weapon-removal auto-switch & `A_DropItem` parity, and `PlaytestBot` store fixes.
- Slaughtermap frame-pacing optimizations, 3D voxel rendering optimizations (3D neighbor culling, 2D greedy meshing, automatic LOD1, static-mode 2D BSP occlusion), `Stencil`/`Shaded`/`Subtract`/direct additive sprite & voxel VFX, native Windows HDR (FP16 scRGB), DXGI 1.6 flip-model presentation, Solo-Net cooperative progression, full ZScript compiler/VM/bindings/HUD drawer, KVX 3D voxels, extended ZDoom DECORATE/ACS/UI support, and built-in 35 Hz autonomous `PlaytestBot`.
