using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal static class FieldReferenceConsumer
    {
        internal static List<CodeInstruction> Read(MethodInfo method, byte[] metadata, out bool complete,
            Dictionary<long, (object Member, Exception Error)> memberCache = null)
        {
            Type[] types = method.DeclaringType?.IsGenericType == true ? method.DeclaringType.GetGenericArguments() : null;
            Type[] arguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
            bool genericContext = types != null || arguments != null;
            Exception failure = null;
            try
            {
                var code = LifeIlReader.Decode(metadata, (kind, token) => ResolveMember(method.Module, kind, token, types, arguments,
                    !genericContext ? memberCache : null, ref failure));
                if (code == null && failure == null) failure = new BadImageFormatException("Method IL could not be decoded.");
                if (failure != null) LifeDiscoveryMetadata.Report(method, failure);
                complete = failure == null;
                return code;
            }
            catch (Exception error) when (error is BadImageFormatException || error is EndOfStreamException || error is OverflowException)
            {
                LifeDiscoveryMetadata.Report(method, error);
                complete = false;
                return null;
            }
        }

        private static object ResolveMember(Module module, OperandType kind, int token, Type[] types, Type[] arguments,
            Dictionary<long, (object Member, Exception Error)> memberCache, ref Exception failure)
        {
            if (kind != OperandType.InlineMethod && kind != OperandType.InlineField) return null;
            long cacheKey = ((long)kind << 32) | (uint)token;
            if (memberCache != null && memberCache.TryGetValue(cacheKey, out var cached))
            {
                if (cached.Error != null) failure ??= cached.Error;
                return cached.Member;
            }
            try
            {
                object resolved = kind == OperandType.InlineMethod
                    ? (object)module.ResolveMethod(token, types, arguments)
                    : module.ResolveField(token, types, arguments);
                if (memberCache != null) memberCache[cacheKey] = (resolved, null);
                return resolved;
            }
            catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error) || error is ArgumentException)
            {
                if (memberCache != null) memberCache[cacheKey] = (null, error);
                failure ??= error;
                return null;
            }
        }

        internal static bool Special(MethodInfo method) => method != null && !method.ContainsGenericParameters
            && (UnsafeFieldMetadata.SensitiveCall(method)
                || method.ReturnType.IsByRef && (method.IsGenericMethod || method.DeclaringType?.IsGenericType == true
                    || UnsafeFieldMetadata.Resolve(method) != null));

        internal static bool Required(MethodInfo method, List<CodeInstruction> code)
        {
            if (code == null) return false;
            foreach (CodeInstruction line in code)
                if (line.operand is MethodInfo called && Special(called) && Escapes(method, code, line, called)
                    && GeneratedMethodCatalogue.TryGet(called, out var policy, true) && policy.Required) return true;
            return false;
        }

        internal static bool HasProtectedFieldMutation(MethodInfo method, List<CodeInstruction> code)
        {
            if (code == null) return false;
            foreach (CodeInstruction line in code)
            {
                if ((line.opcode == OpCodes.Stfld || line.opcode == OpCodes.Stsfld)
                    && line.operand is FieldInfo written && GeneratedMethodCatalogue.GuardedDirectWrite(written))
                    return true;
                if ((line.opcode == OpCodes.Ldflda || line.opcode == OpCodes.Ldsflda)
                    && line.operand is FieldInfo addressed && GeneratedMethodCatalogue.Sensitive(addressed)
                    && (PublicApiFields.IsProtectedOwnedField(addressed)
                        || DynamicWriteCatalogue.AddressResult(method.ReturnType)
                        || IndirectFieldMutation.Writes(code, _ => false, address: candidate => ReferenceEquals(candidate, line))))
                    return true;
            }
            return false;
        }

        internal static bool Escapes(MethodInfo method, List<CodeInstruction> code, CodeInstruction line, MethodInfo called)
        {
            if (line.opcode == OpCodes.Ldftn) return true;
            if (line.opcode != OpCodes.Call && line.opcode != OpCodes.Callvirt) return false;
            if (UnsafeFieldMetadata.SensitiveCall(called))
            {
                FieldInfo unsafeField = UnsafeFieldMetadata.Resolve(called);
                if (unsafeField == null || GeneratedIntegrity.Owns(unsafeField)) return true;
            }
            return DynamicWriteCatalogue.AddressResult(method.ReturnType)
                || IndirectFieldMutation.Writes(code, _ => false, callSite: candidate => ReferenceEquals(candidate, line));
        }
    }
}
