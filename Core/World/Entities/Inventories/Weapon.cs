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

    public const int PsprFlagAddWeapon = 1;       // ZDoom PSPF_ADDWEAPON
    public const int PsprFlagAddBob = 2;          // ZDoom PSPF_ADDBOB
    public const int PsprFlagPowDouble = 4;       // ZDoom PSPF_POWDOUBLE
    public const int PsprFlagFlip = 16;           // ZDoom PSPF_FLIP
    public const int PsprFlagMirror = 32;         // ZDoom PSPF_MIRROR
    public const int PsprFlagAlpha = 64;          // ZDoom PSPF_ALPHA
    public const int PsprFlagRenderStyle = 128;   // ZDoom PSPF_RENDERSTYLE
    public const int PsprFlagForceStyle = 256;    // ZDoom PSPF_FORCESTYLE
    public const int PsprFlagForceAlpha = 512;    // ZDoom PSPF_FORCEALPHA
    public const int PsprFlagInterpolate = 1024;  // ZDoom PSPF_INTERPOLATE
    public const int PsprFlagPivotPercent = 4096; // ZDoom PSPF_PIVOTPERCENT

    public struct OverlayMetadata
    {
        public Vec2D Offset;
        public Vec2D PrevOffset;
        public Vec2D Scale;
        public Vec2D Pivot;
        public double Rotation;
        public float Alpha;
        public int Flags;
        public RenderStyle RenderStyle;
        public int SpriteIndexOverride;
        public int FrameOverride;
        public bool SpawnedThisTick;

        public static OverlayMetadata Default => DefaultOverlay;

        public static OverlayMetadata DefaultOverlay => new()
        {
            Offset = Vec2D.Zero,
            PrevOffset = Vec2D.Zero,
            Scale = Vec2D.One,
            Pivot = Vec2D.Zero,
            Alpha = 1f,
            Flags = PsprFlagAddWeapon | PsprFlagAddBob | PsprFlagPowDouble,
            RenderStyle = RenderStyle.Normal,
            SpriteIndexOverride = -1,
            FrameOverride = -1,
            SpawnedThisTick = false
        };

        public static OverlayMetadata DefaultWeapon => new()
        {
            Offset = new Vec2D(0, Constants.WeaponTop),
            PrevOffset = new Vec2D(0, Constants.WeaponTop),
            Scale = Vec2D.One,
            Pivot = Vec2D.Zero,
            Alpha = 1f,
            Flags = PsprFlagAddBob | PsprFlagPowDouble,
            RenderStyle = RenderStyle.Normal,
            SpriteIndexOverride = -1,
            FrameOverride = -1
        };
    }

    public readonly Player Owner;
    public FrameState FrameState;
    public FrameState FlashState;
    public Dictionary<int, FrameState>? Overlays;
    public Dictionary<int, OverlayMetadata>? OverlayMeta;
    private Dictionary<int, int>? m_overlayVersions;
    private List<int>? m_overlayKeysBuffer;
    private List<int>? m_clearOverlayKeysBuffer;
    private int m_nextAutoOverlayLayer = 10000;
    private int m_nextOverlayVersion = 1;
    private int m_weaponLayerVersion = 1;
    private int m_flashLayerVersion = 1;

    public readonly EntityDefinition? AmmoDefinition;
    public readonly EntityDefinition? AmmoDefinition2;
    public readonly string AmmoSprite;

    public bool ReadyToFire;
    public bool ReadyToAltFire;
    public bool ReadyState;
    public bool IsAltFire;
    public bool IsDetached;
    public Helion.ZScript.Runtime.ZScriptObject? ScriptInstance;
    public int WeaponStateFlags => (ReadyState ? 1 : 0)
        | (ReadyToFire ? 4 : 0)
        | (ReadyToAltFire ? 8 : 0)
        | (ReadyToFire || ReadyToAltFire ? (1 | 32 | 64) : 0);

    public bool HasAltFire => Definition.States.Labels.ContainsKey(Constants.FrameStates.AltFire);

    private bool m_tryingToFire;
    private bool m_tryingToAltFire;
    private int m_pendingActionStateFrame = -1;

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

    public int GetOverlayVersion(int layer)
    {
        if (layer == 1)
            return m_weaponLayerVersion;
        if (layer == 1000)
            return m_flashLayerVersion;
        return m_overlayVersions != null && m_overlayVersions.TryGetValue(layer, out int version) ? version : 0;
    }

    private int BumpOverlayVersion(int layer)
    {
        int next = unchecked(++m_nextOverlayVersion);
        if (next == 0)
            next = unchecked(++m_nextOverlayVersion);
        if (layer == 1)
            return m_weaponLayerVersion = next;
        if (layer == 1000)
            return m_flashLayerVersion = next;
        m_overlayVersions ??= new Dictionary<int, int>();
        m_overlayVersions[layer] = next;
        return next;
    }

    public void RemoveOverlay(int layer)
    {
        if (layer == 1)
            return;
        if (layer == 1000)
        {
            BumpOverlayVersion(1000);
            int prevLayer = FrameState.ActivePlayerSpriteLayer;
            bool prevFlash = Owner.WeaponFlashState;
            FrameState.ActivePlayerSpriteLayer = 1000;
            Owner.WeaponFlashState = true;
            try
            {
                FlashState.SetState(Owner, Definition, "NULL", 0, warn: false);
            }
            finally
            {
                Owner.WeaponFlashState = prevFlash;
                FrameState.ActivePlayerSpriteLayer = prevLayer;
            }
            OverlayMeta?.Remove(1000);
            return;
        }
        Overlays?.Remove(layer);
        OverlayMeta?.Remove(layer);
        m_overlayVersions?.Remove(layer);
    }

    public void SetOverlayFrame(int layer, EntityFrame? frame)
    {
        if (frame == null)
        {
            RemoveOverlay(layer);
            return;
        }

        if (layer == 1)
        {
            ReadyState = false;
            ReadyToFire = false;
            ReadyToAltFire = false;
            m_tryingToFire = false;
            m_tryingToAltFire = false;
            m_pendingActionStateFrame = -1;
            ClearOverlaySpriteOverrides(1);
            BumpOverlayVersion(1);
            int prevLayer = FrameState.ActivePlayerSpriteLayer;
            bool prevFlash = Owner.WeaponFlashState;
            FrameState.ActivePlayerSpriteLayer = 1;
            Owner.WeaponFlashState = false;
            try
            {
                FrameState.SetState(Owner, frame);
            }
            finally
            {
                Owner.WeaponFlashState = prevFlash;
                FrameState.ActivePlayerSpriteLayer = prevLayer;
            }
            return;
        }

        if (layer == 1000)
        {
            SetFlashState(frame);
            return;
        }

        Overlays ??= new Dictionary<int, FrameState>();
        var ov = Overlays.TryGetValue(layer, out var existing) ? existing : new FrameState(FrameStateOptions.PlayerSprite);
        int myVersion = BumpOverlayVersion(layer);
        Overlays[layer] = ov;
        int prevOvLayer = FrameState.ActivePlayerSpriteLayer;
        bool prevOvFlash = Owner.WeaponFlashState;
        FrameState.ActivePlayerSpriteLayer = layer;
        Owner.WeaponFlashState = true;
        try
        {
            ov.SetState(Owner, frame);
        }
        finally
        {
            Owner.WeaponFlashState = prevOvFlash;
            FrameState.ActivePlayerSpriteLayer = prevOvLayer;
        }
        if (GetOverlayVersion(layer) != myVersion)
            return;
        if (!ov.Frame.IsNullFrame)
            Overlays[layer] = ov;
        else
            RemoveOverlay(layer);
    }

    public void SetFlashState(EntityFrame frame)
    {
        BumpOverlayVersion(1000);
        int prevLayer = FrameState.ActivePlayerSpriteLayer;
        bool prevFlash = Owner.WeaponFlashState;
        FrameState.ActivePlayerSpriteLayer = 1000;
        Owner.WeaponFlashState = true;
        try
        {
            FlashState.SetState(Owner, frame);
        }
        finally
        {
            Owner.WeaponFlashState = prevFlash;
            FrameState.ActivePlayerSpriteLayer = prevLayer;
        }
    }

    public void RequestFire()
    {
        m_tryingToFire = true;
    }

    public void RequestAltFire()
    {
        m_tryingToAltFire = true;
    }

    public void RequestActionState(int frameIndex)
    {
        m_pendingActionStateFrame = frameIndex;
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
        BumpOverlayVersion(1000);
        int prevLayer = FrameState.ActivePlayerSpriteLayer;
        bool prevFlash = Owner.WeaponFlashState;
        FrameState.ActivePlayerSpriteLayer = 1000;
        Owner.WeaponFlashState = true;
        try
        {
            string label = IsAltFire && offset == 0 && Definition.States.Labels.ContainsKey(Constants.FrameStates.AltFlash)
                ? Constants.FrameStates.AltFlash
                : Constants.FrameStates.Flash;
            FlashState.SetState(Owner, Definition, label, offset, false);
        }
        finally
        {
            Owner.WeaponFlashState = prevFlash;
            FrameState.ActivePlayerSpriteLayer = prevLayer;
        }
    }

    public void SetFlashState(string label)
    {
        if (string.IsNullOrEmpty(label))
        {
            SetFlashState();
            return;
        }
        BumpOverlayVersion(1000);
        int prevLayer = FrameState.ActivePlayerSpriteLayer;
        bool prevFlash = Owner.WeaponFlashState;
        FrameState.ActivePlayerSpriteLayer = 1000;
        Owner.WeaponFlashState = true;
        try
        {
            FlashState.SetState(Owner, Definition, label, 0, false);
        }
        finally
        {
            Owner.WeaponFlashState = prevFlash;
            FrameState.ActivePlayerSpriteLayer = prevLayer;
        }
    }

    public void SetReadyState()
    {
        IsAltFire = false;
        FrameState.SetState(Owner, Definition, Constants.FrameStates.Ready);
    }

    public bool HasOverlayLayer(int layer)
    {
        if (layer == 1)
            return true;
        if (layer == 1000)
            return !FlashState.Frame.IsNullFrame && FlashState.Frame.BranchType != Resources.Definitions.Decorate.States.ActorStateBranch.Stop;
        return Overlays != null && Overlays.ContainsKey(layer);
    }

    public bool SetOverlay(int layer, string stateLabel, bool noOverride = false)
    {
        if (layer == 1)
        {
            if (string.IsNullOrEmpty(stateLabel))
                return false;
            if (noOverride && !FrameState.Frame.IsNullFrame)
                return false;
            ReadyState = false;
            ReadyToFire = false;
            ReadyToAltFire = false;
            m_tryingToFire = false;
            m_tryingToAltFire = false;
            m_pendingActionStateFrame = -1;
            ClearOverlaySpriteOverrides(1);
            BumpOverlayVersion(1);
            int prevWeaponLayer = FrameState.ActivePlayerSpriteLayer;
            bool prevWeaponFlash = Owner.WeaponFlashState;
            FrameState.ActivePlayerSpriteLayer = 1;
            Owner.WeaponFlashState = false;
            try
            {
                return FrameState.SetState(Owner, Definition, stateLabel, 0, warn: false);
            }
            finally
            {
                Owner.WeaponFlashState = prevWeaponFlash;
                FrameState.ActivePlayerSpriteLayer = prevWeaponLayer;
            }
        }

        if (layer == 1000)
        {
            if (string.IsNullOrEmpty(stateLabel))
            {
                RemoveOverlay(1000);
                return false;
            }
            bool flashExisted = HasOverlayLayer(1000);
            if (noOverride && flashExisted)
                return false;
            OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
            if (!flashExisted)
                OverlayMeta[1000] = OverlayMetadata.DefaultOverlay;
            else
                ClearOverlaySpriteOverrides(1000);
            BumpOverlayVersion(1000);
            int prevFlashLayer = FrameState.ActivePlayerSpriteLayer;
            bool prevFlashFlag = Owner.WeaponFlashState;
            FrameState.ActivePlayerSpriteLayer = 1000;
            Owner.WeaponFlashState = true;
            bool flashOk;
            try
            {
                flashOk = FlashState.SetState(Owner, Definition, stateLabel, 0, warn: false);
            }
            finally
            {
                Owner.WeaponFlashState = prevFlashFlag;
                FrameState.ActivePlayerSpriteLayer = prevFlashLayer;
            }
            if (!flashOk || FlashState.Frame.IsNullFrame)
                OverlayMeta.Remove(1000);
            return flashOk;
        }

        if (string.IsNullOrEmpty(stateLabel))
        {
            if (layer != 0)
                RemoveOverlay(layer);
            return false;
        }

        if (layer == 0)
            layer = m_nextAutoOverlayLayer++;

        Overlays ??= new Dictionary<int, FrameState>();
        bool existed = Overlays.ContainsKey(layer);
        if (noOverride && existed)
            return false;

        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        bool deferSameTick = layer > 1;
        if (!existed)
        {
            var defMeta = OverlayMetadata.DefaultOverlay;
            defMeta.SpawnedThisTick = deferSameTick;
            OverlayMeta[layer] = defMeta;
        }
        else
        {
            ClearOverlaySpriteOverrides(layer);
            var existingMeta = OverlayMeta.TryGetValue(layer, out var m) ? m : OverlayMetadata.DefaultOverlay;
            existingMeta.Offset = Vec2D.Zero;
            existingMeta.PrevOffset = Vec2D.Zero;
            existingMeta.SpawnedThisTick = deferSameTick;
            OverlayMeta[layer] = existingMeta;
        }

        // Register the layer and version before SetState so tick-0 actions on the target state
        // (e.g. A_OverlayFlags / A_OverlayOffset / A_ClearOverlays / A_Overlay) observe it cleanly
        // and self-clearing / self-replacing aborts the 0-tic chain without writing back stale state.
        var ov = new FrameState(FrameStateOptions.PlayerSprite);
        int myVersion = BumpOverlayVersion(layer);
        Overlays[layer] = ov;
        int prevLayer = FrameState.ActivePlayerSpriteLayer;
        bool prevFlashState = Owner.WeaponFlashState;
        FrameState.ActivePlayerSpriteLayer = layer;
        Owner.WeaponFlashState = true;
        bool ok;
        try
        {
            ok = ov.SetState(Owner, Definition, stateLabel, 0, warn: false);
        }
        finally
        {
            Owner.WeaponFlashState = prevFlashState;
            FrameState.ActivePlayerSpriteLayer = prevLayer;
        }
        if (GetOverlayVersion(layer) != myVersion)
            return ok;

        if (!ok)
        {
            if (!existed)
                RemoveOverlay(layer);
            return false;
        }

        if (!ov.Frame.IsNullFrame)
        {
            Overlays[layer] = ov;
            // Match GZDoom DPSprite::firsttic: snap PrevOffset to Offset after initial SetState so
            // tick-0 A_OverlayOffset(..., WOF_INTERPOLATE) (e.g. FirstPersonLegsStand at Y=230)
            // does not interpolate from (0, 0) across the center of the screen on its first frame.
            if (OverlayMeta.TryGetValue(layer, out var initMeta))
            {
                initMeta.PrevOffset = initMeta.Offset;
                OverlayMeta[layer] = initMeta;
            }
        }
        else
        {
            RemoveOverlay(layer);
        }
        return true;
    }

    public void ClearOverlaySpriteOverrides(int layer)
    {
        if (OverlayMeta == null || !OverlayMeta.TryGetValue(layer, out var meta))
            return;
        if (meta.SpriteIndexOverride != -1 || meta.FrameOverride != -1)
        {
            meta.SpriteIndexOverride = -1;
            meta.FrameOverride = -1;
            OverlayMeta[layer] = meta;
        }
    }

    public void ClearOverlays(int start = int.MinValue, int stop = int.MaxValue)
    {
        if (start == 0 && stop == 0)
        {
            start = int.MinValue;
            stop = int.MaxValue;
        }
        if (Overlays == null && m_overlayVersions == null)
            return;
        if (start == int.MinValue && stop == int.MaxValue)
        {
            Overlays?.Clear();
            m_overlayVersions?.Clear();
            if (OverlayMeta != null)
            {
                bool hasWeaponMeta = OverlayMeta.TryGetValue(1, out var weaponMeta);
                OverlayMeta.Clear();
                if (hasWeaponMeta)
                    OverlayMeta[1] = weaponMeta;
            }
            return;
        }
        m_clearOverlayKeysBuffer ??= new List<int>(4);
        m_clearOverlayKeysBuffer.Clear();
        if (Overlays != null)
        {
            foreach (int k in Overlays.Keys)
                if (k >= start && k <= stop)
                    m_clearOverlayKeysBuffer.Add(k);
        }
        if (m_overlayVersions != null)
        {
            foreach (int k in m_overlayVersions.Keys)
                if (k >= start && k <= stop && (Overlays == null || !Overlays.ContainsKey(k)))
                    m_clearOverlayKeysBuffer.Add(k);
        }
        for (int i = 0; i < m_clearOverlayKeysBuffer.Count; i++)
        {
            int k = m_clearOverlayKeysBuffer[i];
            Overlays?.Remove(k);
            OverlayMeta?.Remove(k);
            m_overlayVersions?.Remove(k);
        }
    }

    public void SetOverlayOffset(int layer, double x, double y, int flags = 0)
    {
        bool keepX = (flags & 1) != 0;
        bool keepY = (flags & 2) != 0;
        bool add = (flags & 4) != 0;
        bool interp = (flags & 8) != 0; // WOF_INTERPOLATE

        if (layer == 1)
        {
            if (!keepX) Owner.WeaponOffset.X = add ? Owner.WeaponOffset.X + x : x;
            if (!keepY) Owner.WeaponOffset.Y = add ? Owner.WeaponOffset.Y + y : y;
            if (!interp) Owner.PrevWeaponOffset = Owner.WeaponOffset;
            return;
        }

        if (!HasOverlayLayer(layer))
            return;

        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing) ? existing : OverlayMetadata.DefaultOverlay;
        if (!keepX) meta.Offset.X = add ? meta.Offset.X + x : x;
        if (!keepY) meta.Offset.Y = add ? meta.Offset.Y + y : y;
        if (!interp) meta.PrevOffset = meta.Offset;
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayPrevOffset(int layer, double? x, double? y)
    {
        if (layer == 1)
        {
            if (x.HasValue) Owner.PrevWeaponOffset.X = x.Value;
            if (y.HasValue) Owner.PrevWeaponOffset.Y = y.Value;
            return;
        }

        if (!HasOverlayLayer(layer))
            return;

        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing) ? existing : OverlayMetadata.DefaultOverlay;
        if (x.HasValue) meta.PrevOffset.X = x.Value;
        if (y.HasValue) meta.PrevOffset.Y = y.Value;
        OverlayMeta[layer] = meta;
    }

    public void ResetOverlayInterpolation(int layer)
    {
        if (layer == 1)
        {
            Owner.PrevWeaponOffset = Owner.WeaponOffset;
            return;
        }

        if (OverlayMeta != null && OverlayMeta.TryGetValue(layer, out var meta))
        {
            meta.PrevOffset = meta.Offset;
            OverlayMeta[layer] = meta;
        }
    }

    public void SetOverlaySprite(int layer, int spriteIndex)
    {
        if (!HasOverlayLayer(layer))
            return;
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing)
            ? existing
            : (layer == 1 ? OverlayMetadata.DefaultWeapon : OverlayMetadata.DefaultOverlay);
        meta.SpriteIndexOverride = spriteIndex;
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayFrame(int layer, int frame)
    {
        if (!HasOverlayLayer(layer))
            return;
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing)
            ? existing
            : (layer == 1 ? OverlayMetadata.DefaultWeapon : OverlayMetadata.DefaultOverlay);
        meta.FrameOverride = frame;
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayAlpha(int layer, float alpha)
    {
        if (!HasOverlayLayer(layer))
            return;
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing)
            ? existing
            : (layer == 1 ? OverlayMetadata.DefaultWeapon : OverlayMetadata.DefaultOverlay);
        meta.Alpha = System.Math.Clamp(alpha, 0f, 1f);
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayFlags(int layer, int flags, bool set)
    {
        if (!HasOverlayLayer(layer))
            return;
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing)
            ? existing
            : (layer == 1 ? OverlayMetadata.DefaultWeapon : OverlayMetadata.DefaultOverlay);
        meta.Flags = set ? (meta.Flags | flags) : (meta.Flags & ~flags);
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayRenderStyle(int layer, RenderStyle style)
    {
        if (!HasOverlayLayer(layer))
            return;
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing)
            ? existing
            : (layer == 1 ? OverlayMetadata.DefaultWeapon : OverlayMetadata.DefaultOverlay);
        meta.RenderStyle = style;
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayScale(int layer, double sx, double sy, int flags = 0)
    {
        if (!HasOverlayLayer(layer))
            return;
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing)
            ? existing
            : (layer == 1 ? OverlayMetadata.DefaultWeapon : OverlayMetadata.DefaultOverlay);
        bool add = (flags & 4) != 0;
        meta.Scale.X = add ? meta.Scale.X + sx : sx;
        meta.Scale.Y = add ? meta.Scale.Y + sy : sy;
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayRotate(int layer, double degrees, int flags = 0)
    {
        if (!HasOverlayLayer(layer))
            return;
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing)
            ? existing
            : (layer == 1 ? OverlayMetadata.DefaultWeapon : OverlayMetadata.DefaultOverlay);
        bool add = (flags & 4) != 0;
        meta.Rotation = add ? meta.Rotation + degrees : degrees;
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayPivot(int layer, double px, double py, int flags = 0)
    {
        if (!HasOverlayLayer(layer))
            return;
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing)
            ? existing
            : (layer == 1 ? OverlayMetadata.DefaultWeapon : OverlayMetadata.DefaultOverlay);
        bool add = (flags & 4) != 0;
        meta.Pivot.X = add ? meta.Pivot.X + px : px;
        meta.Pivot.Y = add ? meta.Pivot.Y + py : py;
        OverlayMeta[layer] = meta;
    }

    public void SetOverlayPivotAlign(int layer, int halign, int valign)
    {
        if (!HasOverlayLayer(layer))
            return;
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>();
        var meta = OverlayMeta.TryGetValue(layer, out var existing)
            ? existing
            : (layer == 1 ? OverlayMetadata.DefaultWeapon : OverlayMetadata.DefaultOverlay);
        double px = halign switch { 1 => 0.5, 2 => 1.0, _ => 0.0 };
        double py = valign switch { 1 => 0.5, 2 => 1.0, _ => 0.0 };
        meta.Pivot = new Vec2D(px, py);
        OverlayMeta[layer] = meta;
    }

    public void Tick()
    {
        if (Owner.IsDisposed || Owner.PlayerState == PlayerState.Ignore || !ReferenceEquals(Owner.AnimationWeapon, this))
            return;

        ReadyState = false;
        ReadyToFire = false;
        ReadyToAltFire = false;
        m_pendingActionStateFrame = -1;

        // CF_DOUBLEFIRINGSPEED (524288) or PowerDoubleFiringSpeed: match GZDoom PSprite::Tick (bPowDouble)
        bool doubleSpeed = (Owner.ScriptCheatsMask & 524288) != 0 ||
            Owner.Inventory.IsPowerupActive(Powerups.PowerupType.DoubleFiringSpeed);

        // Tick overlays with layer < 1 before the main weapon (matching GZDoom PSprite ascending-layer order)
        Owner.WeaponFlashState = true;
        TickOverlays(doubleSpeed, belowWeapon: true);
        Owner.WeaponFlashState = false;

        if (Owner.IsDisposed || Owner.PlayerState == PlayerState.Ignore || !ReferenceEquals(Owner.AnimationWeapon, this))
            return;

        if (FrameState.CurrentTick == 1 || (doubleSpeed && FrameState.CurrentTick == 2))
            ClearOverlaySpriteOverrides(1);
        int prevLayer = FrameState.ActivePlayerSpriteLayer;
        FrameState.ActivePlayerSpriteLayer = 1;
        try
        {
            FrameState.TickPlayerSprite(Owner, doubleSpeed && !FrameState.Frame.IsNullFrame);
        }
        finally
        {
            FrameState.ActivePlayerSpriteLayer = prevLayer;
        }

        if (Owner.IsDisposed || Owner.PlayerState == PlayerState.Ignore || !ReferenceEquals(Owner.AnimationWeapon, this))
            return;

        Owner.WeaponFlashState = true;
        if (OverlayMeta != null && OverlayMeta.TryGetValue(1000, out var flashMeta))
        {
            flashMeta.PrevOffset = flashMeta.Offset;
            if (FlashState.CurrentTick == 1 || (doubleSpeed && FlashState.CurrentTick == 2))
            {
                flashMeta.SpriteIndexOverride = -1;
                flashMeta.FrameOverride = -1;
            }
            OverlayMeta[1000] = flashMeta;
        }
        FrameState.ActivePlayerSpriteLayer = 1000;
        try
        {
            FlashState.TickPlayerSprite(Owner, doubleSpeed && !FlashState.Frame.IsNullFrame);
        }
        finally
        {
            FrameState.ActivePlayerSpriteLayer = prevLayer;
        }

        if (Owner.IsDisposed || Owner.PlayerState == PlayerState.Ignore || !ReferenceEquals(Owner.AnimationWeapon, this))
        {
            Owner.WeaponFlashState = false;
            return;
        }

        TickOverlays(doubleSpeed, belowWeapon: false);
        Owner.WeaponFlashState = false;

        if (Owner.IsDisposed || Owner.PlayerState == PlayerState.Ignore || !ReferenceEquals(Owner.AnimationWeapon, this))
            return;

        if (m_pendingActionStateFrame >= 0)
        {
            int targetFrame = m_pendingActionStateFrame;
            m_pendingActionStateFrame = -1;
            ReadyState = false;
            ReadyToFire = false;
            ReadyToAltFire = false;
            ClearOverlaySpriteOverrides(1);
            int prevActionLayer = FrameState.ActivePlayerSpriteLayer;
            FrameState.ActivePlayerSpriteLayer = 1;
            try
            {
                FrameState.SetFrameIndex(Owner, targetFrame);
            }
            finally
            {
                FrameState.ActivePlayerSpriteLayer = prevActionLayer;
            }
        }
        else if (m_tryingToFire && ReadyToFire)
        {
            ReadyState = false;
            ReadyToFire = false;
            ReadyToAltFire = false;
            ClearOverlaySpriteOverrides(1);
            SetToFireState();
        }
        else if (m_tryingToAltFire && ReadyToAltFire)
        {
            ReadyState = false;
            ReadyToFire = false;
            ReadyToAltFire = false;
            ClearOverlaySpriteOverrides(1);
            SetAltFireState();
        }

        m_tryingToFire = false;
        m_tryingToAltFire = false;
        m_pendingActionStateFrame = -1;
    }

    private void TickOverlays(bool doubleSpeed, bool belowWeapon)
    {
        if (Overlays == null || Overlays.Count == 0)
            return;

        m_overlayKeysBuffer ??= new List<int>(4);
        m_overlayKeysBuffer.Clear();
        foreach (int key in Overlays.Keys)
        {
            if (belowWeapon ? key < 1 : key > 1)
                m_overlayKeysBuffer.Add(key);
        }
        if (m_overlayKeysBuffer.Count > 1)
            m_overlayKeysBuffer.Sort();

        int prevLayer = FrameState.ActivePlayerSpriteLayer;
        for (int i = 0; i < m_overlayKeysBuffer.Count; i++)
        {
            if (Owner.IsDisposed || Owner.PlayerState == PlayerState.Ignore || !ReferenceEquals(Owner.AnimationWeapon, this))
                break;

            int key = m_overlayKeysBuffer[i];
            if (!Overlays.TryGetValue(key, out var ov))
                continue;

            int myVersion = GetOverlayVersion(key);
            if (myVersion == 0)
                myVersion = BumpOverlayVersion(key);

            if (OverlayMeta != null && OverlayMeta.TryGetValue(key, out var curMeta))
            {
                if (curMeta.SpawnedThisTick)
                {
                    curMeta.SpawnedThisTick = false;
                    OverlayMeta[key] = curMeta;
                    continue;
                }

                bool ovDouble = doubleSpeed && !ov.Frame.IsNullFrame && (curMeta.Flags & PsprFlagPowDouble) != 0;
                curMeta.PrevOffset = curMeta.Offset;
                if (ov.CurrentTick == 1 || (ovDouble && ov.CurrentTick == 2))
                {
                    curMeta.SpriteIndexOverride = -1;
                    curMeta.FrameOverride = -1;
                }
                OverlayMeta[key] = curMeta;

                FrameState.ActivePlayerSpriteLayer = key;
                try
                {
                    ov.TickPlayerSprite(Owner, ovDouble);
                }
                finally
                {
                    FrameState.ActivePlayerSpriteLayer = prevLayer;
                }
            }
            else
            {
                bool ovDouble = doubleSpeed && !ov.Frame.IsNullFrame;
                FrameState.ActivePlayerSpriteLayer = key;
                try
                {
                    ov.TickPlayerSprite(Owner, ovDouble);
                }
                finally
                {
                    FrameState.ActivePlayerSpriteLayer = prevLayer;
                }
            }

            // If the overlay cleared or replaced itself during TickPlayerSprite (e.g. A_ClearOverlays / A_Overlay),
            // do not overwrite the new/cleared state with the stale local struct copy.
            if (GetOverlayVersion(key) != myVersion)
                continue;

            if (ov.Frame.IsNullFrame)
                RemoveOverlay(key);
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

    public List<WeaponOverlayModel>? ToOverlayModels()
    {
        if (Overlays == null || Overlays.Count == 0)
            return null;

        var list = new List<WeaponOverlayModel>(Overlays.Count);
        foreach (var kv in Overlays)
        {
            if (kv.Value.Frame.IsNullFrame)
                continue;

            var meta = OverlayMeta != null && OverlayMeta.TryGetValue(kv.Key, out var existing)
                ? existing
                : OverlayMetadata.DefaultOverlay;

            list.Add(new WeaponOverlayModel
            {
                Layer = kv.Key,
                Frame = kv.Value.ToFrameStateModel(),
                OffsetX = Entity.SanitizeFinite(meta.Offset.X),
                OffsetY = Entity.SanitizeFinite(meta.Offset.Y),
                ScaleX = Entity.SanitizeFinite(meta.Scale.X, 1.0),
                ScaleY = Entity.SanitizeFinite(meta.Scale.Y, 1.0),
                PivotX = Entity.SanitizeFinite(meta.Pivot.X),
                PivotY = Entity.SanitizeFinite(meta.Pivot.Y),
                Rotation = Entity.SanitizeFinite(meta.Rotation),
                Alpha = Entity.SanitizeFiniteFloat(meta.Alpha, 1.0f),
                Flags = meta.Flags,
                RenderStyle = (int)meta.RenderStyle,
                SpriteIndexOverride = meta.SpriteIndexOverride >= 0 ? meta.SpriteIndexOverride : null,
                FrameOverride = meta.FrameOverride >= 0 ? meta.FrameOverride : null
            });
        }

        return list.Count > 0 ? list : null;
    }

    public void RestoreOverlays(List<WeaponOverlayModel>? overlayModels)
    {
        if (overlayModels == null || overlayModels.Count == 0)
            return;

        Overlays ??= new Dictionary<int, FrameState>(overlayModels.Count);
        OverlayMeta ??= new Dictionary<int, OverlayMetadata>(overlayModels.Count);

        for (int i = 0; i < overlayModels.Count; i++)
        {
            var m = overlayModels[i];
            if ((uint)m.Frame.FrameIndex >= (uint)WorldStatic.Frames.Count)
                continue;

            var frameModel = m.Frame;
            frameModel.PlayerSprite = true;
            var ov = new FrameState(Owner, frameModel);
            if (ov.Frame.IsNullFrame)
                continue;

            Overlays[m.Layer] = ov;
            var offset = new Vec2D(m.OffsetX, m.OffsetY);
            OverlayMeta[m.Layer] = new OverlayMetadata
            {
                Offset = offset,
                PrevOffset = offset,
                Scale = new Vec2D(m.ScaleX == 0 ? 1.0 : m.ScaleX, m.ScaleY == 0 ? 1.0 : m.ScaleY),
                Pivot = new Vec2D(m.PivotX, m.PivotY),
                Rotation = m.Rotation,
                Alpha = m.Alpha,
                Flags = m.Flags,
                RenderStyle = (RenderStyle)m.RenderStyle,
                SpriteIndexOverride = m.SpriteIndexOverride ?? -1,
                FrameOverride = m.FrameOverride ?? -1,
                SpawnedThisTick = false
            };
        }
    }

    public override string ToString() => Definition.Name;
}
