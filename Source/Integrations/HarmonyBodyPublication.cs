using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Mechanisms;

namespace LihuatLib.Integrations
{
    internal static class HarmonyBodyPublication
    {
        private delegate void InstallBody(MethodBase method, MethodInfo replacement, object body, ref bool keepPin);
        internal static readonly Type Patching = typeof(Harmony).Assembly.GetType("HarmonyLib.MethodBodyPatching", true);
        private static readonly Type definition = typeof(Harmony).Assembly.GetType("MonoMod.Utils.DynamicMethodDefinition", true);
        internal static readonly MethodInfo Installer = AccessTools.DeclaredMethod(Patching, "Install",
            new[] { typeof(MethodBase), typeof(MethodInfo), definition, typeof(bool).MakeByRefType() });
        internal static readonly MethodInfo Rebuilder = AccessTools.DeclaredMethod(Patching, "Rebuild", new[] { typeof(MethodBase) });
        internal static readonly MethodInfo SourceReader = AccessTools.DeclaredMethod(Patching, "GetMethodBody", new[] { typeof(MethodBase) });
        internal static readonly MethodInfo DefaultDetour = AccessTools.DeclaredMethod(typeof(Harmony).Assembly.GetType("HarmonyLib.PatchTools", true),
            "DetourMethodDefault", new[] { typeof(MethodBase), typeof(MethodBase) });
        internal static readonly object ProtocolLock = AccessTools.PropertyGetter(Patching, "ProtocolLock").Invoke(null, null);
        private static readonly PropertyInfo targetsProperty = Patching.GetProperty("Targets", BindingFlags.Static | BindingFlags.NonPublic);
        internal static readonly Func<MethodBase, bool> IsProviderTarget =
            AccessTools.DeclaredMethod(Patching, "IsProviderTarget").CreateDelegate<Func<MethodBase, bool>>();
        internal static readonly Func<MethodBase, MethodBase> Declared =
            AccessTools.DeclaredMethod(Patching, "Declared").CreateDelegate<Func<MethodBase, MethodBase>>();
        internal static readonly Func<MethodBase, MethodBase> FamilyOwner =
            AccessTools.DeclaredMethod(Patching, "FamilyOwner").CreateDelegate<Func<MethodBase, MethodBase>>();
        internal static readonly Action<MethodBase> Rebuild = Rebuilder.CreateDelegate<Action<MethodBase>>();
        internal static readonly Func<MethodBase, MethodBody> ReadSource = SourceReader.CreateDelegate<Func<MethodBase, MethodBody>>();
        private static readonly Func<MethodBase, bool, bool> prepare =
            AccessTools.DeclaredMethod(Patching, "Prepare").CreateDelegate<Func<MethodBase, bool, bool>>();
        private static readonly Action<MethodBase> unpin =
            AccessTools.DeclaredMethod(Patching, "Release").CreateDelegate<Action<MethodBase>>();
        private static readonly InstallBody install = CreateInstaller();
        private static readonly Func<MethodBase, PatchInfo> sharedPatchInfo = AccessTools.DeclaredMethod(
            typeof(Harmony).Assembly.GetType("HarmonyLib.HarmonySharedState", true), "GetPatchInfo", new[] { typeof(MethodBase) })
            .CreateDelegate<Func<MethodBase, PatchInfo>>();
        private static readonly MethodInfo updateWrapperMethod = AccessTools.DeclaredMethod(
            typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions", true), "UpdateWrapper", new[] { typeof(MethodBase), typeof(PatchInfo) });
        private static readonly Func<MethodBase, PatchInfo, MethodInfo> updateWrapper =
            updateWrapperMethod.CreateDelegate<Func<MethodBase, PatchInfo, MethodInfo>>();
        private static readonly Action<MethodBase, MethodBase> detour =
            IndependentIl.Clone(DefaultDetour).CreateDelegate<Action<MethodBase, MethodBase>>();
        [ThreadStatic] private static MethodBase authorizedTarget;
        [ThreadStatic] private static MethodInfo authorizedReplacement;
        [ThreadStatic] private static (bool Active, MethodBase Target, Assembly Requester) publication;

        internal static bool AuthorizedDefault(MethodBase method, MethodBase replacement) =>
            authorizedTarget != null && Equals(authorizedTarget, Declared(method)) && ReferenceEquals(replacement, authorizedReplacement);

        internal static HashSet<MethodBase> SnapshotProviderTargets()
        {
            if (targetsProperty == null) return null;
            try
            {
                lock (ProtocolLock)
                {
                    if (targetsProperty.GetValue(null) is not Dictionary<MethodBase, bool> targets)
                        return null;
                    var snapshot = new HashSet<MethodBase>();
                    foreach (var pair in targets)
                    {
                        if (pair.Value && pair.Key != null) snapshot.Add(pair.Key);
                    }
                    return snapshot;
                }
            }
            catch
            {
                return null;
            }
        }

        // MethodBodyPatching.Rebuild always looks up Declared(method) in HarmonySharedState, so inherited views must update directly.
        internal static bool RebuildView(MethodBase view)
        {
            if (view == null) return false;
            MethodBase declared = Declared(view);
            if (Equals(view, declared))
            {
                if (Harmony.GetPatchInfo(declared) == null) return false;
                Rebuild(declared);
                return true;
            }
            lock (ProtocolLock)
            {
                PatchInfo info = sharedPatchInfo(view);
                if (info == null) return false;
                updateWrapper(view, info);
                return true;
            }
        }

        private static InstallBody CreateInstaller()
        {
            var bridge = new DynamicMethod("InstallHarmonyBody", typeof(void),
                new[] { typeof(MethodBase), typeof(MethodInfo), typeof(object), typeof(bool).MakeByRefType() },
                typeof(HarmonyBodyPublication).Module, true);
            ILGenerator il = bridge.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Castclass, definition);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Call, Installer);
            il.Emit(OpCodes.Ret);
            return bridge.CreateDelegate<InstallBody>();
        }

        internal static Assembly PublicationCaller(MethodBase target, StackFrame[] frames, int index, Assembly caller)
        {
            // Only the synchronous handoff from MethodBodyPatching.Install to RuntimeILPatching.Install
            // represents the original request (covering chained installer wrappers and trusted null
            // requesters such as LihuatLib, Traveler, HarmonyMod, or the host).
            var current = publication;
            if (!current.Active || target == null || index < 1 || index + 1 >= frames.Length
                || !Equals(Declared(target), current.Target)) return caller;
            bool inProviderInstall = false;
            for (int i = 0; i < index; i++)
            {
                if (HarmonyPatchOwnership.IsProviderInstall(frames[i].GetMethod()))
                {
                    inProviderInstall = true;
                    break;
                }
            }
            if (!inProviderInstall) return caller;
            for (int i = index + 1; i < frames.Length; i++)
            {
                MethodBase frameMethod = frames[i].GetMethod();
                if (Equals(frameMethod, Installer)) return current.Requester;
                if (frameMethod?.DeclaringType == typeof(HarmonyBodyPublication)
                    || Equals(frameMethod, updateWrapperMethod)) return caller;
            }
            return caller;
        }

        internal static void InstallRegistered(MethodBase method, MethodInfo replacement, object body, ref bool keepPin, bool authorizeDefault)
        {
            bool track = ScannerSuppressionRegistry.TryResolveHarmonyRequester(method, out Assembly requester);
            var previous = publication;
            publication = track && IsProviderTarget(method)
                ? (true, Declared(method), requester) : default;
            try { Install(method, replacement, body, ref keepPin, authorizeDefault); }
            finally { publication = previous; }
        }

        internal static void Install(MethodBase method, MethodInfo replacement, object body, ref bool keepPin, bool authorizeDefault)
        {
            if (!authorizeDefault || IsProviderTarget(method))
            {
                install(method, replacement, body, ref keepPin);
                return;
            }

            MethodBase previousTarget = authorizedTarget;
            MethodInfo previousReplacement = authorizedReplacement;
            bool pin = keepPin;
            authorizedTarget = Declared(method);
            authorizedReplacement = replacement;
            try { ExecutableWriteProtection.Run(() => install(method, replacement, body, ref pin)); }
            finally
            {
                authorizedTarget = previousTarget;
                authorizedReplacement = previousReplacement;
                keepPin = pin;
            }
        }

        internal static void InstallGuardedReverse(MethodBase method, MethodInfo replacement, ref bool keepPin)
        {
            lock (ProtocolLock)
            {
                bool provider = IsProviderTarget(method);
                MethodBase detached = provider ? HarmonyPatchOwnership.DetachProvider(method) : null;
                if (provider) unpin(method);
                try
                {
                    MethodBase previousTarget = authorizedTarget;
                    MethodInfo previousReplacement = authorizedReplacement;
                    authorizedTarget = Declared(method);
                    authorizedReplacement = replacement;
                    try { ExecutableWriteProtection.Run(() => detour(method, replacement)); }
                    finally
                    {
                        authorizedTarget = previousTarget;
                        authorizedReplacement = previousReplacement;
                    }
                    keepPin = true;
                }
                catch (Exception failure)
                {
                    try
                    {
                        if (provider) prepare(method, true);
                        if (detached != null) Rebuild(detached);
                    }
                    catch (Exception rollback) { throw new AggregateException("Harmony reverse publication and rollback failed.", failure, rollback); }
                    throw;
                }
            }
        }
    }
}
