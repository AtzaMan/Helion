using System.Collections.Generic;
using Helion.Geometry.Vectors;
using Helion.Models;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Util;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Players;
using NLog;
using static Helion.Util.Assertion.Assert;

namespace Helion.World.Entities.Inventories;

public class Weapon : InventoryItem, ITickable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public const int PsprFlagPowDouble = 4; // ZDoom PSPF_POWDOUBLE

    public struct OverlayMetadata
    {
        public Vec2D Offset;
        public Vec2D Scale;
        public float Alpha;
        public int Flags;
        public RenderStyle RenderStyle;
        public static OverlayMetadata Default => new() { Scale = Vec2D.One, Alpha = 1f, Flags = PsprFlagPowDouble, RenderStyle = RenderStyle.Normal };
    }

    public readonly Player Owner;
    public FrameState FrameState;
    public FrameState FlashState;
    public Dictionary<int, FrameState>? Overlays;
    public Dictionary<int, OverlayMetadata>? OverlayMeta;
    private List<int>? m_overlayKeysBuffer;
    private int m_nextAutoOverlayLayer = 10000;

    public readonly EntityDefinition? AmmoDefinition;
    public readonly EntityDefinition? AmmoDefinition2;
    public readonly string AmmoSprite;

    public bool ReadyToFire;
    public bool ReadyToAltFire;
    public bool ReadyState;
    public bool IsAltFire;
    public Helion.ZScript.Runtime.ZScriptObject? ScriptInstance;
    public int WeaponStateFlags => (ReadyState ? 1 : 0)
        | (ReadyToFire ? 4 : 0)
        | (ReadyToAltFire ? 8 : 0)
        | (ReadyToFire || ReadyToAltFire ? (1 | 32 | 64) : 0);

    public bool HasAltFire => Definition.States.Labels.ContainsKey(Constants.FrameStates.AltFire);

    private bool m_tryingToFire;
    private bool m_tryingToAltFire;

    public int KickBack => Definition.Properties.Weapons.DefaultKickBack ? WorldStatic.World.GameInfo.DefKickBack : 
        Definition.Properties.Weapons.KickBack;

    public Weapon(EntityDefinition definition, Player owner,
        FrameStateModel? frameStateModel = null, FrameStateModel? flashStateModel = null) :
        base(definition, 1)
    {
        Precondition(definition.IsType(EntityDefinitionType.Weapon), "Trying to create a weapon from a non-weapon type");

        Owner = owner;

        if (frameStateModel == null)
            FrameState = new FrameState(FrameStateOptions.PlayerSprite);
        else
            FrameState = new FrameState(owner, frameStateModel.Value);

        if (flashStateModel == null)
            FlashState = new FrameState(FrameStateOptions.None);
        else
            FlashState = new FrameState(owner, flashStateModel.Value);

        AmmoDefinition = WorldStatic.EntityManager.DefinitionComposer.GetAmmoDefinition(definition.Properties.Weapons.AmmoType);
        if (!string.IsNullOrEmpty(definition.Properties.Weapons.AmmoType2))
            AmmoDefinition2 = WorldStatic.EntityManager.DefinitionComposer.GetAmmoDefinition(definition.Properties.Weapons.AmmoType2);
        AmmoSprite = string.Empty;

        if (AmmoDefinition != null)
        {
            if (AmmoDefinition.Properties.Inventory.Icon.Length > 0)
            {
                AmmoSprite = AmmoDefinition.Properties.Inventory.Icon;
            }
            else if (AmmoDefinition.States.Labels.TryGetValue(Constants.FrameStates.Spawn, out int frame))
            {
                var table = WorldStatic.World.ArchiveCollection.Definitions.EntityFrameTable;
                if (frame < table.Frames.Count)
                    AmmoSprite = table.Frames[frame].Sprite + "A0";
            }
        }
    }

    public void SetFlashState(EntityFrame frame)
    {
        Owner.WeaponFlashState = true;
        FlashState.SetState(Owner, frame);
        Owner.WeaponFlashState = false;
    }

    public void RequestFire()
    {
        m_tryingToFire = true;
    }

    public void RequestAltFire()
    {
        m_tryingToAltFire = true;
    }

    public void SetFireState()
    {
        IsAltFire = false;
        FrameState.SetState(Owner, Definition, Constants.FrameStates.Fire);
    }

    public void SetAltFireState()
    {
        IsAltFire = true;
        if (!FrameState.SetState(Owner, Definition, Constants.FrameStates.AltFire, warn: false))
            Log.Warn("Unable to find AltFire state for weapon {0}", Definition.Name);
    }

    public void SetFlashState(int offset = 0)
    {
        Owner.WeaponFlashState = true;
        string label = IsAltFire && offset == 0 && Definition.States.Labels.ContainsKey(Constants.FrameStates.AltFlash)
            ? Constants.FrameStates.AltFlash
            : Constants.FrameStates.Flash;
        FlashState.SetState(Owner, Definition, label, offset, false);
        Owner.WeaponFlashState = false;
    }

    public void SetFlashState(string label)
    {
        if (string.IsNullOrEmpty(label))
        {
            SetFlashState();
            return;
        }
        Owner.WeaponFlashState = true;
        FlashState.SetState(Owner, Definition, label, 0, false);
        Owner.WeaponFlashState = false;
    }

    public void SetReadyState()
    {
        IsAltFire = false;
        FrameState.SetState(Owner, Definition, Constants.FrameStates.Ready);
    }

    public bool SetOverlay(int layer, string stateLabel, bool noOverride = false)
    {
        if (string.IsNullOrEmpty(stateLabel))
        {
            if (layer != 0 && Overlays != null)
                Overlays.Remove(layer);
            return false;
        }

        if (layer == 0)
            layer = m_nextAutoOverlayLayer++;

        Overlays ??= new Dictionary<int, FrameState>();
        if (noOverride && Overlays.ContainsKey(layer))
            return false;

        var ov = new FrameState(FrameStateOptions.PlayerSprite);
        Owner.WeaponFlashState = true;
        bool ok = ov.SetState(Owner, Definition, stateLabel, 0, warn: false);
        Owner.WeaponFlashState = false;
        if (!ok)
            return false;

        if (!ov.Frame.IsNullFrame)
            Overlays[layer] = ov;
        else
            Overlays.Remove(layer);
        return true;
    }

    public void ClearOverlays(int start = int.MinValue, int stop = int.MaxValue)
    {
        if (Overlays == null)
            return;
        if (start == int.MinValue && stop == int.MaxValue)
        {
            Overlays.Clear();
            OverlayMeta?.Clear();
            return;
        }
        m_overlayKeysBuffer ??= new List<int>(4);
        m_overlayKeysBuffer.Clear();
        foreach (int k in Overlays.Keys)
            if (k >= start && k <= stop)
                m_overlayKeysBuffer.Add(k);
        for (int i = 0; i < m_overlayKeysBuffer.Count; i++)
        {
            Overlays.Remove(m_overlayKeysBuffer[i]);
            OverlayMeta?.Remove(m_overlayKeysBuffer[i]);
        }
    }

    public void SetOverlayOffset(int layer, double x, double y, int flags = 0)
    {
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing) ? existing : OverlayMetadata.Default;
        bool keepX = (flags & 1) != 0;
        bool keepY = (flags & 2) != 0;
        bool add = (flags & 4) != 0;
        if (!keepX) meta.Offset.X = add ? meta.Offset.X + x : x;
        if (!keepY) meta.Offset.Y = add ? meta.Offset.Y + y : y;
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayAlpha(int layer, float alpha)
    {
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing) ? existing : OverlayMetadata.Default;
        meta.Alpha = System.Math.Clamp(alpha, 0f, 1f);
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayFlags(int layer, int flags, bool set)
    {
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing) ? existing : OverlayMetadata.Default;
        meta.Flags = set ? (meta.Flags | flags) : (meta.Flags & ~flags);
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayRenderStyle(int layer, RenderStyle style)
    {
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing) ? existing : OverlayMetadata.Default;
        meta.RenderStyle = style;
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayScale(int layer, double sx, double sy, int flags = 0)
    {
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing) ? existing : OverlayMetadata.Default;
        bool add = (flags & 4) != 0;
        meta.Scale.X = add ? meta.Scale.X + sx : sx;
        meta.Scale.Y = add ? meta.Scale.Y + sy : sy;
        OverlayMeta[layer] = meta;
    }

    public void Tick()
    {
        ReadyState = false;
        ReadyToFire = false;
        ReadyToAltFire = false;

        // CF_DOUBLEFIRINGSPEED (524288) or PowerDoubleFiringSpeed: match GZDoom PSprite::Tick (bPowDouble)
        bool doubleSpeed = (Owner.ScriptCheatsMask & 524288) != 0 ||
            Owner.Inventory.IsPowerupActive(Powerups.PowerupType.DoubleFiringSpeed);

        FrameState.TickPlayerSprite(Owner, doubleSpeed && !FrameState.Frame.IsNullFrame);

        Owner.WeaponFlashState = true;
        FlashState.TickPlayerSprite(Owner, doubleSpeed && !FlashState.Frame.IsNullFrame);
        TickOverlays(doubleSpeed);
        Owner.WeaponFlashState = false;

        if (m_tryingToFire && ReadyToFire)
        {
            SetToFireState();
            ReadyState = false;
            ReadyToFire = false;
            ReadyToAltFire = false;
        }
        else if (m_tryingToAltFire && ReadyToAltFire)
        {
            SetAltFireState();
            ReadyState = false;
            ReadyToFire = false;
            ReadyToAltFire = false;
        }

        m_tryingToFire = false;
        m_tryingToAltFire = false;
    }

    private void TickOverlays(bool doubleSpeed)
    {
        if (Overlays == null || Overlays.Count == 0)
            return;

        m_overlayKeysBuffer ??= new List<int>(4);
        m_overlayKeysBuffer.Clear();
        foreach (int key in Overlays.Keys)
            m_overlayKeysBuffer.Add(key);

        for (int i = 0; i < m_overlayKeysBuffer.Count; i++)
        {
            int key = m_overlayKeysBuffer[i];
            if (!Overlays.TryGetValue(key, out var ov))
                continue;

            bool ovDouble = doubleSpeed && !ov.Frame.IsNullFrame &&
                (OverlayMeta == null || !OverlayMeta.TryGetValue(key, out var meta) || (meta.Flags & PsprFlagPowDouble) != 0);
            ov.TickPlayerSprite(Owner, ovDouble);
            if (ov.Frame.IsNullFrame || ov.Frame.BranchType == Resources.Definitions.Decorate.States.ActorStateBranch.Stop)
                Overlays.Remove(key);
            else
                Overlays[key] = ov;
        }
    }

    private void SetToFireState()
    {
        IsAltFire = false;
        if (!FrameState.SetState(Owner, Definition, Constants.FrameStates.Fire))
            Log.Warn("Unable to find Fire state for weapon {0}", Definition.Name);
    }

    public override string ToString() => Definition.Name;
}
