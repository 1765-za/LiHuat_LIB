using System;
using HarmonyLib;
using LihuatLib.Mechanisms;
using RimWorld;
using Verse;
using Verse.AI;

namespace LihuatLib.Domains
{
    internal static class PawnFlightRules
    {
        [ThreadStatic] private static FlightScope landing;
        internal static bool Restores(Pawn pawn, JobQueue queue) => queue != null && pawn?.Spawned == true
            && landing?.Passenger == pawn && ReferenceEquals(landing.Queue, queue) && landing.Destination == pawn.Map;

        internal sealed class FlightScope : IDisposable
        {
            private readonly MapTransferIntent intent;
            private readonly OperationScope operation;
            internal readonly Pawn Passenger;
            internal readonly JobQueue Queue;
            internal readonly Map Destination;
            private readonly FlightScope previous;
            internal FlightScope(Thing thing, Map map, Pawn passenger = null)
            {
                if (passenger != null)
                {
                    Passenger = passenger;
                    Queue = AccessTools.Field(thing.GetType(), "jobQueue")?.GetValue(thing) as JobQueue;
                    Destination = map;
                    previous = landing;
                }
                intent = new MapTransferIntent(thing, map);
                operation = new OperationScope(OperationKind.Transfer);
                if (Passenger != null) landing = this;
            }
            public void Dispose()
            {
                if (Passenger != null) landing = previous;
                try { operation.Dispose(); } finally { intent.Dispose(); }
            }
        }
        internal static bool BeginTakeoff<TFlyer>(Pawn pawn, ref IntVec3 destination, out FlightScope scope, ref TFlyer result) where TFlyer : Thing
            => BeginTakeoffWithAbility(null, pawn, ref destination, null, out scope, ref result);
        internal static bool BeginTakeoffWithDef<TFlyer>(ThingDef flyingDef, Pawn pawn, ref IntVec3 destination, out FlightScope scope, ref TFlyer result) where TFlyer : Thing
            => BeginTakeoffWithAbility(flyingDef, pawn, ref destination, null, out scope, ref result);
        internal static bool BeginTakeoffWithAbility<TFlyer>(ThingDef flyingDef, Pawn pawn, ref IntVec3 destination, Ability triggeringAbility, out FlightScope scope, ref TFlyer result) where TFlyer : Thing
        {
            scope = null;
            Map map = pawn?.Map ?? Integrations.ThrowFlightIntegration.ReleaseMap(pawn, flyingDef);
            if (map == null || PawnLife.Dead(pawn) || pawn.Destroyed || pawn.Discarded
                || LihuatGame.Current?.Lifecycle.AllowsRegistration(pawn) == false
                || LihuatGame.Current?.Lifecycle.AllowsFlight(pawn, flyingDef, destination, triggeringAbility) == false)
            {
                result = null;
                return false;
            }
            if (LihuatGame.Current?.Domains.Contains(pawn) == true) destination = destination.ClampInsideMap(map);
            if (!DomainShellRules.PlaceArrival(pawn, map, ref destination))
                destination = pawn.Spawned ? pawn.PositionHeld : Integrations.ThrowFlightIntegration.ReleaseCell(pawn.PositionHeld);
            scope = new FlightScope(pawn, map);
            return true;
        }
        internal static void Depart(Thing thing, DestroyMode mode) => MapTransfer.Detach(thing);
        internal static bool BeginLanding(Thing flyer, out FlightScope scope)
        {
            scope = null;
            if (!KeepValid(flyer)) return false;
            scope = new FlightScope(flyer, flyer.Map, ((IThingHolder)flyer).GetDirectlyHeldThings()[0] as Pawn);
            return true;
        }
        internal static void End(FlightScope scope) => scope?.Dispose();
        internal static bool HasPassenger(Thing flyer) => ((IThingHolder)flyer).GetDirectlyHeldThings()?.Count > 0;
        internal static bool KeepValid(Thing flyer)
        {
            if (HasPassenger(flyer)) return true;
            if (!flyer.Destroyed) flyer.Destroy();
            return false;
        }
    }
}
