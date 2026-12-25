using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Threading;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using LihuatLib.Mechanisms;

namespace LihuatLib.Core
{
    public static class InfrastructureAssemblies
    {
        internal sealed class TrustObservation
        {
            private Dictionary<Assembly, bool> observed;
            internal bool Inconsistent { get; private set; }
            internal IReadOnlyDictionary<Assembly, bool> Observed => observed == null
                ? ReadOnlyDictionary<Assembly, bool>.Empty : observed;
            internal void Record(Assembly assembly, bool trusted)
            {
                if (assembly == null) return;
                observed ??= new Dictionary<Assembly, bool>();
                ref bool previous = ref CollectionsMarshal.GetValueRefOrAddDefault(observed, assembly, out bool found);
                if (!found) previous = trusted;
                else if (previous != trusted) Inconsistent = true;
            }
        }

        internal readonly struct ObservationScope : System.IDisposable
        {
            private readonly TrustObservation previous;
            internal ObservationScope(TrustObservation next)
            {
                previous = observation;
                observation = next;
            }
            public void Dispose() => observation = previous;
        }

        private sealed class Membership
        {
            internal readonly HashSet<Assembly> Published;
            internal readonly HashSet<Assembly> Pending;
            internal readonly Assembly[] PublishedList;
            internal readonly Module[] PublishedModules;
            internal readonly Module[] PendingModules;
            internal readonly string Key;

            internal Membership(HashSet<Assembly> published, HashSet<Assembly> pending, string key)
            {
                Published = published;
                Pending = pending;
                PublishedList = published.ToArray();
                PublishedModules = CollectModules(published);
                PendingModules = pending != null ? CollectModules(pending) : null;
                Key = key;
            }

            private static Module[] CollectModules(HashSet<Assembly> source)
            {
                var modules = new List<Module>(source.Count);
                foreach (Assembly asm in source)
                {
                    if (asm == null) continue;
                    Module manifest = asm.ManifestModule;
                    if (manifest != null && !modules.Contains(manifest)) modules.Add(manifest);
                    try
                    {
                        Module[] all = asm.GetModules(false);
                        for (int i = 0; i < all.Length; i++)
                            if (all[i] != null && !modules.Contains(all[i])) modules.Add(all[i]);
                    }
                    catch { }
                }
                return modules.ToArray();
            }
        }

        [System.ThreadStatic] private static TrustObservation observation;
        private static readonly HashSet<Assembly> assemblies = new HashSet<Assembly> { typeof(InfrastructureAssemblies).Assembly };
        private static int registrationDepth;
        private static string policyKey = ComputePolicyKey();
        private static Membership membership = new(new HashSet<Assembly>(assemblies), null, policyKey);
        internal static string PolicyKey
        {
            get
            {
                Membership view = Volatile.Read(ref membership);
                if (view.Pending == null) return view.Key;
                lock (assemblies) return policyKey;
            }
        }
        internal static string ObservedPolicyKey => Volatile.Read(ref policyKey);
        internal static Assembly[] Snapshot() { lock (assemblies) return assemblies.ToArray(); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Register(Assembly assembly)
        {
            if (assembly == null) throw new System.ArgumentNullException(nameof(assembly));
            MethodBase caller = new StackFrame(1, false).GetMethod();
            if (caller is MethodInfo replacement) caller = HarmonyLib.Harmony.GetOriginalMethod(replacement);
            Assembly callerAssembly = caller?.DeclaringType?.Assembly;
            bool nativeReady = NativeEntryBackend.Initialized;
            object publication = nativeReady ? Integrations.HarmonyBodyPublication.ProtocolLock : assemblies;
            lock (publication)
            lock (assemblies)
            {
                if (assemblies.Contains(assembly)) return;
                bool trusted = caller is MethodInfo method && CodePublicationAuthority.Callback(method)
                    || caller is ConstructorInfo && callerAssembly != null && assemblies.Contains(callerAssembly)
                    || caller != null && PatchProvenance.ReplacesInfrastructure(caller);
                if (!trusted && (LibraryCapabilities.Frozen || callerAssembly != assembly || assembly.IsDynamic))
                    throw new System.InvalidOperationException("Infrastructure registration requires a startup consumer declaration.");
                registrationDepth++;
                try
                {
                    assemblies.Add(assembly);
                    PublishPending();
                    policyKey = ComputePolicyKey();
                    if (nativeReady) PatchIntegrity.RegisterInfrastructure(assembly);
                    InfrastructureMethodProtection.Register(assembly);
                }
                catch { assemblies.Remove(assembly); policyKey = ComputePolicyKey(); throw; }
                finally
                {
                    if (--registrationDepth == 0)
                    {
                        Volatile.Write(ref membership, new Membership(new HashSet<Assembly>(assemblies), null, policyKey));
                        ScannerSuppressionPolicy.InvalidateTypeCache();
                    }
                    else PublishPending();
                }
            }
        }

        private static void PublishPending()
        {
            Volatile.Write(ref membership, new Membership(membership.Published, new HashSet<Assembly>(assemblies), membership.Key));
            ScannerSuppressionPolicy.InvalidateTypeCache();
        }

        internal static ObservationScope Observe(TrustObservation collector) => new(collector);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool ContainsUnobserved(Assembly assembly) => ContainsCore(assembly);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool ContainsModuleUnobserved(Module module)
        {
            if (module == null) return false;
            Membership current = Volatile.Read(ref membership);
            Module[] published = current.PublishedModules;
            for (int i = 0; i < published.Length; i++)
                if (ReferenceEquals(published[i], module)) return true;
            return current.PendingModules != null && ContainsPendingModule(current, module);
        }

        private static bool ContainsPendingModule(Membership current, Module module)
        {
            Module[] pending = current.PendingModules;
            if (pending == null) return false;
            for (int i = 0; i < pending.Length; i++)
                if (ReferenceEquals(pending[i], module)) return ConfirmPending(module.Assembly);
            return false;
        }

        public static bool Contains(Assembly assembly)
        {
            bool result = ContainsCore(assembly);
            TrustObservation collector = observation;
            if (collector != null && assembly != null) collector.Record(assembly, result);
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ContainsCore(Assembly assembly)
        {
            if (assembly == null) return false;
            Membership current = Volatile.Read(ref membership);
            Assembly[] list = current.PublishedList;
            if (list.Length <= 8)
            {
                for (int i = 0; i < list.Length; i++)
                    if (ReferenceEquals(list[i], assembly)) return true;
            }
            else if (current.Published.Contains(assembly))
            {
                return true;
            }
            return current.Pending != null && current.Pending.Contains(assembly) && ConfirmPending(assembly);
        }

        private static bool ConfirmPending(Assembly assembly)
        {
            // Protection setup can query its own pending registration.
            lock (assemblies) return assemblies.Contains(assembly);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool IsCaller(Assembly observed, Assembly required = null)
        {
            if (required == null ? ContainsUnobserved(observed) : observed == required) return true;
            MethodBase source = PatchProvenance.InfrastructureSource(new StackFrame(2, false).GetMethod());
            return source != null && (required == null || source.Module.Assembly == required);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static Assembly ResolveInfrastructureCaller(Assembly observed)
        {
            if (ContainsUnobserved(observed)) return observed;
            MethodBase source = PatchProvenance.InfrastructureSource(new StackFrame(2, false).GetMethod());
            return source?.Module.Assembly;
        }

        private static string ComputePolicyKey()
        {
            // Trust membership affects discovery; referenced module content is validated by each analysis artifact.
            string value = string.Join("\n", assemblies.Select(assembly => assembly.FullName).OrderBy(identity => identity, System.StringComparer.Ordinal));
            using (var hash = SHA256.Create())
                return System.BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", string.Empty);
        }
    }
}
