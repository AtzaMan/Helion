using System;
using System.Collections.Generic;
using Helion.ZScript.Compiler.Ast;
using Helion.ZScript.Runtime;

namespace Helion.ZScript.Compiler;

/// <summary>
/// Multi-pass ZScript compiler:
/// Pass 1: Collect enums, constants, mixins, structs, classes; merge extend blocks & mixins.
/// Pass 2: Resolve inheritance hierarchy, field layouts, flagdefs, vtables, and replacements.
/// Pass 3: Scope-check and compile all method bodies and anonymous state blocks to VM bytecode.
/// </summary>
public sealed class ZScriptCompiler
{
    private readonly ZScriptCompiledProgram m_program = new();
    private readonly Dictionary<string, ZScriptMixinDecl> m_mixins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ZScriptDecl>> m_classMembers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ZScriptClassDecl> m_classDecls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ZScriptStructDecl> m_structDecls = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ZScriptCompilationUnit> m_units = [];

    public ZScriptCompiledProgram Program => m_program;

    public ZScriptCompiler(Action<ZScriptCompiledProgram>? registerBuiltins = null)
    {
        RegisterCoreClasses();
        registerBuiltins?.Invoke(m_program);
    }

    public void AddSource(string source, string fileName = "zscript.zs", Func<string, string?>? includeResolver = null)
    {
        var parser = new ZScriptParser(source, fileName, includeResolver, m_program.Diagnostics);
        var unit = parser.ParseCompilationUnit();
        m_units.Add(unit);
    }

    public void AddCompilationUnit(ZScriptCompilationUnit unit) => m_units.Add(unit);

    public ZScriptCompiledProgram Compile()
    {
        // Pass 1: Collect top-level symbols
        foreach (var unit in m_units)
            CollectTopLevelDeclarations(unit);

        // Pass 1.5: Expand mixin inclusions inside class/struct member lists
        ExpandMixins();

        // Pass 2: Resolve inheritance and topological ordering
        ResolveInheritanceAndOrder();

        // Pass 2.5: Populate enums, constants, fields, flagdefs, and vtables in base-first order
        foreach (var cls in m_program.OrderedClasses)
            BuildClassMembers(cls);

        // Pass 2.6: Resolve replacements and hot-path flags
        FinalizeClassMetadata();

        // Pass 3: Compile method bodies and state anonymous actions to VM bytecode
        foreach (var cls in m_program.OrderedClasses)
            CompileClassBodies(cls);

        return m_program;
    }

    private void RegisterCoreClasses()
    {
        // Core root class Object (Virtual scope by default so unqualified helper classes work in UI/Play;
        // Thinker/Actor/EventHandler enforce Play, BaseStatusBar/Menu/StatusScreen enforce Ui)
        var objCls = GetOrCreateClass("Object", isStruct: false);
        objCls.Modifiers |= ZScriptModifiers.Native;
        objCls.Scope = ZScriptScope.Virtual;

        // Core Thinker : Object
        var thinkerCls = GetOrCreateClass("Thinker", isStruct: false);
        thinkerCls.ParentName = "Object";
        thinkerCls.Modifiers |= ZScriptModifiers.Native | ZScriptModifiers.Play;
        thinkerCls.Scope = ZScriptScope.Play;

        // Core MapIterator<K,V> struct
        var mapIterCls = GetOrCreateClass("MapIterator", isStruct: true);
        mapIterCls.Modifiers |= ZScriptModifiers.Native;
        mapIterCls.Scope = ZScriptScope.Data;
        AddCoreNativeMethod(mapIterCls, "Init", ZScriptType.Void, ZScriptModifiers.Native,
            (_, self, args, _, out rc) =>
            {
                rc = 0;
                if (self?.NativeHost is ZScriptMapIterator it && args.Length > 0 && args[0].RefVal is ZScriptMap m)
                    it.Init(m);
            }, ("map", ZScriptType.Null));
        AddCoreNativeMethod(mapIterCls, "Next", ZScriptType.Bool, ZScriptModifiers.Native,
            (_, self, _, res, out rc) =>
            {
                res[0] = ZScriptValue.FromBool(self?.NativeHost is ZScriptMapIterator it && it.Next());
                rc = 1;
            });
        AddCoreNativeMethod(mapIterCls, "GetKey", ZScriptType.Null, ZScriptModifiers.Native,
            (_, self, _, res, out rc) =>
            {
                res[0] = self?.NativeHost is ZScriptMapIterator it ? it.GetKey() : ZScriptValue.Null;
                rc = 1;
            });
        AddCoreNativeMethod(mapIterCls, "GetValue", ZScriptType.Null, ZScriptModifiers.Native,
            (_, self, _, res, out rc) =>
            {
                res[0] = self?.NativeHost is ZScriptMapIterator it ? it.GetValue() : ZScriptValue.Null;
                rc = 1;
            });

        // Core Quat struct static helpers
        var quatCls = GetOrCreateClass("Quat", isStruct: true);
        quatCls.Modifiers |= ZScriptModifiers.Native;
        quatCls.Scope = ZScriptScope.Data;
        AddCoreNativeMethod(quatCls, "FromAngles", ZScriptType.Quat, ZScriptModifiers.Native | ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                double yaw = args.Length > 0 ? args[0].AsDouble() : 0;
                double pitch = args.Length > 1 ? args[1].AsDouble() : 0;
                double roll = args.Length > 2 ? args[2].AsDouble() : 0;
                res[0] = ZScriptValue.FromRef(ZScriptQuat.FromAngles(yaw, pitch, roll));
                rc = 1;
            }, ("yaw", ZScriptType.Double), ("pitch", ZScriptType.Double), ("roll", ZScriptType.Double));
        AddCoreNativeMethod(quatCls, "AxisAngle", ZScriptType.Quat, ZScriptModifiers.Native | ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                var axis = args.Length > 0 && args[0].RefVal is ZScriptVec3 v ? v : new ZScriptVec3(0, 0, 1);
                double ang = args.Length > 1 ? args[1].AsDouble() : 0;
                res[0] = ZScriptValue.FromRef(ZScriptQuat.AxisAngle(axis, ang));
                rc = 1;
            }, ("axis", ZScriptType.Vector3), ("angle", ZScriptType.Double));
        AddCoreNativeMethod(quatCls, "Slerp", ZScriptType.Quat, ZScriptModifiers.Native | ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                var a = args.Length > 0 && args[0].RefVal is ZScriptQuat qa ? qa : new ZScriptQuat();
                var b = args.Length > 1 && args[1].RefVal is ZScriptQuat qb ? qb : new ZScriptQuat();
                double t = args.Length > 2 ? args[2].AsDouble() : 0;
                res[0] = ZScriptValue.FromRef(ZScriptQuat.Slerp(a, b, t));
                rc = 1;
            }, ("a", ZScriptType.Quat), ("b", ZScriptType.Quat), ("t", ZScriptType.Double));
        AddCoreNativeMethod(quatCls, "NLerp", ZScriptType.Quat, ZScriptModifiers.Native | ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                var a = args.Length > 0 && args[0].RefVal is ZScriptQuat qa ? qa : new ZScriptQuat();
                var b = args.Length > 1 && args[1].RefVal is ZScriptQuat qb ? qb : new ZScriptQuat();
                double t = args.Length > 2 ? args[2].AsDouble() : 0;
                res[0] = ZScriptValue.FromRef(ZScriptQuat.NLerp(a, b, t));
                rc = 1;
            }, ("a", ZScriptType.Quat), ("b", ZScriptType.Quat), ("t", ZScriptType.Double));
        AddCoreNativeMethod(quatCls, "DotProduct", ZScriptType.Double, ZScriptModifiers.Native | ZScriptModifiers.Static,
            (_, _, args, res, out rc) =>
            {
                var a = args.Length > 0 && args[0].RefVal is ZScriptQuat qa ? qa : new ZScriptQuat();
                var b = args.Length > 1 && args[1].RefVal is ZScriptQuat qb ? qb : new ZScriptQuat();
                res[0] = ZScriptValue.FromFloat(ZScriptQuat.DotProduct(a, b));
                rc = 1;
            }, ("a", ZScriptType.Quat), ("b", ZScriptType.Quat));
    }

    private static void AddCoreNativeMethod(
        ZScriptClass cls, string name, ZScriptType retType, ZScriptModifiers mods,
        ZScriptNativeMethod impl, params (string Name, ZScriptType Type)[] parameters)
    {
        if (cls.MethodsByName.ContainsKey(name))
            return;
        var m = new ZScriptMethodInfo(name, cls, [retType], mods, ZScriptScope.Data) { NativeImpl = impl };
        foreach (var (pName, pType) in parameters)
            m.Parameters.Add(new ZScriptParamInfo(pName, pType, ZScriptModifiers.None, null));
        cls.MethodsByName[name] = m;
    }

    private ZScriptClass GetOrCreateClass(string name, bool isStruct)
    {
        if (!m_program.Classes.TryGetValue(name, out var cls))
        {
            cls = new ZScriptClass(name, isStruct);
            m_program.Classes[name] = cls;
        }
        if (!m_classMembers.ContainsKey(name))
            m_classMembers[name] = [];
        return cls;
    }

    private void CollectTopLevelDeclarations(ZScriptCompilationUnit unit)
    {
        foreach (var decl in unit.Declarations)
        {
            switch (decl)
            {
                case ZScriptMixinDecl mixin:
                    m_mixins[mixin.Name] = mixin;
                    break;
                case ZScriptEnumDecl enumDecl:
                    EvaluateEnum(enumDecl, m_program.GlobalConstants);
                    break;
                case ZScriptConstDecl constDecl:
                    m_program.GlobalConstants[constDecl.Name] = EvaluateConstDecl(constDecl, null);
                    break;
                case ZScriptClassDecl classDecl:
                {
                    var cls = GetOrCreateClass(classDecl.Name, isStruct: false);
                    if (!classDecl.Modifiers.HasFlag(ZScriptModifiers.Extension))
                    {
                        m_classDecls[classDecl.Name] = classDecl;
                        cls.ParentName = classDecl.ParentName ?? (classDecl.Name.Equals("Object", StringComparison.OrdinalIgnoreCase) ? null : "Object");
                        cls.ReplacesName = classDecl.ReplacesName;
                        cls.Modifiers |= classDecl.Modifiers;
                        cls.Scope = ZScriptScopeBarrier.FromModifiers(classDecl.Modifiers, cls.Scope);
                    }
                    m_classMembers[classDecl.Name].AddRange(classDecl.Members);
                    break;
                }
                case ZScriptStructDecl structDecl:
                {
                    var cls = GetOrCreateClass(structDecl.Name, isStruct: true);
                    if (!structDecl.Modifiers.HasFlag(ZScriptModifiers.Extension))
                    {
                        m_structDecls[structDecl.Name] = structDecl;
                        cls.ParentName = structDecl.ParentName;
                        cls.Modifiers |= structDecl.Modifiers;
                        cls.Scope = ZScriptScopeBarrier.FromModifiers(structDecl.Modifiers, cls.Scope);
                    }
                    m_classMembers[structDecl.Name].AddRange(structDecl.Members);
                    break;
                }
            }
        }
    }

    private void ExpandMixins()
    {
        foreach (var kv in m_classMembers)
        {
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ExpandMemberList(kv.Key, kv.Value, active);
        }
    }

    private void ExpandMemberList(string ownerName, List<ZScriptDecl> members, HashSet<string> activeMixins)
    {
        for (int i = 0; i < members.Count; i++)
        {
            if (members[i] is ZScriptMixinIncludeDecl inc)
            {
                if (!m_mixins.TryGetValue(inc.MixinName, out var mixin))
                {
                    m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Error,
                        $"Unknown mixin '{inc.MixinName}' in '{ownerName}'", inc.Location));
                    continue;
                }

                if (!activeMixins.Add(inc.MixinName))
                {
                    m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Error,
                        $"Cyclic mixin inclusion involving '{inc.MixinName}' in '{ownerName}'", inc.Location));
                    members.RemoveAt(i);
                    i--;
                    continue;
                }

                var expanded = new List<ZScriptDecl>(mixin.Members);
                ExpandMemberList(inc.MixinName, expanded, activeMixins);
                activeMixins.Remove(inc.MixinName);

                members.RemoveAt(i);
                members.InsertRange(i, expanded);
                i += expanded.Count - 1;
            }
            else if (members[i] is ZScriptStructDecl nestedStruct)
            {
                ExpandMemberList($"{ownerName}.{nestedStruct.Name}", nestedStruct.Members, activeMixins);
            }
        }
    }

    private void ResolveInheritanceAndOrder()
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(ZScriptClass cls)
        {
            if (visited.Contains(cls.Name))
                return;

            if (!visiting.Add(cls.Name))
            {
                m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Error,
                    $"Cyclic inheritance detected involving class '{cls.Name}'", ZScriptSourceLocation.Unknown));
                return;
            }

            if (!string.IsNullOrEmpty(cls.ParentName) && !cls.ParentName.Equals(cls.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (m_program.Classes.TryGetValue(cls.ParentName, out var parent))
                {
                    Visit(parent);
                    cls.Parent = parent;
                    if (cls.Scope == ZScriptScope.Data && parent.Scope != ZScriptScope.Data && !cls.Modifiers.HasFlag(ZScriptModifiers.ClearScope))
                        cls.Scope = parent.Scope;
                }
                else
                {
                    // Auto-create an Actor stub if inheriting from a known Doom DECORATE actor not yet declared in ZScript
                    var stub = GetOrCreateClass(cls.ParentName, isStruct: false);
                    stub.ParentName = m_program.Classes.ContainsKey("Actor") ? "Actor" : "Object";
                    stub.Scope = ZScriptScope.Play;
                    Visit(stub);
                    cls.Parent = stub;
                    if (cls.Scope == ZScriptScope.Data && stub.Scope != ZScriptScope.Data && !cls.Modifiers.HasFlag(ZScriptModifiers.ClearScope))
                        cls.Scope = stub.Scope;
                }
            }

            visiting.Remove(cls.Name);
            visited.Add(cls.Name);
            m_program.OrderedClasses.Add(cls);
        }

        var snapshot = new List<ZScriptClass>(m_program.Classes.Values);
        foreach (var cls in snapshot)
            Visit(cls);
    }

    private void BuildClassMembers(ZScriptClass cls)
    {
        // Copy inherited layout & vtable while preserving any pre-registered script fields on native base classes
        if (cls.Parent != null)
        {
            int parentInt = cls.Parent.IntFieldCount;
            int parentFloat = cls.Parent.FloatFieldCount;
            int parentString = cls.Parent.StringFieldCount;
            int parentRef = cls.Parent.RefFieldCount;

            int ownInt = cls.IntFieldCount;
            int ownFloat = cls.FloatFieldCount;
            int ownString = cls.StringFieldCount;
            int ownRef = cls.RefFieldCount;

            if (ownInt > 0 || ownFloat > 0 || ownString > 0 || ownRef > 0)
            {
                foreach (var ownField in cls.FieldsByName.Values)
                {
                    if (ownField.IsNative || ownField.SlotIndex < 0)
                        continue;
                    ownField.SlotIndex += ownField.Type.RegKind switch
                    {
                        ZScriptRegKind.Int => parentInt,
                        ZScriptRegKind.Float => parentFloat,
                        ZScriptRegKind.String => parentString,
                        _ => parentRef
                    };
                }
            }

            cls.IntFieldCount = parentInt + ownInt;
            cls.FloatFieldCount = parentFloat + ownFloat;
            cls.StringFieldCount = parentString + ownString;
            cls.RefFieldCount = parentRef + ownRef;

            var ownFields = new List<ZScriptFieldInfo>(cls.AllFields);
            cls.AllFields.Clear();
            cls.AllFields.AddRange(cls.Parent.AllFields);
            cls.AllFields.AddRange(ownFields);

            cls.VTable.AddRange(cls.Parent.VTable);
            foreach (var kv in cls.Parent.DefaultFieldValues)
                cls.DefaultFieldValues[kv.Key] = kv.Value;
        }

        // Preserve any pre-registered native methods in the VTable
        foreach (var nativeMethod in cls.MethodsByName.Values)
            RegisterMethodInVTable(cls, nativeMethod);

        if (!m_classMembers.TryGetValue(cls.Name, out var members))
            return;

        // First pass over members: enums, consts, nested structs
        foreach (var member in members)
        {
            switch (member)
            {
                case ZScriptEnumDecl e:
                    EvaluateEnum(e, cls.Constants);
                    break;
                case ZScriptConstDecl c:
                    cls.Constants[c.Name] = EvaluateConstDecl(c, cls);
                    break;
                case ZScriptStructDecl nestedStruct:
                {
                    string qualified = $"{cls.Name}.{nestedStruct.Name}";
                    var sc = GetOrCreateClass(qualified, isStruct: true);
                    sc.EnclosingClass = cls;
                    sc.Modifiers |= nestedStruct.Modifiers;
                    sc.Scope = ZScriptScopeBarrier.FromModifiers(nestedStruct.Modifiers, cls.Scope);
                    cls.NestedStructs[nestedStruct.Name] = sc;
                    m_program.Classes.TryAdd(nestedStruct.Name, sc);
                    m_classMembers[qualified] = new List<ZScriptDecl>(nestedStruct.Members);
                    BuildClassMembers(sc);
                    break;
                }
            }
        }

        // Second pass: fields, properties, flagdefs, defaults, states, method signatures
        foreach (var member in members)
        {
            switch (member)
            {
                case ZScriptFieldDecl fieldDecl:
                {
                    if (cls.FieldsByName.ContainsKey(fieldDecl.Name))
                        continue; // Native binding already registered

                    var type = ResolveType(fieldDecl.Type, cls);
                    var scope = ZScriptScopeBarrier.FromModifiers(fieldDecl.Modifiers, cls.Scope);

                    int[]? dims = null;
                    if (fieldDecl.ArrayDimensions.Count > 0)
                    {
                        dims = new int[fieldDecl.ArrayDimensions.Count];
                        for (int d = 0; d < dims.Length; d++)
                            dims[d] = EvaluateConstExpr(fieldDecl.ArrayDimensions[d], cls).AsInt();
                        if (dims[0] <= 0 && fieldDecl.Initializer is ArrayInitializerExpr arrInitLen)
                            dims[0] = Math.Max(1, arrInitLen.Elements.Count);
                        for (int d = 0; d < dims.Length; d++)
                            if (dims[d] <= 0) dims[d] = 1;
                    }

                    bool isStaticField = fieldDecl.Modifiers.HasFlag(ZScriptModifiers.Static);
                    var fieldType = type;
                    if (isStaticField && dims != null)
                    {
                        for (int d = dims.Length - 1; d >= 0; d--)
                            fieldType = ZScriptType.ForArray(fieldType);
                    }

                    var field = new ZScriptFieldInfo(fieldDecl.Name, fieldType, fieldDecl.Modifiers, scope, cls);

                    if (dims != null)
                    {
                        field.FixedArrayLength = dims[0];
                        if (dims.Length > 1)
                            field.FixedArrayDimensions = dims;
                    }

                    if (field.IsStatic && !field.IsNative)
                    {
                        if (fieldDecl.Initializer is ArrayInitializerExpr staticArrInit)
                            field.InitialStaticValue = ZScriptValue.FromRef(BuildStaticConstArray(type, staticArrInit, cls));
                        else if (fieldDecl.Initializer != null)
                            field.InitialStaticValue = EvaluateConstExpr(fieldDecl.Initializer, cls);
                        var capturedField = field;
                        field.NativeGetter = (vm, _) => vm.GetStaticField(capturedField);
                        field.NativeSetter = (vm, _, val) => vm.SetStaticField(capturedField, val);
                    }
                    else if (!field.IsNative)
                    {
                        if (field.FixedArrayLength > 0)
                        {
                            field.SlotIndex = cls.RefFieldCount++;
                        }
                        else
                        {
                            field.SlotIndex = type.RegKind switch
                            {
                                ZScriptRegKind.Int => cls.IntFieldCount++,
                                ZScriptRegKind.Float => cls.FloatFieldCount++,
                                ZScriptRegKind.String => cls.StringFieldCount++,
                                _ => cls.RefFieldCount++
                            };
                        }
                    }

                    cls.FieldsByName[field.Name] = field;
                    cls.AllFields.Add(field);

                    if (!field.IsStatic && fieldDecl.Initializer != null)
                        cls.DefaultFieldValues[field.Name] = EvaluateConstExpr(fieldDecl.Initializer, cls);
                    break;
                }

                case ZScriptPropertyDecl propDecl:
                {
                    cls.Properties[propDecl.Name] = new List<string>(propDecl.FieldNames);
                    break;
                }

                case ZScriptFlagDefDecl flagDecl:
                {
                    string flagProp = "b" + flagDecl.FlagName;
                    if (!cls.FieldsByName.ContainsKey(flagProp))
                    {
                        var field = new ZScriptFieldInfo(flagProp, ZScriptType.Bool, ZScriptModifiers.None, cls.Scope, cls)
                        {
                            FlagTargetField = flagDecl.FieldName,
                            FlagBitIndex = flagDecl.BitIndex
                        };
                        cls.FieldsByName[flagProp] = field;
                        cls.AllFields.Add(field);
                    }
                    break;
                }

                case ZScriptDefaultBlock defBlock:
                    cls.DefaultItems.AddRange(defBlock.Items);
                    break;

                case ZScriptStatesBlock statesBlock:
                    cls.StatesBlocks.Add(statesBlock);
                    break;

                case ZScriptMethodDecl methodDecl:
                {
                    // If a native method was already registered with this name on this class, bind AST metadata and skip overwriting NativeImpl
                    if (cls.MethodsByName.TryGetValue(methodDecl.Name, out var existingNative) && existingNative.NativeImpl != null)
                    {
                        if (existingNative.Parameters.Count == 0 && methodDecl.Parameters.Count > 0)
                            PopulateMethodParameters(existingNative, methodDecl, cls);
                        continue;
                    }

                    var retTypes = new List<ZScriptType>(methodDecl.ReturnTypes.Count);
                    foreach (var rt in methodDecl.ReturnTypes)
                        retTypes.Add(ResolveType(rt, cls));

                    var defaultScope = cls.Scope;
                    if ((methodDecl.Modifiers & ZScriptModifiers.Override) != 0 &&
                        cls.Parent?.FindMethod(methodDecl.Name) is { } parentMethod)
                    {
                        defaultScope = parentMethod.Scope;
                    }
                    else if ((methodDecl.Modifiers & ZScriptModifiers.Action) != 0 && defaultScope == ZScriptScope.Data)
                    {
                        defaultScope = ZScriptScope.Play;
                    }
                    var scope = ZScriptScopeBarrier.FromModifiers(methodDecl.Modifiers, defaultScope);
                    var method = new ZScriptMethodInfo(methodDecl.Name, cls, retTypes, methodDecl.Modifiers, scope)
                    {
                        AstDecl = methodDecl
                    };
                    PopulateMethodParameters(method, methodDecl, cls);
                    cls.MethodsByName[method.Name] = method;
                    RegisterMethodInVTable(cls, method);
                    break;
                }
            }
        }

        // Populate DefaultFieldValues from Default { ... } blocks (flags, custom `property` mappings, and standard actor properties)
        ApplyDefaultBlockToDefaultValues(cls);
    }

    private void ApplyDefaultBlockToDefaultValues(ZScriptClass cls)
    {
        foreach (var item in cls.DefaultItems)
        {
            if (item is ZScriptDefaultFlag flag)
            {
                int dot = flag.Name.LastIndexOf('.');
                string shortFlag = dot >= 0 ? flag.Name[(dot + 1)..] : flag.Name;
                cls.DefaultFieldValues["b" + shortFlag] = ZScriptValue.FromBool(flag.Set);
                continue;
            }

            if (item is not ZScriptDefaultProperty prop || prop.Values.Count == 0)
                continue;

            int dotIdx = prop.Name.LastIndexOf('.');
            string shortName = dotIdx >= 0 ? prop.Name[(dotIdx + 1)..] : prop.Name;

            if (cls.TryFindProperty(prop.Name, out var propFields) || cls.TryFindProperty(shortName, out propFields))
            {
                int count = Math.Min(propFields.Count, prop.Values.Count);
                for (int i = 0; i < count; i++)
                {
                    var pVal = EvaluateConstExpr(prop.Values[i], cls);
                    var targetField = cls.FindField(propFields[i]);
                    if (targetField != null && pVal.Kind == ZScriptRegKind.String)
                    {
                        string raw = pVal.AsString();
                        if (targetField.Type.Kind == ZScriptTypeKind.ClassRef)
                        {
                            pVal = !string.IsNullOrEmpty(raw) && !raw.Equals("None", StringComparison.OrdinalIgnoreCase) &&
                                   m_program.FindClass(raw) is { } refCls
                                ? ZScriptValue.FromRef(refCls)
                                : ZScriptValue.Null;
                        }
                        else if (targetField.Type.Kind == ZScriptTypeKind.Name)
                        {
                            pVal = ZScriptValue.FromInt(m_program.Names.Intern(raw));
                        }
                    }
                    else if (targetField != null && targetField.Type.Kind == ZScriptTypeKind.String &&
                             pVal.Kind == ZScriptRegKind.Int && pVal.IntVal >= ZScriptNameTable.NameIdBase &&
                             m_program.Names.TryGetName((int)pVal.IntVal, out string resolvedName))
                    {
                        pVal = ZScriptValue.FromString(resolvedName);
                    }
                    cls.DefaultFieldValues[propFields[i]] = pVal;
                }
                continue;
            }

            var val = EvaluateConstExpr(prop.Values[0], cls);
            if (shortName.Equals("Scale", StringComparison.OrdinalIgnoreCase))
            {
                double s = val.AsDouble();
                cls.DefaultFieldValues["Scale"] = ZScriptValue.FromRef(new ZScriptVec2(s, s));
            }
            else if (shortName.Equals("XScale", StringComparison.OrdinalIgnoreCase))
            {
                double sx = val.AsDouble();
                double sy = cls.TryFindDefaultFieldValue("Scale", out var cur) && cur.RefVal is ZScriptVec2 v ? v.Y : 1.0;
                cls.DefaultFieldValues["Scale"] = ZScriptValue.FromRef(new ZScriptVec2(sx, sy));
            }
            else if (shortName.Equals("YScale", StringComparison.OrdinalIgnoreCase))
            {
                double sy = val.AsDouble();
                double sx = cls.TryFindDefaultFieldValue("Scale", out var cur) && cur.RefVal is ZScriptVec2 v ? v.X : 1.0;
                cls.DefaultFieldValues["Scale"] = ZScriptValue.FromRef(new ZScriptVec2(sx, sy));
            }
            else
            {
                cls.DefaultFieldValues[shortName] = val;
            }
        }
    }

    private void PopulateMethodParameters(ZScriptMethodInfo method, ZScriptMethodDecl decl, ZScriptClass cls)
    {
        foreach (var p in decl.Parameters)
        {
            var pType = ResolveType(p.Type, cls);
            ZScriptValue? defVal = p.DefaultValue != null ? EvaluateConstExpr(p.DefaultValue, cls) : null;
            method.Parameters.Add(new ZScriptParamInfo(p.Name, pType, p.Modifiers, defVal));
        }
    }

    private static void RegisterMethodInVTable(ZScriptClass cls, ZScriptMethodInfo method)
    {
        if (method.IsStatic)
            return;

        // Check if parent already has a virtual slot with the same name
        int existingSlot = -1;
        for (int i = 0; i < cls.VTable.Count; i++)
        {
            if (cls.VTable[i].Name.Equals(method.Name, StringComparison.OrdinalIgnoreCase))
            {
                existingSlot = i;
                break;
            }
        }

        if (existingSlot >= 0)
        {
            method.VTableIndex = existingSlot;
            cls.VTable[existingSlot] = method;
        }
        else if (method.IsVirtual)
        {
            method.VTableIndex = cls.VTable.Count;
            cls.VTable.Add(method);
        }
    }

    private void FinalizeClassMetadata()
    {
        foreach (var cls in m_program.OrderedClasses)
        {
            cls.IsThinker = cls.IsDescendantOf("Thinker");
            cls.IsActor = cls.IsDescendantOf("Actor");
            cls.IsInventory = cls.IsDescendantOf("Inventory");
            cls.IsCustomInventory = cls.IsDescendantOf("CustomInventory");
            cls.IsWeapon = cls.IsDescendantOf("Weapon");
            cls.IsStaticEventHandler = cls.IsDescendantOf("StaticEventHandler");
            cls.IsEventHandler = cls.IsDescendantOf("EventHandler");

            static ZScriptMethodInfo? FindScriptOverride(ZScriptClass c, string methodName)
            {
                var m = c.FindMethod(methodName);
                return m != null && m.NativeImpl == null && (m.Bytecode != null || m.AstDecl?.Body != null) ? m : null;
            }

            static bool HasScriptOverride(ZScriptClass c, string methodName) =>
                FindScriptOverride(c, methodName) != null;

            cls.CachedTickMethod = FindScriptOverride(cls, "Tick");
            cls.HasCustomTick = cls.CachedTickMethod != null;
            cls.CachedDoEffectMethod = FindScriptOverride(cls, "DoEffect");
            cls.HasCustomDoEffect = cls.CachedDoEffectMethod != null;
            cls.HasCustomModifyDamage = HasScriptOverride(cls, "ModifyDamage");
            cls.HasCustomAbsorbDamage = HasScriptOverride(cls, "AbsorbDamage");
            cls.HasCustomPickupMessage = HasScriptOverride(cls, "PickupMessage");
            cls.HasCustomTryPickup = HasScriptOverride(cls, "TryPickup");
            cls.HasCustomUse = HasScriptOverride(cls, "Use");
            cls.HasCustomHandlePickup = HasScriptOverride(cls, "HandlePickup");
            cls.HasCustomPostBeginPlay = HasScriptOverride(cls, "PostBeginPlay");
            cls.HasCustomBeginPlay = HasScriptOverride(cls, "BeginPlay");
            cls.HasCustomOnDestroy = HasScriptOverride(cls, "OnDestroy");
            cls.HasCustomDamageMobj = HasScriptOverride(cls, "DamageMobj");
            cls.HasCustomDie = HasScriptOverride(cls, "Die");
            cls.HasCustomCanCollideWith = HasScriptOverride(cls, "CanCollideWith");
            cls.HasCustomSpecialMissileHit = HasScriptOverride(cls, "SpecialMissileHit");
            cls.HasCustomSpecialBounceHit = HasScriptOverride(cls, "SpecialBounceHit");
            cls.HasCustomTouch = HasScriptOverride(cls, "Touch");
            cls.HasCustomUsed = HasScriptOverride(cls, "Used");
            cls.HasCustomCanRaise = HasScriptOverride(cls, "CanRaise");

            if (!string.IsNullOrEmpty(cls.ReplacesName) && m_program.Classes.TryGetValue(cls.ReplacesName, out var replaced))
                replaced.ReplacedBy = cls;

            // Closed-world devirtualization: record every vtable slot overridden by any descendant class
            var parent = cls.Parent;
            while (parent != null)
            {
                int shared = Math.Min(cls.VTable.Count, parent.VTable.Count);
                for (int s = 0; s < shared; s++)
                {
                    if (!ReferenceEquals(cls.VTable[s], parent.VTable[s]))
                        parent.MarkVTableSlotOverridden(s);
                }
                parent = parent.Parent;
            }
        }
    }

    private void CompileClassBodies(ZScriptClass cls)
    {
        foreach (var method in cls.MethodsByName.Values)
        {
            if (method.AstDecl?.Body == null || method.NativeImpl != null)
                continue;

            var emitter = new ZScriptBytecodeEmitter(m_program, cls, method, this);
            method.Bytecode = emitter.EmitMethod(method.AstDecl.Body);
        }

        // Compile inline anonymous blocks & parameterized action calls in States blocks
        int stateFnIdx = 0;
        foreach (var block in cls.StatesBlocks)
        {
            foreach (var item in block.Items)
            {
                if (item is not ZScriptStateFrame frame)
                    continue;

                if (frame.AnonymousBlock != null)
                {
                    var synthMethod = new ZScriptMethodInfo(
                        $"__state_{stateFnIdx++}",
                        cls,
                        [ZScriptType.State],
                        ZScriptModifiers.Action | ZScriptModifiers.Play,
                        ZScriptScope.Play);
                    var emitter = new ZScriptBytecodeEmitter(m_program, cls, synthMethod, this);
                    cls.StateActionFunctions.Add(emitter.EmitMethod(frame.AnonymousBlock));
                }
                else if (frame.ActionCall != null)
                {
                    var synthMethod = new ZScriptMethodInfo(
                        $"__state_{stateFnIdx++}",
                        cls,
                        [ZScriptType.State],
                        ZScriptModifiers.Action | ZScriptModifiers.Play,
                        ZScriptScope.Play);
                    var emitter = new ZScriptBytecodeEmitter(m_program, cls, synthMethod, this);
                    cls.StateActionFunctions.Add(emitter.EmitStateActionCall(frame.ActionCall));
                }
            }
        }

        // Compile Default { DamageFunction (...); } (or non-constant Damage (...)) expressions
        foreach (var item in cls.DefaultItems)
        {
            if (item is not ZScriptDefaultProperty prop || prop.Values.Count == 0)
                continue;

            bool isDamageFunc = prop.Name.Equals("damagefunction", StringComparison.OrdinalIgnoreCase);
            bool isExprDamage = !isDamageFunc &&
                prop.Name.Equals("damage", StringComparison.OrdinalIgnoreCase) &&
                prop.Values[0] is not IntLiteralExpr and not FloatLiteralExpr;

            if (!isDamageFunc && !isExprDamage)
                continue;

            var synthMethod = new ZScriptMethodInfo(
                "__damage_func",
                cls,
                [ZScriptType.Int],
                ZScriptModifiers.Play,
                ZScriptScope.Play);
            var body = new ZScriptBlockStmt(prop.Location);
            body.Statements.Add(new ZScriptReturnStmt(prop.Location, [prop.Values[0]]));
            var emitter = new ZScriptBytecodeEmitter(m_program, cls, synthMethod, this);
            cls.DamageFunction = emitter.EmitMethod(body);
        }

        // Compile nested struct methods recursively
        foreach (var nested in cls.NestedStructs.Values)
            CompileClassBodies(nested);
    }

    public ZScriptType ResolveType(ZScriptTypeRef typeRef, ZScriptClass? contextClass)
    {
        if (typeRef is FixedArrayTypeRef fixedArr)
            return ResolveType(fixedArr.ElementType, contextClass);

        if (typeRef is GenericTypeRef gen)
        {
            if (gen.GenericName.Equals("array", StringComparison.OrdinalIgnoreCase))
            {
                var elem = gen.TypeArguments.Count > 0 ? ResolveType(gen.TypeArguments[0], contextClass) : ZScriptType.Int;
                return ZScriptType.ForArray(elem);
            }
            if (gen.GenericName.Equals("map", StringComparison.OrdinalIgnoreCase))
            {
                var k = gen.TypeArguments.Count > 0 ? ResolveType(gen.TypeArguments[0], contextClass) : ZScriptType.String;
                var v = gen.TypeArguments.Count > 1 ? ResolveType(gen.TypeArguments[1], contextClass) : ZScriptType.Int;
                return ZScriptType.ForMap(k, v);
            }
            if (gen.GenericName.Equals("class", StringComparison.OrdinalIgnoreCase))
            {
                ZScriptClass? baseCls = null;
                if (gen.TypeArguments.Count > 0 && gen.TypeArguments[0] is NamedTypeRef nr)
                    baseCls = m_program.FindClass(nr.Name);
                return ZScriptType.ForClassRef(baseCls);
            }
            if (gen.GenericName.Equals("mapiterator", StringComparison.OrdinalIgnoreCase))
            {
                var miCls = m_program.FindClass("MapIterator");
                var k = gen.TypeArguments.Count > 0 ? ResolveType(gen.TypeArguments[0], contextClass) : ZScriptType.String;
                var v = gen.TypeArguments.Count > 1 ? ResolveType(gen.TypeArguments[1], contextClass) : ZScriptType.Int;
                return miCls != null
                    ? new ZScriptType(ZScriptTypeKind.Struct, $"MapIterator<{k.NameText},{v.NameText}>", miCls, elementType: v, keyType: k, isReadOnly: gen.IsReadOnly)
                    : ZScriptType.Null;
            }
            return ZScriptType.Null;
        }

        if (typeRef is NamedTypeRef named)
        {
            string n = named.Name;
            switch (n.ToLowerInvariant())
            {
                case "void": return ZScriptType.Void;
                case "bool": return ZScriptType.Bool;
                case "int":
                case "int8":
                case "int16":
                case "int32":
                case "sbyte":
                case "short":
                case "char":
                    return ZScriptType.Int;
                case "uint":
                case "uint8":
                case "uint16":
                case "uint32":
                case "byte":
                case "ushort":
                    return ZScriptType.UInt;
                case "float":
                case "float32":
                case "float64":
                case "double":
                    return ZScriptType.Double;
                case "string": return ZScriptType.String;
                case "name": return ZScriptType.Name;
                case "color": return ZScriptType.Color;
                case "sound": return ZScriptType.Sound;
                case "state": return ZScriptType.State;
                case "statelabel": return ZScriptType.StateLabel;
                case "vector2": return ZScriptType.Vector2;
                case "vector3": return ZScriptType.Vector3;
                case "vector4": return ZScriptType.Vector4;
                case "quat": return ZScriptType.Quat;
                case "class": return ZScriptType.ForClassRef(null);
            }

            if (contextClass != null && contextClass.FindNestedStruct(n) is { } nested)
                return ZScriptType.ForClass(nested, named.IsReadOnly);

            if (m_program.Classes.TryGetValue(n, out var cls))
                return ZScriptType.ForClass(cls, named.IsReadOnly);

            // Unknown enum type names default to Int in ZScript
            return ZScriptType.Int;
        }

        return ZScriptType.Int;
    }

    private void EvaluateEnum(ZScriptEnumDecl enumDecl, Dictionary<string, ZScriptValue> target)
    {
        long nextVal = 0;
        foreach (var item in enumDecl.Values)
        {
            if (item.ValueExpr != null)
                nextVal = EvaluateConstExpr(item.ValueExpr, null).AsLong();
            target[item.Name] = ZScriptValue.FromInt(nextVal);
            if (!string.IsNullOrEmpty(enumDecl.Name))
                target[$"{enumDecl.Name}.{item.Name}"] = ZScriptValue.FromInt(nextVal);
            nextVal++;
        }
    }

    private ZScriptValue EvaluateConstDecl(ZScriptConstDecl decl, ZScriptClass? cls)
    {
        var explicitType = decl.ExplicitType != null ? ResolveType(decl.ExplicitType, cls) : null;
        if (decl.IsArray && decl.ValueExpr is ArrayInitializerExpr arrInit)
        {
            var elemType = explicitType ?? ZScriptType.Int;
            return ZScriptValue.FromRef(BuildStaticConstArray(elemType, arrInit, cls));
        }

        var val = EvaluateConstExpr(decl.ValueExpr, cls);
        if (explicitType?.Kind == ZScriptTypeKind.Color && val.Kind == ZScriptRegKind.String)
            return ZScriptValue.FromInt(ZScriptColor.Parse(val.StringVal));
        if (explicitType?.Kind == ZScriptTypeKind.ClassRef && val.Kind == ZScriptRegKind.String &&
            !string.IsNullOrEmpty(val.StringVal) && m_program.FindClass(val.StringVal) is { } resolvedCls)
            return ZScriptValue.FromRef(resolvedCls);
        return val;
    }

    public ZScriptValue EvaluateConstExpr(ZScriptExpr expr, ZScriptClass? cls)
    {
        switch (expr)
        {
            case IntLiteralExpr il: return ZScriptValue.FromInt(il.Value);
            case FloatLiteralExpr fl: return ZScriptValue.FromFloat(fl.Value);
            case StringLiteralExpr sl: return ZScriptValue.FromString(sl.Value);
            case NameLiteralExpr nl: return ZScriptValue.FromInt(m_program.Names.Intern(nl.Value));
            case BoolLiteralExpr bl: return ZScriptValue.FromBool(bl.Value);
            case NullLiteralExpr: return ZScriptValue.Null;
            case IdentifierExpr id:
                if (cls != null && cls.TryFindConstant(id.Name, out var cv)) return cv;
                if (m_program.GlobalConstants.TryGetValue(id.Name, out var gv)) return gv;
                if (m_program.Classes.TryGetValue(id.Name, out var cRef)) return ZScriptValue.FromRef(cRef);
                return ZScriptValue.Zero;
            case UnaryExpr un:
            {
                var v = EvaluateConstExpr(un.Operand, cls);
                return un.Op switch
                {
                    ZScriptUnaryOp.Negate => v.Kind == ZScriptRegKind.Float ? ZScriptValue.FromFloat(-v.FloatVal) : ZScriptValue.FromInt(-v.IntVal),
                    ZScriptUnaryOp.BitwiseNot => ZScriptValue.FromInt(~v.AsLong()),
                    ZScriptUnaryOp.LogicalNot => ZScriptValue.FromBool(!v.AsBool()),
                    _ => v
                };
            }
            case BinaryExpr bin:
            {
                var l = EvaluateConstExpr(bin.Left, cls);
                var r = EvaluateConstExpr(bin.Right, cls);
                bool isFloat = l.Kind == ZScriptRegKind.Float || r.Kind == ZScriptRegKind.Float;
                return bin.Op switch
                {
                    ZScriptBinaryOp.Add => isFloat ? ZScriptValue.FromFloat(l.AsDouble() + r.AsDouble()) : ZScriptValue.FromInt(l.AsLong() + r.AsLong()),
                    ZScriptBinaryOp.Sub => isFloat ? ZScriptValue.FromFloat(l.AsDouble() - r.AsDouble()) : ZScriptValue.FromInt(l.AsLong() - r.AsLong()),
                    ZScriptBinaryOp.Mul => isFloat ? ZScriptValue.FromFloat(l.AsDouble() * r.AsDouble()) : ZScriptValue.FromInt(l.AsLong() * r.AsLong()),
                    ZScriptBinaryOp.Div => isFloat
                        ? ZScriptValue.FromFloat(r.AsDouble() != 0 ? l.AsDouble() / r.AsDouble() : 0)
                        : ZScriptValue.FromInt(r.AsLong() != 0 ? l.AsLong() / r.AsLong() : 0),
                    ZScriptBinaryOp.Mod => isFloat
                        ? ZScriptValue.FromFloat(r.AsDouble() != 0 ? l.AsDouble() % r.AsDouble() : 0)
                        : ZScriptValue.FromInt(r.AsLong() != 0 ? l.AsLong() % r.AsLong() : 0),
                    ZScriptBinaryOp.ShiftLeft => ZScriptValue.FromInt(l.AsLong() << r.AsInt()),
                    ZScriptBinaryOp.ShiftRight => ZScriptValue.FromInt(l.AsLong() >> r.AsInt()),
                    ZScriptBinaryOp.UnsignedShiftRight => ZScriptValue.FromInt((uint)l.AsInt() >> r.AsInt()),
                    ZScriptBinaryOp.BitOr => ZScriptValue.FromInt(l.AsLong() | r.AsLong()),
                    ZScriptBinaryOp.BitAnd => ZScriptValue.FromInt(l.AsLong() & r.AsLong()),
                    ZScriptBinaryOp.BitXor => ZScriptValue.FromInt(l.AsLong() ^ r.AsLong()),
                    ZScriptBinaryOp.Concat => ZScriptValue.FromString(l.AsString() + r.AsString()),
                    ZScriptBinaryOp.Equal => ZScriptValue.FromBool(isFloat ? l.AsDouble() == r.AsDouble() : l.AsLong() == r.AsLong()),
                    ZScriptBinaryOp.NotEqual => ZScriptValue.FromBool(isFloat ? l.AsDouble() != r.AsDouble() : l.AsLong() != r.AsLong()),
                    ZScriptBinaryOp.Less => ZScriptValue.FromBool(isFloat ? l.AsDouble() < r.AsDouble() : l.AsLong() < r.AsLong()),
                    ZScriptBinaryOp.LessEq => ZScriptValue.FromBool(isFloat ? l.AsDouble() <= r.AsDouble() : l.AsLong() <= r.AsLong()),
                    ZScriptBinaryOp.Greater => ZScriptValue.FromBool(isFloat ? l.AsDouble() > r.AsDouble() : l.AsLong() > r.AsLong()),
                    ZScriptBinaryOp.GreaterEq => ZScriptValue.FromBool(isFloat ? l.AsDouble() >= r.AsDouble() : l.AsLong() >= r.AsLong()),
                    _ => ZScriptValue.Zero
                };
            }
            case TernaryExpr tern:
                return EvaluateConstExpr(tern.Condition, cls).AsBool()
                    ? EvaluateConstExpr(tern.ThenExpr, cls)
                    : EvaluateConstExpr(tern.ElseExpr, cls);
            case ScopeAccessExpr scope when scope.Target is IdentifierExpr sid:
                if (m_program.Classes.TryGetValue(sid.Name, out var scls) && scls.TryFindConstant(scope.MemberName, out var scv))
                    return scv;
                if (m_program.GlobalConstants.TryGetValue($"{sid.Name}.{scope.MemberName}", out var sev))
                    return sev;
                return ZScriptValue.Zero;
            case MemberAccessExpr mem when mem.Target is IdentifierExpr mid:
                if (cls != null && cls.TryFindConstant($"{mid.Name}.{mem.MemberName}", out var mcv))
                    return mcv;
                if (m_program.Classes.TryGetValue(mid.Name, out var mcls) && mcls.TryFindConstant(mem.MemberName, out var mcv2))
                    return mcv2;
                if (m_program.GlobalConstants.TryGetValue($"{mid.Name}.{mem.MemberName}", out var mev))
                    return mev;
                return ZScriptValue.Zero;
            case CastExpr cast:
            {
                var castVal = EvaluateConstExpr(cast.Operand, cls);
                var ct = ResolveType(cast.TargetType, cls);
                return ct.Kind switch
                {
                    ZScriptTypeKind.Double => ZScriptValue.FromFloat(castVal.AsDouble()),
                    ZScriptTypeKind.Int or ZScriptTypeKind.UInt => ZScriptValue.FromInt(castVal.AsLong()),
                    ZScriptTypeKind.Bool => ZScriptValue.FromBool(castVal.AsBool()),
                    ZScriptTypeKind.String => ZScriptValue.FromString(castVal.AsString()),
                    ZScriptTypeKind.Color when castVal.Kind == ZScriptRegKind.String => ZScriptValue.FromInt(ZScriptColor.Parse(castVal.StringVal)),
                    _ => castVal
                };
            }
            case VectorLiteralExpr vec:
            {
                if (vec.Components.Count == 2)
                    return ZScriptValue.FromRef(new ZScriptVec2(
                        EvaluateConstExpr(vec.Components[0], cls).AsDouble(),
                        EvaluateConstExpr(vec.Components[1], cls).AsDouble()));
                if (vec.Components.Count == 3)
                    return ZScriptValue.FromRef(new ZScriptVec3(
                        EvaluateConstExpr(vec.Components[0], cls).AsDouble(),
                        EvaluateConstExpr(vec.Components[1], cls).AsDouble(),
                        EvaluateConstExpr(vec.Components[2], cls).AsDouble()));
                return ZScriptValue.Null;
            }
            case ArrayInitializerExpr arrInit:
                return ZScriptValue.FromRef(BuildStaticConstArray(ZScriptType.Null, arrInit, cls));
            default:
                return ZScriptValue.Zero;
        }
    }

    private ZScriptArray BuildStaticConstArray(ZScriptType elemType, ArrayInitializerExpr init, ZScriptClass? cls)
    {
        var arr = new ZScriptArray(elemType) { IsConst = true };
        foreach (var elem in init.Elements)
        {
            if (elem is ArrayInitializerExpr nested)
            {
                arr.Push(ZScriptValue.FromRef(BuildStaticConstArray(elemType, nested, cls)));
            }
            else
            {
                var v = EvaluateConstExpr(elem, cls);
                if (elemType.Kind == ZScriptTypeKind.Color && v.Kind == ZScriptRegKind.String)
                    v = ZScriptValue.FromInt(ZScriptColor.Parse(v.StringVal));
                else if (elemType.Kind == ZScriptTypeKind.ClassRef && v.Kind == ZScriptRegKind.String &&
                         !string.IsNullOrEmpty(v.StringVal) && m_program.FindClass(v.StringVal) is { } resolvedCls)
                    v = ZScriptValue.FromRef(resolvedCls);
                arr.Push(v);
            }
        }
        return arr;
    }
}
