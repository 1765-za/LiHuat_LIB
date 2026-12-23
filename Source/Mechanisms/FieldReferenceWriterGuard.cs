using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LihuatLib.StarBlood;

namespace LihuatLib.Mechanisms
{
    internal static class FieldReferenceWriterGuard
    {
        private static readonly HashSet<MethodInfo> installed = new();
        private static readonly MethodInfo admission = AccessTools.Method(typeof(FieldReferenceWriterGuard), nameof(Require));
        internal static bool Discover(MethodInfo method, Type[] types)
        {
            if (installed.Contains(method) || PatchProvenance.IsReplacement(method)) return true;
            int[] arguments = FieldReferenceWriterPlan.Arguments(method, types);
            return arguments == null || Install(method, arguments);
        }

        private static bool Install(MethodInfo method, int[] arguments)
        {
            Action recovered = Core.LibraryPreparation.BeginInstallRetry(nameof(FieldReferenceWriterGuard), method);
            try
            {
                NativeIlGuards.Guard(method, admission, arguments);
                installed.Add(method);
                if (NativeIlGuards.InInstallScope)
                    NativeIlGuards.OnDeferredFailure(method, error =>
                    {
                        installed.Remove(method);
                        LifeRetirementGuard.FieldInstallFailed(nameof(FieldReferenceWriterGuard), method, error);
                    });
                NativeIlGuards.OnScopeCommitted(recovered);
                return true;
            }
            catch (Exception error)
            {
                installed.Remove(method);
                LifeRetirementGuard.FieldInstallFailed(nameof(FieldReferenceWriterGuard), method, error);
                return false;
            }
        }

        private static bool Require(FieldInfo field, object owner, object value)
        {
            if (field == null || !PawnContinuity.BlocksWrite(field, owner, value) && FieldWriteProtection.Allows(field, owner, value)) return true;
            DynamicWritePolicy.Denied();
            throw new UnauthorizedAccessException("Field reference mutation of protected state was rejected.");
        }
    }
}
