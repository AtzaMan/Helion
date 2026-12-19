using Helion.World.Entities.Players;
using System.Collections.Generic;

namespace Helion.Models;

public class PlayerModel : EntityModel
{
    // JSON calls default constructor so the list allocations are in static Create methods
    public static PlayerModel Create()
    {
        return new()
        {
            Inventory = InventoryModel.Create(),
            Cheats = []
        };
    }

    public int Number;
    public new double PitchRadians;
    public int DamageCount;
    public int BonusCount;
    public int ExtraLight;
    public bool IsJumping;
    public int JumpTics;
    public int DeathTics;
    public double ViewHeight;
    public double ViewZ;
    public double DeltaViewHeight;
    public double Bob;
    public double? WeaponBobX;
    public double? WeaponBobY;
    public int? Killer;
    public int? Attacker;
    public int KillCount;
    public int ItemCount;
    public int SecretsFound;
    public string? Weapon;
    public string? PendingWeapon;
    public string? AnimationWeapon;
    public double WeaponOffsetX;
    public double WeaponOffsetY;
    public int WeaponSlot;
    public int WeaponSubSlot;
    public InventoryModel Inventory = null!;
    public FrameStateModel? AnimationWeaponFrame;
    public FrameStateModel? WeaponFlashFrame;
    public List<WeaponOverlayModel>? WeaponOverlays;
    public List<int> Cheats = null!;
    public bool AttackDown;
    public PlayerStats PlayerStats;
    public int? AirTicks;
    public Dictionary<string, int>? ScriptAmmoCapacities;
    public double? ScriptSpeedMultiplier;
    public double? ScriptJumpZ;
    public int? ScriptSpawnHealthOverride;
    public int? ScriptCrosshair;
    public int ScriptCheatsMask;
    public string? UnmorphedPlayerClass;
    public int? PreMorphHealth;
    public string? PreMorphWeapon;
    public string? MorphWeapon;
    public int? ActiveMorphStyle;
    public string? ActiveUnmorphFlash;
}

public struct WeaponOverlayModel
{
    public int Layer;
    public FrameStateModel Frame;
    public double OffsetX;
    public double OffsetY;
    public double ScaleX;
    public double ScaleY;
    public double PivotX;
    public double PivotY;
    public double Rotation;
    public float Alpha;
    public int Flags;
    public int RenderStyle;
    public int? SpriteIndexOverride;
    public int? FrameOverride;
}
