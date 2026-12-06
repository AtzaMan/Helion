using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Util;
using Helion.World.Entities;
using Xunit;

namespace Helion.Tests.Unit.GameAction
{
    public partial class Physics
    {
        private Vec3D MissileCenterPlayerPos = new(1920, 896, 0);
        private Vec3D MissileCenterPos = new(1920, 896, 32);
        private Vec3D MissileCenterPosSky = new(2304, 896, 32);

        [Fact(DisplayName = "Missile explodes on wall")]
        public void MissileHitsWall()
        {
            var line = GameActions.GetLine(World, 266);
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPos);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.North);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, 0) * 16;

            RunMissileExplode(rocket);
            rocket.Position.Should().Be(new Vec3D(1920, 1008, 32));

            RunEntityDisposed(rocket);
        }

        [Fact(DisplayName = "Missile explodes on ceiling plane")]
        public void MissileHitsCeilingPlane()
        {
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPos);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.North);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, 64) * 16;

            RunMissileExplode(rocket);
            rocket.Position.Z.Should().Be(248);

            RunEntityDisposed(rocket);
        }

        [Fact(DisplayName = "Missile explodes on floor plane")]
        public void MissileHitsFloorPlane()
        {
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPos);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.North);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, -64) * 16;

            RunMissileExplode(rocket);
            rocket.Position.Z.Should().Be(0);

            RunEntityDisposed(rocket);
        }

        [Fact(DisplayName = "Missile removed when hitting sky plane")]
        public void MissileHitsSkyPlane()
        {
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPosSky);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.North);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, 64) * 16;

            RunMissileDispose(rocket);
            rocket.Position.Z.Should().Be(248);
        }

        [Fact(DisplayName = "Missile removed when hitting sky line")]
        public void MissileHitsSkyLine()
        {
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPosSky);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.East);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, 0) * 16;

            RunMissileDispose(rocket);
            rocket.Position.Should().Be(new Vec3D(2416, 896, 32));
        }

        [Fact(DisplayName = "Missile hits entity")]
        public void MissileHitsEntity()
        {
            var entity = GameActions.CreateEntity(World, "Zombieman", MissileCenterPlayerPos + new Vec3D(0, 96, 0));
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPos);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.North);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, 0) * 16;

            RunMissileExplode(rocket);
            rocket.Position.Should().Be(new Vec3D(1920, 960, 32));
            entity.Velocity.ApproxEquals(new(0, 4.53125, 0));

            RunEntityDisposed(rocket);
        }

        [Fact(DisplayName = "Missile hits non-solid and shootable")]
        public void MissileNonSolidShootable()
        {
            var entity = GameActions.CreateEntity(World, "Zombieman", MissileCenterPlayerPos + new Vec3D(0, 96, 0));
            entity.Flags.ClearSolid();
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPos);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.North);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, 0) * 16;

            RunMissileExplode(rocket);
            rocket.Position.Should().Be(new Vec3D(1920, 960, 32));
            rocket.BlockingEntity.Should().Be(entity);
            entity.Velocity.ApproxEquals(new(0, 4.53125, 0));

            RunEntityDisposed(rocket);
        }

        [Fact(DisplayName = "Missile hits non-shootable and solid")]
        public void MissileNonShootableSolid()
        {
            var entity = GameActions.CreateEntity(World, "Zombieman", MissileCenterPlayerPos + new Vec3D(0, 96, 0));
            entity.Flags.ClearSolid();
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPos);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.North);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, 0) * 16;

            RunMissileExplode(rocket);
            rocket.Position.Should().Be(new Vec3D(1920, 960, 32));
            rocket.BlockingEntity.Should().Be(entity);
            entity.Velocity.ApproxEquals(new(0, 4.53125, 0));

            RunEntityDisposed(rocket);
        }

        [Fact(DisplayName = "Missile doesn't hit non-shootable non-solid special")]
        public void MissileNonShootableNonSolidSpecial()
        {
            var entity = GameActions.CreateEntity(World, "Zombieman", MissileCenterPlayerPos + new Vec3D(0, 96, 0));
            entity.Flags.ClearSolid();
            entity.Flags.ClearShootable();
            entity.Flags.SetSpecial();
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPos);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.North);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, 0) * 16;

            RunMissileExplode(rocket);
            rocket.Position.Should().Be(new Vec3D(1920, 1008, 32));
            rocket.BlockingEntity.Should().BeNull();
            entity.Velocity.Should().Be(Vec3D.Zero);

            RunEntityDisposed(rocket);
        }

        [Fact(DisplayName = "Missile hits entity feet")]
        public void MissileHitsEntityFeet()
        {
            var entity = GameActions.CreateEntity(World, "Zombieman", MissileCenterPlayerPos + new Vec3D(0, 96, 0));
            var rocket = GameActions.CreateEntity(World, "Rocket", MissileCenterPos);
            rocket.AngleRadians = GameActions.GetAngle(Bearing.North);
            rocket.Velocity = Vec3D.UnitSphere(rocket.AngleRadians, rocket.PitchTo(entity)) * 16;

            RunMissileExplode(rocket);
            rocket.Position.ApproxEquals(new(1920, 956.71573107523272, 11.761422974922368));
            entity.Velocity.ApproxEquals(new(0, 4.53125, 0));

            RunEntityDisposed(rocket);
        }

        [Fact(DisplayName = "Player fires missile against wall")]
        public void PlayerFiresMissileAgainstWall()
        {
            GameActions.SetEntityPosition(World, Player, new Vec3D(1920, 1004, 0));
            Player.Velocity = Vec3D.Zero;
            Player.AngleRadians = GameActions.GetAngle(Bearing.North);            
            World.FireProjectile(Player, Player.AngleRadians, 0, 0, false, World.EntityManager.DefinitionComposer.GetByName("Rocket")!, out _).Should().BeNull();
            Player.Velocity.ApproxEquals(new(0, -13.875, 0));
        }

        [Fact(DisplayName = "Player fires missile directly below feet")]
        public void PlayerRocketJumpStraight()
        {
            GameActions.SetEntityPosition(World, Player, MissileCenterPlayerPos);
            Player.Velocity = Vec3D.Zero;
            Player.AngleRadians = GameActions.GetAngle(Bearing.North);
            var rocket = World.FireProjectile(Player, Player.AngleRadians, -1.5697963267948967, 0, false, World.EntityManager.DefinitionComposer.GetByName("Rocket")!, out _);
            rocket.Should().NotBeNull();
            RunMissileExplode(rocket!);
            Player.Velocity.ApproxEquals(new(0, 0, 16));
        }

        [Fact(DisplayName = "Player fires missile offset")]
        public void PlayerRocketJumpOffseet()
        {
            GameActions.SetEntityPosition(World, Player, MissileCenterPlayerPos.XY.To3D(64));
            Player.Velocity = Vec3D.Zero;
            Player.AngleRadians = GameActions.GetAngle(Bearing.North);
            var rocket = World.FireProjectile(Player, Player.AngleRadians, -1.4555555968545377, 0, false, World.EntityManager.DefinitionComposer.GetByName("Rocket")!, out _);
            rocket.Should().NotBeNull();
            RunMissileExplode(rocket!);
            Player.Velocity.ApproxEquals(new(0, -10.875, 5.532654554741212));
        }

        [Fact(DisplayName = "ZDoom DOOMBOUNCE projectile auto-offs cleanly on low floor bounce without stalling")]
        public void ZDoomDoomBounceFloorAutoOff()
        {
            var def = World.EntityManager.DefinitionComposer.GetByName("DoomImpBall")!;
            var prevBounceType = def.Properties.BounceType;
            var prevBounceFactor = def.Properties.BounceFactor;
            bool prevNoGrav = def.Flags.NoGravity();
            bool prevNoBlockmap = def.Flags.NoBlockmap();

            def.Properties.BounceType = Helion.Resources.Definitions.Decorate.Properties.Enums.DecorateBounceType.Doom;
            def.Properties.BounceFactor = 0.2;
            def.Flags.ClearNoGravity();
            def.Flags.ClearNoBlockmap();

            try
            {
                // Low-energy floor impact (-5.0 * 0.2 = +1.0 < 3.0) must immediately stop bouncing and enter Death
                var lowProj = GameActions.CreateEntity(World, "DoomImpBall", MissileCenterPlayerPos.XY.To3D(2));
                int lowId = lowProj.Id;
                lowProj.Velocity = new Vec3D(1.0, 0.0, -5.0);
                GameActions.TickWorld(World, 1);
                (lowProj.IsDisposed || lowProj.Id != lowId || !lowProj.Flags.Missile()).Should().BeTrue(
                    "DOOMBOUNCE auto-off must enter Death on sub-threshold floor bounce instead of stalling with Velocity.Z=0");

                // High-energy floor impact (-20.0 * 0.2 = +4.0 >= 3.0) must bounce once with full reflected velocity (no same-tick gravity eat) and then die on next low hit
                var highProj = GameActions.CreateEntity(World, "DoomImpBall", MissileCenterPlayerPos.XY.To3D(4));
                int highId = highProj.Id;
                highProj.Velocity = new Vec3D(2.0, 0.0, -20.0);
                GameActions.TickWorld(World, 1);
                highProj.IsDisposed.Should().BeFalse();
                highProj.Id.Should().Be(highId);
                highProj.Flags.Missile().Should().BeTrue();
                highProj.Velocity.Z.Should().BeApproximately(4.0, 0.001, "floor bounce must not lose same-tick gravity");

                for (int t = 0; t < 30 && !highProj.IsDisposed && highProj.Id == highId && highProj.Flags.Missile(); t++)
                    World.Tick();

                (highProj.IsDisposed || highProj.Id != highId || !highProj.Flags.Missile()).Should().BeTrue(
                    "bouncing projectile must eventually decay below 3.0 and enter Death");
            }
            finally
            {
                def.Properties.BounceType = prevBounceType;
                def.Properties.BounceFactor = prevBounceFactor;
                def.Flags.SetNoGravity(prevNoGrav);
                def.Flags.SetNoBlockmap(prevNoBlockmap);
            }
        }

        private void RunMissileExplode(Entity rocket)
        {
            GameActions.TickWorld(World, () =>
            {
                return rocket.FrameState.Frame.ActionFunction == null || !rocket.FrameState.Frame.ActionFunction.Method.Name.Equals("A_Explode", System.StringComparison.Ordinal);
            }, () => { });
        }

        private void RunMissileDispose(Entity rocket)
        {
            GameActions.TickWorld(World, () => {  return !rocket.IsDisposed; }, () =>
            {
                if (rocket.FrameState.Frame.ActionFunction != null)
                    rocket.FrameState.Frame.ActionFunction.Method.Name.Equals("A_Explode", System.StringComparison.Ordinal).Should().BeFalse();
            });
        }

        private void RunEntityDisposed(Entity entity) =>
            GameActions.TickWorld(World, () => { return !entity.IsDisposed; }, () => { });
    }
}
