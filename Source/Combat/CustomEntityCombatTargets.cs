using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using LihuatLib.Core;
using LihuatLib.Domains;
using LihuatLib.Mechanisms;
using RimWorld;
using Verse;
using Verse.AI;

namespace LihuatLib.Combat
{
    internal sealed class CustomEntityCombatTargets : ICombatProxyProvider, IRetirableCombatProvider
    {
        private static readonly ConcurrentDictionary<Type, bool> customEntityTypes = new();

        public string Id => "lihuat.customEntity";

        public bool Owns(Thing proxy)
        {
            if (proxy == null || proxy.def == null || proxy.Destroyed || !proxy.Spawned) return false;
            if (proxy is Pawn || proxy is Building || proxy is Corpse || proxy is Mote || proxy is Filth
                || proxy is IThingHolder || proxy.def.pawnFlyer != null
                || proxy is Plant || proxy is Projectile || proxy is Gas || proxy is Skyfaller
                || proxy is ActiveTransporter || proxy is PawnFlyer || proxy is SignalAction
                || proxy is Blueprint || proxy is Frame || proxy is RenderedCombatTarget)
                return false;

            ThingDef def = proxy.def;
            if (def.IsBlueprint || def.IsFrame || def.IsApparel || def.IsWeapon || def.IsIngestible
                || def.IsDrug || def.IsMedicine || def.IsArt || def.IsStuff || def.IsMetal
                || def.IsCorpse || def.IsFilth || def.IsPlant || def.IsShell || def.mote != null || def.IsDoor)
                return false;

            if (!LifeResourceEvidence.IsCustom(proxy.GetType())) return false;

            if (proxy is IAttackTarget) return true;
            if (def.category != ThingCategory.Ethereal && def.category != ThingCategory.None) return false;
            if (def.drawerType == DrawerType.None) return false;

            return def.isAutoAttackableMapObject || OverridesEntityBehavior(proxy.GetType());
        }

        private static bool OverridesEntityBehavior(Type type) => customEntityTypes.GetOrAdd(type, static candidate =>
            DeclaresCustomOverride(candidate, nameof(Thing.PreApplyDamage), new[] { typeof(DamageInfo).MakeByRefType(), typeof(bool).MakeByRefType() }));

        private static bool DeclaresCustomOverride(Type type, string methodName, Type[] parameters)
        {
            MethodInfo method = type.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, parameters, null);
            Type declaring = method?.DeclaringType;
            return declaring != null && declaring != typeof(Thing) && declaring != typeof(ThingWithComps)
                && LifeResourceEvidence.IsCustom(declaring);
        }

        public bool Alive(Thing proxy) => proxy != null && proxy.Spawned && !proxy.Destroyed
            && !RenderDefenseRegistry.IsThingSuppressed(proxy)
            && (!HasHealth(proxy) || proxy.HitPoints > 0);

        public object Identity(Thing proxy) => proxy;

        public bool HasHealth(Thing proxy) => proxy?.def?.useHitPoints == true && proxy.MaxHitPoints > 0;

        public float CoreHealthMaximum(Thing proxy) => HasHealth(proxy) ? proxy.MaxHitPoints : 0f;

        public float CoreHealthCurrent(Thing proxy) => HasHealth(proxy) ? proxy.HitPoints : 0f;

        public bool HostileTo(Thing proxy, Thing other)
        {
            if (proxy == null || other == null) return false;
            if (proxy.Faction != null) return proxy.Faction.HostileTo(other.Faction);
            return proxy.HostileTo(other);
        }

        public void Hit(Thing proxy, DamageInfo damage, bool direct)
        {
            if (proxy == null || !Alive(proxy)) return;
            if (!HasHealth(proxy))
            {
                proxy.TakeDamage(damage);
                return;
            }
            if (!direct)
            {
                proxy.TakeDamage(damage);
                return;
            }
            proxy.HitPoints = (int)Math.Max(0d, proxy.HitPoints - Math.Ceiling(damage.Amount));
            if (proxy.HitPoints == 0) proxy.Kill(damage);
        }

        public bool Retire(Thing proxy, Pawn attacker)
        {
            if (proxy == null || !Owns(proxy)) return false;
            return ErasureBody.ApplyThing(proxy);
        }

        public IEnumerable<DomainEntity> Capture(Map map, IntVec3 center, float radius)
        {
            yield break;
        }
    }
}
