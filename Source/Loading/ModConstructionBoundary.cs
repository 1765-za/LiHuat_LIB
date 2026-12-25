using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static class ModConstructionBoundary
    {
        private static Action createClasses;
        private static ModRegistrationSession session;
        internal static void Install(ModRegistrationSession registration)
        {
            session = registration;
            MethodInfo create = AccessTools.Method(typeof(LoadedModManager), nameof(LoadedModManager.CreateModClasses));
            MethodInfo discovery = AccessTools.Method(typeof(GenTypes), nameof(GenTypes.InstantiableDescendantsAndSelf));
            MethodInfo register = AccessTools.PropertySetter(typeof(Dictionary<Type, Mod>), "Item");
            createClasses = IndependentIl.Clone(create, (method, _) => method == discovery
                ? AccessTools.Method(typeof(ModConstructionBoundary), nameof(Discover)) : method == register
                ? AccessTools.Method(typeof(ModConstructionBoundary), nameof(Register)) : method).CreateDelegate<Action>();
            DynamicMethod control = IndependentIl.New(create);
            ILGenerator il = control.GetILGenerator();
            il.Emit(OpCodes.Call, AccessTools.Method(typeof(ModConstructionBoundary), nameof(CreateClasses)));
            il.Emit(OpCodes.Ret);
            NativeIlGuards.InstallControls(new[] { create }, new[] { control });
            LoadingRegistryBoundary.Attach(session);
            LoadingRegistryBoundary.Install();
        }
        private static void CreateClasses()
        {
            session.Restore();
            try { createClasses(); }
            finally
            {
                DefinitionLoadBoundary.RefreshTypes(session.RefreshTypes());
                DefinitionLoadBoundary.InstallMutationBoundary();
                session.Restore();
            }
        }
        private static IEnumerable<Type> Discover(Type type) => session.ModTypes(type);
        private static void Register(Dictionary<Type, Mod> target, Type type, Mod instance) => session.Register(type, instance);
    }
}
