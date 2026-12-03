using System;
using System.Collections.Generic;
using System.Linq;
using LihuatLib.Mechanisms;
using Verse;
using Verse.AI;

namespace LihuatLib.Domains
{
    public sealed partial class DomainCoordinator
    {
        public bool TryRelease(DomainArea area, Pawn pawn)
        {
            if (!OperationScope.Transferring) throw new InvalidOperationException("No active domain transfer operation.");
            if (area?.Enclosed != true || !area.EntryCommitted || area.Ending || area.Closed || pawn?.Spawned != true
                || pawn == area.Owner || PawnLife.Dead(pawn)
                || !byMap.TryGetValue(pawn.Map, out Encounter group) || !group.Areas.Contains(area)) return false;
            DomainMember origin = OriginFor(pawn);
            var departing = new List<Pawn> { pawn };
            departing.AddRange(group.Members.Where(member => member != pawn && MapTransferIntent.BelongsTo(member, pawn)));
            IntVec3 previous = pawn.Position;
            try
            {
                var destinations = new DomainReturnDestinations(group.Areas);
                DomainReturnDestination destination = destinations.Resolve(origin?.Source ?? area.Source,
                    origin?.Position ?? (area.Anchor + previous - area.MapCenter));
                IntVec3 cell = destination.Cell;
                if (!DomainShellRules.PlaceArrival(pawn, destination.Map, ref cell)) return false;
                TransferTo(pawn, destination.Map, cell);
            }
            catch (Core.RegenerationDeniedException) { return false; }
            catch (InvalidOperationException error)
            {
                if (pawn.Map != group.Map && !PawnLife.Dead(pawn))
                {
                    try { TransferTo(pawn, group.Map, previous); }
                    catch (InvalidOperationException restore)
                    { Log.WarningOnce("[LihuatLib.Domain] Member release rollback did not finish: " + restore.Message, pawn.thingIDNumber ^ 179647924); }
                }
                Log.WarningOnce("[LihuatLib.Domain] Member release could not finish: " + error.Message, pawn.thingIDNumber ^ 158761173);
                return false;
            }
            foreach (Pawn member in departing)
            {
                byPawn.Remove(member);
                group.Members.Remove(member);
                confinement.Remove(member);
                lastContainedCells.Remove(member);
                nextConfinementWarning.Remove(member);
                foreach (DomainArea affected in group.Areas)
                {
                    affected.MemberSet.Remove(member);
                    affected.Members.RemoveAll(entry => entry.Pawn == member);
                }
                PositionChanged?.Invoke(member);
                Refresh(member, false);
            }
            if (pawn.jobs?.curJob != null) pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
            return true;
        }
    }
}
