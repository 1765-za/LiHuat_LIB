using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static class DefinitionMutationBoundary
    {
        private static readonly MethodInfo setReferenceMethod = AccessTools.Method(typeof(DefinitionArrayWrites), nameof(DefinitionArrayWrites.SetReference));
        private static readonly sbyte[] singleOperandSize = BuildOperandSizes(false);
        private static readonly sbyte[] extendedOperandSize = BuildOperandSizes(true);

        internal static int ProtectedMethods { get; private set; }
        internal static int UnavailableMethods { get; private set; }

        private static sbyte[] BuildOperandSizes(bool extended)
        {
            var table = new sbyte[256];
            for (int i = 0; i < 256; i++) table[i] = -2;
            foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.FieldType != typeof(OpCode)) continue;
                OpCode op = (OpCode)field.GetValue(null);
                short value = op.Value;
                bool isExt = (value & unchecked((short)0xFF00)) == unchecked((short)0xFE00);
                if (isExt != extended) continue;
                table[value & 0xFF] = op.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI
                        or OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString
                        or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => -1,
                    _ => -2
                };
            }
            return table;
        }

        internal static void Install(IEnumerable<Type> types)
        {
            Assembly gameAssembly = typeof(Pawn).Assembly;
            Assembly harmonyAssembly = typeof(Harmony).Assembly;
            var moduleCaches = new Dictionary<Module, (Dictionary<int, bool> Fields, Dictionary<int, bool> Calls)>();

            foreach (Type type in types)
            {
                Assembly asm = type.Assembly;
                if (asm == gameAssembly || asm == harmonyAssembly
                    || InfrastructureAssemblies.Contains(asm) || type.ContainsGenericParameters) continue;

                Module module = type.Module;
                if (!moduleCaches.TryGetValue(module, out var cache))
                {
                    cache = (new Dictionary<int, bool>(), new Dictionary<int, bool>());
                    moduleCaches[module] = cache;
                }

                bool? typeHasArrayFields = null;
                MethodInfo[] declaredMethods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                ConstructorInfo[] declaredCtors = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                ConstructorInfo cctor = type.TypeInitializer;

                for (int i = 0; i < declaredMethods.Length; i++)
                    InspectAndRegister(declaredMethods[i], type, module, cache.Fields, cache.Calls, ref typeHasArrayFields);
                for (int i = 0; i < declaredCtors.Length; i++)
                    InspectAndRegister(declaredCtors[i], type, module, cache.Fields, cache.Calls, ref typeHasArrayFields);
                if (cctor != null)
                    InspectAndRegister(cctor, type, module, cache.Fields, cache.Calls, ref typeHasArrayFields);
            }
        }

        private static void InspectAndRegister(MethodBase method, Type declaringType, Module module,
            Dictionary<int, bool> fieldCache, Dictionary<int, bool> callCache, ref bool? typeHasArrayFields)
        {
            if (method.IsAbstract || method.ContainsGenericParameters) return;
            try
            {
                MethodBody body = NativeRuntime.SourceBody(method);
                if (body == null) return;
                byte[] il = CilRewrite.ReadSource(method, body);
                int scan = ScanRawIl(il, module, method, fieldCache, callCache);
                if (scan == 0) return;
                if (scan == 2 && !TargetsArray(method, declaringType, ref typeHasArrayFields)) return;
                // Candidate matched (or raw scan indeterminate): always run full decode validation
                // before registering so any missing dependency later in the body marks Unavailable
                // instead of throwing during non-isolated batch commit.
                List<CodeInstruction> lines = LifeIlReader.Decode(method, il);
                if (lines == null || !lines.Any(Selected)
                    && !(lines.Any(line => line.opcode == OpCodes.Stelem_Ref) && TargetsArray(method, declaringType, ref typeHasArrayFields)))
                    return;
            }
            catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error))
            { UnavailableMethods++; return; }
            try { NativeDispatcher.Register(method, transpiler: new DispatchMethod(typeof(DefinitionMutationBoundary), nameof(Rewrite)) { order = 42300 }); }
            catch (Exception error) { throw new InvalidOperationException("Definition writer installation failed: " + method.DeclaringType.FullName + "." + method.Name, error); }
            ProtectedMethods++;
        }

        private static int ScanRawIl(byte[] body, Module module, MethodBase method,
            Dictionary<int, bool> fieldCache, Dictionary<int, bool> callCache)
        {
            if (body == null || body.Length == 0) return 0;
            Type[] typeArgs = method.DeclaringType?.IsGenericType == true ? method.DeclaringType.GetGenericArguments() : null;
            Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
            bool genericContext = typeArgs != null || methodArgs != null;
            bool sawStelemRef = false;
            int pos = 0;
            while (pos < body.Length)
            {
                byte op = body[pos++];
                if (op == 0xFE)
                {
                    if (pos >= body.Length) return -1;
                    sbyte extSize = extendedOperandSize[body[pos++]];
                    if (extSize < 0 || pos + extSize > body.Length) return -1;
                    pos += extSize;
                    continue;
                }
                if (op == 0x7C || op == 0x7D || op == 0x7F || op == 0x80)
                {
                    if (pos + 4 > body.Length) return -1;
                    int token = BitConverter.ToInt32(body, pos);
                    pos += 4;
                    if (!genericContext)
                    {
                        if (!fieldCache.TryGetValue(token, out bool sensitive))
                        {
                            FieldInfo resolved;
                            try { resolved = module.ResolveField(token, null, null); }
                            catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error) || error is ArgumentException)
                            { return -1; }
                            sensitive = resolved != null && DefinitionStructure.Sensitive(resolved);
                            fieldCache[token] = sensitive;
                        }
                        if (sensitive) return 1;
                    }
                    else
                    {
                        FieldInfo resolved;
                        try { resolved = module.ResolveField(token, typeArgs, methodArgs); }
                        catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error) || error is ArgumentException)
                        { return -1; }
                        if (resolved != null && DefinitionStructure.Sensitive(resolved)) return 1;
                    }
                    continue;
                }
                if (op == 0x28 || op == 0x6F)
                {
                    if (pos + 4 > body.Length) return -1;
                    int token = BitConverter.ToInt32(body, pos);
                    pos += 4;
                    if (!genericContext)
                    {
                        if (!callCache.TryGetValue(token, out bool selected))
                        {
                            MethodBase resolved;
                            try { resolved = module.ResolveMethod(token, null, null); }
                            catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error) || error is ArgumentException)
                            { return -1; }
                            selected = resolved is MethodInfo mi && DefinitionArrayWrites.Selected(mi);
                            callCache[token] = selected;
                        }
                        if (selected) return 1;
                    }
                    else
                    {
                        MethodBase resolved;
                        try { resolved = module.ResolveMethod(token, typeArgs, methodArgs); }
                        catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error) || error is ArgumentException)
                        { return -1; }
                        if (resolved is MethodInfo mi && DefinitionArrayWrites.Selected(mi)) return 1;
                    }
                    continue;
                }
                if (op == 0xA2)
                {
                    sawStelemRef = true;
                    continue;
                }
                sbyte size = singleOperandSize[op];
                if (size == -1)
                {
                    if (pos + 4 > body.Length) return -1;
                    int count = BitConverter.ToInt32(body, pos);
                    pos += 4;
                    if (count < 0 || (long)count * 4 > body.Length - pos) return -1;
                    pos += count * 4;
                }
                else if (size < 0 || pos + size > body.Length) return -1;
                else pos += size;
            }
            return sawStelemRef ? 2 : 0;
        }

        private static bool TargetsArray(MethodBase method, Type declaringType, ref bool? typeHasArrayFields)
        {
            ParameterInfo[] parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
            {
                Type pt = parameters[i].ParameterType;
                if (pt.IsArray || pt == typeof(Array) || pt == typeof(object)) return true;
            }
            if (declaringType.IsValueType) return false;
            if (!typeHasArrayFields.HasValue)
            {
                bool found = false;
                FieldInfo[] fields = declaringType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                DefinitionStructure structure = DefinitionLoadBoundary.Registry.Structure;
                for (int i = 0; i < fields.Length; i++)
                {
                    Type ft = fields[i].FieldType;
                    if (structure.CapturesArray(ft) || typeof(Def).IsAssignableFrom(ft) || typeof(CompProperties).IsAssignableFrom(ft))
                    {
                        found = true;
                        break;
                    }
                }
                typeHasArrayFields = found;
            }
            return typeHasArrayFields.Value;
        }

        private static bool Selected(CodeInstruction line) => line.operand is FieldInfo field && DefinitionStructure.Sensitive(field)
            && line.opcode is var code && (code == OpCodes.Stfld || code == OpCodes.Stsfld || code == OpCodes.Ldflda || code == OpCodes.Ldsflda)
            || line.operand is MethodInfo called && (line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt) && DefinitionArrayWrites.Selected(called);

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            bool prefix = false;
            foreach (CodeInstruction line in instructions)
            {
                if (!prefix && line.operand is FieldInfo field && DefinitionStructure.Sensitive(field))
                {
                    bool address = line.opcode == OpCodes.Ldflda || line.opcode == OpCodes.Ldsflda;
                    if (address || line.opcode == OpCodes.Stfld || line.opcode == OpCodes.Stsfld)
                    {
                        line.opcode = OpCodes.Call;
                        line.operand = address ? GeneratedFieldWrites.Reference(field) : GeneratedFieldWrites.Write(field);
                    }
                }
                else if (!prefix && (line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt)
                    && line.operand is MethodInfo method && DefinitionArrayWrites.Replacement(method) is MethodInfo replacement)
                { line.opcode = OpCodes.Call; line.operand = replacement; }
                else if (!prefix && line.opcode == OpCodes.Stelem_Ref)
                { line.opcode = OpCodes.Call; line.operand = setReferenceMethod; }
                prefix = line.opcode.OpCodeType == OpCodeType.Prefix;
                yield return line;
            }
        }
    }
}
