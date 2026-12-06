using FluentAssertions;
using Helion.Geometry.Vectors;
using Xunit;

namespace Helion.Tests.Unit.GameAction
{
    public partial class Inventory
    {
        [Fact(DisplayName = "Give health")]
        public void GiveHealth()
        {
            var medikit = GameActions.CreateEntity(World, "Medikit", Vec3D.Zero);
            Player.Health = 74;
            Player.GiveItem(medikit.Definition, medikit.Flags).Should().BeTrue();
            Player.BonusCount.Should().Be(6);
            Player.Health.Should().Be(99);

            Player.GiveItem(medikit.Definition, medikit.Flags).Should().BeTrue();
            Player.Health.Should().Be(100);
            GameActions.TickWorld(World, 6);
            Player.BonusCount.Should().Be(0);

            // At max health, should not pickup
            Player.GiveItem(medikit.Definition, medikit.Flags).Should().BeFalse();

            Player.Inventory.HasItem("Medikit").Should().BeFalse();
        }

        [Fact(DisplayName = "Give health bonus")]
        public void GiveHealthBonus()
        {
            var healthBonus = GameActions.CreateEntity(World, "HealthBonus", Vec3D.Zero);
            Player.GiveItem(healthBonus.Definition, healthBonus.Flags).Should().BeTrue();
            Player.Health.Should().Be(101);

            for (int i = 0; i < 99; i++)
            {
                Player.GiveItem(healthBonus.Definition, healthBonus.Flags).Should().BeTrue();
                Player.Health.Should().Be(101 + i + 1);
            }

            Player.Health.Should().Be(200);
            // Has always pickup flag, should return true
            Player.GiveItem(healthBonus.Definition, healthBonus.Flags).Should().BeTrue();
            Player.Health.Should().Be(200);
            Player.Inventory.HasItem("HealthBonus").Should().BeFalse();
        }

        [Fact(DisplayName = "Script GiveInventory and always-pickup health items never reduce overheal health")]
        public void ScriptAndAlwaysPickupHealthNeverReduceOverheal()
        {
            var medikit = GameActions.CreateEntity(World, "Medikit", Vec3D.Zero);
            var healthBonus = GameActions.CreateEntity(World, "HealthBonus", Vec3D.Zero);
            var soulsphere = GameActions.CreateEntity(World, "Soulsphere", Vec3D.Zero);

            // Below MaxHealth (100): script GiveInventory("Medikit", 25) heals normally up to 100
            Player.Health = 60;
            World.GiveInventory(Player, "Medikit", 25).Should().BeTrue();
            Player.Health.Should().Be(85);
            World.GiveInventory(Player, "Medikit", 25).Should().BeTrue();
            Player.Health.Should().Be(100);

            // At 200 or overhealed past 200 (e.g. 350 via powerups): GiveInventory("Medikit", 25) must NOT reset health to 100
            Player.Health = 200;
            World.GiveInventory(Player, "Medikit", 25).Should().BeFalse();
            Player.Health.Should().Be(200);

            Player.Health = 350;
            World.GiveInventory(Player, "Medikit", 25).Should().BeFalse();
            Player.Health.Should().Be(350);
            Player.GiveItem(medikit.Definition, null, pickupFlash: false, amount: 25).Should().BeFalse();
            Player.Health.Should().Be(350);

            // AlwaysPickup health items (HealthBonus, Soulsphere, max 200) must still consume on pickup without lowering 350 -> 200
            Player.GiveItem(healthBonus.Definition, healthBonus.Flags).Should().BeTrue();
            Player.Health.Should().Be(350);
            Player.GiveItem(soulsphere.Definition, soulsphere.Flags).Should().BeTrue();
            Player.Health.Should().Be(350);
            World.GiveInventory(Player, "HealthBonus", 1).Should().BeTrue();
            Player.Health.Should().Be(350);
        }
    }
}
