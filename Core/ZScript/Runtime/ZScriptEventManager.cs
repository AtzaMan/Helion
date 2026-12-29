using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Helion.Resources.Definitions.ZDoom;
using Helion.World.Entities;
using Helion.World.Geometry.Lines;
using NLog;

namespace Helion.ZScript.Runtime;

public sealed class ZScriptCVar
{
    public string Name { get; }
    public CVarInfoType Type { get; }
    public string DefaultValue { get; }
    public int DefaultIntValue { get; private set; }
    public double DefaultFloatValue { get; private set; }
    public bool DefaultBoolValue { get; private set; }
    public int IntValue { get; private set; }
    public double FloatValue { get; private set; }
    public bool BoolValue { get; private set; }
    public string StringValue { get; private set; }
    public event Action<ZScriptCVar>? ValueChanged;
    internal ZScriptObject? CachedWrapper;
    internal bool HasQuiescentReaders;
    internal bool HasCheckReplacementReaders;
    internal bool HasIdleLookReaders;

    public ZScriptCVar(CVarInfoEntry entry, string? value = null)
    {
        Name = entry.Name;
        Type = entry.Type;
        DefaultValue = entry.DefaultValue ?? string.Empty;
        ParseDefaults(DefaultValue);
        StringValue = value ?? DefaultValue;
        ParseFromString(StringValue);
    }

    public ZScriptCVar(string name, CVarInfoType type, string defaultVal)
    {
        Name = name;
        Type = type;
        DefaultValue = defaultVal ?? string.Empty;
        ParseDefaults(DefaultValue);
        StringValue = DefaultValue;
        ParseFromString(StringValue);
    }

    public void ResetToDefault() => SetString(DefaultValue);

    private void ParseDefaults(string s)
    {
        if (bool.TryParse(s, out bool b))
        {
            DefaultBoolValue = b;
            DefaultIntValue = b ? 1 : 0;
            DefaultFloatValue = DefaultIntValue;
            return;
        }
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
        {
            DefaultIntValue = iv;
            DefaultFloatValue = iv;
            DefaultBoolValue = iv != 0;
            return;
        }
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
        {
            DefaultFloatValue = dv;
            DefaultIntValue = (int)dv;
            DefaultBoolValue = Math.Abs(dv) > 1e-9;
        }
    }

    public void SetInt(int v)
    {
        string previous = StringValue;
        IntValue = v;
        FloatValue = v;
        BoolValue = v != 0;
        StringValue = v.ToString(CultureInfo.InvariantCulture);
        NotifyValueChanged(previous);
    }

    public void SetBool(bool v)
    {
        string previous = StringValue;
        BoolValue = v;
        IntValue = v ? 1 : 0;
        FloatValue = IntValue;
        StringValue = v ? "true" : "false";
        NotifyValueChanged(previous);
    }

    public void SetFloat(double v)
    {
        string previous = StringValue;
        FloatValue = v;
        IntValue = (int)v;
        BoolValue = Math.Abs(v) > 1e-9;
        StringValue = v.ToString(CultureInfo.InvariantCulture);
        NotifyValueChanged(previous);
    }

    public void SetString(string v)
    {
        string previous = StringValue;
        StringValue = v ?? string.Empty;
        ParseFromString(StringValue);
        NotifyValueChanged(previous);
    }

    private void NotifyValueChanged(string previous)
    {
        if (!StringValue.Equals(previous, StringComparison.Ordinal))
            ValueChanged?.Invoke(this);
    }

    private void ParseFromString(string s)
    {
        if (bool.TryParse(s, out bool b))
        {
            BoolValue = b;
            IntValue = b ? 1 : 0;
            FloatValue = IntValue;
            return;
        }
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
        {
            IntValue = iv;
            FloatValue = iv;
            BoolValue = iv != 0;
            return;
        }
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
        {
            FloatValue = dv;
            IntValue = (int)dv;
            BoolValue = Math.Abs(dv) > 1e-9;
        }
    }
}

/// <summary>
/// Manages registered ZScript StaticEventHandler and EventHandler instances (ordered by Order)
/// and dispatches world, entity, player, input, and UI render events cleanly.
/// </summary>
public sealed class ZScriptEventManager
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly struct HandlerDispatchEntry
    {
        public readonly ZScriptObject Handler;
        public readonly ZScriptMethodInfo? WorldTick;
        public readonly ZScriptMethodInfo? UiTick;
        public readonly ZScriptMethodInfo? RenderOverlay;
        public readonly ZScriptMethodInfo? RenderUnderlay;
        public readonly ZScriptMethodInfo? WorldThingSpawned;
        public readonly ZScriptMethodInfo? WorldThingDestroyed;
        public readonly ZScriptMethodInfo? WorldThingDied;
        public readonly ZScriptMethodInfo? WorldThingDamaged;
        public readonly ZScriptMethodInfo? WorldThingRevived;
        public readonly ZScriptMethodInfo? CheckReplacement;
        public readonly ZScriptMethodInfo? CheckReplacee;
        public readonly ZScriptMethodInfo? InputProcess;
        public readonly ZScriptMethodInfo? UiProcess;
        public readonly ZScriptMethodInfo? InterfaceProcess;
        public readonly ZScriptMethodInfo? NetworkCommandProcess;

        public HandlerDispatchEntry(ZScriptObject handler)
        {
            Handler = handler;
            WorldTick = ResolveHandlerMethod(handler, "WorldTick");
            UiTick = ResolveHandlerMethod(handler, "UiTick");
            RenderOverlay = ResolveHandlerMethod(handler, "RenderOverlay");
            RenderUnderlay = ResolveHandlerMethod(handler, "RenderUnderlay");
            WorldThingSpawned = ResolveHandlerMethod(handler, "WorldThingSpawned");
            WorldThingDestroyed = ResolveHandlerMethod(handler, "WorldThingDestroyed");
            WorldThingDied = ResolveHandlerMethod(handler, "WorldThingDied");
            WorldThingDamaged = ResolveHandlerMethod(handler, "WorldThingDamaged");
            WorldThingRevived = ResolveHandlerMethod(handler, "WorldThingRevived");
            CheckReplacement = ResolveHandlerMethod(handler, "CheckReplacement");
            CheckReplacee = ResolveHandlerMethod(handler, "CheckReplacee");
            InputProcess = ResolveHandlerMethod(handler, "InputProcess");
            UiProcess = ResolveHandlerMethod(handler, "UiProcess");
            InterfaceProcess = ResolveHandlerMethod(handler, "InterfaceProcess");
            NetworkCommandProcess = ResolveHandlerMethod(handler, "NetworkCommandProcess");
        }
    }

    private readonly ZScriptWorldRuntime m_runtime;
    private readonly List<ZScriptObject> m_handlers = [];
    private readonly HashSet<ZScriptObject> m_disabledHandlers = [];
    private readonly List<HandlerDispatchEntry> m_dispatchEntries = [];
    private readonly List<(ZScriptObject Handler, ZScriptMethodInfo Method)> m_thingSpawnedHandlers = [];
    private readonly List<(ZScriptObject Handler, ZScriptMethodInfo Method)> m_thingDestroyedHandlers = [];
    private readonly List<(ZScriptObject Handler, ZScriptMethodInfo Method)> m_checkReplacementHandlers = [];
    private readonly List<(ZScriptObject Handler, ZScriptMethodInfo Method)> m_checkReplaceeHandlers = [];
    private readonly ZScriptClass? m_worldEventClass;
    private readonly ZScriptClass? m_renderEventClass;
    private readonly ZScriptClass? m_playerEventClass;
    private readonly ZScriptClass? m_consoleEventClass;
    private readonly ZScriptClass? m_replaceEventClass;
    private readonly ZScriptClass? m_replacedEventClass;
    private readonly ZScriptClass? m_inputEventClass;
    private readonly ZScriptClass? m_uiEventClass;
    private readonly ZScriptClass? m_networkCommandClass;

    // Cached event field descriptors (eliminates recursive FindField dictionary lookups per event/frame)
    private readonly ZScriptFieldInfo? m_weThing;
    private readonly ZScriptFieldInfo? m_weInflictor;
    private readonly ZScriptFieldInfo? m_weDamageSource;
    private readonly ZScriptFieldInfo? m_weDamage;
    private readonly ZScriptFieldInfo? m_weDamageType;
    private readonly ZScriptFieldInfo? m_weDamageFlags;
    private readonly ZScriptFieldInfo? m_weDamageAngle;
    private readonly ZScriptFieldInfo? m_weActivatedLine;
    private readonly ZScriptFieldInfo? m_weActivationType;
    private readonly ZScriptFieldInfo? m_weShouldActivate;
    private readonly ZScriptFieldInfo? m_reViewPos;
    private readonly ZScriptFieldInfo? m_reViewAngle;
    private readonly ZScriptFieldInfo? m_reViewPitch;
    private readonly ZScriptFieldInfo? m_reViewRoll;
    private readonly ZScriptFieldInfo? m_reFracTic;
    private readonly ZScriptFieldInfo? m_reCamera;
    private readonly ZScriptFieldInfo? m_repReplacee;
    private readonly ZScriptFieldInfo? m_repReplacement;
    private readonly ZScriptFieldInfo? m_repIsFinal;
    private readonly ZScriptFieldInfo? m_repdReplacee;
    private readonly ZScriptFieldInfo? m_repdReplacement;
    private readonly ZScriptFieldInfo? m_repdIsFinal;

    // Reusable non-nested event objects (eliminates per-frame/per-spawn ZScriptObject + field-array allocations)
    private readonly ZScriptObject? m_reusableRenderEvent;
    private readonly ZScriptObject? m_reusableWorldEvent;
    private readonly ZScriptObject? m_reusableReplaceEvent;
    private readonly ZScriptObject? m_reusableReplacedEvent;
    private bool m_inRenderEvent;
    private bool m_inWorldEvent;
    private bool m_inCheckReplacement;
    private bool m_inCheckReplacee;
    private bool m_worldUnloadedFired;
    private bool m_hasRenderOverlayHandlers;
    private bool m_hasRenderUnderlayHandlers;
    private bool m_hasWorldThingSpawnedHandlers;
    private bool m_hasWorldThingDestroyedHandlers;
    private bool m_hasWorldThingDiedHandlers;
    private bool m_hasWorldThingDamagedHandlers;
    private bool m_hasWorldThingRevivedHandlers;
    private bool m_hasCheckReplacementHandlers;
    private bool m_hasCheckReplaceeHandlers;
    private bool m_hasInputProcessHandlers;
    private bool m_hasUiProcessHandlers;

    public bool HasHandlers => m_handlers.Count > 0;
    public bool HasRenderOverlayHandlers => m_hasRenderOverlayHandlers;
    public bool HasRenderUnderlayHandlers => m_hasRenderUnderlayHandlers;
    public bool HasCheckReplacementHandlers => m_hasCheckReplacementHandlers;
    public bool HasCheckReplaceeHandlers => m_hasCheckReplaceeHandlers;
    public bool HasInputProcessHandlers => m_hasInputProcessHandlers;
    public bool HasUiProcessHandlers => m_hasUiProcessHandlers;
    public IReadOnlyList<ZScriptObject> Handlers => m_handlers;

    public ZScriptEventManager(ZScriptWorldRuntime runtime)
    {
        m_runtime = runtime;
        var prog = runtime.Program;
        m_worldEventClass = prog.FindClass("WorldEvent");
        m_renderEventClass = prog.FindClass("RenderEvent");
        m_playerEventClass = prog.FindClass("PlayerEvent");
        m_consoleEventClass = prog.FindClass("ConsoleEvent");
        m_replaceEventClass = prog.FindClass("ReplaceEvent");
        m_replacedEventClass = prog.FindClass("ReplacedEvent");
        m_inputEventClass = prog.FindClass("InputEvent");
        m_uiEventClass = prog.FindClass("UiEvent");
        m_networkCommandClass = prog.FindClass("NetworkCommand");

        if (m_worldEventClass != null)
        {
            m_weThing = m_worldEventClass.FindField("Thing");
            m_weInflictor = m_worldEventClass.FindField("Inflictor");
            m_weDamageSource = m_worldEventClass.FindField("DamageSource");
            m_weDamage = m_worldEventClass.FindField("Damage");
            m_weDamageType = m_worldEventClass.FindField("DamageType");
            m_weDamageFlags = m_worldEventClass.FindField("DamageFlags");
            m_weDamageAngle = m_worldEventClass.FindField("DamageAngle");
            m_weActivatedLine = m_worldEventClass.FindField("ActivatedLine");
            m_weActivationType = m_worldEventClass.FindField("ActivationType");
            m_weShouldActivate = m_worldEventClass.FindField("ShouldActivate");
            m_reusableWorldEvent = m_worldEventClass.CreateInstance(0);
        }

        if (m_renderEventClass != null)
        {
            m_reViewPos = m_renderEventClass.FindField("ViewPos");
            m_reViewAngle = m_renderEventClass.FindField("ViewAngle");
            m_reViewPitch = m_renderEventClass.FindField("ViewPitch");
            m_reViewRoll = m_renderEventClass.FindField("ViewRoll");
            m_reFracTic = m_renderEventClass.FindField("FracTic");
            m_reCamera = m_renderEventClass.FindField("Camera");
            m_reusableRenderEvent = m_renderEventClass.CreateInstance(0);
        }

        if (m_replaceEventClass != null)
        {
            m_repReplacee = m_replaceEventClass.FindField("Replacee");
            m_repReplacement = m_replaceEventClass.FindField("Replacement");
            m_repIsFinal = m_replaceEventClass.FindField("IsFinal");
            m_reusableReplaceEvent = m_replaceEventClass.CreateInstance(0);
        }

        if (m_replacedEventClass != null)
        {
            m_repdReplacee = m_replacedEventClass.FindField("Replacee");
            m_repdReplacement = m_replacedEventClass.FindField("Replacement");
            m_repdIsFinal = m_replacedEventClass.FindField("IsFinal");
            m_reusableReplacedEvent = m_replacedEventClass.CreateInstance(0);
        }
    }

    private static ZScriptMethodInfo? ResolveHandlerMethod(ZScriptObject handler, string methodName)
    {
        var method = handler.Class.FindMethod(methodName);
        if (method == null || (method.Bytecode == null && method.Owner.Name.Equals("StaticEventHandler", StringComparison.OrdinalIgnoreCase)))
            return null;
        return method;
    }

    private readonly Dictionary<string, ZScriptObject?> m_handlerLookup = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (bool Cacheable, string? Replacement)> m_checkReplacementCache = new(StringComparer.OrdinalIgnoreCase);

    public void InvalidateCheckReplacementCache() => m_checkReplacementCache.Clear();

    private void RebuildDispatchCache()
    {
        m_checkReplacementCache.Clear();
        m_handlerLookup.Clear();
        m_dispatchEntries.Clear();
        m_thingSpawnedHandlers.Clear();
        m_thingDestroyedHandlers.Clear();
        m_checkReplacementHandlers.Clear();
        m_checkReplaceeHandlers.Clear();
        m_hasRenderOverlayHandlers = false;
        m_hasRenderUnderlayHandlers = false;
        m_hasWorldThingSpawnedHandlers = false;
        m_hasWorldThingDestroyedHandlers = false;
        m_hasWorldThingDiedHandlers = false;
        m_hasWorldThingDamagedHandlers = false;
        m_hasWorldThingRevivedHandlers = false;
        m_hasCheckReplacementHandlers = false;
        m_hasCheckReplaceeHandlers = false;
        m_hasInputProcessHandlers = false;
        m_hasUiProcessHandlers = false;

        for (int i = 0; i < m_handlers.Count; i++)
        {
            var handler = m_handlers[i];
            if (!IsHandlerEnabled(handler))
                continue;
            var entry = new HandlerDispatchEntry(handler);
            m_dispatchEntries.Add(entry);
            if (entry.RenderOverlay != null) m_hasRenderOverlayHandlers = true;
            if (entry.RenderUnderlay != null) m_hasRenderUnderlayHandlers = true;
            if (entry.WorldThingSpawned != null)
            {
                m_hasWorldThingSpawnedHandlers = true;
                m_thingSpawnedHandlers.Add((handler, entry.WorldThingSpawned));
            }
            if (entry.WorldThingDestroyed != null)
            {
                m_hasWorldThingDestroyedHandlers = true;
                m_thingDestroyedHandlers.Add((handler, entry.WorldThingDestroyed));
            }
            if (entry.WorldThingDied != null) m_hasWorldThingDiedHandlers = true;
            if (entry.WorldThingDamaged != null) m_hasWorldThingDamagedHandlers = true;
            if (entry.WorldThingRevived != null) m_hasWorldThingRevivedHandlers = true;
            if (entry.CheckReplacement != null)
            {
                m_hasCheckReplacementHandlers = true;
                m_checkReplacementHandlers.Add((handler, entry.CheckReplacement));
            }
            if (entry.CheckReplacee != null)
            {
                m_hasCheckReplaceeHandlers = true;
                m_checkReplaceeHandlers.Add((handler, entry.CheckReplacee));
            }
            if (entry.InputProcess != null) m_hasInputProcessHandlers = true;
            if (entry.UiProcess != null) m_hasUiProcessHandlers = true;
        }
    }

    public bool IsHandlerEnabled(ZScriptObject handler) =>
        m_disabledHandlers.Count == 0 || !m_disabledHandlers.Contains(handler);

    public void SetHandlerEnabled(ZScriptObject handler, bool enabled)
    {
        bool changed = enabled ? m_disabledHandlers.Remove(handler) : m_disabledHandlers.Add(handler);
        if (changed)
            RebuildDispatchCache();
    }

    public void RegisterFromGameInfo(IEnumerable<string> handlerClassNames)
    {
        foreach (var className in handlerClassNames)
            RegisterHandler(className);
        SortHandlers();
    }

    public ZScriptObject? RegisterHandler(string className)
    {
        var cls = m_runtime.Program.FindClass(className);
        if (cls == null || (!cls.IsStaticEventHandler && !cls.IsEventHandler))
            return null;

        // Avoid duplicate registration of same handler type
        foreach (var existing in m_handlers)
        {
            if (existing.Class == cls)
                return existing;
        }

        var handler = cls.CreateInstance(m_runtime.Thinkers.AllocateObjectId());
        m_handlers.Add(handler);
        InvokeSafe(handler, "OnRegister", ReadOnlySpan<ZScriptValue>.Empty);
        SortHandlers();
        return handler;
    }

    public void RestoreHandlers(List<ZScriptObject> restored)
    {
        // Preserve already-registered StaticEventHandlers (and any handlers absent from older v1 savegames)
        // so loading an older save never wipes out mod StaticEventHandlers like lk_GGKHandler.
        var kept = new List<ZScriptObject>();
        foreach (var existing in m_handlers)
        {
            bool replaced = false;
            for (int i = 0; i < restored.Count; i++)
            {
                if (restored[i].Class == existing.Class)
                {
                    replaced = true;
                    break;
                }
            }
            if (!replaced && existing.Class.IsStaticEventHandler)
                kept.Add(existing);
        }

        m_handlers.Clear();
        m_handlers.AddRange(kept);
        m_handlers.AddRange(restored);
        SortHandlers();
    }

    public void RestorePersistentStaticHandlers(List<ZScriptObject> restoredStaticHandlers)
    {
        for (int i = 0; i < restoredStaticHandlers.Count; i++)
        {
            var h = restoredStaticHandlers[i];
            int existingIdx = -1;
            for (int j = 0; j < m_handlers.Count; j++)
            {
                if (m_handlers[j].Class == h.Class)
                {
                    existingIdx = j;
                    break;
                }
            }
            if (existingIdx >= 0)
                m_handlers[existingIdx] = h;
            else
                m_handlers.Add(h);
        }
        SortHandlers();
    }

    public ZScriptObject? FindHandler(string className)
    {
        if (string.IsNullOrEmpty(className))
            return null;
        if (m_handlerLookup.TryGetValue(className, out var cached))
            return cached;
        for (int i = 0; i < m_handlers.Count; i++)
        {
            var h = m_handlers[i];
            if (h.Class.Name.Equals(className, StringComparison.OrdinalIgnoreCase) || h.Class.IsDescendantOf(className))
            {
                m_handlerLookup[className] = h;
                return h;
            }
        }
        m_handlerLookup[className] = null;
        return null;
    }

    public void SortHandlers()
    {
        m_handlers.Sort((a, b) => GetOrder(a).CompareTo(GetOrder(b)));
        RebuildDispatchCache();
    }

    private static int GetOrder(ZScriptObject obj)
    {
        var f = obj.Class.FindField("Order");
        return f != null ? obj.GetScriptField(f).AsInt() : 0;
    }

    public void OnNewGame()
    {
        if (!HasHandlers) return;
        for (int i = 0; i < m_handlers.Count; i++)
            InvokeSafe(m_handlers[i], "NewGame", ReadOnlySpan<ZScriptValue>.Empty);
    }

    public void UnregisterAll()
    {
        if (!HasHandlers) return;
        for (int i = 0; i < m_handlers.Count; i++)
            InvokeSafe(m_handlers[i], "OnUnregister", ReadOnlySpan<ZScriptValue>.Empty);
    }

    private const int WorldLoadedInstructionLimit = 16_000_000;

    public void OnWorldLoaded(bool isSaveGame, bool isReopen = false)
    {
        m_worldUnloadedFired = false;
        if (!HasHandlers || m_worldEventClass == null) return;
        var ev = m_worldEventClass.CreateInstance(0);
        SetField(ev, "IsSaveGame", ZScriptValue.FromBool(isSaveGame));
        SetField(ev, "IsReopen", ZScriptValue.FromBool(isReopen));
        int prevLimit = m_runtime.Vm.InstructionLimit;
        int scaledLimit = Math.Max(WorldLoadedInstructionLimit, Math.Min(64_000_000, m_runtime.World.EntityManager.EntityCount * 256));
        m_runtime.Vm.InstructionLimit = Math.Max(prevLimit, scaledLimit);
        try
        {
            Dispatch("WorldLoaded", ZScriptValue.FromRef(ev));
        }
        finally
        {
            m_runtime.Vm.InstructionLimit = prevLimit;
        }
    }

    public void OnWorldUnloaded(string nextMap)
    {
        if (m_worldUnloadedFired || !HasHandlers || m_worldEventClass == null) return;
        m_worldUnloadedFired = true;
        var ev = m_worldEventClass.CreateInstance(0);
        SetField(ev, "NextMap", ZScriptValue.FromString(nextMap ?? string.Empty));
        Dispatch("WorldUnloaded", ZScriptValue.FromRef(ev));
    }

    public void OnWorldTick()
    {
        if (m_dispatchEntries.Count == 0) return;
        for (int i = 0; i < m_dispatchEntries.Count; i++)
        {
            var entry = m_dispatchEntries[i];
            if (entry.WorldTick != null)
                InvokeMethodSafe(entry.Handler, entry.WorldTick, ReadOnlySpan<ZScriptValue>.Empty);
        }
    }

    public void OnUiTick()
    {
        if (m_dispatchEntries.Count == 0) return;
        for (int i = 0; i < m_dispatchEntries.Count; i++)
        {
            var entry = m_dispatchEntries[i];
            if (entry.UiTick != null)
                InvokeMethodSafe(entry.Handler, entry.UiTick, ReadOnlySpan<ZScriptValue>.Empty);
        }
    }

    private ZScriptObject AcquireWorldEvent(out bool borrowed)
    {
        if (!m_inWorldEvent && m_reusableWorldEvent != null)
        {
            m_inWorldEvent = true;
            borrowed = true;
            return m_reusableWorldEvent;
        }
        borrowed = false;
        return m_worldEventClass!.CreateInstance(0);
    }

    private void ReleaseWorldEvent(bool borrowed)
    {
        if (borrowed)
            m_inWorldEvent = false;
    }

    private static void SetCachedField(ZScriptObject obj, ZScriptFieldInfo? field, ZScriptValue val)
    {
        if (field != null)
            obj.SetScriptField(field, val);
    }

    public void OnWorldThingSpawned(Entity entity)
    {
        if (!m_hasWorldThingSpawnedHandlers || m_worldEventClass == null || entity.IsDisposed) return;
        var ev = AcquireWorldEvent(out bool borrowed);
        var thingObj = m_runtime.AcquireTransientEventEntity(entity, out bool transientThing);
        try
        {
            SetCachedField(ev, m_weThing, ZScriptValue.FromRef(thingObj));
            var evVal = ZScriptValue.FromRef(ev);
            var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
            for (int i = 0; i < m_thingSpawnedHandlers.Count; i++)
            {
                var (handler, method) = m_thingSpawnedHandlers[i];
                InvokeMethodSafe(handler, method, args);
            }
        }
        finally
        {
            if (borrowed)
                SetCachedField(ev, m_weThing, ZScriptValue.Null);
            m_runtime.ReleaseTransientEventEntity(entity, thingObj, transientThing);
            ReleaseWorldEvent(borrowed);
        }
    }

    public void OnWorldThingDestroyed(Entity entity)
    {
        if (!m_hasWorldThingDestroyedHandlers || m_worldEventClass == null) return;
        var ev = AcquireWorldEvent(out bool borrowed);
        var thingObj = m_runtime.AcquireTransientEventEntity(entity, out bool transientThing);
        try
        {
            SetCachedField(ev, m_weThing, ZScriptValue.FromRef(thingObj));
            var evVal = ZScriptValue.FromRef(ev);
            var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
            for (int i = 0; i < m_thingDestroyedHandlers.Count; i++)
            {
                var (handler, method) = m_thingDestroyedHandlers[i];
                InvokeMethodSafe(handler, method, args);
            }
        }
        finally
        {
            if (borrowed)
                SetCachedField(ev, m_weThing, ZScriptValue.Null);
            m_runtime.ReleaseTransientEventEntity(entity, thingObj, transientThing);
            ReleaseWorldEvent(borrowed);
        }
    }

    public void OnWorldThingDied(Entity entity, Entity? inflictor, Entity? source = null, string? damageType = null)
    {
        if (!entity.IsDisposed && entity.HasQuiescentScriptInventory)
            m_runtime.WakeEntityScriptInventory(entity);
        if (!m_hasWorldThingDiedHandlers || m_worldEventClass == null || entity.IsDisposed) return;
        var ev = AcquireWorldEvent(out bool borrowed);
        try
        {
            SetCachedField(ev, m_weThing, ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(entity)));
            SetCachedField(ev, m_weInflictor, inflictor != null && !inflictor.IsDisposed
                ? ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(inflictor))
                : ZScriptValue.Null);
            SetCachedField(ev, m_weDamageSource, source != null && !source.IsDisposed
                ? ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(source))
                : ZScriptValue.Null);
            SetCachedField(ev, m_weDamageType, ZScriptValue.FromInt(m_runtime.Program.Names.Intern(damageType ?? "Normal")));
            var evVal = ZScriptValue.FromRef(ev);
            var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
            for (int i = 0; i < m_dispatchEntries.Count; i++)
            {
                var entry = m_dispatchEntries[i];
                if (entry.WorldThingDied != null)
                    InvokeMethodSafe(entry.Handler, entry.WorldThingDied, args);
            }
        }
        finally
        {
            if (borrowed)
            {
                SetCachedField(ev, m_weThing, ZScriptValue.Null);
                SetCachedField(ev, m_weInflictor, ZScriptValue.Null);
                SetCachedField(ev, m_weDamageSource, ZScriptValue.Null);
                SetCachedField(ev, m_weDamageType, ZScriptValue.Zero);
            }
            ReleaseWorldEvent(borrowed);
        }
    }

    public void OnWorldThingDamaged(Entity target, Entity? source, int damage, Entity? inflictor = null, string? damageType = null, int damageFlags = 0, double damageAngle = 0)
    {
        if (!m_hasWorldThingDamagedHandlers || m_worldEventClass == null || target.IsDisposed) return;
        var ev = AcquireWorldEvent(out bool borrowed);
        try
        {
            SetCachedField(ev, m_weThing, ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(target)));
            SetCachedField(ev, m_weInflictor, inflictor != null && !inflictor.IsDisposed
                ? ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(inflictor))
                : ZScriptValue.Null);
            SetCachedField(ev, m_weDamageSource, source != null && !source.IsDisposed
                ? ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(source))
                : ZScriptValue.Null);
            SetCachedField(ev, m_weDamage, ZScriptValue.FromInt(damage));
            SetCachedField(ev, m_weDamageType, ZScriptValue.FromInt(m_runtime.Program.Names.Intern(damageType ?? "Normal")));
            SetCachedField(ev, m_weDamageFlags, ZScriptValue.FromInt(damageFlags));
            SetCachedField(ev, m_weDamageAngle, ZScriptValue.FromFloat(damageAngle));
            var evVal = ZScriptValue.FromRef(ev);
            var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
            for (int i = 0; i < m_dispatchEntries.Count; i++)
            {
                var entry = m_dispatchEntries[i];
                if (entry.WorldThingDamaged != null)
                    InvokeMethodSafe(entry.Handler, entry.WorldThingDamaged, args);
            }
        }
        finally
        {
            if (borrowed)
            {
                SetCachedField(ev, m_weThing, ZScriptValue.Null);
                SetCachedField(ev, m_weInflictor, ZScriptValue.Null);
                SetCachedField(ev, m_weDamageSource, ZScriptValue.Null);
                SetCachedField(ev, m_weDamage, ZScriptValue.Zero);
                SetCachedField(ev, m_weDamageType, ZScriptValue.Zero);
                SetCachedField(ev, m_weDamageFlags, ZScriptValue.Zero);
                SetCachedField(ev, m_weDamageAngle, ZScriptValue.FromFloat(0.0));
            }
            ReleaseWorldEvent(borrowed);
        }
    }

    public void OnWorldThingRevived(Entity entity)
    {
        if (!m_hasWorldThingRevivedHandlers || m_worldEventClass == null || entity.IsDisposed) return;
        var ev = AcquireWorldEvent(out bool borrowed);
        try
        {
            SetCachedField(ev, m_weThing, ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(entity)));
            var evVal = ZScriptValue.FromRef(ev);
            var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
            for (int i = 0; i < m_dispatchEntries.Count; i++)
            {
                var entry = m_dispatchEntries[i];
                if (entry.WorldThingRevived != null)
                    InvokeMethodSafe(entry.Handler, entry.WorldThingRevived, args);
            }
        }
        finally
        {
            if (borrowed)
                SetCachedField(ev, m_weThing, ZScriptValue.Null);
            ReleaseWorldEvent(borrowed);
        }
    }

    public bool OnWorldLinePreActivated(Entity activator, Line line, int activationType)
    {
        if (!HasHandlers || m_worldEventClass == null) return true;
        var ev = AcquireWorldEvent(out bool borrowed);
        try
        {
            SetCachedField(ev, m_weThing, ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(activator)));
            SetCachedField(ev, m_weActivatedLine, ZScriptValue.FromRef(m_runtime.WrapLine(line)));
            SetCachedField(ev, m_weActivationType, ZScriptValue.FromInt(activationType));
            SetCachedField(ev, m_weShouldActivate, ZScriptValue.FromBool(true));
            Dispatch("WorldLinePreActivated", ZScriptValue.FromRef(ev));
            return m_weShouldActivate == null || ev.GetScriptField(m_weShouldActivate).AsBool();
        }
        finally
        {
            if (borrowed)
            {
                SetCachedField(ev, m_weThing, ZScriptValue.Null);
                SetCachedField(ev, m_weActivatedLine, ZScriptValue.Null);
                SetCachedField(ev, m_weActivationType, ZScriptValue.Zero);
            }
            ReleaseWorldEvent(borrowed);
        }
    }

    public void OnWorldLineActivated(Entity activator, Line line, int activationType)
    {
        if (!HasHandlers || m_worldEventClass == null) return;
        var ev = AcquireWorldEvent(out bool borrowed);
        try
        {
            SetCachedField(ev, m_weThing, ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(activator)));
            SetCachedField(ev, m_weActivatedLine, ZScriptValue.FromRef(m_runtime.WrapLine(line)));
            SetCachedField(ev, m_weActivationType, ZScriptValue.FromInt(activationType));
            Dispatch("WorldLineActivated", ZScriptValue.FromRef(ev));
        }
        finally
        {
            if (borrowed)
            {
                SetCachedField(ev, m_weThing, ZScriptValue.Null);
                SetCachedField(ev, m_weActivatedLine, ZScriptValue.Null);
                SetCachedField(ev, m_weActivationType, ZScriptValue.Zero);
            }
            ReleaseWorldEvent(borrowed);
        }
    }

    public void OnPlayerEntered(int playerNumber, bool isReturn = false)
    {
        if (!HasHandlers || m_playerEventClass == null) return;
        var ev = m_playerEventClass.CreateInstance(0);
        SetField(ev, "PlayerNumber", ZScriptValue.FromInt(playerNumber));
        SetField(ev, "IsReturn", ZScriptValue.FromBool(isReturn));
        Dispatch("PlayerEntered", ZScriptValue.FromRef(ev));
    }

    public void OnPlayerSpawned(int playerNumber)
    {
        if (!HasHandlers || m_playerEventClass == null) return;
        var ev = m_playerEventClass.CreateInstance(0);
        SetField(ev, "PlayerNumber", ZScriptValue.FromInt(playerNumber));
        Dispatch("PlayerSpawned", ZScriptValue.FromRef(ev));
    }

    public void OnPlayerRespawned(int playerNumber)
    {
        if (!HasHandlers || m_playerEventClass == null) return;
        var ev = m_playerEventClass.CreateInstance(0);
        SetField(ev, "PlayerNumber", ZScriptValue.FromInt(playerNumber));
        Dispatch("PlayerRespawned", ZScriptValue.FromRef(ev));
    }

    public void OnPlayerDied(int playerNumber)
    {
        if (!HasHandlers || m_playerEventClass == null) return;
        var ev = m_playerEventClass.CreateInstance(0);
        SetField(ev, "PlayerNumber", ZScriptValue.FromInt(playerNumber));
        Dispatch("PlayerDied", ZScriptValue.FromRef(ev));
    }

    public void OnRenderOverlay(ZScriptVec3 viewPos, double yawDeg, double pitchDeg, double rollDeg, double fracTic, Entity? camera)
    {
        if (!m_hasRenderOverlayHandlers || m_renderEventClass == null) return;
        bool borrowed = !m_inRenderEvent && m_reusableRenderEvent != null;
        var ev = borrowed ? m_reusableRenderEvent! : m_renderEventClass.CreateInstance(0);
        if (borrowed) m_inRenderEvent = true;
        try
        {
            SetCachedField(ev, m_reViewPos, ZScriptValue.FromRef(viewPos));
            SetCachedField(ev, m_reViewAngle, ZScriptValue.FromFloat(yawDeg));
            SetCachedField(ev, m_reViewPitch, ZScriptValue.FromFloat(pitchDeg));
            SetCachedField(ev, m_reViewRoll, ZScriptValue.FromFloat(rollDeg));
            SetCachedField(ev, m_reFracTic, ZScriptValue.FromFloat(fracTic));
            SetCachedField(ev, m_reCamera, camera != null ? ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(camera)) : ZScriptValue.Null);
            var evVal = ZScriptValue.FromRef(ev);
            var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
            for (int i = 0; i < m_dispatchEntries.Count; i++)
            {
                var entry = m_dispatchEntries[i];
                if (entry.RenderOverlay != null)
                    InvokeMethodSafe(entry.Handler, entry.RenderOverlay, args);
            }
        }
        finally
        {
            if (borrowed)
            {
                SetCachedField(ev, m_reCamera, ZScriptValue.Null);
                m_inRenderEvent = false;
            }
        }
    }

    public void OnRenderUnderlay(ZScriptVec3 viewPos, double yawDeg, double pitchDeg, double rollDeg, double fracTic, Entity? camera)
    {
        if (!m_hasRenderUnderlayHandlers || m_renderEventClass == null) return;
        bool borrowed = !m_inRenderEvent && m_reusableRenderEvent != null;
        var ev = borrowed ? m_reusableRenderEvent! : m_renderEventClass.CreateInstance(0);
        if (borrowed) m_inRenderEvent = true;
        try
        {
            SetCachedField(ev, m_reViewPos, ZScriptValue.FromRef(viewPos));
            SetCachedField(ev, m_reViewAngle, ZScriptValue.FromFloat(yawDeg));
            SetCachedField(ev, m_reViewPitch, ZScriptValue.FromFloat(pitchDeg));
            SetCachedField(ev, m_reViewRoll, ZScriptValue.FromFloat(rollDeg));
            SetCachedField(ev, m_reFracTic, ZScriptValue.FromFloat(fracTic));
            SetCachedField(ev, m_reCamera, camera != null ? ZScriptValue.FromRef(m_runtime.GetOrWrapEntity(camera)) : ZScriptValue.Null);
            var evVal = ZScriptValue.FromRef(ev);
            var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
            for (int i = 0; i < m_dispatchEntries.Count; i++)
            {
                var entry = m_dispatchEntries[i];
                if (entry.RenderUnderlay != null)
                    InvokeMethodSafe(entry.Handler, entry.RenderUnderlay, args);
            }
        }
        finally
        {
            if (borrowed)
            {
                SetCachedField(ev, m_reCamera, ZScriptValue.Null);
                m_inRenderEvent = false;
            }
        }
    }

    public void OnNetworkEvent(int player, string name, bool isManual = false, int arg0 = 0, int arg1 = 0, int arg2 = 0)
    {
        if (!HasHandlers || m_consoleEventClass == null) return;
        var ev = m_consoleEventClass.CreateInstance(0);
        SetField(ev, "Player", ZScriptValue.FromInt(player));
        SetField(ev, "Name", ZScriptValue.FromString(name));
        SetField(ev, "IsManual", ZScriptValue.FromBool(isManual));
        PopulateConsoleEventArgs(ev, arg0, arg1, arg2);
        Dispatch("NetworkProcess", ZScriptValue.FromRef(ev));
    }

    public void OnConsoleProcess(int player, string name, bool isManual = false, int arg0 = 0, int arg1 = 0, int arg2 = 0)
    {
        if (!HasHandlers || m_consoleEventClass == null) return;
        var ev = m_consoleEventClass.CreateInstance(0);
        SetField(ev, "Player", ZScriptValue.FromInt(player));
        SetField(ev, "Name", ZScriptValue.FromString(name));
        SetField(ev, "IsManual", ZScriptValue.FromBool(isManual));
        PopulateConsoleEventArgs(ev, arg0, arg1, arg2);
        Dispatch("ConsoleProcess", ZScriptValue.FromRef(ev));
    }

    public void OnInterfaceEvent(int player, string name, int arg0 = 0, int arg1 = 0, int arg2 = 0)
    {
        if (!HasHandlers || m_consoleEventClass == null) return;
        var ev = m_consoleEventClass.CreateInstance(0);
        SetField(ev, "Player", ZScriptValue.FromInt(player));
        SetField(ev, "Name", ZScriptValue.FromString(name));
        SetField(ev, "IsManual", ZScriptValue.FromBool(false));
        PopulateConsoleEventArgs(ev, arg0, arg1, arg2);
        var evVal = ZScriptValue.FromRef(ev);
        var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
        for (int i = 0; i < m_dispatchEntries.Count; i++)
        {
            var entry = m_dispatchEntries[i];
            if (entry.InterfaceProcess != null)
                InvokeMethodSafe(entry.Handler, entry.InterfaceProcess, args);
        }
    }

    public void OnNetworkCommand(int player, string command, IReadOnlyList<ZScriptValue> payload)
    {
        if (!HasHandlers || m_networkCommandClass == null) return;
        var reader = new ZScriptNetworkCommandBuffer(player, command, payload);
        var cmdObj = m_networkCommandClass.CreateInstance(0, reader);
        var cmdVal = ZScriptValue.FromRef(cmdObj);
        var args = MemoryMarshal.CreateReadOnlySpan(ref cmdVal, 1);
        for (int i = 0; i < m_dispatchEntries.Count; i++)
        {
            var entry = m_dispatchEntries[i];
            if (entry.NetworkCommandProcess != null)
            {
                reader.ResetCursor();
                InvokeMethodSafe(entry.Handler, entry.NetworkCommandProcess, args);
            }
        }
    }

    private static void PopulateConsoleEventArgs(ZScriptObject ev, int arg0, int arg1, int arg2)
    {
        var argsField = ev.Class.FindField("Args");
        if (argsField == null) return;
        if (ev.GetScriptField(argsField).RefVal is not ZScriptArray arr)
        {
            arr = new ZScriptArray(ZScriptType.Int);
            ev.SetScriptField(argsField, ZScriptValue.FromRef(arr));
        }
        arr.Resize(3);
        arr.Set(0, ZScriptValue.FromInt(arg0));
        arr.Set(1, ZScriptValue.FromInt(arg1));
        arr.Set(2, ZScriptValue.FromInt(arg2));
    }

    public bool OnInputProcess(int type, int keyScan, int keyChar)
    {
        if (!HasHandlers || m_inputEventClass == null) return false;
        var ev = m_inputEventClass.CreateInstance(0);
        SetField(ev, "Type", ZScriptValue.FromInt(type));
        SetField(ev, "KeyScan", ZScriptValue.FromInt(keyScan));
        SetField(ev, "KeyChar", ZScriptValue.FromInt(keyChar));
        var evVal = ZScriptValue.FromRef(ev);
        var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
        for (int i = 0; i < m_handlers.Count; i++)
        {
            if (!IsHandlerEnabled(m_handlers[i])) continue;
            var m = ResolveHandlerMethod(m_handlers[i], "InputProcess");
            if (m != null && InvokeBoolMethodSafe(m_handlers[i], m, args))
                return true;
        }
        return false;
    }

    public bool OnUiProcess(int type, int mouseX, int mouseY)
    {
        if (!HasHandlers || m_uiEventClass == null) return false;
        var ev = m_uiEventClass.CreateInstance(0);
        SetField(ev, "Type", ZScriptValue.FromInt(type));
        SetField(ev, "MouseX", ZScriptValue.FromInt(mouseX));
        SetField(ev, "MouseY", ZScriptValue.FromInt(mouseY));
        var evVal = ZScriptValue.FromRef(ev);
        var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
        for (int i = 0; i < m_handlers.Count; i++)
        {
            if (!IsHandlerEnabled(m_handlers[i])) continue;
            var m = ResolveHandlerMethod(m_handlers[i], "UiProcess");
            if (m != null && InvokeBoolMethodSafe(m_handlers[i], m, args))
                return true;
        }
        return false;
    }

    public string? CheckReplacement(string className)
    {
        if (!m_hasCheckReplacementHandlers || m_inCheckReplacement || m_reusableReplaceEvent == null) return null;
        bool hasCached = m_checkReplacementCache.TryGetValue(className, out var cached);
        if (hasCached && cached.Cacheable)
            return cached.Replacement;

        var replaceeCls = m_runtime.Program.FindClass(className) ?? m_runtime.ResolveDynamicActorClass(className, null);
        if (replaceeCls == null) return null;

        m_inCheckReplacement = true;
        var ev = m_reusableReplaceEvent;
        var vm = m_runtime.Vm;
        bool canTrace = !hasCached && !vm.TraceTickPurity;
        if (canTrace)
        {
            vm.TraceTickPurity = true;
            vm.TraceAllowEventWrite = true;
            vm.TraceImpure = false;
            vm.TraceSelfEntity = null;
            vm.TraceWatchedChild = null;
            vm.TraceReadEventHandler = null;
            vm.TraceSelfObject = ev;
            vm.ClearTraceCVarReads();
        }
        try
        {
            SetCachedField(ev, m_repReplacee, ZScriptValue.FromRef(replaceeCls));
            SetCachedField(ev, m_repReplacement, ZScriptValue.Null);
            SetCachedField(ev, m_repIsFinal, ZScriptValue.FromBool(false));
            var evVal = ZScriptValue.FromRef(ev);
            var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
            for (int i = 0; i < m_checkReplacementHandlers.Count; i++)
            {
                var (handler, method) = m_checkReplacementHandlers[i];
                InvokeMethodSafe(handler, method, args);
                if (m_repIsFinal != null && ev.GetScriptField(m_repIsFinal).AsBool())
                    break;
            }

            string? result = m_repReplacement != null ? ExtractClassName(ev.GetScriptField(m_repReplacement)) : null;
            if (canTrace)
            {
                if (!vm.TraceImpure)
                {
                    for (int i = 0; i < m_checkReplacementHandlers.Count; i++)
                        m_checkReplacementHandlers[i].Handler.HasCheckReplacementReaders = true;
                    if (vm.TraceReadEventHandler != null)
                        vm.TraceReadEventHandler.HasCheckReplacementReaders = true;
                    m_runtime.CommitCheckReplacementTraceCVars();
                    m_checkReplacementCache[className] = (true, result);
                }
                else
                {
                    m_checkReplacementCache[className] = (false, null);
                }
            }
            return result;
        }
        finally
        {
            if (canTrace)
            {
                vm.TraceTickPurity = false;
                vm.TraceAllowEventWrite = false;
                vm.TraceSelfEntity = null;
                vm.TraceWatchedChild = null;
                vm.TraceReadEventHandler = null;
                vm.TraceSelfObject = null;
                vm.ClearTraceCVarReads();
            }
            SetCachedField(ev, m_repReplacee, ZScriptValue.Null);
            SetCachedField(ev, m_repReplacement, ZScriptValue.Null);
            m_inCheckReplacement = false;
        }
    }

    public string? CheckReplacee(string replacementClassName, string? initialReplaceeName = null)
    {
        if (!m_hasCheckReplaceeHandlers || m_inCheckReplacee || m_reusableReplacedEvent == null) return initialReplaceeName;
        var replacementCls = m_runtime.Program.FindClass(replacementClassName) ?? m_runtime.ResolveDynamicActorClass(replacementClassName, null);
        if (replacementCls == null) return initialReplaceeName;

        ZScriptClass? initialReplaceeCls = !string.IsNullOrEmpty(initialReplaceeName)
            ? (m_runtime.Program.FindClass(initialReplaceeName) ?? m_runtime.ResolveDynamicActorClass(initialReplaceeName, null))
            : null;
        initialReplaceeCls ??= replacementCls;

        m_inCheckReplacee = true;
        var ev = m_reusableReplacedEvent;
        try
        {
            SetCachedField(ev, m_repdReplacement, ZScriptValue.FromRef(replacementCls));
            SetCachedField(ev, m_repdReplacee, ZScriptValue.FromRef(initialReplaceeCls));
            SetCachedField(ev, m_repdIsFinal, ZScriptValue.FromBool(false));
            var evVal = ZScriptValue.FromRef(ev);
            var args = MemoryMarshal.CreateReadOnlySpan(ref evVal, 1);
            for (int i = 0; i < m_checkReplaceeHandlers.Count; i++)
            {
                var (handler, method) = m_checkReplaceeHandlers[i];
                InvokeMethodSafe(handler, method, args);
                if (m_repdIsFinal != null && ev.GetScriptField(m_repdIsFinal).AsBool())
                    break;
            }

            if (m_repdReplacee != null)
                return ExtractClassName(ev.GetScriptField(m_repdReplacee)) ?? initialReplaceeName;
            return initialReplaceeName;
        }
        finally
        {
            SetCachedField(ev, m_repdReplacement, ZScriptValue.Null);
            SetCachedField(ev, m_repdReplacee, ZScriptValue.Null);
            m_inCheckReplacee = false;
        }
    }

    private string? ExtractClassName(ZScriptValue val)
    {
        if (val.RefVal is ZScriptClass cls)
            return cls.Name;
        if (val.Kind == ZScriptRegKind.String && !string.IsNullOrEmpty(val.StringVal))
            return val.StringVal;
        if (val.Kind == ZScriptRegKind.Int && val.IntVal >= ZScriptNameTable.NameIdBase &&
            m_runtime.Program.Names.TryGetName((int)val.IntVal, out string nameStr) &&
            !string.IsNullOrEmpty(nameStr))
            return nameStr;
        return null;
    }

    private bool InvokeBoolMethodSafe(ZScriptObject handler, ZScriptMethodInfo method, ReadOnlySpan<ZScriptValue> args)
    {
        try
        {
            return m_runtime.Vm.InvokeMethod(method, handler, args).AsBool();
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript EventHandler abort in {handler.Class.Name}.{method.Name}: {ex.Message}");
            return false;
        }
    }

    private void Dispatch(string methodName, ZScriptValue eventArg)
    {
        var args = MemoryMarshal.CreateReadOnlySpan(ref eventArg, 1);
        for (int i = 0; i < m_handlers.Count; i++)
        {
            if (IsHandlerEnabled(m_handlers[i]))
                InvokeSafe(m_handlers[i], methodName, args);
        }
    }

    private void InvokeSafe(ZScriptObject handler, string methodName, ReadOnlySpan<ZScriptValue> args)
    {
        var method = ResolveHandlerMethod(handler, methodName);
        if (method == null)
            return;
        InvokeMethodSafe(handler, method, args);
    }

    private void InvokeMethodSafe(ZScriptObject handler, ZScriptMethodInfo method, ReadOnlySpan<ZScriptValue> args)
    {
        try
        {
            m_runtime.Vm.InvokeMethod(method, handler, args);
        }
        catch (ZScriptVmAbortException ex)
        {
            Log.Error($"ZScript EventHandler abort in {handler.Class.Name}.{method.Name}: {ex.Message}");
        }
    }

    private static void SetField(ZScriptObject obj, string fieldName, ZScriptValue val)
    {
        var f = obj.Class.FindField(fieldName);
        if (f != null)
            obj.SetScriptField(f, val);
    }
}

public sealed class ZScriptNetworkCommandBuffer(int player, string command, IReadOnlyList<ZScriptValue> values)
{
    private int m_cursor;
    public int Player { get; } = player;
    public string Command { get; } = command;
    public bool EndOfStream => m_cursor >= values.Count;

    public void ResetCursor() => m_cursor = 0;

    public ZScriptValue ReadNext() => m_cursor < values.Count ? values[m_cursor++] : ZScriptValue.Null;
}
