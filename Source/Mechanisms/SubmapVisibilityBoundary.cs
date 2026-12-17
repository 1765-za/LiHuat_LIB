using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static class SubmapVisibilityBoundary
    {
        private const int SubmapScopeOrder = NativeIlGuards.ScopeOrder + 160;

        public static bool Installed { get; private set; }
        public static int GuardedMethodCount { get; private set; }

        internal static int Install()
        {
            if (Installed) return GuardedMethodCount;

            int count = 0;

            count += TryScoped(
                AccessTools.DeclaredMethod(typeof(Game), nameof(Game.AddMap), new[] { typeof(Map) }),
                nameof(BeginAddMap), new[] { 1 }, nameof(EndAddMap), Array.Empty<int>());

            count += TryScoped(
                AccessTools.PropertySetter(typeof(Game), nameof(Game.CurrentMap)),
                nameof(BeginSetCurrentMap), new[] { 0, 1 }, nameof(EndSetCurrentMap), Array.Empty<int>());

            count += TryGate(
                AccessTools.PropertyGetter(typeof(Map), nameof(Map.ChildPocketMaps)),
                nameof(BeforeChildPocketMaps));

            count += TryScoped(
                AccessTools.DeclaredMethod(typeof(ColonistBar), "CheckRecacheEntries"),
                nameof(BeginColonistBarRecache), new[] { 0 }, nameof(EndColonistBarRecache), new[] { 0 });

            count += TryScoped(
                AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TryJump),
                    new[] { typeof(GlobalTargetInfo), typeof(CameraJumper.MovementMode) }),
                nameof(BeginTryJump), new[] { 0 }, nameof(EndTryJump), Array.Empty<int>());

            count += TryScoped(
                AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TryJumpAndSelect),
                    new[] { typeof(GlobalTargetInfo), typeof(CameraJumper.MovementMode) }),
                nameof(BeginTryJumpAndSelect), new[] { 0 }, nameof(EndTryJumpAndSelect), Array.Empty<int>());

            count += TryScoped(
                AccessTools.DeclaredMethod(typeof(CameraJumper), nameof(CameraJumper.TrySelect),
                    new[] { typeof(GlobalTargetInfo), typeof(bool) }),
                nameof(BeginTrySelect), new[] { 0 }, nameof(EndTrySelect), Array.Empty<int>());

            count += TryScoped(
                AccessTools.DeclaredMethod(typeof(Selector), nameof(Selector.Select),
                    new[] { typeof(object), typeof(bool), typeof(bool) }),
                nameof(BeginSelectorSelect), new[] { 0, 1, 2, 3 }, nameof(EndSelectorSelect), Array.Empty<int>());

            GuardedMethodCount = count;
            Installed = true;
            return count;
        }

        private static bool CanWrap(MethodInfo method)
        {
            if (method == null) return false;
            try
            {
                DynamicMethod clone = IndependentIl.Clone(method);
                IndependentIl.Compile(clone);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("[LihuatLib.RenderDefense] Skipping submap visibility target "
                    + method.DeclaringType?.FullName + "." + method.Name + ": " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private static int TryScoped(MethodInfo original, string beginName, int[] beforeArguments, string endName, int[] afterArguments)
        {
            if (!CanWrap(original)) return 0;
            MethodInfo begin = AccessTools.DeclaredMethod(typeof(SubmapVisibilityBoundary), beginName);
            MethodInfo end = AccessTools.DeclaredMethod(typeof(SubmapVisibilityBoundary), endName);
            int[] before = (int[])beforeArguments.Clone();
            int[] after = (int[])afterArguments.Clone();
            string id = typeof(SubmapVisibilityBoundary).FullName + ".Scope." + beginName;
            NativeIlGuards.RegisterLayer(original, id, SubmapScopeOrder,
                body => IlBoundaryEmitter.Scope(original, body, begin, before, end, after));
            return 1;
        }

        private static int TryGate(MethodInfo original, string gateName, params int[] arguments)
        {
            if (!CanWrap(original)) return 0;
            MethodInfo gate = AccessTools.DeclaredMethod(typeof(SubmapVisibilityBoundary), gateName);
            int[] inputs = (int[])arguments.Clone();
            string id = typeof(SubmapVisibilityBoundary).FullName + ".Gate." + gateName;
            NativeIlGuards.RegisterLayer(original, id, SubmapScopeOrder, body => IndependentIl.Guard(original, body, gate, inputs));
            return 1;
        }

        private static bool BeginAddMap(Map map, out Map token)
        {
            token = map;
            return true;
        }

        private static void EndAddMap(Map token) => SubmapVisibilityRules.OnMapAdded(token);

        private readonly struct CurrentMapToken
        {
            internal readonly Game Game;
            internal readonly Map Requested;
            internal CurrentMapToken(Game game, Map requested) { Game = game; Requested = requested; }
        }

        private static bool BeginSetCurrentMap(Game game, Map value, out CurrentMapToken token)
        {
            token = new CurrentMapToken(game, value);
            return true;
        }

        private static void EndSetCurrentMap(CurrentMapToken token)
            => SubmapVisibilityRules.EndSetCurrentMap(token.Game, token.Requested);

        private static bool BeforeChildPocketMaps()
        {
            SubmapVisibilityRules.EnsurePocketMapLinks();
            return true;
        }

        private static bool BeginColonistBarRecache(ColonistBar bar, out bool wasDirty)
            => SubmapVisibilityRules.BeginColonistBarRecache(bar, out wasDirty);

        private static void EndColonistBarRecache(ColonistBar bar, bool wasDirty)
            => SubmapVisibilityRules.EndColonistBarRecache(bar, wasDirty);

        private static bool BeginTryJump(GlobalTargetInfo target, out SubmapVisibilityRules.JumpRecoveryToken token)
        {
            token = SubmapVisibilityRules.BeginJump(target, requireSelect: false);
            return true;
        }

        private static void EndTryJump(SubmapVisibilityRules.JumpRecoveryToken token)
            => SubmapVisibilityRules.EndJump(token, enforceSelect: false);

        private static bool BeginTryJumpAndSelect(GlobalTargetInfo target, out SubmapVisibilityRules.JumpRecoveryToken token)
        {
            token = SubmapVisibilityRules.BeginJump(target, requireSelect: true);
            return true;
        }

        private static void EndTryJumpAndSelect(SubmapVisibilityRules.JumpRecoveryToken token)
            => SubmapVisibilityRules.EndJump(token, enforceSelect: true);

        private static bool BeginTrySelect(GlobalTargetInfo target, out SubmapVisibilityRules.JumpRecoveryToken token)
        {
            token = SubmapVisibilityRules.BeginJump(target, requireSelect: true);
            return true;
        }

        private static void EndTrySelect(SubmapVisibilityRules.JumpRecoveryToken token)
            => SubmapVisibilityRules.EndJump(token, enforceSelect: true);

        private static bool BeginSelectorSelect(Selector selector, object obj, bool playSound, bool forceDesignatorDeselect,
            out SubmapVisibilityRules.SelectRecoveryToken token)
        {
            token = SubmapVisibilityRules.BeginSelect(selector, obj, playSound, forceDesignatorDeselect);
            return true;
        }

        private static void EndSelectorSelect(SubmapVisibilityRules.SelectRecoveryToken token)
            => SubmapVisibilityRules.EndSelect(token);
    }
}
