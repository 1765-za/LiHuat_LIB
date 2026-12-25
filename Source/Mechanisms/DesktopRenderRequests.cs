using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using HarmonyLib;
using LihuatLib.Dispatching;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class DesktopRenderRequests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int IsGameWindow(nint window);
        private static IsGameWindow isGameWindow;

        internal static void Install()
        {
            isGameWindow = NativeModule.Bind<IsGameWindow>("LihuatNative_IsGameRenderWindow");
            var seen = new HashSet<Assembly>();
            var policy = new DispatchMethod(typeof(DesktopRenderRequests), nameof(GuardRequests)) { order = 1951 };
            foreach (ModContentPack mod in LoadedModManager.RunningModsListForReading)
            {
                if (mod.IsOfficialMod || mod.assemblies?.loadedAssemblies == null) continue;
                foreach (Assembly assembly in mod.assemblies.loadedAssemblies)
                {
                    if (assembly == null || assembly.IsDynamic || !seen.Add(assembly)
                        || assembly == typeof(DesktopRenderRequests).Assembly || NuclearModeBoundary.IsNeutralized(assembly)) continue;
                    try { RegisterDrawingMethods(assembly, policy); }
                    catch (Exception error)
                    {
                        Log.Warning("[LihuatLib.RenderDefense] Could not inspect screen drawing for "
                            + assembly.GetName().Name + ": " + error.Message);
                    }
                }
            }
        }

        private static unsafe HashSet<int> WindowImports(Assembly assembly)
        {
            if (!assembly.TryGetRawMetadata(out byte* address, out int length)) return null;
            var metadata = new MetadataReader(address, length);
            if (metadata.GetTableRowCount(TableIndex.ImplMap) == 0) return null;
            HashSet<int> imports = null;
            foreach (MethodDefinitionHandle handle in metadata.MethodDefinitions)
            {
                MethodDefinition def = metadata.GetMethodDefinition(handle);
                if ((def.Attributes & MethodAttributes.PinvokeImpl) == 0) continue;
                MethodImport import = def.GetImport();
                if (import.Module.IsNil || metadata.GetString(import.Name) is not ("GetDC" or "GetWindowDC" or "GetDCEx")) continue;
                string library = metadata.GetString(metadata.GetModuleReference(import.Module).Name);
                if (!library.Equals("user32.dll", StringComparison.OrdinalIgnoreCase)
                    && !library.Equals("user32", StringComparison.OrdinalIgnoreCase)) continue;
                (imports ??= new()).Add(MetadataTokens.GetToken(handle));
            }
            return imports;
        }

        private static void RegisterDrawingMethods(Assembly assembly, DispatchMethod policy)
        {
            HashSet<int> imports = WindowImports(assembly);
            if (imports == null || string.IsNullOrEmpty(assembly.Location)) return;
            using var stream = File.OpenRead(assembly.Location);
            using var image = new PEReader(stream);
            MetadataReader metadata = image.GetMetadataReader();
            Module module = assembly.ManifestModule;
            if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != module.ModuleVersionId) return;
            foreach (MethodDefinitionHandle handle in metadata.MethodDefinitions)
            {
                MethodDefinition def = metadata.GetMethodDefinition(handle);
                if (def.RelativeVirtualAddress == 0 || (def.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL) continue;
                ReadOnlySpan<byte> code = image.GetMethodBody(def.RelativeVirtualAddress).GetILContent().AsSpan();
                if (!HasRequest(code, imports)) continue;
                try
                {
                    if (module.ResolveMethod(MetadataTokens.GetToken(handle)) is MethodInfo method
                        && !method.ContainsGenericParameters && RenderDefenseBoundary.CanWrap(method))
                        NativeDispatcher.Register(method, transpiler: policy);
                }
                catch (Exception error)
                {
                    Log.Warning("[LihuatLib.RenderDefense] Screen context check skipped for "
                        + metadata.GetString(def.Name) + ": " + error.Message);
                }
            }
        }

        private static bool HasRequest(ReadOnlySpan<byte> code, HashSet<int> imports)
        {
            while (code.Length >= 5)
            {
                int index = code.IndexOf((byte)OpCodes.Call.Value);
                if (index < 0 || index + 5 > code.Length) break;
                code = code.Slice(index + 1);
                if (imports.Contains(BitConverter.ToInt32(code))) return true;
            }
            return false;
        }

        internal static bool IsGameSurface(nint window) => window != 0 && isGameWindow(window) == 1;

        private static bool Allow(nint window)
        {
            if (IsGameSurface(window)) return true;
            RenderDefenseRegistry.RecordBlockedDesktopRequest();
            return false;
        }

        private static IEnumerable<CodeInstruction> GuardRequests(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod)
        {
            var imports = WindowImports(__originalMethod.Module.Assembly);
            var gate = AccessTools.DeclaredMethod(typeof(DesktopRenderRequests), nameof(Allow));
            foreach (CodeInstruction line in instructions)
            {
                if (line.opcode != OpCodes.Call || line.operand is not MethodInfo target
                    || target.Module != __originalMethod.Module || imports == null || !imports.Contains(target.MetadataToken)
                    || !target.IsStatic || target.ReturnType != typeof(nint))
                {
                    yield return line;
                    continue;
                }

                ParameterInfo[] parameters = target.GetParameters();
                bool extended = parameters.Length == 3 && parameters[1].ParameterType == typeof(nint)
                    && (parameters[2].ParameterType == typeof(int) || parameters[2].ParameterType == typeof(uint));
                if ((parameters.Length != 1 && !extended) || parameters[0].ParameterType != typeof(nint))
                {
                    yield return line;
                    continue;
                }

                // Keep the branch in the caller's exception region and preserve its stack on either path.
                Label allowed = generator.DefineLabel(), end = generator.DefineLabel();
                var start = new CodeInstruction(OpCodes.Nop);
                var done = new CodeInstruction(OpCodes.Nop);
                start.labels.AddRange(line.labels);
                done.labels.Add(end);
                foreach (ExceptionBlock block in line.blocks)
                    (block.blockType == ExceptionBlockType.EndExceptionBlock ? done : start).blocks.Add(block);
                yield return start;
                LocalBuilder flags = null, region = null;
                if (extended)
                {
                    flags = generator.DeclareLocal(parameters[2].ParameterType);
                    region = generator.DeclareLocal(typeof(nint));
                    yield return new CodeInstruction(OpCodes.Stloc, flags);
                    yield return new CodeInstruction(OpCodes.Stloc, region);
                }
                yield return new CodeInstruction(OpCodes.Dup);
                yield return new CodeInstruction(OpCodes.Call, gate);
                yield return new CodeInstruction(OpCodes.Brtrue, allowed);
                yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Ldc_I4_0);
                yield return new CodeInstruction(OpCodes.Conv_I);
                yield return new CodeInstruction(OpCodes.Br, end);
                var resume = new CodeInstruction(OpCodes.Nop);
                resume.labels.Add(allowed);
                yield return resume;
                if (extended)
                {
                    yield return new CodeInstruction(OpCodes.Ldloc, region);
                    yield return new CodeInstruction(OpCodes.Ldloc, flags);
                }
                yield return new CodeInstruction(OpCodes.Call, target);
                yield return done;
            }
        }
    }
}
