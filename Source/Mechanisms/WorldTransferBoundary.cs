using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.Dispatching;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class WorldTransferBoundary
    {
        internal static void Install()
        {
            NativeDispatcher.Register(AccessTools.DeclaredMethod(typeof(FlyShipLeaving), "LeaveMap"),
                transpiler: new DispatchMethod(typeof(WorldTransferBoundary), nameof(StableDeparture)) { order = 537 });
            NativeIlGuards.FilterArguments(AccessTools.Method(typeof(Thing), nameof(Thing.DeSpawnOrDeselect)),
                AccessTools.Method(typeof(WorldDepartureScope), nameof(WorldDepartureScope.Complete)), 0);
            Scope(AccessTools.Method(typeof(Pawn), nameof(Pawn.ExitMap)), 0);
            Scope(AccessTools.Method(typeof(Caravan), nameof(Caravan.AddPawn)), 1);
        }

        private static IEnumerable<CodeInstruction> StableDeparture(IEnumerable<CodeInstruction> instructions)
        {
            var contents = AccessTools.Field(typeof(ActiveTransporterInfo), nameof(ActiveTransporterInfo.innerContainer));
            var enumerate = AccessTools.DeclaredMethod(typeof(IEnumerable<Thing>), nameof(IEnumerable<Thing>.GetEnumerator));
            var passengers = AccessTools.DeclaredMethod(typeof(WorldTransferBoundary), nameof(Passengers));
            CodeInstruction previous = null;
            foreach (var line in instructions)
            {
                if (previous?.opcode == OpCodes.Ldfld && Equals(previous.operand, contents) && line.Calls(enumerate))
                {
                    line.opcode = OpCodes.Call;
                    line.operand = passengers;
                }
                yield return line;
                previous = line;
            }
        }

        private static IEnumerator<Thing> Passengers(ThingOwner contents)
        {
            if (contents == null) yield break;
            // ExitMap may detach the current passenger and anyone carried by them.
            var passengers = new List<Pawn>();
            for (int i = 0; i < contents.Count; i++)
                if (contents[i] is Pawn pawn) passengers.Add(pawn);
            foreach (Pawn pawn in passengers)
                if (pawn.holdingOwner == contents) yield return pawn;
        }

        private static void Scope(System.Reflection.MethodInfo method, int pawnArgument)
            => NativeIlGuards.Scoped(method, AccessTools.Method(typeof(WorldTransferBoundary), nameof(Begin)), new[] { pawnArgument },
                AccessTools.Method(typeof(WorldTransferBoundary), nameof(End)), Array.Empty<int>());

        private static bool Begin(Pawn pawn, out WorldDepartureScope scope)
        {
            scope = null;
            if (LihuatGame.Current?.Lifecycle.BeforeWorldDeparture(pawn) == false) return false;
            var domains = LihuatGame.Current?.Domains;
            if (domains?.AllowsDestination(pawn, null) == false
                || pawn.carryTracker?.CarriedThing is Thing carried && domains?.AllowsDestination(carried, null) == false) return false;
            scope = new WorldDepartureScope(pawn);
            return true;
        }

        private static void End(WorldDepartureScope scope) => scope?.Dispose();
    }
}
