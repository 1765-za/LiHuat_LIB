using HarmonyLib;
using LihuatLib.Core;

namespace LihuatLib.Mechanisms
{
    internal static class LibraryFeatureInstaller
    {
        internal static void Install()
        {
            if (!LibraryCapabilities.Has(LibraryCapability.IlDispatch)) return;
            InstallCore();
            using (var scope = NativeIlGuards.InstallScope())
            {
                InstallFeatures();
                scope.Commit();
            }
        }

        internal static void InstallCore()
        {
            if (!LibraryCapabilities.Has(LibraryCapability.IlDispatch)) return;
            RuntimeProtectionBootstrap.Install();
            FieldWriteProtection.Install();
            LifeRetirementGuard.DiscoverFieldGuards();
        }

        internal static void InstallFeatures()
        {
            if (!LibraryCapabilities.Has(LibraryCapability.IlDispatch)) return;
            if (LibraryCapabilities.Has(LibraryCapability.StarPaths)) Integrations.StarPathHitBoundary.Install();
            if (!LibraryCapabilities.Has(LibraryCapability.Lifecycle)) return;
            Integrations.HarmonyWorkflowCalls.Install();
            Integrations.HarmonyLifecycleCopies.Install();
            LifecycleEntryBoundary.Install();
            PointerAccessProtection.Install();
            ComponentIntegrity.Install();
            NativeAdmissionGuards.Install();
            RegionQueryBoundary.Install();
            DepartureBoundary.Install();
            WorldTransferBoundary.Install();
            Integrations.GravshipTransferBoundary.Install();
            LordControlBoundary.Install();
            MapRemovalBoundary.Install();
            ForcedUnspawnBoundary.Install();
            ContainerTransferBoundary.Install();
            KidnapBoundary.Install();
            RestorationBoundary.Install();
            Presentation.RenderLifecycleBoundary.Install();
            RenderDefenseBoundary.Install();
            Presentation.SkillTargetingBoundary.Install();
            MovementBoundary.Install();
            if (LibraryCapabilities.Has(LibraryCapability.Domains))
            {
                ThingRemovalBoundary.Install();
                FieldWriteProtection.Register(AccessTools.Method(typeof(DomainConfinementBoundary), nameof(DomainConfinementBoundary.AllowsLocationWrite)));
                PawnFlightBoundary.Install();
                Integrations.MiliraFlightIntegration.Install();
                Integrations.ThrowFlightIntegration.Install();
            }
            if (LibraryCapabilities.Has(LibraryCapability.StarBlood))
            {
                Presentation.PawnSelectionBoundary.Install();
                StarBlood.PawnTickBoundary.Install();
            }
        }
    }
}
