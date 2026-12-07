using LihuatLib.Core;
using RimWorld;
using Verse;

namespace LihuatLib.StarPaths
{
    internal static class StarPathStats
    {
        internal static void Apply(StarPathService service, StatDef stat, ref StatEffectSubject target, ref float value)
        {
            Pawn pawn = target.Pawn;
            bool equipment = pawn is null;
            pawn ??= target.EquipmentOwner;
            StarPathSubject subject = service.Find(pawn);
            if (service.Active(subject) && subject.Effects.Stats.TryGetValue(stat, out StarPathStatEffect effect)
                && effect.Equipment == equipment) value = effect.Apply(value);
        }

        internal static void Invalidate(Pawn pawn, StarPathEffects effects)
        {
            if (pawn == null) return;
            foreach (StatDef stat in effects.Stats.Keys)
            {
                stat.Worker.ClearCacheForThing(pawn);
                var weapons = pawn.equipment?.AllEquipmentListForReading;
                if (weapons != null) foreach (ThingWithComps weapon in weapons) stat.Worker.ClearCacheForThing(weapon);
            }
        }
    }
}
