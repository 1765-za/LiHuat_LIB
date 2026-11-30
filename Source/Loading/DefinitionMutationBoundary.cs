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
        internal static int ProtectedMethods { get; private set; }
        internal static int UnavailableMethods { get; private set; }
        internal static void Install(IEnumerable<Type> types)
        {
            foreach (Type type in types)
            {
                if (type.Assembly == typeof(Pawn).Assembly || type.Assembly == typeof(Harmony).Assembly
                    || InfrastructureAssemblies.Contains(type.Assembly) || type.ContainsGenericParameters) continue;
                IEnumerable<MethodBase> methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Cast<MethodBase>().Concat(type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance));
                if (type.TypeInitializer != null) methods = methods.Append(type.TypeInitializer);
                foreach (MethodBase method in methods)
                {
                    if (method.IsAbstract || method.ContainsGenericParameters) continue;
                    List<CodeInstruction> lines;
                    try
                    {
                        MethodBody body = NativeRuntime.SourceBody(method);
                        if (body == null) continue;
                        lines = LifeIlReader.Decode(method, CilRewrite.ReadSource(method, body));
                        if (lines == null || !lines.Any(Selected)
                            && !(lines.Any(line => line.opcode == OpCodes.Stelem_Ref) && TargetsArray(method))) continue;
                    }
                    catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error))
                    { UnavailableMethods++; continue; }
                    try { NativeDispatcher.Register(method, transpiler: new DispatchMethod(typeof(DefinitionMutationBoundary), nameof(Rewrite)) { order = 42300 }); }
                    catch (Exception error) { throw new InvalidOperationException("Definition writer installation failed: " + method.DeclaringType.FullName + "." + method.Name, error); }
                    ProtectedMethods++;
                }
            }
        }
        private static bool TargetsArray(MethodBase method) => method.GetParameters().Any(parameter => parameter.ParameterType.IsArray
                || parameter.ParameterType == typeof(Array) || parameter.ParameterType == typeof(object))
            || !method.DeclaringType.IsValueType && method.DeclaringType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Any(field => DefinitionLoadBoundary.Registry.Structure.CapturesArray(field.FieldType)
                    || typeof(Def).IsAssignableFrom(field.FieldType) || typeof(CompProperties).IsAssignableFrom(field.FieldType));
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
                { line.opcode = OpCodes.Call; line.operand = AccessTools.Method(typeof(DefinitionArrayWrites), nameof(DefinitionArrayWrites.SetReference)); }
                prefix = line.opcode.OpCodeType == OpCodeType.Prefix;
                yield return line;
            }
        }
    }
}
