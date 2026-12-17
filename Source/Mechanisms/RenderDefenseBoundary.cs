using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Configuration;
using LihuatLib.Core;
using LihuatLib.Dispatching;
using RimWorld;
using UnityEngine;
using UnityEngine.Rendering;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static class RenderDefenseBoundary
    {
        private const int RenderScopeOrder = NativeIlGuards.ScopeOrder + 150;
        private const int RenderGateOrder = NativeIlGuards.GateOrder + 150;
        private const int HostDispatchOrder = 1950;

        private static readonly AccessTools.FieldRef<PawnRenderer, Pawn> rendererPawn =
            AccessTools.FieldRefAccess<PawnRenderer, Pawn>("pawn");
        private static readonly AccessTools.FieldRef<PawnCacheRenderer, Pawn> cacheRendererPawn =
            AccessTools.FieldRefAccess<PawnCacheRenderer, Pawn>("pawn");
        private static readonly AccessTools.FieldRef<DynamicDrawManager, Map> dynamicDrawMap =
            AccessTools.FieldRefAccess<DynamicDrawManager, Map>("map");
        private static readonly AccessTools.FieldRef<MapDrawer, Map> mapDrawerMap =
            AccessTools.FieldRefAccess<MapDrawer, Map>("map");
        private static Func<object, object> unityComponentInstanceReader;

        public static bool Installed { get; private set; }
        public static bool EngineMeshSubmissionGuarded { get; private set; }
        public static bool MonoBehaviourHostGuarded { get; private set; }
        public static int GuardedMethodCount { get; private set; }
        public static int HostLoopCount { get; private set; }

        internal static void Install()
        {
            if (Installed) return;
            if (!LibraryMod.RenderDefenseActive || !HighMechanismPolicy.NativeProtection) return;

            int guards = 0;
            int hosts = 0;

            // 0. Map render context scopes (tracks which Map is currently rendering for cross-map defense)
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)),
                nameof(BeginDynamicDrawMap), new[] { 0 }, nameof(EndRenderMap), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh)),
                nameof(BeginMapDrawerMap), new[] { 0 }, nameof(EndRenderMap), Array.Empty<int>());

            // 1. Legitimate Corpse & Portrait contexts
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(Corpse), nameof(Corpse.DynamicDrawPhaseAt)),
                nameof(BeginCorpseDraw), new[] { 0 }, nameof(EndCorpseDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnCacheRenderer), nameof(PawnCacheRenderer.OnPostRender)),
                nameof(BeginPortraitDraw), new[] { 0 }, nameof(EndPortraitDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.RenderCache)),
                nameof(BeginPawnCacheDraw), new[] { 0 }, nameof(EndPortraitDraw), Array.Empty<int>());

            // 2. Pawn & PawnRenderer / PawnRenderTree / Atlas boundaries
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.DynamicDrawPhaseAt)),
                nameof(BeginPawnDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(Pawn), "DrawAt", new[] { typeof(Vector3), typeof(bool) }),
                nameof(BeginPawnDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.DynamicDrawPhaseAt)),
                nameof(BeginPawnRendererDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(PawnRenderer), "ParallelPreRenderPawnAt"),
                nameof(AllowsPawnRenderer), 0);
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.RenderPawnAt)),
                nameof(BeginPawnRendererDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderer), "RenderPawnInternal"),
                nameof(BeginPawnRendererDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderer), "DrawShadowInternal"),
                nameof(BeginPawnRendererDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderer), nameof(PawnRenderer.RenderShadowOnlyAt)),
                nameof(BeginPawnRendererDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(PawnRenderer), "SetSilhouetteData"),
                nameof(AllowsPawnRenderer), 0);
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(PawnRenderTree), nameof(PawnRenderTree.ParallelPreDraw)),
                nameof(AllowsPawnRenderTree), 0);
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderTree), nameof(PawnRenderTree.Draw)),
                nameof(BeginPawnRenderTreeDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(GlobalTextureAtlasManager), nameof(GlobalTextureAtlasManager.TryGetPawnFrameSet)),
                nameof(AllowsPawnAtlas), 0);
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawEquipmentAndApparelExtras)),
                nameof(BeginVanillaPawnUtilityDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawEquipmentAiming)),
                nameof(BeginVanillaThingUtilityDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawCarriedWeapon)),
                nameof(BeginVanillaThingUtilityDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawCarriedThing)),
                nameof(AllowsCarriedThingDraw), 0, 2);

            // 3. Thing / ThingWithComps / Static Print / Graphic / Mote / Draw Registrations
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.DynamicDrawPhase)),
                nameof(BeginThingDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.DrawNowAt)),
                nameof(BeginThingDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.DynamicDrawPhaseAt)),
                nameof(BeginThingDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(Thing), "DrawAt", new[] { typeof(Vector3), typeof(bool) }),
                nameof(BeginThingDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(ThingWithComps), "DrawAt", new[] { typeof(Vector3), typeof(bool) }),
                nameof(BeginThingDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(Mote), "DrawAt", new[] { typeof(Vector3), typeof(bool) }),
                nameof(BeginThingDraw), new[] { 0 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.Print)),
                nameof(AllowsThingPrint), 0);
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.Print)),
                nameof(AllowsThingPrint), 0);
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(SectionLayer_ThingsGeneral), "TakePrintFrom", new[] { typeof(Thing) }),
                nameof(AllowsThingPrint), 1);
            guards += TryScoped(
                AccessTools.DeclaredMethod(typeof(Graphic), nameof(Graphic.Draw),
                    new[] { typeof(Vector3), typeof(Rot4), typeof(Thing), typeof(float) }),
                nameof(BeginGraphicThingDraw), new[] { 3 }, nameof(EndEntityDraw), Array.Empty<int>());
            guards += InstallGraphicHierarchyGuards();
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(DynamicDrawManager), nameof(DynamicDrawManager.RegisterDrawable)),
                nameof(AllowsDrawableRegistration), 1);
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(TemporaryThingDrawer), nameof(TemporaryThingDrawer.AddThing)),
                nameof(AllowsDrawableRegistration), 1);

            // 4. Component Host Dispatch Tracking (MapComponent, GameComponent, ThingComp, MonoBehaviour)
            hosts += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentUpdate)),
                nameof(TranspileMapComponentUpdate));
            hosts += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentOnDraw)),
                nameof(TranspileMapComponentOnDraw));
            hosts += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentOnGUI)),
                nameof(TranspileMapComponentOnGUI));
            hosts += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentUpdate)),
                nameof(TranspileGameComponentUpdate));
            hosts += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentOnGUI)),
                nameof(TranspileGameComponentOnGUI));
            hosts += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(ThingWithComps), "Comps_PostDraw"),
                nameof(TranspileThingCompPostDraw));
            hosts += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(ThingWithComps), "Comps_DrawAt"),
                nameof(TranspileThingCompDrawAt));
            hosts += TryHostTranspiler(
                AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.Print)),
                nameof(TranspileThingCompPostPrint));

            int monoGuards = InstallMonoBehaviourHostGuards();
            MonoBehaviourHostGuarded = monoGuards > 0;
            guards += monoGuards;

            // 5. Engine 3D & 2D Draw Submission Funnels
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(Graphics), "DrawMeshCore"),
                nameof(AllowsEngine3D));

            MethodInfo meshEnqueue = AccessTools.DeclaredMethod(typeof(Waylith.Rendering.MeshDrawSubmission),
                nameof(Waylith.Rendering.MeshDrawSubmission.Enqueue),
                new[] { typeof(Waylith.Rendering.MeshDrawCommand).MakeByRefType() });
            bool meshEnqueueGuarded = TryGuard(meshEnqueue, nameof(AllowsEngine3D)) == 1;
            EngineMeshSubmissionGuarded = meshEnqueueGuarded;
            if (meshEnqueueGuarded)
            {
                guards++;
            }
            else
            {
                guards += TryGuard(
                    AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawMesh), new[]
                    {
                        typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(Camera),
                        typeof(int), typeof(Waylith.Rendering.DrawPropertyBlock), typeof(ShadowCastingMode), typeof(bool), typeof(int)
                    }),
                    nameof(AllowsEngine3D));
                guards += TryGuard(
                    AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawMeshInstanced), new[]
                    {
                        typeof(Mesh), typeof(int), typeof(Material), typeof(Matrix4x4[]), typeof(int),
                        typeof(MaterialPropertyBlock), typeof(ShadowCastingMode), typeof(bool), typeof(int), typeof(Camera)
                    }),
                    nameof(AllowsEngine3D));
                guards += TryGuard(
                    AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawMeshInstanced), new[]
                    {
                        typeof(Mesh), typeof(int), typeof(Material), typeof(List<Matrix4x4>),
                        typeof(MaterialPropertyBlock), typeof(ShadowCastingMode), typeof(bool), typeof(int), typeof(Camera)
                    }),
                    nameof(AllowsEngine3D));
                guards += TryGuard(
                    AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawMeshInstancedIndirect)),
                    nameof(AllowsEngine3D));
            }

            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(Waylith.Rendering.MeshDrawSubmission),
                    nameof(Waylith.Rendering.MeshDrawSubmission.Enqueue),
                    new[] { typeof(Waylith.Rendering.QueuedMeshDraw).MakeByRefType() }),
                nameof(AllowsEngine3D));
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(Waylith.Rendering.MeshDrawSubmission),
                    nameof(Waylith.Rendering.MeshDrawSubmission.EnqueueBatch),
                    new[] { typeof(ReadOnlySpan<Waylith.Rendering.BatchedMeshDraw>), typeof(ReadOnlySpan<Waylith.Rendering.DrawProperty>) }),
                nameof(AllowsEngine3D));
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(Waylith.Rendering.MeshDrawSubmission),
                    nameof(Waylith.Rendering.MeshDrawSubmission.SubmitPersistentSource)),
                nameof(AllowsEngine3D));
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawMeshNow), new[] { typeof(Mesh), typeof(Matrix4x4) }),
                nameof(AllowsEngine3D));
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawTexture), new[]
                {
                    typeof(Rect), typeof(Texture)
                }),
                nameof(AllowsEngine2D));
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawTexture), new[]
                {
                    typeof(Rect), typeof(Texture), typeof(Rect), typeof(int), typeof(int), typeof(int), typeof(int),
                    typeof(Color), typeof(Material), typeof(int)
                }),
                nameof(AllowsEngine2D));
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(GUI), "DrawTextureImpl",
                    new[] { typeof(Rect), typeof(Texture), typeof(ScaleMode), typeof(Color) }),
                nameof(AllowsEngine2D));
            guards += TryGuard(
                AccessTools.DeclaredMethod(typeof(GUI), "DrawTextureWithTexCoordsImpl",
                    new[] { typeof(Rect), typeof(Texture), typeof(Rect) }),
                nameof(AllowsEngine2D));

            int submapGuards = SubmapVisibilityBoundary.Install();
            guards += submapGuards;

            int strictGuards = StrictRenderDefenseBoundary.Install(ref hosts);
            guards += strictGuards;

            GuardedMethodCount = guards;
            HostLoopCount = hosts;
            Installed = true;
            Log.Message("[LihuatLib.RenderDefense] Installed: guards=" + guards
                + " hostLoops=" + hosts
                + " engineMeshEnqueue=" + meshEnqueueGuarded
                + " monoBehaviour=" + MonoBehaviourHostGuarded
                + " submapVisibility=" + submapGuards
                + " strictMode=" + LibraryMod.StrictRenderDefenseActive
                + " strictGuards=" + strictGuards);
        }

        private static int InstallMonoBehaviourHostGuards()
        {
            Type unityWorld = AccessTools.TypeByName("Waylith.UnityCompat.UnityWorld");
            if (unityWorld == null) return 0;
            MethodInfo invokeMessage = AccessTools.DeclaredMethod(unityWorld, "InvokeMessage");
            MethodInfo dispatchOnGui = AccessTools.DeclaredMethod(unityWorld, "DispatchOnGUI");
            if (invokeMessage == null) return 0;
            ParameterInfo[] parameters = invokeMessage.GetParameters();
            if (parameters.Length < 1) return 0;
            PropertyInfo instanceProp = AccessTools.Property(parameters[0].ParameterType, "Instance");
            MethodInfo getter = instanceProp?.GetGetMethod(nonPublic: true);
            if (getter == null) return 0;

            unityComponentInstanceReader = BuildObjectPropertyReader(parameters[0].ParameterType, getter);
            int count = 0;
            if (dispatchOnGui != null)
                count += TryScoped(dispatchOnGui, nameof(BeginUnityDispatchOnGui), Array.Empty<int>(), nameof(EndUnityDispatchOnGui), Array.Empty<int>());
            count += TryScoped(invokeMessage, nameof(BeginUnityMessage), new[] { 1 }, nameof(EndUnityMessage), Array.Empty<int>());
            return count;
        }

        private static Func<object, object> BuildObjectPropertyReader(Type ownerType, MethodInfo getter)
        {
            var dm = new DynamicMethod(Guid.NewGuid().ToString("N"), typeof(object), new[] { typeof(object) }, typeof(RenderDefenseBoundary).Module, true);
            ILGenerator il = dm.GetILGenerator();
            Label isNull = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse_S, isNull);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, ownerType);
            il.Emit(OpCodes.Callvirt, getter);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(isNull);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            return (Func<object, object>)dm.CreateDelegate(typeof(Func<object, object>));
        }

        private static int InstallGraphicHierarchyGuards()
        {
            Type[] drawWorkerArgs = { typeof(Vector3), typeof(Rot4), typeof(ThingDef), typeof(Thing), typeof(float) };
            Type[] printArgs = { typeof(SectionLayer), typeof(Thing), typeof(float) };
            int count = 0;
            Type[] types;
            try { types = typeof(Graphic).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }

            for (int i = 0; i < types.Length; i++)
            {
                Type type = types[i];
                if (type == null || type.ContainsGenericParameters || !typeof(Graphic).IsAssignableFrom(type)) continue;
                MethodInfo drawWorker = AccessTools.DeclaredMethod(type, nameof(Graphic.DrawWorker), drawWorkerArgs);
                if (drawWorker != null && !drawWorker.IsAbstract)
                    count += TryScoped(drawWorker, nameof(BeginGraphicThingDraw), new[] { 4 }, nameof(EndEntityDraw), Array.Empty<int>());
                MethodInfo print = AccessTools.DeclaredMethod(type, nameof(Graphic.Print), printArgs);
                if (print != null && !print.IsAbstract)
                    count += TryGuard(print, nameof(AllowsThingPrint), 2);
            }
            return count;
        }

        private static readonly ConcurrentDictionary<MethodInfo, bool> canWrapCache = new();

        internal static bool CanWrap(MethodInfo method, bool logWarning = true)
        {
            if (method == null) return false;
            if (canWrapCache.TryGetValue(method, out bool cached)) return cached;
            if (NativeIlGuards.Contains(method))
            {
                canWrapCache[method] = true;
                return true;
            }
            try
            {
                DynamicMethod clone = IndependentIl.Clone(method);
                IndependentIl.Compile(clone);
                canWrapCache[method] = true;
                return true;
            }
            catch (Exception ex)
            {
                canWrapCache[method] = false;
                if (logWarning)
                {
                    Log.Warning("[LihuatLib.RenderDefense] Skipping unsupported target "
                        + method.DeclaringType?.FullName + "." + method.Name + ": " + ex.GetType().Name + ": " + ex.Message);
                }
                return false;
            }
        }

        private static int TryGuard(MethodInfo original, string gateName, params int[] arguments)
        {
            if (!CanWrap(original)) return 0;
            MethodInfo gate = AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), gateName);
            int[] inputs = (int[])arguments.Clone();
            string id = typeof(RenderDefenseBoundary).FullName + ".Gate." + gateName;
            NativeIlGuards.RegisterLayer(original, id, RenderGateOrder, body => IndependentIl.Guard(original, body, gate, inputs));
            return 1;
        }

        private static int TryScoped(MethodInfo original, string beginName, int[] beforeArguments, string endName, int[] afterArguments)
        {
            if (!CanWrap(original)) return 0;
            MethodInfo begin = AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), beginName);
            MethodInfo end = AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), endName);
            int[] before = (int[])beforeArguments.Clone();
            int[] after = (int[])afterArguments.Clone();
            string id = typeof(RenderDefenseBoundary).FullName + ".Scope." + beginName;
            NativeIlGuards.RegisterLayer(original, id, RenderScopeOrder,
                body => IlBoundaryEmitter.Scope(original, body, begin, before, end, after));
            return 1;
        }

        private static int TryHostTranspiler(MethodInfo target, string transpilerName)
        {
            if (target == null) return 0;
            MethodInfo transpiler = AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), transpilerName);
            NativeDispatcher.Register(target, transpiler: new DispatchMethod(transpiler) { order = HostDispatchOrder });
            return 1;
        }

        private static bool BeginDynamicDrawMap(DynamicDrawManager manager, out RenderDefenseScope.MapToken token)
        {
            Map map = manager != null ? dynamicDrawMap(manager) : null;
            token = RenderDefenseScope.EnterRenderMap(map);
            return true;
        }

        private static bool BeginMapDrawerMap(MapDrawer drawer, out RenderDefenseScope.MapToken token)
        {
            Map map = drawer != null ? mapDrawerMap(drawer) : null;
            token = RenderDefenseScope.EnterRenderMap(map);
            return true;
        }

        private static void EndRenderMap(RenderDefenseScope.MapToken token) => RenderDefenseScope.ExitRenderMap(token);

        private static bool BeginUnityDispatchOnGui(out RenderDefenseScope.GuiToken token)
        {
            token = RenderDefenseScope.EnterUnityOnGui();
            return true;
        }

        private static void EndUnityDispatchOnGui(RenderDefenseScope.GuiToken token) => RenderDefenseScope.ExitUnityOnGui(token);

        private static bool BeginUnityMessage(object componentState, out RenderDefenseScope.HostToken token)
        {
            object instance = componentState != null ? unityComponentInstanceReader?.Invoke(componentState) : null;
            bool strict = LibraryMod.StrictRenderDefenseActive;
            if (instance == null || (strict ? RenderDefenseRules.IsVanillaRenderHost(instance) : RenderDefenseRules.IsTrustedHost(instance)))
            {
                token = default;
                return true;
            }
            bool isGui = RenderDefenseScope.InUnityOnGui;
            token = RenderDefenseScope.EnterHost(instance, isMap3D: !isGui,
                alreadySuppressed: strict || RenderDefenseRegistry.IsHostSuppressed(instance));
            return true;
        }

        private static void EndUnityMessage(RenderDefenseScope.HostToken token) => RenderDefenseScope.ExitHost(token);

        private static bool BeginCorpseDraw(Corpse corpse, out RenderDefenseScope.CorpseToken token)
        {
            if (!RenderDefenseRules.AllowsCorpseRender(corpse))
            {
                token = default;
                return false;
            }
            token = RenderDefenseScope.EnterCorpse(corpse, corpse?.InnerPawn);
            return true;
        }

        private static void EndCorpseDraw(RenderDefenseScope.CorpseToken token) => RenderDefenseScope.ExitCorpse(token);

        private static bool BeginPortraitDraw(PawnCacheRenderer renderer, out RenderDefenseScope.PortraitToken token)
        {
            Pawn pawn = renderer != null ? cacheRendererPawn(renderer) : null;
            if (!RenderDefenseRules.AllowsPortraitRender(pawn))
            {
                token = default;
                return false;
            }
            token = RenderDefenseScope.EnterPortrait(pawn);
            return true;
        }

        private static bool BeginPawnCacheDraw(PawnRenderer renderer, out RenderDefenseScope.PortraitToken token)
        {
            Pawn pawn = renderer != null ? rendererPawn(renderer) : null;
            if (!RenderDefenseRules.AllowsPortraitRender(pawn))
            {
                token = default;
                return false;
            }
            token = RenderDefenseScope.EnterPortrait(pawn);
            return true;
        }

        private static void EndPortraitDraw(RenderDefenseScope.PortraitToken token) => RenderDefenseScope.ExitPortrait(token);

        private static bool BeginPawnDraw(Pawn pawn, out RenderDefenseScope.EntityToken token)
        {
            if (!RenderDefenseRules.AllowsPawnRender(pawn))
            {
                token = default;
                return false;
            }
            bool strict = LibraryMod.StrictRenderDefenseActive;
            bool untrusted = pawn != null && (strict ? !RenderDefenseRules.IsVanillaRenderHost(pawn) : !RenderDefenseRules.IsTrustedHost(pawn));
            token = RenderDefenseScope.EnterEntity(pawn, untrusted, untrusted && RenderDefenseRegistry.IsHostSuppressed(pawn),
                strictCustomThing: strict && untrusted);
            return true;
        }

        private static bool BeginVanillaPawnUtilityDraw(Pawn pawn, out RenderDefenseScope.EntityToken token)
        {
            if (!RenderDefenseRules.AllowsPawnRender(pawn))
            {
                token = default;
                return false;
            }
            token = RenderDefenseScope.EnterEntity(pawn, vanillaGraphic: LibraryMod.StrictRenderDefenseActive);
            return true;
        }

        private static bool BeginPawnRendererDraw(PawnRenderer renderer, out RenderDefenseScope.EntityToken token)
        {
            Pawn pawn = renderer != null ? rendererPawn(renderer) : null;
            if (!RenderDefenseRules.AllowsPawnRender(pawn))
            {
                token = default;
                return false;
            }
            token = RenderDefenseScope.EnterEntity(pawn, vanillaGraphic: LibraryMod.StrictRenderDefenseActive);
            return true;
        }

        private static bool BeginPawnRenderTreeDraw(PawnRenderTree tree, out RenderDefenseScope.EntityToken token)
        {
            Pawn pawn = tree?.pawn;
            if (!RenderDefenseRules.AllowsPawnRender(pawn))
            {
                token = default;
                return false;
            }
            token = RenderDefenseScope.EnterEntity(pawn, vanillaGraphic: LibraryMod.StrictRenderDefenseActive);
            return true;
        }

        private static bool BeginThingDraw(Thing thing, out RenderDefenseScope.EntityToken token)
        {
            if (!RenderDefenseRules.AllowsThingRender(thing))
            {
                token = default;
                return false;
            }
            bool strict = LibraryMod.StrictRenderDefenseActive;
            bool untrusted = thing != null && (strict ? !RenderDefenseRules.IsVanillaRenderHost(thing) : !RenderDefenseRules.IsTrustedHost(thing));
            token = RenderDefenseScope.EnterEntity(thing, untrusted, untrusted && RenderDefenseRegistry.IsHostSuppressed(thing),
                strictCustomThing: strict && untrusted);
            return true;
        }

        private static bool BeginVanillaThingUtilityDraw(Thing thing, out RenderDefenseScope.EntityToken token)
        {
            if (!RenderDefenseRules.AllowsThingRender(thing))
            {
                token = default;
                return false;
            }
            token = RenderDefenseScope.EnterEntity(thing, vanillaGraphic: LibraryMod.StrictRenderDefenseActive);
            return true;
        }

        private static bool BeginGraphicThingDraw(Thing thing, out RenderDefenseScope.EntityToken token)
        {
            if (thing == null)
            {
                token = LibraryMod.StrictRenderDefenseActive
                    ? RenderDefenseScope.EnterEntity(null, vanillaGraphic: true)
                    : default;
                return true;
            }
            if (!RenderDefenseRules.AllowsThingRender(thing))
            {
                token = default;
                return false;
            }
            token = RenderDefenseScope.EnterEntity(thing, vanillaGraphic: LibraryMod.StrictRenderDefenseActive);
            return true;
        }

        private static void EndEntityDraw(RenderDefenseScope.EntityToken token) => RenderDefenseScope.ExitEntity(token);

        private static bool AllowsPawnRenderer(PawnRenderer renderer)
            => renderer == null || RenderDefenseRules.AllowsPawnRender(rendererPawn(renderer));

        private static bool AllowsPawnRenderTree(PawnRenderTree tree)
            => tree == null || RenderDefenseRules.AllowsPawnRender(tree.pawn);

        private static bool AllowsPawnAtlas(Pawn pawn)
            => pawn == null || RenderDefenseRules.AllowsPawnRender(pawn);

        private static bool AllowsCarriedThingDraw(Pawn pawn, Thing carriedThing)
            => RenderDefenseRules.AllowsPawnRender(pawn) && RenderDefenseRules.AllowsThingRender(carriedThing);

        private static bool AllowsThingPrint(Thing thing) => RenderDefenseRules.AllowsThingPrint(thing);

        private static bool AllowsDrawableRegistration(Thing thing) => RenderDefenseRules.AllowsDrawableRegistration(thing);

        private static bool AllowsEngine3D() => RenderDefenseRules.AllowsEngine3DSubmission();

        private static bool AllowsEngine2D() => RenderDefenseRules.AllowsEngine2DSubmission();

        private static IEnumerable<CodeInstruction> TranspileMapComponentUpdate(IEnumerable<CodeInstruction> instructions)
            => RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.MapComponentUpdate)),
                AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), nameof(InvokeMapComponentUpdate)));

        private static IEnumerable<CodeInstruction> TranspileMapComponentOnDraw(IEnumerable<CodeInstruction> instructions)
            => RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.MapComponentDraw)),
                AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), nameof(InvokeMapComponentDraw)));

        private static IEnumerable<CodeInstruction> TranspileMapComponentOnGUI(IEnumerable<CodeInstruction> instructions)
            => RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(MapComponent), nameof(MapComponent.MapComponentOnGUI)),
                AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), nameof(InvokeMapComponentOnGUI)));

        private static IEnumerable<CodeInstruction> TranspileGameComponentUpdate(IEnumerable<CodeInstruction> instructions)
            => RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(GameComponent), nameof(GameComponent.GameComponentUpdate)),
                AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), nameof(InvokeGameComponentUpdate)));

        private static IEnumerable<CodeInstruction> TranspileGameComponentOnGUI(IEnumerable<CodeInstruction> instructions)
            => RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(GameComponent), nameof(GameComponent.GameComponentOnGUI)),
                AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), nameof(InvokeGameComponentOnGUI)));

        private static IEnumerable<CodeInstruction> TranspileThingCompPostDraw(IEnumerable<CodeInstruction> instructions)
            => RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.PostDraw)),
                AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), nameof(InvokeThingCompPostDraw)));

        private static IEnumerable<CodeInstruction> TranspileThingCompDrawAt(IEnumerable<CodeInstruction> instructions)
            => RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.DrawAt)),
                AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), nameof(InvokeThingCompDrawAt)));

        private static IEnumerable<CodeInstruction> TranspileThingCompPostPrint(IEnumerable<CodeInstruction> instructions)
            => RewriteComponentCall(instructions,
                AccessTools.DeclaredMethod(typeof(ThingComp), nameof(ThingComp.PostPrintOnto)),
                AccessTools.DeclaredMethod(typeof(RenderDefenseBoundary), nameof(InvokeThingCompPostPrint)));

        internal static IEnumerable<CodeInstruction> RewriteComponentCall(
            IEnumerable<CodeInstruction> instructions, MethodInfo originalCall, MethodInfo replacementCall)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                yield return instruction.Calls(originalCall)
                    ? new CodeInstruction(instruction) { opcode = OpCodes.Call, operand = replacementCall }
                    : instruction;
            }
        }

        private static void InvokeMapComponentUpdate(MapComponent component)
        {
            if (component == null) return;
            RenderDefenseScope.MapToken mapToken = RenderDefenseScope.EnterRenderMap(component.map);
            try
            {
                bool strict = LibraryMod.StrictRenderDefenseActive;
                if (strict ? RenderDefenseRules.IsVanillaRenderHost(component) : RenderDefenseRules.IsTrustedHost(component))
                {
                    component.MapComponentUpdate();
                    return;
                }
                RenderDefenseScope.HostToken token = RenderDefenseScope.EnterHost(component, isMap3D: true,
                    alreadySuppressed: strict || RenderDefenseRegistry.IsHostSuppressed(component));
                try { component.MapComponentUpdate(); }
                finally { RenderDefenseScope.ExitHost(token); }
            }
            finally { RenderDefenseScope.ExitRenderMap(mapToken); }
        }

        private static void InvokeMapComponentDraw(MapComponent component)
        {
            if (component == null) return;
            if (LibraryMod.StrictRenderDefenseActive && !RenderDefenseRules.IsVanillaRenderHost(component))
            {
                RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                return;
            }
            RenderDefenseScope.MapToken mapToken = RenderDefenseScope.EnterRenderMap(component.map);
            try
            {
                if (RenderDefenseRules.IsTrustedHost(component)) { component.MapComponentDraw(); return; }
                RenderDefenseScope.HostToken token = RenderDefenseScope.EnterHost(component, isMap3D: true,
                    alreadySuppressed: RenderDefenseRegistry.IsHostSuppressed(component));
                try { component.MapComponentDraw(); }
                finally { RenderDefenseScope.ExitHost(token); }
            }
            finally { RenderDefenseScope.ExitRenderMap(mapToken); }
        }

        private static void InvokeMapComponentOnGUI(MapComponent component)
        {
            if (component == null) return;
            bool strict = LibraryMod.StrictRenderDefenseActive;
            if (strict ? RenderDefenseRules.IsVanillaRenderHost(component) : RenderDefenseRules.IsTrustedHost(component))
            {
                component.MapComponentOnGUI();
                return;
            }
            RenderDefenseScope.HostToken token = RenderDefenseScope.EnterHost(component, isMap3D: false,
                alreadySuppressed: strict || RenderDefenseRegistry.IsHostSuppressed(component));
            try { component.MapComponentOnGUI(); }
            finally { RenderDefenseScope.ExitHost(token); }
        }

        private static void InvokeGameComponentUpdate(GameComponent component)
        {
            if (component == null) return;
            bool strict = LibraryMod.StrictRenderDefenseActive;
            if (strict ? RenderDefenseRules.IsVanillaRenderHost(component) : RenderDefenseRules.IsTrustedHost(component))
            {
                component.GameComponentUpdate();
                return;
            }
            RenderDefenseScope.HostToken token = RenderDefenseScope.EnterHost(component, isMap3D: true,
                alreadySuppressed: strict || RenderDefenseRegistry.IsHostSuppressed(component));
            try { component.GameComponentUpdate(); }
            finally { RenderDefenseScope.ExitHost(token); }
        }

        private static void InvokeGameComponentOnGUI(GameComponent component)
        {
            if (component == null) return;
            bool strict = LibraryMod.StrictRenderDefenseActive;
            if (strict ? RenderDefenseRules.IsVanillaRenderHost(component) : RenderDefenseRules.IsTrustedHost(component))
            {
                component.GameComponentOnGUI();
                return;
            }
            RenderDefenseScope.HostToken token = RenderDefenseScope.EnterHost(component, isMap3D: false,
                alreadySuppressed: strict || RenderDefenseRegistry.IsHostSuppressed(component));
            try { component.GameComponentOnGUI(); }
            finally { RenderDefenseScope.ExitHost(token); }
        }

        private static void InvokeThingCompPostDraw(ThingComp comp)
        {
            if (comp == null) return;
            if (LibraryMod.StrictRenderDefenseActive)
            {
                if (!RenderDefenseRules.IsVanillaRenderHost(comp))
                {
                    RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                    return;
                }
                RenderDefenseScope.TrustedCompToken strictTrusted = RenderDefenseScope.EnterTrustedComp();
                try { comp.PostDraw(); }
                finally { RenderDefenseScope.ExitTrustedComp(strictTrusted); }
                return;
            }
            if (RenderDefenseRules.IsTrustedHost(comp))
            {
                RenderDefenseScope.TrustedCompToken trusted = RenderDefenseScope.EnterTrustedComp();
                try { comp.PostDraw(); }
                finally { RenderDefenseScope.ExitTrustedComp(trusted); }
                return;
            }
            RenderDefenseScope.HostToken token = RenderDefenseScope.EnterHost(comp, isMap3D: true,
                alreadySuppressed: RenderDefenseRegistry.IsHostSuppressed(comp), preserveEntityDepth: true);
            try { comp.PostDraw(); }
            finally { RenderDefenseScope.ExitHost(token); }
        }

        private static void InvokeThingCompDrawAt(ThingComp comp, Vector3 drawPos, bool flip)
        {
            if (comp == null) return;
            if (LibraryMod.StrictRenderDefenseActive)
            {
                if (!RenderDefenseRules.IsVanillaRenderHost(comp))
                {
                    RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                    return;
                }
                RenderDefenseScope.TrustedCompToken strictTrusted = RenderDefenseScope.EnterTrustedComp();
                try { comp.DrawAt(drawPos, flip); }
                finally { RenderDefenseScope.ExitTrustedComp(strictTrusted); }
                return;
            }
            if (RenderDefenseRules.IsTrustedHost(comp))
            {
                RenderDefenseScope.TrustedCompToken trusted = RenderDefenseScope.EnterTrustedComp();
                try { comp.DrawAt(drawPos, flip); }
                finally { RenderDefenseScope.ExitTrustedComp(trusted); }
                return;
            }
            RenderDefenseScope.HostToken token = RenderDefenseScope.EnterHost(comp, isMap3D: true,
                alreadySuppressed: RenderDefenseRegistry.IsHostSuppressed(comp), preserveEntityDepth: true);
            try { comp.DrawAt(drawPos, flip); }
            finally { RenderDefenseScope.ExitHost(token); }
        }

        private static void InvokeThingCompPostPrint(ThingComp comp, SectionLayer layer)
        {
            if (comp == null) return;
            if (LibraryMod.StrictRenderDefenseActive)
            {
                if (!RenderDefenseRules.IsVanillaRenderHost(comp))
                {
                    RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                    return;
                }
                RenderDefenseScope.TrustedCompToken strictTrusted = RenderDefenseScope.EnterTrustedComp();
                try { comp.PostPrintOnto(layer); }
                finally { RenderDefenseScope.ExitTrustedComp(strictTrusted); }
                return;
            }
            if (RenderDefenseRules.IsTrustedHost(comp))
            {
                RenderDefenseScope.TrustedCompToken trusted = RenderDefenseScope.EnterTrustedComp();
                try { comp.PostPrintOnto(layer); }
                finally { RenderDefenseScope.ExitTrustedComp(trusted); }
                return;
            }
            RenderDefenseScope.HostToken token = RenderDefenseScope.EnterHost(comp, isMap3D: true,
                alreadySuppressed: RenderDefenseRegistry.IsHostSuppressed(comp), preserveEntityDepth: true);
            try { comp.PostPrintOnto(layer); }
            finally { RenderDefenseScope.ExitHost(token); }
        }
    }
}
