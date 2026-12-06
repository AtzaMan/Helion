using System;
using System.Collections.Generic;
using FluentAssertions;
using Helion.Resources.IWad;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Players;
using Helion.World.Impl.SinglePlayer;
using Xunit;

namespace Helion.Tests.Unit.GameAction;

[Collection("GameActions")]
public class MonsterCountTests
{
    private static SinglePlayerWorld LoadCleanBoxWorld() =>
        WorldAllocator.LoadMap("Resources/box.zip", "box.WAD", "MAP01", Guid.NewGuid().ToString(), _ => { },
            IWadType.Doom2, disposeExistingWorld: true);

    [Fact(DisplayName = "Pain Elemental spawned Lost Souls do not leak TotalMonsters")]
    public void PainElementalSpawnsDoNotLeakTotalMonsters()
    {
        var world = LoadCleanBoxWorld();
        Player player = world.Player;
        world.Config.Compatibility.PainElementalLostSoulLimit.Set(false);
        int totalBefore = world.LevelStats.TotalMonsters;
        int killsBefore = world.LevelStats.KillCount;

        var painElemental = GameActions.CreateEntity(world, "PainElemental", (-320, -320, 0));
        world.LevelStats.TotalMonsters.Should().Be(totalBefore + 1);
        painElemental.SetTarget(player);

        // Fire two Pain Elemental attacks (each spawns a Lost Soul via A_PainShootSkull).
        painElemental.SetMissileState();
        GameActions.TickWorld(world, 35);
        painElemental.SetMissileState();
        GameActions.TickWorld(world, 35);
        world.LevelStats.TotalMonsters.Should().Be(totalBefore + 1, "A_PainAttack skulls must not inflate TotalMonsters");

        // Kill the Pain Elemental and let A_PainDie spawn three more Lost Souls.
        painElemental.Kill(player);
        GameActions.TickWorld(world, 40);
        world.LevelStats.TotalMonsters.Should().Be(totalBefore + 1, "A_PainDie skulls must not inflate TotalMonsters");
        world.LevelStats.KillCount.Should().Be(killsBefore + 1);

        // Kill all spawned Lost Souls — they have CountKill cleared, so KillCount stays exact at 100%.
        List<Entity> skulls = [];
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.Definition.Name.Equals("LostSoul", StringComparison.OrdinalIgnoreCase) && !e.IsDead())
                skulls.Add(e);
        }
        skulls.Count.Should().BeGreaterThan(0);
        foreach (var skull in skulls)
        {
            skull.Flags.CountKill().Should().BeFalse();
            skull.Kill(player);
        }

        world.LevelStats.KillCount.Should().Be(killsBefore + 1);
        world.LevelStats.TotalMonsters.Should().Be(totalBefore + 1);
    }

    [Fact(DisplayName = "Destroying a living CountKill monster decrements TotalMonsters, but destroying a corpse does not")]
    public void DestroyLivingMonsterDecrementsTotalMonstersButCorpseDoesNot()
    {
        var world = LoadCleanBoxWorld();
        Player player = world.Player;
        int totalBefore = world.LevelStats.TotalMonsters;
        int killsBefore = world.LevelStats.KillCount;

        var livingMonster = GameActions.CreateEntity(world, "ZombieMan", (-320, -448, 0));
        var killedMonster = GameActions.CreateEntity(world, "ZombieMan", (-256, -448, 0));
        world.LevelStats.TotalMonsters.Should().Be(totalBefore + 2);

        // Removing an unkilled monster (e.g., Thing_Remove, A_Remove, ZScript Destroy) decrements TotalMonsters.
        world.EntityManager.Destroy(livingMonster);
        world.LevelStats.TotalMonsters.Should().Be(totalBefore + 1);
        world.LevelStats.KillCount.Should().Be(killsBefore);

        // Killing a monster increments KillCount; removing its corpse afterwards must not decrement TotalMonsters.
        killedMonster.Kill(player);
        world.LevelStats.KillCount.Should().Be(killsBefore + 1);
        world.LevelStats.TotalMonsters.Should().Be(totalBefore + 1);

        world.EntityManager.Destroy(killedMonster);
        world.LevelStats.TotalMonsters.Should().Be(totalBefore + 1);
        world.LevelStats.KillCount.Should().Be(killsBefore + 1);
    }

    [Fact(DisplayName = "SummonFriend does not leak TotalMonsters")]
    public void SummonFriendDoesNotLeakTotalMonsters()
    {
        var world = LoadCleanBoxWorld();
        Player player = world.Player;
        int totalBefore = world.LevelStats.TotalMonsters;
        GameActions.SetEntityPosition(world, player, (-320, -320));
        player.AngleRadians = 0;

        var impDef = world.EntityManager.DefinitionComposer.GetByName("DoomImp")!;

        var friendlyImp = world.Summon(player, impDef, SummonOptions.Friend);
        friendlyImp.Should().NotBeNull();
        friendlyImp!.Flags.Friendly().Should().BeTrue();
        world.LevelStats.TotalMonsters.Should().Be(totalBefore);
        world.EntityManager.Destroy(friendlyImp);
        world.LevelStats.TotalMonsters.Should().Be(totalBefore);

        var hostileImp = world.Summon(player, impDef, SummonOptions.Foe);
        hostileImp.Should().NotBeNull();
        hostileImp!.Flags.Friendly().Should().BeFalse();
        world.LevelStats.TotalMonsters.Should().Be(totalBefore + 1);
        world.EntityManager.Destroy(hostileImp);
        world.LevelStats.TotalMonsters.Should().Be(totalBefore);
    }
}
