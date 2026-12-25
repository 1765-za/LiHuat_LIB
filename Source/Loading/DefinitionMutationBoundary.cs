using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static class DefinitionMutationBoundary
    {
        private const int ParallelTypeThreshold = 64;
        private const int MaxChunkTypes = 256;

        private readonly struct TypeChunk
        {
            internal readonly Module Module;
            internal readonly List<Type> Types;
            internal readonly int Start;
            internal readonly int Count;

            internal TypeChunk(Module module, List<Type> types, int start, int count)
            {
                Module = module;
                Types = types;
                Start = start;
                Count = count;
            }
        }

        private struct ChunkResult
        {
            internal List<MethodBase> Matches;
            internal int Unavailable;
        }

        private static readonly MethodInfo setReferenceMethod = AccessTools.Method(typeof(DefinitionArrayWrites), nameof(DefinitionArrayWrites.SetReference));
        private static readonly DispatchMethod rewriteDispatch = new(typeof(DefinitionMutationBoundary), nameof(Rewrite)) { order = 42300 };
        private static readonly sbyte[] singleOperandSize = BuildOperandSizes(false);
        private static readonly sbyte[] extendedOperandSize = BuildOperandSizes(true);

        internal static int ProtectedMethods { get; private set; }
        internal static int UnavailableMethods { get; private set; }
        internal static double TotalScanMs { get; private set; }
        internal static double TotalRegisterMs { get; private set; }
        internal static int LastWorkers { get; private set; }
        internal static int LastChunks { get; private set; }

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
            var scanWatch = Stopwatch.StartNew();
            (List<MethodBase> matches, int unavailable, int workers, int chunkCount) = ScanTypes(types);
            scanWatch.Stop();
            TotalScanMs += scanWatch.Elapsed.TotalMilliseconds;
            LastWorkers = workers;
            LastChunks = chunkCount;
            UnavailableMethods += unavailable;
            if (matches.Count == 0) return;

            var registerWatch = Stopwatch.StartNew();
            for (int i = 0; i < matches.Count; i++)
            {
                MethodBase method = matches[i];
                try { NativeDispatcher.Register(method, transpiler: rewriteDispatch); }
                catch (Exception error) { throw new InvalidOperationException("Definition writer installation failed: " + method.DeclaringType.FullName + "." + method.Name, error); }
                ProtectedMethods++;
            }
            registerWatch.Stop();
            TotalRegisterMs += registerWatch.Elapsed.TotalMilliseconds;
        }

        internal static (List<MethodBase> Matches, int Unavailable, int Workers, int Chunks) ScanTypes(
            IEnumerable<Type> types, int maxWorkersOverride = 0)
        {
            var matches = new List<MethodBase>();
            if (types == null) return (matches, 0, 1, 0);

            Assembly gameAssembly = typeof(Pawn).Assembly;
            Assembly harmonyAssembly = typeof(Harmony).Assembly;
            var assemblyAllowed = new Dictionary<Assembly, bool>();
            var moduleOrder = new List<Module>();
            var typesByModule = new Dictionary<Module, List<Type>>();
            int totalTypes = 0;

            // Filter and group on the calling thread so InfrastructureAssemblies trust observations
            // and module ordering stay deterministic.
            foreach (Type type in types)
            {
                if (type == null || type.ContainsGenericParameters) continue;
                Assembly asm = type.Assembly;
                if (!assemblyAllowed.TryGetValue(asm, out bool allowed))
                {
                    allowed = asm != gameAssembly && asm != harmonyAssembly
                        && !InfrastructureAssemblies.Contains(asm)
                        && !NuclearModeBoundary.IsNeutralized(asm);
                    assemblyAllowed[asm] = allowed;
                }
                if (!allowed) continue;

                Module module = type.Module;
                if (!typesByModule.TryGetValue(module, out List<Type> list))
                {
                    list = new List<Type>();
                    typesByModule[module] = list;
                    moduleOrder.Add(module);
                }
                list.Add(type);
                totalTypes++;
            }

            if (totalTypes == 0) return (matches, 0, 1, 0);

            int configuredMaxWorkers = maxWorkersOverride > 0
                ? maxWorkersOverride
                : Math.Clamp(Environment.ProcessorCount / 2, 2, 12);
            int chunkLimit = moduleOrder.Count == 1 && totalTypes >= ParallelTypeThreshold && configuredMaxWorkers > 1
                ? Math.Max(32, (totalTypes + configuredMaxWorkers - 1) / configuredMaxWorkers)
                : MaxChunkTypes;

            var chunks = new List<TypeChunk>(moduleOrder.Count);
            for (int i = 0; i < moduleOrder.Count; i++)
            {
                Module module = moduleOrder[i];
                List<Type> list = typesByModule[module];
                for (int offset = 0; offset < list.Count; offset += chunkLimit)
                {
                    int count = Math.Min(chunkLimit, list.Count - offset);
                    chunks.Add(new TypeChunk(module, list, offset, count));
                }
            }

            HashSet<MethodBase> providerTargets = SnapshotProviderTargetsSafe();
            var results = new ChunkResult[chunks.Count];
            int workers = totalTypes >= ParallelTypeThreshold && chunks.Count > 1 && configuredMaxWorkers > 1
                ? Math.Min(chunks.Count, configuredMaxWorkers)
                : 1;

            if (workers == 1)
            {
                for (int i = 0; i < chunks.Count; i++)
                    results[i] = ScanChunk(chunks[i], providerTargets);
            }
            else
            {
                // Longest-processing-time-first dynamic work stealing prevents large assemblies
                // from leaving a single-thread tail while keeping final merge order exact.
                var schedule = new int[chunks.Count];
                for (int i = 0; i < schedule.Length; i++) schedule[i] = i;
                Array.Sort(schedule, (a, b) => chunks[b].Count.CompareTo(chunks[a].Count));

                int nextWork = -1;
                ExceptionDispatchInfo firstError = null;
                Parallel.For(0, workers, new ParallelOptions
                {
                    MaxDegreeOfParallelism = workers,
                    TaskScheduler = TaskScheduler.Default
                }, _ =>
                {
                    while (true)
                    {
                        if (Volatile.Read(ref firstError) != null) return;
                        int pos = Interlocked.Increment(ref nextWork);
                        if (pos >= schedule.Length) return;
                        int slot = schedule[pos];
                        try
                        {
                            results[slot] = ScanChunk(chunks[slot], providerTargets);
                        }
                        catch (Exception error)
                        {
                            Interlocked.CompareExchange(ref firstError, ExceptionDispatchInfo.Capture(error), null);
                            return;
                        }
                    }
                });
                firstError?.Throw();
            }

            int unavailable = 0;
            for (int i = 0; i < results.Length; i++)
            {
                unavailable += results[i].Unavailable;
                List<MethodBase> chunkMatches = results[i].Matches;
                if (chunkMatches != null) matches.AddRange(chunkMatches);
            }
            return (matches, unavailable, workers, chunks.Count);
        }

        private static HashSet<MethodBase> SnapshotProviderTargetsSafe()
        {
            try { return Integrations.HarmonyBodyPublication.SnapshotProviderTargets(); }
            catch { return null; }
        }

        private static MethodBody ReadSourceBody(MethodBase method, HashSet<MethodBase> providerTargets)
        {
            MethodBody captured = NativeRuntime.CapturedSourceBody(method);
            if (captured != null) return captured;
            if (providerTargets == null)
                return Integrations.HarmonyBodyPublication.ReadSource(MethodIdentity.Declaration(method));
            if (providerTargets.Count > 0)
            {
                MethodBase declared = MethodIdentity.Declaration(method);
                if (providerTargets.Contains(declared))
                    return Integrations.HarmonyBodyPublication.ReadSource(declared);
                if ((declared.IsGenericMethod || declared.DeclaringType?.IsGenericType == true)
                    && !declared.Module.Assembly.IsDynamic)
                {
                    MethodBase def = declared.Module.ResolveMethod(declared.MetadataToken);
                    if (def != null && providerTargets.Contains(def))
                        return Integrations.HarmonyBodyPublication.ReadSource(declared);
                }
            }
            return method.GetMethodBody();
        }

        private static ChunkResult ScanChunk(in TypeChunk chunk, HashSet<MethodBase> providerTargets)
        {
            using var _ = ScannerSuppressionRegistry.EnterInternalRead();
            var fieldCache = new Dictionary<int, bool>();
            var callCache = new Dictionary<int, bool>();
            List<MethodBase> matches = null;
            int unavailable = 0;
            int end = chunk.Start + chunk.Count;
            Module module = chunk.Module;

            for (int t = chunk.Start; t < end; t++)
            {
                Type type = chunk.Types[t];
                bool? typeHasArrayFields = null;
                MethodInfo[] declaredMethods;
                ConstructorInfo[] declaredCtors;
                ConstructorInfo cctor;
                try
                {
                    declaredMethods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                    declaredCtors = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    cctor = type.TypeInitializer;
                }
                catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error)
                    || (type.Assembly.IsDynamic && (error is NotSupportedException || error is InvalidOperationException)))
                {
                    unavailable++;
                    continue;
                }

                for (int i = 0; i < declaredMethods.Length; i++)
                    InspectMethod(declaredMethods[i], type, module, fieldCache, callCache, providerTargets, ref typeHasArrayFields, ref matches, ref unavailable);
                for (int i = 0; i < declaredCtors.Length; i++)
                    InspectMethod(declaredCtors[i], type, module, fieldCache, callCache, providerTargets, ref typeHasArrayFields, ref matches, ref unavailable);
                if (cctor != null)
                    InspectMethod(cctor, type, module, fieldCache, callCache, providerTargets, ref typeHasArrayFields, ref matches, ref unavailable);
            }

            return new ChunkResult { Matches = matches, Unavailable = unavailable };
        }

        private static void InspectMethod(MethodBase method, Type declaringType, Module module,
            Dictionary<int, bool> fieldCache, Dictionary<int, bool> callCache,
            HashSet<MethodBase> providerTargets, ref bool? typeHasArrayFields,
            ref List<MethodBase> matches, ref int unavailable)
        {
            if (method.IsAbstract || method.ContainsGenericParameters) return;
            try
            {
                MethodBody body = ReadSourceBody(method, providerTargets);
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
            catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error)
                || (declaringType.Assembly.IsDynamic && (error is NotSupportedException || error is InvalidOperationException)))
            { unavailable++; return; }
            (matches ??= new List<MethodBase>()).Add(method);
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
