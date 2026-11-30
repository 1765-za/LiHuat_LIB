using LihuatLib.Core;
using RimWorld;
using Verse;

namespace LihuatLib.AstralArts
{
    internal static class AstralSpellDefense
    {
        internal static DamageWorker.DamageResult Apply(DamageWorker worker, DamageInfo info, Thing target)
        {
            if (target is Pawn pawn && info.Def.harmsHealth && !info.Def.consideredHelpful && info.Amount > 0f && !OperationScope.MedicalFor(pawn))
            {
                AstralArtsService service = LihuatGame.Current?.AstralArts;
                if (service != null)
                {
                    float before = service.SpellShield(pawn);
                    float amount = service.SpellRuntime.Absorb(pawn, info.Amount);
                    if (before > 0f && service.SpellShield(pawn) <= 0f)
                    {
                        AstralEntry holder = service.Find(pawn);
                        if (holder?.SkillEffects.BarrierBreakStun == true && info.Instigator is Pawn attacker && !attacker.Dead && attacker.Spawned)
                        {
                            attacker.stances?.stunner?.StunFor(120, pawn, false);
                            FleckMaker.ThrowLightningGlow(pawn.Position.ToVector3Shifted(), pawn.Map, 1.8f);
                        }
                    }
                    if (amount <= 0f) return new DamageWorker.DamageResult { deflected = true };
                    info.SetAmount(amount);
                }
            }
            return worker.Apply(info, target);
        }
    }
}
