using System;
using LihuatLib.Domains;
using RimWorld;
using UnityEngine;
using Verse;

namespace LihuatLib.StarPaths
{
    internal static class StarPathCombatEffects
    {
        private const int FirstStrikeDelay = 360;
        [ThreadStatic] private static bool resolving;
        internal static bool Resolving => resolving;

        internal static bool Evade(StarPathSubject defender, int now)
        {
            int cooldown = defender.Effects.PhaseDodgeCooldownTicks;
            if (cooldown <= 0 || now < defender.Combat.NextPhaseDodgeTick) return false;
            defender.Combat.NextPhaseDodgeTick = now + cooldown;
            Pawn pawn = defender.Pawn;
            if (pawn.Spawned) FleckMaker.ThrowLightningGlow(pawn.Position.ToVector3Shifted(), pawn.Map, 1.1f);
            return true;
        }

        internal static float DamageMultiplier(StarPathSubject attacker, Pawn victim, int now, out bool firstStrike)
        {
            StarPathEffects effects = attacker.Effects;
            firstStrike = effects.FirstStrikeStunTicks > 0 && now - attacker.Combat.LastCombatTick >= FirstStrikeDelay;
            if (effects.FirstStrikeStunTicks > 0) attacker.Combat.LastCombatTick = now;
            float scale = firstStrike ? 1f + effects.FirstStrikeBonus : 1f;
            if (victim != null && effects.ExecuteThreshold > 0f && effects.ExecuteBonus > 0f
                && (victim.Downed || (victim.health?.summaryHealth?.SummaryHealthPercent ?? 1f) <= effects.ExecuteThreshold))
                scale *= 1f + effects.ExecuteBonus;
            return scale;
        }

        internal static void AfterHit(StarPathSubject offense, StarPathSubject defense, Pawn attacker, Pawn victim, float amount, int now, bool firstStrike)
        {
            resolving = true;
            try
            {
                if (offense != null) OnOffense(offense, attacker, victim, amount, firstStrike);
                if (defense != null) Counter(defense, attacker, victim, now);
            }
            finally { resolving = false; }
        }

        private static void OnOffense(StarPathSubject offense, Pawn attacker, Pawn victim, float amount, bool firstStrike)
        {
            StarPathEffects effects = offense.Effects;
            if (firstStrike) victim.stances?.stunner?.StunFor(effects.FirstStrikeStunTicks, attacker, false);
            if (effects.SunderDomain > 0f && DomainAPI.OwnedBy(victim) is { Closed: false } domain)
                DomainAPI.DamageStability(domain.Id, effects.SunderDomain);
            if (effects.EchoEveryHits <= 0 || effects.EchoFraction <= 0f || ++offense.Combat.HitCounter < effects.EchoEveryHits) return;

            offense.Combat.HitCounter = 0;
            victim.TakeDamage(new DamageInfo(DamageDefOf.Cut, Math.Max(4f, amount * effects.EchoFraction), 0.8f, -1f, attacker));
            if (victim.Spawned)
                FleckMaker.ThrowExplosionCell(victim.Position, victim.Map, FleckDefOf.ExplosionFlash, new Color(0.45f, 0.88f, 1f));
        }

        private static void Counter(StarPathSubject defense, Pawn attacker, Pawn victim, int now)
        {
            StarPathEffects effects = defense.Effects;
            if (effects.CounterPulseDamage <= 0f || now < defense.Combat.NextCounterPulseTick || attacker == null || attacker == victim
                || attacker.Dead || victim.Dead || !attacker.Spawned || !victim.Spawned
                || attacker.Map != victim.Map || attacker.Position.DistanceTo(victim.Position) > 4.5f) return;

            defense.Combat.NextCounterPulseTick = now + Math.Max(120, effects.CounterPulseCooldownTicks);
            attacker.stances?.stunner?.StunFor(90, victim, false);
            attacker.TakeDamage(new DamageInfo(DamageDefOf.Blunt, effects.CounterPulseDamage, 0.6f, -1f, victim));
            if (victim.Spawned)
                FleckMaker.ThrowExplosionCell(victim.Position, victim.Map, FleckDefOf.ExplosionFlash, new Color(0.95f, 0.75f, 0.35f));
        }
    }
}
