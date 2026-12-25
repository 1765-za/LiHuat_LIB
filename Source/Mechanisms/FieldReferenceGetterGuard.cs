using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using LihuatLib.StarBlood;
using LihuatLib.Dispatching;

namespace LihuatLib.Mechanisms
{
    internal static class FieldReferenceGetterGuard
    {
        internal readonly struct CallTokenInfo
        {
            internal readonly bool Interesting;
            internal readonly bool RegistryInsert;
            internal readonly bool RegistryTouch;
            internal readonly bool Failed;
            internal CallTokenInfo(bool interesting, bool registryInsert, bool registryTouch, bool failed)
            {
                Interesting = interesting;
                RegistryInsert = registryInsert;
                RegistryTouch = registryTouch;
                Failed = failed;
            }
        }

        internal readonly struct FieldTokenInfo
        {
            internal readonly bool GuardedDirectWrite;
            internal readonly bool Sensitive;
            internal readonly bool RegistryType;
            internal readonly bool Failed;
            internal FieldTokenInfo(bool guardedDirectWrite, bool sensitive, bool registryType, bool failed)
            {
                GuardedDirectWrite = guardedDirectWrite;
                Sensitive = sensitive;
                RegistryType = registryType;
                Failed = failed;
            }
        }

        private const uint RelevantPeFlags = (uint)(PeMethodFlags.HasCall | PeMethodFlags.HasDelegateLoad
            | PeMethodFlags.HasStore | PeMethodFlags.HasFieldAddress | PeMethodFlags.InvalidIl | PeMethodFlags.EdgesTruncated);
        private const uint StoreOrAddressPeFlags = (uint)(PeMethodFlags.HasStore | PeMethodFlags.HasFieldAddress
            | PeMethodFlags.InvalidIl | PeMethodFlags.EdgesTruncated);
        private static readonly Dictionary<MethodInfo, string> installed = new();
        private static readonly DispatchMethod rewrite = new(AccessTools.Method(typeof(FieldReferenceGetterGuard), nameof(Rewrite)))
        { priority = int.MinValue, order = 100 };

        internal static bool CanSkipInPreScan(MethodInfo method, LifeIlReader reader, string policyKey,
            NativePeModule peModule, Dictionary<int, CallTokenInfo> callTokenCache,
            Dictionary<int, FieldTokenInfo> fieldTokenCache, HashSet<MethodBase> harmonyPatched)
        {
            method = NativeIlGuards.Definition(method);
            if (NuclearModeBoundary.IsNeutralized(method.Module.Assembly)) return true;
            bool registered = installed.TryGetValue(method, out string readyPolicy);
            if (readyPolicy == policyKey || !LifeIlReader.HasMetadataBody(method)) return true;
            if (registered || DynamicWriteCatalogue.AddressResult(method.ReturnType)) return false;
            if (peModule != null && CanPruneWithNativePe(method, peModule, callTokenCache, harmonyPatched))
                return true;
            byte[] metadata = reader.ReadBody(method);
            if (metadata == null || metadata.Length == 0) return false;
            return CanPruneRawIl(method, metadata, callTokenCache, fieldTokenCache);
        }

        internal static bool DiscoverWithReader(MethodInfo method, LifeIlReader reader, string policyKey,
            NativePeModule peModule = null,
            Dictionary<int, CallTokenInfo> callTokenCache = null,
            HashSet<MethodBase> harmonyPatched = null,
            Dictionary<int, FieldTokenInfo> fieldTokenCache = null,
            bool skipPreScan = false,
            Dictionary<long, (object Member, Exception Error)> memberCache = null)
        {
            method = NativeIlGuards.Definition(method);
            if (NuclearModeBoundary.IsNeutralized(method.Module.Assembly)) return true;
            bool registered = installed.TryGetValue(method, out string readyPolicy);
            if (readyPolicy == policyKey || !LifeIlReader.HasMetadataBody(method)) return true;
            bool returned = DynamicWriteCatalogue.AddressResult(method.ReturnType);
            if (!skipPreScan && !registered && !returned && peModule != null
                && CanPruneWithNativePe(method, peModule, callTokenCache, harmonyPatched))
                return true;
            byte[] metadata = reader.ReadBody(method);
            if (metadata == null || metadata.Length == 0)
            {
                if (method.IsStatic && method.IsDefined(typeof(UnsafeAccessorAttribute), false) && method.GetMethodBody() == null)
                    return true;
                LifeDiscoveryMetadata.Report(method, "No managed method body was available for field reference analysis.");
                return false;
            }
            if (!skipPreScan && !registered && !returned && CanPruneRawIl(method, metadata, callTokenCache, fieldTokenCache))
                return true;
            var code = FieldReferenceConsumer.Read(method, metadata, out bool complete, memberCache);
            if (registered && !complete) return false;
            bool reads = code != null && FieldReferenceReads.HasRead(code);
            bool addresses = code != null && code.Any(line => line.opcode == OpCodes.Call
                && line.operand is MethodInfo called
                && (ObjectAddressCalls.Replacement(called) != null || MarshalAccessBoundary.Replacement(called) != null));
            bool fieldMutation = FieldReferenceConsumer.HasProtectedFieldMutation(method, code);
            bool registryMutation = MapRegistryMutation.RequiresGuard(method, code);
            if (!registered && !returned && !reads && !addresses && !fieldMutation && !registryMutation && !FieldReferenceConsumer.Required(method, code)) return complete;
            if (!registered && !reads && !addresses && !fieldMutation && !registryMutation
                && (!GeneratedMethodCatalogue.TryGet(method, out var policy, true, true) || !policy.Required)) return complete;
            bool retained = NativeIlGuards.Contains(method);
            try
            {
                Action recovered = Core.LibraryPreparation.BeginInstallRetry(nameof(FieldReferenceGetterGuard), method);
                if (registered) NativeDispatcher.Refresh(method);
                else
                {
                    if (!GenericMethodIdentity.Applies(method))
                    {
                        if (NativeIlGuards.InInstallScope)
                        {
                            IntPtr address = CoreClrEntryAddress.Code(method);
                            NativeIlGuards.RegisterDeferredRetain(method, address, Marshal.ReadInt64(address));
                        }
                        else NativeIlGuards.RetainEntries(new[] { method });
                    }
                    NativeDispatcher.Register(method, transpiler: rewrite);
                }
                string previousPolicy = readyPolicy;
                installed[method] = complete ? policyKey : null;
                if (NativeIlGuards.InInstallScope)
                {
                    NativeIlGuards.OnDeferredFailure(method, error =>
                    {
                        if (registered) installed[method] = previousPolicy;
                        else installed.Remove(method);
                        LifeRetirementGuard.FieldInstallFailed(nameof(FieldReferenceGetterGuard), method, error);
                    });
                }
                if (complete) NativeIlGuards.OnScopeCommitted(recovered);
            }
            catch (Exception failure)
            {
                try
                {
                    if (!retained && !GenericMethodIdentity.Applies(method)) NativeIlGuards.ReleaseRetained(method);
                }
                catch (Exception rollback)
                {
                    LifeRetirementGuard.FieldInstallFailed(nameof(FieldReferenceGetterGuard), method,
                        new AggregateException("Field reference protection and rollback failed.", failure, rollback));
                    return false;
                }
                LifeRetirementGuard.FieldInstallFailed(nameof(FieldReferenceGetterGuard), method, failure);
                return false;
            }
            return complete;
        }

        private static bool CanPruneWithNativePe(MethodInfo method, NativePeModule peModule,
            Dictionary<int, CallTokenInfo> callTokenCache, HashSet<MethodBase> harmonyPatched)
        {
            if (peModule.Limited) return false;
            Module manifest = method.Module;
            if (manifest != method.Module.Assembly.ManifestModule) return false;
            if (harmonyPatched != null && harmonyPatched.Contains(method)) return false;
            if (RuntimeDynamicVerification.IsMethodMutated(method)) return false;
            if (!peModule.TryGetMethod(method.MetadataToken, out PeMethodRecord rec) || rec.IlSize == 0) return false;
            if ((rec.Flags & RelevantPeFlags) == 0) return true;
            if ((rec.Flags & StoreOrAddressPeFlags) != 0) return false;
            if (method.IsGenericMethod || method.DeclaringType?.IsGenericType == true) return false;
            if (rec.EdgeCount == 0) return false;
            uint end = rec.EdgeStart + rec.EdgeCount;
            bool hasRegistryInsert = false;
            bool hasRegistryTouch = false;
            for (uint e = rec.EdgeStart; e < end; e++)
            {
                int token = unchecked((int)peModule.Edges[e].TargetToken);
                if (callTokenCache == null || !callTokenCache.TryGetValue(token, out CallTokenInfo info))
                {
                    info = ClassifyCallToken(manifest, token);
                    if (callTokenCache != null) callTokenCache[token] = info;
                }
                if (info.Interesting || info.Failed) return false;
                hasRegistryInsert |= info.RegistryInsert;
                hasRegistryTouch |= info.RegistryTouch;
            }
            if (hasRegistryInsert && (hasRegistryTouch || MapRegistryMutation.TouchesRegistrySignature(method))) return false;
            return true;
        }

        private static bool CanPruneRawIl(MethodInfo method, byte[] body,
            Dictionary<int, CallTokenInfo> callTokenCache, Dictionary<int, FieldTokenInfo> fieldTokenCache)
        {
            if (body == null || body.Length == 0) return false;
            Module module = method.Module;
            Type[] typeArgs = method.DeclaringType?.IsGenericType == true ? method.DeclaringType.GetGenericArguments() : null;
            Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
            bool genericContext = typeArgs != null || methodArgs != null;
            sbyte[] singleSizes = LifeIlReader.SingleOperandSizes;
            sbyte[] extSizes = LifeIlReader.ExtendedOperandSizes;
            bool hasRegistryInsert = false;
            bool hasRegistryTouch = false;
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
                        CallTokenInfo info = ResolveCallToken(module, token, genericContext, typeArgs, methodArgs, callTokenCache);
                        if (info.Failed) return false;
                        if (ext == 0x06 && info.Interesting) return false;
                        continue;
                    }
                    sbyte extSize = extSizes[ext];
                    if (extSize < 0 || pos + extSize > body.Length) return false;
                    pos += extSize;
                    continue;
                }
                if (op == 0x7B || op == 0x7C || op == 0x7D || op == 0x7E || op == 0x7F || op == 0x80)
                {
                    if (pos + 4 > body.Length) return false;
                    int token = BitConverter.ToInt32(body, pos);
                    pos += 4;
                    FieldTokenInfo info = ResolveFieldToken(module, token, genericContext, typeArgs, methodArgs, fieldTokenCache);
                    if (info.Failed) return false;
                    if ((op == 0x7D || op == 0x80) && info.GuardedDirectWrite) return false;
                    if ((op == 0x7C || op == 0x7F) && info.Sensitive) return false;
                    hasRegistryTouch |= info.RegistryType;
                    continue;
                }
                if (op == 0x28 || op == 0x6F || op == 0x73 || op == 0x27)
                {
                    if (pos + 4 > body.Length) return false;
                    int token = BitConverter.ToInt32(body, pos);
                    pos += 4;
                    CallTokenInfo info = ResolveCallToken(module, token, genericContext, typeArgs, methodArgs, callTokenCache);
                    if (info.Failed) return false;
                    if (op == 0x28 || op == 0x6F)
                    {
                        if (info.Interesting) return false;
                        hasRegistryInsert |= info.RegistryInsert;
                        hasRegistryTouch |= info.RegistryTouch;
                    }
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
            if (hasRegistryInsert && (hasRegistryTouch || MapRegistryMutation.TouchesRegistrySignature(method))) return false;
            return true;
        }

        private static CallTokenInfo ResolveCallToken(Module module, int token, bool genericContext,
            Type[] typeArgs, Type[] methodArgs, Dictionary<int, CallTokenInfo> callTokenCache)
        {
            if (!genericContext && callTokenCache != null)
            {
                if (!callTokenCache.TryGetValue(token, out CallTokenInfo cached))
                {
                    cached = ClassifyCallToken(module, token, null, null);
                    callTokenCache[token] = cached;
                }
                return cached;
            }
            return ClassifyCallToken(module, token, typeArgs, methodArgs);
        }

        private static FieldTokenInfo ResolveFieldToken(Module module, int token, bool genericContext,
            Type[] typeArgs, Type[] methodArgs, Dictionary<int, FieldTokenInfo> fieldTokenCache)
        {
            if (!genericContext && fieldTokenCache != null)
            {
                if (!fieldTokenCache.TryGetValue(token, out FieldTokenInfo cached))
                {
                    cached = ClassifyFieldToken(module, token, null, null);
                    fieldTokenCache[token] = cached;
                }
                return cached;
            }
            return ClassifyFieldToken(module, token, typeArgs, methodArgs);
        }

        private static CallTokenInfo ClassifyCallToken(Module module, int token, Type[] typeArgs = null, Type[] methodArgs = null)
        {
            try
            {
                MethodBase resolved = module.ResolveMethod(token, typeArgs, methodArgs);
                if (resolved is not MethodInfo called) return default;
                bool interesting = ObjectAddressCalls.Replacement(called) != null
                    || MarshalAccessBoundary.Replacement(called) != null
                    || FieldReferenceConsumer.Special(called)
                    || (called.ReturnType.IsByRef && called.Name == "Invoke" && typeof(Delegate).IsAssignableFrom(called.DeclaringType));
                bool registryInsert = MapRegistryMutation.Replacement(called) != null;
                bool registryTouch = MapRegistryMutation.TouchesRegistryMethod(called);
                return new CallTokenInfo(interesting, registryInsert, registryTouch, false);
            }
            catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error) || error is ArgumentException)
            {
                return new CallTokenInfo(false, false, false, true);
            }
        }

        private static FieldTokenInfo ClassifyFieldToken(Module module, int token, Type[] typeArgs, Type[] methodArgs)
        {
            try
            {
                FieldInfo resolved = module.ResolveField(token, typeArgs, methodArgs);
                if (resolved == null) return default;
                bool guardedDirect = GeneratedMethodCatalogue.GuardedDirectWrite(resolved);
                bool sensitive = guardedDirect || GeneratedMethodCatalogue.Sensitive(resolved);
                bool registryType = MapRegistryMutation.IsRegistryType(resolved.DeclaringType)
                    || MapRegistryMutation.IsRegistryType(resolved.FieldType);
                return new FieldTokenInfo(guardedDirect, sensitive, registryType, false);
            }
            catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error) || error is ArgumentException)
            {
                return new FieldTokenInfo(false, false, false, true);
            }
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod, ILGenerator il)
        {
            var code = instructions.ToList();
            FieldReferenceReads.Rewrite(code, il);
            var original = (MethodInfo)__originalMethod;
            bool guardRegistry = MapRegistryMutation.RequiresGuard(original, code);
            foreach (CodeInstruction line in code)
            {
                if (line.opcode == OpCodes.Call && line.operand is MethodInfo raw
                    && (ObjectAddressCalls.Replacement(raw) ?? MarshalAccessBoundary.Replacement(raw)) is MethodInfo guarded)
                    line.operand = guarded;
                else if (guardRegistry && (line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt)
                    && line.operand is MethodInfo collectionCall
                    && MapRegistryMutation.Replacement(collectionCall) is MethodInfo guardedRegistry)
                {
                    line.opcode = OpCodes.Call;
                    line.operand = guardedRegistry;
                }
                else if ((line.opcode == OpCodes.Stfld || line.opcode == OpCodes.Stsfld)
                    && line.operand is FieldInfo written && GeneratedMethodCatalogue.GuardedDirectWrite(written))
                {
                    line.opcode = OpCodes.Call;
                    line.operand = GeneratedFieldWrites.Write(written);
                }
                else if ((line.opcode == OpCodes.Ldflda || line.opcode == OpCodes.Ldsflda)
                    && line.operand is FieldInfo field && GeneratedMethodCatalogue.Sensitive(field)
                    && (PublicApiFields.IsProtectedOwnedField(field)
                        || DynamicWriteCatalogue.AddressResult(original.ReturnType)
                        || IndirectFieldMutation.Writes(code, _ => false, address: candidate => ReferenceEquals(candidate, line))))
                {
                    line.opcode = OpCodes.Call;
                    line.operand = GeneratedFieldWrites.Reference(field);
                }
                else if (line.operand is MethodInfo called && FieldReferenceConsumer.Special(called)
                    && FieldReferenceConsumer.Escapes(original, code, line, called)
                    && GeneratedMethodCatalogue.TryGet(called, out var policy, true) && policy.Required)
                    line.operand = GeneratedMethodBody.For(called);
                yield return line;
            }
        }
    }
}
