using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.StarBlood;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class GeneratedMethodCatalogue
    {
        internal sealed class Policy
        {
            internal readonly FieldInfo[] Fields;
            internal readonly bool Authority;
            internal readonly bool Indirect;
            internal readonly bool Collections;
            internal bool EntryRequired => Fields.Length != 0 || Authority || Indirect;
            internal bool Required => EntryRequired || Collections;
            internal Policy(FieldInfo[] fields, bool authority, bool indirect, bool collections)
            { Fields = fields; Authority = authority; Indirect = indirect; Collections = collections; }
        }

        private const int NonRequiredCacheSize = 1024;
        private const int NonRequiredCacheMask = NonRequiredCacheSize - 1;
        private static readonly ConditionalWeakTable<MethodInfo, Policy> policies = new();
        private static readonly ConditionalWeakTable<Assembly, Eligibility> assemblies = new();
        // Lock-free direct-mapped negative cache of non-generated MethodInfo entries confirmed to require
        // no DynamicWritePolicy wrapper; atomically replaced on Invalidate().
        private static MethodInfo[] nonRequiredMethods = new MethodInfo[NonRequiredCacheSize];
        private sealed class Eligibility
        {
            internal readonly bool Generated;
            internal Eligibility(Assembly assembly) => Generated = assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location)
                || OriginalGameMetadata.IsReplica(assembly.ManifestModule);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGet(MethodInfo method, out Policy policy, bool generated = false, bool definition = false)
        {
            policy = null;
            if (!DynamicWriteCatalogue.Ready || DynamicWriteCatalogue.Building || method == null || method is DynamicMethod) return false;
            MethodInfo[] cache = null;
            int slot = 0;
            if (!generated && !definition)
            {
                cache = Volatile.Read(ref nonRequiredMethods);
                slot = RuntimeHelpers.GetHashCode(method) & NonRequiredCacheMask;
                if (ReferenceEquals(cache[slot], method)) return false;
            }
            return TryGetSlow(method, out policy, generated, definition, cache, slot);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryGetSlow(MethodInfo method, out Policy policy, bool generated, bool definition, MethodInfo[] cache, int slot)
        {
            policy = null;
            MethodInfo declared = MethodIdentity.Declaration(method);
            Assembly asm = declared.Module.Assembly;
            if (!generated && !(declared.ReturnType.IsByRef && LifeResourceEvidence.IsCustom(declared.DeclaringType))
                && UnsafeFieldMetadata.Resolve(declared) == null && !UnsafeFieldMetadata.SensitiveCall(declared)
                && !LifeRetirementGuard.RequiresFieldPolicy(asm)
                && !assemblies.GetValue(asm, static assembly => new Eligibility(assembly)).Generated)
            {
                if (cache != null) cache[slot] = method;
                return false;
            }
            if (declared.IsAbstract || declared.ContainsGenericParameters && !definition || GeneratedIntegrity.Owns(declared)
                || PatchProvenance.ReplacesInfrastructure(declared))
            {
                if (cache != null) cache[slot] = method;
                return false;
            }
            bool previous = DynamicWriteCatalogue.Building;
            DynamicWriteCatalogue.Building = true;
            try
            {
                policy = policies.GetValue(declared, Analyze);
                if (!policy.Required && cache != null) cache[slot] = method;
                return policy.Required;
            }
            finally { DynamicWriteCatalogue.Building = previous; }
        }

        internal static bool GuardedDirectWrite(FieldInfo field)
        {
            field = OriginalGameMetadata.Definition(field);
            return DynamicWriteCatalogue.Vital(field) || PublicApiFields.IsProtectedOwnedField(field)
                || PawnRuntimeComponents.IsRoot(field)
                || field.DeclaringType == typeof(HediffSet) && field.Name == nameof(HediffSet.pawn)
                || MarshalAccessBoundary.IsProtectedListField(field);
        }

        internal static bool Sensitive(FieldInfo field)
        {
            field = OriginalGameMetadata.Definition(field);
            return GuardedDirectWrite(field)
                || Loading.DefinitionLoadBoundary.Registry != null && Loading.DefinitionStructure.Sensitive(field);
        }
        internal static void Invalidate()
        {
            policies.Clear();
            Volatile.Write(ref nonRequiredMethods, new MethodInfo[NonRequiredCacheSize]);
        }

        private static Policy Analyze(MethodInfo root)
        {
            if (OriginalGameMetadata.IsReplica(root.Module) && ReverseLifecycle.Destructive(root))
                return new Policy(Array.Empty<FieldInfo>(), false, true, false);
            var fields = new HashSet<FieldInfo>();
            var visited = new HashSet<MethodInfo>();
            var pending = new Stack<MethodInfo>();
            pending.Push(root);
            bool authority = false, indirect = false, collections = false;
            while (pending.Count != 0)
            {
                MethodInfo method = pending.Pop();
                if (!visited.Add(method) || method.IsAbstract) continue;
                FieldInfo accessor = UnsafeFieldMetadata.Resolve(method);
                if (accessor != null && Sensitive(accessor)) fields.Add(accessor);
                else if (UnsafeFieldMetadata.SensitiveCall(method)) authority = true;
                MethodBody body = NativeRuntime.SourceBody(method);
                if (body == null) continue;
                List<CodeInstruction> lines = LifeIlReader.Decode(method, CilRewrite.ReadSource(method, body));
                if (lines == null) throw new BadImageFormatException("Generated method body could not be decoded: " + method);
                foreach (CodeInstruction line in lines)
                {
                    if ((line.opcode == OpCodes.Stfld || line.opcode == OpCodes.Stsfld
                        || (line.opcode == OpCodes.Ldflda || line.opcode == OpCodes.Ldsflda)
                            && (DynamicWriteCatalogue.AddressResult(method.ReturnType) || line.operand is FieldInfo owned && PublicApiFields.IsProtectedOwnedField(owned)))
                        && line.operand is FieldInfo field && Sensitive(field))
                        fields.Add(field);
                    if (line.operand is not MethodBase called || line.opcode != OpCodes.Call && line.opcode != OpCodes.Callvirt
                        && line.opcode != OpCodes.Newobj && line.opcode != OpCodes.Ldftn) continue;
                    authority |= RuntimeAuthorityCalls.Changes(called);
                    indirect |= called is MethodInfo raw && (ObjectAddressCalls.Replacement(raw) != null || MarshalAccessBoundary.Replacement(raw) != null);
                    collections |= called is MethodInfo collection && PawnCollectionCalls.Known(collection);
                    if (called is MethodInfo helper && (helper.Module.Assembly == root.Module.Assembly
                        || FieldReferenceConsumer.Special(helper))) pending.Push(helper);
                }
                indirect |= IndirectFieldMutation.Writes(lines, Sensitive);
            }
            return new Policy(fields.ToArray(), authority, indirect, collections);
        }
    }
}
