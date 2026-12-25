using System;
using System.Collections.Generic;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class LibraryFeatureInstaller
    {
        internal static void Install()
        {
            if (!LibraryCapabilities.Has(LibraryCapability.IlDispatch)) return;
            InstallCore();
            using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
            {
                InstallFeatures();
                scope.Commit();
            }
        }

        internal static void InstallCore(List<string> failures = null)
        {
            if (!LibraryCapabilities.Has(LibraryCapability.IlDispatch)) return;
            InstallStep("StartupHubReclaim", StartupHubReclaim.ReclaimCriticalHubs, failures);
            InstallStep("RuntimeProtectionBootstrap", RuntimeProtectionBootstrap.Install, failures);
            InstallStep("StartupHubPin", StartupHubReclaim.PinProtectedHubs, failures);
            InstallStep("FieldWriteProtection", FieldWriteProtection.Install, failures);
            InstallStep("LifeRetirementGuard.DiscoverFieldGuards", LifeRetirementGuard.DiscoverFieldGuards, failures);
            InstallStep("PreArmingDelegateAudit", PreArmingDelegateAudit.AuditPreloadedAssemblies, failures);
        }

        internal static void InstallFeatures(List<string> failures = null)
        {
            if (!LibraryCapabilities.Has(LibraryCapability.IlDispatch)) return;
            if (LibraryCapabilities.Has(LibraryCapability.StarPaths))
                InstallStep("StarPathHitBoundary", Integrations.StarPathHitBoundary.Install, failures);
            if (LibraryMod.OffscreenRenderDefenseActive)
                InstallStep("OffscreenRenderDefense", OffscreenRenderDefense.Install, failures);
            if (!LibraryCapabilities.Has(LibraryCapability.Lifecycle)) return;
            InstallStep("HarmonyWorkflowCalls", Integrations.HarmonyWorkflowCalls.Install, failures);
            InstallStep("HarmonyLifecycleCopies", Integrations.HarmonyLifecycleCopies.Install, failures);
            InstallStep("LifecycleEntryBoundary", LifecycleEntryBoundary.Install, failures);
            InstallStep("PointerAccessProtection", PointerAccessProtection.Install, failures);
            InstallStep("ComponentIntegrity", ComponentIntegrity.Install, failures);
            InstallStep("NativeAdmissionGuards", NativeAdmissionGuards.Install, failures);
            InstallStep("RegionQueryBoundary", RegionQueryBoundary.Install, failures);
            InstallStep("DepartureBoundary", DepartureBoundary.Install, failures);
            InstallStep("WorldTransferBoundary", WorldTransferBoundary.Install, failures);
            InstallStep("GravshipTransferBoundary", Integrations.GravshipTransferBoundary.Install, failures);
            InstallStep("LordControlBoundary", LordControlBoundary.Install, failures);
            InstallStep("MapRemovalBoundary", MapRemovalBoundary.Install, failures);
            InstallStep("ForcedUnspawnBoundary", ForcedUnspawnBoundary.Install, failures);
            InstallStep("ContainerTransferBoundary", ContainerTransferBoundary.Install, failures);
            InstallStep("KidnapBoundary", KidnapBoundary.Install, failures);
            InstallStep("RestorationBoundary", RestorationBoundary.Install, failures);
            InstallStep("RenderLifecycleBoundary", Presentation.RenderLifecycleBoundary.Install, failures);
            InstallStep("RenderDefenseBoundary", RenderDefenseBoundary.Install, failures);
            InstallStep("SkillTargetingBoundary", Presentation.SkillTargetingBoundary.Install, failures);
            InstallStep("MovementBoundary", MovementBoundary.Install, failures);
            if (LibraryCapabilities.Has(LibraryCapability.Domains))
            {
                InstallStep("ThingRemovalBoundary", ThingRemovalBoundary.Install, failures);
                InstallStep("DomainConfinementBoundary", () => FieldWriteProtection.Register(
                    AccessTools.Method(typeof(DomainConfinementBoundary), nameof(DomainConfinementBoundary.AllowsLocationWrite))), failures);
                InstallStep("PawnFlightBoundary", PawnFlightBoundary.Install, failures);
            }
            if (LibraryCapabilities.Has(LibraryCapability.StarBlood))
            {
                InstallStep("PawnSelectionBoundary", Presentation.PawnSelectionBoundary.Install, failures);
                InstallStep("PawnTickBoundary", StarBlood.PawnTickBoundary.Install, failures);
            }
        }

        internal static void InstallOptionalIntegrations(List<string> optionalFailures = null)
        {
            if (!LibraryCapabilities.Has(LibraryCapability.IlDispatch)) return;
            if (!LibraryCapabilities.Has(LibraryCapability.Lifecycle)) return;
            if (LibraryCapabilities.Has(LibraryCapability.Domains))
            {
                InstallOptionalStep("MiliraFlightIntegration", Integrations.MiliraFlightIntegration.Install, optionalFailures);
                InstallOptionalStep("ThrowFlightIntegration", Integrations.ThrowFlightIntegration.Install, optionalFailures);
                InstallOptionalStep("TerminusDomainIntegration", Integrations.TerminusDomainIntegration.Install, optionalFailures);
            }
        }

        private static void InstallOptionalStep(string name, Action action, List<string> optionalFailures)
        {
            try { action(); }
            catch (Exception error)
            {
                string detail = name + " (" + error.GetType().Name + ": " + error.Message + ")";
                optionalFailures?.Add(detail);
                Log.Warning("[LihuatLib.Startup] Optional compatibility integration failed (non-fatal): " + detail);
            }
        }

        private static void InstallStep(string name, Action action, List<string> failures)
        {
            try { action(); }
            catch (Exception error)
            {
                string detail = name + " (" + error.GetType().Name + ": " + error.Message + ")";
                failures?.Add(detail);
                Log.Warning("[LihuatLib.Startup] Feature boundary failed (isolated): " + detail);
            }
        }
    }
}
