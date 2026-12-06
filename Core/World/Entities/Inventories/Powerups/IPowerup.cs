using Helion.Graphics;
using Helion.Models;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Players;

namespace Helion.World.Entities.Inventories.Powerups;

public interface IPowerup
{
    EntityDefinition EntityDefinition { get; }
    EntityDefinition? GiverDefinition => null;
    PowerupType PowerupType { get; }
    Color? DrawColor { get; }
    float DrawAlpha { get; }
    bool DrawPowerupEffect { get; }
    bool DrawEffectActive { get; }
    PowerupEffectType EffectType { get; }
    public int Ticks { get; }
    public int EffectTicks { get; }
    double GetDamageFactor(string? customDamageType) => 1.0;
    double GetSpeedMultiplier() => 1.0;
    InventoryTickStatus Tick(Player player);
    void Reset();
    void Destroy();
    PowerupModel ToPowerupModel();
}
