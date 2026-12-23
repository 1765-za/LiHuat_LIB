using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static class LoadingQueryBoundary
    {
        private static readonly Dictionary<string, Type> names = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Type> shortNames = new(StringComparer.Ordinal);
        private static readonly AccessTools.FieldRef<Dictionary<Type, List<Type>>> cachedTypesWithAttribute =
            AccessTools.StaticFieldRefAccess<Dictionary<Type, List<Type>>>(AccessTools.Field(typeof(GenTypes), "cachedTypesWithAttribute"));
        private static List<Type> knownTypes;
        private static Type[] defTypes;
        private static string[] namespaces;
        private static Func<string, string, Type> parseType;

        internal static void Install(ModRegistrationSession session)
        {
            knownTypes = session.KnownTypes.ToList();
            namespaces = GenTypes.IgnoredNamespaceNames.ToArray();
            Index(knownTypes);
            defTypes = knownTypes.Where(type => !type.IsAbstract && typeof(Def).IsAssignableFrom(type) && type != typeof(Def)
                && !HasConcreteDefParent(type)).ToArray();
            DefinitionLoadBoundary.Registry.TrackCollection(knownTypes, typeof(LoadingQueryBoundary), false);
            DefinitionLoadBoundary.Registry.TrackCollection(defTypes, typeof(LoadingQueryBoundary), false);
            parseType = IndependentIl.Clone(AccessTools.Method(typeof(GenTypes), "GetTypeInAnyAssemblyInt")).CreateDelegate<Func<string, string, Type>>();
            InstallEntries();
        }
        private static void Index(IEnumerable<Type> types)
        {
            foreach (Type type in types)
            {
                if (type.FullName == null) continue;
                names.TryAdd(type.FullName, type);
                if (type.AssemblyQualifiedName != null) names.TryAdd(type.AssemblyQualifiedName, type);
                if (type.Namespace != null && namespaces.Contains(type.Namespace))
                    shortNames.TryAdd(type.FullName.Substring(type.Namespace.Length + 1), type);
            }
        }
        internal static void AddTypes(Type[] added)
        {
            using var write = new DefinitionWriteScope(typeof(LoadingQueryBoundary));
            knownTypes.AddRange(added);
            Index(added);
            defTypes = knownTypes.Where(type => !type.IsAbstract && typeof(Def).IsAssignableFrom(type) && type != typeof(Def)
                && !HasConcreteDefParent(type)).ToArray();
            DefinitionLoadBoundary.Registry.RefreshCollection(knownTypes);
            DefinitionLoadBoundary.Registry.TrackCollection(defTypes, typeof(LoadingQueryBoundary), false);
        }
        private static void InstallEntries()
        {
            foreach (MethodInfo method in typeof(DefDatabase<>).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (method.Name.StartsWith("get_", StringComparison.Ordinal) || method.Name is "GetNamed" or "GetNamedSilentFail" or "GetByShortHash" or "GetRandom" or "ResolveAllReferences") Preserve(method);
            foreach (MethodInfo method in typeof(GenDefDatabase).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                if (method.Name != nameof(GenDefDatabase.AllDefTypesWithDatabases)) Preserve(method);
            foreach (string name in new[] { "GetTypeInAnyAssemblyInt", "GetTypeInAnyAssemblyRaw", "TryGetMixedAssemblyGenericType" }) Preserve(AccessTools.Method(typeof(GenTypes), name));
            Redirect(AccessTools.PropertyGetter(typeof(GenTypes), nameof(GenTypes.AllTypes)), nameof(AllTypes));
            Redirect(AccessTools.Method(typeof(GenTypes), nameof(GenTypes.GetTypeInAnyAssembly)), nameof(Resolve));
            Redirect(AccessTools.Method(typeof(GenDefDatabase), nameof(GenDefDatabase.AllDefTypesWithDatabases)), nameof(DefTypes));
            MethodInfo allWithAttribute = typeof(GenTypes).GetMethod(nameof(GenTypes.AllTypesWithAttribute), BindingFlags.Public | BindingFlags.Static);
            if (allWithAttribute != null)
                NativeDispatcher.Register(allWithAttribute,
                    postfix: new DispatchMethod(typeof(LoadingQueryBoundary), nameof(AfterAllTypesWithAttribute)) { order = 42401 });
            Preserve(AccessTools.Method(typeof(DirectXmlToObjectNew), nameof(DirectXmlToObjectNew.DefFromNodeNew)));
        }
        private static void AfterAllTypesWithAttribute(List<Type> __result)
        {
            if (__result == null) return;
            Dictionary<Type, List<Type>> cache = cachedTypesWithAttribute();
            if (cache != null && cache.TryGetValue(typeof(StaticConstructorOnStartup), out List<Type> startupList)
                && ReferenceEquals(__result, startupList))
            {
                DefinitionLoadBoundary.EnsureStartupTypesOrdered(__result);
            }
        }
        private static bool HasConcreteDefParent(Type type)
        {
            for (Type parent = type.BaseType; parent != null && parent != typeof(Def); parent = parent.BaseType)
                if (!parent.IsAbstract) return true;
            return false;
        }
        private static List<Type> AllTypes() => knownTypes;
        private static IEnumerable<Type> DefTypes() => defTypes;
        private static Type Resolve(string typeName, string namespaceIfAmbiguous)
        {
            if ((namespaceIfAmbiguous == null || namespaces.Contains(namespaceIfAmbiguous)) && shortNames.TryGetValue(typeName, out Type type)) return type;
            if (names.TryGetValue(typeName, out type)) return type;
            if (!string.IsNullOrEmpty(namespaceIfAmbiguous) && namespaces.Contains(namespaceIfAmbiguous)
                && names.TryGetValue(namespaceIfAmbiguous + "." + typeName, out type)) return type;
            foreach (string space in namespaces) if (names.TryGetValue(space + "." + typeName, out type)) return type;
            return parseType(typeName, namespaceIfAmbiguous);
        }
        private static void Preserve(MethodInfo method)
        {
            if (GenericMethodIdentity.Applies(method))
                NativeDispatcher.Register(method, transpiler: new DispatchMethod(typeof(LoadingQueryBoundary), nameof(Source)) { order = 42400 });
            else NativeIlGuards.RegisterLayer(method, typeof(LoadingQueryBoundary).FullName, NativeIlGuards.BodyOrder,
                _ => IndependentIl.Clone(method));
            Type iterator = method.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
            if (iterator != null) Preserve(AccessTools.DeclaredMethod(iterator, "MoveNext"));
        }
        private static IEnumerable<CodeInstruction> Source(IEnumerable<CodeInstruction> instructions) => instructions;
        private static void Redirect(MethodInfo original, string target)
        {
            DynamicMethod call = IndependentIl.New(original);
            ILGenerator il = call.GetILGenerator();
            for (short i = 0; i < IndependentIl.Parameters(original).Length; i++) il.Emit(OpCodes.Ldarg, i);
            il.Emit(OpCodes.Call, AccessTools.Method(typeof(LoadingQueryBoundary), target)); il.Emit(OpCodes.Ret);
            NativeIlGuards.RegisterLayer(original, typeof(LoadingQueryBoundary).FullName, NativeIlGuards.BodyOrder, _ => call);
        }
    }
}
