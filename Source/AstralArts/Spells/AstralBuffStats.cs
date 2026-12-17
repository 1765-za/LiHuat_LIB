using LihuatLib.Core;
using RimWorld;
using Verse;

namespace LihuatLib.AstralArts
{
    internal static class AstralBuffStats
    {
        internal static void Apply(AstralSpellRuntime runtime, StatDef stat, ref StatEffectSubject subject, ref float value)
        {
            if (!runtime.HasActiveEntries) return;
            string name = stat.defName;
            bool weapon = name == "RangedWeapon_DamageMultiplier" || name == "RangedWeapon_Cooldown";
            if (!weapon && name != "MoveSpeed" && name != "MeleeDamageFactor" && name != "MeleeCooldownFactor" && name != "AimingDelayFactor") return;
            Pawn pawn = weapon ? subject.EquipmentOwner : subject.Pawn;
            if (pawn == null) return;
            if (name == "MoveSpeed") value *= runtime.Active(pawn, AstralSpellKind.Haste)?.MoveFactor ?? 1f;
            else
            {
                AstralTimedEffect rally = runtime.Active(pawn, AstralSpellKind.Rally);
                if (rally != null) value *= name == "MeleeDamageFactor" || name == "RangedWeapon_DamageMultiplier" ? rally.DamageFactor : rally.AimFactor;
            }
        }
    }
}
