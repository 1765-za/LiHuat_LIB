using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LihuatLib.Mechanisms
{
    internal static class PublicApiFields
    {
        // Caller-constructed pure input DTOs that are never stored as protected infrastructure state.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsUnprotectedInputField(FieldInfo field)
        {
            if (field == null || !field.IsPublic || field.IsStatic || field.IsInitOnly) return false;
            Type type = field.DeclaringType;
            return type == typeof(Domains.DomainRequest)
                || type == typeof(Dispatching.DispatchMethod)
                || type == typeof(WorldArts.WorldArtRange)
                || type == typeof(Combat.ManagedCombatDomainEntity)
                || type == typeof(Combat.RenderedCombatTarget)
                || type == typeof(Domains.ThingDomainEntity);
        }

        // Registration handler DTOs whose public instance fields may be populated before registration
        // and become immutable once registered (Sealed == true).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsSealableHandlerField(FieldInfo field)
        {
            if (field == null || !field.IsPublic || field.IsStatic || field.IsInitOnly) return false;
            Type type = field.DeclaringType;
            return type == typeof(Core.LifecycleHandler)
                || type == typeof(Core.DamagePreparationHandler)
                || type == typeof(Core.StatLimitHandler)
                || type == typeof(Api.DomainCallbacks);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsSealedHandler(object target) => target switch
        {
            Core.LifecycleHandler handler => handler.Sealed,
            Core.DamagePreparationHandler handler => handler.Sealed,
            Core.StatLimitHandler handler => handler.Sealed,
            Api.DomainCallbacks handler => handler.Sealed,
            _ => false
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsAllowedWriteTarget(FieldInfo field, object target)
        {
            if (IsUnprotectedInputField(field)) return true;
            return IsSealableHandlerField(field) && target != null && !IsSealedHandler(target);
        }

        // Owned fields that require runtime guarding (excludes pure caller-constructed input DTOs,
        // keeps sealable handler DTOs guarded so post-registration mutation is still rejected).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsProtectedOwnedField(FieldInfo field) =>
            GeneratedIntegrity.Owns(field) && !IsUnprotectedInputField(field);

        // Owned fields that are unconditionally protected regardless of target instance
        // (excludes pure input DTOs and sealable handler DTOs whose writes are validated per-instance).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsAlwaysProtectedOwnedField(FieldInfo field) =>
            GeneratedIntegrity.Owns(field) && !IsUnprotectedInputField(field) && !IsSealableHandlerField(field);
    }
}
