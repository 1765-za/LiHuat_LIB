using RimWorld;
using Verse;

namespace LihuatLib.Core
{
    internal static class StatEffectDispatcher
    {
        internal static void Apply(StatDef stat, StatRequest request, ref float value)
        {
            LihuatGame game = LihuatGame.Current;
            if (game == null) return;
            Thing thing = request.Thing;
            Pawn pawn = thing as Pawn;
            bool astral = LibraryCapabilities.Has(LibraryCapability.AstralArts);
            if (astral && game.AstralArts.HasBoundPawns) AstralArts.AstralEnhancementStats.Apply(game.AstralArts, stat, thing, pawn, ref value);

            // Enhancement permission callbacks can change who holds the item.
            var subject = new StatEffectSubject(thing, pawn);
            if (astral) AstralArts.AstralBuffStats.Apply(game.AstralArts.SpellRuntime, stat, ref subject, ref value);
            if (LibraryCapabilities.Has(LibraryCapability.StarPaths) && game.StarPaths.HasBoundPawns) StarPaths.StarPathStats.Apply(game.StarPaths, stat, ref subject, ref value);
            if (pawn != null && Domains.DomainCoordinator.AnyActiveDomains && LibraryCapabilities.Has(LibraryCapability.Domains)) Domains.DomainStatRules.ApplyPressure(game.Domains, stat, request, ref value);
            game.StatLimits.Apply(stat, pawn, ref value);
        }
    }

    internal struct StatEffectSubject(Thing thing, Pawn pawn)
    {
        private Pawn equipmentOwner;
        private bool ownerResolved;
        internal Pawn Pawn => pawn;

        internal Pawn EquipmentOwner
        {
            get
            {
                if (!ownerResolved)
                {
                    equipmentOwner = (thing?.ParentHolder as Pawn_EquipmentTracker)?.pawn;
                    ownerResolved = true;
                }
                return equipmentOwner;
            }
        }
    }
}
