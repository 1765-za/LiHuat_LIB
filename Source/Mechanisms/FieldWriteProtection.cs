using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LihuatLib.Mechanisms
{
    public static class FieldWriteProtection
    {
        internal enum FieldAddressDecision { Allow, Absorb, Deny }
        private static readonly HashSet<MethodInfo> registered = new HashSet<MethodInfo>();
        private static readonly HashSet<MethodInfo> registeredAddress = new HashSet<MethodInfo>();
        private static readonly List<Func<FieldInfo, object, object, bool>> handlers = new List<Func<FieldInfo, object, object, bool>>();
        private static readonly List<Func<FieldInfo, object, bool>> addressHandlers = new();
        private static readonly List<Func<FieldInfo, object, bool>> softAddressHandlers = new();
        private static bool installed;
        private static bool protectInfrastructureFields;

        internal static void Install()
        {
            Prepare();
            protectInfrastructureFields = true;
        }

        internal static void Prepare()
        {
            if (installed || !LihuatLib.Configuration.HighMechanismPolicy.NativeProtection) return;
            Type field = typeof(FieldInfo).Assembly.GetType("System.Reflection.RtFieldInfo", true);
            MethodInfo gate = typeof(FieldWriteProtection).GetMethod(nameof(Allows), BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo setValue = field.GetMethod("SetValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            PatchIntegrity.RegisterProtectedHub(setValue);
            NativeIlGuards.Guard(setValue, gate, 0, 1, 2);
            MethodInfo setValueDirect = field.GetMethod("SetValueDirect", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (setValueDirect != null)
            {
                MethodInfo directGate = typeof(FieldWriteProtection).GetMethod(nameof(AllowsDirect), BindingFlags.NonPublic | BindingFlags.Static);
                PatchIntegrity.RegisterProtectedHub(setValueDirect);
                NativeIlGuards.Guard(setValueDirect, directGate, 0, 1, 2);
            }
            installed = true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Register(MethodInfo handler)
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.NativeProtection) return;
            CodePublicationAuthority.RequireCaller();
            CodePublicationAuthority.RequireBlueprint(handler);
            handler = MethodIdentity.Declaration(handler);
            if (registered.Contains(handler)) return;
            var callback = (Func<FieldInfo, object, object, bool>)GeneratedIntegrity.Create(handler).CreateDelegate(typeof(Func<FieldInfo, object, object, bool>));
            handlers.Add(callback);
            registered.Add(handler);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RegisterAddress(MethodInfo handler, bool absorbOnDeny = false)
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.NativeProtection) return;
            CodePublicationAuthority.RequireCaller();
            CodePublicationAuthority.RequireBlueprint(handler);
            handler = MethodIdentity.Declaration(handler);
            if (!registeredAddress.Add(handler)) return;
            var callback = (Func<FieldInfo, object, bool>)GeneratedIntegrity.Create(handler).CreateDelegate(typeof(Func<FieldInfo, object, bool>));
            if (absorbOnDeny) softAddressHandlers.Add(callback);
            else addressHandlers.Add(callback);
        }
        internal static FieldAddressDecision EvaluateAddress(FieldInfo field, object target)
        {
            if (PublicApiFields.IsSealableHandlerField(field) && !PublicApiFields.IsAllowedWriteTarget(field, target))
                return FieldAddressDecision.Deny;
            if (target != null && MarshalAccessBoundary.IsProtectedListField(field) && MarshalAccessBoundary.IsProtectedList(target))
                return FieldAddressDecision.Deny;
            if (target is Verse.Hediff hediff && PinnedHediffs.Contains(hediff))
                return FieldAddressDecision.Deny;
            if (target is Verse.HediffSet set && set.hediffs != null && PinnedHediffs.OwnerOf(set.hediffs) != null)
                return FieldAddressDecision.Deny;
            for (int i = 0; i < addressHandlers.Count; i++)
                if (!addressHandlers[i](field, target)) return FieldAddressDecision.Deny;
            for (int i = 0; i < softAddressHandlers.Count; i++)
                if (!softAddressHandlers[i](field, target)) return FieldAddressDecision.Absorb;
            return FieldAddressDecision.Allow;
        }
        internal static bool AllowsAddress(FieldInfo field, object target)
            => EvaluateAddress(field, target) == FieldAddressDecision.Allow;
        internal static bool AllowsDirect(FieldInfo field, TypedReference targetRef, object value)
        {
            if (field == null) return true;
            if (field.IsStatic) return Allows(field, null, value);
            object target = null;
            try
            {
                Type targetType = TypedReference.GetTargetType(targetRef);
                if (targetType == null) return false;
                if (!targetType.IsByRefLike) target = TypedReference.ToObject(targetRef);
            }
            catch
            {
                if (GeneratedIntegrity.Owns(field) || GeneratedMethodCatalogue.Sensitive(field))
                {
                    ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.FieldWriteTamper, field);
                    return false;
                }
                return true;
            }
            return Allows(field, target, value);
        }
        internal static bool Allows(FieldInfo field, object target, object value)
        {
            if (field == null) return true;
            if (GeneratedIntegrity.Owns(field))
            {
                if (PublicApiFields.IsAllowedWriteTarget(field, target)) return true;
                // Stage 2-3 still allows RimWorld host (DefOfHelper / DirectXmlToObject) to bind DefOf and XML fields,
                // while rejecting any external mod reflection write immediately before Stage 4 arms full lockout.
                bool denyEarly = (field.IsStatic && !field.DeclaringType.IsDefined(typeof(RimWorld.DefOf), false))
                    || ScannerSuppressionRegistry.FindExternalCaller(out _) != null;
                if (protectInfrastructureFields || denyEarly)
                {
                    ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.FieldWriteTamper, field);
                    return false;
                }
            }
            if (target != null && MarshalAccessBoundary.IsProtectedListField(field) && MarshalAccessBoundary.IsProtectedList(target))
            {
                ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.FieldWriteTamper, field);
                return false;
            }
            if (PinnedHediffs.BlocksWrite(field, target, value)) return false;
            if (StarBlood.PawnContinuity.BlocksWrite(field, target, value)) return false;
            for (int i = 0; i < handlers.Count; i++) if (!handlers[i](field, target, value)) return false;
            return true;
        }
    }
}
