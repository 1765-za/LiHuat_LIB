using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Integrations
{
    internal static class TerminusDomainIntegration
    {
        private sealed class Aim { internal int? MapId; }
        private static readonly ConditionalWeakTable<ThingComp, Aim> aims = new();

        internal static void Install()
        {
            var type = AccessTools.TypeByName("MechanicalScourge.CompTerminusBoss");
            if (type == null) return;

            var summon = AccessTools.DeclaredMethod(type, "TrySummonAllModTop3Mechs", new[] { typeof(Pawn) });
            if (summon != null)
                NativeIlGuards.Guard(summon, AccessTools.Method(typeof(TerminusDomainIntegration), nameof(CanSummon)), 1);

            var update = AccessTools.DeclaredMethod(type, "UpdateExtinctionBeamState", new[] { typeof(Pawn) });
            if (update != null && AccessTools.Field(type, "extinctionState")?.FieldType == typeof(int)
                && AccessTools.Field(type, "extinctionTimerTicks")?.FieldType == typeof(int)
                && AccessTools.Field(type, "extinctionTargetCell")?.FieldType == typeof(IntVec3))
                NativeDispatcher.Register(update, prefix: new DispatchMethod(typeof(TerminusDomainIntegration), nameof(CheckAim)));
        }

        private static bool CanSummon(Pawn boss)
        {
            if (boss?.Map is not Map map) return false;
            var game = LihuatGame.Current;
            return game == null || game.Domains.AllowsSpawn(null, map) && game.Regeneration.TryAdmitGeneration();
        }

        private static void CheckAim(ThingComp __instance, Pawn __0, ref int ___extinctionState,
            ref int ___extinctionTimerTicks, ref IntVec3 ___extinctionTargetCell)
        {
            if (__0?.Map is not Map map) return;
            Aim aim = aims.GetValue(__instance, static _ => new Aim());
            bool changed = aim.MapId.HasValue && aim.MapId.Value != map.uniqueID;
            aim.MapId = map.uniqueID;
            // A locked cell belongs to one map even when the same coordinates fit on both.
            if (___extinctionState != 1 || !changed && ___extinctionTargetCell.InBounds(map)) return;
            ___extinctionState = 0;
            ___extinctionTimerTicks = 0;
            ___extinctionTargetCell = IntVec3.Invalid;
        }
    }
}
