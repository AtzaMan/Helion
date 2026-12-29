using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Audio;
using Helion.Geometry.Vectors;
using Helion.Maps.Specials;
using Helion.Maps.Specials.ZDoom;
using Helion.Render.OpenGL.Renderers.Legacy.World.Primitives;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Util;
using Helion.Util.RandomGenerators;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Players;
using Helion.World.Physics;
using Helion.World.Sound;

namespace Helion.World.Entities.Definition.States;

public static partial class EntityActionFunctions
{
    // --- Extended ACS Action Functions ---

    private static void ZD_AcsNamedLockedExecute(Entity entity, bool isDoor)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string scriptName = args.GetString(0);
        if (string.IsNullOrEmpty(scriptName))
            return;
        uint mapNum = (uint)Math.Max(0, args.Count > 1 ? args.EvalInt(1, entity, 0) : 0);
        if (mapNum == 0)
            mapNum = (uint)WorldStatic.World.MapInfo.LevelNumber;
        uint arg1 = args.Count > 2 ? unchecked((uint)args.EvalInt(2, entity, 0)) : 0;
        uint arg2 = args.Count > 3 ? unchecked((uint)args.EvalInt(3, entity, 0)) : 0;
        int lockNum = args.Count > 4 ? args.EvalInt(4, entity, 0) : 0;

        if (lockNum > 0 && !WorldStatic.World.CanUnlock(entity, (ZDoomKeyType)lockNum, objectMessage: !isDoor))
            return;

        var threadInfo = ACS.WorldExecutor.CreateThreadInfoData(entity, null, true);
        WorldStatic.World.AcsExecutor.ScriptStart(scriptName, 0, mapNum, [arg1, arg2], threadInfo);
    }

    private static void ZD_AcsNamedSuspend(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string scriptName = args.GetString(0);
        uint mapNum = (uint)Math.Max(0, args.Count > 1 ? args.EvalInt(1, entity, 0) : 0);
        if (mapNum == 0)
            mapNum = (uint)WorldStatic.World.MapInfo.LevelNumber;
        if (!string.IsNullOrEmpty(scriptName))
            WorldStatic.World.AcsExecutor.ScriptPause(scriptName, 0, mapNum);
    }

    private static void ZD_AcsNamedTerminate(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string scriptName = args.GetString(0);
        uint mapNum = (uint)Math.Max(0, args.Count > 1 ? args.EvalInt(1, entity, 0) : 0);
        if (mapNum == 0)
            mapNum = (uint)WorldStatic.World.MapInfo.LevelNumber;
        if (!string.IsNullOrEmpty(scriptName))
            WorldStatic.World.AcsExecutor.ScriptStop(scriptName, 0, mapNum);
    }

    // --- Sound Helpers ---

    private static void ZD_ActiveSound(Entity entity)
    {
        if (!string.IsNullOrEmpty(entity.Properties.ActiveSound))
            WorldStatic.SoundManager.CreateSoundOn(entity, entity.Properties.ActiveSound, new SoundParams(entity));
    }

    private static void ZD_LoopActiveSound(Entity entity)
    {
        string? sound = entity.Properties.ActiveSound;
        if (string.IsNullOrEmpty(sound))
            return;

        if (WorldStatic.SoundManager.IsSourcePlayingSound(entity, SoundChannel.Default, sound))
            return;

        WorldStatic.SoundManager.CreateSoundOn(entity, sound,
            new SoundParams(entity, loop: true, channel: SoundChannel.Default));
    }

    private static void ZD_FLoopActiveSound(Entity entity) => ZD_LoopActiveSound(entity);

    private static void ZD_SoundVolume(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        int channel = args.EvalInt(0, entity, 4);
        float vol = (float)Math.Clamp(args.EvalDouble(1, entity, 1.0), 0.0, 1.0);
        WorldStatic.SoundManager.SetSoundVolumeBySource(entity, NormalizeChannelId(channel, stripFlags: false), vol);
    }

    private static void ZD_SoundPitch(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        int channel = args.EvalInt(0, entity, 4);
        float pitch = (float)Math.Clamp(args.EvalDouble(1, entity, 1.0), 0.05, 8.0);
        WorldStatic.SoundManager.SetSoundPitchBySource(entity, NormalizeChannelId(channel, stripFlags: false), pitch);
    }

    // --- Look / Chase Variants ---

    internal static void ZD_LookEx(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
        {
            A_Look(entity);
            return;
        }

        int flags = args.EvalInt(0, entity, 0);
        double minSeeDist = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        double maxSeeDist = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) : 0.0;
        double maxHearDist = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        double fov = args.Count > 4 ? args.EvalDouble(4, entity, 0.0) : 0.0;
        string seeLabel = args.Count > 5 ? args.GetString(5) : string.Empty;

        bool noSight = (flags & 1) != 0;   // LOF_NOSIGHTCHECK
        bool noSound = (flags & 2) != 0;   // LOF_NOSOUNDCHECK
        bool noSeeSound = (flags & 8) != 0;// LOF_NOSEESOUND
        bool fullVol = (flags & 16) != 0;  // LOF_FULLVOLSEESOUND
        bool noJump = (flags & 32) != 0;   // LOF_NOJUMP

        Entity? found = null;
        var player = WorldStatic.World.Player;

        if (!noSound && entity.Sector.SoundTarget.Get() is { } heard && !heard.IsDead() && !entity.IsFriend(heard))
        {
            double d = entity.Position.Distance(heard.Position);
            if (maxHearDist <= 0 || d <= maxHearDist)
                found = heard;
        }

        if (found == null && !noSight && player != null && !player.IsDead() && !entity.IsFriend(player))
        {
            double d = entity.Position.Distance(player.Position);
            bool distOk = (minSeeDist <= 0 || d >= minSeeDist) && (maxSeeDist <= 0 || d <= maxSeeDist);
            bool fovOk = fov <= 0 || fov >= 360.0 || (entity.ZDoomFlags & ZDoomEntityFlags.LookAllAround) != 0 ||
                Math.Abs(MathHelper.GetNormalAngle(entity.Position.Angle(player.Position) - entity.AngleRadians)) * (180.0 / Math.PI) <= fov * 0.5;
            if (distOk && fovOk && WorldStatic.World.CheckLineOfSight(entity, player))
                found = player;
        }

        if (found == null)
            return;

        entity.SetTarget(found);
        if (!noSeeSound && !string.IsNullOrEmpty(entity.Properties.SeeSound))
            PlaySoundByName(entity, entity.Properties.SeeSound, 2, 1f, fullVol ? Attenuation.None : Attenuation.Default);

        if (!noJump)
        {
            if (!string.IsNullOrEmpty(seeLabel))
                RequestStateJumpByLabel(GetActionDefinition(entity), seeLabel);
            else if (entity.Definition.SeeState != null)
                FrameState.PendingJumpFrameIndex = entity.Definition.SeeState.Value;
        }
    }

    internal static void ZD_Look2(Entity entity)
    {
        if (entity.SetNewTarget(false))
            return;
        // Idle wandering/looking behavior when no target found
        if (WorldStatic.Random.NextByte() < 30)
            entity.AngleRadians = MathHelper.GetPositiveAngle(entity.AngleRadians + (WorldStatic.Random.NextDiff() / 255.0) * MathHelper.HalfPi);
    }

    internal static void ZD_TurretLook(Entity entity)
    {
        var player = WorldStatic.World.Player;
        if (player == null || player.IsDead() || entity.IsFriend(player))
            return;
        if (WorldStatic.World.CheckLineOfSight(entity, player))
        {
            entity.SetTarget(player);
            if (entity.Definition.SeeState != null)
                FrameState.PendingJumpFrameIndex = entity.Definition.SeeState.Value;
        }
    }

    private static void ZD_FastChase(Entity entity)
    {
        var target = entity.Target();
        if (target != null && !target.IsDead() && WorldStatic.Random.NextByte() < 32 && !entity.IsFrozen())
        {
            double strafeAngle = entity.AngleRadians + ((WorldStatic.Random.NextByte() & 1) == 0 ? MathHelper.HalfPi : -MathHelper.HalfPi);
            double spd = Math.Max(4.0, entity.MonsterMovementSpeed);
            entity.Velocity.X += Math.Cos(strafeAngle) * spd * 0.5;
            entity.Velocity.Y += Math.Sin(strafeAngle) * spd * 0.5;
        }
        A_Chase(entity);
    }

    private static void ZD_ExtChase(Entity entity)
    {
        var args = GetActionArgs(entity);
        bool useMelee = args.Count == 0 || args.EvalBool(0, entity, true);
        bool useMissile = args.Count <= 1 || args.EvalBool(1, entity, true);
        bool playActive = args.Count <= 2 || args.EvalBool(2, entity, true);

        if (useMelee && useMissile && playActive)
        {
            A_Chase(entity);
            return;
        }

        if (entity.IsDisposed || entity.InChase)
            return;

        entity.InChase = true;
        try
        {
            var target = entity.Target();
            if (target == null || target.IsDead())
            {
                if (!entity.SetNewTarget(true))
                    entity.SetIdleState();
                return;
            }

            if (useMelee && entity.Definition.MeleeState != null && entity.InMeleeRange(target))
            {
                entity.Flags.SetAttacking();
                entity.PlayAttackSound();
                entity.FrameState.SetFrameIndex(entity, entity.Definition.MeleeState.Value);
                return;
            }

            if (entity.IsDisposed)
                return;

            if (useMissile && entity.MoveCount <= 0 && entity.Definition.MissileState != null && entity.CheckMissileRange())
            {
                entity.Flags.SetAttacking();
                entity.Flags.SetJustAttacked();
                entity.FrameState.SetFrameIndex(entity, entity.Definition.MissileState.Value);
                return;
            }

            if (entity.IsDisposed)
                return;

            if (playActive && WorldStatic.Random.NextByte() < 3)
                entity.PlayActiveSound();

            entity.MoveCount--;
            if (entity.MoveCount < 0 || !entity.MoveEnemy(out _))
                entity.SetNewChaseDirection();
        }
        finally
        {
            entity.InChase = false;
        }
    }

    // --- Combat, Movement & Weave Helpers ---

    private static void ZD_Weave(Entity entity)
    {
        var args = GetActionArgs(entity);
        int horzSpeed = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        int vertSpeed = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        double horzDist = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) : 0.0;
        double vertDist = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        ApplyWeave(entity, horzSpeed, vertSpeed, horzDist, vertDist);
    }

    private static void ZD_BishopMissileWeave(Entity entity) => ApplyWeave(entity, 2, 1, 2.0, 1.0);
    private static void ZD_CStaffMissileSlither(Entity entity) => ApplyWeave(entity, 3, 0, 2.0, 0.0);

    private static void ApplyWeave(Entity entity, int horzSpeed, int vertSpeed, double horzDist, double vertDist)
    {
        if (horzSpeed != 0 && horzDist != 0.0)
        {
            double wave = Math.Sin(entity.WeaveIndexXY * (MathHelper.TwoPi / 64.0)) * horzDist;
            double perpAngle = entity.AngleRadians + MathHelper.HalfPi;
            entity.Position.X += Math.Cos(perpAngle) * wave;
            entity.Position.Y += Math.Sin(perpAngle) * wave;
            entity.WeaveIndexXY = (entity.WeaveIndexXY + horzSpeed) & 63;
        }
        if (vertSpeed != 0 && vertDist != 0.0)
        {
            double waveZ = Math.Sin(entity.WeaveIndexZ * (MathHelper.TwoPi / 64.0)) * vertDist;
            entity.Position.Z += waveZ;
            entity.WeaveIndexZ = (entity.WeaveIndexZ + vertSpeed) & 63;
        }
        entity.UnlinkFromWorld();
        WorldStatic.World.Link(entity);
    }

    private static void ZD_BasicAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;
        A_FaceTarget(entity);
        var args = GetActionArgs(entity);
        int meleeDmg = args.Count > 0 ? args.EvalInt(0, entity, 10) : 10;
        string meleeSound = args.Count > 1 ? args.GetString(1) : entity.Properties.MeleeSound;
        string missileType = args.Count > 2 ? args.GetString(2) : string.Empty;
        double missileHeight = args.Count > 3 ? args.EvalDouble(3, entity, 32.0) : 32.0;

        if (entity.InMeleeRange(target))
        {
            if (!string.IsNullOrEmpty(meleeSound))
                PlaySoundByName(entity, meleeSound);
            WorldStatic.World.DamageEntity(target, entity, Math.Max(1, meleeDmg), DamageType.AlwaysApply, Thrust.Horizontal);
        }
        else if (!string.IsNullOrEmpty(missileType))
        {
            var projDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(missileType);
            if (projDef != null)
            {
                double defaultZ = entity.ProjectileAttackPos.Z - entity.Position.Z;
                WorldStatic.World.FireProjectile(entity, entity.AngleRadians, entity.PitchTo(target), 0.0, false, projDef, out _,
                    zOffset: missileHeight - defaultZ);
            }
        }
    }

    private static void ZD_BetaSkullAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;
        A_FaceTarget(entity);
        if (!string.IsNullOrEmpty(entity.Properties.AttackSound))
            PlaySoundByName(entity, entity.Properties.AttackSound);
        int dmg = ((WorldStatic.Random.NextByte() % 8) + 1) * Math.Max(1, entity.Properties.Damage.Value);
        WorldStatic.World.DamageEntity(target, entity, dmg, DamageType.Normal, Thrust.Horizontal);
    }

    private static void ZD_Burst(Entity entity)
    {
        var args = GetActionArgs(entity);
        string chunkType = args.Count > 0 ? args.GetString(0) : "IceChunk";
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(chunkType)
                  ?? WorldStatic.EntityManager.DefinitionComposer.GetByName("IceChunk");
        if (def != null)
        {
            int count = Math.Clamp((int)(entity.Radius * entity.Height / 128.0), 4, 24);
            for (int i = 0; i < count; i++)
            {
                double ox = (WorldStatic.Random.NextDiff() / 255.0) * entity.Radius;
                double oy = (WorldStatic.Random.NextDiff() / 255.0) * entity.Radius;
                double oz = (WorldStatic.Random.NextByte() / 255.0) * entity.Height;
                var chunk = WorldStatic.EntityManager.Create(def, entity.Position + new Vec3D(ox, oy, oz), 0, WorldStatic.Random.NextAngle(), 0, default);
                if (chunk != null)
                {
                    chunk.Velocity = new Vec3D(
                        (WorldStatic.Random.NextDiff() / 128.0) * 3.0,
                        (WorldStatic.Random.NextDiff() / 128.0) * 3.0,
                        2.0 + (WorldStatic.Random.NextByte() / 64.0));
                }
            }
        }
        WorldStatic.EntityManager.Destroy(entity);
    }

    private static void ZD_CentaurDefend(Entity entity)
    {
        A_FaceTarget(entity);
        if (entity.Target() != null && entity.InMeleeRange(entity.Target()!) && entity.Definition.MeleeState != null)
            FrameState.PendingJumpFrameIndex = entity.Definition.MeleeState.Value;
    }

    private static void ZD_DualPainAttack(Entity entity)
    {
        var args = GetActionArgs(entity);
        string spawnType = args.Count > 0 ? args.GetString(0) : "LostSoul";
        var spawnDef = WorldStatic.EntityManager.DefinitionComposer.GetByName(spawnType) ?? WorldStatic.LostSoul;
        if (spawnDef == null)
            return;
        A_FaceTarget(entity);
        SpawnPainSoul(entity, spawnDef, entity.AngleRadians + MathHelper.QuarterPi);
        SpawnPainSoul(entity, spawnDef, entity.AngleRadians - MathHelper.QuarterPi);
    }

    private static void SpawnPainSoul(Entity entity, EntityDefinition spawnDef, double angle)
    {
        var pos = entity.Position + new Vec3D(Math.Cos(angle) * (entity.Radius + spawnDef.Properties.Radius + 4),
            Math.Sin(angle) * (entity.Radius + spawnDef.Properties.Radius + 4), 8.0);
        var soul = WorldStatic.EntityManager.Create(spawnDef, pos, 0, angle, 0, default);
        if (soul == null)
            return;
        soul.SetFriendlyFlag(entity.Flags.Friendly());
        soul.SetCountKillFlag(false);
        soul.SetTarget(entity.Target());
        A_SkullAttack(soul);
    }

    private static void ZD_FaceMovementDirection(Entity entity)
    {
        var args = GetActionArgs(entity);
        double offsetDeg = args.Count > 0 ? args.EvalDouble(0, entity, 0.0) : 0.0;
        if (entity.Velocity.XY.LengthSquared() > 1e-6)
            entity.AngleRadians = MathHelper.GetPositiveAngle(Math.Atan2(entity.Velocity.Y, entity.Velocity.X) + offsetDeg * DegToRad);
    }

    private static void ZD_FireAssaultGun(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;
        if (player.Weapon != null && !player.CheckAmmo())
            return;
        ConsumeWeaponAmmoIfRequested(player, true);
        double spread = player.Refire ? 5.6 * DegToRad : 0.0;
        double ang = player.AngleRadians + (WorldStatic.Random.NextDiff() / 255.0) * spread;
        int dmg = 4 * ((WorldStatic.Random.NextByte() % 3) + 1);
        WorldStatic.World.FireHitscan(player, ang, player.PitchRadians, Constants.EntityShootDistance, dmg);
    }

    private static void ZD_FireOldBFG(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;
        var plasmaDef = WorldStatic.EntityManager.DefinitionComposer.GetByName("PlasmaBall1")
            ?? WorldStatic.EntityManager.DefinitionComposer.GetByName("PlasmaBall");
        if (plasmaDef == null)
            return;
        ConsumeWeaponAmmoIfRequested(player, true);
        for (int i = 0; i < 2; i++)
        {
            double angOff = (WorldStatic.Random.NextDiff() / 255.0) * 45.0 * DegToRad;
            double pitchOff = (WorldStatic.Random.NextDiff() / 255.0) * 20.0 * DegToRad;
            WorldStatic.World.FireProjectile(player, player.AngleRadians, player.PitchRadians, Constants.EntityShootDistance, false, plasmaDef, out _,
                addAngle: angOff, addPitch: pitchOff);
        }
    }

    private static void ZD_FireSTGrenade(Entity entity)
    {
        var player = entity.PlayerObj;
        if (player == null)
            return;
        var args = GetActionArgs(entity);
        string type = args.Count > 0 ? args.GetString(0) : "Grenade";
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(type);
        if (def == null)
            return;
        ConsumeWeaponAmmoIfRequested(player, true);
        var proj = WorldStatic.World.FireProjectile(player, player.AngleRadians, player.PitchRadians, Constants.EntityShootDistance, false, def, out _);
        if (proj != null)
            proj.Velocity.Z += 4.0;
    }

    private static void ZD_ThrowGrenade(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string type = args.GetString(0);
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(type);
        if (def == null)
            return;
        double zHeight = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        double xyVel = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) : 0.0;
        double zVel = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        bool useAmmo = args.Count <= 4 || args.EvalBool(4, entity, true);

        if (entity.PlayerObj is { } p && useAmmo)
        {
            if (!p.CheckAmmo())
                return;
            ConsumeWeaponAmmoIfRequested(p, true);
        }

        var pos = entity.Position + new Vec3D(0, 0, Math.Max(8.0, 32.0 + zHeight));
        var gren = WorldStatic.EntityManager.Create(def, pos, 0, entity.AngleRadians, 0, default);
        if (gren == null)
            return;
        gren.SetOwner(entity);
        gren.SetFriendlyFlag(entity.Flags.Friendly());
        double spd = xyVel != 0.0 ? xyVel : Math.Max(8.0, def.Properties.MissileMovementSpeed);
        double pitch = entity.PlayerObj != null ? entity.PlayerObj.PitchRadians : entity.PitchRadians;
        double cosPitch = Math.Cos(pitch);
        gren.Velocity = new Vec3D(
            Math.Cos(entity.AngleRadians) * cosPitch * spd,
            Math.Sin(entity.AngleRadians) * cosPitch * spd,
            Math.Sin(pitch) * spd + zVel);
        gren.PitchRadians = pitch;
        gren.PrevPitchRadians = pitch;
    }

    private static void ZD_TossGib(Entity entity)
    {
        var args = GetActionArgs(entity);
        string gibName = args.Count > 0 ? args.GetString(0) : "Meat";
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(gibName)
                  ?? WorldStatic.EntityManager.DefinitionComposer.GetByName("Meat");
        if (def == null)
            return;
        var gib = WorldStatic.EntityManager.Create(def, entity.Position + new Vec3D(0, 0, 24), 0, WorldStatic.Random.NextAngle(), 0, default);
        if (gib != null)
        {
            double ang = WorldStatic.Random.NextAngle();
            double spd = 2.0 + (WorldStatic.Random.NextByte() & 7);
            gib.Velocity = new Vec3D(Math.Cos(ang) * spd, Math.Sin(ang) * spd, 4.0 + (WorldStatic.Random.NextByte() & 7));
        }
    }

    private static void ZD_Tracer2(Entity entity)
    {
        var tracer = entity.Tracer();
        if (tracer == null || tracer.IsDisposed || tracer.IsDead())
            return;
        double targetAngle = entity.Position.Angle(tracer.Position);
        double diff = MathHelper.GetNormalAngle(targetAngle - entity.AngleRadians);
        double maxTurn = 16.875 * DegToRad;
        entity.AngleRadians = MathHelper.GetPositiveAngle(entity.AngleRadians + Math.Clamp(diff, -maxTurn, maxTurn));
        double spd = Math.Max(entity.Properties.MissileMovementSpeed, entity.Velocity.XY.Length());
        entity.Velocity.X = Math.Cos(entity.AngleRadians) * spd;
        entity.Velocity.Y = Math.Sin(entity.AngleRadians) * spd;
        double distXY = Math.Max(1.0, entity.Position.XY.Distance(tracer.Position.XY));
        double dz = (tracer.Position.Z + 40.0) - entity.Position.Z;
        entity.Velocity.Z = Math.Clamp(dz / (distXY / Math.Max(1.0, spd)), -spd * 0.5, spd * 0.5);
    }

    private static void ZD_M_Saw(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;
        A_FaceTarget(entity);
        var args = GetActionArgs(entity);
        string fullSound = args.Count > 0 && !string.IsNullOrEmpty(args.GetString(0)) ? args.GetString(0) : "weapons/sawfull";
        string hitSound = args.Count > 1 && !string.IsNullOrEmpty(args.GetString(1)) ? args.GetString(1) : "weapons/sawhit";
        int baseDmg = args.Count > 2 ? args.EvalInt(2, entity, 2) : 2;
        string puffName = args.Count > 3 ? args.GetString(3) : string.Empty;
        double range = args.Count > 4 && args.EvalDouble(4, entity, 0.0) > 0 ? args.EvalDouble(4, entity, Constants.EntityMeleeDistance) : Constants.EntityMeleeDistance;

        int dmg = baseDmg * ((WorldStatic.Random.NextByte() % 10) + 1);
        var hit = WorldStatic.World.FireHitscan(entity, entity.AngleRadians, entity.PitchTo(target), range, Math.Max(1, dmg),
            customPuff: ResolveOptionalPuff(puffName));
        PlaySoundByName(entity, hit != null ? hitSound : fullSound);
    }

    private static void ZD_WolfAttack(Entity entity)
    {
        var target = entity.Target();
        if (target == null)
            return;
        A_FaceTarget(entity);
        var args = GetActionArgs(entity);
        int flags = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        string sound = args.Count > 1 && !string.IsNullOrEmpty(args.GetString(1)) ? args.GetString(1) : "weapons/pistol";
        double snipe = args.Count > 2 ? args.EvalDouble(2, entity, 1.0) : 1.0;
        int maxDmg = args.Count > 3 ? args.EvalInt(3, entity, 64) : 64;
        double blockSize = args.Count > 4 ? args.EvalDouble(4, entity, 128.0) : 128.0;
        string puffName = args.Count > 6 ? args.GetString(6) : string.Empty;

        PlaySoundByName(entity, sound);
        double dist = entity.Position.Distance(target.Position);
        double blocks = Math.Max(1.0, (dist / Math.Max(1.0, blockSize)) * Math.Max(0.1, snipe));
        int dmg = (flags & 1) != 0 ? maxDmg : Math.Max(1, (int)(WorldStatic.Random.NextByte() % Math.Max(1, maxDmg) / blocks));
        WorldStatic.World.FireHitscan(entity, entity.AngleRadians, entity.PitchTo(target), Constants.EntityShootDistance, dmg,
            customPuff: ResolveOptionalPuff(puffName));
    }

    private static void ZD_SentinelBob(Entity entity)
    {
        double floorZ = entity.HighestFloorZ;
        double ceilingZ = entity.LowestCeilingZ;
        double desired = Math.Clamp(floorZ + 48.0, floorZ + 8.0, ceilingZ - entity.Height - 8.0);
        entity.Velocity.Z = Math.Clamp((desired - entity.Position.Z) * 0.1, -2.0, 2.0);
    }

    private static void ZD_SentinelRefire(Entity entity)
    {
        var target = entity.Target();
        if (target == null || target.IsDead() || !WorldStatic.World.CheckLineOfSight(entity, target) || WorldStatic.Random.NextByte() < 30)
        {
            if (entity.Definition.SeeState != null)
                FrameState.PendingJumpFrameIndex = entity.Definition.SeeState.Value;
        }
    }

    private static void ZD_Blast(Entity entity)
    {
        var args = GetActionArgs(entity);
        int flags = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        double strength = args.Count > 1 ? args.EvalDouble(1, entity, 255.0) : 255.0;
        double radius = args.Count > 2 ? args.EvalDouble(2, entity, 255.0) : 255.0;
        double speed = args.Count > 3 ? args.EvalDouble(3, entity, 20.0) : 20.0;
        string effectName = args.Count > 4 ? args.GetString(4) : string.Empty;
        string sound = args.Count > 5 ? args.GetString(5) : string.Empty;

        if (!string.IsNullOrEmpty(sound))
            PlaySoundByName(entity, sound);

        bool affectBosses = (flags & 4) != 0;
        bool noImpactDmg = (flags & 8) != 0;
        double radSq = radius * radius;
        var effectDef = !string.IsNullOrEmpty(effectName) ? WorldStatic.EntityManager.DefinitionComposer.GetByName(effectName) : null;

        var world = WorldStatic.World;
        var bm = world.Blockmap;
        var entities = WorldStatic.DataCache.Entities;
        var targets = WorldStatic.DataCache.GetEntityList();
        try
        {
            var it = bm.CreateBoxIteration(entity.Position.X, entity.Position.Y, radius);
            int checkCounter = ++WorldStatic.CheckCounter;
            for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
            {
                int rowOffset = by * it.Width;
                for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
                {
                    ref var block = ref bm.Entities[rowOffset + bx];
                    var indices = block.EntityIndices;
                    for (int i = block.EntityIndicesLength - 1; i >= 0; i--)
                    {
                        var other = entities[indices[i]];
                        if (other.BlockmapCount == checkCounter)
                            continue;
                        other.BlockmapCount = checkCounter;
                        if (other.IsDisposed || ReferenceEquals(other, entity) || other.IsDead())
                            continue;
                        if (other.Flags.Boss() && !affectBosses)
                            continue;
                        if (!other.Flags.Shootable() && !other.Flags.Missile())
                            continue;
                        if (entity.Position.XY.DistanceSquared(other.Position.XY) > radSq)
                            continue;
                        targets.Add(other);
                    }
                }
            }

            for (int i = 0; i < targets.Length; i++)
            {
                var other = targets.Data[i];
                if (other.IsDisposed || other.IsDead())
                    continue;
                double ang = entity.Position.Angle(other.Position);
                double scale = strength / Math.Max(1.0, other.EffectiveMass) * 0.5;
                other.Velocity.X += Math.Cos(ang) * speed * Math.Clamp(scale, 0.2, 2.0);
                other.Velocity.Y += Math.Sin(ang) * speed * Math.Clamp(scale, 0.2, 2.0);
                other.Velocity.Z += 4.0;
                if (!noImpactDmg && other.Flags.Shootable())
                    world.DamageEntity(other, entity, 5, DamageType.Normal, Thrust.None);
                if (effectDef != null)
                    WorldStatic.EntityManager.Create(effectDef, other.CenterPoint, 0, ang, 0, default);
            }
        }
        finally
        {
            WorldStatic.DataCache.FreeEntityList(targets);
        }
    }

    private static void ZD_LineAttack(Entity entity)
    {
        var args = GetActionArgs(entity);
        double ang = args.Count > 0 ? args.EvalDouble(0, entity, 0.0) * DegToRad : entity.AngleRadians;
        double defaultDist = entity.PlayerObj != null ? Constants.ZDoomPlayerShootDistance : Constants.EntityShootDistance;
        double dist = args.Count > 1 && args.EvalDouble(1, entity, 0.0) > 0
            ? args.EvalDouble(1, entity, defaultDist)
            : defaultDist;
        double pitch = args.Count > 2 ? -args.EvalDouble(2, entity, 0.0) * DegToRad : entity.PitchRadians;
        int dmg = args.Count > 3 ? args.EvalInt(3, entity, 0) : 0;
        string dmgType = args.Count > 4 ? args.GetString(4) : string.Empty;
        string puffName = args.Count > 5 ? args.GetString(5) : string.Empty;
        int flags = args.Count > 6 ? args.EvalInt(6, entity, 0) : 0;
        double ofsZ = args.Count > 7 ? args.EvalDouble(7, entity, 0.0) : 0.0;
        double ofsXY = args.Count > 8 ? args.EvalDouble(8, entity, 0.0) : 0.0;

        bool noRandomPuffZ = (flags & 1) != 0;
        WorldStatic.World.FireHitscan(entity, ang, pitch, dist, Math.Max(0, dmg),
            customPuff: ResolveOptionalPuff(puffName), noRandomPuffZ: noRandomPuffZ,
            customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType,
            spawnOffsetXY: ofsXY, spawnOffsetZ: ofsZ);
    }

    // --- Freeze & Ice Deaths ---

    private static void ZD_FreezeDeath(Entity entity)
    {
        entity.Flags.SetSolid(true);
        entity.Flags.SetNoGravity(false);
        entity.Flags.SetCorpse(true);
        entity.IsIceCorpse = true;
        entity.Flags.ClearShootable();
        entity.SyncBlockmapPhysicsState();
        entity.Velocity.X *= 0.25;
        entity.Velocity.Y *= 0.25;
        entity.ScriptShadeColor = 0x60A8FF;
        PlaySoundByName(entity, "misc/freeze");
    }

    private static void ZD_GenericFreezeDeath(Entity entity) => ZD_FreezeDeath(entity);

    private static void ZD_FreezeDeathChunks(Entity entity)
    {
        PlaySoundByName(entity, "misc/icebreak");
        ZD_Burst(entity);
    }

    private static void ZD_IceGuyDie(Entity entity)
    {
        entity.Velocity = Vec3D.Zero;
        ZD_FreezeDeathChunks(entity);
    }

    private static void ZD_SkullPop(Entity entity)
    {
        var args = GetActionArgs(entity);
        string type = args.Count > 0 ? args.GetString(0) : "BloodySkull";
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(type);
        if (def != null)
        {
            var skull = WorldStatic.EntityManager.Create(def, entity.Position + new Vec3D(0, 0, entity.Height), 0, entity.AngleRadians, 0, default);
            if (skull != null)
            {
                skull.Velocity = new Vec3D(
                    (WorldStatic.Random.NextDiff() / 128.0) * 2.0,
                    (WorldStatic.Random.NextDiff() / 128.0) * 2.0,
                    5.0 + (WorldStatic.Random.NextByte() / 64.0));
            }
        }
    }

    private static void ZD_GetHurt(Entity entity)
    {
        entity.Health -= 1;
        if (entity.Health <= 0)
            entity.Kill(null);
    }

    private static void ZD_KlaxonBlare(Entity entity)
    {
        PlaySoundByName(entity, "misc/alarm", 2, 1f, Attenuation.None);
        WorldStatic.World.NoiseAlert(entity, entity);
    }

    // --- Conditional Jumps & Checks ---

    private static void ZD_CheckBlock(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        int flags = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        int ptr = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        double xofs = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        double yofs = args.Count > 4 ? args.EvalDouble(4, entity, 0.0) : 0.0;
        double zofs = args.Count > 5 ? args.EvalDouble(5, entity, 0.0) : 0.0;
        Entity? check = ResolveDecoratePointer(entity, ptr);
        if (check == null || check.IsDisposed)
            return;

        const int CbfNoLines = 1;
        const int CbfSetTarget = 2;
        const int CbfSetMaster = 4;
        const int CbfSetTracer = 8;
        const int CbfSetOnPtr = 16;
        const int CbfDropoff = 32;
        const int CbfNoActors = 64;
        const int CbfAbsoluteAngle = 128;
        const int CbfAbsolutePos = 256;
        const int CbfReplaceTarget = 512;
        const int CbfReplaceMaster = 1024;
        const int CbfReplaceTracer = 2048;

        Vec3D pos;
        if ((flags & CbfAbsolutePos) != 0)
        {
            pos = new Vec3D(xofs, yofs, zofs);
        }
        else if ((flags & CbfAbsoluteAngle) != 0)
        {
            pos = new Vec3D(check.Position.X + xofs, check.Position.Y + yofs, check.Position.Z + zofs);
        }
        else
        {
            double ca = Math.Cos(check.AngleRadians), sa = Math.Sin(check.AngleRadians);
            pos = new Vec3D(check.Position.X + ca * xofs + sa * yofs, check.Position.Y + sa * xofs - ca * yofs, check.Position.Z + zofs);
        }

        bool checkActors = (flags & CbfNoActors) == 0;
        bool checkLines = (flags & CbfNoLines) == 0;
        bool checkDropoff = (flags & CbfDropoff) != 0;

        if (WorldStatic.World.IsPositionBlocked(check, pos, checkActors, checkLines, checkDropoff, out Entity? blockingEntity))
        {
            if (blockingEntity != null)
            {
                Entity receiver = (flags & CbfSetOnPtr) != 0 ? check : entity;
                if ((flags & CbfSetTarget) != 0 && ((flags & CbfReplaceTarget) != 0 || receiver.Target() == null))
                    receiver.SetTarget(blockingEntity);
                if ((flags & CbfSetMaster) != 0 && ((flags & CbfReplaceMaster) != 0 || receiver.Master() == null))
                    receiver.SetMaster(blockingEntity);
                if ((flags & CbfSetTracer) != 0 && ((flags & CbfReplaceTracer) != 0 || receiver.Tracer() == null))
                    receiver.SetTracer(blockingEntity);
            }
            RequestStateJump(entity, args, 0);
        }
    }

    private static void ZD_CheckForReload(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        int counter = Math.Max(1, args.EvalInt(0, entity, 1));
        bool dontIncrement = args.Count > 2 && args.EvalBool(2, entity, false);
        if (!dontIncrement)
            entity.WeaponReloadCounter++;
        if (entity.WeaponReloadCounter >= counter)
            entity.WeaponReloadCounter = 0;
        else
            RequestStateJump(entity, args, 1);
    }

    private static void ZD_ResetReloadCounter(Entity entity) => entity.WeaponReloadCounter = 0;

    private static void ZD_CheckForResurrection(Entity entity)
    {
        var args = GetActionArgs(entity);
        string stateLabel = args.Count > 0 ? args.GetString(0) : "Heal";
        string sound = args.Count > 1 ? args.GetString(1) : "vile/raise";
        EntityFrame? healFrame = null;
        if (!string.IsNullOrEmpty(stateLabel) && entity.Definition.States.Labels.TryGetValue(stateLabel, out int idx) &&
            idx >= 0 && idx < WorldStatic.Frames.Count)
            healFrame = WorldStatic.Frames[idx];
        healFrame ??= entity.Definition.HealFrame ?? WorldStatic.World.ArchiveCollection.EntityFrameTable.GetVileHealFrame();
        if (healFrame != null)
            WorldStatic.World.HealChase(entity, healFrame, sound);
    }

    private static void ZD_CheckLOF(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        int flags = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        double range = args.Count > 2 && args.EvalDouble(2, entity, 0.0) > 0
            ? args.EvalDouble(2, entity, Constants.EntityShootDistance)
            : Constants.EntityShootDistance;
        double minRange = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        double angOfs = args.Count > 4 ? args.EvalDouble(4, entity, 0.0) * DegToRad : 0.0;
        double pitchOfs = args.Count > 5 ? -args.EvalDouble(5, entity, 0.0) * DegToRad : 0.0;

        bool jumpEnemy = (flags & 4) != 0 || (flags & (4 | 8 | 16 | 32 | 0x200000)) == 0;
        bool jumpFriend = (flags & 8) != 0;
        bool jumpObject = (flags & 16) != 0;
        bool jumpOnMiss = (flags & 0x200000) != 0;

        double ang = entity.AngleRadians + angOfs;
        double pitch = (entity.Target() != null && (flags & 1) == 0 ? entity.PitchTo(entity.Target()!) : entity.PitchRadians) + pitchOfs;
        var hit = WorldStatic.World.FireHitscan(entity, ang, pitch, range, Constants.HitscanTestDamage);
        if (hit == null)
        {
            if (jumpOnMiss)
                RequestStateJump(entity, args, 0);
            return;
        }
        if (minRange > 0 && entity.Position.Distance(hit.Position) < minRange)
            return;
        bool isFriend = entity.IsFriend(hit);
        bool isEnemy = (hit.Flags.IsMonster() || hit.IsPlayer) && !isFriend;
        bool isObj = !hit.Flags.IsMonster() && !hit.IsPlayer;
        if ((isEnemy && jumpEnemy) || (isFriend && jumpFriend) || (isObj && jumpObject))
            RequestStateJump(entity, args, 0);
    }

    private static void ZD_CheckPlayerDone(Entity entity)
    {
        if (entity.PlayerObj == null)
            WorldStatic.EntityManager.Destroy(entity);
    }

    private static void ZD_CheckSightOrRange(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        double dist = args.EvalDouble(0, entity, 0.0);
        var player = WorldStatic.World.Player;
        if (player == null || player.IsDisposed ||
            entity.Position.Distance(player.Position) > dist ||
            !WorldStatic.World.CheckLineOfSight(entity, player))
        {
            RequestStateJump(entity, args, 1);
        }
    }

    private static void ZD_CheckSpecies(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        string species = args.GetString(1);
        int ptr = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        Entity? other = ResolveDecoratePointer(entity, ptr);
        if (other == null || other.IsDisposed)
            return;
        string otherSpecies = other.ScriptSpecies ?? other.Properties.Species ?? other.Definition.Name;
        if (otherSpecies.Equals(species, StringComparison.OrdinalIgnoreCase))
            RequestStateJump(entity, args, 0);
    }

    private static void ZD_CheckTerrain(Entity entity)
    {
        if (!entity.OnGround)
            return;

        if ((WorldStatic.World is WorldBase wb && wb.TriggerTerrainSplash(entity, entity.Sector, entity.Position.Z)) ||
            entity.Sector.DamageAmount > 0)
        {
            var args = GetActionArgs(entity);
            if (args.Count > 0)
                RequestStateJump(entity, args, 0);
        }
    }

    private static void ZD_JumpIfArmorType(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        var player = ResolveActionPlayer(entity);
        if (player == null || player.Armor <= 0 || player.ArmorDefinition == null)
            return;
        string armorType = args.GetString(0);
        int minAmount = args.Count > 2 ? args.EvalInt(2, entity, 1) : 1;
        if (player.Armor >= minAmount &&
            (player.ArmorDefinition.Name.Equals(armorType, StringComparison.OrdinalIgnoreCase) ||
             player.ArmorDefinition.IsType(armorType)))
        {
            RequestStateJump(entity, args, 1);
        }
    }

    private static void ZD_JumpIfHigherOrLower(Entity entity)
    {
        var args = GetActionArgs(entity);
        var target = entity.Target();
        if (target == null || target.IsDisposed)
            return;
        double highMargin = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) : 0.0;
        double lowMargin = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        if (target.Position.Z > entity.Position.Z + entity.Height + highMargin && args.Count > 0)
            RequestStateJump(entity, args, 0);
        else if (target.Position.Z + target.Height < entity.Position.Z - lowMargin && args.Count > 1)
            RequestStateJump(entity, args, 1);
    }

    internal static bool EvalJumpIfInTargetLOS(Entity entity, double fov, int flags, double maxDist, double closeDist)
    {
        Entity? target;
        if ((flags & 64) != 0) // JLOSF_CHECKMASTER
        {
            target = entity.Master();
        }
        else if (entity.Flags.Missile() && (flags & 1) != 0) // JLOSF_PROJECTILE
        {
            target = (entity.ZDoomFlags & ZDoomEntityFlags.SeekerMissile) != 0 ? entity.Tracer() : null;
        }
        else
        {
            target = entity.Target();
        }

        if (target == null || target.IsDisposed)
            return false;

        if ((flags & 32) != 0 && target.IsDead()) // JLOSF_DEADNOJUMP
            return false;

        double distance = entity.Position.Distance(target.Position);
        if (maxDist > 0 && distance > maxDist)
            return false;

        bool doCheckSight = (flags & 2) == 0; // JLOSF_NOSIGHT
        if (closeDist > 0 && distance < closeDist)
        {
            if ((flags & 16) != 0) // JLOSF_CLOSENOJUMP
                return false;
            if ((flags & 4) != 0) // JLOSF_CLOSENOFOV
                fov = 0.0;
            if ((flags & 8) != 0) // JLOSF_CLOSENOSIGHT
                doCheckSight = false;
        }

        if (fov > 0 && fov < 360.0)
        {
            double angTo = target.Position.Angle(entity.Position);
            double diff = Math.Abs(Helion.ZScript.Runtime.ZScriptMath.DeltaAngleRadians(target.AngleRadians, angTo)) * (180.0 / Math.PI);
            bool inFov = diff <= fov * 0.5;
            bool flip = (flags & 256) != 0; // JLOSF_FLIPFOV
            if (flip ? inFov : !inFov)
                return false;
        }

        if (doCheckSight && !WorldStatic.World.CheckLineOfSight(target, entity))
            return false;

        return true;
    }

    private static void ZD_JumpIfInTargetLOS(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        double fov = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        double maxDist = args.Count > 3 ? args.EvalDouble(3, entity, 0.0) : 0.0;
        double closeDist = args.Count > 4 ? args.EvalDouble(4, entity, 0.0) : 0.0;
        if (EvalJumpIfInTargetLOS(entity, fov, flags, maxDist, closeDist))
            RequestStateJump(entity, args, 0);
    }

    private static void ZD_PlayerSkinCheck(Entity entity)
    {
        // Only jump if a custom player skin is active (default skin: no-op)
    }

    // --- Family / Pointer Batch Operations (Children / Siblings / Master / Tracer) ---

    private static List<Entity> EnumerateChildren(Entity master, string filterType)
    {
        var list = new List<Entity>(4);
        for (var e = master.MasterChildHead; e != null; e = e.MasterChildNext)
        {
            if (e.IsDisposed || !ReferenceEquals(e.Master(), master))
                continue;
            if (!string.IsNullOrEmpty(filterType) && !e.Definition.IsType(filterType))
                continue;
            list.Add(e);
        }
        return list;
    }

    private static List<Entity> EnumerateSiblings(Entity self, string filterType)
    {
        var list = new List<Entity>(4);
        var master = self.Master();
        if (master == null)
            return list;
        for (var e = master.MasterChildHead; e != null; e = e.MasterChildNext)
        {
            if (e.IsDisposed || ReferenceEquals(e, self) || !ReferenceEquals(e.Master(), master))
                continue;
            if (!string.IsNullOrEmpty(filterType) && !e.Definition.IsType(filterType))
                continue;
            list.Add(e);
        }
        return list;
    }

    private static void ZD_DamageChildren(Entity entity)
    {
        var args = GetActionArgs(entity);
        int dmg = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        string dmgType = args.Count > 1 ? args.GetString(1) : string.Empty;
        foreach (var child in EnumerateChildren(entity, string.Empty))
            WorldStatic.World.DamageEntity(child, entity, dmg, DamageType.AlwaysApply, Thrust.None, customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType);
    }

    private static void ZD_DamageMaster(Entity entity)
    {
        var master = entity.Master();
        if (master == null || master.IsDisposed) return;
        var args = GetActionArgs(entity);
        int dmg = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        string dmgType = args.Count > 1 ? args.GetString(1) : string.Empty;
        WorldStatic.World.DamageEntity(master, entity, dmg, DamageType.AlwaysApply, Thrust.None, customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType);
    }

    private static void ZD_DamageSiblings(Entity entity)
    {
        var args = GetActionArgs(entity);
        int dmg = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        string dmgType = args.Count > 1 ? args.GetString(1) : string.Empty;
        foreach (var sib in EnumerateSiblings(entity, string.Empty))
            WorldStatic.World.DamageEntity(sib, entity, dmg, DamageType.AlwaysApply, Thrust.None, customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType);
    }

    private static void ZD_DamageTracer(Entity entity)
    {
        var tracer = entity.Tracer();
        if (tracer == null || tracer.IsDisposed) return;
        var args = GetActionArgs(entity);
        int dmg = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        string dmgType = args.Count > 1 ? args.GetString(1) : string.Empty;
        WorldStatic.World.DamageEntity(tracer, entity, dmg, DamageType.AlwaysApply, Thrust.None, customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType);
    }

    private static void ZD_GiveToChildren(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0) return;
        string item = args.GetString(0);
        int amt = args.Count > 1 ? args.EvalInt(1, entity, 1) : 1;
        foreach (var child in EnumerateChildren(entity, string.Empty))
            GiveActorInventory(child, item, amt);
    }

    private static void ZD_GiveToSiblings(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0) return;
        string item = args.GetString(0);
        int amt = args.Count > 1 ? args.EvalInt(1, entity, 1) : 1;
        foreach (var sib in EnumerateSiblings(entity, string.Empty))
            GiveActorInventory(sib, item, amt);
    }

    private static void ZD_TakeFromChildren(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0) return;
        string item = args.GetString(0);
        int amt = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        foreach (var child in EnumerateChildren(entity, string.Empty))
            TakeActorInventory(child, item, amt);
    }

    private static void ZD_TakeFromSiblings(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0) return;
        string item = args.GetString(0);
        int amt = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        foreach (var sib in EnumerateSiblings(entity, string.Empty))
            TakeActorInventory(sib, item, amt);
    }

    private static void ZD_KillChildren(Entity entity)
    {
        var args = GetActionArgs(entity);
        string filter = args.Count > 2 ? args.GetString(2) : string.Empty;
        foreach (var child in EnumerateChildren(entity, filter))
            if (!child.IsDead()) child.Kill(entity);
    }

    private static void ZD_KillMaster(Entity entity)
    {
        var master = entity.Master();
        if (master != null && !master.IsDisposed && !master.IsDead())
            master.Kill(entity);
    }

    private static void ZD_KillSiblings(Entity entity)
    {
        var args = GetActionArgs(entity);
        string filter = args.Count > 2 ? args.GetString(2) : string.Empty;
        foreach (var sib in EnumerateSiblings(entity, filter))
            if (!sib.IsDead()) sib.Kill(entity);
    }

    private static void ZD_KillTracer(Entity entity)
    {
        var tracer = entity.Tracer();
        if (tracer != null && !tracer.IsDisposed && !tracer.IsDead())
            tracer.Kill(entity);
    }

    private static void RaiseActorEntity(Entity target)
    {
        if (target.IsDisposed || !target.IsDead() || target.IsPlayer)
            return;
        if (target.Definition.RaiseState == null)
            return;
        target.SetRaiseState(restoreFlags: true);
    }

    private static void ZD_RaiseChildren(Entity entity)
    {
        foreach (var child in EnumerateChildren(entity, string.Empty))
            RaiseActorEntity(child);
    }

    private static void ZD_RaiseMaster(Entity entity)
    {
        if (entity.Master() is { } master)
            RaiseActorEntity(master);
    }

    private static void ZD_RaiseSelf(Entity entity) => RaiseActorEntity(entity);

    private static void ZD_RaiseSiblings(Entity entity)
    {
        foreach (var sib in EnumerateSiblings(entity, string.Empty))
            RaiseActorEntity(sib);
    }

    private static void ZD_RemoveChildren(Entity entity)
    {
        var args = GetActionArgs(entity);
        bool all = args.Count > 0 && args.EvalBool(0, entity, false);
        int flags = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        string filter = args.Count > 2 ? args.GetString(2) : string.Empty;
        bool aliveOnly = (flags & 1) != 0;
        bool deadOnly = (flags & 2) != 0;
        foreach (var child in EnumerateChildren(entity, filter))
        {
            if (child.IsPlayer) continue;
            if (!all && !child.Flags.IsMonster()) continue;
            if (aliveOnly && child.IsDead()) continue;
            if (deadOnly && !child.IsDead()) continue;
            WorldStatic.EntityManager.Destroy(child);
        }
    }

    private static void ZD_RemoveMaster(Entity entity)
    {
        if (entity.Master() is { } m && !m.IsDisposed && !m.IsPlayer)
            WorldStatic.EntityManager.Destroy(m);
    }

    private static void ZD_RemoveSiblings(Entity entity)
    {
        var args = GetActionArgs(entity);
        bool all = args.Count > 0 && args.EvalBool(0, entity, false);
        string filter = args.Count > 2 ? args.GetString(2) : string.Empty;
        foreach (var sib in EnumerateSiblings(entity, filter))
        {
            if (sib.IsPlayer) continue;
            if (!all && !sib.Flags.IsMonster()) continue;
            WorldStatic.EntityManager.Destroy(sib);
        }
    }

    private static void ZD_RemoveTracer(Entity entity)
    {
        if (entity.Tracer() is { } t && !t.IsDisposed && !t.IsPlayer)
            WorldStatic.EntityManager.Destroy(t);
    }

    // --- Miscellaneous Actor State / Flag / Visual / World Actions ---

    private static void ZD_ChangeCountFlags(Entity entity)
    {
        var args = GetActionArgs(entity);
        int kill = args.Count > 0 ? args.EvalInt(0, entity, -1) : -1;
        int item = args.Count > 1 ? args.EvalInt(1, entity, -1) : -1;
        if (kill >= 0) entity.SetCountKillFlag(kill != 0);
        if (item >= 0) entity.SetCountItemFlag(item != 0);
    }

    private static void ZD_ClearLastHeard(Entity entity) => entity.Sector.SoundTarget = WeakEntity.Default;
    private static void ZD_ClearSoundTarget(Entity entity) => entity.Sector.SoundTarget = WeakEntity.Default;
    private static void ZD_ClearReFire(Entity entity)
    {
        if (entity.PlayerObj != null)
            entity.PlayerObj.Refire = false;
    }

    private static void ZD_ClearShadow(Entity entity)
    {
        entity.Flags.ClearShadow();
        entity.RenderStyle = RenderStyle.Normal;
        entity.Alpha = 1f;
    }

    private static void ZD_SetShadow(Entity entity)
    {
        entity.Flags.SetShadow();
        entity.RenderStyle = RenderStyle.Fuzzy;
        entity.Alpha = 0.25f;
    }

    private static void ZD_CopyFriendliness(Entity entity)
    {
        var args = GetActionArgs(entity);
        int ptr = args.Count > 0 ? args.EvalInt(0, entity, 4) : 4; // AAPTR_MASTER default
        Entity? src = ResolveDecoratePointer(entity, ptr);
        if (src != null && !src.IsDisposed)
            entity.SetFriendlyFlag(src.Flags.Friendly());
    }

    private static void ZD_CopySpriteFrame(Entity entity)
    {
        var args = GetActionArgs(entity);
        Entity? from = args.Count > 0 ? ResolveDecoratePointer(entity, args.EvalInt(0, entity, 0)) : entity;
        Entity? to = args.Count > 1 ? ResolveDecoratePointer(entity, args.EvalInt(1, entity, 0)) : entity;
        if (from == null || to == null || from.IsDisposed || to.IsDisposed)
            return;
        to.ScriptSpriteIndex = from.ScriptSpriteIndex >= 0 ? from.ScriptSpriteIndex : from.FrameState.Frame.SpriteIndex;
        to.ScriptFrame = from.ScriptFrame >= 0 ? from.ScriptFrame : from.FrameState.Frame.Frame;
    }

    private static void ZD_CountdownArg(Entity entity)
    {
        var args = GetActionArgs(entity);
        int idx = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        int val = idx switch { 0 => entity.Args.Arg0, 1 => entity.Args.Arg1, 2 => entity.Args.Arg2, 3 => entity.Args.Arg3, 4 => entity.Args.Arg4, _ => 0 };
        val--;
        SetEntityArg(entity, idx, Math.Max(0, val));
        if (val <= 0)
        {
            if (args.Count > 1)
                RequestStateJump(entity, args, 1);
            else
                entity.Kill(null);
        }
    }

    private static void ZD_QueueCorpse(Entity entity)
    {
        WorldStatic.EntityManager.QueueCorpse(entity);
    }

    private static void ZD_DeQueueCorpse(Entity entity)
    {
        WorldStatic.EntityManager.DeQueueCorpse(entity);
    }

    private static void ZD_DropInventory(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string itemName = args.GetString(0);
        int amount = args.Count > 1 ? args.EvalInt(1, entity, 1) : 1;
        int owned = CountActorInventory(entity, itemName);
        if (owned <= 0)
            return;
        int dropAmt = amount <= 0 ? owned : Math.Min(owned, amount);
        TakeActorInventory(entity, itemName, dropAmt);
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(itemName);
        if (def != null)
        {
            var pos = entity.Position + new Vec3D(Math.Cos(entity.AngleRadians) * (entity.Radius + 16), Math.Sin(entity.AngleRadians) * (entity.Radius + 16), 16);
            var spawned = WorldStatic.EntityManager.Create(def, pos, 0, entity.AngleRadians, 0, default);
            if (spawned != null)
            {
                spawned.ScriptDropAmount = dropAmt;
                spawned.Flags.SetDropped();
                spawned.Velocity = new Vec3D(Math.Cos(entity.AngleRadians) * 4.0, Math.Sin(entity.AngleRadians) * 4.0, 4.0);
            }
        }
    }

    private static void ZD_Light(Entity entity)
    {
        if (entity.PlayerObj == null)
            return;
        var args = GetActionArgs(entity);
        int level = args.Count > 0 ? args.EvalInt(0, entity, 0) : 0;
        entity.PlayerObj.ExtraLight = Math.Clamp(level, 0, 20);
    }

    private static void ZD_LightInverse(Entity entity)
    {
        if (entity.PlayerObj != null)
            entity.PlayerObj.ExtraLight = 16;
    }

    private static void ZD_Log(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            Log.Info("[DECORATE A_Log] {0}", args.GetString(0));
    }

    private static void ZD_LogInt(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            Log.Info("[DECORATE A_LogInt] {0}", args.EvalInt(0, entity, 0));
    }

    private static void ZD_LogFloat(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            Log.Info("[DECORATE A_LogFloat] {0}", args.EvalDouble(0, entity, 0.0).ToString(CultureInfo.InvariantCulture));
    }

    private static void ZD_Morph(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0 || entity.IsPlayer || entity.Flags.Boss())
            return;
        string morphClass = args.GetString(0);
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(morphClass);
        if (def == null)
            return;
        var pos = entity.Position;
        var ang = entity.AngleRadians;
        var spawned = WorldStatic.EntityManager.Create(def, pos, 0, ang, entity.ThingId, entity.Args);
        if (spawned != null)
        {
            spawned.SetFriendlyFlag(entity.Flags.Friendly());
            spawned.SetTarget(entity.Target());
            WorldStatic.EntityManager.Destroy(entity);
        }
    }

    private static void ZD_RadiusDamageSelf(Entity entity)
    {
        var args = GetActionArgs(entity);
        int dmg = args.Count > 0 ? args.EvalInt(0, entity, 128) : 128;
        int dist = args.Count > 1 ? args.EvalInt(1, entity, 128) : 128;
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        string dmgType = args.Count > 4 ? args.GetString(4) : string.Empty;
        ExecuteExplode(entity, dmg, dist, flags | 1 | 4, alert: false, fullDamageDistance: 0, useZDoomFalloff: true,
            customDamageType: string.IsNullOrEmpty(dmgType) ? null : dmgType);
    }

    private static void ZD_ResetHealth(Entity entity)
    {
        int spawnHp = entity.ScriptSpawnHealthOverride > 0 ? entity.ScriptSpawnHealthOverride : entity.Definition.Properties.Health;
        entity.Health = Math.Max(1, spawnHp);
    }

    private static void ZD_Respawn(Entity entity)
    {
        var args = GetActionArgs(entity);
        int flags = args.Count > 0 ? args.EvalInt(0, entity, 1) : 1;
        bool fog = (flags & 1) != 0;        // RSF_FOG
        bool keepTarget = (flags & 2) != 0; // RSF_KEEPTARGET
        bool telefrag = (flags & 4) != 0;   // RSF_TELEFRAG

        if (!telefrag && WorldStatic.World.IsPositionBlocked(entity, entity.Position))
            return;
        if (telefrag)
            WorldStatic.World.TelefragBlockingEntities(entity);

        var prevTarget = entity.Target();
        entity.Flags = entity.Definition.Flags;
        entity.SyncBlockmapPhysicsState();
        entity.Health = entity.ScriptSpawnHealthOverride > 0 ? entity.ScriptSpawnHealthOverride : entity.Definition.Properties.Health;
        entity.Height = entity.Definition.Properties.Height;
        entity.Radius = entity.Definition.Properties.Radius;
        entity.Velocity = Vec3D.Zero;
        entity.SetTarget(keepTarget ? prevTarget : null);
        entity.SetSpawnState();
        if (fog)
            WorldStatic.World.CreateTeleportFog(entity.Position);
    }

    private static void ZD_Teleport(Entity entity)
    {
        var args = GetActionArgs(entity);
        string stateLabel = args.Count > 0 ? args.GetString(0) : string.Empty;
        string spotType = args.Count > 1 ? args.GetString(1) : "SpecialSpot";
        string fogType = args.Count > 2 ? args.GetString(2) : "TeleportFog";
        int flags = args.Count > 3 ? args.EvalInt(3, entity, 0) : 0;
        double minDist = args.Count > 4 ? args.EvalDouble(4, entity, 128.0) : 128.0;
        double maxDist = args.Count > 5 ? args.EvalDouble(5, entity, 0.0) : 0.0;

        var spots = new List<Entity>(8);
        for (var e = WorldStatic.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || ReferenceEquals(e, entity))
                continue;
            if (!string.IsNullOrEmpty(spotType) && !e.Definition.IsType(spotType))
                continue;
            double d = entity.Position.Distance(e.Position);
            if (d < minDist) continue;
            if (maxDist > 0 && d > maxDist) continue;
            spots.Add(e);
        }

        if (spots.Count == 0)
            return;

        var dest = spots[WorldStatic.Random.NextByte() % spots.Count];
        bool noFog = (flags & 1) != 0;
        if (!noFog)
            SpawnTeleFogByName(entity.Position, entity.ScriptTeleFogSource ?? fogType);

        entity.Position = dest.Position;
        entity.AngleRadians = dest.AngleRadians;
        entity.ResetInterpolation();
        entity.UnlinkFromWorld();
        WorldStatic.World.Link(entity);
        WorldStatic.World.EntityTeleported(entity);

        if (!noFog)
            SpawnTeleFogByName(dest.Position, entity.ScriptTeleFogDest ?? fogType);

        if (!string.IsNullOrEmpty(stateLabel))
            RequestStateJumpByLabel(GetActionDefinition(entity), stateLabel);
    }

    private static void SpawnTeleFogByName(Vec3D pos, string fogName)
    {
        if (string.IsNullOrEmpty(fogName) || fogName.Equals("None", StringComparison.OrdinalIgnoreCase))
            return;
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(fogName);
        if (def != null)
            WorldStatic.EntityManager.Create(def, pos, 0, 0, 0, default);
        else
            WorldStatic.World.CreateTeleportFog(pos);
    }

    // --- Overlays ---

    private static void ZD_ClearOverlays(Entity entity)
    {
        var weapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
        if (weapon == null)
            return;
        var args = GetActionArgs(entity);
        int start = args.Count > 0 ? args.EvalInt(0, entity, int.MinValue) : int.MinValue;
        int stop = args.Count > 1 ? args.EvalInt(1, entity, int.MaxValue) : int.MaxValue;
        weapon.ClearOverlays(start, stop);
    }

    private static void ZD_OverlayAlpha(Entity entity)
    {
        var weapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
        var args = GetActionArgs(entity);
        if (weapon == null || args.Count < 2) return;
        weapon.SetOverlayAlpha(args.EvalInt(0, entity, 1), (float)args.EvalDouble(1, entity, 1.0));
    }

    private static void ZD_OverlayFlags(Entity entity)
    {
        var weapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
        var args = GetActionArgs(entity);
        if (weapon == null || args.Count < 3) return;
        weapon.SetOverlayFlags(args.EvalInt(0, entity, 1), args.EvalInt(1, entity, 0), args.EvalBool(2, entity, true));
    }

    private static void ZD_OverlayOffset(Entity entity)
    {
        var weapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
        var args = GetActionArgs(entity);
        if (weapon == null || args.Count < 1) return;
        int layer = args.EvalInt(0, entity, 1);
        double x = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        double y = args.Count > 2 ? args.EvalDouble(2, entity, 0.0) : 0.0;
        int flags = args.Count > 3 ? args.EvalInt(3, entity, 0) : 0;
        weapon.SetOverlayOffset(layer, x, y, flags);
    }

    private static void ZD_OverlayRenderstyle(Entity entity)
    {
        var weapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
        var args = GetActionArgs(entity);
        if (weapon == null || args.Count < 2) return;
        int styleInt = args.EvalInt(1, entity, 1);
        var style = styleInt switch
        {
            0 => RenderStyle.None,
            2 or 4 => RenderStyle.Fuzzy,
            64 => RenderStyle.Translucent,
            65 => RenderStyle.Add,
            _ => RenderStyle.Normal
        };
        weapon.SetOverlayRenderStyle(args.EvalInt(0, entity, 1), style);
    }

    private static void ZD_OverlayScale(Entity entity)
    {
        var weapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
        var args = GetActionArgs(entity);
        if (weapon == null || args.Count < 2) return;
        int layer = args.EvalInt(0, entity, 1);
        double sx = args.EvalDouble(1, entity, 1.0);
        double sy = args.Count > 2 ? args.EvalDouble(2, entity, sx) : sx;
        int flags = args.Count > 3 ? args.EvalInt(3, entity, 0) : 0;
        weapon.SetOverlayScale(layer, sx, sy, flags);
    }

    private static void ZD_OverlayRotate(Entity entity)
    {
        var weapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
        var args = GetActionArgs(entity);
        if (weapon == null || args.Count < 1) return;
        int layer = args.EvalInt(0, entity, 1);
        double degrees = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        int flags = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        weapon.SetOverlayRotate(layer, degrees, flags);
    }

    private static void ZD_OverlayPivotAlign(Entity entity)
    {
        var weapon = entity.PlayerObj?.AnimationWeapon ?? entity.PlayerObj?.Weapon;
        var args = GetActionArgs(entity);
        if (weapon == null || args.Count < 3) return;
        int layer = args.EvalInt(0, entity, 1);
        int halign = args.EvalInt(1, entity, 0);
        int valign = args.EvalInt(2, entity, 0);
        weapon.SetOverlayPivotAlign(layer, halign, valign);
    }

    private static void ZD_SpriteOffset(Entity entity)
    {
        var args = GetActionArgs(entity);
        double x = args.Count > 0 ? args.EvalDouble(0, entity, 0.0) : 0.0;
        double y = args.Count > 1 ? args.EvalDouble(1, entity, 0.0) : 0.0;
        entity.SpriteOffset = new Vec2D(x, y);
    }

    private static void ZD_AttachLightDef(Entity entity)
    {
        if (entity.IsDisposed)
            return;
        var args = GetActionArgs(entity);
        if (args.Count < 2)
            return;
        string lightId = args.GetString(0);
        string lightDefName = args.GetString(1);
        if (string.IsNullOrEmpty(lightId) || string.IsNullOrEmpty(lightDefName))
            return;
        if (!entity.World.ArchiveCollection.Definitions.GldefsDefinition.DynamicLights.TryGetValue(lightDefName, out var def))
            return;
        entity.AttachDynamicLight(new Entity.AttachedDynamicLight
        {
            Id = lightId,
            Type = def.Type,
            Color = def.Color,
            Size = def.Size,
            SecondarySize = def.SecondarySize,
            Interval = def.Interval,
            Chance = def.Chance,
            Offset = def.Offset,
            Subtractive = def.Subtractive,
            DontLightSelf = def.DontLightSelf,
            IsWorldOffset = false,
            SpawnTick = entity.World.Gametick
        });
    }

    private static void ZD_RemoveLight(Entity entity)
    {
        if (entity.IsDisposed)
            return;
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.RemoveDynamicLight(args.GetString(0));
    }

    // --- Setters & User Variables ---

    private static void SetEntityArg(Entity entity, int idx, int val)
    {
        var a = entity.Args;
        switch (idx)
        {
            case 0: a.Arg0 = val; break;
            case 1: a.Arg1 = val; break;
            case 2: a.Arg2 = val; break;
            case 3: a.Arg3 = val; break;
            case 4: a.Arg4 = val; break;
        }
        entity.Args = a;
    }

    private static void ZD_SetArg(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2) return;
        SetEntityArg(entity, args.EvalInt(0, entity, 0), args.EvalInt(1, entity, 0));
    }

    private static void ZD_SetChaseThreshold(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.Threshold = Math.Max(0, args.EvalInt(0, entity, 0));
    }

    private static void ZD_SetCrosshair(Entity entity)
    {
        var player = ResolveActionPlayer(entity);
        var args = GetActionArgs(entity);
        if (player != null && args.Count > 0)
            player.ScriptCrosshair = args.EvalInt(0, entity, 0);
    }

    private static void ZD_SetDamage(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.ScriptDamageOverride = Math.Max(0, args.EvalInt(0, entity, 0));
    }

    private static void ZD_SetDamageType(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.ScriptDamageType = args.GetString(0);
    }

    private static void ZD_SetFloatBobPhase(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.FloatBobPhase = args.EvalInt(0, entity, 0) & 63;
    }

    private static void ZD_SetFloatSpeed(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.ScriptFloatSpeedOverride = args.EvalDouble(0, entity, 4.0);
    }

    private static void ZD_SetFriction(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.ScriptFrictionOverride = Math.Clamp(args.EvalDouble(0, entity, 1.0), 0.0, 2.0);
    }

    private static void ZD_SetFloorClip(Entity entity) => SetZDFlag(entity, ZDoomEntityFlags.FloorClip, true);
    private static void ZD_UnSetFloorClip(Entity entity) => SetZDFlag(entity, ZDoomEntityFlags.FloorClip, false);

    private static void ZD_SetMass(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.ScriptMassOverride = Math.Max(1, args.EvalInt(0, entity, 100));
    }

    private static void ZD_SetPainThreshold(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.ScriptPainThresholdOverride = Math.Max(0, args.EvalInt(0, entity, 0));
    }

    private static void ZD_SetPointer(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2) return;
        int assignSlot = args.EvalInt(0, entity, 2);
        int srcPtr = args.EvalInt(1, entity, 0);
        int tid = args.Count > 2 ? args.EvalInt(2, entity, 0) : 0;
        Entity? resolved = null;
        if (tid != 0)
        {
            foreach (var cand in WorldStatic.EntityManager.FindByTid(tid))
            {
                if (!cand.IsDisposed) { resolved = cand; break; }
            }
        }
        else
        {
            resolved = ResolveDecoratePointer(entity, srcPtr);
        }
        if (assignSlot == 2)
        {
            entity.SetTarget(resolved);
            if (entity.Flags.Missile() || entity.Definition.Flags.Missile())
                entity.SetOwner(resolved);
        }
        else if (assignSlot == 4) entity.SetMaster(resolved);
        else if (assignSlot == 8) entity.SetTracer(resolved);
    }

    private static void ZD_SetReflective(Entity entity) => SetZDFlag(entity, ZDoomEntityFlags.Reflective, true);
    private static void ZD_UnSetReflective(Entity entity) => SetZDFlag(entity, ZDoomEntityFlags.Reflective, false);

    private static void ZD_SetReflectiveInvulnerable(Entity entity)
    {
        SetZDFlag(entity, ZDoomEntityFlags.Reflective, true);
        entity.Flags.SetInvulnerable(true);
    }

    private static void ZD_UnSetReflectiveInvulnerable(Entity entity)
    {
        SetZDFlag(entity, ZDoomEntityFlags.Reflective, false);
        entity.Flags.SetInvulnerable(false);
    }

    private static void ZD_SetRipperLevel(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0) entity.ScriptRipperLevel = args.EvalInt(0, entity, 0);
    }

    private static void ZD_SetRipMin(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0) entity.ScriptRipMin = args.EvalInt(0, entity, 0);
    }

    private static void ZD_SetRipMax(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0) entity.ScriptRipMax = args.EvalInt(0, entity, 0);
    }

    private static void ZD_SetSpecial(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0) return;
        entity.Special = (ZDoomLineSpecialType)args.EvalInt(0, entity, 0);
        entity.Args = new SpecialArgs(
            args.Count > 1 ? args.EvalInt(1, entity, 0) : 0,
            args.Count > 2 ? args.EvalInt(2, entity, 0) : 0,
            args.Count > 3 ? args.EvalInt(3, entity, 0) : 0,
            args.Count > 4 ? args.EvalInt(4, entity, 0) : 0,
            args.Count > 5 ? args.EvalInt(5, entity, 0) : 0);
    }

    private static void ZD_SetSpriteAngle(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.SpriteAngleRadians = args.EvalDouble(0, entity, 0.0) * DegToRad;
    }

    private static void ZD_SetSpriteRotation(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.SpriteRotationRadians = args.EvalDouble(0, entity, 0.0) * DegToRad;
    }

    private static void ZD_SetVisibleRotation(Entity entity)
    {
        // Stores sprite rotation angle as visual fallback
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.SpriteRotationRadians = args.EvalDouble(0, entity, 0.0) * DegToRad;
    }

    private static void ZD_SetTeleFog(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0) entity.ScriptTeleFogSource = args.GetString(0);
        if (args.Count > 1) entity.ScriptTeleFogDest = args.GetString(1);
    }

    private static void ZD_SwapTeleFog(Entity entity)
    {
        (entity.ScriptTeleFogSource, entity.ScriptTeleFogDest) = (entity.ScriptTeleFogDest, entity.ScriptTeleFogSource);
    }

    private static void ZD_SetTics(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
            entity.FrameState.SetTics(args.EvalInt(0, entity, 1));
    }

    private static void ZD_SetTranslation(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count > 0)
        {
            string transName = args.GetString(0);
            entity.ScriptTranslation = transName;
            if (string.IsNullOrEmpty(transName))
                entity.Properties.ColormapIndex = null;
            else if (WorldStatic.World.ArchiveCollection.Definitions.NamedTranslations.TryGetValue(transName, out int cmapIdx))
                entity.Properties.ColormapIndex = cmapIdx;
        }
    }

    private static void ZD_SetUserVar(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2) return;
        entity.SetUserVar(args.GetString(0), args.EvalInt(1, entity, 0));
    }

    private static void ZD_SetUserVarFloat(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 2) return;
        entity.SetUserVar(args.GetString(0), args.EvalDouble(1, entity, 0.0));
    }

    private static void ZD_SetUserArray(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 3) return;
        entity.SetUserArray(args.GetString(0), args.EvalInt(1, entity, 0), args.EvalInt(2, entity, 0));
    }

    private static void ZD_SetUserArrayFloat(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count < 3) return;
        entity.SetUserArray(args.GetString(0), args.EvalInt(1, entity, 0), args.EvalDouble(2, entity, 0.0));
    }

    // --- Debris, Particles & Decals ---

    private static void ZD_SpawnDebris(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string debrisType = args.GetString(0);
        var def = WorldStatic.EntityManager.DefinitionComposer.GetByName(debrisType);
        if (def == null)
            return;
        double multH = args.Count > 2 ? args.EvalDouble(2, entity, 1.0) : 1.0;
        double multV = args.Count > 3 ? args.EvalDouble(3, entity, 1.0) : 1.0;
        int count = Math.Clamp(def.Properties.Health > 0 ? def.Properties.Health : 4, 1, 16);

        for (int i = 0; i < count; i++)
        {
            double ox = (WorldStatic.Random.NextDiff() / 255.0) * 16.0;
            double oy = (WorldStatic.Random.NextDiff() / 255.0) * 16.0;
            double oz = (WorldStatic.Random.NextByte() / 255.0) * Math.Max(8.0, entity.Height);
            var piece = WorldStatic.EntityManager.Create(def, entity.Position + new Vec3D(ox, oy, oz), 0, WorldStatic.Random.NextAngle(), 0, default);
            if (piece != null)
            {
                piece.Velocity = new Vec3D(
                    (WorldStatic.Random.NextDiff() / 64.0) * multH,
                    (WorldStatic.Random.NextDiff() / 64.0) * multH,
                    (2.0 + (WorldStatic.Random.NextByte() / 64.0)) * multV);
                piece.SetOwner(entity);
            }
        }
    }

    private static void ZD_SpawnParticle(Entity entity)
    {
        var args = GetActionArgs(entity);
        if (args.Count == 0)
            return;
        string colorStr = args.GetString(0);
        int flags = args.Count > 1 ? args.EvalInt(1, entity, 0) : 0;
        int lifetime = Math.Clamp(args.Count > 2 ? args.EvalInt(2, entity, 35) : 35, 1, 700);
        float size = (float)Math.Clamp(args.Count > 3 ? args.EvalDouble(3, entity, 2.0) : 2.0, 0.5, 64.0);
        double angleDeg = args.Count > 4 ? args.EvalDouble(4, entity, 0.0) : 0.0;
        double xoff = args.Count > 5 ? args.EvalDouble(5, entity, 0.0) : 0.0;
        double yoff = args.Count > 6 ? args.EvalDouble(6, entity, 0.0) : 0.0;
        double zoff = args.Count > 7 ? args.EvalDouble(7, entity, 0.0) : 0.0;
        double velx = args.Count > 8 ? args.EvalDouble(8, entity, 0.0) : 0.0;
        double vely = args.Count > 9 ? args.EvalDouble(9, entity, 0.0) : 0.0;
        double velz = args.Count > 10 ? args.EvalDouble(10, entity, 0.0) : 0.0;
        double accelx = args.Count > 11 ? args.EvalDouble(11, entity, 0.0) : 0.0;
        double accely = args.Count > 12 ? args.EvalDouble(12, entity, 0.0) : 0.0;
        double accelz = args.Count > 13 ? args.EvalDouble(13, entity, 0.0) : 0.0;
        float startAlpha = args.Count > 14 ? (float)Math.Clamp(args.EvalDouble(14, entity, 1.0), 0.0, 1.0) : 1.0f;
        float fadeStep = args.Count > 15 ? (float)args.EvalDouble(15, entity, -1.0) : -1.0f;
        float sizeStep = args.Count > 16 ? (float)args.EvalDouble(16, entity, 0.0) : 0.0f;

        bool fullbright = (flags & 1) != 0;   // SPF_FULLBRIGHT
        bool relPos = (flags & 2) != 0;       // SPF_RELATIVE
        bool noFreeze = (flags & 32) != 0;    // SPF_NOTIMEFREEZE
        double rad = relPos ? entity.AngleRadians + angleDeg * DegToRad : angleDeg * DegToRad;
        double ca = Math.Cos(rad), sa = Math.Sin(rad);
        Vec3D start = relPos
            ? new Vec3D(entity.Position.X + ca * xoff + sa * yoff, entity.Position.Y + sa * xoff - ca * yoff, entity.Position.Z + zoff)
            : new Vec3D(entity.Position.X + xoff, entity.Position.Y + yoff, entity.Position.Z + zoff);
        Vec3D vel = relPos
            ? new Vec3D(ca * velx + sa * vely, sa * velx - ca * vely, velz)
            : new Vec3D(velx, vely, velz);
        Vec3D accel = relPos
            ? new Vec3D(ca * accelx + sa * accely, sa * accelx - ca * accely, accelz)
            : new Vec3D(accelx, accely, accelz);
        if (fadeStep < 0f)
            fadeStep = startAlpha / lifetime;

        var color = ParseRailColor(colorStr) ?? new Vec3F(1f, 0.85f, 0.3f);
        WorldStatic.World.Particles.Spawn(start.Float, vel.Float, accel.Float, color, size, sizeStep, startAlpha, fadeStep, lifetime, fullbright, noFreeze);
    }

    private static void ZD_SprayDecal(Entity entity)
    {
        var args = GetActionArgs(entity);
        string decalName = args.GetString(0);
        if (string.IsNullOrWhiteSpace(decalName))
            return;
        double maxDist = args.EvalDouble(1, entity, 172.0);
        if (WorldStatic.World is WorldBase wb)
            wb.Decals.SprayDecal(wb, entity, decalName, maxDist, Vec3D.Zero);
    }
}
