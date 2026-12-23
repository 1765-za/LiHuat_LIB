using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Xml;
using HarmonyLib;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static class DefinitionLoadBoundary
    {
        private readonly struct PackWrite : IDisposable
        {
            internal readonly ModContentPack Pack;
            internal readonly Def Definition;
            internal readonly bool Active;
            private readonly DefinitionWriteScope scope;
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal PackWrite(ModContentPack pack, Def definition)
            {
                Pack = pack;
                Definition = definition;
                scope = new DefinitionWriteScope(pack);
                Active = true;
            }
            public void Dispose() => scope.Dispose();
        }
        private static readonly object startupOrderSync = new();
        private static ModRegistrationSession registration;
        private static DefinitionRegistry registry;
        private static Action<XmlDocument, Dictionary<XmlNode, LoadableXmlAsset>, bool> parse;
        private static Action constructors;
        [ThreadStatic] private static bool parsing;
        internal static DefinitionRegistry Registry => registry;

        internal static void Install(ModRegistrationSession session)
        {
            registration = session;
            registry = new DefinitionRegistry();
            DefinitionDatabaseBoundary.Install();
            DefinitionCollectionBoundary.Install();
            LoadingQueryBoundary.Install(session);
            MethodInfo parser = AccessTools.Method(typeof(LoadedModManager), nameof(LoadedModManager.ParseAndProcessXML));
            parse = IndependentIl.Clone(parser).CreateDelegate<Action<XmlDocument, Dictionary<XmlNode, LoadableXmlAsset>, bool>>();
            MethodInfo startup = AccessTools.Method(typeof(StaticConstructorOnStartupUtility), nameof(StaticConstructorOnStartupUtility.CallAll));
            constructors = IndependentIl.Clone(startup, (method, _) => method.DeclaringType == typeof(GenTypes)
                && method.Name == nameof(GenTypes.AllTypesWithAttribute) ? AccessTools.Method(typeof(DefinitionLoadBoundary), nameof(StartupTypes)) : method).CreateDelegate<Action>();
            var controls = new Dictionary<MethodInfo, DynamicMethod>();
            foreach (string name in new[] { nameof(LoadedModManager.LoadModXML), nameof(LoadedModManager.CombineIntoUnifiedXML), nameof(LoadedModManager.ApplyPatches) })
            {
                MethodInfo method = AccessTools.Method(typeof(LoadedModManager), name);
                controls.Add(method, IndependentIl.Clone(method));
            }
            foreach (MethodInfo method in new[] {
                AccessTools.Method(typeof(ModContentPack), nameof(ModContentPack.LoadDefs)),
                AccessTools.Method(typeof(DirectXmlLoader), nameof(DirectXmlLoader.XmlAssetsInModFolder)) })
            {
                controls.Add(method, IndependentIl.Clone(method));
                Type iterator = method.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
                if (iterator != null)
                {
                    MethodInfo move = AccessTools.DeclaredMethod(iterator, "MoveNext");
                    controls.Add(move, IndependentIl.Clone(move));
                }
            }
            controls.Add(parser, Forward(parser, nameof(Parse)));
            controls.Add(startup, Forward(startup, nameof(StartConstructors)));
            MethodInfo add = AccessTools.Method(typeof(ModContentPack), nameof(ModContentPack.AddDef));
            controls.Add(add, IlBoundaryEmitter.Scope(add, IndependentIl.Clone(add),
                AccessTools.Method(typeof(DefinitionLoadBoundary), nameof(BeginPackAdd)), new[] { 0, 1 },
                AccessTools.Method(typeof(DefinitionLoadBoundary), nameof(EndPackAdd)), Array.Empty<int>()));
            MethodInfo clear = AccessTools.Method(typeof(ModContentPack), nameof(ModContentPack.ClearDefs));
            controls.Add(clear, IndependentIl.Guard(clear, IndependentIl.Clone(clear),
                AccessTools.Method(typeof(DefinitionLoadBoundary), nameof(AllowClear)), new[] { 0 }));
            foreach (var control in controls)
                NativeIlGuards.RegisterLayer(control.Key, typeof(DefinitionLoadBoundary).FullName, NativeIlGuards.BodyOrder,
                    _ => control.Value);
            MethodInfo readXml = AccessTools.Method(typeof(LoadedModManager), nameof(LoadedModManager.LoadModXML));
            NativeIlGuards.RegisterLayer(readXml, typeof(LoadingInitializationCallbacks).FullName, NativeIlGuards.ScopeOrder,
                body => BeforeRead(readXml, body));
            DefinitionMutationBoundary.Install(session.KnownTypes);
        }
        private static DynamicMethod BeforeRead(MethodInfo original, MethodInfo body)
        {
            DynamicMethod wrapper = IndependentIl.New(original);
            ILGenerator il = wrapper.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, AccessTools.Method(typeof(DefinitionLoadBoundary), nameof(PrepareRead)));
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, body); il.Emit(OpCodes.Ret);
            return wrapper;
        }
        private static void PrepareRead(bool hotReload)
        {
            LoadingInitializationCallbacks.BeforeXml(hotReload);
            RefreshTypes(registration.RefreshTypes());
            registration.Restore();
            NivarianResearchCompatibility.Install(registration);
        }
        private static DynamicMethod Forward(MethodInfo original, string target)
        {
            DynamicMethod result = IndependentIl.New(original);
            ILGenerator il = result.GetILGenerator();
            for (short i = 0; i < IndependentIl.Parameters(original).Length; i++) il.Emit(OpCodes.Ldarg, i);
            il.Emit(OpCodes.Call, AccessTools.Method(typeof(DefinitionLoadBoundary), target));
            il.Emit(OpCodes.Ret);
            return result;
        }
        private static void Parse(XmlDocument document, Dictionary<XmlNode, LoadableXmlAsset> assets, bool hotReload)
        {
            bool previous = parsing;
            parsing = true;
            registry.BeginParse();
            try { registration.Restore(); parse(document, assets, hotReload); }
            finally { registry.EndParse(); parsing = previous; registry.CapturePacks(registration.Packs); }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool BeginPackAdd(ModContentPack pack, Def definition, out PackWrite state)
        {
            state = default;
            if (!parsing && !registry.CanAdd(pack, definition)) return false;
            state = new PackWrite(pack, definition);
            registry.PreparePack(pack, definition, parsing);
            return true;
        }
        private static void EndPackAdd(PackWrite state)
        {
            if (!state.Active) return;
            try { registry.OnPackAdded(state.Pack, state.Definition); }
            finally { state.Dispose(); }
        }
        private static bool AllowClear(ModContentPack pack) => DefinitionWriteScope.Allows(pack) || parsing;
        private static List<Type> StartupTypes() => registration.KnownTypes
            .Where(type => type.IsDefined(typeof(StaticConstructorOnStartup), false))
            .OrderBy(StartupPriority)
            .ToList();
        internal static void EnsureStartupTypesOrdered(List<Type> target)
        {
            if (target == null || registration == null) return;
            lock (startupOrderSync)
            {
                Core.LibraryCapabilities.TransitionToMainStartupThread();
                RefreshTypes(registration.RefreshTypes());
                registry?.CapturePacks(registration.Packs);
                var existing = new HashSet<Type>(target);
                foreach (Type type in registration.KnownTypes)
                    if (type.IsDefined(typeof(StaticConstructorOnStartup), false) && existing.Add(type))
                        target.Add(type);
                List<Type> ordered = target.OrderBy(StartupPriority).ToList();
                target.Clear();
                target.AddRange(ordered);
            }
        }
        private static int StartupPriority(Type type)
        {
            Assembly assembly = type.Assembly;
            if (assembly == typeof(Pawn).Assembly) return 0;
            if (assembly.GetName().Name == "HarmonyMod") return 1;
            if (type == typeof(LibraryBootstrap)) return 2;
            if (assembly == typeof(LibraryBootstrap).Assembly) return 3;
            if (Core.InfrastructureAssemblies.ContainsUnobserved(assembly)) return 4;
            return 5;
        }
        internal static void RefreshTypes(Type[] added)
        {
            if (registry == null || added.Length == 0) return;
            LoadingQueryBoundary.AddTypes(added);
            using (var scope = NativeIlGuards.InstallScope())
            {
                DefinitionMutationBoundary.Install(added);
                scope.Commit();
            }
        }
        private static void StartConstructors()
        {
            StartupLifecycleBoundary.AllowStartupConstructors();
            Core.LibraryCapabilities.TransitionToMainStartupThread();
            RefreshTypes(registration.RefreshTypes());
            registry.CapturePacks(registration.Packs);
            try { constructors(); }
            finally { registration.DetachWatcher(); }
        }
    }
}
