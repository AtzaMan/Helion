using System;

namespace Helion.Resources.Definitions.Decorate.Properties.Enums;

[Flags]
public enum DecorateSpecialActivationType
{
    Default = 0,
    ThingActs = 1 << 0,
    TriggerActs = 1 << 1,
    ThingTargets = 1 << 2,
    TriggerTargets = 1 << 3,
    MonsterTrigger = 1 << 4,
    MissileTrigger = 1 << 5,
    ClearSpecial = 1 << 6,
    NoDeathSpecial = 1 << 7,
    Activate = 1 << 8,
    Deactivate = 1 << 9,
    Switch = 1 << 10,
}
