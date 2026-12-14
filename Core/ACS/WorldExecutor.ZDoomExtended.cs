using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Helion.Audio;
using Helion.Geometry.Vectors;
using Helion.Maps.Specials;
using Helion.Resources;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Util;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Sectors;
using Helion.World.Physics;
using Helion.World.Sound;
using Helion.World.Special.Specials;
using Helion.ZScript.Runtime;
using HelionACS;

namespace Helion.ACS;

public partial class WorldExecutor
{
    private const uint ExtraStateMagic = 0x48414353; // "HACS"

    public ReadOnlyMemory<byte> SaveExtraState()
    {
        using var ms = new MemoryStream(512);
        using var bw = new BinaryWriter(ms);
        bw.Write(ExtraStateMagic);
        bw.Write(4); // version

        Hud.Serialize(bw);

        bw.Write(m_threadHud.Count + m_restoredInvocationHud.Count);
        foreach (var kv in m_threadHud)
            WriteThreadHudContext(bw, kv.Key, kv.Value);
        foreach (var kv in m_restoredInvocationHud)
            WriteThreadHudContext(bw, 0UL, kv.Value);

        bw.Write(m_threadActivators.Count + m_restoredInvocationActivators.Count);
        foreach (var kv in m_threadActivators)
            WriteThreadActivatorOverride(bw, kv.Key, kv.Value);
        foreach (var kv in m_restoredInvocationActivators)
            WriteThreadActivatorOverride(bw, 0UL, kv.Value);

        bw.Write(m_respawnedPlayerMap.Count);
        foreach (var kv in m_respawnedPlayerMap)
        {
            bw.Write(kv.Key);
            bw.Write(kv.Value);
        }

        bw.Write(m_supersededRespawnInvocations.Count);
        foreach (int invId in m_supersededRespawnInvocations)
            bw.Write(invId);

        bw.Write(m_playerExecuteAlwaysInvocations.Count);
        foreach (var kv in m_playerExecuteAlwaysInvocations)
        {
            bw.Write(kv.Key.PlayerNumber);
            bw.Write(kv.Key.ScriptKey);
            bw.Write(kv.Value);
        }

        bw.Write(m_respawnLineageInvocations.Count);
        foreach (int invId in m_respawnLineageInvocations)
            bw.Write(invId);

        return ms.ToArray();
    }

    private static void WriteThreadHudContext(BinaryWriter bw, ulong key, ThreadHudContext c)
    {
        bw.Write(key);
        bw.Write(c.InvocationId);
        bw.Write(c.CurrentFont ?? string.Empty);
        bw.Write(c.HudWidth);
        bw.Write(c.HudHeight);
        bw.Write(c.StatusBar);
        bw.Write(c.ClipX);
        bw.Write(c.ClipY);
        bw.Write(c.ClipW);
        bw.Write(c.ClipH);
        bw.Write(c.WrapWidth);
    }

    private static void WriteThreadActivatorOverride(BinaryWriter bw, ulong key, ThreadActivatorOverride ov)
    {
        bw.Write(key);
        bw.Write(ov.InvocationId);
        bw.Write(ov.NativeActivatorId);
        bw.Write(ov.OverrideActivatorId);
    }

    public void LoadExtraState(ReadOnlyMemory<byte> data)
    {
        if (data.Length < 8)
            return;
        try
        {
            using var ms = new MemoryStream(data.ToArray());
            using var br = new BinaryReader(ms);
            if (br.ReadUInt32() != ExtraStateMagic)
                return;
            int ver = br.ReadInt32();
            if (ver < 1 || ver > 4)
                return;

            Hud.Deserialize(br);

            m_threadHud.Clear();
            m_restoredInvocationHud.Clear();
            int hudCount = br.ReadInt32();
            for (int i = 0; i < hudCount; i++)
            {
                ulong key = br.ReadUInt64();
                int invocationId = ver >= 2 ? br.ReadInt32() : -1;
                var ctx = new ThreadHudContext
                {
                    InvocationId = invocationId,
                    CurrentFont = br.ReadString(),
                    HudWidth = br.ReadInt32(),
                    HudHeight = br.ReadInt32(),
                    StatusBar = br.ReadBoolean(),
                    ClipX = br.ReadInt32(),
                    ClipY = br.ReadInt32(),
                    ClipW = br.ReadInt32(),
                    ClipH = br.ReadInt32(),
                    WrapWidth = br.ReadInt32()
                };
                if (invocationId > 0)
                    m_restoredInvocationHud[invocationId] = ctx;
                else
                    m_threadHud[key] = ctx;
                AdvanceThreadInvocationId(invocationId);
            }

            m_threadActivators.Clear();
            m_restoredInvocationActivators.Clear();
            int actCount = br.ReadInt32();
            for (int i = 0; i < actCount; i++)
            {
                ulong key = br.ReadUInt64();
                int invocationId = ver >= 2 ? br.ReadInt32() : -1;
                int nativeId = br.ReadInt32();
                int overrideId = br.ReadInt32();
                var ov = new ThreadActivatorOverride(invocationId, nativeId, overrideId);
                if (invocationId > 0)
                    m_restoredInvocationActivators[invocationId] = ov;
                else
                    m_threadActivators[key] = ov;
                AdvanceThreadInvocationId(invocationId);
            }

            m_respawnedPlayerMap.Clear();
            m_supersededRespawnInvocations.Clear();
            m_playerExecuteAlwaysInvocations.Clear();
            m_respawnLineageInvocations.Clear();
            if (ver >= 3)
            {
                int respawnCount = br.ReadInt32();
                for (int i = 0; i < respawnCount; i++)
                {
                    int oldEntityId = br.ReadInt32();
                    int playerNum = br.ReadInt32();
                    m_respawnedPlayerMap[oldEntityId] = playerNum;
                }
            }
            if (ver >= 4)
            {
                int supCount = br.ReadInt32();
                for (int i = 0; i < supCount; i++)
                {
                    int invId = br.ReadInt32();
                    m_supersededRespawnInvocations.Add(invId);
                    AdvanceThreadInvocationId(invId);
                }
                int execCount = br.ReadInt32();
                for (int i = 0; i < execCount; i++)
                {
                    int playerNum = br.ReadInt32();
                    string scriptKey = br.ReadString();
                    int invId = br.ReadInt32();
                    m_playerExecuteAlwaysInvocations[(playerNum, scriptKey)] = invId;
                    AdvanceThreadInvocationId(invId);
                }
                int linCount = br.ReadInt32();
                for (int i = 0; i < linCount; i++)
                {
                    int invId = br.ReadInt32();
                    m_respawnLineageInvocations.Add(invId);
                    AdvanceThreadInvocationId(invId);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Failed to restore ACS extra state: {0}", ex.Message);
        }
    }

    private void ForEachTidOrActivator(ThreadHandle thread, int tid, Action<Entity> action)
    {
        if (tid != 0)
        {
            var list = m_world.FindByTid(tid);
            for (var node = list.Head; node != null; node = node.Next)
            {
                if (!node.Value.IsDisposed)
                    action(node.Value);
            }
            return;
        }
        var act = thread.GetActivator(m_world);
        if (act != null && !act.IsDisposed)
            action(act);
    }

    // --- Thing_Hate (LSPEC 177) ---

    private void HandleThingHate(ThreadHandle thread, int haterTid, int hateeTid, int hateType)
    {
        Entity? hatee = hateeTid == 0
            ? m_world.Player
            : m_world.FindByTid(hateeTid).Head?.Value;

        ForEachTidOrActivator(thread, haterTid, hater =>
        {
            if (hatee != null && !hatee.IsDisposed && !ReferenceEquals(hater, hatee))
            {
                hater.SetTarget(hatee);
                if (hateType is 2 or 4 or 6 && hater.Definition.SeeState != null)
                    hater.FrameState.SetFrameIndex(hater, hater.Definition.SeeState.Value);
                if (hateType is 3 or 4)
                    hater.Threshold = 100;
            }
            else if (hateeTid == 0 && hateType == 0)
            {
                hater.SetTarget(null);
            }
        });
    }

    // --- User Variables & Arrays (ACSF 24, 25, 28, 29) ---

    private int CF_SetThingUserVar(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 3) return 0;
        int tid = args.Get(0);
        string name = args.GetString(thread, 1);
        int val = args.Get(2);
        int count = 0;
        ForEachTidOrActivator(thread, tid, e => { e.SetUserVar(name, val); count++; });
        return count;
    }

    private int CF_GetThingUserVar(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 2) return 0;
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null) return 0;
        return (int)ent.GetUserVar(args.GetString(thread, 1));
    }

    private void CF_SetThingUserArr(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 4) return;
        int tid = args.Get(0);
        string name = args.GetString(thread, 1);
        int index = args.Get(2);
        int val = args.Get(3);
        ForEachTidOrActivator(thread, tid, e => e.SetUserArray(name, index, val));
    }

    private int CF_GetThingUserArr(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 3) return 0;
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null) return 0;
        return (int)ent.GetUserArray(args.GetString(thread, 1), args.Get(2));
    }

    // --- Combat, Damage, SectorDamage, QuakeEx, Warp, LineAttack, Particles, Projectiles ---

    private int CF_Thing_Damage2(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        int amount = args.Get(1);
        string dmgType = args.GetString(thread, 2);
        var activator = thread.GetActivator(m_world);
        int hit = 0;
        ForEachTidOrActivator(thread, tid, target =>
        {
            if (amount > 0 && m_world.DamageEntity(target, activator, amount, DamageType.AlwaysApply, Thrust.None,
                customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType))
                hit++;
        });
        return hit;
    }

    private int CF_DamageActor(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 6) return 0;
        int targetTid = args.Get(0);
        int targetPtr = args.Get(1);
        int inflictorTid = args.Get(2);
        int inflictorPtr = args.Get(3);
        int amount = args.Get(4);
        string dmgType = args.GetString(thread, 5);

        Entity? act = thread.GetActivator(m_world);
        Entity? tOrigin = targetTid == 0 ? act : m_world.FindByTid(targetTid).Head?.Value;
        Entity? target = ResolvePointerSelector(tOrigin, targetPtr);
        Entity? iOrigin = inflictorTid == 0 ? act : m_world.FindByTid(inflictorTid).Head?.Value;
        Entity? inflictor = ResolvePointerSelector(iOrigin, inflictorPtr);

        if (target == null || target.IsDisposed || amount <= 0)
            return 0;
        return m_world.DamageEntity(target, inflictor, amount, DamageType.AlwaysApply, Thrust.Horizontal,
            customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType) ? amount : 0;
    }

    private void CF_SectorDamage(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tag = args.Get(0);
        int amount = args.Get(1);
        string dmgType = args.GetString(thread, 2);
        string protectItem = args.GetString(thread, 3);
        int flags = args.Get(4);
        if (amount <= 0)
            return;

        bool players = (flags & 1) != 0;
        bool nonPlayers = (flags & 2) != 0;
        bool inAir = (flags & 4) != 0;
        bool subClass = (flags & 8) != 0;
        bool hurtAll = !players && !nonPlayers;

        foreach (var sector in m_world.FindBySectorTag(tag))
        {
            for (var ent = m_world.EntityManager.Head; ent != null; ent = ent.Next)
            {
                if (ent.IsDisposed || ent.Sector.Id != sector.Id || !ent.Flags.Shootable() || ent.IsDead())
                    continue;
                if (!hurtAll && ((ent.IsPlayer && !players) || (!ent.IsPlayer && !nonPlayers)))
                    continue;
                if (!inAir && !ent.OnGround && ent.Position.Z > ent.HighestFloorZ + 1.0)
                    continue;
                if (!string.IsNullOrEmpty(protectItem) && ent.PlayerObj != null)
                {
                    bool hasProt = ent.PlayerObj.Inventory.CheckInventory(protectItem) > 0 ||
                                   (subClass && ent.PlayerObj.Inventory.Powerups.Any(p => p.PowerupDefinition.IsType(protectItem)));
                    if (hasProt)
                        continue;
                }
                m_world.DamageEntity(ent, null, amount, DamageType.AlwaysApply, Thrust.None, sectorSource: sector,
                    customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType);
            }
        }
    }

    private void CF_SetSectorDamage(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tag = args.Get(0);
        int amount = args.Get(1);
        int interval = args.Length > 3 && args.Get(3) > 0 ? args.Get(3) : 32;
        int leaky = args.Length > 4 ? args.Get(4) : 0;
        foreach (var sector in m_world.FindBySectorTag(tag))
        {
            sector.DamageAmount = Math.Max(0, amount);
            if (amount <= 0)
            {
                sector.SetDamageSpecial(null);
            }
            else
            {
                var spec = new SectorDamageSpecial(m_world, sector, amount, radSuitLeakChance: leaky);
                sector.SetDamageSpecial(spec);
            }
            _ = interval;
        }
    }

    private bool CF_QuakeEx(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 8) return false;
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null || ent.IsDisposed) return false;
        int ix = args.Get(1);
        int iy = args.Get(2);
        int iz = args.Get(3);
        int duration = args.Get(4);
        int damrad = args.Get(5);
        int tremrad = args.Get(6);
        string sound = args.GetString(thread, 7);
        int intensity = Math.Max(ix, Math.Max(iy, iz));
        if (duration <= 0 || intensity <= 0)
            return false;
        m_world.SpecialManager.AddSpecial(new QuakeSpecial(
            m_world, intensity, duration, damrad, tremrad, ent, string.IsNullOrEmpty(sound) ? "world/quake" : sound));
        return true;
    }

    private bool CF_Warp(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 6) return false;
        var mover = thread.GetActivator(m_world);
        int targetTid = args.Get(0);
        double xofs = args.GetDouble(1);
        double yofs = args.GetDouble(2);
        double zofs = args.GetDouble(3);
        double angleTurns = args.GetDouble(4);
        int flags = args.Get(5);
        string successState = args.Length > 6 ? args.GetString(thread, 6) : string.Empty;
        double heightOfs = args.Length > 8 ? args.GetDouble(8) : 0.0;
        double radiusOfs = args.Length > 9 ? args.GetDouble(9) : 0.0;
        double pitchTurns = args.Length > 10 ? args.GetDouble(10) : 0.0;

        Entity? anchor = targetTid == 0 ? mover : m_world.FindByTid(targetTid).Head?.Value;
        if (mover == null || anchor == null || mover.IsDisposed || anchor.IsDisposed)
            return false;

        bool absOfs = (flags & 1) != 0;
        bool absAng = (flags & 2) != 0;
        bool useCallerAng = (flags & 4) != 0;
        bool noCheckPos = (flags & 8) != 0;
        bool interpolate = (flags & 16) != 0;
        bool stop = (flags & 128) != 0;
        bool toFloor = (flags & 256) != 0;
        bool testOnly = (flags & 512) != 0;
        bool copyPitch = (flags & 8192) != 0;
        bool copyVel = (flags & 16384) != 0;

        double baseAng = absAng ? 0.0 : (useCallerAng ? mover.AngleRadians : anchor.AngleRadians);
        double newAng = MathHelper.GetPositiveAngle(baseAng + angleTurns * 2.0 * Math.PI);
        double ca = Math.Cos(newAng), sa = Math.Sin(newAng);

        double tx = xofs + radiusOfs * anchor.Radius;
        double tz = zofs + heightOfs * anchor.Height;
        Vec3D newPos = absOfs
            ? new Vec3D(anchor.Position.X + tx, anchor.Position.Y + yofs, anchor.Position.Z + tz)
            : new Vec3D(anchor.Position.X + ca * tx + sa * yofs, anchor.Position.Y + sa * tx - ca * yofs, anchor.Position.Z + tz);

        if (toFloor)
            newPos.Z = m_world.ToSubsector(newPos.X, newPos.Y).Sector.Floor.Z + tz;

        if (!noCheckPos && m_world.IsPositionBlocked(mover, newPos))
            return false;

        if (!testOnly)
        {
            mover.UnlinkFromWorld();
            mover.Position = newPos;
            mover.AngleRadians = newAng;
            if (copyPitch) mover.PitchRadians = anchor.PitchRadians;
            else if (args.Length > 10 && Math.Abs(pitchTurns) > 1e-6) mover.PitchRadians = Math.Clamp(-pitchTurns * 2.0 * Math.PI, -1.45, 1.45);
            if (stop) mover.Velocity = Vec3D.Zero;
            else if (copyVel) mover.Velocity = anchor.Velocity;
            if (!interpolate) mover.ResetInterpolation();
            m_world.Link(mover);
        }

        if (!string.IsNullOrEmpty(successState))
            mover.FrameState.SetState(mover, mover.Definition, successState, warn: false);
        return true;
    }

    private void CF_LineAttack(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 4) return;
        int tid = args.Get(0);
        double angle = args.GetDouble(1) * 2.0 * Math.PI;
        double pitch = -args.GetDouble(2) * 2.0 * Math.PI;
        int damage = args.Get(3);
        string puffName = args.Length > 4 ? args.GetString(thread, 4) : string.Empty;
        string dmgType = args.Length > 5 ? args.GetString(thread, 5) : string.Empty;
        int flags = args.Length > 6 ? args.Get(6) : 0;
        double maxDist = args.Length > 7 && args.GetDouble(7) > 0 ? args.GetDouble(7) : Constants.EntityShootDistance;
        var puffDef = string.IsNullOrEmpty(puffName) ? null : m_world.EntityManager.DefinitionComposer.GetByName(puffName);
        bool noRandZ = (flags & 2) != 0;

        ForEachTidOrActivator(thread, tid, shooter =>
        {
            m_world.FireHitscan(shooter, angle, pitch, maxDist, Math.Max(0, damage),
                customPuff: puffDef, noRandomPuffZ: noRandZ,
                customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType);
        });
    }

    private void CF_SpawnParticle(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 7) return;
        uint col = unchecked((uint)args.Get(0));
        bool fullbright = args.GetBool(1);
        int lifetime = Math.Clamp(args.Get(2), 1, 700);
        float size = Math.Clamp(args.Get(3), 1, 64);
        float x = (float)args.GetDouble(4);
        float y = (float)args.GetDouble(5);
        float z = (float)args.GetDouble(6);
        float vx = args.Length > 7 ? (float)args.GetDouble(7) : 0f;
        float vy = args.Length > 8 ? (float)args.GetDouble(8) : 0f;
        float vz = args.Length > 9 ? (float)args.GetDouble(9) : 0f;
        float ax = args.Length > 10 ? (float)args.GetDouble(10) : 0f;
        float ay = args.Length > 11 ? (float)args.GetDouble(11) : 0f;
        float az = args.Length > 12 ? (float)args.GetDouble(12) : 0f;
        float startAlpha = args.Length > 13 ? Math.Clamp(args.Get(13) / 255f, 0f, 1f) : 1f;
        float fadeStep = args.Length > 14 ? (args.Get(14) < 0 ? startAlpha / lifetime : args.Get(14) / 255f) : startAlpha / lifetime;
        float sizeStep = args.Length > 15 ? (float)args.GetDouble(15) : 0f;

        Vec3F color = new(((col >> 16) & 0xFF) / 255f, ((col >> 8) & 0xFF) / 255f, (col & 0xFF) / 255f);
        m_world.Particles.Spawn(new Vec3F(x, y, z), new Vec3F(vx, vy, vz), new Vec3F(ax, ay, az),
            color, size, sizeStep, startAlpha, fadeStep, lifetime, fullbright, false);
    }

    private void CF_Thing_Projectile2(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        if (args.Length < 7) return;
        int tid = args.Get(0);
        int spawnId = args.Get(1);
        if (!ThingSpawnTypes.Lookup.TryGetValue(spawnId, out var defName))
            return;
        var def = m_world.EntityManager.DefinitionComposer.GetByName(defName);
        if (def == null)
            return;

        double angle = (args.Get(2) & 255) * (2.0 * Math.PI / 256.0);
        double speed = args.Get(3) / 8.0;
        double vspeed = args.Get(4) / 8.0;
        bool gravity = args.Get(5) != 0;
        int newTid = args.Get(6);

        ForEachTidOrActivator(thread, tid, spot =>
        {
            double zOfs = spot.Height <= 0 ? -32.0 : 0.0;
            var proj = m_world.FireProjectile(spot, angle, 0.0, 0.0, false, def, out _, zOffset: zOfs);
            if (proj == null || proj.IsDisposed) return;
            proj.Velocity = new Vec3D(Math.Cos(angle) * speed, Math.Sin(angle) * speed, vspeed);
            if (gravity) { proj.Flags.ClearNoGravity(); proj.Gravity = 0.125; }
            else proj.Flags.SetNoGravity();
            if (newTid != 0) m_world.EntityManager.SetThingId(proj, newTid);
        });
    }

    // --- Actor Queries, Inventory, Armor, Angles, TeleFog, Map/Line/Sector Queries ---

    private bool CF_CheckActorState(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null || ent.IsDisposed) return false;
        string state = args.GetString(thread, 1);
        if (string.IsNullOrEmpty(state)) return false;
        foreach (var kv in ent.Definition.States.Labels)
            if (kv.Key.Equals(state, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private bool CF_CanRaiseThing(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        if (ent == null || ent.IsDisposed || !ent.IsDead() || ent.IsPlayer)
            return false;
        if (ent.Definition.HasScriptCanRaise && m_world.ZScriptRuntime != null && !m_world.ZScriptRuntime.InvokeCanRaise(ent))
            return false;
        return ent.Definition.RaiseState != null && !m_world.IsPositionBlocked(ent, ent.Position);
    }

    private int CF_UseThingInv(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        string itemName = args.GetString(thread, 1);
        int usedCount = 0;
        ForEachTidOrActivator(thread, tid, ent =>
        {
            if (string.IsNullOrEmpty(itemName)) return;
            if (m_world.ZScriptRuntime != null && m_world.ZScriptRuntime.UseScriptInventory(ent, itemName))
            {
                usedCount++;
                return;
            }
            if (ent.PlayerObj == null) return;
            var player = ent.PlayerObj;
            if (player.Inventory.CheckInventory(itemName) <= 0) return;
            var def = m_world.EntityManager.DefinitionComposer.GetByName(itemName);
            if (def == null) return;
            if (def.IsType("CustomInventory"))
            {
                if (m_world.ExecuteCustomInventoryUse(player, def))
                {
                    player.Inventory.Remove(itemName, 1);
                    usedCount++;
                }
            }
            else if (Inventory.IsPowerup(def) || def.IsType(Inventory.HealthClassName) || def.IsType(Inventory.ArmorClassName))
            {
                if (player.GiveItem(def, null, pickupFlash: false))
                {
                    player.Inventory.Remove(itemName, 1);
                    usedCount++;
                }
            }
        });
        return usedCount;
    }

    private void CF_DropInventory(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        string itemName = args.GetString(thread, 1);
        if (string.IsNullOrEmpty(itemName)) return;
        ForEachTidOrActivator(thread, tid, ent =>
        {
            int owned = ent.PlayerObj != null ? ent.PlayerObj.Inventory.CheckInventory(itemName) : 0;
            if (owned <= 0) return;
            ent.PlayerObj!.Inventory.Remove(itemName, 1);
            var def = m_world.EntityManager.DefinitionComposer.GetByName(itemName);
            if (def != null)
            {
                var pos = ent.Position + new Vec3D(Math.Cos(ent.AngleRadians) * (ent.Radius + 16), Math.Sin(ent.AngleRadians) * (ent.Radius + 16), 16);
                var spawned = m_world.EntityManager.Create(def, pos, 0, ent.AngleRadians, 0, default);
                if (spawned != null)
                {
                    spawned.Flags.SetDropped();
                    spawned.Velocity = new Vec3D(Math.Cos(ent.AngleRadians) * 4.0, Math.Sin(ent.AngleRadians) * 4.0, 4.0);
                }
            }
        });
    }

    private int CF_GetArmorInfo(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var player = thread.GetActivator(m_world)?.PlayerObj ?? m_world.Player;
        if (player == null || player.ArmorDefinition == null || player.Armor <= 0)
            return 0;
        int info = args.Get(0);
        var props = player.ArmorDefinition.Properties.Armor;
        return info switch
        {
            0 => FindAcsStringIndex(thread, player.ArmorDefinition.Name), // ARMORINFO_CLASSNAME
            1 => props.SaveAmount,                                         // ARMORINFO_SAVEAMOUNT
            2 => MathHelper.ToFixed(props.SavePercent / 100.0),            // ARMORINFO_SAVEPERCENT (fixed 0..1)
            3 => 0,                                                        // ARMORINFO_MAXABSORB
            4 => 0,                                                        // ARMORINFO_MAXFULLABSORB
            5 => player.Armor,                                             // ARMORINFO_ACTUALSAVEAMOUNT
            _ => 0
        };
    }

    private void CF_ChangeActorAngle(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        double rad = MathHelper.GetPositiveAngle(args.GetDouble(1) * 2.0 * Math.PI);
        bool interpolate = args.Length > 2 && args.GetBool(2);
        ForEachTidOrActivator(thread, tid, e => e.SetInterpolatedAngle(rad, interpolate));
    }

    private void CF_ChangeActorPitch(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        double rad = Math.Clamp(-args.GetDouble(1) * 2.0 * Math.PI, -1.45, 1.45);
        bool interpolate = args.Length > 2 && args.GetBool(2);
        ForEachTidOrActivator(thread, tid, e => e.SetInterpolatedPitch(rad, interpolate));
    }

    private void CF_SetThingTeleFog(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        string src = args.GetString(thread, 1);
        string dst = args.GetString(thread, 2);
        ForEachTidOrActivator(thread, tid, e => { e.ScriptTeleFogSource = src; e.ScriptTeleFogDest = dst; });
    }

    private int CF_SwapThingTeleFog(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        int count = 0;
        ForEachTidOrActivator(thread, tid, e =>
        {
            (e.ScriptTeleFogSource, e.ScriptTeleFogDest) = (e.ScriptTeleFogDest, e.ScriptTeleFogSource);
            count++;
        });
        return count;
    }

    private void CF_SetTranslation(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int tid = args.Get(0);
        string trans = args.GetString(thread, 1);
        ForEachTidOrActivator(thread, tid, e => e.ScriptTranslation = trans);
    }

    private int CF_GetSectorLightLevel(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var sector = m_world.FindBySectorTag(args.Get(0)).FirstOrDefault();
        return sector?.LightLevel ?? 0;
    }

    private int CF_GetLineRowOffset(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var line = thread.GetLine(m_world);
        return line != null ? (int)line.Front.Offset.Y : 0;
    }

    private void CF_SetLineActivation(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int lineId = args.Get(0);
        int zdoomSpac = args.Get(1);
        LineActivations act = LineActivations.None;
        if ((zdoomSpac & 1) != 0) act |= LineActivations.CrossLine | LineActivations.Player;
        if ((zdoomSpac & 2) != 0) act |= LineActivations.UseLine | LineActivations.Player;
        if ((zdoomSpac & 4) != 0) act |= LineActivations.CrossLine | LineActivations.Monster;
        if ((zdoomSpac & 8) != 0) act |= LineActivations.ImpactLine | LineActivations.Projectile | LineActivations.Hitscan;
        if ((zdoomSpac & 16) != 0) act |= LineActivations.CrossLine | LineActivations.Player;
        if ((zdoomSpac & 32) != 0) act |= LineActivations.CrossLine | LineActivations.Projectile;
        if ((zdoomSpac & 64) != 0) act |= LineActivations.UseLine | LineActivations.UseLineBack | LineActivations.Player;
        if ((zdoomSpac & 256) != 0) act |= LineActivations.UseLine | LineActivations.Monster;
        foreach (var line in m_world.FindByLineId(lineId))
            line.Flags.Activations = act;
    }

    private int CF_GetLineActivation(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var line = m_world.FindByLineId(args.Get(0)).FirstOrDefault();
        if (line == null) return 0;
        var a = line.Flags.Activations;
        int spac = 0;
        if ((a & LineActivations.CrossLine) != 0 && (a & LineActivations.Player) != 0) spac |= 1;
        if ((a & LineActivations.UseLine) != 0 && (a & LineActivations.Player) != 0) spac |= 2;
        if ((a & LineActivations.CrossLine) != 0 && (a & LineActivations.Monster) != 0) spac |= 4;
        if ((a & LineActivations.ImpactLine) != 0) spac |= 8;
        if ((a & LineActivations.CrossLine) != 0 && (a & LineActivations.Projectile) != 0) spac |= 32;
        if ((a & LineActivations.UseLineBack) != 0) spac |= 64;
        if ((a & LineActivations.UseLine) != 0 && (a & LineActivations.Monster) != 0) spac |= 256;
        return spac;
    }

    private int CF_GetSectorHealth(ThreadHandle thread, ReadOnlySpan<uint> args) => 0;

    private int CF_GetLineHealth(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var line = m_world.FindByLineId(args.Get(0)).FirstOrDefault();
        return line != null && line.ObjectHealth != ObjectHealth.Default ? line.ObjectHealth.Health : 0;
    }

    private void CF_SetAirFriction(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        m_world.ScriptAirFriction = Math.Clamp(args.GetDouble(0), 0.0, 2.0);
    }

    private void CF_ReplaceTextures(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string oldName = args.GetString(thread, 0);
        string newName = args.GetString(thread, 1);
        int flags = args.Get(2);
        if (string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName))
            return;

        bool skipUpper = (flags & 1) != 0;
        bool skipMid = (flags & 2) != 0;
        bool skipLower = (flags & 4) != 0;
        bool skipFloor = (flags & 8) != 0;
        bool skipCeil = (flags & 16) != 0;

        var texMgr = m_world.TextureManager;
        int oldWall = texMgr.GetTexture(oldName, ResourceNamespace.Global, ResourceNamespace.Textures).Index;
        int newWall = texMgr.GetTexture(newName, ResourceNamespace.Global, ResourceNamespace.Textures).Index;
        int oldFlat = texMgr.GetTexture(oldName, ResourceNamespace.Global, ResourceNamespace.Flats).Index;
        int newFlat = texMgr.GetTexture(newName, ResourceNamespace.Global, ResourceNamespace.Flats).Index;
        bool newIsNoTex = newName.Equals(Constants.NoTexture, StringComparison.OrdinalIgnoreCase);

        if ((!skipUpper || !skipMid || !skipLower) &&
            oldWall > Constants.NoTextureIndex &&
            (newWall > Constants.NoTextureIndex || newIsNoTex))
        {
            if (newWall > Constants.NoTextureIndex)
                texMgr.EnsureTextureImageLoaded(newWall);
            for (int i = 0; i < m_world.Lines.Count; i++)
            {
                var line = m_world.Lines[i];
                ReplaceSideTextures(line.Front, oldWall, newWall, skipUpper, skipMid, skipLower);
                if (line.Back != null)
                    ReplaceSideTextures(line.Back, oldWall, newWall, skipUpper, skipMid, skipLower);
            }
        }

        if ((!skipFloor || !skipCeil) &&
            oldFlat > Constants.NoTextureIndex &&
            (newFlat > Constants.NoTextureIndex || newIsNoTex))
        {
            if (newFlat > Constants.NoTextureIndex)
                texMgr.EnsureTextureImageLoaded(newFlat);
            for (int i = 0; i < m_world.Sectors.Count; i++)
            {
                var s = m_world.Sectors[i];
                if (!skipFloor && s.Floor.TextureHandle == oldFlat)
                    m_world.SetPlaneTexture(s.Floor, newFlat);
                if (!skipCeil && s.Ceiling.TextureHandle == oldFlat)
                    m_world.SetPlaneTexture(s.Ceiling, newFlat);
            }
        }
    }

    private void ReplaceSideTextures(Helion.World.Geometry.Sides.Side side, int oldTex, int newTex, bool skipUpper, bool skipMid, bool skipLower)
    {
        if (!skipUpper && side.Upper.TextureHandle == oldTex)
            m_world.SetSideTexture(side, Helion.World.Geometry.Walls.WallLocation.Upper, newTex);
        if (!skipMid && side.Middle.TextureHandle == oldTex)
            m_world.SetSideTexture(side, Helion.World.Geometry.Walls.WallLocation.Middle, newTex);
        if (!skipLower && side.Lower.TextureHandle == oldTex)
            m_world.SetSideTexture(side, Helion.World.Geometry.Walls.WallLocation.Lower, newTex);
    }

    private void CF_ChangeSky(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        m_world.ChangeSky(args.GetString(thread, 0), args.GetString(thread, 1));
    }

    private int CF_StrArg(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        string s = args.GetString(thread, 0).Trim();
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
    }

    private int CF_GetNetID(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        var ent = args.GetTidOrActivator(thread, m_world, 0);
        return ent?.Id ?? 0;
    }

    private bool CF_SetActivatorByNetID(ThreadHandle thread, ReadOnlySpan<uint> args)
    {
        int id = args.Get(0);
        var ent = id > 0 ? ResolveEntityOrRespawnedPlayer(id, allowFullScan: true) : null;
        SetThreadActivator(thread, ent);
        return ent != null;
    }

    private static void ApplyPowerupProperty(Player player, IWorld world, string giverClass, int set)
    {
        var def = world.EntityManager.DefinitionComposer.GetByName(giverClass);
        if (def == null)
            return;
        if (set != 0)
        {
            player.GiveItem(def, null, pickupFlash: false);
        }
        else
        {
            player.Inventory.Remove(giverClass, int.MaxValue);
            string powerType = def.Properties.Powerup.Type;
            if (!string.IsNullOrEmpty(powerType))
                player.Inventory.Remove(powerType.StartsWith("Power", StringComparison.OrdinalIgnoreCase) ? powerType : "Power" + powerType, int.MaxValue);
        }
    }
}
