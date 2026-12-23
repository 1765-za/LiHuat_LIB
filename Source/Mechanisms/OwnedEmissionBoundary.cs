using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal static class OwnedEmissionBoundary
    {
        private static readonly HashSet<string> Operations = new()
        {
            nameof(ILGenerator.Emit), nameof(ILGenerator.EmitCall), nameof(ILGenerator.EmitCalli),
            nameof(ILGenerator.DeclareLocal), nameof(ILGenerator.DefineLabel), nameof(ILGenerator.MarkLabel),
            nameof(ILGenerator.BeginExceptionBlock), nameof(ILGenerator.BeginCatchBlock),
            nameof(ILGenerator.BeginExceptFilterBlock), nameof(ILGenerator.BeginFaultBlock),
            nameof(ILGenerator.BeginFinallyBlock), nameof(ILGenerator.EndExceptionBlock)
        };

        internal static IEnumerable<MethodInfo> EmitterMethods()
        {
            var seen = new HashSet<MethodInfo>();
            Type[] emitterTypes = new[]
            {
                DynamicWriteCatalogue.GeneratorType,
                DynamicWriteCatalogue.RuntimeGeneratorType,
                typeof(ILGenerator)
            };
            var collected = new List<MethodInfo>();
            foreach (Type emitterType in emitterTypes)
            {
                if (emitterType == null) continue;
                foreach (MethodInfo raw in emitterType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (!Operations.Contains(raw.Name) || raw.IsAbstract) continue;
                    MethodInfo method = NativeIlGuards.Definition(raw);
                    if (method != null && !method.IsAbstract && !method.ContainsGenericParameters && seen.Add(method))
                        collected.Add(method);
                }
            }
            collected.Sort((a, b) =>
            {
                int typeOrder = string.CompareOrdinal(a.DeclaringType?.FullName, b.DeclaringType?.FullName);
                return typeOrder != 0 ? typeOrder : a.MetadataToken.CompareTo(b.MetadataToken);
            });
            return collected;
        }

        internal static void Install()
        {
            using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
            MethodInfo ownsGenerator = AccessTools.Method(typeof(DynamicWriteCatalogue), nameof(DynamicWriteCatalogue.OwnsEmission));
            foreach (MethodInfo method in EmitterMethods())
                Preserve(method, ownsGenerator);

            MethodInfo ownsMethod = AccessTools.Method(typeof(DynamicWriteCatalogue), nameof(DynamicWriteCatalogue.OwnsMethod));
            foreach (MethodInfo method in typeof(DynamicMethod).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(method => method.Name == nameof(DynamicMethod.GetILGenerator)
                    || method.Name == nameof(DynamicMethod.GetDynamicILInfo)
                    || method.Name == nameof(DynamicMethod.CreateDelegate))
                .OrderBy(method => method.MetadataToken))
                Preserve(method, ownsMethod);

            MethodInfo ownsIlInfo = AccessTools.Method(typeof(DynamicWriteCatalogue), nameof(DynamicWriteCatalogue.OwnsIlInfo));
            foreach (MethodInfo method in typeof(DynamicILInfo).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(method => method.Name == nameof(DynamicILInfo.SetCode))
                .OrderBy(method => method.MetadataToken))
                Preserve(method, ownsIlInfo);
        }

        private static void Preserve(MethodInfo method, MethodInfo owns)
        {
            PatchIntegrity.RegisterProtectedHub(method);
            DynamicMethod source = IndependentIl.Clone(method);
            NativeIlGuards.RegisterLayer(method, typeof(OwnedEmissionBoundary).FullName, NativeIlGuards.BodyOrder,
                body => IlBoundaryEmitter.Conditional(method, body, source, owns, new[] { 0 }));
        }
    }
}
