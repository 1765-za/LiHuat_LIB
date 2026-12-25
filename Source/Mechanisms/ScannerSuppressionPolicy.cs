using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using LihuatLib.Core;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace LihuatLib.Mechanisms
{
    internal static class ScannerSuppressionPolicy
    {
        private const int SafeTypeCacheSize = 1024;
        private const int SafeTypeCacheMask = SafeTypeCacheSize - 1;
        private static readonly ConcurrentDictionary<Type, bool> gameplayTypeCache = new();
        private static readonly ConcurrentDictionary<Type, bool> internalNamespaceCache = new();
        // Lock-free direct-mapped negative cache of types verified to have no protected internal/reflection members
        // (either outside InfrastructureAssemblies or public RimWorld gameplay types). Replaced atomically when
        // InfrastructureAssemblies membership changes so newly registered infrastructure types are never cached stale.
        private static Type[] nonProtectedTypes = new Type[SafeTypeCacheSize];

        internal static void InvalidateTypeCache()
        {
            Volatile.Write(ref nonProtectedTypes, new Type[SafeTypeCacheSize]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsKnownNonProtectedType(Type declaringType, out Type[] cache, out int slot)
        {
            cache = Volatile.Read(ref nonProtectedTypes);
            slot = RuntimeHelpers.GetHashCode(declaringType) & SafeTypeCacheMask;
            return ReferenceEquals(cache[slot], declaringType);
        }

        private static readonly string[] protectedNamespacePrefixes =
        {
            "LihuatLib.Mechanisms",
            "LihuatLib.Loading",
            "LihuatLib.Core",
            "LihuatLib.Dispatching",
            "LihuatLib.Integrations",
            "LihuatLib.StarBlood",
            "LihuatLib.Configuration",
            "LihuatLib.Patches",
            "Traveler.Core",
            "Traveler.Rules",
            "Traveler.Integrations",
            "Traveler.Patches",
            "Traveler.Mod",
        };

        internal static bool IsInternalProtectionNamespace(Type type)
        {
            if (type == null) return false;
            return internalNamespaceCache.GetOrAdd(type, static t =>
            {
                if (t == typeof(LibraryBootstrap)) return true;
                string ns = t.Namespace;
                if (string.IsNullOrEmpty(ns)) return false;
                for (int i = 0; i < protectedNamespacePrefixes.Length; i++)
                {
                    string prefix = protectedNamespacePrefixes[i];
                    if (ns.Equals(prefix, StringComparison.Ordinal)
                        || (ns.Length > prefix.Length && ns[prefix.Length] == '.'
                            && ns.StartsWith(prefix, StringComparison.Ordinal)))
                        return true;
                }
                return false;
            });
        }

        internal static bool IsPublicGameplayType(Type type)
        {
            if (type == null) return false;
            return gameplayTypeCache.GetOrAdd(type, static t =>
                typeof(Def).IsAssignableFrom(t)
                || typeof(Thing).IsAssignableFrom(t)
                || typeof(ThingComp).IsAssignableFrom(t)
                || typeof(CompProperties).IsAssignableFrom(t)
                || typeof(Hediff).IsAssignableFrom(t)
                || typeof(HediffComp).IsAssignableFrom(t)
                || typeof(HediffCompProperties).IsAssignableFrom(t)
                || typeof(Ability).IsAssignableFrom(t)
                || typeof(CompAbilityEffect).IsAssignableFrom(t)
                || typeof(Verb).IsAssignableFrom(t)
                || typeof(DamageWorker).IsAssignableFrom(t)
                || typeof(ThoughtWorker).IsAssignableFrom(t)
                || typeof(JobDriver).IsAssignableFrom(t)
                || typeof(WorkGiver).IsAssignableFrom(t)
                || typeof(ThinkNode).IsAssignableFrom(t)
                || typeof(MapComponent).IsAssignableFrom(t)
                || typeof(GameComponent).IsAssignableFrom(t)
                || typeof(WorldComponent).IsAssignableFrom(t)
                || typeof(Verse.Mod).IsAssignableFrom(t)
                || typeof(ModSettings).IsAssignableFrom(t)
                || typeof(Window).IsAssignableFrom(t)
                || typeof(InspectTabBase).IsAssignableFrom(t));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsProtectedInternalTarget(MethodBase method)
        {
            if (method == null) return false;
            Type declaringType = method.DeclaringType;
            if (declaringType == null) return false;
            if (IsKnownNonProtectedType(declaringType, out Type[] cache, out int slot)) return false;
            return IsProtectedInternalTargetSlow(method, declaringType, cache, slot);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsProtectedInternalTargetSlow(MethodBase method, Type declaringType, Type[] cache, int slot)
        {
            Module module = method.Module;
            if (!InfrastructureAssemblies.ContainsModuleUnobserved(module) || module.Assembly.IsDynamic)
            {
                cache[slot] = declaringType;
                return false;
            }
            if (IsPublicGameplayType(declaringType))
            {
                cache[slot] = declaringType;
                return false;
            }
            if (IsInternalProtectionNamespace(declaringType)) return true;
            return !method.IsPublic || !declaringType.IsVisible;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsProtectedReflectionMember(MemberInfo member)
        {
            if (member == null) return false;
            Type declaringType = member.DeclaringType;
            if (declaringType == null) return false;
            if (IsKnownNonProtectedType(declaringType, out Type[] cache, out int slot)) return false;
            return IsProtectedReflectionMemberSlow(member, declaringType, cache, slot);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsProtectedReflectionMemberSlow(MemberInfo member, Type declaringType, Type[] cache, int slot)
        {
            Module module = member.Module;
            if (!InfrastructureAssemblies.ContainsModuleUnobserved(module) || module.Assembly.IsDynamic)
            {
                cache[slot] = declaringType;
                return false;
            }
            if (IsPublicGameplayType(declaringType))
            {
                cache[slot] = declaringType;
                return false;
            }
            if (member is MethodBase method)
            {
                if (method.IsPublic && declaringType.IsVisible) return false;
                return true;
            }
            if (member is FieldInfo field)
            {
                if (field.IsPublic && declaringType.IsVisible) return false;
                return IsInternalProtectionNamespace(declaringType);
            }
            return false;
        }

        internal static bool IsProtectedDynamicTarget(MemberInfo member)
        {
            if (member == null) return false;
            if (IsProtectedReflectionMember(member)) return true;
            if (member is MethodBase method)
                return PatchIntegrity.IsProtectedHub(method) || IsProtectedInternalTarget(method);
            if (member is FieldInfo field)
                return PublicApiFields.IsAlwaysProtectedOwnedField(field);
            return false;
        }

        internal static bool IsRuntimeOrPatchingInfrastructure(MethodBase method)
        {
            if (method == null) return false;
            Type declaringType = method.DeclaringType;
            if (declaringType == null) return false;
            Assembly asm = method.Module.Assembly;
            if (asm == null || asm.IsDynamic) return false;
            if (asm == typeof(HarmonyLib.Harmony).Assembly) return true;
            string ns = declaringType.Namespace;
            if (string.IsNullOrEmpty(ns)) return false;
            return ns.Equals("HarmonyLib", StringComparison.Ordinal)
                || ns.StartsWith("HarmonyLib.", StringComparison.Ordinal)
                || ns.Equals("HarmonyMod", StringComparison.Ordinal)
                || ns.StartsWith("HarmonyMod.", StringComparison.Ordinal)
                || ns.Equals("MonoMod", StringComparison.Ordinal)
                || ns.StartsWith("MonoMod.", StringComparison.Ordinal)
                || ns.Equals("WaylithClr", StringComparison.Ordinal)
                || ns.StartsWith("WaylithClr.", StringComparison.Ordinal)
                || ns.Equals("System.Reflection", StringComparison.Ordinal)
                || ns.StartsWith("System.Reflection.", StringComparison.Ordinal)
                || ns.Equals("System.Runtime.CompilerServices", StringComparison.Ordinal)
                || ns.Equals("System.Runtime.InteropServices", StringComparison.Ordinal);
        }
    }
}
