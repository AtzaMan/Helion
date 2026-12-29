using Helion.Util;
using Helion.Util.Assertion;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Physics;
using System;
using System.Runtime.CompilerServices;

namespace Helion.World.Entities;

// The enemy movement code is more or less line for line from idtech1
public partial class Entity
{
    public enum MoveDir
    {
        East,
        NorthEast,
        North,
        NorthWest,
        West,
        SouthWest,
        South,
        SouthEast,
        None
    }

    private static readonly double[] Speeds = { 1.0, Speed, 0, -Speed, -1.0, -Speed, 0, Speed, 
        0, Speed, 1.0, Speed, 0, -Speed, -1.0, -Speed };

    private static Action<Entity, TryMoveData> OnMoveToAction = OnMoveTo;

    public static ushort ClosetChaseCount;
    public static ushort ClosetLookCount;
    public static ushort ChaseLoop;
    public static ushort ChaseFailureCount;

    private MoveDir m_direction = MoveDir.None;

    public double MonsterMovementSpeed;

    public void SetEnemyDirection(MoveDir direction) => m_direction = direction;

    public bool ValidEnemyTarget(Entity? entity)
    {
        if (entity == null || entity.IsDead() || entity.Flags.Dormant() || IsFriend(entity))
            return false;
        if (!Flags.Friendly() && entity.PlayerObj != null && (entity.Flags.NoTarget() || (entity.PlayerObj.ScriptCheatsMask & 8) != 0))
            return false;
        return true;
    }

    public void SetMoveDirection(MoveDir dir) => m_direction = dir;

    public bool SetNewTarget(bool allAround)
    {
        if (IsFrozen() || Flags.Dormant())
            return false;

        Flags.ClearAttacking();
        Entity? newTarget = null;
        var soundTarget = Sector.SoundTarget.Get();
        if ((soundTarget != null && ValidEnemyTarget(soundTarget)) || (soundTarget != null && IsFriend(soundTarget)))
        {
            if (Flags.Ambush())
            {
                // Ambush enemies will set target based on SoundTarget regardless of FOV.
                if (WorldStatic.World.CheckLineOfSight(this, soundTarget))
                    newTarget = soundTarget;
            }
            else
            {
                newTarget = soundTarget;
            }

            if (newTarget != null && IsFriend(newTarget))
                newTarget = GetNewTarget(allAround);
        }
        else
        {
            newTarget = GetNewTarget(allAround);
        }

        if (newTarget != null)
        {
            if (Flags.Friendly())
            {
                var previousTarget = Target();
                SetTarget(newTarget);
                if (newTarget != null && newTarget.IsPlayer && newTarget != previousTarget && Definition.MissileState.HasValue)
                {
                    // Only transition into SeeState when acquiring a target from A_Look (!allAround).
                    // Calling SetSeeState() when already chasing (allAround == true from A_Chase) resets
                    // the See loop and causes infinite recursion on friendly DECORATE actors whose See
                    // state runs A_ClearTarget before A_Chase (e.g. FriendDog_Guarding).
                    if (!allAround)
                    {
                        SetSeeState();
                        PlaySeeSound();
                    }
                    Flags.ClearJustHit();
                    return true;
                }
            }
            else
            {
                SetTarget(newTarget);
            }

            if (!allAround)
            {
                SetSeeState();
                PlaySeeSound();
            }

            return true;
        }

        return false;
    }

    public void SetClosetLook()
    {
        FrameState.SetFrameIndex(this, WorldStatic.World.ArchiveCollection.EntityFrameTable.ClosetLookFrameIndex);
        AddFrameTicks(ClosetLookCount);
        ClosetLookCount++;
    }

    public void ClearClosetLook()
    {
        SetSpawnState();
    }

    public void SetClosetChase()
    {
        ClosetFlags = ClosetFlags & ~ClosetFlags.ClosetLook;
        FrameState.SetFrameIndex(this, WorldStatic.World.ArchiveCollection.EntityFrameTable.ClosetChaseFrameIndex);
        AddFrameTicks(ClosetChaseCount);
        ClosetChaseCount++;
    }

    private void AddFrameTicks(int ticks)
    {
        // Distribute the calls across game ticks
        int frameTicks = FrameState.Frame.Ticks;
        if (frameTicks == 0)
            return;
        FrameState.SetTics((frameTicks + ticks) % frameTicks);
    }

    public void ClearMonsterCloset()
    {
        if (ClosetFlags == ClosetFlags.None)
            return;

        var flags = ClosetFlags;
        ClosetFlags = ClosetFlags.None;
        ChaseFailureSkipCount = 0;

        if (IsDead() || IsDisposed)
            return;

        if ((flags & ClosetFlags.ClosetLook) != 0)
            SetSpawnState();
        if ((flags & ClosetFlags.ClosetChase) != 0)
            SetSeeState();
    }

    private Entity? GetNewTarget(bool allAround)
    {
        Entity? newTarget;
        if (Flags.Friendly())
        {
            newTarget = WorldStatic.World.GetLineOfSightEnemy(this, allAround);
            newTarget ??= WorldStatic.World.GetLineOfSightPlayer(this, allAround);
            newTarget ??= WorldStatic.World.GetFirstAlivePlayer();
        }
        else
        {
            newTarget = WorldStatic.World.GetLineOfSightPlayer(this, allAround);
        }

        return newTarget;
    }

    public void SetNewChaseDirection()
    {
        if (--ChaseFailureSkipCount > 0)
            return;

        ChaseFailureSkipCount = 0;
        // All monsters normally have CanPass set.
        // Dehacked can modify things into enemies that can move but this flag doesn't exist in the original game.
        // Set this flag for anything that tries to move, otherwise they can clip ito other things and get stuck, especialliy with float.
        Flags.SetCanPass();
        Assert.Precondition(Target() != null, "Target is null");

        MoveDir dir0;
        MoveDir dir1;
        MoveDir oldDirection = m_direction;
        MoveDir oppositeDirection = oldDirection;
        MoveDir tdir;

        if (oppositeDirection != MoveDir.None)
            oppositeDirection = (MoveDir)(((int)oppositeDirection) ^ 4);

        var target = Target()!;
        double dx = target.Position.X - Position.X;
        double dy = target.Position.Y - Position.Y;
        if (ScriptFrightened || (target.PlayerObj is { } plr && plr.Inventory.IsPowerupActive(Inventories.Powerups.PowerupType.Frightener)))
        {
            dx = -dx;
            dy = -dy;
        }

        if (dx > 10)
            dir0 = MoveDir.East;
        else if (dx < -10)
            dir0 = MoveDir.West;
        else
            dir0 = MoveDir.None;

        if (dy < -10)
            dir1 = MoveDir.South;
        else if (dy > 10)
            dir1 = MoveDir.North;
        else
            dir1 = MoveDir.None;

        bool isClosetChase = (ClosetFlags & ClosetFlags.ClosetChase) != 0;
        bool skipDuplicates = isClosetChase || !WorldStatic.World.PlayingDemo;
        int testedMask = 0;

        if (dir0 != MoveDir.None && dir1 != MoveDir.None)
        {
            if (dy < 0)
                m_direction = dx > 0 ? MoveDir.SouthEast : MoveDir.SouthWest;
            else
                m_direction = dx > 0 ? MoveDir.NorthEast : MoveDir.NorthWest;

            if (m_direction != oppositeDirection)
            {
                if (TryWalk(out bool activatedSpecial))
                    return;
                if (!activatedSpecial)
                    testedMask |= 1 << (int)m_direction;
            }
        }

        if (WorldStatic.Random.NextByte() > 200 || Math.Abs(dy) > Math.Abs(dx))
        {
            tdir = dir0;
            dir0 = dir1;
            dir1 = tdir;
        }

        if (dir0 == oppositeDirection)
            dir0 = MoveDir.None;
        if (dir1 == oppositeDirection)
            dir1 = MoveDir.None;

        if (dir0 != MoveDir.None)
        {
            m_direction = dir0;
            if (TryWalk(out bool activatedSpecial))
                return;  // either moved forward or attacked
            if (!activatedSpecial)
                testedMask |= 1 << (int)dir0;
        }

        if (dir1 != MoveDir.None)
        {
            m_direction = dir1;
            if (TryWalk(out bool activatedSpecial))
                return;
            if (!activatedSpecial)
                testedMask |= 1 << (int)dir1;
        }

        // there is no direct path to the player, so pick another direction.
        if (oldDirection != MoveDir.None && (!skipDuplicates || (testedMask & (1 << (int)oldDirection)) == 0))
        {
            m_direction = oldDirection;
            if (TryWalk(out bool activatedSpecial))
                return;
            if (!activatedSpecial)
                testedMask |= 1 << (int)oldDirection;
        }

        if (SlowTickMultiplier <= 1)
        {
            // randomly determine direction of search
            if ((WorldStatic.Random.NextByte() & 1) != 0)
            {
                for (tdir = MoveDir.East; tdir <= MoveDir.SouthEast; tdir++)
                {
                    if (tdir != oppositeDirection && (!skipDuplicates || (testedMask & (1 << (int)tdir)) == 0))
                    {
                        m_direction = tdir;
                        if (TryWalk())
                            return;
                    }
                }
            }
            else
            {
                for (tdir = MoveDir.SouthEast; tdir != (MoveDir.East - 1); tdir--)
                {
                    if (tdir != oppositeDirection && (!skipDuplicates || (testedMask & (1 << (int)tdir)) == 0))
                    {
                        m_direction = tdir;
                        if (TryWalk())
                            return;
                    }
                }
            }
        }
        else if ((ChaseLoop++ % 4) > 0)
        {
            // Do not run this nearly as often, randomize start search directions and limit to 3
            int random = WorldStatic.Random.NextByte();
            int addDir = -1;
            tdir = MoveDir.SouthEast - (random % 4);

            if ((random & 1) != 0)
            {
                tdir = MoveDir.East + (random % 4);
                addDir = 1;
            }

            if (tdir != oppositeDirection && tdir >= MoveDir.East && tdir <= MoveDir.SouthEast && (!skipDuplicates || (testedMask & (1 << (int)tdir)) == 0))
            {
                m_direction = tdir;
                if (TryWalk())
                    return;
            }

            tdir += addDir;
            if (tdir != oppositeDirection && tdir >= MoveDir.East && tdir <= MoveDir.SouthEast && (!skipDuplicates || (testedMask & (1 << (int)tdir)) == 0))
            {
                m_direction = tdir;
                if (TryWalk())
                    return;
            }

            tdir += addDir;
            if (tdir != oppositeDirection && tdir >= MoveDir.East && tdir <= MoveDir.SouthEast && (!skipDuplicates || (testedMask & (1 << (int)tdir)) == 0))
            {
                m_direction = tdir;
                if (TryWalk())
                    return;
            }
        }

        if (oppositeDirection != MoveDir.None)
        {
            m_direction = oppositeDirection;
            if (TryWalk())
                return;
        }

        if (MoveCount < 0 && SlowTickMultiplier > 1)
            MoveCount = WorldStatic.Random.NextByte() & 15;

        if (WorldStatic.SlowTickEnabled)
        {
            int skip = WorldStatic.SlowTickChaseFailureSkipCount;
            // Smooth-chase 1-tic mods call A_Chase 3x more often per second than vanilla Doom (3-4 tic frames).
            // Once a monster is completely boxed in (all 8 directions blocked), match vanilla Doom's retry cadence.
            if (SlowTickMultiplier <= 1 && FrameState.Frame.Ticks == 1 &&
                MonsterMovementSpeed > 0 && MonsterMovementSpeed <= 12.0)
                skip *= 3;
            ChaseFailureSkipCount = (short)(skip + (ChaseFailureCount++ & 1));
        }
        else if (isClosetChase)
            ChaseFailureSkipCount = (short)(2 + (ChaseFailureCount++ & 1));

        // Need to try to use the monster's normal movement speed if stuck. Otherwise they may never move or correctly cross teleport lines.
        ClosetChaseSpeed = MonsterMovementSpeed;
        m_direction = MoveDir.None;
    }

    public void GetEnemySpeed(MoveFactor moveFactor, out double speedX, out double speedY)
    {
        if (m_direction == MoveDir.None || ((Flags.Flags1 & EntityFlags.FloatFlag) == 0 && !OnGround))
        {
            speedX = 0;
            speedY = 0;
            return;
        }

        int moveMult = WorldStatic.SlowTickEnabled ? SlowTickMoveMultiplier : 1;
        var speed = (ClosetFlags & ClosetFlags.ClosetChase) != 0 ? ClosetChaseSpeed :
            Math.Clamp(MonsterMovementSpeed * moveMult, -128, 128);

        if (moveFactor.Friction < Constants.DefaultFriction)
        {
            moveFactor.Factor *= Constants.DefaultFrictionFactor;
            var friction = (Constants.DefaultFrictionFactor - (Constants.DefaultFrictionFactor - moveFactor.Factor) / 2);
            speed = Math.Max(1, friction * speed / Constants.DefaultFrictionFactor);
        }

        speedX = Speeds[(int)m_direction] * speed;
        speedY = Speeds[(int)m_direction + 8] * speed;
    }

    public bool MoveEnemy(out TryMoveData? tryMove)
    {
        var floatFlag = (Flags.Flags1 & EntityFlags.FloatFlag) != 0;
        if (m_direction == MoveDir.None || (!floatFlag && !OnGround) || IsFrozen())
        { 
            tryMove = null;
            return false;
        }

        var moveFactor = WorldStatic.SectorFriction ? PhysicsManager.GetMoveFactor(this) : 
            new MoveFactor(Constants.DefaultMoveFactor, Constants.DefaultFriction);
        GetEnemySpeed(moveFactor, out double speedX, out double speedY);

        var posX = Position.X;
        var posY = Position.Y;
        var onSet = !floatFlag && (speedX != 0 || speedY != 0) && moveFactor.Friction <= Constants.DefaultFriction ? OnMoveToAction : null;

        Flags.SetMonsterMove();
        tryMove = WorldStatic.World.PhysicsManager.TryMoveXY(this, Position.X + speedX, Position.Y + speedY, onSet);
        Flags.ClearMonsterMove();

        if (Flags.Teleported())
            return true;

        if (tryMove.Success && moveFactor.Friction > Constants.DefaultFriction)
        {
            moveFactor.Factor *= Constants.DefaultFriction / 4;
            Position.X = posX;
            Position.Y = posY;
            Velocity.X += speedX * moveFactor.Factor;
            Velocity.Y += speedY * moveFactor.Factor;
        }

        if (!tryMove.Success && floatFlag && tryMove.CanFloat)
        {
            var saveVelocity = Velocity.Z;
            Velocity.Z = Position.Z < tryMove.HighestFloorZ ? FloatSpeed : -FloatSpeed;
            WorldStatic.World.PhysicsManager.MoveZ(this);
            Velocity.Z = saveVelocity;

            Flags.SetInFloat();
            return true;
        }
        else
        {
            Flags.ClearInFloat();
        }

        // With increased speeds using the TickMultiplier TryMove will iterate and can have partial successes.
        // A partial success needs be considered true in this case.
        return tryMove.Success || tryMove.SubMoveSuccess;
    }

    private static void OnMoveTo(Entity entity, TryMoveData tryMove)
    {
        entity.Position.Z = tryMove.HighestFloorZ;
    }

    public void TurnTowardsMovementDirection()
    {
        if (m_direction == MoveDir.None)
            return;

        AngleRadians = Math.Round(AngleRadians / MathHelper.QuarterPi) * MathHelper.QuarterPi;
        if (AngleRadians < 0 || AngleRadians >= MathHelper.TwoPi)
            AngleRadians = MathHelper.GetPositiveAngle(AngleRadians);
        if (AngleRadians >= MathHelper.TwoPi - 1e-9)
            AngleRadians = 0;
        double delta = AngleRadians - (int)m_direction * MathHelper.QuarterPi;
        if (delta != 0)
        {
            if (Math.Abs(delta) > MathHelper.Pi)
                delta = -delta;
            if (delta > 0)
                AngleRadians -= MathHelper.QuarterPi;
            else if (delta < 0)
                AngleRadians += MathHelper.QuarterPi;
        }
    }

    public void SetToMovementDirection()
    {
        if (m_direction != MoveDir.None)
            AngleRadians = (int)m_direction * MathHelper.QuarterPi;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanEnemyFloatMove() =>
        (Flags.Flags1 & EntityFlags.FloatFlag) != 0 &&
        !IsDead() &&
        !IsPlayer &&
        !Flags.Skullfly() &&
        !Flags.InFloat() &&
        !(OnGround && OnEntity() == null) &&
        Target() != null;

    public double GetEnemyFloatMove()
    {
        // Float enemies wouldn't move when on the ground but ignore when on top of another entity.
        if (IsPlayer || IsDead() || !Flags.Float() || Flags.Skullfly() || Flags.InFloat() || (OnGround && OnEntity() == null))
            return 0.0;

        var target = Target();
        if (target == null)
            return 0.0;

        double distance = Position.ApproximateDistance2D(target.Position);
        double dz = (target.Position.Z - Position.Z + (Height / 2)) * 3;

        if (dz < 0 && distance < -dz)
            return -FloatSpeed;
        else if (dz > 0 && distance < dz)
            return FloatSpeed;

        return 0.0;
    }

    public bool InMeleeRange(Entity? entity, double range = -1)
    {
        if (entity == null)
            return false;

        if (WorldStatic.Udmf && Sector.NoAttack)
            return false;

        if (range == -1)
            range = Properties.MeleeRange;

        if (range == 0 || IsFriend(entity))
            return false;

        double distance = Position.ApproximateDistance2D(entity.Position);
        if (distance >= range + entity.Radius)
            return false;

        if (!Flags.NoVerticalMeleeRange() && (entity.Position.Z > Position.Z + Height || entity.Position.Z + entity.Height < Position.Z))
            return false;

        return WorldStatic.World.CheckLineOfSight(this, entity);
    }

    public bool CheckMissileRange()
    {
        if (WorldStatic.Udmf && Sector.NoAttack)
            return false;

        var target = Target();
        if (target == null || IsFriend(target))
            return false;

        if (ReactionTime > 0 && !Flags.JustHit())
            return false;

        if (!WorldStatic.World.CheckLineOfSight(this, target))
            return false;

        if (Flags.JustHit())
        {
            Flags.ClearJustHit();
            return true;
        }

        if (ReactionTime > 0)
            return false;

        double distance = Position.ApproximateDistance2D(target.Position);

        if (Definition.MissileState == null)
            distance -= 128;

        if (Definition.MeleeState != null && distance < MeleeThreshold)
            return false;

        if (Definition.Flags.MissileMore())
            distance /= 2;
        if (Definition.Flags.MissileEvenMore())
            distance /= 8;

        if (MaxTargetRange > 0 && distance > MaxTargetRange)
            return false;

        if (WorldStatic.SlowTickEnabled && SlowTickMultiplier > 1)
            distance /= SlowTickMultiplier;

        distance = Math.Min(distance, MinMissileChance);
        double aggressiveness = Math.Clamp(WorldStatic.World.SkillDefinition.MonsterAggressiveness, 0.0, 1.0);
        if (aggressiveness > 0.0)
            distance *= 1.0 - aggressiveness;
        return WorldStatic.Random.NextByte() >= distance;
    }

    public bool TryWalk() => TryWalk(out _);

    public bool TryWalk(out bool activatedSpecial)
    {
        activatedSpecial = false;
        if (!MoveEnemy(out TryMoveData? tryMove))
        {
            if (tryMove != null)
            {
                if (tryMove.ImpactSpecialLines.Length > 0 || tryMove.IntersectSpecialLines.Length > 0)
                    activatedSpecial = true;

                for (int i = 0; i < tryMove.ImpactSpecialLines.Length; i++)
                    WorldStatic.World.ActivateSpecialLine(this, WorldStatic.World.Lines[tryMove.ImpactSpecialLines[i]], ActivationContext.UseLine, Position.X, Position.Y);

                for (int i = 0; i < tryMove.IntersectSpecialLines.Length; i++)
                    WorldStatic.World.ActivateSpecialLine(this, WorldStatic.World.Lines[tryMove.IntersectSpecialLines[i]], ActivationContext.UseLine, Position.X, Position.Y);
            }

            return false;
        }

        ClosetChaseSpeed = DefaultClosetChaseSpeed;
        ChaseFailureSkipCount = 0;
        MoveCount = WorldStatic.Random.NextByte() & 15;
        return true;
    }
}
