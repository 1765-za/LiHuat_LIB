using LihuatLib.StarPaths;

namespace LihuatLib.SkillTrees
{
    internal static class SkillTreeProgression
    {
        internal static string Failure(StarPathAccount account, StarPathTreeDef tree, StarPathNodeDef node, bool available)
        {
            if (!available || node == null || !tree.nodes.Contains(node)) return "Lihuat_StarPathUnavailable";
            int current = account.Rank(node);
            if (current >= node.ranks.Count) return "Lihuat_StarPathMastered";
            if (account.Level < node.ranks[current].level) return "Lihuat_StarPathNeedLevel";
            if (HasExclusiveConflict(account, tree, node)) return "Lihuat_StarPathExclusiveLocked";
            foreach (StarPathRequirement requirement in node.requirements)
                if (account.Rank(requirement.node) < requirement.rank) return "Lihuat_StarPathNeedPrerequisite";
            return null;
        }

        internal static bool HasExclusiveConflict(StarPathAccount account, StarPathTreeDef tree, StarPathNodeDef node)
        {
            if (string.IsNullOrEmpty(node.exclusiveGroup)) return false;
            foreach (StarPathInvestment investment in account.Investments)
                if (investment.Node != node && investment.Rank > 0
                    && string.Equals(investment.Node.exclusiveGroup, node.exclusiveGroup, System.StringComparison.Ordinal))
                    return true;
            return false;
        }

        internal static string Points(StarPathAccount account, StarPathNodeDef node)
            => account.AvailablePoints < node.ranks[account.Rank(node)].cost ? "Lihuat_StarPathNeedPoints" : null;
    }
}
