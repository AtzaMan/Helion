using System;
using System.Collections.Generic;
using System.Text.Json;
using Helion.Geometry.Vectors;
using Helion.Resources;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Util;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Sectors;
using Helion.World.Physics;
using Helion.ZScript.Compiler.Ast;
using Helion.ZScript.Runtime;

namespace Helion.ZScript.Bindings;

public static partial class ZScriptNativeRegistry
{
    private static void RegisterProjectBrutalityExtensions2(ZScriptCompiledProgram program)
    {
        var g = program.GlobalConstants;

        // Additional GZDoom global constants
        g["AMF_TARGETEMITTER"] = ZScriptValue.FromInt(1);
        g["BFGF_MISSILEORIGIN"] = ZScriptValue.FromInt(1);
        g["BFGF_HURTSOURCE"] = ZScriptValue.FromInt(2);
        g["CLOFF_NOAIM"] = ZScriptValue.FromInt(1);
        g["CLOFF_SKIPOBSTACLES"] = ZScriptValue.FromInt(2);
        g["CLOFF_SKIPENEMY"] = ZScriptValue.FromInt(4);
        g["CLOFF_SKIPFRIEND"] = ZScriptValue.FromInt(8);
        g["CLOFF_SKIPOBJECT"] = ZScriptValue.FromInt(16);
        g["CLOFF_SKIPNONSHOOTABLE"] = ZScriptValue.FromInt(32);
        g["CLOFF_CULLEDGE"] = ZScriptValue.FromInt(64);
        g["CLOFF_MUSTBESOLID"] = ZScriptValue.FromInt(128);
        g["CLOFF_IGNOREGHOST"] = ZScriptValue.FromInt(256);
        g["CLOFF_ALLOWNULL"] = ZScriptValue.FromInt(512);
        g["CLOFF_CHECKPARTIAL"] = ZScriptValue.FromInt(1024);
        g["CLOFF_MUSTBEGHOST"] = ZScriptValue.FromInt(2048);
        g["CLOFF_SKIPTARGET"] = ZScriptValue.FromInt(4096);
        g["CLOFF_MUSTBESHOOTABLE"] = ZScriptValue.FromInt(8192);
        g["CLOFF_AIM_VERT_NOOFFSET"] = ZScriptValue.FromInt(16384);
        g["CLOFF_JUMP_ON_MISS"] = ZScriptValue.FromInt(32768);
        g["CLOFF_SETTARGET"] = ZScriptValue.FromInt(65536);
        g["CLOFF_SETMASTER"] = ZScriptValue.FromInt(131072);
        g["CLOFF_SETTRACER"] = ZScriptValue.FromInt(262144);
        g["CLOFF_FROMBASE"] = ZScriptValue.FromInt(524288);
        g["CLOFF_MUL_HEIGHT"] = ZScriptValue.FromInt(1048576);
        g["CLOFF_JUMPOBJECT"] = ZScriptValue.FromInt(2097152);
        g["CLOFF_JUMPNONHOSTILE"] = ZScriptValue.FromInt(4194304);
        g["CLOFF_JUMPENEMY"] = ZScriptValue.FromInt(8388608);
        g["CLOFF_JUMPFRIEND"] = ZScriptValue.FromInt(16777216);
        g["CLOFF_NOAIM_VERT"] = ZScriptValue.FromInt(33554432);
        g["CLOFF_NOAIM_HORZ"] = ZScriptValue.FromInt(67108864);
        g["COMPATF_LIMITPAIN"] = ZScriptValue.FromInt(1 << 9);
        g["DEFSKULLSPEED"] = ZScriptValue.FromInt(20);
        g["FBF_USEAMMO"] = ZScriptValue.FromInt(1);
        g["FBF_NORANDOM"] = ZScriptValue.FromInt(2);
        g["FBF_EXPLICITANGLE"] = ZScriptValue.FromInt(4);
        g["FBF_NOPITCH"] = ZScriptValue.FromInt(8);
        g["FBF_NOFLASH"] = ZScriptValue.FromInt(16);
        g["FBF_NORANDOMPUFFZ"] = ZScriptValue.FromInt(32);
        g["FBF_PUFFTARGET"] = ZScriptValue.FromInt(64);
        g["FBF_PUFFMASTER"] = ZScriptValue.FromInt(128);
        g["FBF_PUFFTRACER"] = ZScriptValue.FromInt(256);
        g["LOF_NOSIGHTCHECK"] = ZScriptValue.FromInt(1);
        g["LOF_NOSOUNDCHECK"] = ZScriptValue.FromInt(2);
        g["LOF_DONTCHASEGOAL"] = ZScriptValue.FromInt(4);
        g["LOF_NOSEESOUND"] = ZScriptValue.FromInt(8);
        g["LOF_FULLVOLSEESOUND"] = ZScriptValue.FromInt(16);
        g["LOF_NOJUMP"] = ZScriptValue.FromInt(32);
        g["MHIT_DEFAULT"] = ZScriptValue.FromInt(-1);
        g["MHIT_DESTROY"] = ZScriptValue.FromInt(0);
        g["MHIT_PASS"] = ZScriptValue.FromInt(1);
        g["PAF_NOSKULLATTACK"] = ZScriptValue.FromInt(1);
        g["PAF_AIMFACING"] = ZScriptValue.FromInt(2);
        g["PAF_NOTARGET"] = ZScriptValue.FromInt(4);
        g["PRINT_TYPES"] = ZScriptValue.FromInt(0x1F);
        g["QF_RELATIVE"] = ZScriptValue.FromInt(1);
        g["QF_SCALEDOWN"] = ZScriptValue.FromInt(2);
        g["QF_SCALEUP"] = ZScriptValue.FromInt(4);
        g["QF_MAX"] = ZScriptValue.FromInt(8);
        g["QF_FULLINTENSITY"] = ZScriptValue.FromInt(16);
        g["QF_WAVE"] = ZScriptValue.FromInt(32);
        g["QF_3D"] = ZScriptValue.FromInt(64);
        g["QF_GROUNDONLY"] = ZScriptValue.FromInt(128);
        g["QF_AFFECTACTORS"] = ZScriptValue.FromInt(256);
        g["QF_SHAKEONLY"] = ZScriptValue.FromInt(512);
        g["QF_DAMAGEFALLOFF"] = ZScriptValue.FromInt(1024);
        g["RGF_PLAYERS"] = ZScriptValue.FromInt(1);
        g["RGF_MONSTERS"] = ZScriptValue.FromInt(2);
        g["RGF_OBJECTS"] = ZScriptValue.FromInt(4);
        g["RGF_VOODOO"] = ZScriptValue.FromInt(8);
        g["RGF_CORPSES"] = ZScriptValue.FromInt(16);
        g["RGF_NOTARGET"] = ZScriptValue.FromInt(32);
        g["RGF_NOTRACER"] = ZScriptValue.FromInt(64);
        g["RGF_NOMASTER"] = ZScriptValue.FromInt(128);
        g["RGF_CUBE"] = ZScriptValue.FromInt(256);
        g["RGF_NOSIGHT"] = ZScriptValue.FromInt(512);
        g["RGF_MISSILES"] = ZScriptValue.FromInt(1024);
        g["RGF_GIVESELF"] = ZScriptValue.FromInt(2048);
        g["RGF_INCLUSIVE"] = ZScriptValue.FromInt(4096);
        g["RGF_EXFILTER"] = ZScriptValue.FromInt(8192);
        g["RGF_EXSPECIES"] = ZScriptValue.FromInt(16384);
        g["RGF_KILLED"] = ZScriptValue.FromInt(32768);
        g["RGF_NOPIERCE"] = ZScriptValue.FromInt(65536);
        g["TELEFRAG_DAMAGE"] = ZScriptValue.FromInt(1000000);
        g["c_up"] = ZScriptValue.FromInt(0);
        g["c_down"] = ZScriptValue.FromInt(1);
        g["c_rising"] = ZScriptValue.FromInt(2);
        g["c_falling"] = ZScriptValue.FromInt(3);

        var objCls = program.FindClass("Object")!;
        var actorCls = program.FindClass("Actor")!;
        var invCls = program.FindClass("Inventory")!;
        var weaponCls = program.FindClass("Weapon")!;
        var ammoCls = program.FindClass("Ammo")!;
        var playerPawnCls = program.FindClass("PlayerPawn")!;
        var playerInfoCls = program.FindClass("PlayerInfo")!;
        var levelCls = program.FindClass("LevelLocals")!;
        var sectorCls = program.FindClass("Sector")!;
        var secPlaneCls = program.FindClass("SecPlane")!;
        var f3dFloorCls = program.FindClass("F3DFloor")!;
        var lineCls = program.FindClass("Line")!;
        var texIdCls = program.FindClass("TextureID")!;
        var texManCls = program.FindClass("TexMan")!;
        var fontCls = program.FindClass("Font")!;
        var screenCls = program.FindClass("Screen")!;
        var consoleCls = program.FindClass("Console")!;
        var cvarCls = program.FindClass("CVar")!;
        var bindingsCls = program.FindClass("Bindings")!;
        var statusBarCls = program.FindClass("BaseStatusBar")!;
        var statusScreenCls = program.FindClass("StatusScreen")!;
        var staticHandlerCls = program.FindClass("StaticEventHandler")!;
        var visualThinkerCls = program.FindClass("VisualThinker")!;
        var basicArmorCls = program.FindClass("BasicArmor")!;
        var basicArmorPickupCls = program.FindClass("BasicArmorPickup")!;
        var basicArmorBonusCls = program.FindClass("BasicArmorBonus")!;
        var optMenuCls = program.FindClass("OptionMenu")!;
        var optMenuItemCls = program.FindClass("OptionMenuItem")!;
        var netCmdCls = program.FindClass("NetworkCommand")!;
        var lineTraceDataCls = program.FindClass("FLineTraceData")!;

        // FLineTraceData.Hit3DFloor as F3DFloor struct ref
        AddScriptStructField(lineTraceDataCls, "Hit3DFloor", ZScriptType.ForClass(f3dFloorCls));

        // Sector & F3DFloor constants
        sectorCls.Constants["SECMF_FAKEFLOORONLY"] = ZScriptValue.FromInt(2);
        sectorCls.Constants["SECMF_UNDERWATER"] = ZScriptValue.FromInt(4);
        sectorCls.Constants["SECMF_UNDERWATERMASK"] = ZScriptValue.FromInt(12);
        f3dFloorCls.Constants["FF_EXISTS"] = ZScriptValue.FromInt(1);
        f3dFloorCls.Constants["FF_SOLID"] = ZScriptValue.FromInt(2);
        f3dFloorCls.Constants["FF_RENDERSIDES"] = ZScriptValue.FromInt(4);
        f3dFloorCls.Constants["FF_RENDERPLANES"] = ZScriptValue.FromInt(8);
        f3dFloorCls.Constants["FF_RENDERALL"] = ZScriptValue.FromInt(12);
        f3dFloorCls.Constants["FF_SWIMMABLE"] = ZScriptValue.FromInt(16);

        // PowerHighJump class
        EnsureClass(program, "PowerHighJump", "Powerup", ZScriptScope.Play, isStruct: false);

        // __ClassMeta & __StateMeta helpers (dispatched by bytecode emitter for ClassRef and State method calls)
        var classMetaCls = EnsureClass(program, "__ClassMeta", null, ZScriptScope.Data, isStruct: true);
        AddMethod(classMetaCls, "GetClassName", ZScriptType.Name, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string name = args.Length > 0 && args[0].RefVal is ZScriptClass c ? c.Name : string.Empty;
                res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(name));
            });
        AddMethod(classMetaCls, "IsAbstract", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(args.Length > 0 && args[0].RefVal is ZScriptClass c && c.Modifiers.HasFlag(ZScriptModifiers.Abstract));
            });
        AddMethod(classMetaCls, "GetParentClass", ZScriptType.ForClassRef(null), ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = args.Length > 0 && args[0].RefVal is ZScriptClass c && c.Parent != null
                    ? ZScriptValue.FromRef(c.Parent)
                    : ZScriptValue.Null;
            });

        var stateMetaCls = EnsureClass(program, "__StateMeta", null, ZScriptScope.Data, isStruct: true);
        AddMethod(stateMetaCls, "GetSpriteTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0 || args[0].RefVal is not EntityFrame ef)
                {
                    res[0] = ZScriptValue.Null;
                    return;
                }
                int texIdx = 0;
                string lump = $"{ef.Sprite}{(char)('A' + Math.Clamp(ef.Frame, 0, 28))}0";
                if (rt.World.ArchiveCollection.TextureManager.TryGet(lump, ResourceNamespace.Sprites, out var tex) ||
                    rt.World.ArchiveCollection.TextureManager.TryGet(lump, ResourceNamespace.Global, out tex))
                {
                    texIdx = tex.Index;
                }
                res[0] = ZScriptValue.FromRef(rt.CreateTextureId(texIdx));
            });

        // Dictionary (GZDoom string->string JSON map used by Gearbox weapon order storage)
        var dictCls = EnsureClass(program, "Dictionary", "Object", ZScriptScope.Data, isStruct: false);
        AddMethod(dictCls, "Create", ZScriptType.ForClass(dictCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromRef(dictCls.CreateInstance(0, new Dictionary<string, string>(StringComparer.Ordinal)));
            });
        AddMethod(dictCls, "FromString", ZScriptType.ForClass(dictCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                string raw = args.Length > 0 ? args[0].AsString() : string.Empty;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(raw);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in doc.RootElement.EnumerateObject())
                            {
                                map[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                                    ? (prop.Value.GetString() ?? string.Empty)
                                    : prop.Value.GetRawText();
                            }
                        }
                    }
                    catch
                    {
                        // Ignore malformed JSON and start with empty dictionary
                    }
                }
                res[0] = ZScriptValue.FromRef(dictCls.CreateInstance(0, map));
            }, ("s", ZScriptType.String, ZScriptValue.FromString(string.Empty)));
        AddMethod(dictCls, "ToString", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                if (self?.NativeHost is not Dictionary<string, string> map || map.Count == 0)
                {
                    res[0] = ZScriptValue.FromString("{}");
                    return;
                }
                using var ms = new System.IO.MemoryStream();
                using (var writer = new Utf8JsonWriter(ms))
                {
                    writer.WriteStartObject();
                    foreach (var kv in map)
                        writer.WriteString(kv.Key, kv.Value ?? string.Empty);
                    writer.WriteEndObject();
                }
                res[0] = ZScriptValue.FromString(System.Text.Encoding.UTF8.GetString(ms.ToArray()));
            });
        AddMethod(dictCls, "At", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                string key = args.Length > 0 ? args[0].AsString() : string.Empty;
                res[0] = ZScriptValue.FromString(self?.NativeHost is Dictionary<string, string> map && map.TryGetValue(key, out var val) ? val : string.Empty);
            }, ("key", ZScriptType.String, null));
        AddMethod(dictCls, "Insert", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self == null || args.Length < 2) return;
                if (self.NativeHost is not Dictionary<string, string> map)
                {
                    map = new Dictionary<string, string>(StringComparer.Ordinal);
                    self.NativeHost = map;
                }
                map[args[0].AsString()] = args[1].AsString();
            }, ("key", ZScriptType.String, null), ("value", ZScriptType.String, null));
        AddMethod(dictCls, "Remove", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is Dictionary<string, string> map && args.Length > 0)
                    map.Remove(args[0].AsString());
            }, ("key", ZScriptType.String, null));
        AddMethod(dictCls, "CheckKey", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(self?.NativeHost is Dictionary<string, string> map && args.Length > 0 && map.ContainsKey(args[0].AsString()));
            }, ("key", ZScriptType.String, null));

        // NetworkBuffer (paired with NetworkCommand & EventHandler.SendNetworkBuffer)
        var netBufCls = EnsureClass(program, "NetworkBuffer", "Object", ZScriptScope.Data, isStruct: false);
        static List<ZScriptValue> GetOrCreateBufList(ZScriptObject obj)
        {
            if (obj.NativeHost is List<ZScriptValue> list) return list;
            list = [];
            obj.NativeHost = list;
            return list;
        }
        AddMethod(netBufCls, "AddString", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromString(args[0].AsString())); });
        AddMethod(netBufCls, "AddInt", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromInt(args[0].AsInt())); });
        AddMethod(netBufCls, "AddFloat", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromFloat(args[0].AsDouble())); });
        AddMethod(netBufCls, "AddBool", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromBool(args[0].AsBool())); });
        AddMethod(netBufCls, "AddName", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, _, out rc) => { rc = 0; if (self != null && args.Length > 0) GetOrCreateBufList(self).Add(ZScriptValue.FromString(ReadStringOrName(vm, args[0]))); });
        AddMethod(netBufCls, "AddStringArray", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self == null || args.Length == 0 || args[0].RefVal is not ZScriptArray arr) return;
                var clone = new ZScriptArray(ZScriptType.String);
                for (int i = 0; i < arr.Size; i++)
                    clone.Push(ZScriptValue.FromString(arr.Get(i).AsString()));
                GetOrCreateBufList(self).Add(ZScriptValue.FromRef(clone));
            });
        AddMethod(netCmdCls, "ReadStringArray", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is not ZScriptNetworkCommandBuffer b || args.Length == 0 || args[0].RefVal is not ZScriptArray outArr)
                    return;
                var next = b.ReadNext();
                if (next.RefVal is ZScriptArray srcArr)
                {
                    for (int i = 0; i < srcArr.Size; i++)
                        outArr.Push(ZScriptValue.FromString(srcArr.Get(i).AsString()));
                }
            });

        // Destructible, InventoryBarState, Team, DropItem, TerrainDef, FCheckPosition, WeaponSlots
        var destructibleCls = EnsureClass(program, "Destructible", null, ZScriptScope.Play, isStruct: true);
        AddMethod(destructibleCls, "ProjectileHitPlane", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Static, NoOpNative);
        AddMethod(destructibleCls, "ProjectileHitLinedef", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Static, NoOpNative);

        var invBarStateCls = EnsureClass(program, "InventoryBarState", "Object", ZScriptScope.Ui, isStruct: false);
        AddMethod(invBarStateCls, "Create", ZScriptType.ForClass(invBarStateCls), ZScriptScope.Ui, ZScriptModifiers.Static,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromRef(invBarStateCls.CreateInstance(0)); });

        var teamCls = EnsureClass(program, "Team", "Object", ZScriptScope.Data, isStruct: false);
        AddMethod(teamCls, "GetTextColor", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(11); }); // Font.CR_UNTRANSLATED

        var dropItemCls = EnsureClass(program, "DropItem", "Object", ZScriptScope.Play, isStruct: false);
        AddScriptStructField(dropItemCls, "Name", ZScriptType.Name);
        AddScriptStructField(dropItemCls, "Probability", ZScriptType.Int);
        AddScriptStructField(dropItemCls, "Amount", ZScriptType.Int);
        AddScriptStructField(dropItemCls, "Next", ZScriptType.ForClass(dropItemCls));

        var terrainDefCls = EnsureClass(program, "TerrainDef", null, ZScriptScope.Data, isStruct: true);
        AddScriptStructField(terrainDefCls, "TerrainName", ZScriptType.Name);
        AddScriptStructField(terrainDefCls, "IsLiquid", ZScriptType.Bool);
        AddScriptStructField(terrainDefCls, "FootClip", ZScriptType.Double);
        AddScriptStructField(terrainDefCls, "Friction", ZScriptType.Double);
        AddScriptStructField(terrainDefCls, "DamageAmount", ZScriptType.Int);
        AddScriptStructField(terrainDefCls, "DamageTimeMask", ZScriptType.Int);
        AddScriptStructField(terrainDefCls, "Splash", ZScriptType.Int);

        var fCheckPosCls = EnsureClass(program, "FCheckPosition", null, ZScriptScope.Play, isStruct: true);
        AddScriptStructField(fCheckPosCls, "thing", ZScriptType.ForClass(actorCls));
        AddScriptStructField(fCheckPosCls, "pos", ZScriptType.Vector3);
        AddScriptStructField(fCheckPosCls, "sector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(fCheckPosCls, "floorz", ZScriptType.Double);
        AddScriptStructField(fCheckPosCls, "ceilingz", ZScriptType.Double);
        AddScriptStructField(fCheckPosCls, "dropoffz", ZScriptType.Double);
        AddScriptStructField(fCheckPosCls, "floorpic", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(fCheckPosCls, "floorsector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(fCheckPosCls, "ceilingpic", ZScriptType.ForClass(texIdCls));
        AddScriptStructField(fCheckPosCls, "ceilingsector", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(fCheckPosCls, "touchmidtex", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "abovemidtex", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "floatok", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "FromPMove", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "ceilingline", ZScriptType.ForClass(lineCls));
        AddScriptStructField(fCheckPosCls, "stepthing", ZScriptType.ForClass(actorCls));
        AddScriptStructField(fCheckPosCls, "DoRipping", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "portalstep", ZScriptType.Bool);
        AddScriptStructField(fCheckPosCls, "portalgroup", ZScriptType.Int);
        AddScriptStructField(fCheckPosCls, "BlockingMobj", ZScriptType.ForClass(actorCls));
        AddScriptStructField(fCheckPosCls, "BlockingLine", ZScriptType.ForClass(lineCls));
        AddScriptStructField(fCheckPosCls, "Blocking3DFloor", ZScriptType.ForClass(f3dFloorCls));
        AddScriptStructField(fCheckPosCls, "BlockingCeiling", ZScriptType.ForClass(sectorCls));
        AddScriptStructField(fCheckPosCls, "BlockingFloor", ZScriptType.ForClass(sectorCls));
        AddMethod(fCheckPosCls, "ClearLastRipped", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);

        var weaponSlotsCls = EnsureClass(program, "WeaponSlots", null, ZScriptScope.Data, isStruct: true);
        AddMultiReturnMethod(weaponSlotsCls, "LocateWeapon",
            [ZScriptType.Bool, ZScriptType.Int, ZScriptType.Int],
            ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 3;
                res[0] = ZScriptValue.FromBool(false);
                res[1] = ZScriptValue.Zero;
                res[2] = ZScriptValue.Zero;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string wName = args[0].RefVal is ZScriptClass wc ? wc.Name : ReadStringOrName(vm, args[0]);
                var def = rt.World.EntityManager.DefinitionComposer.GetByExactName(wName)
                    ?? rt.World.EntityManager.DefinitionComposer.GetByName(wName);
                if (def == null) return;
                var player = (self?.NativeHost as Player)
                    ?? (rt.World.EntityManager.Players.Count > 0 ? rt.World.EntityManager.Players[0] : null);
                if (player != null)
                {
                    var ws = player.Inventory.Weapons.GetWeaponSlot(def);
                    if (ws.Slot >= 0)
                    {
                        res[0] = ZScriptValue.FromBool(true);
                        res[1] = ZScriptValue.FromInt(ws.Slot);
                        res[2] = ZScriptValue.FromInt(ws.SubSlot);
                        return;
                    }
                }
                int slot = def.Properties.Weapons.SlotNumber;
                if (slot < 0)
                    return;
                res[0] = ZScriptValue.FromBool(true);
                res[1] = ZScriptValue.FromInt(slot);
                res[2] = ZScriptValue.FromInt((int)Math.Round(def.Properties.Weapons.SlotPriority * 100.0));
            }, ("weap", ZScriptType.ForClassRef(weaponCls), null));

        // Object global CVar / state properties & utility methods
        AddField(objCls, "consolestate", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.Zero, readOnly: true);
        AddField(objCls, "net_arbitrator", ZScriptType.Int, ZScriptScope.Data, (_, _) => ZScriptValue.Zero, readOnly: true);
        AddField(objCls, "cl_maxdecals", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.GetCVar("cl_maxdecals")?.IntValue ?? 1024), readOnly: true);
        AddField(objCls, "con_midtime", ZScriptType.Double, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromFloat(GetRuntime(vm)?.GetCVar("con_midtime")?.FloatValue ?? 3.0), readOnly: true);
        AddField(objCls, "generic_ui", ZScriptType.Bool, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.GetCVar("generic_ui")?.BoolValue ?? false), readOnly: true);
        AddField(objCls, "msgmidcolor", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.GetCVar("msgmidcolor")?.IntValue ?? 5), readOnly: true);
        AddField(objCls, "msgmidcolor2", ZScriptType.Int, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromInt(GetRuntime(vm)?.GetCVar("msgmidcolor2")?.IntValue ?? 4), readOnly: true);
        AddField(objCls, "sv_nomonsters", ZScriptType.Bool, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromBool(GetRuntime(vm)?.World.Config.Game.NoMonsters.Value ?? false), readOnly: true);
        AddField(objCls, "originalbigfont", ZScriptType.ForClass(fontCls), ZScriptScope.Data,
            (vm, _) => GetRuntime(vm) is { } rt ? ZScriptValue.FromRef(rt.CreateFont(Constants.Fonts.LargeHud)) : ZScriptValue.Null, readOnly: true);
        AddField(objCls, "Teams", ZScriptType.ForArray(ZScriptType.ForClass(teamCls)), ZScriptScope.Data,
            (_, _) =>
            {
                var arr = new ZScriptArray(ZScriptType.ForClass(teamCls));
                for (int i = 0; i < 16; i++)
                    arr.Push(ZScriptValue.FromRef(teamCls.CreateInstance(0)));
                return ZScriptValue.FromRef(arr);
            }, readOnly: true);

        if (objCls.MethodsByName.TryGetValue("GetDefaultByType", out var gdtMethod) && gdtMethod.ReturnTypes.Count > 0)
            gdtMethod.ReturnTypes[0] = ZScriptType.ForClass(actorCls);

        AddMethod(objCls, "AbsAngle", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                double a = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double b = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double d = (b - a) % 360.0;
                if (d > 180.0) d -= 360.0;
                else if (d < -180.0) d += 360.0;
                res[0] = ZScriptValue.FromFloat(Math.Abs(d));
            }, ("ang1", ZScriptType.Double, null), ("ang2", ZScriptType.Double, null));

        AddMethod(objCls, "S_ChangeMusic", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string music = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                GetRuntime(vm)?.ActiveStatusScreenHost?.ChangeMusic?.Invoke(music);
                res[0] = ZScriptValue.FromBool(true);
            }, ("music_name", ZScriptType.String, ZScriptValue.FromString(string.Empty)));

        AddMethod(objCls, "G_SkillName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromString(GetRuntime(vm)?.World.SkillDefinition.SkillName ?? "Hurt Me Plenty");
            });

        AddMethod(objCls, "GetReplacement", ZScriptType.ForClassRef(actorCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                string name = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                var def = rt.World.EntityManager.DefinitionComposer.GetByName(name);
                var cls = def != null ? (def.ScriptClass ?? vm.Program.FindClass(def.Name)) : vm.Program.FindClass(name);
                res[0] = cls != null ? ZScriptValue.FromRef(cls) : args[0];
            }, ("cls", ZScriptType.ForClassRef(actorCls), null));

        AddMethod(objCls, "GetReplacee", ZScriptType.ForClassRef(actorCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                if (args[0].RefVal is ZScriptClass c && !string.IsNullOrEmpty(c.ReplacesName))
                {
                    var rep = vm.Program.FindClass(c.ReplacesName);
                    if (rep != null) { res[0] = ZScriptValue.FromRef(rep); return; }
                }
                res[0] = args[0];
            }, ("cls", ZScriptType.ForClassRef(actorCls), null));

        // StaticEventHandler.Find
        AddMethod(staticHandlerCls, "Find", ZScriptType.ForClass(staticHandlerCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                string clsName = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                var found = rt.Events.FindHandler(clsName);
                res[0] = found != null ? ZScriptValue.FromRef(found) : ZScriptValue.Null;
            }, ("type", ZScriptType.ForClassRef(staticHandlerCls), null));

        // VisualThinker native-backed fields & methods
        static ZScriptVisualThinkerHost? GetVisualThinker(ZScriptObject? self) =>
            self?.NativeHost as ZScriptVisualThinkerHost;

        AddField(visualThinkerCls, "Pos", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec3.FromVec3D(vt.Pos) : new ZScriptVec3()),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec3 v) vt.Pos = v.ToVec3D(); });
        AddField(visualThinkerCls, "Prev", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec3.FromVec3D(vt.Prev) : new ZScriptVec3()),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec3 v) vt.Prev = v.ToVec3D(); });
        AddField(visualThinkerCls, "Vel", ZScriptType.Vector3, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec3.FromVec3D(vt.Vel) : new ZScriptVec3()),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec3 v) vt.Vel = v.ToVec3D(); });
        AddField(visualThinkerCls, "Scale", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec2.FromVec2D(vt.Scale) : new ZScriptVec2(1, 1)),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec2 v) vt.Scale = v.ToVec2D(); });
        AddField(visualThinkerCls, "PrevScale", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec2.FromVec2D(vt.PrevScale) : new ZScriptVec2(1, 1)),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec2 v) vt.PrevScale = v.ToVec2D(); });
        AddField(visualThinkerCls, "Offset", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(GetVisualThinker(self) is { } vt ? ZScriptVec2.FromVec2D(vt.Offset) : new ZScriptVec2()),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt && val.RefVal is ZScriptVec2 v) vt.Offset = v.ToVec2D(); });
        AddField(visualThinkerCls, "Alpha", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetVisualThinker(self)?.Alpha ?? 1.0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.Alpha = val.AsDouble(); });
        AddField(visualThinkerCls, "PrevAlpha", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetVisualThinker(self)?.PrevAlpha ?? 1.0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.PrevAlpha = val.AsDouble(); });
        AddField(visualThinkerCls, "Roll", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetVisualThinker(self)?.Roll ?? 0.0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.Roll = val.AsDouble(); });
        AddField(visualThinkerCls, "PrevRoll", ZScriptType.Double, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromFloat(GetVisualThinker(self)?.PrevRoll ?? 0.0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.PrevRoll = val.AsDouble(); });
        AddField(visualThinkerCls, "Flags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetVisualThinker(self)?.Flags ?? 0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.Flags = val.AsInt(); });
        AddField(visualThinkerCls, "ScFlags", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetVisualThinker(self)?.ScFlags ?? 0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.ScFlags = val.AsInt(); });
        AddField(visualThinkerCls, "LightLevel", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetVisualThinker(self)?.LightLevel ?? -1),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.LightLevel = val.AsInt(); });
        AddField(visualThinkerCls, "Translation", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetVisualThinker(self)?.Translation ?? 0),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.Translation = val.AsInt(); });
        AddField(visualThinkerCls, "SColor", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt((int)(GetVisualThinker(self)?.SColor ?? 0xFFFFFFu)),
            (_, self, val) => { if (GetVisualThinker(self) is { } vt) vt.SColor = (uint)(val.AsInt() & 0xFFFFFF); });
        AddField(visualThinkerCls, "Texture", ZScriptType.ForClass(texIdCls), ZScriptScope.Play,
            (vm, self) =>
            {
                int idx = GetVisualThinker(self)?.TextureIndex ?? 0;
                var rt = GetRuntime(vm);
                return ZScriptValue.FromRef(rt != null ? rt.CreateTextureId(idx) : texIdCls.CreateInstance(0, idx));
            },
            (vm, self, val) =>
            {
                if (GetVisualThinker(self) is not { } vt)
                    return;
                int texIdx = 0;
                if (val.RefVal is ZScriptObject tObj)
                {
                    if (tObj.NativeHost is int h)
                        texIdx = h;
                    else if (tObj.Class.FindField("TexIndex") is { } tf)
                        texIdx = tObj.GetScriptField(tf).AsInt();
                }
                else
                {
                    texIdx = val.AsInt();
                }
                vt.TextureIndex = texIdx;
                if (texIdx > 0 && GetRuntime(vm) is { } rt && rt.TryGetTextureInfo(texIdx, out string texName, out _, out _))
                    vt.TextureName = texName;
                else
                    vt.TextureName = null;
            });

        AddMethod(visualThinkerCls, "SetRenderStyle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetVisualThinker(self) is { } vt && args.Length > 0)
                    vt.RenderStyle = (RenderStyle)args[0].AsInt();
            }, ("style", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(visualThinkerCls, "GetRenderStyle", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromInt((int)(GetVisualThinker(self)?.RenderStyle ?? RenderStyle.Normal));
            });
        AddMethod(visualThinkerCls, "UpdateWaterLevel", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(visualThinkerCls, "Tick", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetVisualThinker(self) is not { } vt)
                    return;
                vt.Prev = vt.Pos;
                vt.PrevRoll = vt.Roll;
                vt.PrevScale = vt.Scale;
                vt.PrevAlpha = vt.Alpha;
                vt.Pos += vt.Vel;
                vt.HasTicked = true;
            });

        // BasicArmor / BasicArmorPickup / BasicArmorBonus fields & methods
        foreach (var armorC in new[] { basicArmorCls, basicArmorPickupCls, basicArmorBonusCls })
        {
            AddScriptStructField(armorC, "MaxAbsorb", ZScriptType.Int);
            AddScriptStructField(armorC, "MaxFullAbsorb", ZScriptType.Int);
            AddScriptStructField(armorC, "BonusCount", ZScriptType.Int);
            AddScriptStructField(armorC, "ArmorType", ZScriptType.Name);
        }
        AddMethod(basicArmorPickupCls, "GetSaveAmount", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e)
                    res[0] = ZScriptValue.FromInt(e.Definition.Properties.Armor.SaveAmount);
                else if (self != null && self.Class.FindField("SaveAmount") is { } f)
                    res[0] = self.GetScriptField(f);
                else
                    res[0] = ZScriptValue.FromInt(100);
            });

        // StatusScreen / DoomStatusScreen enums, fields, and methods
        statusScreenCls.Constants["StatCount"] = ZScriptValue.FromInt(0);
        statusScreenCls.Constants["ShowNextLoc"] = ZScriptValue.FromInt(1);
        statusScreenCls.Constants["NoState"] = ZScriptValue.FromInt(2);
        statusScreenCls.Constants["LeavingIntermission"] = ZScriptValue.FromInt(3);

        var interFontCls = EnsureClass(program, "__InterFontHolder", null, ZScriptScope.Ui, isStruct: true);
        AddField(interFontCls, "mFont", ZScriptType.ForClass(fontCls), ZScriptScope.Ui,
            (vm, _) => GetRuntime(vm) is { } rt ? ZScriptValue.FromRef(rt.CreateFont(Constants.Fonts.LargeHud)) : ZScriptValue.Null, readOnly: true);
        AddScriptStructField(interFontCls, "mColor", ZScriptType.Int);

        var interBgCls = EnsureClass(program, "InterBackground", "Object", ZScriptScope.Ui, isStruct: false);
        AddMethod(interBgCls, "updateAnimatedBack", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None, NoOpNative);

        AddScriptStructField(statusScreenCls, "CurState", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "acceleratestage", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "cnt_pause", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "scaleFactorX", ZScriptType.Double);
        AddScriptStructField(statusScreenCls, "scaleFactorY", ZScriptType.Double);
        AddScriptStructField(statusScreenCls, "wrapwidth", ZScriptType.Int);
        AddScriptStructField(statusScreenCls, "lnametexts", ZScriptType.ForArray(ZScriptType.String));
        AddField(statusScreenCls, "mapname", ZScriptType.ForClass(interFontCls), ZScriptScope.Ui,
            (_, _) => ZScriptValue.FromRef(interFontCls.CreateInstance(0)), readOnly: true);
        AddField(statusScreenCls, "bg", ZScriptType.ForClass(interBgCls), ZScriptScope.Ui,
            (_, _) => ZScriptValue.FromRef(interBgCls.CreateInstance(0)), readOnly: true);
        AddMethod(statusScreenCls, "PlaySound", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (args.Length == 0)
                    return;
                string snd = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(snd))
                    return;
                if (self?.NativeHost is ZScriptStatusScreenHost host && host.PlaySound != null)
                    host.PlaySound(snd);
                else
                    GetRuntime(vm)?.World.SoundManager.PlayStaticSound(snd);
            }, ("snd", ZScriptType.Name, null));
        AddMethod(statusScreenCls, "StartMusic", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptStatusScreenHost host)
                    host.StartMusic?.Invoke();
                else
                    GetRuntime(vm)?.ActiveStatusScreenHost?.StartMusic?.Invoke();
            });
        AddMethod(statusScreenCls, "updateNoState", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;
                int pause = self.Class.FindField("cnt_pause") is { } pf ? self.GetScriptField(pf).AsInt() : 0;
                pause--;
                SetStructField(self, "cnt_pause", ZScriptValue.FromInt(pause));
                if (pause <= 0)
                    SetStructField(self, "CurState", ZScriptValue.FromInt(3)); // LeavingIntermission
            });
        AddMethod(statusScreenCls, "updateShowNextLoc", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;
                int pause = self.Class.FindField("cnt_pause") is { } pf ? self.GetScriptField(pf).AsInt() : 0;
                int accel = self.Class.FindField("acceleratestage") is { } af ? self.GetScriptField(af).AsInt() : 0;
                pause--;
                SetStructField(self, "cnt_pause", ZScriptValue.FromInt(pause));
                if (pause <= 0 || accel != 0)
                    SetStructField(self, "CurState", ZScriptValue.FromInt(3)); // LeavingIntermission
            });
        AddMethod(statusScreenCls, "initShowNextLoc", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self == null)
                    return;
                SetStructField(self, "acceleratestage", ZScriptValue.Zero);
                if (self.NativeHost is ZScriptStatusScreenHost host && !host.HasNextMap)
                {
                    SetStructField(self, "CurState", ZScriptValue.FromInt(3)); // LeavingIntermission
                    return;
                }
                SetStructField(self, "CurState", ZScriptValue.FromInt(1)); // ShowNextLoc
                SetStructField(self, "cnt_pause", ZScriptValue.FromInt(35 * 4));
            });

        // OptionMenu / OptionMenuItem fields & methods
        AddScriptStructField(optMenuItemCls, "mGrayCheck", ZScriptType.ForClass(cvarCls));
        AddMethod(optMenuItemCls, "DrawLabel", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, args, res, out rc) => { rc = 1; res[0] = args.Length > 0 ? args[0] : ZScriptValue.Zero; });
        AddMethod(optMenuItemCls, "GetAction", ZScriptType.Name, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                string act = self != null && self.Class.FindField("mAction") is { } f ? self.GetScriptField(f).AsString() : string.Empty;
                res[0] = ZScriptValue.FromInt(vm.Program.Names.Intern(act));
            });
        AddMethod(optMenuCls, "OptionHeight", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(16); });

        // Sector FColormap struct & Sector.ColorMap field (so cursector.colormap.lightcolor returns white 0x00FFFFFF)
        var fColormapCls = EnsureClass(program, "FColormap", null, ZScriptScope.Data, isStruct: true);
        AddField(fColormapCls, "LightColor", ZScriptType.Color, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromInt(0x00FFFFFF));
        AddField(fColormapCls, "FadeColor", ZScriptType.Color, ZScriptScope.Data,
            (_, _) => ZScriptValue.Zero);
        AddField(fColormapCls, "Desaturation", ZScriptType.Int, ZScriptScope.Data,
            (_, _) => ZScriptValue.Zero);
        AddField(fColormapCls, "BlendFactor", ZScriptType.Int, ZScriptScope.Data,
            (_, _) => ZScriptValue.Zero);
        var defaultColorMapObj = fColormapCls.CreateInstance(0);
        AddField(sectorCls, "ColorMap", ZScriptType.ForClass(fColormapCls), ZScriptScope.Data,
            (_, _) => ZScriptValue.FromRef(defaultColorMapObj), readOnly: true);

        RegisterExtendedActorBindings2(actorCls, invCls, weaponCls, ammoCls, dropItemCls, terrainDefCls);
        RegisterExtendedPlayerLevelUiBindings2(actorCls, ammoCls, playerPawnCls, playerInfoCls, weaponSlotsCls, levelCls, sectorCls, secPlaneCls, f3dFloorCls, texIdCls, texManCls, fontCls, screenCls, consoleCls, bindingsCls, statusBarCls, visualThinkerCls);
    }

    private static void RegisterExtendedActorBindings2(
        ZScriptClass actorCls, ZScriptClass invCls, ZScriptClass weaponCls, ZScriptClass ammoCls,
        ZScriptClass dropItemCls, ZScriptClass terrainDefCls)
    {
        // Actor fields
        AddField(actorCls, "AttackSound", ZScriptType.Sound, ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromInt(vm.Program.Names.Intern(GetEntity(self)?.Definition.Properties.AttackSound ?? string.Empty)), readOnly: false);
        AddField(actorCls, "BounceSound", ZScriptType.Sound, ZScriptScope.Data,
            (vm, self) => ZScriptValue.FromInt(vm.Program.Names.Intern(GetEntity(self)?.Definition.Properties.BounceSound ?? string.Empty)), readOnly: false);
        AddField(actorCls, "bBounceOnFloors", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e &&
                ((e.ZDoomFlags & ZDoomEntityFlags.BounceOnFloors) != 0 ||
                 (e.Definition.Properties.BounceType != DecorateBounceType.None && !e.BounceOnCeilings && (e.ZDoomFlags & ZDoomEntityFlags.BounceOnWalls) == 0))),
            (_, self, v) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (v.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.BounceOnFloors;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.BounceOnFloors;
                    e.RefreshZDoomBounceActive();
                }
            });
        AddField(actorCls, "bBounceOnWalls", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.ZDoomFlags & ZDoomEntityFlags.BounceOnWalls) != 0),
            (_, self, v) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (v.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.BounceOnWalls;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.BounceOnWalls;
                    e.RefreshZDoomBounceActive();
                }
            });
        AddField(actorCls, "bAllowBounceOnActors", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.ZDoomFlags & ZDoomEntityFlags.BounceOnActors) != 0),
            (_, self, v) =>
            {
                if (GetEntity(self) is Entity e)
                {
                    if (v.AsBool()) e.ZDoomFlags |= ZDoomEntityFlags.BounceOnActors;
                    else e.ZDoomFlags &= ~ZDoomEntityFlags.BounceOnActors;
                }
            });
        AddField(actorCls, "bBounceAutoOff", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && e.HasZDoomBounceAutoOff()),
            (_, _, _) => { });
        AddField(actorCls, "bHitOwner", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), (_, _, _) => { });
        AddField(actorCls, "bNOBOSSRIP", ZScriptType.Bool, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromBool(false), (_, _, _) => { });
        AddField(actorCls, "bXFLIP", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && (e.RenderFlags & (int)ZScriptRenderFlags.XFlip) != 0),
            (_, self, v) => { if (GetEntity(self) is Entity e) { if (v.AsBool()) e.RenderFlags |= (int)ZScriptRenderFlags.XFlip; else e.RenderFlags &= ~(int)ZScriptRenderFlags.XFlip; } });
        AddField(actorCls, "bouncecount", ZScriptType.Int, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Definition.Properties.BounceCount ?? 0),
            (_, _, _) => { });
        AddField(actorCls, "FloatBobStrength", ZScriptType.Double, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.FloatBobStrength ?? 1.0),
            (_, _, _) => { });
        AddField(actorCls, "MinVel", ZScriptType.Double, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromFloat(0.0), (_, _, _) => { });
        AddField(actorCls, "MissileHeight", ZScriptType.Double, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.MissileHeight ?? 32.0), (_, _, _) => { });
        AddField(actorCls, "SpawnAngle", ZScriptType.Int, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromInt(GetEntity(self) is Entity e ? (int)Math.Round(e.AngleRadians * ZScriptMath.RadToDeg) : 0),
            (_, _, _) => { });
        AddField(actorCls, "special1", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Args.Arg0 ?? 0),
            (_, self, v) => { if (GetEntity(self) is Entity e) e.Args.Arg0 = v.AsInt(); });
        AddField(actorCls, "special2", ZScriptType.Int, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromInt(GetEntity(self)?.Args.Arg1 ?? 0),
            (_, self, v) => { if (GetEntity(self) is Entity e) e.Args.Arg1 = v.AsInt(); });

        // Inventory & Weapon fields + methods
        AddField(invCls, "pickupMsg", ZScriptType.String, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromString(GetEntity(self)?.Definition.Properties.Inventory.PickupMessage ?? string.Empty),
            (_, _, _) => { });
        AddMethod(invCls, "BecomeItem", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(invCls, "CanPickup", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); });
        AddMethod(invCls, "GetSpeedFactor", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(1.0); });
        AddMethod(invCls, "OwnerDied", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);

        AddField(weaponCls, "bMELEEWEAPON", ZScriptType.Bool, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromBool(GetEntity(self) is Entity e && e.Flags.WeaponMeleeWeapon()),
            (_, self, v) => { if (GetEntity(self) is Entity e) { if (v.AsBool()) e.Flags.SetWeaponMeleeWeapon(); else e.Flags.ClearWeaponMeleeWeapon(); } });
        AddMethod(weaponCls, "AddAmmo", ZScriptType.ForClass(ammoCls), ZScriptScope.Play, ZScriptModifiers.Virtual,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 3) return;
                var owner = GetEntity(args[0].RefVal as ZScriptObject);
                string ammoName = args[1].RefVal is ZScriptClass ac ? ac.Name : ReadStringOrName(vm, args[1]);
                int amount = args[2].AsInt();
                if (owner is Player p && !string.IsNullOrEmpty(ammoName) && amount > 0)
                {
                    var def = rt.World.EntityManager.DefinitionComposer.GetByName(ammoName);
                    if (def != null)
                        p.Inventory.Add(def, amount);
                }
            });
        AddMethod(weaponCls, "GetReadyState", ZScriptType.State, ZScriptScope.Data, ZScriptModifiers.Virtual,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                if (e != null && e.Definition.States.Labels.TryGetValue("Ready", out int idx) && (uint)idx < (uint)WorldStatic.Frames.Count)
                    res[0] = ZScriptValue.FromRef(WorldStatic.Frames[idx]);
                else
                    res[0] = ZScriptValue.Null;
            });

        // Actor methods
        AddMethod(actorCls, "A_AttachLight", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action | ZScriptModifiers.VarArg,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.IsDisposed || args.Length < 4) return;
                string lightId = ReadStringOrName(vm, args[0]);
                if (string.IsNullOrEmpty(lightId)) return;
                int rawType = args[1].AsInt();
                var lightType = (uint)rawType <= 4u
                    ? (Helion.Resources.Definitions.Zdoom.DynamicLightType)rawType
                    : Helion.Resources.Definitions.Zdoom.DynamicLightType.Point;
                uint argb = args[2].Kind == ZScriptRegKind.String
                    ? ZScriptColor.Parse(args[2].AsString())
                    : unchecked((uint)args[2].AsInt());
                Vec3F color = new(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f);
                float radius1 = MathF.Max(0f, (float)args[3].AsDouble());
                float radius2 = args.Length > 4 ? MathF.Max(0f, (float)args[4].AsDouble()) : 0f;
                int flags = args.Length > 5 ? args[5].AsInt() : 0;
                Vec3F ofs = Vec3F.Zero;
                if (args.Length > 6 && args[6].RefVal is ZScriptVec3 v3)
                    ofs = new Vec3F((float)v3.X, (float)v3.Y, (float)v3.Z);
                float param = args.Length > 7 ? (float)args[7].AsDouble() : 1f;
                e.AttachDynamicLight(new Entity.AttachedDynamicLight
                {
                    Id = lightId,
                    Type = lightType,
                    Color = color,
                    Size = radius1,
                    SecondarySize = radius2 > 0f ? radius2 : radius1,
                    Interval = param > 0.01f ? param : 1f,
                    Chance = Math.Clamp(param, 0f, 1f),
                    Offset = ofs,
                    Subtractive = (flags & 1) != 0,
                    DontLightSelf = (flags & 4) != 0,
                    IsWorldOffset = true,
                    SpawnTick = e.World.Gametick
                });
            });
        AddMethod(actorCls, "A_CallSpecial", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "A_SetFriendly", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Action,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    if (args[0].AsBool()) e.Flags.SetFriendly();
                    else e.Flags.ClearFriendly();
                }
            });

        AddMethod(actorCls, "OverlayID", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Action,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(1); }); // PSP_WEAPON

        AddMethod(actorCls, "Distance2DSquared", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    double dx = a.Position.X - b.Position.X, dy = a.Position.Y - b.Position.Y;
                    res[0] = ZScriptValue.FromFloat(dx * dx + dy * dy);
                }
                else res[0] = ZScriptValue.FromFloat(0.0);
            });
        AddMethod(actorCls, "Distance3DSquared", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    double dx = a.Position.X - b.Position.X, dy = a.Position.Y - b.Position.Y, dz = a.Position.Z - b.Position.Z;
                    res[0] = ZScriptValue.FromFloat(dx * dx + dy * dy + dz * dz);
                }
                else res[0] = ZScriptValue.FromFloat(0.0);
            });
        AddMethod(actorCls, "DistanceBySpeed", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length >= 2 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    double speed = Math.Max(0.001, args[1].AsDouble());
                    double dx = a.Position.X - b.Position.X, dy = a.Position.Y - b.Position.Y;
                    res[0] = ZScriptValue.FromFloat(Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy) / speed));
                }
                else res[0] = ZScriptValue.FromFloat(1.0);
            });

        AddMethod(actorCls, "Vec2Angle", ZScriptType.Vector2, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                double len = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double angRad = (args.Length > 1 ? args[1].AsDouble() : 0.0) * ZScriptMath.DegToRad;
                var e = GetEntity(self);
                double ox = e != null ? e.Position.X : 0.0;
                double oy = e != null ? e.Position.Y : 0.0;
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(ox + Math.Cos(angRad) * len, oy + Math.Sin(angRad) * len));
            });
        AddMethod(actorCls, "Vec2OffsetZ", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double x = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double y = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double z = args.Length > 2 ? args[2].AsDouble() : (e?.Position.Z ?? 0.0);
                res[0] = ZScriptValue.FromRef(new ZScriptVec3((e?.Position.X ?? 0.0) + x, (e?.Position.Y ?? 0.0) + y, z));
            });
        AddMethod(actorCls, "PosRelative", ZScriptType.Vector3, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                res[0] = ZScriptValue.FromRef(e != null ? ZScriptVec3.FromVec3D(e.Position) : new ZScriptVec3());
            });

        AddMethod(actorCls, "GetTag", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var def = ResolveActorEntityDef(vm, self);
                string defStr = args.Length > 0 ? args[0].AsString() : string.Empty;
                string tag = def?.Properties.Tag ?? string.Empty;
                if (string.IsNullOrEmpty(tag))
                    tag = !string.IsNullOrEmpty(defStr) ? defStr : (def?.Name ?? self?.Class.Name ?? string.Empty);
                if (tag.StartsWith('$') && GetRuntime(vm) is { } rt)
                    tag = rt.World.ArchiveCollection.Definitions.Language.GetMessage(tag);
                res[0] = ZScriptValue.FromString(tag);
            });
        AddMethod(actorCls, "SetTag", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && args.Length > 0)
                    e.Definition.Properties.Tag = args[0].AsString();
            });
        AddMethod(actorCls, "GetCharacterName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                res[0] = ZScriptValue.FromString(e?.Definition.Properties.Tag ?? e?.Definition.Name ?? self?.Class.Name ?? string.Empty);
            });
        AddMethod(actorCls, "DisplayNameTag", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.None, NoOpNative);

        AddMethod(actorCls, "IsFriend", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    bool aGood = a.PlayerObj != null || a.Flags.Friendly();
                    bool bGood = b.PlayerObj != null || b.Flags.Friendly();
                    res[0] = ZScriptValue.FromBool(aGood && bGood);
                }
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "IsVisible", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                    res[0] = ZScriptValue.FromBool(a.World.CheckLineOfSight(a, b));
                else
                    res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "CheckRange", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0)
                {
                    double range = args[0].AsDouble();
                    bool twoD = args.Length > 1 && args[1].AsBool();
                    var p = e.World.Player;
                    if (p == null) { res[0] = ZScriptValue.FromBool(true); return; }
                    double dx = e.Position.X - p.Position.X, dy = e.Position.Y - p.Position.Y;
                    double dz = twoD ? 0.0 : (e.Position.Z - p.Position.Z);
                    res[0] = ZScriptValue.FromBool((dx * dx + dy * dy + dz * dz) > range * range);
                }
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "CheckNoDelay", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(true); });
        AddMethod(actorCls, "ClearCounters", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e)
                {
                    e.Flags.ClearCountKill();
                    e.Flags.ClearCountItem();
                }
            });
        AddMethod(actorCls, "ClearInterpolation", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) => { rc = 0; GetEntity(self)?.ResetInterpolation(); });
        AddMethod(actorCls, "CopyFriendliness", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity a && args.Length > 0 && GetEntity(args[0].RefVal as ZScriptObject) is Entity b)
                {
                    if (b.Flags.Friendly() || b.PlayerObj != null) a.Flags.SetFriendly();
                    else a.Flags.ClearFriendly();
                }
            });
        AddMethod(actorCls, "HandleSpawnFlags", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(actorCls, "GetPointer", ZScriptType.ForClass(actorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var e = GetEntity(self);
                if (rt == null || e == null) { res[0] = ZScriptValue.Null; return; }
                int ptr = args.Length > 0 ? args[0].AsInt() : 0;
                Entity? target = ResolveActorPointer(e, ptr);
                res[0] = target != null ? ZScriptValue.FromRef(rt.GetOrWrapEntity(target)) : ZScriptValue.Null;
            });
        AddMethod(actorCls, "AimTarget", ZScriptType.ForClass(actorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var e = GetEntity(self);
                var hit = e != null ? FindAimTarget(e, 2048.0) : null;
                res[0] = hit != null && rt != null ? ZScriptValue.FromRef(rt.GetOrWrapEntity(hit)) : ZScriptValue.Null;
            });
        AddMethod(actorCls, "AimLineAttack", ZScriptType.Double, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(GetEntity(self)?.PlayerObj?.PitchRadians * -ZScriptMath.RadToDeg ?? 0.0);
            });
        AddMultiReturnMethod(actorCls, "LineAttack",
            [ZScriptType.ForClass(actorCls), ZScriptType.Int],
            ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 2;
                res[0] = ZScriptValue.Null;
                res[1] = ZScriptValue.Zero;
                var rt = GetRuntime(vm);
                if (rt == null || GetEntity(self) is not Entity e || args.Length < 6) return;
                double angRad = args[0].AsDouble() * ZScriptMath.DegToRad;
                double dist = Math.Max(0.0, args[1].AsDouble());
                double pitchRad = -args[2].AsDouble() * ZScriptMath.DegToRad;
                int damage = args[3].AsInt();
                string puffName = args[5].RefVal is ZScriptClass pc ? pc.Name : ReadStringOrName(vm, args[5]);
                int flags = args.Length > 6 ? args[6].AsInt() : 0;
                double ofsZ = args.Length > 8 ? args[8].AsDouble() : 0.0;
                Vec3D start = e.Position + new Vec3D(0, 0, (e.PlayerObj != null ? e.PlayerObj.ViewZ : e.Height * 0.5) + ofsZ);
                Vec3D dir = Vec3D.UnitSphere(angRad, pitchRad);
                var hit = ExecuteWorldTrace(e.World, e, start, dir, dist, 0);
                if (hit.HitType != 0)
                {
                    if (hit.HitActor != null && damage > 0 && (flags & 16) == 0)
                    {
                        e.World.DamageEntity(hit.HitActor, e, damage, DamageType.Normal, Thrust.HorizontalAndVertical);
                        res[1] = ZScriptValue.FromInt(damage);
                    }
                    if (!string.IsNullOrEmpty(puffName))
                    {
                        var puff = e.World.EntityManager.Create(puffName, hit.HitPos);
                        if (puff != null)
                            res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(puff));
                    }
                }
            });

        AddMethod(actorCls, "GetAmmoCapacity", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Zero;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                string ammoName = args[0].RefVal is ZScriptClass ac ? ac.Name : ReadStringOrName(vm, args[0]);
                var def = rt.World.EntityManager.DefinitionComposer.GetByName(ammoName);
                if (def == null) return;
                var e = GetEntity(self);
                int max = def.Properties.Inventory.MaxAmount;
                if (e is Player p && p.Inventory.HasItemOfClass("Backpack"))
                    max = Math.Max(max, def.Properties.Ammo.BackpackMaxAmount);
                res[0] = ZScriptValue.FromInt(max);
            });
        AddMethod(actorCls, "GetMaxHealth", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                int maxHp = e != null ? (e.Definition.Properties.Health > 0 ? e.Definition.Properties.Health : 100) : 100;
                res[0] = ZScriptValue.FromInt(maxHp);
            });
        AddMethod(actorCls, "GetCrouchFactor", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                double factor = e is Player p && p.Definition.Properties.Height > 0
                    ? Math.Clamp(p.Height / p.Definition.Properties.Height, 0.5, 1.0)
                    : 1.0;
                res[0] = ZScriptValue.FromFloat(factor);
            });
        AddMethod(actorCls, "GetCameraHeight", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                res[0] = ZScriptValue.FromFloat(e is Player p ? p.ViewZ : (e?.Height * 0.5 ?? 41.0));
            });
        AddMethod(actorCls, "GetDeathHeight", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                res[0] = ZScriptValue.FromFloat(e?.Definition.Properties.DeathHeight ?? 14.0);
            });
        AddMethod(actorCls, "GetGravity", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.Gravity ?? 1.0);
            });
        AddMethod(actorCls, "GetBobOffset", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(0.0); });
        AddMethod(actorCls, "GetZAt", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                var e = GetEntity(self);
                if (e == null) { res[0] = ZScriptValue.FromFloat(0.0); return; }
                double px = args.Length > 0 ? args[0].AsDouble() : 0.0;
                double py = args.Length > 1 ? args[1].AsDouble() : 0.0;
                double angDeg = args.Length > 2 ? args[2].AsDouble() : 0.0;
                int flags = args.Length > 3 ? args[3].AsInt() : 0;
                bool absPos = (flags & 1) != 0; // GZF_ABSOLUTEPOS
                bool ceiling = (flags & 2) != 0; // GZF_CEILING
                double wx, wy;
                if (absPos)
                {
                    wx = px;
                    wy = py;
                }
                else
                {
                    double angRad = e.AngleRadians + angDeg * ZScriptMath.DegToRad;
                    double c = Math.Cos(angRad), s = Math.Sin(angRad);
                    wx = e.Position.X + px * c - py * s;
                    wy = e.Position.Y + px * s + py * c;
                }
                var sec = e.World.ToSubsector(wx, wy).Sector;
                res[0] = ZScriptValue.FromFloat(ceiling ? sec.Ceiling.Z : sec.Floor.Z);
            },
            ("px", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("py", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
            ("flags", ZScriptType.Int, ZScriptValue.FromInt(0)),
            ("pick_pointer", ZScriptType.Int, ZScriptValue.FromInt(0)));
        AddMethod(actorCls, "GetDropItems", ZScriptType.ForClass(dropItemCls), ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.Null; });
        AddMethod(actorCls, "GetFloorTerrain", ZScriptType.ForClass(terrainDefCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var inst = terrainDefCls.CreateInstance(0);
                var e = GetEntity(self);
                if (e != null)
                {
                    var flatTex = e.World.ArchiveCollection.TextureManager.GetTexture(e.Sector.Floor.TextureHandle);
                    if (e.World.ArchiveCollection.Definitions.Terrain.TryGetTerrainForFlat(flatTex.Name, out var terrainDef))
                    {
                        SetStructField(inst, "TerrainName", ZScriptValue.FromInt(vm.Program.Names.Intern(terrainDef.Name)));
                        SetStructField(inst, "IsLiquid", ZScriptValue.FromBool(terrainDef.Liquid));
                        SetStructField(inst, "FootClip", ZScriptValue.FromFloat(terrainDef.FootClip));
                        SetStructField(inst, "Friction", ZScriptValue.FromFloat(terrainDef.Friction));
                    }
                }
                res[0] = ZScriptValue.FromRef(inst);
            });

        AddMethod(actorCls, "ApplyDamageFactor", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(args.Length > 1 ? args[1].AsInt() : 0); });
        AddMethod(actorCls, "GetModifiedDamage", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, args, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(args.Length > 1 ? args[1].AsInt() : 0); });
        AddMethod(actorCls, "GetRadiusDamage", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity src && args.Length >= 3 && GetEntity(args[0].RefVal as ZScriptObject) is Entity thing)
                {
                    int dmg = args[1].AsInt();
                    double dist = Math.Max(1.0, args[2].AsDouble());
                    double d = src.Position.Distance(thing.Position);
                    res[0] = ZScriptValue.FromInt(Math.Max(0, (int)Math.Round(dmg * (1.0 - Math.Min(1.0, d / dist)))));
                }
                else res[0] = ZScriptValue.Zero;
            });

        AddMethod(actorCls, "BounceActor", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "BouncePlane", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "BounceWall", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "PlayBounceSound", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(actorCls, "ReflectOffActor", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "CheckLOF", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromBool(GetEntity(self) is Entity e && e.Target() is Entity t && e.World.CheckLineOfSight(e, t));
            });
        AddMethod(actorCls, "CheckMove", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0 && args[0].RefVal is ZScriptVec2 xy)
                    res[0] = ZScriptValue.FromBool(e.World.PhysicsManager.TryMoveXY(e, xy.X, xy.Y).Success);
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "TryMove", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && args.Length > 0 && args[0].RefVal is ZScriptVec2 xy)
                    res[0] = ZScriptValue.FromBool(e.World.PhysicsManager.TryMoveXY(e, xy.X, xy.Y).Success);
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "CheckPortalTransition", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "DropInventory", ZScriptType.ForClass(invCls), ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, self, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                if (GetEntity(self) is Player p && args.Length > 0 && args[0].RefVal is ZScriptObject itemObj)
                {
                    int amt = args.Length > 1 && args[1].AsInt() > 0 ? args[1].AsInt() : 1;
                    p.Inventory.Remove(itemObj.Class.Name, amt);
                }
            });
        AddMethod(actorCls, "Effect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(actorCls, "FindFloorCeiling", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(actorCls, "HitFloor", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "IsZeroDamage", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool((GetEntity(self)?.Definition.Properties.Damage.Value ?? 0) == 0); });
        AddMethod(actorCls, "LookForPlayers", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, res, out rc) =>
            {
                rc = 1;
                if (GetEntity(self) is Entity e && e.World.Player is Player p && !p.IsDead() && e.World.CheckLineOfSight(e, p))
                {
                    e.SetTarget(p);
                    res[0] = ZScriptValue.FromBool(true);
                }
                else res[0] = ZScriptValue.FromBool(false);
            });
        AddMethod(actorCls, "SetCamera", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(actorCls, "SpawnPuff", ZScriptType.ForClass(actorCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.Null;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length < 2 || args[1].RefVal is not ZScriptVec3 pos) return;
                string puffName = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                if (!string.IsNullOrEmpty(puffName))
                {
                    var puff = rt.World.EntityManager.Create(puffName, pos.ToVec3D());
                    if (puff != null) res[0] = ZScriptValue.FromRef(rt.GetOrWrapEntity(puff));
                }
            });
        AddMethod(actorCls, "TraceBleed", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.Flags.NoBlood() || GetRuntime(vm)?.World is not WorldBase wb) return;
                int damage = args.Length > 0 ? args[0].AsInt() : 10;
                Entity? missile = args.Length > 1 ? GetEntity(args[1].RefVal as ZScriptObject) : null;
                double angle = missile != null
                    ? (missile.Velocity.XY.LengthSquared() > 0.01 ? Math.Atan2(missile.Velocity.Y, missile.Velocity.X) : missile.AngleRadians)
                    : e.AngleRadians + Math.PI;
                string decal = damage >= 25 ? "BloodSmear" : "BloodSplat";
                wb.Decals.SprayDecal(wb, e, decal, 172.0, Vec3D.Zero, angleRadians: angle, pitchRadians: 0.0);
            }, ("damage", ZScriptType.Int, ZScriptValue.FromInt(10)), ("missile", ZScriptType.ForClass(actorCls), ZScriptValue.Null));
        AddMethod(actorCls, "TraceBleedAngle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, self, args, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is not Entity e || e.Flags.NoBlood() || GetRuntime(vm)?.World is not WorldBase wb) return;
                int damage = args.Length > 0 ? args[0].AsInt() : 10;
                double angleRad = (args.Length > 1 ? args[1].AsDouble() : 0.0) * ZScriptMath.DegToRad;
                double pitchRad = -(args.Length > 2 ? args[2].AsDouble() : 0.0) * ZScriptMath.DegToRad;
                string decal = damage >= 25 ? "BloodSmear" : "BloodSplat";
                wb.Decals.SprayDecal(wb, e, decal, 172.0, Vec3D.Zero, angleRadians: angleRad, pitchRadians: pitchRad);
            }, ("damage", ZScriptType.Int, ZScriptValue.FromInt(10)), ("angle", ZScriptType.Double, ZScriptValue.FromFloat(0.0)),
               ("pitch", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));
        AddMethod(actorCls, "TriggerPainChance", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (GetEntity(self) is Entity e && !e.IsDead() && e.Definition.PainState.HasValue)
                    e.FrameState.SetFrameIndex(e, e.Definition.PainState.Value);
            });
        AddMethod(actorCls, "UpdateWaterLevel", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(actorCls, "UseInventory", ZScriptType.Bool, ZScriptScope.Play, ZScriptModifiers.Virtual,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
    }

    private static Entity? FindAimTarget(Entity shooter, double range)
    {
        Vec3D start = shooter.Position + new Vec3D(0, 0, shooter is Player p ? p.ViewZ : shooter.Height * 0.5);
        double pitch = shooter is Player pl ? pl.PitchRadians : 0.0;
        Vec3D dir = Vec3D.UnitSphere(shooter.AngleRadians, pitch);
        var hit = ExecuteWorldTrace(shooter.World, shooter, start, dir, range, 0);
        return hit.HitActor;
    }

    private static void RegisterExtendedPlayerLevelUiBindings2(
        ZScriptClass actorCls, ZScriptClass ammoCls,
        ZScriptClass playerPawnCls, ZScriptClass playerInfoCls, ZScriptClass weaponSlotsCls,
        ZScriptClass levelCls, ZScriptClass sectorCls, ZScriptClass secPlaneCls, ZScriptClass f3dFloorCls,
        ZScriptClass texIdCls, ZScriptClass texManCls, ZScriptClass fontCls, ZScriptClass screenCls,
        ZScriptClass consoleCls, ZScriptClass bindingsCls, ZScriptClass statusBarCls, ZScriptClass visualThinkerCls)
    {
        // PlayerPawn fields & methods
        AddField(playerPawnCls, "FullHeight", ZScriptType.Double, ZScriptScope.Data,
            (_, self) => ZScriptValue.FromFloat(GetEntity(self)?.Definition.Properties.Height ?? 56.0), readOnly: true);
        AddField(playerPawnCls, "ViewBob", ZScriptType.Double, ZScriptScope.Data,
            (_, _) => ZScriptValue.FromFloat(1.0), (_, _, _) => { });
        AddMethod(playerPawnCls, "CheckFakeFloorTriggers", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None, NoOpNative);
        AddMethod(playerPawnCls, "CheckMoveUpDown", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);
        AddMethod(playerPawnCls, "PlayIdle", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.Virtual, NoOpNative);

        // PlayerInfo fields & methods
        AddField(playerInfoCls, "weapons", ZScriptType.ForClass(weaponSlotsCls), ZScriptScope.Data,
            (_, self) => ZScriptValue.FromRef(weaponSlotsCls.CreateInstance(0, self?.NativeHost)), readOnly: true);
        AddField(playerInfoCls, "vel", ZScriptType.Vector2, ZScriptScope.Play,
            (_, self) => ZScriptValue.FromRef(self?.NativeHost is Player p ? new ZScriptVec2(p.Velocity.X, p.Velocity.Y) : new ZScriptVec2()),
            (_, self, v) => { if (self?.NativeHost is Player p && v.RefVal is ZScriptVec2 v2) { p.Velocity.X = v2.X; p.Velocity.Y = v2.Y; } });
        AddMethod(playerInfoCls, "GetDisplayColor", ZScriptType.Color, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(unchecked((int)0xFF40C040)); });
        AddMethod(playerInfoCls, "GetMoveBob", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(GetRuntime(vm)?.GetCVar("movebob")?.FloatValue ?? 0.25); });
        AddMethod(playerInfoCls, "GetStillBob", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(GetRuntime(vm)?.GetCVar("stillbob")?.FloatValue ?? 0.0); });
        AddMethod(playerInfoCls, "GetWBobSpeed", ZScriptType.Double, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromFloat(GetRuntime(vm)?.GetCVar("wbobspeed")?.FloatValue ?? 1.0); });
        AddMethod(playerInfoCls, "GetSkin", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.Zero; });
        AddMethod(playerInfoCls, "GetTeam", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.Zero; });
        AddMethod(playerInfoCls, "GetUserName", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromString("Player"); });
        AddMethod(playerInfoCls, "IsTotallyFrozen", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(self?.NativeHost is Player p && (p.IsFrozen() || (p.ScriptCheatsMask & 2048) != 0)); });
        AddMethod(playerInfoCls, "Resurrect", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) => { rc = 0; if (self?.NativeHost is Player p && p.IsDead()) p.Health = Math.Max(100, p.Definition.Properties.Health); });
        AddField(playerInfoCls, "FOV", ZScriptType.Double, ZScriptScope.Data,
            (vm, self) =>
            {
                if (self?.NativeHost is Player p && p.ScriptFov > 0)
                    return ZScriptValue.FromFloat(p.ScriptFov);
                return ZScriptValue.FromFloat(GetRuntime(vm)?.World.Config.Render.FieldOfView.Value ?? 90.0);
            },
            (_, self, val) =>
            {
                if (self?.NativeHost is Player p)
                {
                    double fov = val.AsDouble();
                    p.ScriptFov = fov > 0 ? Math.Clamp(fov, 5.0, 170.0) : 0.0;
                }
            });
        AddField(playerInfoCls, "DesiredFOV", ZScriptType.Double, ZScriptScope.Data,
            (vm, _) => ZScriptValue.FromFloat(GetRuntime(vm)?.World.Config.Render.FieldOfView.Value ?? 90.0),
            (_, self, val) =>
            {
                if (self?.NativeHost is Player p)
                {
                    double fov = val.AsDouble();
                    p.ScriptFov = fov > 0 ? Math.Clamp(fov, 5.0, 170.0) : 0.0;
                }
            });
        AddMethod(playerInfoCls, "SetFOV", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is not Player p) return;
                double fov = args.Length > 0 ? args[0].AsDouble() : 0.0;
                p.ScriptFov = fov > 0 ? Math.Clamp(fov, 5.0, 170.0) : 0.0;
            }, ("fov", ZScriptType.Double, ZScriptValue.FromFloat(0.0)));
        AddMethod(playerInfoCls, "Uncrouch", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (_, self, _, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is not Player p) return;
                double standVh = p.Definition.Properties.Player.ViewHeight > 0 ? p.Definition.Properties.Player.ViewHeight : 41.0;
                p.ViewHeight = standVh;
                p.DeltaViewHeight = 0;
            });

        // LevelLocals methods
        AddMethod(levelCls, "IsFrozen", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(GetRuntime(vm)?.GlobalFreeze ?? false); });
        AddMethod(levelCls, "SetFrozen", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                if (GetRuntime(vm) is { } rt && args.Length > 0)
                    rt.GlobalFreeze = args[0].AsBool();
            });
        AddMethod(levelCls, "ExitLevel", ZScriptType.Void, ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, _, _, out rc) =>
            {
                rc = 0;
                GetRuntime(vm)?.World.ExitLevel(ExitLevelArgs.NextMap());
            });
        AddMethod(levelCls, "IsJumpingAllowed", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                res[0] = ZScriptValue.FromBool(rt == null || !rt.World.MapInfo.HasOption(Resources.Definitions.MapInfo.MapOptions.NoJump));
            });
        AddMethod(levelCls, "PointOnLineSide", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                rc = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec2 pt && args[1].RefVal is ZScriptObject lo && lo.NativeHost is Line line)
                    res[0] = ZScriptValue.FromInt(line.Segment.OnRight(new Vec2D(pt.X, pt.Y)) ? 1 : 0);
                else res[0] = ZScriptValue.Zero;
            });
        AddMethod(levelCls, "SpawnVisualThinker", ZScriptType.ForClass(visualThinkerCls), ZScriptScope.Play, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                ZScriptClass? targetCls = null;
                if (args.Length > 0)
                {
                    if (args[0].RefVal is ZScriptClass c)
                        targetCls = c;
                    else
                    {
                        string clsName = ReadStringOrName(vm, args[0]);
                        if (!string.IsNullOrEmpty(clsName))
                            targetCls = vm.Program.FindClass(clsName);
                    }
                }
                targetCls ??= visualThinkerCls;

                var host = new ZScriptVisualThinkerHost();
                int objId = rt?.Thinkers.AllocateObjectId() ?? 0;
                var instance = targetCls.CreateInstance(objId, host);
                if (rt != null && instance is ZScriptThinker thinker)
                {
                    thinker.PostBeginPlayCalled = true;
                    if (targetCls.HasCustomPostBeginPlay)
                    {
                        var pbp = targetCls.FindMethod("PostBeginPlay");
                        if (pbp != null)
                            vm.InvokeMethod(pbp, thinker, ReadOnlySpan<ZScriptValue>.Empty);
                    }
                    if (!thinker.IsDestroyed)
                    {
                        rt.Thinkers.Register(thinker);
                        rt.VisualThinkers.Add(thinker);
                    }
                }
                res[0] = ZScriptValue.FromRef(instance);
            }, ("type", ZScriptType.ForClassRef(visualThinkerCls), null));
        AddMethod(levelCls, "TimeFormatted", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                int tics = GetRuntime(vm)?.World.LevelTime ?? 0;
                int totalSec = tics / 35;
                int h = totalSec / 3600;
                int m = (totalSec % 3600) / 60;
                int s = totalSec % 60;
                res[0] = ZScriptValue.FromString(h > 0 ? $"{h:D2}:{m:D2}:{s:D2}" : $"{m:D2}:{s:D2}");
            });

        // Sector & SecPlane methods
        AddMethod(sectorCls, "Get3DFloorCount", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(self?.NativeHost is Sector sec ? sec.Sectors3D.Length : 0); });
        AddMethod(sectorCls, "Get3DFloor", ZScriptType.ForClass(f3dFloorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                int idx = args.Length > 0 ? args[0].AsInt() : -1;
                if (rt != null && self?.NativeHost is Sector sec && (uint)idx < (uint)sec.Sectors3D.Length)
                    res[0] = ZScriptValue.FromRef(rt.WrapSector3D(sec.Sectors3D[idx]));
                else
                    res[0] = ZScriptValue.Null;
            });
        AddMethod(secPlaneCls, "IsSlope", ZScriptType.Bool, ZScriptScope.Data, ZScriptModifiers.None,
            (_, self, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(self?.NativeHost is SectorPlane sp && (Math.Abs(sp.Plane.A) > 1e-6 || Math.Abs(sp.Plane.B) > 1e-6)); });

        AddMethod(sectorCls, "GetHeightSec", ZScriptType.ForClass(sectorCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Sector sec && sec.TransferHeights != null)
                    res[0] = ZScriptValue.FromRef(rt.WrapSector(sec.TransferHeights.ControlSector));
                else
                    res[0] = ZScriptValue.Null;
            });
        AddMethod(sectorCls, "GetTexture", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt != null && self?.NativeHost is Sector sec)
                {
                    int pos = args.Length > 0 ? args[0].AsInt() : 0;
                    int handle = pos == 1 ? sec.Ceiling.TextureHandle : sec.Floor.TextureHandle;
                    res[0] = ZScriptValue.FromRef(rt.CreateTextureId(handle));
                }
                else res[0] = ZScriptValue.Null;
            });

        // BaseStatusBar methods (PB_Hud_ZS + Gearbox)
        AddMethod(statusBarCls, "CheckInventory", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                var p = rt?.World.Player;
                if (p == null || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string itemName = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                int minAmt = args.Length > 1 ? args[1].AsInt() : 1;
                res[0] = ZScriptValue.FromBool(ZScriptWorldRuntime.CountScriptInventory(p, itemName) >= minAmt);
            });
        AddMethod(statusBarCls, "CheckWeaponSelected", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var p = GetRuntime(vm)?.World.Player;
                if (p?.Weapon == null || args.Length == 0) { res[0] = ZScriptValue.FromBool(false); return; }
                string wName = args[0].RefVal is ZScriptClass c ? c.Name : ReadStringOrName(vm, args[0]);
                res[0] = ZScriptValue.FromBool(p.Weapon.Definition.IsType(wName));
            });
        AddMethod(statusBarCls, "SetClipRect", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, args, _, out rc) =>
            {
                rc = 0;
                var rt = GetRuntime(vm);
                if (rt == null || vm.UiContext is not IZScriptScreenDrawer drawer || args.Length < 4) return;
                double x = args[0].AsDouble(), y = args[1].AsDouble(), w = args[2].AsDouble(), h = args[3].AsDouble();
                int flags = args.Length > 4 ? args[4].AsInt() : 0;
                double vw = Math.Max(1.0, rt.StatusBarVirtualWidthF > 0 ? rt.StatusBarVirtualWidthF : rt.StatusBarVirtualWidth);
                double vh = Math.Max(1.0, rt.StatusBarVirtualHeightF > 0 ? rt.StatusBarVirtualHeightF : rt.StatusBarVirtualHeight);
                bool manual = (flags & 0x00080000) != 0;
                if (!manual && rt.StatusBarFullscreenOffsets)
                {
                    if (x < 0) x += vw;
                    if (y < 0) y += vh;
                }
                else
                {
                    int hAlign = flags & 0x0C00;
                    int vAlign = flags & 0x0300;
                    if (hAlign == 0x0400) x += vw * 0.5;
                    else if (hAlign == 0x0800) x += vw;
                    if (vAlign == 0x0100) y += vh * 0.5;
                    else if (vAlign == 0x0200) y += vh;
                }
                double sx = drawer.Width / vw;
                double sy = drawer.Height / vh;
                double scaleX = rt.StatusBarKeepRatio ? Math.Min(sx, sy) : sx;
                double scaleY = rt.StatusBarKeepRatio ? Math.Min(sx, sy) : sy;
                double ofsX = rt.StatusBarKeepRatio ? (drawer.Width - vw * scaleX) * 0.5 : 0.0;
                double ofsY = rt.StatusBarKeepRatio ? (drawer.Height - vh * scaleY) * 0.5 : 0.0;
                drawer.SetClipRect(
                    (int)Math.Round(ofsX + x * scaleX),
                    (int)Math.Round(ofsY + y * scaleY),
                    Math.Max(0, (int)Math.Round(w * scaleX)),
                    Math.Max(0, (int)Math.Round(h * scaleY)));
            }, ("x", ZScriptType.Double, ZScriptValue.Zero), ("y", ZScriptType.Double, ZScriptValue.Zero),
               ("w", ZScriptType.Double, ZScriptValue.Zero), ("h", ZScriptType.Double, ZScriptValue.Zero),
               ("flags", ZScriptType.Int, ZScriptValue.Zero));
        AddMethod(statusBarCls, "ClearClipRect", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, _, out rc) =>
            {
                rc = 0;
                if (vm.UiContext is IZScriptScreenDrawer drawer)
                    drawer.ClearClipRect();
            });
        AddMethod(statusBarCls, "DrawInventoryBar", ZScriptType.Void, ZScriptScope.Ui, ZScriptModifiers.None, NoOpNative);
        AddMethod(statusBarCls, "IsInventoryBarVisible", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromBool(false); });
        AddMethod(statusBarCls, "IsInvulnerable", ZScriptType.Bool, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var p = GetRuntime(vm)?.World.Player;
                res[0] = ZScriptValue.FromBool(p != null && (p.IsInvulnerable || p.Flags.Invulnerable()));
            });
        AddMethod(statusBarCls, "GetAirTime", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (_, _, _, res, out rc) => { rc = 1; res[0] = ZScriptValue.FromInt(700); });
        AddMethod(statusBarCls, "GetArmorSavePercent", ZScriptType.Int, ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 1;
                var p = GetRuntime(vm)?.World.Player;
                int pct = p != null && p.Armor > 0 && p.ArmorDefinition != null
                    ? (int)Math.Round(p.ArmorDefinition.Properties.Armor.SavePercent)
                    : 0;
                res[0] = ZScriptValue.FromInt(pct);
            });
        AddMultiReturnMethod(statusBarCls, "GetCurrentAmmo",
            [ZScriptType.ForClass(ammoCls), ZScriptType.ForClass(ammoCls)],
            ZScriptScope.Ui, ZScriptModifiers.None,
            (vm, _, _, res, out rc) =>
            {
                rc = 2;
                var rt = GetRuntime(vm);
                var p = rt?.World.Player;
                var w = p?.Weapon;
                if (rt == null || p == null || w == null)
                {
                    res[0] = ZScriptValue.Null;
                    res[1] = ZScriptValue.Null;
                    return;
                }
                string? ammo1 = !string.IsNullOrEmpty(w.Definition.Properties.Weapons.AmmoType1)
                    ? w.Definition.Properties.Weapons.AmmoType1
                    : w.Definition.Properties.Weapons.AmmoType;
                string? ammo2 = w.Definition.Properties.Weapons.AmmoType2;
                res[0] = ZScriptValue.FromRef(!string.IsNullOrEmpty(ammo1) ? rt.WrapPlayerAmmo(p, ammo1) : null);
                res[1] = ZScriptValue.FromRef(!string.IsNullOrEmpty(ammo2) ? rt.WrapPlayerAmmo(p, ammo2) : null);
            });
        AddMethod(statusBarCls, "GetInventoryIcon", ZScriptType.ForClass(texIdCls), ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) { res[0] = ZScriptValue.Null; return; }
                var e = GetEntity(args[0].RefVal as ZScriptObject);
                string icon = e?.Definition.Properties.Inventory.Icon ?? string.Empty;
                int texIdx = !string.IsNullOrEmpty(icon) &&
                    (rt.World.ArchiveCollection.TextureManager.TryGet(icon, ResourceNamespace.Sprites, out var tex) ||
                     rt.World.ArchiveCollection.TextureManager.TryGet(icon, ResourceNamespace.Graphics, out tex) ||
                     rt.World.ArchiveCollection.TextureManager.TryGet(icon, ResourceNamespace.Global, out tex))
                    ? tex.Index
                    : 0;
                res[0] = ZScriptValue.FromRef(rt.CreateTextureId(texIdx));
            });

        // Font, Screen, TexMan, Bindings, Console methods
        AddMethod(fontCls, "FindFontColor", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                string colorName = args.Length > 0 ? ReadStringOrName(vm, args[0]) : string.Empty;
                int idx = MapStandardFontColorName(colorName);
                if (idx < 0)
                {
                    var rt = GetRuntime(vm);
                    idx = rt != null ? rt.ResolveCustomFontColorIndex(colorName) : -1;
                }
                res[0] = ZScriptValue.FromInt(idx >= 0 ? idx : 11);
            }, ("name", ZScriptType.Null, null));
        AddMethod(fontCls, "GetGlyphHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.None,
            (vm, self, _, res, out rc) =>
            {
                rc = 1;
                string fontName = self?.NativeHost as string ?? Constants.Fonts.Small;
                int h = vm.UiContext is IZScriptScreenDrawer d ? d.GetFontHeight(fontName) : 8;
                res[0] = ZScriptValue.FromInt(h);
            });

        AddMultiReturnMethod(screenCls, "GetViewWindow",
            [ZScriptType.Int, ZScriptType.Int, ZScriptType.Int, ZScriptType.Int],
            ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, _, res, out rc) =>
            {
                rc = 4;
                var drawer = vm.UiContext as IZScriptScreenDrawer;
                res[0] = ZScriptValue.Zero;
                res[1] = ZScriptValue.Zero;
                res[2] = ZScriptValue.FromInt(drawer?.Width ?? 1280);
                res[3] = ZScriptValue.FromInt(drawer?.Height ?? 720);
            });
        AddMultiReturnMethod(screenCls, "VirtualToRealCoords",
            [ZScriptType.Vector2, ZScriptType.Vector2],
            ZScriptScope.Ui, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 2;
                var drawer = vm.UiContext as IZScriptScreenDrawer;
                double sw = drawer?.Width ?? 1280.0;
                double sh = drawer?.Height ?? 720.0;
                var pos = args.Length > 0 && args[0].RefVal is ZScriptVec2 p ? p : new ZScriptVec2(0, 0);
                var sz = args.Length > 1 && args[1].RefVal is ZScriptVec2 s ? s : new ZScriptVec2(640, 400);
                var vsz = args.Length > 2 && args[2].RefVal is ZScriptVec2 v ? v : new ZScriptVec2(640, 400);
                double sx = vsz.X > 0 ? sw / vsz.X : 1.0;
                double sy = vsz.Y > 0 ? sh / vsz.Y : 1.0;
                // Preserve 4:3 pillarboxed aspect ratio when virtual resolution is classic 4:3/16:10 on widescreen
                double targetW = sw;
                double targetH = sh;
                double offX = 0.0;
                double offY = 0.0;
                if (vsz.X > 0 && vsz.Y > 0)
                {
                    double virtualAspect = (vsz.X == 640 && vsz.Y == 400) || (vsz.X == 320 && vsz.Y == 200)
                        ? 4.0 / 3.0
                        : vsz.X / vsz.Y;
                    double screenAspect = sw / Math.Max(1.0, sh);
                    if (screenAspect > virtualAspect + 0.01)
                    {
                        targetW = sh * virtualAspect;
                        offX = (sw - targetW) * 0.5;
                    }
                    else if (screenAspect < virtualAspect - 0.01)
                    {
                        targetH = sw / virtualAspect;
                        offY = (sh - targetH) * 0.5;
                    }
                    sx = targetW / vsz.X;
                    sy = targetH / vsz.Y;
                }
                res[0] = ZScriptValue.FromRef(new ZScriptVec2(offX + pos.X * sx, offY + pos.Y * sy));
                res[1] = ZScriptValue.FromRef(new ZScriptVec2(sz.X * sx, sz.Y * sy));
            });

        AddMethod(texManCls, "CheckRealHeight", ZScriptType.Int, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                var rt = GetRuntime(vm);
                if (rt != null && args.Length > 0 && args[0].RefVal is ZScriptObject to && to.NativeHost is int texIdx && texIdx > 0)
                {
                    var tex = rt.World.ArchiveCollection.TextureManager.GetTexture(texIdx);
                    res[0] = ZScriptValue.FromInt(tex.Image?.Height ?? 16);
                }
                else res[0] = ZScriptValue.FromInt(16);
            });

        AddMethod(bindingsCls, "GetBinding", ZScriptType.String, ZScriptScope.Data, ZScriptModifiers.Static,
            (vm, _, args, res, out rc) =>
            {
                rc = 1;
                res[0] = ZScriptValue.FromString(string.Empty);
                var rt = GetRuntime(vm);
                if (rt == null || args.Length == 0) return;
                var targetKey = (Helion.Window.Input.Key)args[0].AsInt();
                if (targetKey == Helion.Window.Input.Key.Unknown) return;
                var mappings = rt.World.Config.Keys.GetEffectiveKeyMapping();
                for (int i = 0; i < mappings.Count; i++)
                {
                    if (mappings[i].Key == targetKey)
                    {
                        res[0] = ZScriptValue.FromString(MapHelionCommandToZDoom(mappings[i].Command));
                        return;
                    }
                }
            }, ("key", ZScriptType.Int, ZScriptValue.Zero));

        AddMethod(consoleCls, "MidPrint", ZScriptType.Void, ZScriptScope.Data, ZScriptModifiers.Static, NoOpNative);
    }

    private static int MapStandardFontColorName(string name) => name.ToLowerInvariant() switch
    {
        "brick" => 0,
        "tan" => 1,
        "gray" or "grey" => 2,
        "green" => 3,
        "brown" => 4,
        "gold" => 5,
        "red" => 6,
        "blue" => 7,
        "orange" => 8,
        "white" => 9,
        "yellow" => 10,
        "untranslated" => 11,
        "black" => 12,
        "lightblue" => 13,
        "cream" => 14,
        "olive" => 15,
        "darkgreen" => 16,
        "darkred" => 17,
        "darkbrown" => 18,
        "purple" => 20,
        "darkgray" or "darkgrey" => 21,
        "cyan" => 22,
        _ => -1
    };
}
