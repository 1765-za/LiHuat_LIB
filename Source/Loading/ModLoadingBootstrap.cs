using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using LihuatLib.Configuration;
using LihuatLib.Core;
using LihuatLib.Mechanisms;

namespace LihuatLib.Loading
{
    internal static class ModLoadingBootstrap
    {
        private static bool initialized;
        internal static void Initialize()
        {
            if (initialized) return;
            var capture = (ModLoadingCapture)LihuatLoading.Bootstrap.Take();
            if (capture == null) return;
            var session = new ModRegistrationSession(capture);
            session.Restore();
            LoadingDiagnostics.Open(session.Packs, true);
            Assembly harmony = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "HarmonyMod");
            RuntimeHelpers.RunModuleConstructor(harmony.ManifestModule.ModuleHandle);
            HighMechanismPolicy.Prepare(capture.Settings.DisabledHighMechanisms);
            LibraryCapabilities.Enable(LibraryCapability.IlDispatch | LibraryCapability.RuntimeIl);
            ConsumerAssemblyRegistration.Initialize(session.Packs);
            NativeEntryBackend.Initialize();
            RuntimeProtectionBootstrap.Install();
            using (var scope = NativeIlGuards.InstallScope())
            {
                ModConstructionBoundary.Install(session);
                ModConfigurationBoundary.Install();
                DefinitionLoadBoundary.Install(session);
                scope.Commit();
            }
            initialized = true;
        }
    }
}
