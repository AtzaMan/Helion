using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Sectors;
using Helion.World.Geometry.Sides;
using Helion.ZScript.Bindings;
using Helion.ZScript.Compiler.Ast;
using Helion.ZScript.Runtime;

namespace Helion.ZScript.Serialization;

/// <summary>
/// Deterministic, Native-AOT-safe binary serializer (v4, backward-compatible with v1/v2/v3 saves)
/// for ZScript runtime state: custom entity script fields, entity ScriptInventory items (with Amount/MaxAmount),
/// weapon ScriptInstances, non-entity Thinkers, EventHandlers + StaticEventHandlers, arbitrary/cyclic
/// plain ZScriptObject graphs, GlobalFreeze, custom BaseStatusBar fields, static script fields,
/// Names (by string), TextureIds (by name), Font/HUDFont/DynamicValueInterpolator/InventoryBarState,
/// Sector/Line/Side refs, Arrays, Maps, and Vectors.
/// Stored inside WorldModel.ZScriptState (mirroring WorldModel.AcsState).
/// </summary>
public static class ZScriptSerializer
{
    private const uint Magic = 0x54535A48; // "HZST"
    private const ushort FormatVersion = 4;

    private enum Tag : byte
    {
        Null = 0,
        Int = 1,
        Float = 2,
        String = 3,
        Vec2 = 4,
        Vec3 = 5,
        Vec4 = 6,
        Quat = 7,
        EntityRef = 8,
        ObjectRef = 9,
        ClassRef = 10,
        Array = 11,
        Map = 12,
        InlineStruct = 13,
        WeaponRef = 14,
        NameRef = 15,
        TextureRef = 16,
        SectorRef = 17,
        LineRef = 18,
        SideRef = 19,
        FontRef = 20,
        HudFontRef = 21,
        DynamicValueInterpolatorRef = 22,
        InventoryBarStateRef = 23
    }

    public static byte[] Save(ZScriptWorldRuntime runtime)
    {
        var entityObjects = new List<(int EntityId, ZScriptObject Obj)>();
        var scriptInvItems = new List<(int EntityId, ZScriptObject Obj)>();
        var weaponObjects = new List<(int PlayerEntityId, string WeaponName, ZScriptObject Obj)>();
        var knownObjects = new HashSet<ZScriptObject>();
        int maxObjectId = 1;

        void TrackKnown(ZScriptObject obj)
        {
            knownObjects.Add(obj);
            if (obj.ObjectId > maxObjectId)
                maxObjectId = obj.ObjectId;
        }

        for (var e = runtime.World.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed)
                continue;

            if (e.ScriptInstance != null)
            {
                TrackKnown(e.ScriptInstance);
                if (HasPersistableFields(e.ScriptInstance))
                    entityObjects.Add((e.Id, e.ScriptInstance));
            }

            if (e.ScriptInventory != null)
            {
                for (int i = 0; i < e.ScriptInventory.Count; i++)
                {
                    var item = e.ScriptInventory[i];
                    if (item.IsDestroyed || item.NativeHost is Weapon || (e is Player && item.Class.IsNative))
                        continue;
                    TrackKnown(item);
                    scriptInvItems.Add((e.Id, item));
                }
            }

            if (e is Player plr)
            {
                foreach (var w in plr.Inventory.Weapons.GetOwnedWeapons())
                {
                    if (w.ScriptInstance != null && !w.ScriptInstance.IsDestroyed)
                    {
                        TrackKnown(w.ScriptInstance);
                        weaponObjects.Add((plr.Id, w.Definition.Name, w.ScriptInstance));
                    }
                }
            }
        }

        var thinkers = new List<ZScriptThinker>();
        foreach (var t in runtime.Thinkers.Thinkers)
        {
            if (!t.IsDestroyed && t.NativeHost == null)
            {
                TrackKnown(t);
                thinkers.Add(t);
            }
        }

        var handlers = new List<ZScriptObject>();
        foreach (var h in runtime.Events.Handlers)
        {
            if (!h.IsDestroyed && (h.Class.IsEventHandler || h.Class.IsStaticEventHandler))
            {
                TrackKnown(h);
                handlers.Add(h);
            }
        }

        ZScriptObject? customStatusBar = runtime.StatusBarObject is { IsDestroyed: false } sb && !sb.Class.IsNative
            ? sb
            : null;
        if (customStatusBar != null)
            TrackKnown(customStatusBar);

        var staticFields = new List<(ZScriptFieldInfo Field, ZScriptValue Value)>();
        foreach (var kv in runtime.Vm.StaticFields)
        {
            if (!kv.Key.Modifiers.HasFlag(ZScriptModifiers.Native) && !kv.Key.IsTransient)
                staticFields.Add((kv.Key, kv.Value));
        }

        // Discover reachable plain ZScriptObject instances (arbitrary / cyclic new("MyClass") graphs)
        var plainObjects = new List<(int Id, ZScriptObject Obj)>();
        var plainIds = new Dictionary<ZScriptObject, int>();
        var visited = new HashSet<ZScriptObject>();
        int nextPlainId = maxObjectId + 1;

        void DiscoverFromObject(ZScriptObject obj)
        {
            if (!visited.Add(obj))
                return;
            foreach (var f in obj.Class.AllFields)
            {
                if (f.IsNative || f.IsTransient || f.SlotIndex < 0)
                    continue;
                var val = f.FixedArrayLength > 0
                    ? ZScriptValue.FromRef(obj.RefFields[f.SlotIndex])
                    : obj.GetScriptField(f);
                DiscoverFromValue(val);
            }
        }

        void DiscoverFromValue(ZScriptValue val)
        {
            if (val.Kind != ZScriptRegKind.Ref || val.RefVal == null)
                return;

            switch (val.RefVal)
            {
                case ZScriptArray arr:
                    for (int i = 0; i < arr.Size; i++)
                        DiscoverFromValue(arr.Items[i]);
                    break;
                case ZScriptMap map:
                    foreach (var (k, v) in map.Entries)
                    {
                        DiscoverFromValue(k);
                        DiscoverFromValue(v);
                    }
                    break;
                case ZScriptObject zo:
                    if (zo.IsDestroyed || zo.IsDefaultObject)
                        break;
                    if (IsSpecialNativeWrapper(zo))
                        break;
                    if (zo.Class.IsStruct && zo.ObjectId == 0)
                    {
                        DiscoverFromObject(zo);
                        break;
                    }
                    if (!knownObjects.Contains(zo) && !plainIds.ContainsKey(zo))
                    {
                        int pid = zo.ObjectId > 0 ? zo.ObjectId : nextPlainId++;
                        if (pid >= nextPlainId) nextPlainId = pid + 1;
                        plainIds[zo] = pid;
                        plainObjects.Add((pid, zo));
                    }
                    DiscoverFromObject(zo);
                    break;
            }
        }

        foreach (var t in thinkers) DiscoverFromObject(t);
        foreach (var h in handlers) DiscoverFromObject(h);
        foreach (var (_, obj) in entityObjects) DiscoverFromObject(obj);
        foreach (var (_, obj) in scriptInvItems) DiscoverFromObject(obj);
        foreach (var (_, _, obj) in weaponObjects) DiscoverFromObject(obj);
        if (customStatusBar != null) DiscoverFromObject(customStatusBar);
        foreach (var (_, val) in staticFields) DiscoverFromValue(val);

        if (entityObjects.Count == 0 && scriptInvItems.Count == 0 && weaponObjects.Count == 0 &&
            thinkers.Count == 0 && handlers.Count == 0 && plainObjects.Count == 0 &&
            customStatusBar == null && staticFields.Count == 0 && !runtime.GlobalFreeze)
            return Array.Empty<byte>();

        using var ms = new MemoryStream(4096);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(Magic);
        bw.Write(FormatVersion);

        // 1. Non-entity Thinkers
        bw.Write(thinkers.Count);
        foreach (var t in thinkers)
        {
            bw.Write(t.ObjectId);
            bw.Write(t.Class.Name);
            bw.Write(t.StatNum);
            bw.Write(t.PostBeginPlayCalled);
            WriteObjectFields(bw, runtime, t, plainIds);
        }

        // 2. EventHandlers + StaticEventHandlers
        bw.Write(handlers.Count);
        foreach (var h in handlers)
        {
            bw.Write(h.ObjectId);
            bw.Write(h.Class.Name);
            WriteObjectFields(bw, runtime, h, plainIds);
        }

        // 3. Entity custom script fields
        bw.Write(entityObjects.Count);
        foreach (var (eid, obj) in entityObjects)
        {
            bw.Write(eid);
            bw.Write(obj.ObjectId);
            bw.Write(obj.Class.Name);
            WriteObjectFields(bw, runtime, obj, plainIds);
        }

        // 4. Entity ScriptInventory items (v3 adds Amount, MaxAmount, KeepDepleted)
        bw.Write(scriptInvItems.Count);
        foreach (var (eid, obj) in scriptInvItems)
        {
            bw.Write(eid);
            bw.Write(obj.ObjectId);
            bw.Write(obj.Class.Name);
            if (obj.NativeHost is ZScriptAttachedInventory attached)
            {
                bw.Write(attached.Amount);
                bw.Write(attached.MaxAmount);
                bw.Write(attached.KeepDepleted);
            }
            else
            {
                bw.Write(1);
                bw.Write(1);
                bw.Write(false);
            }
            WriteObjectFields(bw, runtime, obj, plainIds);
        }

        // 5. Player Weapon ScriptInstances
        bw.Write(weaponObjects.Count);
        foreach (var (pid, wName, obj) in weaponObjects)
        {
            bw.Write(pid);
            bw.Write(wName);
            bw.Write(obj.ObjectId);
            bw.Write(obj.Class.Name);
            WriteObjectFields(bw, runtime, obj, plainIds);
        }

        // 6. Plain ZScriptObject graph table (v3)
        bw.Write(plainObjects.Count);
        foreach (var (pid, obj) in plainObjects)
        {
            bw.Write(pid);
            bw.Write(obj.Class.Name);
            WriteObjectFields(bw, runtime, obj, plainIds);
        }

        // 7. GlobalFreeze & custom BaseStatusBar state (v3)
        bw.Write(runtime.GlobalFreeze);
        bw.Write(customStatusBar != null);
        if (customStatusBar != null)
        {
            bw.Write(customStatusBar.ObjectId);
            bw.Write(customStatusBar.Class.Name);
            WriteObjectFields(bw, runtime, customStatusBar, plainIds);
        }

        // 8. Static script fields (v3)
        bw.Write(staticFields.Count);
        foreach (var (field, value) in staticFields)
        {
            bw.Write(field.Owner.Name);
            bw.Write(field.Name);
            var expectedType = field.FixedArrayLength > 0 ? ZScriptType.ForArray(field.Type) : field.Type;
            WriteValue(bw, runtime, value, expectedType, plainIds);
        }

        bw.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// Serializes cross-level persistent ZScript state: STAT_STATIC non-entity Thinkers
    /// (such as PB_GlobalStats), StaticEventHandlers (excluding per-map EventHandlers),
    /// reachable plain objects, and non-transient static fields.
    /// </summary>
    public static byte[] SavePersistentState(ZScriptWorldRuntime runtime)
    {
        var knownObjects = new HashSet<ZScriptObject>();
        int maxObjectId = 0;

        void TrackKnown(ZScriptObject obj)
        {
            knownObjects.Add(obj);
            if (obj.ObjectId > maxObjectId)
                maxObjectId = obj.ObjectId;
        }

        var thinkers = new List<ZScriptThinker>();
        foreach (var t in runtime.Thinkers.Thinkers)
        {
            if (!t.IsDestroyed && t.NativeHost == null && t.StatNum == ZScriptThinker.StatStatic)
            {
                TrackKnown(t);
                thinkers.Add(t);
            }
        }

        var staticHandlers = new List<ZScriptObject>();
        foreach (var h in runtime.Events.Handlers)
        {
            if (!h.IsDestroyed && h.Class.IsStaticEventHandler && !h.Class.IsEventHandler)
            {
                TrackKnown(h);
                staticHandlers.Add(h);
            }
        }

        var staticFields = new List<(ZScriptFieldInfo Field, ZScriptValue Value)>();
        foreach (var kv in runtime.Vm.StaticFields)
        {
            if (!kv.Key.Modifiers.HasFlag(ZScriptModifiers.Native) && !kv.Key.IsTransient)
                staticFields.Add((kv.Key, kv.Value));
        }

        var plainObjects = new List<(int Id, ZScriptObject Obj)>();
        var plainIds = new Dictionary<ZScriptObject, int>();
        var visited = new HashSet<ZScriptObject>();
        int nextPlainId = maxObjectId + 1;

        void DiscoverFromObject(ZScriptObject obj)
        {
            if (!visited.Add(obj))
                return;
            foreach (var f in obj.Class.AllFields)
            {
                if (f.IsNative || f.IsTransient || f.IsStatic || f.SlotIndex < 0)
                    continue;
                var val = f.FixedArrayLength > 0
                    ? ZScriptValue.FromRef(obj.RefFields[f.SlotIndex])
                    : obj.GetScriptField(f);
                DiscoverFromValue(val);
            }
        }

        void DiscoverFromValue(ZScriptValue val)
        {
            if (val.Kind != ZScriptRegKind.Ref || val.RefVal == null)
                return;

            switch (val.RefVal)
            {
                case ZScriptArray arr:
                    for (int i = 0; i < arr.Size; i++)
                        DiscoverFromValue(arr.Items[i]);
                    break;
                case ZScriptMap map:
                    foreach (var (k, v) in map.Entries)
                    {
                        DiscoverFromValue(k);
                        DiscoverFromValue(v);
                    }
                    break;
                case ZScriptObject zo:
                    if (zo.IsDestroyed || zo.IsDefaultObject || IsSpecialNativeWrapper(zo))
                        break;
                    if (zo.Class.IsActor || zo.Class.IsEventHandler)
                        break;
                    if (zo.Class.IsStruct && zo.ObjectId == 0)
                    {
                        DiscoverFromObject(zo);
                        break;
                    }
                    if (!knownObjects.Contains(zo) && !plainIds.ContainsKey(zo))
                    {
                        int pid = zo.ObjectId > 0 ? zo.ObjectId : nextPlainId++;
                        if (pid >= nextPlainId) nextPlainId = pid + 1;
                        plainIds[zo] = pid;
                        plainObjects.Add((pid, zo));
                    }
                    DiscoverFromObject(zo);
                    break;
            }
        }

        foreach (var t in thinkers) DiscoverFromObject(t);
        foreach (var h in staticHandlers) DiscoverFromObject(h);
        foreach (var (_, val) in staticFields) DiscoverFromValue(val);

        if (thinkers.Count == 0 && staticHandlers.Count == 0 && plainObjects.Count == 0 && staticFields.Count == 0)
            return Array.Empty<byte>();

        using var ms = new MemoryStream(2048);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(Magic);
        bw.Write(FormatVersion);

        // 1. STAT_STATIC non-entity Thinkers
        bw.Write(thinkers.Count);
        foreach (var t in thinkers)
        {
            bw.Write(t.ObjectId);
            bw.Write(t.Class.Name);
            bw.Write(t.StatNum);
            bw.Write(t.PostBeginPlayCalled);
            WriteObjectFields(bw, runtime, t, plainIds);
        }

        // 2. StaticEventHandlers
        bw.Write(staticHandlers.Count);
        foreach (var h in staticHandlers)
        {
            bw.Write(h.ObjectId);
            bw.Write(h.Class.Name);
            WriteObjectFields(bw, runtime, h, plainIds);
        }

        // 3. Entity custom script fields (none for cross-level persistent state)
        bw.Write(0);
        // 4. Entity ScriptInventory items (none)
        bw.Write(0);
        // 5. Player Weapon script instances (none)
        bw.Write(0);

        // 6. Reachable plain ZScriptObjects
        bw.Write(plainObjects.Count);
        foreach (var (pid, obj) in plainObjects)
        {
            bw.Write(pid);
            bw.Write(obj.Class.Name);
            WriteObjectFields(bw, runtime, obj, plainIds);
        }

        // 7. GlobalFreeze (false) & custom BaseStatusBar (false)
        bw.Write(false);
        bw.Write(false);

        // 8. Static script fields
        bw.Write(staticFields.Count);
        foreach (var (field, value) in staticFields)
        {
            bw.Write(field.Owner.Name);
            bw.Write(field.Name);
            var expectedType = field.FixedArrayLength > 0 ? ZScriptType.ForArray(field.Type) : field.Type;
            WriteValue(bw, runtime, value, expectedType, plainIds);
        }

        bw.Flush();
        return ms.ToArray();
    }

    public static void LoadPersistentState(ZScriptWorldRuntime runtime, ReadOnlyMemory<byte> data)
    {
        LoadInternal(runtime, data, persistentOnly: true);
    }

    public static void Load(ZScriptWorldRuntime runtime, ReadOnlyMemory<byte> data)
    {
        LoadInternal(runtime, data, persistentOnly: false);
    }

    private static void LoadInternal(ZScriptWorldRuntime runtime, ReadOnlyMemory<byte> data, bool persistentOnly)
    {
        if (data.IsEmpty)
            return;

        using var ms = new MemoryStream(data.ToArray(), writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);

        if (br.ReadUInt32() != Magic)
            return;
        ushort version = br.ReadUInt16();
        if (version is < 1 or > FormatVersion)
            return;

        var idToObject = new Dictionary<int, ZScriptObject>();
        int maxId = 1;
        bool prevDeserializing = runtime.IsDeserializing;
        runtime.IsDeserializing = true;
        try
        {

        // 1. Restore non-entity Thinkers
        int thinkerCount = br.ReadInt32();
        var thinkerReadQueue = new List<(ZScriptThinker Obj, Dictionary<string, object?> Raw)>();
        for (int i = 0; i < thinkerCount; i++)
        {
            int oid = br.ReadInt32();
            string clsName = br.ReadString();
            int statNum = br.ReadInt32();
            bool postBegin = br.ReadBoolean();
            var rawFields = ReadRawFields(br);

            if (oid > maxId) maxId = oid;
            var cls = runtime.Program.FindClass(clsName);
            if (cls == null) continue;

            var thinker = (ZScriptThinker)cls.CreateInstance(oid);
            thinker.StatNum = statNum;
            thinker.PostBeginPlayCalled = postBegin;
            runtime.Thinkers.Register(thinker);
            idToObject[oid] = thinker;
            thinkerReadQueue.Add((thinker, rawFields));
        }

        // 2. Restore EventHandlers + StaticEventHandlers
        int handlerCount = br.ReadInt32();
        var restoredHandlers = new List<ZScriptObject>();
        var handlerReadQueue = new List<(ZScriptObject Obj, Dictionary<string, object?> Raw)>();
        for (int i = 0; i < handlerCount; i++)
        {
            int oid = br.ReadInt32();
            string clsName = br.ReadString();
            var rawFields = ReadRawFields(br);

            if (oid > maxId) maxId = oid;
            var cls = runtime.Program.FindClass(clsName);
            if (cls == null) continue;

            var h = cls.CreateInstance(oid);
            restoredHandlers.Add(h);
            idToObject[oid] = h;
            handlerReadQueue.Add((h, rawFields));
        }
        if (restoredHandlers.Count > 0)
        {
            if (persistentOnly)
                runtime.Events.RestorePersistentStaticHandlers(restoredHandlers);
            else
                runtime.Events.RestoreHandlers(restoredHandlers);
        }

        // 3. Restore Entity script fields
        int entityCount = br.ReadInt32();
        var entityReadQueue = new List<(ZScriptObject Obj, Dictionary<string, object?> Raw)>();
        for (int i = 0; i < entityCount; i++)
        {
            int eid = br.ReadInt32();
            int oid = br.ReadInt32();
            string clsName = br.ReadString();
            var rawFields = ReadRawFields(br);

            if (oid > maxId) maxId = oid;
            var ent = runtime.World.EntityManager.FindById(eid);
            if (ent == null) continue;

            var cls = runtime.Program.FindClass(clsName) ?? ent.Definition.ScriptClass ?? runtime.Program.FindClass("Actor")!;
            var inst = cls.CreateInstance(oid, ent);
            ent.ScriptInstance = inst;
            idToObject[oid] = inst;
            entityReadQueue.Add((inst, rawFields));
        }

        var invReadQueue = new List<(ZScriptObject Obj, Dictionary<string, object?> Raw)>();
        var weaponReadQueue = new List<(ZScriptObject Obj, Dictionary<string, object?> Raw)>();
        var plainReadQueue = new List<(ZScriptObject Obj, Dictionary<string, object?> Raw)>();
        (ZScriptObject Obj, Dictionary<string, object?> Raw)? statusBarRead = null;
        var staticFieldQueue = new List<(ZScriptFieldInfo Field, object? Raw)>();

        if (version >= 2)
        {
            // 4. Restore Entity ScriptInventory items (wrapped in ZScriptAttachedInventory for both v2 & v3!)
            int invCount = br.ReadInt32();
            for (int i = 0; i < invCount; i++)
            {
                int eid = br.ReadInt32();
                int oid = br.ReadInt32();
                string clsName = br.ReadString();
                int amount = 1;
                int maxAmount = 1;
                bool keepDepleted = false;
                if (version >= 3)
                {
                    amount = br.ReadInt32();
                    maxAmount = br.ReadInt32();
                    keepDepleted = br.ReadBoolean();
                }
                var rawFields = ReadRawFields(br);

                if (oid > maxId) maxId = oid;
                var ent = runtime.World.EntityManager.FindById(eid);
                var cls = runtime.Program.FindClass(clsName);
                if (ent == null || cls == null) continue;
                // Legacy saves may contain stale shadow entries for built-in native inventory
                // classes (Clip, Shell, RocketAmmo, Cell, etc.) or instant-consume Health/Armor
                // pickups (PB_Stimpack, PB_Medikit, PB_BlueArmor, etc.) on Players; Player state
                // is authoritative for those, so skip re-attaching after consuming rawFields.
                if (ent is Player && (cls.IsNative ||
                    cls.IsDescendantOf("Health") ||
                    cls.IsDescendantOf("BasicArmorPickup") ||
                    cls.IsDescendantOf("BasicArmorBonus")))
                    continue;

                if (version == 2)
                {
                    var def = runtime.World.EntityManager.DefinitionComposer.GetByName(clsName);
                    if (def != null && def.Properties.Inventory.MaxAmount > 0)
                        maxAmount = def.Properties.Inventory.MaxAmount;
                    else if (cls.TryFindDefaultFieldValue("MaxAmount", out var mv) && mv.AsInt() > 0)
                        maxAmount = mv.AsInt();
                }

                var attachedHost = new ZScriptAttachedInventory(ent, amount, Math.Max(1, maxAmount), keepDepleted);
                var inst = cls.CreateInstance(oid, attachedHost);
                runtime.RestoreAttachedInventory(ent, inst);
                idToObject[oid] = inst;
                invReadQueue.Add((inst, rawFields));
            }

            // 5. Restore Player Weapon ScriptInstances
            int weaponCount = br.ReadInt32();
            for (int i = 0; i < weaponCount; i++)
            {
                int pid = br.ReadInt32();
                string weaponName = br.ReadString();
                int oid = br.ReadInt32();
                string clsName = br.ReadString();
                var rawFields = ReadRawFields(br);

                if (oid > maxId) maxId = oid;
                if (runtime.World.EntityManager.FindById(pid) is not Player plr) continue;
                var weapon = plr.Inventory.Weapons.GetWeapon(weaponName);
                var cls = runtime.Program.FindClass(clsName) ?? weapon?.Definition.ScriptClass;
                if (weapon == null || cls == null) continue;

                var inst = cls.CreateInstance(oid, weapon);
                weapon.ScriptInstance = inst;
                plr.ScriptInventory ??= [];
                plr.ScriptInventory.Add(inst);
                plr.ScriptInventoryBloom |= inst.Class.GetAncestorNameBloom();
                idToObject[oid] = inst;
                weaponReadQueue.Add((inst, rawFields));
            }
        }

        if (version >= 3)
        {
            // 6. Restore plain ZScriptObject graph instances
            int plainCount = br.ReadInt32();
            for (int i = 0; i < plainCount; i++)
            {
                int oid = br.ReadInt32();
                string clsName = br.ReadString();
                var rawFields = ReadRawFields(br);

                if (oid > maxId) maxId = oid;
                var cls = runtime.Program.FindClass(clsName);
                if (cls == null) continue;

                var inst = cls.CreateInstance(oid);
                idToObject[oid] = inst;
                plainReadQueue.Add((inst, rawFields));
            }

            // 7. Restore GlobalFreeze & custom BaseStatusBar state
            bool savedFreeze = br.ReadBoolean();
            if (!persistentOnly)
                runtime.GlobalFreeze = savedFreeze;
            bool hasCustomSb = br.ReadBoolean();
            if (hasCustomSb)
            {
                int oid = br.ReadInt32();
                string clsName = br.ReadString();
                var rawFields = ReadRawFields(br);

                if (oid > maxId) maxId = oid;
                var cls = runtime.Program.FindClass(clsName);
                if (cls != null && cls.IsDescendantOf("BaseStatusBar"))
                {
                    ZScriptObject sbObj;
                    if (runtime.StatusBarObject != null && ReferenceEquals(runtime.StatusBarObject.Class, cls))
                    {
                        sbObj = runtime.StatusBarObject;
                        runtime.RestoreStatusBarObject(sbObj, runInit: false);
                    }
                    else
                    {
                        sbObj = cls.CreateInstance(oid);
                        runtime.RestoreStatusBarObject(sbObj, runInit: true);
                    }
                    idToObject[oid] = sbObj;
                    statusBarRead = (sbObj, rawFields);
                }
            }

            // 8. Restore static script fields
            int staticCount = br.ReadInt32();
            for (int i = 0; i < staticCount; i++)
            {
                string ownerClsName = br.ReadString();
                string fieldName = br.ReadString();
                object? rawVal = ReadRawValue(br);

                var cls = runtime.Program.FindClass(ownerClsName);
                var field = cls?.FindField(fieldName);
                if (field != null && field.IsStatic && !field.Modifiers.HasFlag(ZScriptModifiers.Native) && !field.IsTransient)
                    staticFieldQueue.Add((field, rawVal));
            }
        }

        runtime.Thinkers.SetNextObjectId(maxId + 1);

        // Second pass: resolve all fields and cross-object pointers (handles cycles cleanly)
        foreach (var (obj, raw) in thinkerReadQueue)
            ApplyRawFields(runtime, obj, raw, idToObject);
        foreach (var (obj, raw) in handlerReadQueue)
            ApplyRawFields(runtime, obj, raw, idToObject);
        foreach (var (obj, raw) in entityReadQueue)
            ApplyRawFields(runtime, obj, raw, idToObject);
        foreach (var (obj, raw) in invReadQueue)
            ApplyRawFields(runtime, obj, raw, idToObject);
        foreach (var (obj, raw) in weaponReadQueue)
            ApplyRawFields(runtime, obj, raw, idToObject);
        foreach (var (obj, raw) in plainReadQueue)
            ApplyRawFields(runtime, obj, raw, idToObject);
        if (statusBarRead is { } sbEntry)
            ApplyRawFields(runtime, sbEntry.Obj, sbEntry.Raw, idToObject, preserveInitializedNativeFields: true);
        foreach (var (field, rawVal) in staticFieldQueue)
        {
            var expectedType = field.FixedArrayLength > 0 ? ZScriptType.ForArray(field.Type) : field.Type;
            runtime.Vm.SetStaticField(field, ResolveRawValue(runtime, rawVal, expectedType, idToObject));
        }
        }
        finally
        {
            runtime.IsDeserializing = prevDeserializing;
        }
    }

    private static bool IsSpecialNativeWrapper(ZScriptObject zo)
    {
        if (zo.Class.Name.Equals("TextureId", StringComparison.OrdinalIgnoreCase) ||
            zo.Class.Name.Equals("Font", StringComparison.OrdinalIgnoreCase) ||
            zo.Class.Name.Equals("HUDFont", StringComparison.OrdinalIgnoreCase) ||
            zo.Class.Name.Equals("DynamicValueInterpolator", StringComparison.OrdinalIgnoreCase) ||
            zo.Class.Name.Equals("InventoryBarState", StringComparison.OrdinalIgnoreCase))
            return true;
        if (zo.NativeHost != null)
        {
            return zo.NativeHost is Entity or Weapon or ZScriptAttachedInventory or Sector or Line or Side
                or SectorPlane or ZScriptVertexHost or ZScriptPSpriteHost or ZScriptCVar or IWorld or string
                or ZScriptNativeRegistry.DynamicValueInterpolatorState;
        }
        return zo.Class.IsNative;
    }

    private static bool HasPersistableFields(ZScriptObject obj)
    {
        foreach (var f in obj.Class.AllFields)
            if (!f.IsNative && !f.IsTransient && !f.IsStatic && f.SlotIndex >= 0)
                return true;
        return false;
    }

    private static void WriteObjectFields(BinaryWriter bw, ZScriptWorldRuntime runtime, ZScriptObject obj, Dictionary<ZScriptObject, int> plainIds)
    {
        var fields = new List<ZScriptFieldInfo>();
        foreach (var f in obj.Class.AllFields)
            if (!f.IsNative && !f.IsTransient && !f.IsStatic && f.SlotIndex >= 0)
                fields.Add(f);

        bw.Write(fields.Count);
        foreach (var f in fields)
        {
            bw.Write(f.Name);
            var val = f.FixedArrayLength > 0
                ? ZScriptValue.FromRef(obj.RefFields[f.SlotIndex])
                : obj.GetScriptField(f);
            var expectedType = f.FixedArrayLength > 0 ? ZScriptType.ForArray(f.Type) : f.Type;
            WriteValue(bw, runtime, val, expectedType, plainIds);
        }
    }

    private static void WriteValue(BinaryWriter bw, ZScriptWorldRuntime runtime, ZScriptValue val, ZScriptType expectedType, Dictionary<ZScriptObject, int> plainIds)
    {
        switch (val.Kind)
        {
            case ZScriptRegKind.Int:
                if (expectedType.Kind == ZScriptTypeKind.Name)
                {
                    bw.Write((byte)Tag.NameRef);
                    bw.Write(runtime.Program.Names.GetString(val.AsInt()));
                    return;
                }
                bw.Write((byte)Tag.Int);
                bw.Write(val.IntVal);
                return;
            case ZScriptRegKind.Float:
                bw.Write((byte)Tag.Float);
                bw.Write(val.FloatVal);
                return;
            case ZScriptRegKind.String:
                bw.Write((byte)Tag.String);
                bw.Write(val.StringVal ?? string.Empty);
                return;
            case ZScriptRegKind.Ref:
                switch (val.RefVal)
                {
                    case null:
                        bw.Write((byte)Tag.Null);
                        return;
                    case ZScriptVec2 v2:
                        bw.Write((byte)Tag.Vec2);
                        bw.Write(v2.X); bw.Write(v2.Y);
                        return;
                    case ZScriptVec3 v3:
                        bw.Write((byte)Tag.Vec3);
                        bw.Write(v3.X); bw.Write(v3.Y); bw.Write(v3.Z);
                        return;
                    case ZScriptVec4 v4:
                        bw.Write((byte)Tag.Vec4);
                        bw.Write(v4.X); bw.Write(v4.Y); bw.Write(v4.Z); bw.Write(v4.W);
                        return;
                    case ZScriptQuat q:
                        bw.Write((byte)Tag.Quat);
                        bw.Write(q.X); bw.Write(q.Y); bw.Write(q.Z); bw.Write(q.W);
                        return;
                    case ZScriptObject zo when zo.Class.Name.Equals("TextureId", StringComparison.OrdinalIgnoreCase):
                    {
                        int texIdx = zo.NativeHost is int i ? i : (zo.Class.FindField("TexIndex") is { } tf ? zo.GetScriptField(tf).AsInt() : 0);
                        string texName = runtime.TryGetTextureInfo(texIdx, out string resolvedName, out _, out _) ? resolvedName : string.Empty;
                        bw.Write((byte)Tag.TextureRef);
                        bw.Write(texName);
                        return;
                    }
                    case ZScriptObject zo when zo.Class.Name.Equals("Font", StringComparison.OrdinalIgnoreCase) && zo.NativeHost is string fontName:
                        bw.Write((byte)Tag.FontRef);
                        bw.Write(fontName);
                        return;
                    case ZScriptObject zo when zo.Class.Name.Equals("HUDFont", StringComparison.OrdinalIgnoreCase):
                    {
                        string hudFontName = zo.NativeHost is ZScriptObject innerFont && innerFont.NativeHost is string fn
                            ? fn
                            : (zo.NativeHost as string ?? string.Empty);
                        bw.Write((byte)Tag.HudFontRef);
                        bw.Write(hudFontName);
                        return;
                    }
                    case ZScriptObject zo when zo.Class.Name.Equals("DynamicValueInterpolator", StringComparison.OrdinalIgnoreCase) &&
                        zo.NativeHost is ZScriptNativeRegistry.DynamicValueInterpolatorState dynState:
                        bw.Write((byte)Tag.DynamicValueInterpolatorRef);
                        bw.Write(dynState.Value);
                        bw.Write(dynState.ChangeFactor);
                        bw.Write(dynState.MinChange);
                        bw.Write(dynState.MaxChange);
                        return;
                    case ZScriptObject zo when zo.Class.Name.Equals("InventoryBarState", StringComparison.OrdinalIgnoreCase):
                        bw.Write((byte)Tag.InventoryBarStateRef);
                        return;
                    case ZScriptObject zo when zo.NativeHost is Sector sec:
                        bw.Write((byte)Tag.SectorRef);
                        bw.Write(sec.Id);
                        return;
                    case ZScriptObject zo when zo.NativeHost is Line ln:
                        bw.Write((byte)Tag.LineRef);
                        bw.Write(ln.Id);
                        return;
                    case ZScriptObject zo when zo.NativeHost is Side sd:
                        bw.Write((byte)Tag.SideRef);
                        bw.Write(sd.Id);
                        return;
                    case ZScriptObject zo when zo.NativeHost is Weapon w:
                        bw.Write((byte)Tag.WeaponRef);
                        bw.Write(w.Owner.Id);
                        bw.Write(w.Definition.Name);
                        return;
                    case ZScriptObject zo when zo.NativeHost is Entity ent && (ReferenceEquals(ent.ScriptInstance, zo) || !zo.Class.IsInventory):
                        bw.Write((byte)Tag.EntityRef);
                        bw.Write(ent.Id);
                        return;
                    case ZScriptObject zo when zo.Class.IsStruct && zo.ObjectId == 0 && !plainIds.ContainsKey(zo):
                        bw.Write((byte)Tag.InlineStruct);
                        bw.Write(zo.Class.Name);
                        WriteObjectFields(bw, runtime, zo, plainIds);
                        return;
                    case ZScriptObject zo:
                        bw.Write((byte)Tag.ObjectRef);
                        bw.Write(plainIds.TryGetValue(zo, out int mappedId) ? mappedId : zo.ObjectId);
                        return;
                    case ZScriptClass cls:
                        bw.Write((byte)Tag.ClassRef);
                        bw.Write(cls.Name);
                        return;
                    case ZScriptArray arr:
                        bw.Write((byte)Tag.Array);
                        bw.Write(arr.Size);
                        var elemType = expectedType.ElementType ?? arr.ElementType;
                        for (int i = 0; i < arr.Size; i++)
                            WriteValue(bw, runtime, arr.Items[i], elemType, plainIds);
                        return;
                    case ZScriptMap map:
                        bw.Write((byte)Tag.Map);
                        bw.Write(map.CountUsed);
                        var keyType = expectedType.KeyType ?? map.KeyType;
                        var valType = expectedType.ElementType ?? map.ValueType;
                        foreach (var (k, v) in map.Entries)
                        {
                            WriteValue(bw, runtime, k, keyType, plainIds);
                            WriteValue(bw, runtime, v, valType, plainIds);
                        }
                        return;
                    default:
                        bw.Write((byte)Tag.Null);
                        return;
                }
            default:
                bw.Write((byte)Tag.Null);
                return;
        }
    }

    private readonly record struct DeferredEntityRef(int EntityId);
    private readonly record struct DeferredObjectRef(int ObjectId);
    private readonly record struct DeferredClassRef(string Name);
    private readonly record struct DeferredArray(List<object?> Items);
    private readonly record struct DeferredMap(List<(object? Key, object? Val)> Entries);
    private readonly record struct DeferredInlineStruct(string ClassName, Dictionary<string, object?> Fields);
    private readonly record struct DeferredWeaponRef(int PlayerEntityId, string WeaponName);
    private readonly record struct DeferredNameRef(string Name);
    private readonly record struct DeferredTextureRef(string TextureName);
    private readonly record struct DeferredSectorRef(int SectorId);
    private readonly record struct DeferredLineRef(int LineId);
    private readonly record struct DeferredSideRef(int SideId);
    private readonly record struct DeferredFontRef(string FontName);
    private readonly record struct DeferredHudFontRef(string FontName);
    private readonly record struct DeferredDynamicValueInterpolator(int Value, double ChangeFactor, int MinChange, int MaxChange);
    private readonly record struct DeferredInventoryBarState;

    private static Dictionary<string, object?> ReadRawFields(BinaryReader br)
    {
        int count = br.ReadInt32();
        var dict = new Dictionary<string, object?>(count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string name = br.ReadString();
            dict[name] = ReadRawValue(br);
        }
        return dict;
    }

    private static object? ReadRawValue(BinaryReader br)
    {
        var tag = (Tag)br.ReadByte();
        switch (tag)
        {
            case Tag.Null: return null;
            case Tag.Int: return ZScriptValue.FromInt(br.ReadInt64());
            case Tag.Float: return ZScriptValue.FromFloat(br.ReadDouble());
            case Tag.String: return ZScriptValue.FromString(br.ReadString());
            case Tag.Vec2: return ZScriptValue.FromRef(new ZScriptVec2(br.ReadDouble(), br.ReadDouble()));
            case Tag.Vec3: return ZScriptValue.FromRef(new ZScriptVec3(br.ReadDouble(), br.ReadDouble(), br.ReadDouble()));
            case Tag.Vec4: return ZScriptValue.FromRef(new ZScriptVec4(br.ReadDouble(), br.ReadDouble(), br.ReadDouble(), br.ReadDouble()));
            case Tag.Quat: return ZScriptValue.FromRef(new ZScriptQuat(br.ReadDouble(), br.ReadDouble(), br.ReadDouble(), br.ReadDouble()));
            case Tag.EntityRef: return new DeferredEntityRef(br.ReadInt32());
            case Tag.ObjectRef: return new DeferredObjectRef(br.ReadInt32());
            case Tag.ClassRef: return new DeferredClassRef(br.ReadString());
            case Tag.Array:
            {
                int n = br.ReadInt32();
                var list = new List<object?>(n);
                for (int i = 0; i < n; i++) list.Add(ReadRawValue(br));
                return new DeferredArray(list);
            }
            case Tag.Map:
            {
                int n = br.ReadInt32();
                var list = new List<(object?, object?)>(n);
                for (int i = 0; i < n; i++) list.Add((ReadRawValue(br), ReadRawValue(br)));
                return new DeferredMap(list);
            }
            case Tag.InlineStruct:
            {
                string clsName = br.ReadString();
                var fields = ReadRawFields(br);
                return new DeferredInlineStruct(clsName, fields);
            }
            case Tag.WeaponRef:
            {
                int playerEntityId = br.ReadInt32();
                string weaponName = br.ReadString();
                return new DeferredWeaponRef(playerEntityId, weaponName);
            }
            case Tag.NameRef: return new DeferredNameRef(br.ReadString());
            case Tag.TextureRef: return new DeferredTextureRef(br.ReadString());
            case Tag.SectorRef: return new DeferredSectorRef(br.ReadInt32());
            case Tag.LineRef: return new DeferredLineRef(br.ReadInt32());
            case Tag.SideRef: return new DeferredSideRef(br.ReadInt32());
            case Tag.FontRef: return new DeferredFontRef(br.ReadString());
            case Tag.HudFontRef: return new DeferredHudFontRef(br.ReadString());
            case Tag.DynamicValueInterpolatorRef:
                return new DeferredDynamicValueInterpolator(br.ReadInt32(), br.ReadDouble(), br.ReadInt32(), br.ReadInt32());
            case Tag.InventoryBarStateRef: return new DeferredInventoryBarState();
            default: return null;
        }
    }

    private static void ApplyRawFields(ZScriptWorldRuntime runtime, ZScriptObject obj, Dictionary<string, object?> raw, Dictionary<int, ZScriptObject> idToObj, bool preserveInitializedNativeFields = false)
    {
        foreach (var kv in raw)
        {
            var field = obj.Class.FindField(kv.Key);
            if (field == null || field.IsNative || field.IsStatic)
                continue;

            if (field.FixedArrayLength > 0)
            {
                var resolved = ResolveRawValue(runtime, kv.Value, ZScriptType.ForArray(field.Type), idToObj);
                if (resolved.RefVal is ZScriptArray fixedArr)
                    fixedArr.AssignOwner(obj);
                obj.RefFields[field.SlotIndex] = resolved.RefVal;
            }
            else
            {
                var resolved = ResolveRawValue(runtime, kv.Value, field.Type, idToObj);
                if (preserveInitializedNativeFields && ShouldPreserveInitializedField(obj.GetScriptField(field), resolved))
                    continue;
                obj.SetScriptField(field, resolved);
            }
        }
    }

    private static bool ShouldPreserveInitializedField(ZScriptValue existing, ZScriptValue incoming)
    {
        if (existing.Kind != ZScriptRegKind.Ref || existing.RefVal == null)
            return false;

        if (existing.RefVal is ZScriptObject existingObj && existingObj.Class.IsNative && existingObj.NativeHost != null)
        {
            if (incoming.Kind != ZScriptRegKind.Ref || incoming.RefVal is not ZScriptObject incomingObj || incomingObj.NativeHost == null)
                return true;
        }
        else if (existing.RefVal is ZScriptArray existingArr && existingArr.Size > 0)
        {
            if (incoming.Kind != ZScriptRegKind.Ref || incoming.RefVal is not ZScriptArray incomingArr || incomingArr.Size == 0)
                return true;
        }

        return false;
    }

    private static ZScriptValue ResolveRawValue(ZScriptWorldRuntime runtime, object? raw, ZScriptType expectedType, Dictionary<int, ZScriptObject> idToObj)
    {
        switch (raw)
        {
            case null: return ZScriptValue.Null;
            case ZScriptValue v: return v;
            case DeferredEntityRef er:
                return runtime.World.EntityManager.FindById(er.EntityId) is Entity ent
                    ? ZScriptValue.FromRef(runtime.GetOrWrapEntity(ent))
                    : ZScriptValue.Null;
            case DeferredObjectRef or:
                return idToObj.TryGetValue(or.ObjectId, out var obj)
                    ? ZScriptValue.FromRef(obj)
                    : ZScriptValue.Null;
            case DeferredClassRef cr:
                return ZScriptValue.FromRef(runtime.Program.FindClass(cr.Name) ?? runtime.ResolveDynamicActorClass(cr.Name, expectedType.ClassDef));
            case DeferredNameRef nr:
                return ZScriptValue.FromInt(runtime.Program.Names.Intern(nr.Name));
            case DeferredTextureRef tr:
            {
                int idx = string.IsNullOrEmpty(tr.TextureName) ? 0 : runtime.ResolveTextureHandle(tr.TextureName);
                return ZScriptValue.FromRef(runtime.CreateTextureId(idx));
            }
            case DeferredSectorRef sr:
                return (uint)sr.SectorId < (uint)runtime.World.Sectors.Count
                    ? ZScriptValue.FromRef(runtime.WrapSector(runtime.World.Sectors[sr.SectorId]))
                    : ZScriptValue.Null;
            case DeferredLineRef lr:
                return (uint)lr.LineId < (uint)runtime.World.Lines.Count
                    ? ZScriptValue.FromRef(runtime.WrapLine(runtime.World.Lines[lr.LineId]))
                    : ZScriptValue.Null;
            case DeferredSideRef sdr:
                return (uint)sdr.SideId < (uint)runtime.World.Sides.Count
                    ? ZScriptValue.FromRef(runtime.WrapSide(runtime.World.Sides[sdr.SideId]))
                    : ZScriptValue.Null;
            case DeferredFontRef fr:
            {
                var fontCls = runtime.Program.FindClass("Font");
                if (fontCls == null) return ZScriptValue.Null;
                string name = string.IsNullOrEmpty(fr.FontName) ? Helion.Util.Constants.Fonts.Small : fr.FontName;
                return ZScriptValue.FromRef(fontCls.CreateInstance(0, name));
            }
            case DeferredHudFontRef hfr:
            {
                var hudFontCls = runtime.Program.FindClass("HUDFont");
                var fontCls = runtime.Program.FindClass("Font");
                if (hudFontCls == null) return ZScriptValue.Null;
                ZScriptObject? fontObj = !string.IsNullOrEmpty(hfr.FontName) && fontCls != null
                    ? fontCls.CreateInstance(0, hfr.FontName)
                    : runtime.SmallFontObject;
                return ZScriptValue.FromRef(hudFontCls.CreateInstance(0, fontObj));
            }
            case DeferredDynamicValueInterpolator dvi:
            {
                var dynCls = runtime.Program.FindClass("DynamicValueInterpolator");
                if (dynCls == null) return ZScriptValue.Null;
                var state = new ZScriptNativeRegistry.DynamicValueInterpolatorState(dvi.Value, dvi.ChangeFactor, dvi.MinChange, dvi.MaxChange);
                return ZScriptValue.FromRef(dynCls.CreateInstance(runtime.Thinkers.AllocateObjectId(), state));
            }
            case DeferredInventoryBarState:
            {
                var invBarCls = runtime.Program.FindClass("InventoryBarState");
                return invBarCls != null ? ZScriptValue.FromRef(invBarCls.CreateInstance(0)) : ZScriptValue.Null;
            }
            case DeferredArray da:
            {
                var elemType = expectedType.ElementType ?? ZScriptType.Int;
                var arr = new ZScriptArray(elemType);
                foreach (var item in da.Items)
                    arr.Push(ResolveRawValue(runtime, item, elemType, idToObj));
                return ZScriptValue.FromRef(arr);
            }
            case DeferredMap dm:
            {
                var keyType = expectedType.KeyType ?? ZScriptType.String;
                var valType = expectedType.ElementType ?? ZScriptType.Int;
                var map = new ZScriptMap(keyType, valType);
                foreach (var (k, v) in dm.Entries)
                    map.Insert(ResolveRawValue(runtime, k, keyType, idToObj), ResolveRawValue(runtime, v, valType, idToObj));
                return ZScriptValue.FromRef(map);
            }
            case DeferredInlineStruct ds:
            {
                var cls = runtime.Program.FindClass(ds.ClassName);
                if (cls == null) return ZScriptValue.Null;
                var inst = cls.CreateInstance(0);
                ApplyRawFields(runtime, inst, ds.Fields, idToObj);
                return ZScriptValue.FromRef(inst);
            }
            case DeferredWeaponRef wr:
            {
                if (runtime.World.EntityManager.FindById(wr.PlayerEntityId) is Player plr)
                {
                    var weapon = plr.Inventory.Weapons.GetWeapon(wr.WeaponName);
                    if (weapon != null)
                        return ZScriptValue.FromRef(runtime.WrapWeapon(weapon));
                }
                return ZScriptValue.Null;
            }
            default:
                return ZScriptValue.Null;
        }
    }
}
