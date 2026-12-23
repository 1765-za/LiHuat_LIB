using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using LihuatLib.Dispatching;
using RimWorld;
using HarmonyLib;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Presentation
{
    internal static class RenderLifecycleBoundary
    {
        private static readonly AccessTools.FieldRef<DynamicDrawManager, bool> drawing =
            AccessTools.FieldRefAccess<DynamicDrawManager, bool>("drawingNow");
        internal static void Install()
        {
            NativeDispatcher.Register(AccessTools.DeclaredMethod(typeof(OverlayDrawer), nameof(OverlayDrawer.DrawAllOverlays)),
                transpiler: new DispatchMethod(typeof(RenderLifecycleBoundary), nameof(OverlayVisibility)));
            NativeIlGuards.Guard(AccessTools.DeclaredMethod(typeof(Corpse), nameof(Corpse.DynamicDrawPhaseAt)),
                AccessTools.Method(typeof(RenderLifecycleBoundary), nameof(HasBody)), 0);
            NativeIlGuards.Guard(AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DeRegisterDrawable)),
                AccessTools.Method(typeof(RenderLifecycleBoundary), nameof(AllowsRemoval)), 1);
            NativeIlGuards.Scoped(AccessTools.PropertyGetter(typeof(HediffComp_Invisibility), "ForcedVisible"),
                AccessTools.Method(typeof(InvisibilityReadRules), nameof(InvisibilityReadRules.Begin)), new[] { 0 },
                AccessTools.Method(typeof(InvisibilityReadRules), nameof(InvisibilityReadRules.End)), Array.Empty<int>());
            NativeIlGuards.Scoped(AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)),
                AccessTools.Method(typeof(RenderLifecycleBoundary), nameof(BeginDraw)), new[] { 0 },
                AccessTools.Method(typeof(RenderLifecycleBoundary), nameof(EndDraw)), new[] { 0 });
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "overlaysToDraw")]
        private static extern ref Dictionary<Thing, OverlayTypes> PendingOverlays(OverlayDrawer drawer);

        private static IEnumerable<CodeInstruction> OverlayVisibility(IEnumerable<CodeInstruction> instructions)
        {
            var fogged = AccessTools.DeclaredMethod(typeof(GridsUtility), nameof(GridsUtility.Fogged), new[] { typeof(Thing) });
            var check = AccessTools.DeclaredMethod(typeof(RenderLifecycleBoundary), nameof(SkipOverlay));
            foreach (CodeInstruction instruction in instructions)
            {
                if (!instruction.Calls(fogged))
                {
                    yield return instruction;
                    continue;
                }
                yield return new CodeInstruction(instruction) { opcode = OpCodes.Ldarg_0, operand = null };
                yield return new CodeInstruction(OpCodes.Call, check);
            }
        }

        private static bool SkipOverlay(Thing thing, OverlayDrawer drawer)
        {
            if (thing.Spawned && ReferenceEquals(thing.Map?.overlayDrawer, drawer))
                return thing.Fogged();

            // A handle belongs to its original map. Dictionary.Remove preserves the active enumerator on .NET 10.
            drawer.DisposeHandle(thing);
            PendingOverlays(drawer).Remove(thing);
            return true;
        }

        private static bool BeginDraw(DynamicDrawManager manager, out bool previous)
        { previous = drawing(manager); return true; }
        private static void EndDraw(DynamicDrawManager manager, bool previous) => drawing(manager) = previous;
        private static bool AllowsRemoval(Thing thing) => !StarBlood.PawnContinuity.BlocksRemoval(thing);
        private static bool HasBody(Corpse corpse) => corpse.InnerPawn != null;
    }
}
