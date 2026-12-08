# 1.2.0.0-zscript.3

Built on Helion `1.2.0.0` (upstream through `#1900`), adding Solo-Net respawn continuity fixes, upgraded max health (`UpgradeStamina`) support across all healing/overheal mechanics, slaughter-map mass-kill performance optimizations, and shotgun grapple hook/TID/high-FPS input fixes.

## Highlights Since `1.2.0.0-zscript.2`

### Solo-Net Respawn Continuity & Permanent Rewards
- Track ACS `RESPAWN` lineage and supersede prior-life `ExecuteAlways` worker scripts (serialized in ACS extra state v4) so repeated Solo-Net respawns do not stack duplicate per-tic effects such as mid-air jump acceleration (`SpectreLatch`).
- Rebind ZScript `PlayerInfo` wrappers and player-following spotlights on respawn, clear stale `EventHandler` references, unfreeze aborted mid-action targets, strip transient action-lock tokens owned by unslotted action weapons, and fix ZScript `LineTrace` wall-vs-actor classification under `PassThroughEntities` so Doom Blade, Waveslash, Glory Kill, and Shoulder Cannon recover cleanly after normal or mid-action deaths.
- Allow scripted `GiveInventory` to record delayed cooldown/ready tokens onto dead players without healing or weapon switching, and block item pickup collisions while dead.
- Persist `INVENTORY.PERSISTENTPOWER` and level-long permanent (`0xFFFFFF`) powerups (such as miniboss rewards and passive upgrades) across Solo-Net respawns and save/load.

### Upgraded Max Health (`UpgradeStamina`) & PlaytestBot Capacity Balancing
- Implement `UpgradeStamina` pickups and persist `ScriptSpawnHealthOverride` across save/load and map transitions.
- Scale overheal pickups, dropped health bonuses, `HealThing`, `PowerRegeneration`, `PowerDrain`, and weapon/actor lifesteal to the player's upgraded max health cap.
- Balance `PlaytestBot` repeatable Max Health vs Max Ammo overcap upgrades with session persistence and legacy savegame tier inference.

### Slaughter-Map Mass-Kill Performance Optimizations
- Spatialize `CheckProximity`, `A_RadiusThrust`, `A_SeekerMissile`, `A_RadiusGive`, `A_Blast`, usable-entity queries, and ACS/ZScript `LineTrace` via the entity blockmap.
- Short-circuit `THRUACTORS` entity collision scans in `PhysicsManager`, cache non-player `PlayerPawn` entities, switch corpse-queue cleanup to an O(1) sequence-tracked queue, and filter decorative non-hazardous gib missiles out of `PlaytestBot` threat tracking to eliminate BFG/Nuke/Time-Stop mass-kill frame drops.

### Shotgun Grapple Hook, TID Lookup & High-FPS Input Fixes
- Fall back to `Owner` for exploded-missile `AAPTR_TARGET` lookups in ACS/DECORATE and keep `Owner` updated in `SetPointer` / `A_RearrangePointers` for missile definitions.
- Return `false` from `IsTIDUsed(0)` (`EntityManager.TidInUse(0)`), prune empty TID buckets, unlink dead player corpses from TID lookup on Solo-Net respawn, and safely migrate all entities sharing a TID in `Thing_ChangeTID`.
- Fix `ThrustThing` and `MathHelper.FromByteAngle` to full 256-step Hexen/ZDoom byte angles.
- Latch high-FPS `+User1..4` / `+Reload` / `+Zoom` presses until consumed on the 35 Hz game tick, align ZScript `GetPlayerInput` old-button tracking to tick cadence, and fix `A_WeaponReady` `WRF_ALLOW*` button masks.
- Add `HookSwitch` discovery, post-upgrade auto-switch (preventing Doom EXP's 3-token hook lockout), periodic hook mode cycling, and death pulse cleanup in `PlaytestBot`.

## Included from Earlier `1.2.0.0-zscript` Releases
- Native Windows HDR (FP16 scRGB) and DXGI 1.6 DirectComposition flip-model presentation.
- Solo-Net cooperative single-player mod progression, HUD, and death-overlay suppression.
- ZScript compiler, register-based bytecode VM, native engine bindings, ZScript HUD drawer, KVX 3D voxels, extended ZDoom DECORATE/ACS/`MENUDEF`/`SBARINFO`/`SBARDEF`/`CVARINFO`/`SNDINFO`/`VOXELDEF`/`FON2` compatibility, and built-in 35 Hz autonomous `PlaytestBot`.
