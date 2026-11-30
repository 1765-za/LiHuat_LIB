using System;
using System.Collections.Generic;
using System.Xml;
using LihuatLib.StarPaths;
using Verse;

namespace LihuatLib.SkillTrees
{
    internal static class SkillTreeSaveUpgrade
    {
        private static readonly Dictionary<string, int[]> LegacyCosts = new(StringComparer.Ordinal)
        {
            ["Lihuat_StarPathAdvanced"] = new[] { 2, 5, 9 },
            ["Lihuat_StarPathSpecialized"] = new[] { 3, 7, 12 },
            ["Lihuat_StarPathTrue"] = new[] { 5, 11, 19 },
            ["Lihuat_StarPathResistance"] = new[] { 2, 5, 9 },
            ["Lihuat_AstralSkillReserve"] = new[] { 1, 2, 4 },
            ["Lihuat_AstralSkillMeditation"] = new[] { 2, 4, 7 },
            ["Lihuat_AstralSkillWarp"] = new[] { 1, 3, 6 },
            ["Lihuat_AstralSkillHaste"] = new[] { 2, 5, 9 },
            ["Lihuat_AstralSkillRally"] = new[] { 3, 7, 12 },
            ["Lihuat_AstralSkillBolt"] = new[] { 1, 3, 6 },
            ["Lihuat_AstralSkillNova"] = new[] { 2, 5, 9 },
            ["Lihuat_AstralSkillLance"] = new[] { 3, 7, 12 },
            ["Lihuat_AstralSkillBarrier"] = new[] { 1, 3, 6 },
            ["Lihuat_AstralSkillBastion"] = new[] { 2, 5, 9 },
            ["Lihuat_AstralSkillStasis"] = new[] { 3, 7, 12 },
            ["Lihuat_AstralSkillMend"] = new[] { 1, 3, 6 },
            ["Lihuat_AstralSkillRejuvenate"] = new[] { 2, 5, 9 },
            ["Lihuat_AstralSkillRain"] = new[] { 3, 7, 12 }
        };

        internal static bool KeepUnversioned(StarPathTreeDef layout, int revision, XmlNode investments)
        {
            if (revision != 0 || layout.saveRevision != 1 || investments == null) return false;
            bool redesigned = false;
            // The redesigned trees were also shipped without a save revision. Keep them only with a purchase the old layout could not contain.
            foreach (XmlNode entry in investments.ChildNodes)
            {
                if (entry is not XmlElement) continue;
                string key = entry["node"]?.InnerText;
                StarPathNodeDef node = key == null ? null : DefDatabase<StarPathNodeDef>.GetNamedSilentFail(key);
                if (node == null || !layout.nodes.Contains(node)
                    || !int.TryParse(entry["rank"]?.InnerText, out int rank) || rank < 1 || rank > node.ranks.Count
                    || !int.TryParse(entry["spent"]?.InnerText, out int spent) || spent < 1) return false;
                if (!LegacyCosts.TryGetValue(key, out int[] oldCosts)) redesigned = true;
                else if (rank > oldCosts.Length || oldCosts[rank - 1] != spent)
                {
                    int cost = 0;
                    for (int i = 0; i < rank; i++) cost += node.ranks[i].cost;
                    if (cost == spent) redesigned = true;
                }
            }
            return redesigned;
        }
    }
}
