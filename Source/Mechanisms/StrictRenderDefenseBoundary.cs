using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.Dispatching;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class StrictRenderDefenseBoundary
    {
        private const int StrictScopeOrder = NativeIlGuards.ScopeOrder + 140;
        private const int StrictGateOrder = NativeIlGuards.GateOrder + 140;
        private const int StrictHostDispatchOrder = 1960;

        internal static int Install(ref int hostLoops)
        {
            if (!LibraryMod.StrictRenderDefenseActive) return 0;

            int guards = 0;

            // 1. Bypass third-party Harmony render patches on core vanilla rendering entry points.
            //    Excludes methods that RenderDefenseBoundary / StrictRenderDefenseBoundary transpile via NativeDispatcher.
            MethodInfo alwaysStrict = AccessTools.DeclaredMethod(typeof(StrictRenderDefenseBoundary), nameof(AlwaysStrict));
            MethodInfo[] vanillaRenderMethods =
            {
                AccessTools.DeclaredMethod(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)),
                AccessTools.DeclaredMethod(typeof(DynamicDrawManager), "DrawSilhouettes"),
                AccessTools.DeclaredMethod(typeof(MapInterface), nameof(MapInterface.MapInterfaceUpdate)),
                AccessTools.DeclaredMethod(typeof(TemporaryThingDrawer), nameof(TemporaryThingDrawer.Draw)),
                AccessTools.DeclaredMethod(typeof(DesignationManager), nameof(DesignationManager.DrawDesignations)),
                AccessTools.DeclaredMethod(typeof(MapEdgeClipDrawer), nameof(MapEdgeClipDrawer.DrawClippers)),
                AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.RenderPawnAt)),
                AccessTools.DeclaredMethod(typeof(PawnRenderer), "RenderPawnInternal"),
                AccessTools.DeclaredMethod(typeof(PawnRenderer), "DrawShadowInternal"),
                AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.RenderShadowOnlyAt)),
                AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.DynamicDrawPhaseAt)),
                AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.RenderCache)),
                AccessTools.DeclaredMethod(typeof(PawnRenderTree), nameof(PawnRenderTree.Draw)),
                AccessTools.DeclaredMethod(typeof(PawnRenderTree), nameof(PawnRenderTree.ParallelPreDraw)),
                AccessTools.DeclaredMethod(typeof(PawnRenderNode), nameof(PawnRenderNode.AppendRequests)),
                AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.DynamicDrawPhaseAt)),
                AccessTools.DeclaredMethod(typeof(Pawn), "DrawAt", new[] { typeof(UnityEngine.Vector3), typeof(bool) }),
                AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.DynamicDrawPhase)),
                AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.DynamicDrawPhaseAt)),
                AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.DrawNowAt)),
                AccessTools.DeclaredMethod(typeof(Thing), "DrawAt", new[] { typeof(UnityEngine.Vector3), typeof(bool) }),
                AccessTools.DeclaredMethod(typeof(ThingWithComps), "DrawAt", new[] { typeof(UnityEngine.Vector3), typeof(bool) }),
                AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.Print)),
                AccessTools.DeclaredMethod(typeof(Corpse), nameof(Corpse.DynamicDrawPhaseAt)),
                AccessTools.DeclaredMethod(typeof(Graphic), nameof(Graphic.Draw),
                    new[] { typeof(UnityEngine.Vector3), typeof(Rot4), typeof(Thing), typeof(float) }),
                AccessTools.DeclaredMethod(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawEquipmentAndApparelExtras)),
                AccessTools.DeclaredMethod(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawEquipmentAiming)),
                AccessTools.DeclaredMethod(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawCarriedWeapon)),
                AccessTools.DeclaredMethod(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawCarriedThing)),
                AccessTools.DeclaredMethod(typeof(SectionLayer_ThingsGeneral), "TakePrintFrom", new[] { typeof(Thing) }),
            };
            for (int i = 0; i < vanillaRenderMethods.Length; i++)
                guards += TryUseOriginal(vanillaRenderMethods[i], alwaysStrict);

            // Keep the library's handle retirement in the strict body without importing external render patches.
            MethodInfo overlays = AccessTools.DeclaredMethod(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays));
            DynamicMethod draw = NativeDispatcher.Source(overlays);
            NativeIlGuards.RegisterLayer(overlays, typeof(StrictRenderDefenseBoundary).FullName + ".Overlays",
                NativeIlGuards.BodyOrder, body => IlBoundaryEmitter.Conditional(overlays, body, draw, alwaysStrict, Array.Empty<int>()));
            guards++;

            // 2. Track vanilla 3D render pipeline scopes so legitimate vanilla draws pass in O(1) with zero stack walks.
            MethodInfo[] vanillaPipelineEntries =
            {
                AccessTools.DeclaredMethod(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)),
                AccessTools.DeclaredMethod(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh)),
                AccessTools.DeclaredMethod(typeof(MapInterface), nameof(MapInterface.MapInterfaceUpdate)),
                AccessTools.DeclaredMethod(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays)),
                AccessTools.DeclaredMethod(typeof(TemporaryThingDrawer), nameof(TemporaryThingDrawer.Draw)),
                AccessTools.DeclaredMethod(typeof(FleckManager), nameof(FleckManager.FleckManagerDraw)),
                AccessTools.DeclaredMethod(typeof(DesignationManager), nameof(DesignationManager.DrawDesignations)),
                AccessTools.DeclaredMethod(typeof(MapEdgeClipDrawer), nameof(MapEdgeClipDrawer.DrawClippers)),
                AccessTools.DeclaredMethod(typeof(GameConditionManager), nameof(GameConditionManager.GameConditionManagerDraw)),
                AccessTools.DeclaredMethod(typeof(WeatherManager), nameof(WeatherManager.WeatherManagerUpdate)),
                AccessTools.DeclaredMethod(typeof(SkyManager), nameof(SkyManager.SkyManagerUpdate)),
                AccessTools.DeclaredMethod(typeof(WorldRenderer), nameof(WorldRenderer.DrawWorldLayers)),
                AccessTools.DeclaredMethod(typeof(PawnCacheRenderer), nameof(PawnCacheRenderer.OnPostRender)),
                AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.RenderCache)),
                AccessTools.DeclaredMethod(typeof(CellBoolDrawer), nameof(CellBoolDrawer.CellBoolDrawerUpdate)),
            };
            for (int i = 0; i < vanillaPipelineEntries.Length; i++)
                guards += TryScopedPipeline(vanillaPipelineEntries[i]);

            // 3. Gate non-vanilla render plugin classes (PawnRenderNode/Worker, Graphic, SkyOverlay, GameCondition).
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(PawnRenderNode), nameof(PawnRenderNode.AppendRequests)),
                nameof(AllowsVanillaPawnRenderNode), 0);
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(Graphic), nameof(Graphic.Draw),
                    new[] { typeof(UnityEngine.Vector3), typeof(Rot4), typeof(Thing), typeof(float) }),
                nameof(AllowsVanillaGraphic), 0);
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(SkyOverlay), nameof(SkyOverlay.DrawOverlay)),
                nameof(AllowsVanillaSkyOverlay), 0);
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(GameCondition), nameof(GameCondition.GameConditionDraw)),
                nameof(AllowsVanillaGameCondition), 0);

            // 4. Transpile virtual dispatch loops for MapDrawLayer / WorldDrawLayerBase / FleckSystem so non-vanilla overrides cannot run.
            hostLoops += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh)),
                nameof(TranspileMapDrawLayerLoop));
            hostLoops += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(Section), nameof(Section.DrawSection)),
                nameof(TranspileMapDrawLayerLoop));
            hostLoops += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(Section), nameof(Section.DrawDynamicSections)),
                nameof(TranspileMapDrawLayerLoop));
            hostLoops += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(WorldRenderer), nameof(WorldRenderer.DrawWorldLayers)),
                nameof(TranspileWorldDrawLayerLoop));
            hostLoops += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(FleckManager), nameof(FleckManager.FleckManagerDraw)),
                nameof(TranspileFleckSystemDrawLoop));

            return guards;
        }

        private static bool AlwaysStrict() => LibraryMod.StrictRenderDefenseActive;

        private static int TryUseOriginal(MethodInfo original, MethodInfo predicate)
        {
            if (original == null || !CanWrap(original)) return 0;
            try
            {
                NativeIlGuards.UseOriginalWhen(original, predicate);
                return 1;
            }
            catch (Exception ex)
            {
                Log.Warning("[LihuatLib.StrictRenderDefense] Skipping UseOriginalWhen on "
                    + original.DeclaringType?.FullName + "." + original.Name + ": " + ex.GetType().Name + ": " + ex.Message);
                return 0;
            }
        }

        private static int TryScopedPipeline(MethodInfo original)
        {
            if (original == null || !CanWrap(original)) return 0;
            MethodInfo begin = AccessTools.DeclaredMethod(typeof(StrictRenderDefenseBoundary), nameof(BeginVanillaPipeline));
            MethodInfo end = AccessTools.DeclaredMethod(typeof(StrictRenderDefenseBoundary), nameof(EndVanillaPipeline));
            string id = typeof(StrictRenderDefenseBoundary).FullName + ".Pipeline";
            NativeIlGuards.RegisterLayer(original, id, StrictScopeOrder,
                body => IlBoundaryEmitter.Scope(original, body, begin, Array.Empty<int>(), end, Array.Empty<int>()));
            return 1;
        }

        private static int TryGuard(MethodInfo original, string gateName, params int[] arguments)
        {
            if (original == null || !CanWrap(original)) return 0;
            MethodInfo gate = AccessTools.DeclaredMethod(typeof(StrictRenderDefenseBoundary), gateName);
            int[] inputs = (int[])arguments.Clone();
            string id = typeof(StrictRenderDefenseBoundary).FullName + ".Gate." + gateName;
            NativeIlGuards.RegisterLayer(original, id, StrictGateOrder, body => IndependentIl.Guard(original, body, gate, inputs));
            return 1;
        }

        private static int TryHostTranspiler(MethodInfo target, string transpilerName)
        {
            if (target == null) return 0;
            MethodInfo transpiler = AccessTools.DeclaredMethod(typeof(StrictRenderDefenseBoundary), transpilerName);
            NativeDispatcher.Register(target, transpiler: new DispatchMethod(transpiler) { order = StrictHostDispatchOrder });
            return 1;
        }

        private static bool CanWrap(MethodInfo method) => RenderDefenseBoundary.CanWrap(method, logWarning: false);

        private static bool BeginVanillaPipeline(out RenderDefenseScope.PipelineToken token)
        {
            token = RenderDefenseScope.EnterVanillaPipeline();
            return true;
        }

        private static void EndVanillaPipeline(RenderDefenseScope.PipelineToken token)
            => RenderDefenseScope.ExitVanillaPipeline(token);

        private static bool AllowsVanillaPawnRenderNode(PawnRenderNode node)
        {
            if (node == null) return true;
            if (!RenderDefenseRules.IsVanillaRenderHost(node) || !RenderDefenseRules.IsVanillaRenderHost(node.Props?.Worker))
            {
                RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                return false;
            }
            List<PawnRenderSubWorker> subs = node.Props?.SubWorkers;
            if (subs != null)
            {
                for (int i = 0; i < subs.Count; i++)
                {
                    if (!RenderDefenseRules.IsVanillaRenderHost(subs[i]))
                    {
                        RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool AllowsVanillaGraphic(Graphic graphic)
        {
            if (graphic == null || RenderDefenseRules.IsVanillaRenderHost(graphic)) return true;
            RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
            return false;
        }

        private static bool AllowsVanillaSkyOverlay(SkyOverlay overlay)
        {
            if (overlay == null || RenderDefenseRules.IsVanillaRenderHost(overlay)) return true;
            RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
            return false;
        }

        private static bool AllowsVanillaGameCondition(GameCondition condition)
        {
            if (condition == null || RenderDefenseRules.IsVanillaRenderHost(condition)) return true;
            RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
            return false;
        }

        private static IEnumerable<CodeInstruction> TranspileMapDrawLayerLoop(IEnumerable<CodeInstruction> instructions)
            => RenderDefenseBoundary.RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer)),
                AccessTools.DeclaredMethod(typeof(StrictRenderDefenseBoundary), nameof(InvokeMapDrawLayer)));

        private static IEnumerable<CodeInstruction> TranspileWorldDrawLayerLoop(IEnumerable<CodeInstruction> instructions)
            => RenderDefenseBoundary.RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(WorldDrawLayerBase), nameof(WorldDrawLayerBase.Render)),
                AccessTools.DeclaredMethod(typeof(StrictRenderDefenseBoundary), nameof(InvokeWorldDrawLayer)));

        private static IEnumerable<CodeInstruction> TranspileFleckSystemDrawLoop(IEnumerable<CodeInstruction> instructions)
            => RenderDefenseBoundary.RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(FleckSystem), nameof(FleckSystem.Draw)),
                AccessTools.DeclaredMethod(typeof(StrictRenderDefenseBoundary), nameof(InvokeFleckSystemDraw)));

        private static void InvokeMapDrawLayer(MapDrawLayer layer)
        {
            if (layer == null) return;
            if (!RenderDefenseRules.IsVanillaRenderHost(layer))
            {
                RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                return;
            }
            layer.DrawLayer();
        }

        private static void InvokeWorldDrawLayer(WorldDrawLayerBase layer)
        {
            if (layer == null) return;
            if (!RenderDefenseRules.IsVanillaRenderHost(layer))
            {
                RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                return;
            }
            layer.Render();
        }

        private static void InvokeFleckSystemDraw(FleckSystem system, DrawBatch batch)
        {
            if (system == null) return;
            if (!RenderDefenseRules.IsVanillaRenderHost(system))
            {
                RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                return;
            }
            system.Draw(batch);
        }
    }
}
