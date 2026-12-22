using System;

namespace Helion.World;

[Flags]
public enum DamageEntityOptions
{
    Default = 0,
    IgnoreNullDamageSource = 1 << 0,
    NoArmor = 1 << 1,
    NoProtect = 1 << 2,
    NoFactor = 1 << 3,
    Forced = 1 << 4,
    NoPain = 1 << 5
}
