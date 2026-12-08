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
        private const uint RelevantPeFlags = (uint)(PeMethodFlags.HasCall | PeMethodFlags.HasDelegateLoad
            | PeMethodFlags.HasStore | PeMethodFlags.HasFieldAddress | PeMethodFlags.InvalidIl | PeMethodFlags.EdgesTruncated);
        private const uint StoreOrAddressPeFlags = (uint)(PeMethodFlags.HasStore | PeMethodFlags.HasFieldAddress
            | PeMethodFlags.InvalidIl | PeMethodFlags.EdgesTruncated);
        private static readonly Dictionary<MethodInfo, string> installed = new();
        private static readonly DispatchMethod rewrite = new(AccessTools.Method(typeof(FieldReferenceGetterGuard), nameof(Rewrite)))
        { priority = int.MinValue, order = 100 };

        internal static bool DiscoverWithReader(MethodInfo method, LifeIlReader reader, string policyKey,
            Action<Exception> onFailure = null, NativePeModule peModule = null,
            Dictionary<int, (bool Interesting, bool Failed)> callTokenCache = null,
            HashSet<MethodBase> harmonyPatched = null)
        {
            method = NativeIlGuards.Definition(method);
            bool registered = installed.TryGetValue(method, out string readyPolicy);
            if (readyPolicy == policyKey || !LifeIlReader.HasMetadataBody(method)) return true;
            bool returned = DynamicWriteCatalogue.AddressResult(method.ReturnType);
            if (!registered && !returned && peModule != null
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
            var code = FieldReferenceConsumer.Read(method, metadata, out bool complete);
            if (registered && !complete) return false;
            bool reads = code != null && FieldReferenceReads.HasRead(code);
            bool addresses = code != null && code.Any(line => line.opcode == OpCodes.Call
                && line.operand is MethodInfo called && ObjectAddressCalls.Replacement(called) != null);
            bool fieldMutation = FieldReferenceConsumer.HasProtectedFieldMutation(method, code);
            if (!registered && !returned && !reads && !addresses && !fieldMutation && !FieldReferenceConsumer.Required(method, code)) return complete;
            if (!registered && !reads && !addresses && !fieldMutation
                && (!GeneratedMethodCatalogue.TryGet(method, out var policy, true, true) || !policy.Required)) return complete;
            bool retained = NativeIlGuards.Contains(method);
            try
            {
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
                        onFailure?.Invoke(error);
                    });
                }
            }
            catch (Exception failure)
            {
                try
                {
                    if (!retained && !GenericMethodIdentity.Applies(method)) NativeIlGuards.ReleaseRetained(method);
                }
                catch (Exception rollback) { throw new AggregateException("Field reference protection and rollback failed.", failure, rollback); }
                throw;
            }
            return complete;
        }

        private static bool CanPruneWithNativePe(MethodInfo method, NativePeModule peModule,
            Dictionary<int, (bool Interesting, bool Failed)> callTokenCache, HashSet<MethodBase> harmonyPatched)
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
            for (uint e = rec.EdgeStart; e < end; e++)
            {
                int token = unchecked((int)peModule.Edges[e].TargetToken);
                if (callTokenCache == null || !callTokenCache.TryGetValue(token, out var info))
                {
                    info = ClassifyCallToken(manifest, token);
                    if (callTokenCache != null) callTokenCache[token] = info;
                }
                if (info.Interesting || info.Failed) return false;
            }
            return true;
        }

        private static (bool Interesting, bool Failed) ClassifyCallToken(Module module, int token)
        {
            try
            {
                MethodBase resolved = module.ResolveMethod(token, null, null);
                if (resolved is not MethodInfo called) return (false, false);
                bool interesting = ObjectAddressCalls.Replacement(called) != null
                    || FieldReferenceConsumer.Special(called)
                    || (called.ReturnType.IsByRef && called.Name == "Invoke" && typeof(Delegate).IsAssignableFrom(called.DeclaringType));
                return (interesting, false);
            }
            catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error) || error is ArgumentException)
            {
                return (false, true);
            }
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var code = instructions.ToList();
            FieldReferenceReads.Rewrite(code);
            var original = (MethodInfo)__originalMethod;
            foreach (CodeInstruction line in code)
            {
                if (line.opcode == OpCodes.Call && line.operand is MethodInfo raw
                    && ObjectAddressCalls.Replacement(raw) is MethodInfo guarded)
                    line.operand = guarded;
                else if ((line.opcode == OpCodes.Stfld || line.opcode == OpCodes.Stsfld)
                    && line.operand is FieldInfo written && GeneratedMethodCatalogue.GuardedDirectWrite(written))
                {
                    line.opcode = OpCodes.Call;
                    line.operand = GeneratedFieldWrites.Write(written);
                }
                else if ((line.opcode == OpCodes.Ldflda || line.opcode == OpCodes.Ldsflda)
                    && line.operand is FieldInfo field && GeneratedMethodCatalogue.Sensitive(field)
                    && (GeneratedIntegrity.Owns(field)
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
