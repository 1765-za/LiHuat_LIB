using System;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Configuration;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using RimWorld;
using Verse;

namespace LihuatLib.Presentation
{
    internal static class SkillTargetingBoundary
    {
        private const int TargetingScopeOrder = NativeIlGuards.ScopeOrder + 120;

        internal static void Install()
        {
            if (!HighMechanismPolicy.NativeProtection) return;

            MethodInfo canTarget = AccessTools.Method(typeof(TargetingParameters), nameof(TargetingParameters.CanTarget));
            MethodInfo isTracked = AccessTools.Method(typeof(SkillTargeting), nameof(SkillTargeting.IsTrackedParameters));
            if (canTarget != null && isTracked != null)
                NativeIlGuards.UseOriginalWhen(canTarget, isTracked, 0);

            MethodInfo underMouse = AccessTools.DeclaredMethod(typeof(Targeter), "CurrentTargetUnderMouse", new[] { typeof(bool) });
            MethodInfo begin = AccessTools.DeclaredMethod(typeof(SkillTargeting), nameof(SkillTargeting.BeginTargeterResolve));
            MethodInfo end = AccessTools.DeclaredMethod(typeof(SkillTargeting), nameof(SkillTargeting.EndTargeterResolve));
            if (underMouse != null && begin != null && end != null)
            {
                string id = typeof(SkillTargetingBoundary).FullName + ".CurrentTargetUnderMouse";
                NativeIlGuards.RegisterLayer(underMouse, id, TargetingScopeOrder,
                    body => IlBoundaryEmitter.Scope(underMouse, body, begin, new[] { 0, 1 }, end, Array.Empty<int>()));
            }
        }
    }

    [DispatchTarget(typeof(DynamicDrawManager), nameof(DynamicDrawManager.RegisterDrawable))]
    [DispatchOrder(513)]
    internal static class SkillDrawableAdded
    {
        static void Postfix(DynamicDrawManager __instance, Thing t) => SkillTargeting.DrawableChanged(__instance, t, true);
    }

    [DispatchTarget(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DeRegisterDrawable))]
    [DispatchOrder(514)]
    internal static class SkillDrawableRemoved
    {
        static void Postfix(DynamicDrawManager __instance, Thing t) => SkillTargeting.DrawableChanged(__instance, t, false);
    }

    [DispatchTarget(typeof(Targeter), "CurrentTargetUnderMouse", new[] { typeof(bool) })]
    [DispatchOrder(515)]
    internal static class SkillTargetingPatch
    {
        static bool Prefix(Targeter __instance, bool mustBeHittableNowIfNotMelee, ref LocalTargetInfo __result)
        {
            if (!SkillTargeting.TryResolveForTargeter(__instance, mustBeHittableNowIfNotMelee, out LocalTargetInfo resolved))
                return true;
            __result = resolved;
            return false;
        }
    }
}
