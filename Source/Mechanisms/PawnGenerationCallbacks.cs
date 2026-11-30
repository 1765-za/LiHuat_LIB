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
            [AccessTools.Method(typeof(Hediff), nameof(Hediff.Notify_Downed))] = AccessTools.Method(typeof(PawnGenerationCallbacks), nameof(Downed))
        };

        internal static MethodInfo Replacement(MethodInfo method) => replacements.TryGetValue(method, out MethodInfo replacement) ? replacement : null;

        private static void Tick(ThingComp comp)
        {
            try { comp.CompTick(); }
            catch (RegenerationDeniedException) { }
        }

        private static void TickInterval(ThingComp comp, int delta)
        {
            try { comp.CompTickInterval(delta); }
            catch (RegenerationDeniedException) { }
        }

        private static void TickRare(ThingComp comp)
        {
            try { comp.CompTickRare(); }
            catch (RegenerationDeniedException) { }
        }

        private static void TickLong(ThingComp comp)
        {
            try { comp.CompTickLong(); }
            catch (RegenerationDeniedException) { }
        }

        private static void Downed(Hediff hediff)
        {
            try { hediff.Notify_Downed(); }
            catch (RegenerationDeniedException) { }
        }
    }
}
