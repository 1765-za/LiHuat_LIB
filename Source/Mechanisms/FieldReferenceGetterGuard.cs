using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.StarBlood;
using LihuatLib.Dispatching;

namespace LihuatLib.Mechanisms
{
    internal static class FieldReferenceGetterGuard
    {
        private static readonly Dictionary<MethodInfo, string> installed = new();
        private static readonly DispatchMethod rewrite = new(AccessTools.Method(typeof(FieldReferenceGetterGuard), nameof(Rewrite)))
        { priority = int.MinValue, order = 100 };

        internal static bool DiscoverWithReader(MethodInfo method, LifeIlReader reader, string policyKey)
        {
            method = NativeIlGuards.Definition(method);
            bool registered = installed.TryGetValue(method, out string readyPolicy);
            if (readyPolicy == policyKey || !LifeIlReader.HasMetadataBody(method)) return true;
            byte[] metadata = reader.ReadBody(method);
            if (metadata == null || metadata.Length == 0)
            {
                if (method.IsStatic && method.IsDefined(typeof(UnsafeAccessorAttribute), false) && method.GetMethodBody() == null)
                    return true;
                LifeDiscoveryMetadata.Report(method, "No managed method body was available for field reference analysis.");
                return false;
            }
            bool returned = DynamicWriteCatalogue.AddressResult(method.ReturnType);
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
                    if (!GenericMethodIdentity.Applies(method)) NativeIlGuards.RetainEntries(new[] { method });
                    NativeDispatcher.Register(method, transpiler: rewrite);
                }
                installed[method] = complete ? policyKey : null;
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
