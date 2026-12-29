using System;
using FluentAssertions;
using Helion.Geometry.Vectors;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Entries;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.Util.Configs.Components;
using Helion.ZScript.Runtime;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

[Collection("GameActions")]
public class ZScriptWeaponPickupTests
{
    private const string WeaponBaseZScript = """
        version "4.14"

        class TestMagAmmoBase : Ammo
        {
            Default
            {
                Inventory.Amount 0;
                Ammo.BackpackAmount 0;
                +INVENTORY.UNDROPPABLE
                +INVENTORY.UNTOSSABLE
                +INVENTORY.IGNORESKILL
            }
            override class<Ammo> GetParentAmmo()
            {
                class<Object> type = GetClass();
                while (type.GetParentClass() != "TestMagAmmoBase" && type.GetParentClass() != null)
                    type = type.GetParentClass();
                return (class<Ammo>)(type);
            }
        }

        class TestReserveBullets : Ammo
        {
            Default
            {
                Inventory.Amount 10;
                Inventory.MaxAmount 100;
                Ammo.BackpackAmount 10;
                Ammo.BackpackMaxAmount 200;
            }
        }

        class TestReserveShells : Ammo
        {
            Default
            {
                Inventory.Amount 4;
                Inventory.MaxAmount 50;
                Ammo.BackpackAmount 4;
                Ammo.BackpackMaxAmount 100;
            }
        }

        class TestSsgMagR : TestMagAmmoBase { Default { Inventory.MaxAmount 2; } }
        class TestSsgMagL : TestMagAmmoBase { Default { Inventory.MaxAmount 2; } }

        class TestWeaponBase : DoomWeapon
        {
            class<TestWeaponBase> UpgradedWeapon;
            Property Upgrade : UpgradedWeapon;

            class<Ammo> AmmoTypeLeft;
            Property AmmoTypeLeft : AmmoTypeLeft;

            int ReserveToMagAmmoFactor;
            Property ReserveToMagAmmoFactor : ReserveToMagAmmoFactor;

            Default
            {
                TestWeaponBase.ReserveToMagAmmoFactor 1;
                +WEAPON.AMMO_OPTIONAL
            }

            override bool HandlePickup(Inventory item)
            {
                let wpItem = TestWeaponBase(item);
                if (wpItem)
                {
                    if (UpgradedWeapon && UpgradedWeapon == item.GetClass())
                    {
                        while (owner.FindInventory(AmmoType2).amount > 0)
                        {
                            owner.FindInventory(AmmoType2).amount -= 1;
                            owner.FindInventory(AmmoType1).amount += self.ReserveToMagAmmoFactor;
                        }
                        while (owner.FindInventory(AmmoTypeLeft).amount > 0 && owner.CountInv(GetClassName()) > 1)
                        {
                            owner.FindInventory(AmmoTypeLeft).amount -= 1;
                            owner.FindInventory(AmmoType1).amount += self.ReserveToMagAmmoFactor;
                        }
                        if (!wpItem.bNO_AUTO_SWITCH)
                            owner.A_SelectWeapon(wpItem.GetClass());
                        while (owner && self.amount > 0)
                            owner.DropInventory(self, 1);
                    }
                    else if (wpItem.UpgradedWeapon && wpItem.UpgradedWeapon == self.GetClass())
                    {
                        let wp = Weapon(item);
                        bool weapGone = false;
                        if (wp && wp.AmmoType1 != null && wp.AmmoGive1 > 0)
                        {
                            Ammo amu1 = Ammo(owner.FindInventory(wp.AmmoType1));
                            int left1 = owner.GetAmmoCapacity(amu1.GetClass()) - amu1.amount;
                            if (left1 > 0)
                            {
                                weapGone = true;
                                owner.GiveInventory(wp.AmmoType1, wp.AmmoGive1);
                            }
                        }
                        item.bPickupGood = weapGone;
                        return true;
                    }
                }
                return Super.HandlePickup(item);
            }
        }

        class TestNoAutoSwitchZWeapon : TestWeaponBase
        {
            Default
            {
                Weapon.SlotNumber 6;
                Weapon.AmmoType1 "TestReserveBullets";
                Weapon.AmmoGive1 10;
                +WEAPON.NO_AUTO_SWITCH
            }
            States
            {
            Spawn:
                PIST A -1;
                Stop;
            Select:
                PISG A 1 A_Raise;
                Loop;
            Deselect:
                PISG A 1 A_Lower;
                Loop;
            Ready:
                PISG A 1 A_WeaponReady;
                Loop;
            Fire:
                PISG B 2;
                Goto Ready;
            }
        }
        """;

    // Intentionally declare downgraded DECORATE weapons (TestPistol, TestSSG) BEFORE their upgraded
    // DECORATE targets (TestSMG, TestQuadSG) to exercise two-pass class-ref resolution.
    private const string WeaponsDecorate = """
        ACTOR TestPistol : TestWeaponBase
        {
            Weapon.SlotNumber 2
            Weapon.AmmoType1 "TestReserveBullets"
            Weapon.AmmoGive1 5
            Inventory.MaxAmount 2
            +WEAPON.NO_AUTO_SWITCH
            TestWeaponBase.Upgrade "TestSMG"
            States
            {
            Spawn:
                PIST A -1
                Stop
            Select:
                PISG A 1 A_Raise
                Loop
            Deselect:
                PISG A 1 A_Lower
                Loop
            Ready:
                PISG A 1 A_WeaponReady
                Loop
            Fire:
                PISG B 2
                Goto Ready
            }
        }

        ACTOR TestSMG : TestWeaponBase
        {
            Weapon.SlotNumber 2
            Weapon.AmmoType1 "TestReserveBullets"
            Weapon.AmmoGive1 20
            Inventory.MaxAmount 2
            States
            {
            Spawn:
                MGUN A -1
                Stop
            Select:
                CHGG A 1 A_Raise
                Loop
            Deselect:
                CHGG A 1 A_Lower
                Loop
            Ready:
                CHGG A 1 A_WeaponReady
                Loop
            Fire:
                CHGG B 2
                Goto Ready
            }
        }

        ACTOR TestSSG : TestWeaponBase
        {
            Weapon.SlotNumber 3
            Weapon.AmmoType1 "TestReserveShells"
            Weapon.AmmoType2 "TestSsgMagR"
            Weapon.AmmoGive1 2
            TestWeaponBase.AmmoTypeLeft "TestSsgMagL"
            TestWeaponBase.ReserveToMagAmmoFactor 2
            Inventory.MaxAmount 2
            TestWeaponBase.Upgrade "TestQuadSG"
            States
            {
            Spawn:
                SGN2 A -1
                Stop
            Select:
                SHT2 A 1 A_Raise
                Loop
            Deselect:
                SHT2 A 1 A_Lower
                Loop
            Ready:
                SHT2 A 1 A_WeaponReady
                Loop
            Fire:
                SHT2 B 2
                Goto Ready
            }
        }

        ACTOR TestLoopTrigger : Inventory
        {
            Inventory.MaxAmount 1
        }

        ACTOR TestLoopingWeapon : TestWeaponBase
        {
            Weapon.SlotNumber 4
            States
            {
            Spawn:
                SGN2 A -1
                Stop
            Select:
                SHT2 A 1 A_Raise
                Loop
            Deselect:
                SHT2 A 1 A_Lower
                Loop
            Ready:
                TNT1 A 0 A_JumpIfInventory("TestLoopTrigger", 1, "LoopBounce")
                SHT2 A 1 A_WeaponReady
                Loop
            LoopBounce:
                TNT1 A 0 A_JumpIf(1, "Ready")
                Goto Ready
            Fire:
                SHT2 B 2
                Goto Ready
            }
        }

        ACTOR TestQuadSG : TestWeaponBase
        {
            Weapon.SlotNumber 3
            Weapon.AmmoType1 "TestReserveShells"
            Weapon.AmmoGive1 4
            Inventory.MaxAmount 2
            States
            {
            Spawn:
                SHOT A -1
                Stop
            Select:
                SHTG A 1 A_Raise
                Loop
            Deselect:
                SHTG A 1 A_Lower
                Loop
            Ready:
                SHTG A 1 A_WeaponReady
                Loop
            Fire:
                SHTG B 2
                Goto Ready
            }
        }
        """;

    private static Helion.World.Impl.SinglePlayer.SinglePlayerWorld LoadTestWorld(string testName, WeaponSwitch switchPref = WeaponSwitch.Always)
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            testName,
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(WeaponBaseZScript, "test_weapon_base.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                archives.Definitions.Decorate.AddDecorateDefinitions(new InlineTextEntry("decorate.txt", WeaponsDecorate));
                archives.EntityDefinitionComposer.LoadModDefinitions();
                archives.Definitions.FinalizeZScriptAfterDecorate(archives.EntityDefinitionComposer);
            });
        world.Config.Weapons.SwitchPreference.Set(switchPref);
        world.ZScriptRuntime!.Program.HasErrors.Should().BeFalse(string.Join("\n", world.ZScriptRuntime.Program.Diagnostics));
        return world;
    }

    [Fact(DisplayName = "HandlePickup downgrade interception respects bPickupGood at full, partial, and zero ammo without swapping")]
    public void HandlePickupDowngradeInterceptsWithoutSwapping()
    {
        var world = LoadTestWorld(nameof(HandlePickupDowngradeInterceptsWithoutSwapping), WeaponSwitch.Always);
        var rt = world.ZScriptRuntime!;
        var plr = world.Player;

        // Forward-referenced DECORATE custom property TestWeaponBase.Upgrade must resolve to the real synthesized class
        var pistolDef = world.EntityManager.DefinitionComposer.GetByExactName("TestPistol")!;
        var smgDef = world.EntityManager.DefinitionComposer.GetByExactName("TestSMG")!;
        pistolDef.ScriptClass!.TryFindDefaultFieldValue("UpgradedWeapon", out var upgVal).Should().BeTrue();
        ReferenceEquals(upgVal.RefVal, smgDef.ScriptClass).Should().BeTrue("forward DECORATE class-ref must resolve to real synthesized class");
        pistolDef.Flags.WeaponNoAutoSwitch().Should().BeTrue("+WEAPON.NO_AUTO_SWITCH in DECORATE must set WeaponNoAutoSwitch");

        // Give player TestSMG and equip it; player does NOT own TestPistol
        var bulletsDef = world.EntityManager.DefinitionComposer.GetAmmoDefinition("TestReserveBullets")!;
        plr.GiveWeapon(smgDef, giveDefaultAmmo: false, autoSwitch: false, amount: 2);
        var smgWep = plr.Inventory.Weapons.GetWeapon("TestSMG")!;
        plr.Weapon = smgWep;
        plr.AnimationWeapon = smgWep;
        plr.PendingWeapon = null;

        // 1. Full reserve ammo (100/100): walking over floor TestPistol leaves it on floor, never adds TestPistol, never swaps
        plr.Inventory.SetOrAddExact(bulletsDef, 100);
        var pistolFull = world.EntityManager.Create("TestPistol", plr.Position)!;
        world.PerformItemPickup(plr, pistolFull);
        pistolFull.IsDisposed.Should().BeFalse("downgraded weapon at full ammo must stay on floor when HandlePickup sets bPickupGood=false");
        plr.Inventory.Weapons.OwnsWeapon("TestPistol").Should().BeFalse();
        plr.Weapon.Should().BeSameAs(smgWep);
        plr.PendingWeapon.Should().BeNull();
        world.EntityManager.Destroy(pistolFull);

        // 2. Partial ammo (60/100): replenishes ammo only (using dropped ScriptWeaponAmmoGive1=3), consumes floor weapon, never adds/swaps
        plr.Inventory.SetOrAddExact(bulletsDef, 60);
        var pistolPartial = world.EntityManager.Create("TestPistol", plr.Position)!;
        pistolPartial.ScriptWeaponAmmoGive1 = 3;
        world.PerformItemPickup(plr, pistolPartial);
        pistolPartial.IsDisposed.Should().BeTrue();
        plr.Inventory.Weapons.OwnsWeapon("TestPistol").Should().BeFalse();
        plr.Inventory.Amount("TestReserveBullets").Should().Be(63);
        plr.Weapon.Should().BeSameAs(smgWep);
        plr.PendingWeapon.Should().BeNull();

        // 3. Zero reserve ammo (0/100): FindInventory on owned-weapon ammo must not return null; gives ammo cleanly without swapping
        plr.Inventory.Remove("TestReserveBullets", int.MaxValue);
        var pistolEmpty = world.EntityManager.Create("TestPistol", plr.Position)!;
        world.PerformItemPickup(plr, pistolEmpty);
        pistolEmpty.IsDisposed.Should().BeTrue();
        plr.Inventory.Weapons.OwnsWeapon("TestPistol").Should().BeFalse();
        plr.Inventory.Amount("TestReserveBullets").Should().Be(5);
        plr.Weapon.Should().BeSameAs(smgWep);
        plr.PendingWeapon.Should().BeNull();
    }

    [Fact(DisplayName = "HandlePickup upgrade refunds loaded right/left magazines via live ammo proxy and drops dual-wield weapon cleanly")]
    public void HandlePickupUpgradeRefundsMagazinesAndDropsOldWeapon()
    {
        var world = LoadTestWorld(nameof(HandlePickupUpgradeRefundsMagazinesAndDropsOldWeapon), WeaponSwitch.Never);
        var plr = world.Player;

        var ssgDef = world.EntityManager.DefinitionComposer.GetByExactName("TestSSG")!;
        var quadDef = world.EntityManager.DefinitionComposer.GetByExactName("TestQuadSG")!;
        var shellsDef = world.EntityManager.DefinitionComposer.GetAmmoDefinition("TestReserveShells")!;
        var magRDef = world.EntityManager.DefinitionComposer.GetAmmoDefinition("TestSsgMagR")!;
        var magLDef = world.EntityManager.DefinitionComposer.GetAmmoDefinition("TestSsgMagL")!;

        ssgDef.ScriptClass!.TryFindDefaultFieldValue("UpgradedWeapon", out var upgVal).Should().BeTrue();
        ReferenceEquals(upgVal.RefVal, quadDef.ScriptClass).Should().BeTrue();

        // Give dual-wield TestSSG (Amount=2), load 2 shells in right mag + 2 in left mag, reserve=20, and equip TestSSG
        plr.GiveWeapon(ssgDef, giveDefaultAmmo: false, autoSwitch: false, amount: 2);
        var ssgWep = plr.Inventory.Weapons.GetWeapon("TestSSG")!;
        plr.Weapon = ssgWep;
        plr.AnimationWeapon = ssgWep;
        plr.PendingWeapon = null;
        plr.Inventory.SetOrAddExact(shellsDef, 20);
        plr.Inventory.SetOrAddExact(magRDef, 2);
        plr.Inventory.SetOrAddExact(magLDef, 2);

        // Pick up floor TestQuadSG:
        // - Refunds 2 right + 2 left * ReserveToMagAmmoFactor(2) = +8 shells (20 -> 28)
        // - Drops both copies of TestSSG cleanly (no infinite loop; IsDetached=true, Amount=0)
        // - Grants TestQuadSG (+4 default shells -> 32) and switches to it because equipped weapon was replaced
        var quadItem = world.EntityManager.Create("TestQuadSG", plr.Position)!;
        world.PerformItemPickup(plr, quadItem);

        quadItem.IsDisposed.Should().BeTrue();
        ssgWep.IsDetached.Should().BeTrue();
        ssgWep.Amount.Should().Be(0);
        plr.Inventory.Weapons.OwnsWeapon("TestSSG").Should().BeFalse();
        plr.Inventory.Weapons.OwnsWeapon("TestQuadSG").Should().BeTrue();
        plr.Inventory.Amount("TestSsgMagR").Should().Be(0);
        plr.Inventory.Amount("TestSsgMagL").Should().Be(0);
        plr.Inventory.Amount("TestReserveShells").Should().Be(32);
        var quadWep = plr.Inventory.Weapons.GetWeapon("TestQuadSG")!;
        (ReferenceEquals(plr.PendingWeapon, quadWep) || ReferenceEquals(plr.Weapon, quadWep)).Should().BeTrue();
    }

    [Fact(DisplayName = "Multi-amount dual-wield weapon pickup increments count and already-owned weapons replenish ammo without swapping")]
    public void DualWieldPickupAndOwnedWeaponAmmoReplenishDoNotSwap()
    {
        var world = LoadTestWorld(nameof(DualWieldPickupAndOwnedWeaponAmmoReplenishDoNotSwap), WeaponSwitch.Always);
        var plr = world.Player;

        var smgDef = world.EntityManager.DefinitionComposer.GetByExactName("TestSMG")!;
        var quadDef = world.EntityManager.DefinitionComposer.GetByExactName("TestQuadSG")!;
        var bulletsDef = world.EntityManager.DefinitionComposer.GetAmmoDefinition("TestReserveBullets")!;

        plr.GiveWeapon(quadDef, giveDefaultAmmo: false, autoSwitch: false, amount: 1);
        plr.GiveWeapon(smgDef, giveDefaultAmmo: false, autoSwitch: false, amount: 1);
        var quadWep = plr.Inventory.Weapons.GetWeapon("TestQuadSG")!;
        var smgWep = plr.Inventory.Weapons.GetWeapon("TestSMG")!;
        plr.Weapon = quadWep;
        plr.AnimationWeapon = quadWep;
        plr.PendingWeapon = null;
        plr.Inventory.SetOrAddExact(bulletsDef, 100);

        // Owning 1/2 TestSMG at full ammo: walking over floor TestSMG adds 2nd copy for dual wield without swapping
        var smg2 = world.EntityManager.Create("TestSMG", plr.Position)!;
        world.PerformItemPickup(plr, smg2);
        smg2.IsDisposed.Should().BeTrue();
        smgWep.Amount.Should().Be(2);
        plr.Weapon.Should().BeSameAs(quadWep);
        plr.PendingWeapon.Should().BeNull();

        // Owning 2/2 TestSMG at full ammo: leaves floor weapon untouched
        var smg3 = world.EntityManager.Create("TestSMG", plr.Position)!;
        world.PerformItemPickup(plr, smg3);
        smg3.IsDisposed.Should().BeFalse();
        smgWep.Amount.Should().Be(2);
        world.EntityManager.Destroy(smg3);

        // Owning 2/2 TestSMG below max ammo: replenishes ammo without swapping
        plr.Inventory.SetOrAddExact(bulletsDef, 50);
        var smg4 = world.EntityManager.Create("TestSMG", plr.Position)!;
        world.PerformItemPickup(plr, smg4);
        smg4.IsDisposed.Should().BeTrue();
        plr.Inventory.Amount("TestReserveBullets").Should().Be(70);
        plr.Weapon.Should().BeSameAs(quadWep);
        plr.PendingWeapon.Should().BeNull();
    }

    [Fact(DisplayName = "WEAPON.NO_AUTO_SWITCH on DECORATE and ZScript weapons prevents auto-switching even with SwitchPreference Always")]
    public void WeaponNoAutoSwitchPreventsAutoSwitchOnPickup()
    {
        var world = LoadTestWorld(nameof(WeaponNoAutoSwitchPreventsAutoSwitchOnPickup), WeaponSwitch.Always);
        var plr = world.Player;

        var quadDef = world.EntityManager.DefinitionComposer.GetByExactName("TestQuadSG")!;
        plr.GiveWeapon(quadDef, giveDefaultAmmo: false, autoSwitch: false, amount: 1);
        var quadWep = plr.Inventory.Weapons.GetWeapon("TestQuadSG")!;
        plr.Weapon = quadWep;
        plr.AnimationWeapon = quadWep;
        plr.PendingWeapon = null;

        // Brand-new DECORATE +WEAPON.NO_AUTO_SWITCH weapon (without owning its upgrade) must not auto-switch
        var decItem = world.EntityManager.Create("TestPistol", plr.Position)!;
        world.PerformItemPickup(plr, decItem);
        decItem.IsDisposed.Should().BeTrue();
        plr.Inventory.Weapons.OwnsWeapon("TestPistol").Should().BeTrue();
        plr.Weapon.Should().BeSameAs(quadWep);
        plr.PendingWeapon.Should().BeNull();

        // Brand-new ZScript +WEAPON.NO_AUTO_SWITCH weapon must not auto-switch and must expose bNO_AUTO_SWITCH=true
        var zsDef = world.EntityManager.DefinitionComposer.GetByExactName("TestNoAutoSwitchZWeapon")!;
        zsDef.Flags.WeaponNoAutoSwitch().Should().BeTrue();
        var zsItem = world.EntityManager.Create("TestNoAutoSwitchZWeapon", plr.Position)!;
        world.PerformItemPickup(plr, zsItem);
        zsItem.IsDisposed.Should().BeTrue();
        plr.Inventory.Weapons.OwnsWeapon("TestNoAutoSwitchZWeapon").Should().BeTrue();
        plr.Weapon.Should().BeSameAs(quadWep);
        plr.PendingWeapon.Should().BeNull();
    }

    [Fact(DisplayName = "PSprite 0-tic state loop yields cleanly, recovers when cleared, switches on PendingWeapon, and unstucks saved 0-tic frames")]
    public void PlayerSpriteZeroTicLoopRecoversAndAllowsWeaponSwitch()
    {
        var world = LoadTestWorld(nameof(PlayerSpriteZeroTicLoopRecoversAndAllowsWeaponSwitch), WeaponSwitch.Never);
        var plr = world.Player;

        var loopDef = world.EntityManager.DefinitionComposer.GetByExactName("TestLoopingWeapon")!;
        var quadDef = world.EntityManager.DefinitionComposer.GetByExactName("TestQuadSG")!;
        var triggerDef = world.EntityManager.DefinitionComposer.GetByExactName("TestLoopTrigger")!;

        plr.GiveWeapon(loopDef, giveDefaultAmmo: false, autoSwitch: false, amount: 1);
        plr.GiveWeapon(quadDef, giveDefaultAmmo: false, autoSwitch: false, amount: 1);
        var loopWep = plr.Inventory.Weapons.GetWeapon("TestLoopingWeapon")!;
        var quadWep = plr.Inventory.Weapons.GetWeapon("TestQuadSG")!;

        plr.ChangeWeapon(loopWep);
        for (int t = 0; t < 80; t++)
        {
            world.Tick();
            if (ReferenceEquals(plr.Weapon, loopWep) && loopWep.ReadyState)
                break;
        }
        plr.Weapon.Should().BeSameAs(loopWep);
        loopWep.ReadyState.Should().BeTrue();

        // 1. Trigger a 0-tic infinite loop on the weapon PSprite; it must not permanently freeze the weapon
        plr.Inventory.SetOrAddExact(triggerDef, 1);
        world.Tick();
        world.Tick();
        // Now clear the loop condition: on the very next tick, TickPlayerSprite must resume from CurrentTick==0
        plr.Inventory.Remove("TestLoopTrigger", 1);
        world.Tick();
        world.Tick();
        loopWep.ReadyState.Should().BeTrue("weapon must recover cleanly once the 0-tic loop condition clears");
        loopWep.FrameState.CurrentTick.Should().BeGreaterThan(0);

        // 2. Simulate loading a savegame stuck on a non-null 0-tic frame (like savegame24.hsg) with PendingWeapon set
        loopWep.ReadyState = false;
        loopWep.FrameState.FrameIndex = loopWep.Definition.States.Labels["Ready"];
        loopWep.FrameState.Frame = Helion.World.WorldStatic.Frames[loopWep.FrameState.FrameIndex];
        loopWep.FrameState.CurrentTick = 0;
        plr.ChangeWeapon(quadWep);
        for (int t = 0; t < 60; t++)
        {
            world.Tick();
            if (ReferenceEquals(plr.Weapon, quadWep) && quadWep.ReadyState)
                break;
        }
        plr.Weapon.Should().BeSameAs(quadWep, "a saved non-null 0-tic weapon frame must resume and complete weapon switching");
        quadWep.ReadyState.Should().BeTrue();

        // 3. Switch back to TestLoopingWeapon, trigger the 0-tic loop continuously, and switch away while loop is active
        plr.ChangeWeapon(loopWep);
        for (int t = 0; t < 60; t++)
        {
            world.Tick();
            if (ReferenceEquals(plr.Weapon, loopWep) && loopWep.ReadyState)
                break;
        }
        plr.Inventory.SetOrAddExact(triggerDef, 1);
        world.Tick();
        plr.ChangeWeapon(quadWep);
        for (int t = 0; t < 60; t++)
        {
            world.Tick();
            if (ReferenceEquals(plr.Weapon, quadWep) && quadWep.ReadyState)
                break;
        }
        plr.Weapon.Should().BeSameAs(quadWep, "PendingWeapon must break out of a live 0-tic weapon loop and complete switching");
        quadWep.ReadyState.Should().BeTrue();
    }

    private sealed class InlineTextEntry(string path, string content)
        : Entry(new EntryPath(path), Helion.Resources.ResourceNamespace.Global, 0)
    {
        private readonly byte[] m_bytes = System.Text.Encoding.UTF8.GetBytes(content);
        public override Archive Parent => null!;
        public override byte[] ReadData() => m_bytes;
        public override byte[] ReadDataAsync() => m_bytes;
        public override System.IO.Stream GetStream() => new System.IO.MemoryStream(m_bytes, writable: false);
        public override void ExtractToFile(string path) => System.IO.File.WriteAllBytes(path, m_bytes);
    }
}
