using System;
using System.Collections.Generic;
using LihuatLib.Dispatching;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Patches
{
    internal static class LibraryPatchInstaller
    {
        internal static void Install(List<string> failures = null)
        {
            InstallStep("TypeMetadataQueries", Mechanisms.TypeMetadataQueries.Install, failures);
            if (LibraryCapabilities.Has(LibraryCapability.WorldArts))
                InstallStep("WorldArtBoundary", WorldArts.WorldArtBoundary.Install, failures);
            if (LibraryPreparation.Required) Patch(failures, typeof(PreparationProgressPatch));
            if (Mechanisms.NuclearModeBoundary.Active) Patch(failures, typeof(NuclearSaveProtectionPatch));
            if (LibraryCapabilities.Has(LibraryCapability.IlDispatch))
                InstallStep("FixedPawnGenerationPatch", FixedPawnGenerationPatch.Install, failures);
            if (LibraryCapabilities.Has(LibraryCapability.Lifecycle))
                InstallStep("DeveloperActionBoundary", Mechanisms.DeveloperActionBoundary.Install, failures);
            if (LibraryCapabilities.Has(LibraryCapability.Lifecycle))
                Patch(failures, typeof(PawnGenerationStepPatch), typeof(PawnGenerationCallbackPatch), typeof(ApparelRemovalContinuationPatch),
                typeof(PlacementCompletionPatch), typeof(PlacementHomeAreaPatch), typeof(DownedBrainLossPatch),
                typeof(ResurrectionPartRestorationPatch), typeof(CorpseSaveOwnershipPatch),
                typeof(LivingFreeColonistsPatch), typeof(StalePawnHolderPatch),
                typeof(WorldPawnRetirementPatch), typeof(WorldPawnDiscardPatch),
                typeof(PawnSilhouettePatch), typeof(PawnBodySilhouettePatch), typeof(TornadoSoundPatch),
                typeof(ShouldDieEntryPatch), typeof(PawnDeathCommitPatch), typeof(RuntimeComponentRemovalPatch), typeof(ColonistMoodPatch),
                typeof(EndingWindowPatch), typeof(EndingCreditsPatch), typeof(EndingGameOverPatch));
            bool domains = LibraryCapabilities.Has(LibraryCapability.Domains);
            bool starBlood = LibraryCapabilities.Has(LibraryCapability.StarBlood);
            bool hediffs = LibraryCapabilities.Has(LibraryCapability.HediffProtection);
            bool astral = LibraryCapabilities.Has(LibraryCapability.AstralArts);
            bool starPaths = LibraryCapabilities.Has(LibraryCapability.StarPaths);
            bool combat = LibraryCapabilities.Has(LibraryCapability.Combat);
            if (combat || astral)
            {
                Patch(failures, typeof(Presentation.SkillDrawableAdded), typeof(Presentation.SkillDrawableRemoved));
                if (!Configuration.HighMechanismPolicy.NativeProtection) Patch(failures, typeof(Presentation.SkillTargetingPatch));
            }
            if (domains || starBlood || astral || starPaths || combat) Patch(failures, typeof(StarBloodDamagePatch));
            if (domains || starBlood)
                Patch(failures, typeof(RegistrationRemovalPatch), typeof(ListedPawnRemovalPatch),
                    typeof(GriddedPawnRemovalPatch), typeof(CellPawnRemovalPatch), typeof(TooltipArrivalPatch), typeof(TooltipDeparturePatch),
                    typeof(MapSelectionPatch));
            if (starBlood || astral || starPaths || combat) Patch(failures, typeof(StarBloodHediffPatch));
            if (starBlood)
                Patch(failures, typeof(LivingCorpsePatch), typeof(CorpseOccupantPatch), typeof(ProtectedPossessionsPatch));
            if (astral || starPaths) Patch(failures, typeof(AstralInjuryPatch), typeof(AstralGizmosPatch));
            if (domains || astral || starPaths || combat) Patch(failures, typeof(CombatStatPatch));
            if (domains)
                Patch(failures, typeof(ShellCapacityPatch), typeof(DomainShellDamagePatch), typeof(DomainSpawnPatch),
                    typeof(CounterCastPatch), typeof(DomainPositionPatch), typeof(DomainTeleportPatch),
                    typeof(DomainShellOverlayPatch), typeof(DomainShellSelectionPatch), typeof(DomainShellLabelPatch),
                    typeof(DomainScalePatch), typeof(CounterBurstPatch),
                    typeof(DomainShellPlacementPatch), typeof(DomainShellVisionPatch), typeof(StageEffectPatch), typeof(ChangedHediffEffectPatch));
            if (domains) Patch(failures, typeof(DomainBarrierProjectilePatch), typeof(DomainBarrierExplosionPatch),
                typeof(DomainBarrierLightningPatch), typeof(DomainBarrierFalloutPatch), typeof(DomainBarrierToxicPatch),
                typeof(DomainBarrierPrecipitationPatch), typeof(DomainBarrierTemperaturePatch), typeof(DomainBarrierRainPatch));
            if (hediffs) Patch(failures, typeof(PinnedHediffClearPatch));
            if (domains || hediffs) Patch(failures, typeof(RemovedHediffEffectPatch));
        }

        internal static void InstallOptionalCompatibility(List<string> optionalFailures = null)
        {
            InstallOptionalStep("MissingPartCompatibility", Integrations.MissingPartCompatibility.Install, optionalFailures);
            InstallOptionalStep("OberoniaIncidentCompatibility", Integrations.OberoniaIncidentCompatibility.Install, optionalFailures);
            InstallOptionalStep("BackstoryAssignmentCompatibility", Integrations.BackstoryAssignmentCompatibility.Install, optionalFailures);
            InstallOptionalStep("RatkinWatchCompatibility", Integrations.RatkinWatchCompatibility.Install, optionalFailures);
            if (LibraryCapabilities.Has(LibraryCapability.Domains))
                InstallOptionalStep("QuestDomainCompatibility", Integrations.QuestDomainCompatibility.Install, optionalFailures);
        }

        private static void InstallOptionalStep(string name, Action action, List<string> optionalFailures)
        {
            try { action(); }
            catch (Exception error)
            {
                string detail = name + " (" + error.GetType().Name + ": " + error.Message + ")";
                optionalFailures?.Add(detail);
                Log.Warning("[LihuatLib.Startup] Optional compatibility patch failed (non-fatal): " + detail);
            }
        }

        private static void Patch(List<string> failures, params Type[] adapters)
        {
            for (int i = 0; i < adapters.Length; i++)
            {
                Type adapter = adapters[i];
                InstallStep(adapter.Name, () => NativeDispatcher.Install(adapter), failures);
            }
        }

        private static void InstallStep(string name, Action action, List<string> failures)
        {
            try { action(); }
            catch (Exception error)
            {
                string detail = name + " (" + error.GetType().Name + ": " + error.Message + ")";
                failures?.Add(detail);
                Log.Warning("[LihuatLib.Startup] Patch adapter failed (isolated): " + detail);
            }
        }
    }
}
