using System;
using System.Reflection;
using System.Threading;
using LihuatLib.Core;
using LihuatLib.StarBlood;
using Verse;
using HarmonyLib;
using System.Runtime.CompilerServices;
using AddressDecision = LihuatLib.Mechanisms.FieldWriteProtection.FieldAddressDecision;

namespace LihuatLib.Mechanisms
{
    internal sealed class DynamicWritePolicy
    {
        internal readonly Delegate Original;
        private readonly FieldInfo[] fields;
        private readonly bool changesAuthority;
        private static long blocked;
        internal static long Blocked => Interlocked.Read(ref blocked);
        internal DynamicWritePolicy(Delegate original, FieldInfo[] fields, bool changesAuthority)
        { Original = original; this.fields = fields; this.changesAuthority = changesAuthority; }
        internal bool Allows()
        {
            if (changesAuthority) return false;
            foreach (FieldInfo field in fields)
                if (PublicApiFields.IsAlwaysProtectedOwnedField(field) || field.IsStatic && !FieldWriteProtection.AllowsAddress(field, null)) return false;
            return AllowsTarget(Original?.Target);
        }
        internal bool AllowsTarget(object target) => TargetDecision(target) == AddressDecision.Allow;
        private AddressDecision TargetDecision(object target)
        {
            if (!AllowsNativeTarget(target)
                || target is Thing thing && LihuatGame.Current?.Lifecycle.AllowsGeneratedMutation(thing, fields) == false) return AddressDecision.Deny;
            foreach (FieldInfo field in fields)
            {
                if (field.IsStatic || !field.DeclaringType.IsInstanceOfType(target)) continue;
                AddressDecision decision = FieldWriteProtection.EvaluateAddress(field, target);
                if (decision != AddressDecision.Allow) return decision;
            }
            return AddressDecision.Allow;
        }

        internal ref TValue ScalarReference<TOwner, TValue>(TOwner owner) where TOwner : class where TValue : struct
        {
            AddressDecision decision = Allows() ? TargetDecision(owner) : AddressDecision.Deny;
            if (decision == AddressDecision.Allow)
                return ref ((AccessTools.FieldRef<TOwner, TValue>)Original)(owner);
            Denied();
            // Each absorbed write needs independent storage, even if the caller retains the reference.
            if (decision == AddressDecision.Absorb)
                return ref new StrongBox<TValue>((TValue)fields[0].GetValue(owner)).Value;
            throw new UnauthorizedAccessException("Generated mutation of protected state was rejected.");
        }
        internal static bool AllowsNativeFields(bool ownsFields) => !ownsFields;
        internal static bool AllowsNativeTarget(object target)
        {
            if (target == null) return true;
            if (PublicApiFields.IsSealedHandler(target)) return false;
            if (target is Hediff hediff && PinnedHediffs.Contains(hediff)) return false;
            if (target is HediffSet set && set.hediffs != null && PinnedHediffs.OwnerOf(set.hediffs) != null) return false;
            if (MarshalAccessBoundary.IsProtectedList(target)) return false;
            if (target is Array arr && MarshalAccessBoundary.IsProtectedBackingArray(arr)) return false;
            Pawn pawn = target as Pawn ?? LihuatGame.Current?.Subjects.Find(target)?.Subject.Pawn;
            return !PawnContinuity.Protects(pawn);
        }
        internal static void Denied() => Interlocked.Increment(ref blocked);
        internal static void RequireInvoke(System.Reflection.Emit.DynamicMethod method, object[] arguments)
        {
            DynamicWriteCatalogue.Prepare(method);
            if (!DynamicWriteCatalogue.Ready || DynamicWriteCatalogue.Building
                || !DynamicWriteCatalogue.TryPolicy(method, out FieldInfo[] writes, out bool authority)) return;
            var policy = new DynamicWritePolicy(null, writes, authority);
            bool allowed = policy.Allows();
            if (allowed && arguments != null)
                foreach (object argument in arguments) if (!policy.AllowsTarget(argument)) { allowed = false; break; }
            if (allowed) return;
            Denied();
            if (authority || Array.Exists(writes, f => PublicApiFields.IsAlwaysProtectedOwnedField(f)))
                ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.DynamicEmissionTamper, method);
            throw new UnauthorizedAccessException("Generated mutation of protected state was rejected.");
        }
    }
}
