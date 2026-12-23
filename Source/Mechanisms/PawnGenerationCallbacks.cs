using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class PawnGenerationCallbacks
    {
        private static readonly Dictionary<MethodInfo, MethodInfo> replacements = new()
        {
            [AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTick))] = AccessTools.Method(typeof(PawnGenerationCallbacks), nameof(Tick)),
            [AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTickInterval))] = AccessTools.Method(typeof(PawnGenerationCallbacks), nameof(TickInterval)),
            [AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTickRare))] = AccessTools.Method(typeof(PawnGenerationCallbacks), nameof(TickRare)),
            [AccessTools.Method(typeof(ThingComp), nameof(ThingComp.CompTickLong))] = AccessTools.Method(typeof(PawnGenerationCallbacks), nameof(TickLong)),
            [AccessTools.Method(typeof(ThingComp), nameof(ThingComp.PostPostApplyDamage))] = AccessTools.Method(typeof(PawnGenerationCallbacks), nameof(PostApplyDamage)),
            [AccessTools.Method(typeof(ThingComp), nameof(ThingComp.PostDestroy))] = AccessTools.Method(typeof(PawnGenerationCallbacks), nameof(PostDestroy)),
            [AccessTools.Method(typeof(Hediff), nameof(Hediff.Notify_Downed))] = AccessTools.Method(typeof(PawnGenerationCallbacks), nameof(Downed))
        };

        internal static MethodInfo Replacement(MethodInfo method) => replacements.TryGetValue(method, out MethodInfo replacement) ? replacement : null;

        private static void Tick(ThingComp comp)
        {
            if (PawnGenerationBoundary.InCancellationScope)
            {
                try { comp.CompTick(); }
                catch (RegenerationDeniedException) { }
                return;
            }
            using var _ = new PawnGenerationBoundary.CancellationScope(true);
            try { comp.CompTick(); }
            catch (RegenerationDeniedException) { }
        }

        private static void TickInterval(ThingComp comp, int delta)
        {
            if (PawnGenerationBoundary.InCancellationScope)
            {
                try { comp.CompTickInterval(delta); }
                catch (RegenerationDeniedException) { }
                return;
            }
            using var _ = new PawnGenerationBoundary.CancellationScope(true);
            try { comp.CompTickInterval(delta); }
            catch (RegenerationDeniedException) { }
        }

        private static void TickRare(ThingComp comp)
        {
            if (PawnGenerationBoundary.InCancellationScope)
            {
                try { comp.CompTickRare(); }
                catch (RegenerationDeniedException) { }
                return;
            }
            using var _ = new PawnGenerationBoundary.CancellationScope(true);
            try { comp.CompTickRare(); }
            catch (RegenerationDeniedException) { }
        }

        private static void TickLong(ThingComp comp)
        {
            if (PawnGenerationBoundary.InCancellationScope)
            {
                try { comp.CompTickLong(); }
                catch (RegenerationDeniedException) { }
                return;
            }
            using var _ = new PawnGenerationBoundary.CancellationScope(true);
            try { comp.CompTickLong(); }
            catch (RegenerationDeniedException) { }
        }

        private static void PostApplyDamage(ThingComp comp, DamageInfo dinfo, float totalDamageDealt)
        {
            if (PawnGenerationBoundary.InCancellationScope)
            {
                try { comp.PostPostApplyDamage(dinfo, totalDamageDealt); }
                catch (RegenerationDeniedException) { }
                return;
            }
            using var _ = new PawnGenerationBoundary.CancellationScope(true);
            try { comp.PostPostApplyDamage(dinfo, totalDamageDealt); }
            catch (RegenerationDeniedException) { }
        }

        private static void PostDestroy(ThingComp comp, DestroyMode mode, Map previousMap)
        {
            if (PawnGenerationBoundary.InCancellationScope)
            {
                try { comp.PostDestroy(mode, previousMap); }
                catch (RegenerationDeniedException) { }
                return;
            }
            using var _ = new PawnGenerationBoundary.CancellationScope(true);
            try { comp.PostDestroy(mode, previousMap); }
            catch (RegenerationDeniedException) { }
        }

        private static void Downed(Hediff hediff)
        {
            if (PawnGenerationBoundary.InCancellationScope)
            {
                try { hediff.Notify_Downed(); }
                catch (RegenerationDeniedException) { }
                return;
            }
            using var _ = new PawnGenerationBoundary.CancellationScope(true);
            try { hediff.Notify_Downed(); }
            catch (RegenerationDeniedException) { }
        }
    }
}
