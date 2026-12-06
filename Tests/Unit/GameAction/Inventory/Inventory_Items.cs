using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.World.Entities.Players;
using Xunit;

namespace Helion.Tests.Unit.GameAction;

public partial class Inventory
{
    [Fact(DisplayName = "Inventory backpack")]
    public void InventoryBackpack()
    {
        Player.Inventory.Clear();
        Player.Inventory.ItemCount().Should().Be(0);
        Player.Inventory.Amount("Clip").Should().Be(0);
        Player.Inventory.Amount("Shell").Should().Be(0);
        Player.Inventory.Amount("RocketAmmo").Should().Be(0);
        Player.Inventory.Amount("Cell").Should().Be(0);
        Player.Inventory.Amount("Backpack").Should().Be(0);

        var backpack = GameActions.CreateEntity(World, "Backpack", Vec3D.Zero);
        World.PerformItemPickup(Player, backpack);
        Player.Inventory.ItemCount().Should().Be(5);
        Player.Inventory.Amount("Clip").Should().Be(10);
        Player.Inventory.Amount("Shell").Should().Be(4);
        Player.Inventory.Amount("RocketAmmo").Should().Be(1);
        Player.Inventory.Amount("Cell").Should().Be(20);
        Player.Inventory.Amount("Backpack").Should().Be(1);
    }

    [Fact(DisplayName = "Inventory give all ammo")]
    public void GiveAllAmmo()
    {
        Player.Inventory.Clear();
        Player.Inventory.ItemCount().Should().Be(0);
        Player.Inventory.Amount("Clip").Should().Be(0);
        Player.Inventory.Amount("Shell").Should().Be(0);
        Player.Inventory.Amount("RocketAmmo").Should().Be(0);
        Player.Inventory.Amount("Cell").Should().Be(0);
        Player.Inventory.Amount("Backpackitem").Should().Be(0);

        Player.Inventory.GiveAllAmmo(World.ArchiveCollection.EntityDefinitionComposer);
        Player.Inventory.ItemCount().Should().Be(5);
        Player.Inventory.Amount("Clip").Should().Be(400);
        Player.Inventory.Amount("Shell").Should().Be(100);
        Player.Inventory.Amount("RocketAmmo").Should().Be(100);
        Player.Inventory.Amount("Cell").Should().Be(600);
        Player.Inventory.Amount("Backpackitem").Should().Be(1);
    }

    [Fact(DisplayName = "Inventory give all ammo")]
    public void GiveAllKeys()
    {
        Player.Inventory.Clear();
        Player.Inventory.ItemCount().Should().Be(0);

        Player.Inventory.GiveAllKeys(World.ArchiveCollection.EntityDefinitionComposer);
        Player.Inventory.ItemCount().Should().Be(6);
        Player.Inventory.Amount("BlueCard").Should().Be(1);
        Player.Inventory.Amount("RedCard").Should().Be(1);
        Player.Inventory.Amount("YellowCard").Should().Be(1);
        Player.Inventory.Amount("BlueSkull").Should().Be(1);
        Player.Inventory.Amount("RedSkull").Should().Be(1);
        Player.Inventory.Amount("YellowSKull").Should().Be(1);
    }

    [Fact(DisplayName = "Next level carry-over preserves backpack and script-upgraded ammo regardless of item order")]
    public void NextLevelCarryOverPreservesBackpackAndUpgradedAmmo()
    {
        Player existingPlayer = Player;
        existingPlayer.Inventory.Clear();

        // Add all ammo types BEFORE Backpack so Backpack sits after ammo in Inventory.ItemList
        // (matching normal gameplay where Clip/Shell/Rocket/Cell are collected before Backpack).
        var clipDef = GameActions.GetEntityDefinition(World, "Clip");
        var shellDef = GameActions.GetEntityDefinition(World, "Shell");
        var rocketDef = GameActions.GetEntityDefinition(World, "RocketAmmo");
        var cellDef = GameActions.GetEntityDefinition(World, "Cell");
        var backpackDef = GameActions.GetEntityDefinition(World, "Backpack");

        existingPlayer.Inventory.Add(clipDef, 50);
        existingPlayer.Inventory.Add(shellDef, 12);
        existingPlayer.Inventory.Add(rocketDef, 5);
        existingPlayer.Inventory.Add(cellDef, 40);
        existingPlayer.Inventory.Add(backpackDef, 1);

        // Fill to backpack capacities and upgrade Clip capacity via SetAmmoCapacity (ACS/ZScript).
        existingPlayer.SetAmmoCapacity(clipDef, 500);
        existingPlayer.Inventory.Add(clipDef, 450);
        existingPlayer.Inventory.Add(shellDef, 100);
        existingPlayer.Inventory.Add(rocketDef, 100);
        existingPlayer.Inventory.Add(cellDef, 600);

        existingPlayer.Inventory.Amount("Clip").Should().Be(500);
        existingPlayer.Inventory.Amount("Shell").Should().Be(100);
        existingPlayer.Inventory.Amount("RocketAmmo").Should().Be(100);
        existingPlayer.Inventory.Amount("Cell").Should().Be(600);
        existingPlayer.Inventory.Amount("Backpack").Should().Be(1);

        // Transition to next level using existingPlayer (triggers Player.CopyProperties).
        World = WorldAllocator.LoadMap("Resources/box.zip", "box.WAD", "MAP01", System.Guid.NewGuid().ToString(),
            _ => { }, Helion.Resources.IWad.IWadType.Doom2, existingPlayer: existingPlayer);

        var nextPlayer = World.Player;
        var nextClipDef = GameActions.GetEntityDefinition(World, "Clip");
        var nextShellDef = GameActions.GetEntityDefinition(World, "Shell");
        var nextRocketDef = GameActions.GetEntityDefinition(World, "RocketAmmo");
        var nextCellDef = GameActions.GetEntityDefinition(World, "Cell");

        nextPlayer.Inventory.Amount("Backpack").Should().Be(1);
        nextPlayer.Inventory.Amount("Clip").Should().Be(500, "script-upgraded ammo must not clamp to backpack-less cap");
        nextPlayer.Inventory.Amount("Shell").Should().Be(100, "backpack shell ammo must not clamp to 50");
        nextPlayer.Inventory.Amount("RocketAmmo").Should().Be(100, "backpack rocket ammo must not clamp to 50");
        nextPlayer.Inventory.Amount("Cell").Should().Be(600, "backpack cell ammo must not clamp to 300");
        nextPlayer.GetAmmoCapacity(nextClipDef).Should().Be(500);
        nextPlayer.GetAmmoCapacity(nextShellDef).Should().Be(100);
        nextPlayer.GetAmmoCapacity(nextRocketDef).Should().Be(100);
        nextPlayer.GetAmmoCapacity(nextCellDef).Should().Be(600);
    }
}
