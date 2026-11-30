using System;
using System.Text;
using LihuatLib.Configuration;
using LihuatLib.StarPaths;
using Verse;

namespace LihuatLib.Presentation
{
    internal static class StarPathDescription
    {
        internal static string Effects(StarPathRank rank)
        {
            var text = new StringBuilder();
            Share(text, "Lihuat_StarPathAdvanced", rank.advanced);
            Share(text, "Lihuat_StarPathSpecialized", rank.specialized);
            Share(text, "Lihuat_StarPathTrue", rank.trueDamage, GameplayMechanic.TrueDamage);
            Share(text, "Lihuat_StarPathGlobal", rank.globalReduction);
            Share(text, "Lihuat_StarPathPenetration", rank.penetration);
            if (rank.guaranteedHit) text.Append("Lihuat_StarPathGuaranteedHit".Translate())
                .AppendLine(Status(GameplayMechanic.GuaranteedHit));
            if (rank.advancedIncoming != 1f) text.AppendLine("Lihuat_StarPathAdvancedIncoming".Translate(rank.advancedIncoming.ToStringPercent()));
            if (rank.specializedIncoming != 1f) text.AppendLine("Lihuat_StarPathSpecializedIncoming".Translate(rank.specializedIncoming.ToStringPercent()));

            if (rank.sunderDomain > 0f) text.AppendLine("Lihuat_StarPathSunderDomain".Translate(rank.sunderDomain.ToString("0")));
            if (rank.executeThreshold > 0f) text.AppendLine("Lihuat_StarPathExecuteEffect".Translate(rank.executeThreshold.ToStringPercent(), rank.executeBonus.ToStringPercent()));
            if (rank.echoEveryHits > 0) text.AppendLine("Lihuat_StarPathEchoEffect".Translate(rank.echoEveryHits, rank.echoFraction.ToStringPercent()));
            if (rank.partDamageCap > 0f) text.AppendLine("Lihuat_StarPathPartCapEffect".Translate(rank.partDamageCap.ToStringPercent()));
            if (rank.counterPulseDamage > 0f) text.AppendLine("Lihuat_StarPathCounterPulseEffect".Translate(rank.counterPulseDamage.ToString("0"), (rank.counterPulseCooldownTicks / 60f).ToString("0")));
            if (rank.phaseDodgeCooldownTicks > 0) text.AppendLine("Lihuat_StarPathPhaseDodgeEffect".Translate((rank.phaseDodgeCooldownTicks / 60f).ToString("0")));
            if (rank.firstStrikeStunTicks > 0) text.AppendLine("Lihuat_StarPathFirstStrikeEffect".Translate(rank.firstStrikeBonus.ToStringPercent(), (rank.firstStrikeStunTicks / 60f).ToString("0.#")));

            foreach (StarPathStat modifier in rank.stats)
            {
                string value = modifier.offset != 0f ? "Lihuat_StarPathPercentagePoints".Translate(
                    (modifier.offset > 0f ? "+" : "") + (modifier.offset * 100f).ToString("0.##")).ToString()
                    : (modifier.factor - 1f >= 0f ? "+" : "") + (modifier.factor - 1f).ToStringPercent();
                text.AppendLine(modifier.stat.LabelCap + "  " + value);
            }
            return text.ToString().TrimEnd();
        }

        private static void Share(StringBuilder text, string key, float fraction, GameplayMechanic mechanic = GameplayMechanic.None)
        { if (fraction > 0f) text.Append(key.Translate(fraction.ToStringPercent())).AppendLine(Status(mechanic)); }

        private static string Status(GameplayMechanic mechanic) => LibraryMod.Mechanics.Allows(mechanic)
            ? string.Empty : "Lihuat_MechanismInactive".Translate().ToString();

        internal static string Detail(StarPathAccount account, StarPathNodeDef node, Func<StarPathNodeDef, int, string> effects)
        {
            var text = new StringBuilder(node.descriptionKey.Translate().ToString());
            if (!string.IsNullOrEmpty(node.exclusiveGroup))
                text.Append("\n\n").Append("Lihuat_StarPathExclusiveHint".Translate());
            int rank = account.Rank(node);
            if (rank > 0) text.Append("\n\n").AppendLine("Lihuat_StarPathCurrent".Translate()).Append(effects(node, rank - 1));
            if (rank < node.ranks.Count)
            {
                StarPathRank next = node.ranks[rank];
                text.Append("\n\n").AppendLine("Lihuat_StarPathNext".Translate()).Append(effects(node, rank));
                text.Append("\n\n").Append("Lihuat_StarPathLevelRequirement".Translate(next.level));
                foreach (StarPathRequirement requirement in node.requirements)
                    text.Append('\n').Append("Lihuat_StarPathPrerequisite".Translate(requirement.node.Title, requirement.rank));
            }
            return text.ToString();
        }
    }
}
