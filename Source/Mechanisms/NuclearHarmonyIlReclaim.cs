using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Integrations;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Handles Nuclear Mode cleanup of pre-existing foreign Harmony patches, MonoMod detours,
    /// and direct WaylithClr.MethodBodyUpdater IL-stream mutations on vanilla and whitelisted methods.
    /// </summary>
    internal static class NuclearHarmonyIlReclaim
    {
        private static readonly Type harmonySharedStateType = typeof(Harmony).Assembly.GetType("HarmonyLib.HarmonySharedState", false);
        private static readonly FieldInfo sharedStateField = harmonySharedStateType?.GetField("state", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo detoursField = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchTools", false)
            ?.GetField("detours", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly Type coreDetourType = typeof(Harmony).Assembly.GetType("MonoMod.Core.ICoreDetourBase", false);
        private static readonly PropertyInfo detourAppliedProp = coreDetourType?.GetProperty("IsApplied");
        private static readonly PropertyInfo detourTargetProp = typeof(Harmony).Assembly.GetType("MonoMod.Core.ICoreDetour", false)?.GetProperty("Target");
        private static readonly MethodInfo detourUndoMethod = coreDetourType?.GetMethod("Undo");

        private static readonly Func<Module, int[]> readUpdatedTokens = CreateUpdatedTokensReader();
        private static readonly Func<Module, int, RuntimeMethodHandle> resolveMethodDef = CreateResolveMethodDef();
        private static readonly Func<RuntimeMethodHandle, MethodBase> getMethodFromHandle = CreateGetMethodFromHandle();

        internal static int PurgeNonWhitelistedHarmonyPatches()
        {
            int purged = 0;
            using var internalRead = ScannerSuppressionRegistry.EnterInternalRead();

            // 1. Strip every non-whitelisted Patch from HarmonySharedState and rebuild/revert targets.
            if (sharedStateField?.GetValue(null) is IDictionary sharedState)
            {
                List<(MethodBase View, PatchInfo Info)> snapshot;
                lock (HarmonyBodyPublication.ProtocolLock)
                {
                    lock (sharedState)
                    {
                        snapshot = new List<(MethodBase, PatchInfo)>(sharedState.Count);
                        foreach (DictionaryEntry entry in sharedState)
                        {
                            if (entry.Key is MethodBase view && entry.Value is PatchInfo info)
                                snapshot.Add((view, info));
                        }
                    }

                    for (int i = 0; i < snapshot.Count; i++)
                    {
                        MethodBase view = snapshot[i].View;
                        PatchInfo info = snapshot[i].Info;
                        int removed = StripForeignPatches(info);
                        if (removed <= 0) continue;
                        purged += removed;

                        MethodBase declared = MethodIdentity.Declaration(view) ?? view;
                        int remaining = CountPatches(info);
                        try
                        {
                            if (remaining > 0)
                            {
                                HarmonyBodyPublication.RebuildView(view);
                            }
                            else
                            {
                                lock (sharedState) sharedState.Remove(view);
                                DetachDetoursForView(view, declared);
                                if (!NativeIlGuards.Contains(declared)
                                    && NativeDispatcher.GenericControl(declared) == null
                                    && GenericBodyPublication.Source(declared as MethodInfo) == null)
                                {
                                    HarmonyPatchOwnership.DetachProvider(declared);
                                    if (RuntimeMethodBodies.Supported && IsBodyMutated(declared))
                                        ExecutableWriteProtection.Run(() => RuntimeMethodBodies.Revert(declared));
                                }
                                else
                                {
                                    try { NativeIlGuards.RefreshBody(declared); } catch { }
                                }
                            }
                        }
                        catch (Exception error)
                        {
                            Log.Warning("[LihuatLib.Nuclear] Failed rebuilding purged Harmony target "
                                + (declared.DeclaringType?.FullName ?? "<global>") + "." + declared.Name
                                + ": " + error.GetType().Name + ": " + error.Message);
                        }
                    }
                }
            }

            // 2. Undo any lingering Harmony PatchTools detours pointing into non-whitelisted assemblies.
            if (detoursField?.GetValue(null) is IDictionary detours)
            {
                lock (detours)
                {
                    var toRemove = new List<(object Key, object Detour)>();
                    foreach (DictionaryEntry entry in detours)
                    {
                        if (entry.Value == null) continue;
                        MethodBase target = null;
                        try { target = detourTargetProp?.GetValue(entry.Value) as MethodBase; } catch { }
                        Assembly targetAsm = target?.Module?.Assembly;
                        if (targetAsm != null && !NuclearModeBoundary.IsWhitelistedAssembly(targetAsm))
                            toRemove.Add((entry.Key, entry.Value));
                    }
                    for (int i = 0; i < toRemove.Count; i++)
                    {
                        var (key, detour) = toRemove[i];
                        try
                        {
                            if (detourAppliedProp != null && detourUndoMethod != null && (bool)detourAppliedProp.GetValue(detour))
                                detourUndoMethod.Invoke(detour, null);
                        }
                        catch { }
                        detours.Remove(key);
                        try { (detour as IDisposable)?.Dispose(); } catch { }
                        purged++;
                    }
                }
            }

            // 3. Undo any bare MonoMod.RuntimeDetour hooks/ILHooks whose target/callback belongs to a non-whitelisted assembly.
            purged += PurgeBareMonoModDetours();
            return purged;
        }

        internal static int RevertForeignIlStreamMutations()
        {
            if (!RuntimeMethodBodies.Supported || readUpdatedTokens == null || resolveMethodDef == null || getMethodFromHandle == null)
                return 0;

            int reverted = 0;
            using var internalRead = ScannerSuppressionRegistry.EnterInternalRead();
            Assembly gameAssembly = typeof(Pawn).Assembly;
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();

            for (int a = 0; a < assemblies.Length; a++)
            {
                Assembly asm = assemblies[a];
                if (asm == null || asm.IsDynamic || !NuclearModeBoundary.IsWhitelistedAssembly(asm)) continue;
                Module module = asm.ManifestModule;
                if (module == null) continue;

                int[] tokens;
                try { tokens = readUpdatedTokens(module); }
                catch { continue; }
                if (tokens == null || tokens.Length == 0) continue;

                bool isGameAssembly = asm == gameAssembly;
                for (int i = 0; i < tokens.Length; i++)
                {
                    int token = tokens[i] & 0x7FFFFFFF;
                    if (token == 0) continue;
                    MethodBase method;
                    try
                    {
                        RuntimeMethodHandle handle = resolveMethodDef(module, token);
                        method = getMethodFromHandle(handle);
                    }
                    catch { continue; }
                    if (method == null) continue;
                    MethodBase declared = MethodIdentity.Declaration(method) ?? method;
                    if (!IsBodyMutated(declared)) continue;

                    // Keep methods owned by LihuatLib or legitimately patched solely by whitelisted Harmony patches.
                    if (NativeIlGuards.Contains(declared)
                        || NativeDispatcher.GenericControl(declared) != null
                        || (declared is MethodInfo mi && GenericBodyPublication.Source(mi) != null))
                        continue;

                    if (HasAnyActiveHarmonyPatch(declared)) continue;

                    // For Assembly-CSharp: any remaining live IL replacement with no LihuatLib owner and no whitelisted Harmony patch
                    // is a direct foreign IL-stream rewrite (e.g. WaylithClr.MethodBodyUpdater / MonoMod ILHook).
                    // For other whitelisted/runtime assemblies: revert if the live IL references any non-whitelisted member.
                    bool foreign = isGameAssembly || LiveIlReferencesNonWhitelisted(declared);
                    if (!foreign) continue;

                    try
                    {
                        ExecutableWriteProtection.Run(() => RuntimeMethodBodies.Revert(declared));
                        reverted++;
                    }
                    catch (Exception error)
                    {
                        Log.Warning("[LihuatLib.Nuclear] Failed reverting foreign IL mutation on "
                            + (declared.DeclaringType?.FullName ?? "<global>") + "." + declared.Name
                            + ": " + error.GetType().Name + ": " + error.Message);
                    }
                }
            }

            return reverted;
        }

        private static bool HasAnyActiveHarmonyPatch(MethodBase declared)
        {
            if (Harmony.GetPatchInfo(declared) != null) return true;
            MethodBase[] views = HarmonyRegistrations.TargetViews(declared);
            if (views != null)
            {
                for (int i = 0; i < views.Length; i++)
                    if (Harmony.GetPatchInfo(views[i]) != null) return true;
            }
            return false;
        }

        private static bool LiveIlReferencesNonWhitelisted(MethodBase declared)
        {
            byte[] liveIl;
            try { liveIl = RuntimeMethodBodies.ReadCurrent(declared); }
            catch { return false; }
            if (liveIl == null || liveIl.Length == 0) return false;

            bool referencesForeign = false;
            try
            {
                LifeIlReader.Decode(liveIl, (kind, token) =>
                {
                    if (referencesForeign) return null;
                    if (kind != OperandType.InlineMethod && kind != OperandType.InlineField
                        && kind != OperandType.InlineType && kind != OperandType.InlineTok)
                        return null;
                    try
                    {
                        object resolved = RuntimeMethodBodies.ResolveToken(declared, token);
                        Assembly owner = resolved switch
                        {
                            MethodBase mb => mb.Module?.Assembly,
                            FieldInfo fi => fi.Module?.Assembly,
                            Type ty => ty.Assembly,
                            _ => null
                        };
                        if (owner != null && !NuclearModeBoundary.IsWhitelistedAssembly(owner))
                            referencesForeign = true;
                    }
                    catch { }
                    return null;
                });
            }
            catch { }
            return referencesForeign;
        }

        private static int StripForeignPatches(PatchInfo info)
        {
            if (info == null) return 0;
            int removed = 0;
            info.prefixes = FilterGroup(info.prefixes, ref removed);
            info.postfixes = FilterGroup(info.postfixes, ref removed);
            info.transpilers = FilterGroup(info.transpilers, ref removed);
            info.finalizers = FilterGroup(info.finalizers, ref removed);
            info.innerprefixes = FilterGroup(info.innerprefixes, ref removed);
            info.innerpostfixes = FilterGroup(info.innerpostfixes, ref removed);
            info.innerfinalizers = FilterGroup(info.innerfinalizers, ref removed);
            return removed;
        }

        private static Patch[] FilterGroup(Patch[] group, ref int removed)
        {
            if (group == null || group.Length == 0) return group;
            List<Patch> kept = null;
            for (int i = 0; i < group.Length; i++)
            {
                Patch p = group[i];
                Assembly ownerAsm = p?.PatchMethod?.Module?.Assembly;
                bool foreign = ownerAsm != null && !NuclearModeBoundary.IsWhitelistedAssembly(ownerAsm);
                if (foreign)
                {
                    if (kept == null)
                    {
                        kept = new List<Patch>(group.Length - 1);
                        for (int k = 0; k < i; k++) kept.Add(group[k]);
                    }
                    removed++;
                }
                else if (kept != null)
                {
                    kept.Add(p);
                }
            }
            return kept == null ? group : kept.ToArray();
        }

        private static int CountPatches(PatchInfo info)
            => (info.prefixes?.Length ?? 0) + (info.postfixes?.Length ?? 0) + (info.transpilers?.Length ?? 0)
                + (info.finalizers?.Length ?? 0) + (info.innerprefixes?.Length ?? 0)
                + (info.innerpostfixes?.Length ?? 0) + (info.innerfinalizers?.Length ?? 0);

        private static void DetachDetoursForView(MethodBase view, MethodBase declared)
        {
            if (detoursField?.GetValue(null) is not IDictionary detours) return;
            lock (detours)
            {
                MethodBase[] keys = Equals(view, declared) ? new[] { view } : new[] { view, declared };
                for (int i = 0; i < keys.Length; i++)
                {
                    MethodBase key = keys[i];
                    if (key == null || !detours.Contains(key)) continue;
                    object detour = detours[key];
                    if (detour != null)
                    {
                        try
                        {
                            if (detourAppliedProp != null && detourUndoMethod != null && (bool)detourAppliedProp.GetValue(detour))
                                detourUndoMethod.Invoke(detour, null);
                        }
                        catch { }
                    }
                    detours.Remove(key);
                    try { (detour as IDisposable)?.Dispose(); } catch { }
                }
            }
        }

        private static int PurgeBareMonoModDetours()
        {
            int purged = 0;
            try
            {
                Assembly harmonyAsm = typeof(Harmony).Assembly;
                Type detourBase = harmonyAsm.GetType("MonoMod.Core.Platforms.PlatformTriple", false);
                FieldInfo relatedField = detourBase?.GetField("relatedDetours", BindingFlags.Static | BindingFlags.NonPublic)
                    ?? harmonyAsm.GetType("MonoMod.RuntimeDetour.DetourManager", false)?.GetField("detourStates", BindingFlags.Static | BindingFlags.NonPublic);
                if (relatedField?.GetValue(null) is not IDictionary dict) return 0;

                var toUndo = new List<object>();
                lock (dict)
                {
                    foreach (DictionaryEntry entry in dict)
                    {
                        object val = entry.Value;
                        if (val == null) continue;
                        if (val is IEnumerable seq)
                        {
                            foreach (object item in seq)
                                if (IsForeignDetourObject(item)) toUndo.Add(item);
                        }
                        else if (IsForeignDetourObject(val))
                        {
                            toUndo.Add(val);
                        }
                    }
                }
                for (int i = 0; i < toUndo.Count; i++)
                {
                    object item = toUndo[i];
                    try
                    {
                        MethodInfo undo = item.GetType().GetMethod("Undo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                        undo?.Invoke(item, null);
                        (item as IDisposable)?.Dispose();
                        purged++;
                    }
                    catch { }
                }
            }
            catch { }
            return purged;
        }

        private static bool IsForeignDetourObject(object obj)
        {
            if (obj == null) return false;
            Type t = obj.GetType();
            PropertyInfo targetProp = t.GetProperty("Target", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (targetProp?.GetValue(obj) is MethodBase mb && mb.Module?.Assembly is Assembly asm)
                return !NuclearModeBoundary.IsWhitelistedAssembly(asm);
            PropertyInfo manipulatorProp = t.GetProperty("Manipulator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (manipulatorProp?.GetValue(obj) is Delegate del && del.Method?.Module?.Assembly is Assembly delAsm)
                return !NuclearModeBoundary.IsWhitelistedAssembly(delAsm);
            return false;
        }

        private static bool IsBodyMutated(MethodBase method)
        {
            if (method == null || method.IsAbstract || method.ContainsGenericParameters || method.Module.Assembly.IsDynamic)
                return false;
            if ((method.GetMethodImplementationFlags() & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL)
                return false;
            try
            {
                byte[] current = RuntimeMethodBodies.ReadCurrent(method);
                byte[] original = RuntimeMethodBodies.Read(method);
                return current != null && original != null && !current.AsSpan().SequenceEqual(original);
            }
            catch { return false; }
        }

        private static Func<Module, int[]> CreateUpdatedTokensReader()
        {
            try
            {
                Assembly core = typeof(object).Assembly;
                Type updater = core.GetType("WaylithClr.MethodBodyUpdater", false);
                Type runtimeModule = core.GetType("System.Reflection.RuntimeModule", false);
                Type qcallModule = core.GetType("System.Runtime.CompilerServices.QCallModule", false);
                Type objHandle = core.GetType("System.Runtime.CompilerServices.ObjectHandleOnStack", false);
                if (updater == null || runtimeModule == null || qcallModule == null || objHandle == null) return null;

                MethodInfo coreCall = updater.GetMethod("GetUpdatedMethodTokensCore", BindingFlags.NonPublic | BindingFlags.Static);
                ConstructorInfo qcallCtor = qcallModule.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { runtimeModule.MakeByRefType() }, null);
                MethodInfo createHandle = objHandle.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                    ?.MakeGenericMethod(typeof(int[]));
                if (coreCall == null || qcallCtor == null || createHandle == null) return null;

                var dm = new DynamicMethod("LihuatReadUpdatedTokens", typeof(int[]), new[] { typeof(Module) },
                    typeof(NuclearHarmonyIlReclaim).Module, true);
                ILGenerator il = dm.GetILGenerator();
                LocalBuilder rmLocal = il.DeclareLocal(runtimeModule);
                LocalBuilder arrLocal = il.DeclareLocal(typeof(int[]));
                Label notRuntime = il.DefineLabel();

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, runtimeModule);
                il.Emit(OpCodes.Stloc, rmLocal);
                il.Emit(OpCodes.Ldloc, rmLocal);
                il.Emit(OpCodes.Brfalse_S, notRuntime);

                il.Emit(OpCodes.Ldloca, rmLocal);
                il.Emit(OpCodes.Newobj, qcallCtor);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldloca, arrLocal);
                il.Emit(OpCodes.Call, createHandle);
                il.Emit(OpCodes.Call, coreCall);
                il.Emit(OpCodes.Ldloc, arrLocal);
                il.Emit(OpCodes.Ret);

                il.MarkLabel(notRuntime);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
                return dm.CreateDelegate<Func<Module, int[]>>();
            }
            catch
            {
                return null;
            }
        }

        private static Func<Module, int, RuntimeMethodHandle> CreateResolveMethodDef()
        {
            try
            {
                Type updater = typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater", false);
                MethodInfo m = updater?.GetMethod("ResolveMethodDef", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null, new[] { typeof(Module), typeof(int) }, null);
                return m?.CreateDelegate<Func<Module, int, RuntimeMethodHandle>>();
            }
            catch { return null; }
        }

        private static Func<RuntimeMethodHandle, MethodBase> CreateGetMethodFromHandle()
        {
            try
            {
                Type updater = typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater", false);
                MethodInfo m = updater?.GetMethod("GetMethodFromHandle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null, new[] { typeof(RuntimeMethodHandle) }, null);
                return m?.CreateDelegate<Func<RuntimeMethodHandle, MethodBase>>();
            }
            catch { return null; }
        }
    }
}
