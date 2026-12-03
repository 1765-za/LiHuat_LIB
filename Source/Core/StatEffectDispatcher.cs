using RimWorld;

namespace LihuatLib.Core
{
    internal static class StatEffectDispatcher
    {
        internal static void Apply(StatDef stat, StatRequest request, ref float value)
        {
            LihuatGame game = LihuatGame.Current;
            if (game == null) return;
            if (LibraryCapabilities.Has(LibraryCapability.AstralArts))
            {
                AstralArts.AstralEnhancementStats.Apply(game.AstralArts, stat, request, ref value);
                AstralArts.AstralBuffStats.Apply(game.AstralArts.SpellRuntime, stat, request, ref value);
            }
            if (LibraryCapabilities.Has(LibraryCapability.StarPaths)) StarPaths.StarPathStats.Apply(game.StarPaths, stat, request, ref value);
            if (LibraryCapabilities.Has(LibraryCapability.Domains)) Domains.DomainStatRules.ApplyPressure(game.Domains, stat, request, ref value);
            game.StatLimits.Apply(stat, request.Thing as Verse.Pawn, ref value);
        }
    }
}
