using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;
using LihuatLib.Dispatching;

namespace LihuatLib.Mechanisms
{
    public static class HediffMutationGuard
    {
        private static readonly HashSet<Assembly> examined = new HashSet<Assembly>();
        private static readonly Queue<MethodInfo> pending = new Queue<MethodInfo>();
        private static readonly List<MethodInfo> deferredInstalls = new List<MethodInfo>();
        private static readonly HashSet<MethodInfo> selected = new();
        private static readonly LifeIlReader reader = new LifeIlReader();
        private static readonly Dictionary<Module, (Dictionary<int, byte> Methods, Dictionary<int, byte> Fields)> rawScanCaches = new();
        private static readonly Dictionary<MethodInfo, MethodInfo> calls = new Dictionary<MethodInfo, MethodInfo>();
        private static readonly FieldInfo listField = AccessTools.Field(typeof(HediffSet), "hediffs");
        private static readonly MethodInfo replace = AccessTools.Method(typeof(PinnedHediffs), nameof(PinnedHediffs.ReplaceList));
        private static readonly List<string> installFailures = new();
        private static volatile bool changed;
        private static bool active;
        public static int Installed { get; private set; }
        public static int Pending => pending.Count;
        public static int Rejected { get; private set; }
        public static int InstallFailureCount { get; private set; }
        internal static IReadOnlyList<string> InstallFailures => installFailures;

        private static void RecordInstallFailure(MethodInfo method, Exception error)
        {
            Rejected++;
            InstallFailureCount++;
            string reason = (error?.GetType().Name ?? "Error") + ": " + (error?.Message ?? "");
            string detail = "HediffMutationGuard: " + (method?.DeclaringType?.FullName ?? "<method>") + "." + (method?.Name ?? "?")
                + " (" + reason + ")";
            if (installFailures.Count < 32) installFailures.Add(detail);
            Core.LibraryPreparation.RecordInstallFailure("HediffMutationGuard", method, reason);
            Log.Warning("[LihuatLib.Hediff] Protection was not installed: " + detail);
        }

        static HediffMutationGuard()
        {
            foreach (string name in new[] { "Remove", "RemoveAt", "Clear", "RemoveAll", "RemoveRange", "set_Item" })
            {
                MethodInfo method = AccessTools.Method(typeof(List<Hediff>), name);
                calls[method] = AccessTools.Method(typeof(PinnedHediffs), name == "set_Item" ? "ReplaceItem" : name);
            }
            AppDomain.CurrentDomain.AssemblyLoad += (_, __) => changed = true;
        }
        private static bool Related(Type type) => typeof(Thing).IsAssignableFrom(type) || typeof(Hediff).IsAssignableFrom(type)
            || type == typeof(HediffSet) || type == typeof(Pawn_HealthTracker) || type == typeof(List<Hediff>) || type == typeof(List<ThingComp>);

        private static bool MatchesExternalScope(MethodInfo method)
        {
            Type type = method?.DeclaringType;
            if (type == null || type.IsValueType || !LifeResourceEvidence.IsCustom(type)) return false;
            if (method.IsAbstract || PatchProvenance.IsReplacement(method)) return false;
            if (Related(type) || Related(method.ReturnType)) return true;
            foreach (ParameterInfo parameter in method.GetParameters())
                if (Related(parameter.ParameterType)) return true;
            return false;
        }

        internal static bool MethodNeedsGuardReadOnly(MethodInfo method, LifeIlReader localReader)
        {
            if (method == null || method.IsAbstract || PatchProvenance.IsReplacement(method)) return false;
            byte[] rawIl = localReader.ReadBody(method);
            if (rawIl == null || rawIl.Length == 0) return false;
            List<CodeInstruction> code = LifeIlReader.Decode(method, rawIl);
            if (code == null) return true;
            bool insertion = method.Module.Assembly != typeof(Pawn).Assembly;
            for (int i = 0; i < code.Count; i++)
                if (Replacement(code[i], insertion) != null) return true;
            return false;
        }

        internal static void ScanAssemblySynchronously(Assembly assembly)
        {
            if (assembly == null || assembly.IsDynamic || InfrastructureAssemblies.Contains(assembly)
                || NuclearModeBoundary.IsNeutralized(assembly)
                || assembly == typeof(Pawn).Assembly) return;
            if (!Configuration.HighMechanismPolicy.ScannedProtection || !LibraryCapabilities.Has(LibraryCapability.HediffProtection))
                return;
            examined.Add(assembly);
            Type[] types = StartupMetadataIndex.Types(assembly);
            var localReader = new LifeIlReader();
            for (int t = 0; t < types.Length; t++)
            {
                Type type = types[t];
                if (type == null || type.IsValueType || !LifeResourceEvidence.IsCustom(type)) continue;
                foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(type))
                {
                    if (method.IsAbstract || PatchProvenance.IsReplacement(method) || !selected.Add(method)) continue;
                    try
                    {
                        byte[] rawIl = localReader.ReadBody(method);
                        if (rawIl == null || rawIl.Length == 0 || CanPruneRawIl(method, rawIl, insertion: true)) continue;
                        List<CodeInstruction> code = LifeIlReader.Decode(method, rawIl);
                        if (code == null || !code.Any(line => Replacement(line, insertion: true) != null)) continue;
                        Install(method);
                    }
                    catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error))
                    {
                        Rejected++;
                        LifeDiscoveryMetadata.Report(method, error);
                    }
                    catch (Exception error) { RecordInstallFailure(method, error); }
                }
            }
        }

        internal static void Discover()
        {
            if (!Configuration.HighMechanismPolicy.ScannedProtection) return;
            if (!LibraryCapabilities.Has(LibraryCapability.HediffProtection)) return;
            if (active && !changed) return;
            active = true; changed = false;
            LifeCallGraphRepository callGraph = LifeAnalysisCoordinator.Shared?.CallGraph;
            if (callGraph != null)
            {
                foreach (MethodInfo target in calls.Keys)
                {
                    foreach (LifeCallEdge edge in callGraph.Callers(target))
                    {
                        MethodInfo method = edge.Caller;
                        if (method.Module.Assembly != typeof(Pawn).Assembly && !InfrastructureAssemblies.Contains(method.Module.Assembly)
                            && !NuclearModeBoundary.IsNeutralized(method.Module.Assembly)
                            && MatchesExternalScope(method) && selected.Add(method))
                            pending.Enqueue(method);
                    }
                }
            }
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic || !examined.Add(assembly) || InfrastructureAssemblies.Contains(assembly)
                    || NuclearModeBoundary.IsNeutralized(assembly)) continue;
                if (assembly == typeof(Pawn).Assembly)
                {
                    foreach (Type type in new[] { typeof(HediffSet), typeof(Pawn_HealthTracker) })
                    {
                        foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(type))
                            if (!method.IsAbstract && !PatchProvenance.IsReplacement(method) && selected.Add(method))
                                pending.Enqueue(method);
                    }
                    continue;
                }
                NativePeModule peModule = null;
                bool fastPruned = callGraph != null
                    && callGraph.Find(assembly) is LifeCallGraphAssembly graph && !graph.Limited
                    && NativePePrescan.TryGetVerifiedModuleCached(assembly, out peModule) && !peModule.Limited;
                Dictionary<int, bool> stfldCache = fastPruned ? new Dictionary<int, bool>() : null;
                Module manifest = fastPruned ? assembly.ManifestModule : null;
                Type[] types = StartupMetadataIndex.Types(assembly);
                foreach (Type type in types)
                {
                    if (type == null || type.IsValueType || !LifeResourceEvidence.IsCustom(type)) continue;
                    bool typeRelated = Related(type);
                    foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(type))
                    {
                        if (method.IsAbstract || PatchProvenance.IsReplacement(method)) continue;
                        if (!typeRelated && !Related(method.ReturnType) && !method.GetParameters().Any(p => Related(p.ParameterType))) continue;
                        if (selected.Contains(method)) continue;
                        if (fastPruned)
                        {
                            if (!LifeIlReader.HasMetadataBody(method)) continue;
                            if (method.Module != manifest || RuntimeDynamicVerification.IsMethodMutated(method)
                                || !peModule.TryGetMethod(method.MetadataToken, out PeMethodRecord rec)
                                || (rec.Flags & (uint)PeMethodFlags.InvalidIl) != 0)
                            {
                                if (selected.Add(method)) pending.Enqueue(method);
                                continue;
                            }
                            if ((rec.Flags & (uint)PeMethodFlags.HasStore) == 0) continue;
                            if (!NativePePrescan.TryReadIlBody(manifest, method.MetadataToken, out byte[] rawIl)
                                || LifeIlReader.ContainsStfldToken(rawIl, manifest, method, listField, stfldCache))
                            {
                                if (selected.Add(method)) pending.Enqueue(method);
                            }
                            continue;
                        }
                        if (selected.Add(method)) pending.Enqueue(method);
                    }
                }
            }
        }
        internal static void DiscoverCallers()
        {
            if (!Configuration.HighMechanismPolicy.ScannedProtection || !LibraryCapabilities.Has(LibraryCapability.HediffProtection) || LifeAnalysisCoordinator.Shared == null) return;
            foreach (MethodInfo target in PawnCollectionCalls.Methods)
                foreach (LifeCallEdge edge in LifeAnalysisCoordinator.Shared.CallGraph.Callers(target))
                {
                    MethodInfo method = edge.Caller;
                    if (method.Module.Assembly != typeof(Pawn).Assembly && !InfrastructureAssemblies.Contains(method.Module.Assembly)
                        && !NuclearModeBoundary.IsNeutralized(method.Module.Assembly)
                        && !PatchProvenance.IsReplacement(method) && selected.Add(method)) pending.Enqueue(method);
                }
        }
        internal static void Update() => Update(false);
        internal static void Update(bool startup)
        {
            if (!Configuration.HighMechanismPolicy.ScannedProtection) return;
            if (!active) return;
            if (changed) Discover();
            if (pending.Count == 0 && deferredInstalls.Count == 0) return;
            bool batch = startup && LibraryMod.UseDualNative;
            long budgetMs = batch ? 40 : startup ? 12 : 3;
            int maxItems = startup ? int.MaxValue : 24;
            var watch = Stopwatch.StartNew();
            if (batch)
            {
                for (int i = 0; i < maxItems && pending.Count > 0 && watch.ElapsedMilliseconds < budgetMs; i++)
                {
                    MethodInfo method = pending.Dequeue();
                    try
                    {
                        bool insertion = method.Module.Assembly != typeof(Pawn).Assembly;
                        byte[] rawIl = reader.ReadBody(method);
                        if (rawIl == null || rawIl.Length == 0 || CanPruneRawIl(method, rawIl, insertion)) continue;
                        List<CodeInstruction> code = LifeIlReader.Decode(method, rawIl);
                        if (code == null || !code.Any(line => Replacement(line, insertion) != null)) continue;
                        deferredInstalls.Add(method);
                    }
                    catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error))
                    {
                        Rejected++;
                        LifeDiscoveryMetadata.Report(method, error);
                    }
                    catch (Exception error) { RecordInstallFailure(method, error); }
                }
                if (pending.Count == 0) rawScanCaches.Clear();
                if (deferredInstalls.Count > 0 && (pending.Count == 0 || deferredInstalls.Count >= 256))
                    FlushDeferredInstalls();
                return;
            }
            if (deferredInstalls.Count > 0) FlushDeferredInstalls();
            using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
            {
                for (int i = 0; i < maxItems && pending.Count > 0 && watch.ElapsedMilliseconds < budgetMs; i++)
                {
                    MethodInfo method = pending.Dequeue();
                    List<CodeInstruction> code;
                    bool insertion = method.Module.Assembly != typeof(Pawn).Assembly;
                    try { code = reader.Read(method); }
                    catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error))
                    {
                        Rejected++;
                        LifeDiscoveryMetadata.Report(method, error);
                        continue;
                    }
                    catch (Exception error)
                    {
                        RecordInstallFailure(method, error);
                        continue;
                    }
                    if (code == null || !code.Any(line => Replacement(line, insertion) != null)) continue;
                    Install(method);
                }
                scope.Commit();
            }
        }
        internal static void FlushDeferredInstalls()
        {
            if (pending.Count == 0 && rawScanCaches.Count > 0) rawScanCaches.Clear();
            if (deferredInstalls.Count == 0) return;
            MethodInfo[] batch = deferredInstalls.ToArray();
            deferredInstalls.Clear();
            using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
            {
                for (int i = 0; i < batch.Length; i++) Install(batch[i]);
                scope.Commit();
            }
        }
        private static void Install(MethodInfo method)
        {
            try
            {
                Action recovered = Core.LibraryPreparation.BeginInstallRetry(nameof(HediffMutationGuard), method);
                NativeDispatcher.Register(method, transpiler: new DispatchMethod(typeof(HediffMutationGuard), nameof(Transpile)) { priority = int.MinValue, order = 200 });
                Installed++;
                if (NativeIlGuards.InInstallScope)
                    NativeIlGuards.OnDeferredFailure(method, error => { Installed--; RecordInstallFailure(method, error); });
                NativeIlGuards.OnScopeCommitted(recovered);
            }
            catch (Exception error) { RecordInstallFailure(method, error); }
        }
        // Token cache flags: 0 = uninteresting, 1 = call match, 2 = insertion match, 4 = resolution failure.
        private static bool CanPruneRawIl(MethodInfo method, byte[] body, bool insertion)
        {
            Module module = method.Module;
            Type[] typeArgs = method.DeclaringType?.IsGenericType == true ? method.DeclaringType.GetGenericArguments() : null;
            Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
            bool genericContext = typeArgs != null || methodArgs != null;
            if (!rawScanCaches.TryGetValue(module, out var cache))
            {
                cache = (new Dictionary<int, byte>(), new Dictionary<int, byte>());
                rawScanCaches[module] = cache;
            }
            sbyte[] singleSizes = LifeIlReader.SingleOperandSizes;
            sbyte[] extSizes = LifeIlReader.ExtendedOperandSizes;
            int pos = 0;
            while (pos < body.Length)
            {
                byte op = body[pos++];
                if (op == 0xFE)
                {
                    if (pos >= body.Length) return false;
                    byte ext = body[pos++];
                    if (ext == 0x06 || ext == 0x07)
                    {
                        if (pos + 4 > body.Length) return false;
                        int token = BitConverter.ToInt32(body, pos);
                        pos += 4;
                        byte flags = ClassifyMethodToken(module, token, genericContext, typeArgs, methodArgs, cache.Methods);
                        if ((flags & 4) != 0 || insertion && (flags & 2) != 0) return false;
                        continue;
                    }
                    sbyte extSize = extSizes[ext];
                    if (extSize < 0 || pos + extSize > body.Length) return false;
                    pos += extSize;
                    continue;
                }
                if (op == 0x7D)
                {
                    if (pos + 4 > body.Length) return false;
                    int token = BitConverter.ToInt32(body, pos);
                    pos += 4;
                    byte flags = ClassifyFieldToken(module, token, genericContext, typeArgs, methodArgs, cache.Fields);
                    if (flags != 0) return false;
                    continue;
                }
                if (op == 0x28 || op == 0x6F)
                {
                    if (pos + 4 > body.Length) return false;
                    int token = BitConverter.ToInt32(body, pos);
                    pos += 4;
                    byte flags = ClassifyMethodToken(module, token, genericContext, typeArgs, methodArgs, cache.Methods);
                    if ((flags & 5) != 0 || insertion && (flags & 2) != 0) return false;
                    continue;
                }
                sbyte size = singleSizes[op];
                if (size == -1)
                {
                    if (pos + 4 > body.Length) return false;
                    int count = BitConverter.ToInt32(body, pos);
                    pos += 4;
                    if (count < 0 || (long)count * 4 > body.Length - pos) return false;
                    pos += count * 4;
                }
                else if (size < 0 || pos + size > body.Length) return false;
                else pos += size;
            }
            return true;
        }

        private static byte ClassifyMethodToken(Module module, int token, bool genericContext,
            Type[] typeArgs, Type[] methodArgs, Dictionary<int, byte> cache)
        {
            if (!genericContext && cache.TryGetValue(token, out byte cached)) return cached;
            byte flags = 0;
            try
            {
                if (module.ResolveMethod(token, typeArgs, methodArgs) is MethodInfo resolved)
                {
                    if (calls.ContainsKey(resolved)) flags |= 1;
                    if (PawnCollectionCalls.Replacement(resolved) != null) flags |= 2;
                }
            }
            catch { flags = 4; }
            if (!genericContext) cache[token] = flags;
            return flags;
        }

        private static byte ClassifyFieldToken(Module module, int token, bool genericContext,
            Type[] typeArgs, Type[] methodArgs, Dictionary<int, byte> cache)
        {
            if (!genericContext && cache.TryGetValue(token, out byte cached)) return cached;
            byte flags = 0;
            try
            {
                if (Equals(module.ResolveField(token, typeArgs, methodArgs), listField)) flags = 1;
            }
            catch { flags = 4; }
            if (!genericContext) cache[token] = flags;
            return flags;
        }

        private static MethodInfo Replacement(CodeInstruction line, bool insertion)
        {
            if (insertion && line.operand is MethodInfo insertionCall && (line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt
                || line.opcode == OpCodes.Ldftn || line.opcode == OpCodes.Ldvirtftn)
                && PawnCollectionCalls.Replacement(insertionCall) is MethodInfo admission) return admission;
            if ((line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt) && line.operand is MethodInfo method
                && calls.TryGetValue(method, out MethodInfo replacement)) return replacement;
            return line.opcode == OpCodes.Stfld && Equals(line.operand, listField) ? replace : null;
        }
        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            bool insertion = __originalMethod.Module.Assembly != typeof(Pawn).Assembly;
            foreach (CodeInstruction line in instructions)
            {
                MethodInfo replacement = Replacement(line, insertion);
                if (replacement != null)
                {
                    bool pointer = line.opcode == OpCodes.Ldftn || line.opcode == OpCodes.Ldvirtftn;
                    if (line.opcode == OpCodes.Ldvirtftn)
                    {
                        var check = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PawnCollectionCalls), nameof(PawnCollectionCalls.RequireReceiver)));
                        check.labels.AddRange(line.labels); line.labels.Clear();
                        check.blocks.AddRange(line.blocks); line.blocks.Clear();
                        yield return check;
                    }
                    line.opcode = pointer ? OpCodes.Ldftn : OpCodes.Call; line.operand = replacement;
                }
                yield return line;
            }
        }
    }
}
