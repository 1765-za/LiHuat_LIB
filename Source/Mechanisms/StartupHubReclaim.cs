using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Configuration;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Audits and reclaims critical CoreCLR / Harmony / MonoMod runtime hubs if a foreign loader
    /// patched them before library protection armed, without triggering IL emission during reclaim.
    /// </summary>
    internal static class StartupHubReclaim
    {
        private static bool pinned;
        internal static int ReclaimedCount { get; private set; }
        internal static int PinnedCount { get; private set; }

        internal static void ReclaimCriticalHubs()
        {
            if (!HighMechanismPolicy.NativeProtection || !NativeEntryBackend.Initialized) return;
            using var internalRead = ScannerSuppressionRegistry.EnterInternalRead();
            List<MethodBase> hubs = CollectCriticalHubs();
            if (hubs.Count == 0) return;

            Assembly harmonyAsm = typeof(Harmony).Assembly;
            object protocolLock = harmonyAsm.GetType("HarmonyLib.MethodBodyPatching", false)
                ?.GetProperty("ProtocolLock", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(null) ?? new object();
            Type sharedStateType = harmonyAsm.GetType("HarmonyLib.HarmonySharedState", false);
            IDictionary sharedState = sharedStateType?.GetField("state", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IDictionary;
            MethodInfo getPatchInfo = sharedStateType?.GetMethod("GetPatchInfo", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(MethodBase) }, null);
            IDictionary detours = harmonyAsm.GetType("HarmonyLib.PatchTools", false)
                ?.GetField("detours", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IDictionary;
            Type coreDetour = harmonyAsm.GetType("MonoMod.Core.ICoreDetourBase", false);
            PropertyInfo isAppliedProp = coreDetour?.GetProperty("IsApplied");
            MethodInfo undoMethod = coreDetour?.GetMethod("Undo");

            RuntimeProviderHandles provider = TryBindRuntimeProvider();
            IDictionary relatedDetours = TryGetRelatedDetours(harmonyAsm);
            var hubSet = new HashSet<MethodBase>(hubs);
            var viewsByDeclared = BuildSharedStateViewMap(sharedState, detours, hubSet);

            foreach (MethodBase hub in hubs)
            {
                PatchIntegrity.RegisterProtectedHub(hub);
                bool reclaimedBareFactory = ReclaimFactoryDetoursForHub(hub, relatedDetours);
                if (reclaimedBareFactory)
                {
                    ReclaimedCount++;
                    Log.Warning("[LihuatLib.Startup] Reclaimed pre-existing managed detour on runtime hub: "
                        + (hub.DeclaringType?.FullName ?? "<global>") + "." + hub.Name);
                }
                if (NativeIlGuards.Contains(hub)) continue;

                List<MethodBase> views = viewsByDeclared.TryGetValue(hub, out List<MethodBase> found)
                    ? found : new List<MethodBase> { hub };

                HashSet<Assembly> foreignHarmonyOffenders = CollectForeignHarmonyOffenders(views, getPatchInfo);
                bool hasForeignHarmony = foreignHarmonyOffenders != null && foreignHarmonyOffenders.Count > 0;
                bool hasDetour = HasAnyDetour(views, detours, isAppliedProp, out bool hasActiveDetour);
                bool hasProvider = provider != null && provider.HasTarget(hub);
                bool bodyMutated = IsMethodBodyMutated(hub);
                if (!hasForeignHarmony && !hasDetour && !hasProvider && !bodyMutated) continue;

                try
                {
                    ReclaimSingleHub(hub, views, protocolLock, sharedState, detours, isAppliedProp, undoMethod, provider);
                    ReclaimedCount++;
                    // Only attribute tamper violations when a live mutation was confirmed on this hub AND attribution
                    // maps unambiguously to a single foreign assembly; never apply collateral strikes across multiple mods.
                    if (hasForeignHarmony && foreignHarmonyOffenders.Count == 1 && (hasActiveDetour || hasProvider || bodyMutated))
                    {
                        foreach (Assembly offender in foreignHarmonyOffenders)
                            ScannerSuppressionRegistry.RecordViolation(offender, TamperKind.ProtectedHubTamper, hub, "PreBootstrapHubTamper");
                    }
                    Log.Warning("[LihuatLib.Startup] Reclaimed pre-existing runtime hub mutation: "
                        + (hub.DeclaringType?.FullName ?? "<global>") + "." + hub.Name
                        + " (harmony=" + hasForeignHarmony + " offenders=" + (foreignHarmonyOffenders?.Count ?? 0)
                        + " detour=" + hasDetour + " activeDetour=" + hasActiveDetour
                        + " provider=" + hasProvider + " body=" + bodyMutated + ")");
                }
                catch (Exception error)
                {
                    Log.Warning("[LihuatLib.Startup] Hub reclaim skipped for "
                        + (hub.DeclaringType?.FullName ?? "<global>") + "." + hub.Name
                        + ": " + error.GetType().Name + ": " + error.Message);
                }
            }
        }

        internal static void PinProtectedHubs()
        {
            if (pinned || !HighMechanismPolicy.NativeProtection || !NativeEntryBackend.Initialized) return;
            pinned = true;
            var targets = new List<MethodInfo>();
            var seen = new HashSet<MethodInfo>();
            void AddPin(MethodInfo method)
            {
                if (method == null) return;
                MethodInfo def = NativeIlGuards.Definition(method);
                if (def == null || !seen.Add(def)) return;
                PatchIntegrity.RegisterProtectedHub(def);
                if (NativeIlGuards.Contains(def) || !CanRetain(def)) return;
                targets.Add(def);
            }

            // Pin Harmony.Unpatch overloads and FieldInfo.SetValue(object, object) to neutralize bare native detours.
            foreach (MethodInfo method in typeof(Harmony).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (method.Name == nameof(Harmony.Unpatch)) AddPin(method);

            AddPin(typeof(FieldInfo).GetMethod(nameof(FieldInfo.SetValue), BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(object), typeof(object) }, null));
            Type rtField = typeof(FieldInfo).Assembly.GetType("System.Reflection.RtFieldInfo", false);
            if (rtField != null)
            {
                foreach (MethodInfo method in rtField.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    if (method.Name is "SetValue" or "SetValueDirect") AddPin(method);
            }

            Type updater = typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater", false);
            if (updater != null)
            {
                foreach (MethodInfo method in updater.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    if (method.Name == "ReplaceMethodBody") AddPin(method);
            }

            if (targets.Count == 0) return;
            try
            {
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                using var scope = NativeIlGuards.InstallScope(isolateFailures: true);
                PinnedCount += NativeIlGuards.RetainEntries(targets);
                scope.Commit();
            }
            catch (Exception error)
            {
                Log.Warning("[LihuatLib.Startup] Protected hub pinning completed with fallback: "
                    + error.GetType().Name + ": " + error.Message);
            }
        }

        private static void ReclaimSingleHub(MethodBase hub, List<MethodBase> views, object protocolLock,
            IDictionary sharedState, IDictionary detours, PropertyInfo isAppliedProp, MethodInfo undoMethod,
            RuntimeProviderHandles provider)
        {
            lock (protocolLock)
            {
                if (sharedState != null)
                {
                    lock (sharedState)
                    {
                        for (int i = 0; i < views.Count; i++)
                            if (sharedState.Contains(views[i])) sharedState.Remove(views[i]);
                    }
                }
                if (provider != null && provider.HasTarget(hub))
                {
                    try { provider.Rebuild(hub); }
                    catch { }
                }
                if (detours != null)
                {
                    lock (detours)
                    {
                        for (int i = 0; i < views.Count; i++)
                        {
                            MethodBase view = views[i];
                            object detour = detours.Contains(view) ? detours[view] : null;
                            if (detour == null) continue;
                            try
                            {
                                if (isAppliedProp != null && undoMethod != null && (bool)isAppliedProp.GetValue(detour))
                                    undoMethod.Invoke(detour, null);
                            }
                            catch { }
                            detours.Remove(view);
                            try { (detour as IDisposable)?.Dispose(); }
                            catch { }
                        }
                    }
                }
                if (IsMethodBodyMutated(hub))
                {
                    ExecutableWriteProtection.Run(() => RuntimeMethodBodies.Revert(hub));
                }
            }
        }

        private static HashSet<Assembly> CollectForeignHarmonyOffenders(List<MethodBase> views, MethodInfo getPatchInfo)
        {
            if (getPatchInfo == null) return null;
            HashSet<Assembly> offenders = null;
            for (int i = 0; i < views.Count; i++)
            {
                if (getPatchInfo.Invoke(null, new object[] { views[i] }) is not PatchInfo info) continue;
                CollectForeign(info.prefixes, ref offenders);
                CollectForeign(info.postfixes, ref offenders);
                CollectForeign(info.transpilers, ref offenders);
                CollectForeign(info.finalizers, ref offenders);
                CollectForeign(info.innerprefixes, ref offenders);
                CollectForeign(info.innerpostfixes, ref offenders);
                CollectForeign(info.innerfinalizers, ref offenders);
            }
            return offenders;
        }

        private static void CollectForeign(Patch[] patches, ref HashSet<Assembly> offenders)
        {
            if (patches == null || patches.Length == 0) return;
            for (int i = 0; i < patches.Length; i++)
            {
                Assembly owner = patches[i]?.PatchMethod?.Module?.Assembly;
                if (owner == null || owner.IsDynamic) continue;
                if (!InfrastructureAssemblies.ContainsUnobserved(owner) && owner != typeof(Harmony).Assembly)
                    (offenders ??= new HashSet<Assembly>()).Add(owner);
            }
        }

        private static bool HasAnyDetour(List<MethodBase> views, IDictionary detours, PropertyInfo isAppliedProp, out bool hasActiveDetour)
        {
            hasActiveDetour = false;
            if (detours == null) return false;
            bool found = false;
            lock (detours)
            {
                for (int i = 0; i < views.Count; i++)
                {
                    MethodBase view = views[i];
                    if (!detours.Contains(view)) continue;
                    found = true;
                    object detour = detours[view];
                    if (detour == null) continue;
                    try
                    {
                        if (isAppliedProp != null && isAppliedProp.GetValue(detour) is bool applied && applied)
                            hasActiveDetour = true;
                    }
                    catch { }
                }
            }
            return found;
        }

        private static bool IsMethodBodyMutated(MethodBase method)
        {
            if (!RuntimeMethodBodies.Supported || !CanInspectBody(method)) return false;
            try
            {
                byte[] current = RuntimeMethodBodies.ReadCurrent(method);
                byte[] original = RuntimeMethodBodies.Read(method);
                return current != null && original != null && !current.AsSpan().SequenceEqual(original);
            }
            catch { return false; }
        }

        private static bool CanInspectBody(MethodBase method)
            => method != null && !method.IsAbstract && !method.ContainsGenericParameters
                && !method.Module.Assembly.IsDynamic
                && (method.GetMethodImplementationFlags() & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.IL;

        private static bool CanRetain(MethodInfo method)
            => CanInspectBody(method) && !method.IsGenericMethod && method.DeclaringType?.IsGenericType != true;

        private static Dictionary<MethodBase, List<MethodBase>> BuildSharedStateViewMap(
            IDictionary sharedState, IDictionary detours, HashSet<MethodBase> hubSet)
        {
            var map = new Dictionary<MethodBase, List<MethodBase>>();
            void Collect(IDictionary source)
            {
                if (source == null) return;
                object[] keys;
                lock (source)
                {
                    keys = new object[source.Count];
                    source.Keys.CopyTo(keys, 0);
                }
                for (int i = 0; i < keys.Length; i++)
                {
                    if (keys[i] is not MethodBase view) continue;
                    MethodBase declared = MethodIdentity.Declaration(view);
                    if (declared == null || !hubSet.Contains(declared)) continue;
                    if (!map.TryGetValue(declared, out List<MethodBase> list))
                        map.Add(declared, list = new List<MethodBase> { declared });
                    if (!list.Contains(view)) list.Add(view);
                }
            }
            Collect(sharedState);
            Collect(detours);
            return map;
        }

        private static List<MethodBase> CollectCriticalHubs()
        {
            var result = new List<MethodBase>();
            var seen = new HashSet<MethodBase>();
            void Add(MethodBase raw)
            {
                if (raw == null || raw.IsAbstract) return;
                MethodBase key = MethodIdentity.Declaration(raw);
                if (key != null && !key.IsAbstract && seen.Add(key)) result.Add(key);
            }

            foreach (MethodInfo method in OwnedEmissionBoundary.EmitterMethods()) Add(method);
            foreach (MethodInfo method in typeof(DynamicMethod).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (method.Name is nameof(DynamicMethod.GetILGenerator) or nameof(DynamicMethod.GetDynamicILInfo)
                    or nameof(DynamicMethod.CreateDelegate) or nameof(DynamicMethod.Invoke)) Add(method);
            foreach (MethodInfo method in typeof(DynamicILInfo).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (method.Name is nameof(DynamicILInfo.SetCode) or nameof(DynamicILInfo.GetTokenFor)) Add(method);

            Type updater = typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater", false);
            if (updater != null)
            {
                foreach (MethodInfo method in updater.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    if (method.Name is "ReplaceMethodBody" or "ReplaceMethodBodies" or "ReplaceMethodBodiesCore" or "Revert"
                        or "TryGetCurrentMethodBody" or "TryGetDefaultMethodBody")
                        Add(method);
            }

            Assembly coreLib = typeof(object).Assembly;
            Type runtimeMethod = coreLib.GetType("System.Reflection.RuntimeMethodInfo", false);
            if (runtimeMethod != null)
            {
                Add(runtimeMethod.GetMethod(nameof(MethodBase.GetMethodBody),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null));
                Add(AccessTools.DeclaredMethod(runtimeMethod, nameof(MethodInfo.Invoke)));
            }
            Type runtimeCtor = coreLib.GetType("System.Reflection.RuntimeConstructorInfo", false);
            if (runtimeCtor != null)
            {
                Add(runtimeCtor.GetMethod(nameof(MethodBase.GetMethodBody),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null));
            }
            Add(AccessTools.Method(typeof(Delegate), "CreateDelegateInternal"));
            Add(typeof(System.Runtime.CompilerServices.RuntimeHelpers).GetMethod(
                nameof(System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor),
                BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, null,
                new[] { typeof(RuntimeTypeHandle) }, null));

            Type modLoadingHooks = AccessTools.TypeByName("UnityStubs.ModLoadingHooks");
            if (modLoadingHooks != null)
                Add(AccessTools.DeclaredMethod(modLoadingHooks, "RunAfterAssembliesLoaded"));
            // Do not register Verse.* loading lifecycle methods (CreateModClasses / LoadModXML / CallAll) as protected hubs:
            // ModConstructionBoundary and DefinitionLoadBoundary already guard their execution via NativeIlGuards while
            // preserving Harmony patch admission for LoadingInitializationCallbacks.BeforeXml (e.g. RimUnity/Nivarian)
            // and benign loading-progress mods.

            Assembly harmonyAsm = typeof(Harmony).Assembly;
            Type patchFunctions = harmonyAsm.GetType("HarmonyLib.PatchFunctions", false);
            if (patchFunctions != null)
            {
                foreach (MethodInfo method in patchFunctions.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    if (method.Name is "UpdateWrapper" or "ReversePatch") Add(method);
            }
            Type patchTools = harmonyAsm.GetType("HarmonyLib.PatchTools", false);
            if (patchTools != null)
            {
                foreach (MethodInfo method in patchTools.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    if (method.Name is "DetourMethodDefault" or "DetourMethod") Add(method);
            }
            Type bodyPatching = harmonyAsm.GetType("HarmonyLib.MethodBodyPatching", false);
            if (bodyPatching != null)
            {
                foreach (MethodInfo method in bodyPatching.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    if (method.Name is "Install" or "Rebuild" or "GetMethodBody") Add(method);
            }
            Add(AccessTools.Method(typeof(PatchProcessor), nameof(PatchProcessor.Patch)));
            Add(AccessTools.Method(typeof(PatchClassProcessor), nameof(PatchClassProcessor.Patch)));
            foreach (MethodInfo method in typeof(Harmony).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (method.Name == nameof(Harmony.Unpatch)) Add(method);

            Type winSys = harmonyAsm.GetType("MonoMod.Core.Platforms.Systems.WindowsSystem", false);
            if (winSys != null) Add(AccessTools.DeclaredMethod(winSys, "PatchData"));
            Type platformTriple = harmonyAsm.GetType("MonoMod.Core.Platforms.PlatformTriple", false);
            if (platformTriple != null)
            {
                foreach (MethodInfo method in platformTriple.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    if (method.Name is "CreateNativeDetour" or "CreateSimpleDetour" or "GetNativeMethodBody") Add(method);
            }
            Type detourFactory = harmonyAsm.GetType("MonoMod.Core.Platforms.PlatformTripleDetourFactory", false);
            if (detourFactory != null)
            {
                foreach (MethodInfo method in detourFactory.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    if (method.Name is "CreateDetour" or "CreateOrdinaryDetour" or "CreateAsyncDetour" or "CreateNativeDetour") Add(method);
            }
            Type dmdType = harmonyAsm.GetType("MonoMod.Utils.DynamicMethodDefinition", false);
            if (dmdType != null)
            {
                foreach (MethodInfo method in dmdType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    if (method.Name == "Generate") Add(method);
            }

            Add(typeof(FieldInfo).GetMethod(nameof(FieldInfo.SetValue), BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(object), typeof(object) }, null));
            Type rtField = typeof(FieldInfo).Assembly.GetType("System.Reflection.RtFieldInfo", false);
            if (rtField != null)
            {
                foreach (MethodInfo method in rtField.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    if (method.Name is "SetValue" or "SetValueDirect" or "GetValue") Add(method);
            }
            Add(AccessTools.Method(typeof(System.Runtime.InteropServices.Marshal), nameof(System.Runtime.InteropServices.Marshal.Copy),
                new[] { typeof(byte[]), typeof(int), typeof(IntPtr), typeof(int) }));

            Type alcType = typeof(System.Runtime.Loader.AssemblyLoadContext);
            Add(alcType.GetMethod("InternalLoad", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null,
                new[] { typeof(ReadOnlySpan<byte>), typeof(ReadOnlySpan<byte>) }, null));
            Add(alcType.GetMethod("InternalLoadFromPath", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null,
                new[] { typeof(string) }, null));
            Add(alcType.GetMethod("LoadFromInMemoryModule", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly, null,
                new[] { typeof(IntPtr) }, null));

            return result;
        }

        private sealed class RuntimeProviderHandles
        {
            private readonly IDictionary targets;
            private readonly Func<MethodBase, RuntimeMethodHandle> definitionHandle;
            internal readonly Action<MethodBase> Rebuild;

            internal RuntimeProviderHandles(IDictionary targets, Func<MethodBase, RuntimeMethodHandle> definitionHandle, Action<MethodBase> rebuild)
            {
                this.targets = targets;
                this.definitionHandle = definitionHandle;
                Rebuild = rebuild;
            }

            internal bool HasTarget(MethodBase original) => targets != null && targets.Contains(definitionHandle(original));
        }

        private static IDictionary TryGetRelatedDetours(Assembly harmonyAsm)
        {
            try
            {
                Type factoryType = harmonyAsm.GetType("MonoMod.Core.DetourFactory", false);
                object current = factoryType?.GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                if (current == null) return null;
                FieldInfo field = current.GetType().GetField("relatedDetours", BindingFlags.Instance | BindingFlags.NonPublic);
                return field?.GetValue(current) as IDictionary;
            }
            catch { return null; }
        }

        private static bool ReclaimFactoryDetoursForHub(MethodBase hub, IDictionary relatedDetours)
        {
            if (relatedDetours == null || hub == null) return false;
            bool reclaimed = false;
            try
            {
                var matchingKeys = new List<object>();
                foreach (DictionaryEntry entry in relatedDetours)
                {
                    if (entry.Key is MethodBase key && Equals(MethodIdentity.Declaration(key), hub))
                        matchingKeys.Add(entry.Key);
                }
                for (int i = 0; i < matchingKeys.Count; i++)
                {
                    object bag = relatedDetours[matchingKeys[i]];
                    if (bag == null) continue;
                    FieldInfo listField = bag.GetType().GetField("RelatedDetours", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (listField?.GetValue(bag) is not IEnumerable list) continue;
                    var boxes = new List<object>();
                    foreach (object box in list) if (box != null) boxes.Add(box);
                    for (int j = 0; j < boxes.Count; j++)
                    {
                        object box = boxes[j];
                        Type boxType = box.GetType();
                        FieldInfo dstField = boxType.GetField("OrigDstMethod", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                            ?? boxType.GetField("RealDstMethod", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodBase dst = dstField?.GetValue(box) as MethodBase;
                        Assembly dstAsm = dst?.Module?.Assembly;
                        if (dstAsm != null && (InfrastructureAssemblies.ContainsUnobserved(dstAsm) || dstAsm == typeof(Harmony).Assembly))
                            continue;
                        PropertyInfo appliedProp = boxType.GetProperty("IsApplied", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo undo = boxType.GetMethod("Undo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        bool stateKnown = false;
                        bool isApplied = false;
                        if (appliedProp != null)
                        {
                            try
                            {
                                if (appliedProp.GetValue(box) is bool flag)
                                {
                                    isApplied = flag;
                                    stateKnown = true;
                                }
                            }
                            catch { stateKnown = false; }
                        }
                        if (!stateKnown) continue;
                        if (isApplied && undo != null)
                        {
                            ExecutableWriteProtection.Run(() => undo.Invoke(box, null));
                            reclaimed = true;
                            // Only record a tamper violation after confirming and undoing an actually applied foreign detour
                            // owned by a concrete non-dynamic external assembly (never for stale/unapplied boxes).
                            if (dstAsm != null && !dstAsm.IsDynamic)
                                ScannerSuppressionRegistry.RecordViolation(dstAsm, TamperKind.InfrastructureDetour, hub, "PreBootstrapDetour");
                        }
                        else if (!isApplied && box is IDisposable disposable)
                        {
                            // Confirmed unapplied residual box: dispose cleanly without counting as an active reclaim or penalizing.
                            ExecutableWriteProtection.Run(disposable.Dispose);
                        }
                    }
                }
            }
            catch { }
            return reclaimed;
        }

        private static RuntimeProviderHandles TryBindRuntimeProvider()
        {
            try
            {
                Assembly assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "HarmonyMod.RuntimeIL");
                if (assembly == null) return null;
                Type provider = assembly.GetType("HarmonyMod.RuntimeILProvider", false);
                Type patching = assembly.GetType("HarmonyMod.RuntimeILPatching", false);
                Type updater = typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater", false);
                if (provider == null || patching == null || updater == null) return null;
                var targets = AccessTools.DeclaredField(patching, "targets")?.GetValue(null) as IDictionary;
                MethodInfo getDef = AccessTools.DeclaredMethod(updater, "GetDefinitionHandle", new[] { typeof(MethodBase) });
                MethodInfo rebuild = AccessTools.DeclaredMethod(provider, "Rebuild", new[] { typeof(MethodBase) });
                if (targets == null || getDef == null || rebuild == null) return null;
                return new RuntimeProviderHandles(targets,
                    getDef.CreateDelegate<Func<MethodBase, RuntimeMethodHandle>>(),
                    rebuild.CreateDelegate<Action<MethodBase>>());
            }
            catch { return null; }
        }
    }
}
