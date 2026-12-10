# 1.2.0.0-zscript.7

Built on Helion `1.2.0.0` (upstream through `#1911`), integrating upstream Helion fixes alongside GZDoom-accurate albedo-modulated spotlight lighting and `8192`-unit ZDoom hitscan/railgun default ranges.

## Highlights Since `1.2.0.0-zscript.6`

### Rendering & Lighting
- **Albedo-Modulated Spotlight Lighting**: Replaced the post-gamma flat additive spotlight sheen (`fragColor.rgb += spotlightColor * (spotlightAmount * 0.25)`) across world (`InterpolationShader`, `StaticShader`), entity (`EntityProgram`), and 3D voxel (`VoxelProgram`) shaders with `FragColorFunctionOptions.Spotlight` pre-gamma albedo-modulated illumination (`texel.rgb * min(1.0, [brightmap +] lightLevel + spotlightLight)` in TrueColor mode, and invulnerability-guarded colormap brightening + multiplicative `spotlightPaletteTint` in Palette mode). Eliminates milky white washout on lit surfaces, preserves deep blacks and color saturation, and renders custom colored spotlights (e.g. Doom EXP `flashlight_color`) naturally.

### ZDoom Combat Compatibility
- **8192-Unit ZDoom Hitscan & Railgun Default Range**: Added `Constants.ZDoomPlayerShootDistance` (`8192.0`, matching GZDoom's `PLAYERMISSILERANGE`) as the default range when omitted or `0` in `A_FireBullets`, `A_RailAttack`, `A_CustomRailgun`, and player `A_LineAttack` so long-range hitscan/rail weapons (such as Doom EXP's Gauss Cannon and bullet weapons) hit distant targets across huge arenas while honoring explicit shorter ranges and preserving classic `2048`-unit vanilla/MBF21 hitscan weapons (`A_FirePistol`, `A_FireShotgun`, `A_FireShotgun2`, `A_FireCGun`, `A_WeaponBulletAttack`).

### Upstream Helion Integration (`#1901`–`#1911`)
- **`#1901`**: Fixed multi-line comment parsing in `SimpleParser`.
- **`#1904`**: Fixed `UMAPINFO` `intertext = clear` application.
- **`#1905`**: Moved DEHACKED pickup ammo type assignment after ammo processing.
- **`#1908`**: Computed nearest black colormap index (`blackColorMapIndex`) for accurate shadow/fuzz rendering in custom palettes.
- **`#1910`**: Removed underlying inventory item (`ItemDefinition`) when powerups expire or clear, renamed `IPowerup.EntityDefinition` to `PowerupDefinition`, and added the `inventory.list` console command.
- **`#1911`**: Made initial DEHACKED/ID24 raise weapon selection explicit (`ForceInitialWeaponRaise`).

## Included from Earlier `1.2.0.0-zscript` Releases
- `SBARINFO` fullscreen visor alignment, mugshot deduplication (`StatusBarCoverage.Face`), classic status-bar visor height fit, and `Graphics` namespace edge clamping.
- Late-run slaughtermap simulation & ZScript VM optimizations (2.0× faster steady-state ticks, 7.6× lower GC churn, 8.5× faster ceiling crushers, 8.6× faster looping sounds, ~13× faster monster closets).
- Powerup HUD overlays, general `Powerup.Colormap` shaders across all 7 render pipelines, multi-powerup `R_AddBlend`, `+INVENTORY.NOSCREENBLINK`, Palette-mode partial PNG alpha, PSprite `PSPF_POWDOUBLE` timing parity, HUD texture cache fixes, weapon-removal auto-switch & `A_DropItem` parity, and `PlaytestBot` store fixes.
- Slaughtermap frame-pacing optimizations, 3D voxel rendering optimizations (3D neighbor culling, 2D greedy meshing, automatic LOD1, static-mode 2D BSP occlusion), `Stencil`/`Shaded`/`Subtract`/direct additive sprite & voxel VFX, native Windows HDR (FP16 scRGB), DXGI 1.6 flip-model presentation, Solo-Net cooperative progression, full ZScript compiler/VM/bindings/HUD drawer, KVX 3D voxels, extended ZDoom DECORATE/ACS/UI support, and built-in 35 Hz autonomous `PlaytestBot`.
