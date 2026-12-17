using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class LifeLoadingRoots
    {
        private static readonly Type[] damageApplySignature = new[] { typeof(DamageInfo), typeof(Thing) };
        private static readonly Type pawnByRefType = typeof(Pawn).MakeByRefType();

        internal static IEnumerable<LifeAnalysisKey> Discover(IEnumerable<Assembly> assemblies, Func<bool> stopped)
        {
            var seen = new HashSet<LifeAnalysisKey>();
            var expandedTypes = new HashSet<Type>();
            foreach (Assembly assembly in assemblies)
            {
                if (stopped()) yield break;
                if (assembly.IsDynamic || assembly == typeof(Pawn).Assembly || InfrastructureAssemblies.Contains(assembly)) continue;
                foreach (Type type in StartupMetadataIndex.Types(assembly))
                {
                    if (stopped()) yield break;
                    if (type == null || type.ContainsGenericParameters || type.IsValueType || !LifeResourceEvidence.IsCustom(type)) continue;
                    if (!type.IsAbstract && (typeof(ThingComp).IsAssignableFrom(type) || typeof(Hediff).IsAssignableFrom(type)
                        || typeof(HediffComp).IsAssignableFrom(type)))
                    {
                        foreach (Type nested in ExpandType(type, expandedTypes))
                        {
                            var key = new LifeAnalysisKey(LifeAnalysisKind.Type, nested);
                            if (seen.Add(key)) yield return key;
                        }
                    }
                    if (!type.IsAbstract && typeof(DamageWorker).IsAssignableFrom(type))
                    {
                        MethodInfo apply = MethodIdentity.Declaration(AccessTools.Method(type, "Apply", damageApplySignature));
                        if (apply != null && !apply.IsAbstract && !apply.ContainsGenericParameters
                            && LifeResourceEvidence.IsCustom(apply.DeclaringType) && LifeIlReader.HasMetadataBody(apply))
                        {
                            var key = new LifeAnalysisKey(LifeAnalysisKind.Counter, apply);
                            if (seen.Add(key)) yield return key;
                        }
                    }
                    bool component = typeof(GameComponent).IsAssignableFrom(type) || typeof(MapComponent).IsAssignableFrom(type)
                        || typeof(RimWorld.Planet.WorldComponent).IsAssignableFrom(type);
                    foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(type))
                    {
                        if (stopped()) yield break;
                        if (!LifeIlReader.HasMetadataBody(method)) continue;
                        if (IsReconstructionCandidate(method))
                        {
                            var reconKey = new LifeAnalysisKey(LifeAnalysisKind.Reconstruction, method);
                            if (seen.Add(reconKey)) yield return reconKey;
                        }
                        LifeAnalysisKind kind;
                        if (component && method.IsVirtual && (method.Name.EndsWith("ComponentTick", StringComparison.Ordinal)
                            || method.Name.EndsWith("ComponentUpdate", StringComparison.Ordinal))) kind = LifeAnalysisKind.Counter;
                        else if (LifeRetirementRecipient.Candidate(method)) kind = LifeAnalysisKind.Retirement;
                        else continue;
                        var key = new LifeAnalysisKey(kind, method);
                        if (seen.Add(key)) yield return key;
                    }
                }
            }
        }

        internal static IEnumerable<LifeAnalysisKey> DiscoverRegeneration(IEnumerable<Assembly> assemblies, Func<bool> stopped)
        {
            var seen = new HashSet<LifeAnalysisKey>();
            foreach (Assembly assembly in assemblies)
            {
                if (stopped()) yield break;
                if (assembly.IsDynamic || assembly == typeof(Pawn).Assembly || InfrastructureAssemblies.Contains(assembly)) continue;
                foreach (Type type in StartupMetadataIndex.Types(assembly))
                {
                    if (stopped()) yield break;
                    if (type == null || type.IsGenericType || type.IsValueType || !LifeResourceEvidence.IsCustom(type)) continue;
                    foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(type))
                    {
                        if (stopped()) yield break;
                        if (PatchProvenance.IsReplacement(method)) continue;
                        if (!LifeIlReader.HasMetadataBody(method) || method.IsSpecialName || method.ContainsGenericParameters
                            || !RegenerationGuard.SupportsResult(method.ReturnType)) continue;
                        RegenerationSource source;
                        try { source = RegenerationSource.Find(method); }
                        catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error)) { continue; }
                        MapSpawnSource factory = MapSpawnSource.Find(method);
                        if (source == null && factory == null) continue;
                        var key = new LifeAnalysisKey(LifeAnalysisKind.Regeneration, method);
                        if (seen.Add(key)) yield return key;
                    }
                }
            }
        }

        private static bool IsReconstructionCandidate(MethodInfo method)
        {
            if (!method.IsStatic || method.ReturnType != typeof(bool) || method.ContainsGenericParameters) return false;
            ParameterInfo[] parameters = method.GetParameters();
            return parameters.Length == 2 && parameters[0].ParameterType == typeof(string)
                && parameters[1].ParameterType == pawnByRefType && parameters[1].IsOut;
        }

        private static IEnumerable<Type> ExpandType(Type root, HashSet<Type> visited)
        {
            var stack = new Stack<Type>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                Type type = stack.Pop();
                if (type?.IsArray == true) { stack.Push(type.GetElementType()); continue; }
                if (type == null || type.ContainsGenericParameters || !LifeResourceEvidence.IsCustom(type) || !visited.Add(type)) continue;
                yield return type;
                for (Type cursor = type; LifeResourceEvidence.IsCustom(cursor); cursor = cursor.BaseType)
                    foreach (FieldInfo field in LifeDiscoveryMetadata.Fields(cursor, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        Type child = field.FieldType;
                        if (child.IsValueType || typeof(Thing).IsAssignableFrom(child) || typeof(Def).IsAssignableFrom(child)) continue;
                        if (typeof(IList).IsAssignableFrom(child) && child.IsGenericType)
                            foreach (Type item in child.GetGenericArguments()) stack.Push(item);
                        else stack.Push(child);
                    }
            }
        }
    }
}
