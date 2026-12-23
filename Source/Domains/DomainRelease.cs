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
        private static bool SettledOn(Pawn pawn, Map map) => pawn != null && map != null
            && pawn.Spawned && pawn.Map == map && PawnMapPresence.Registered(pawn, map);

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
            Rot4 previousRotation = pawn.Rotation;
            bool wasDrafted = false;
            Map destinationMap = null;
            try
            {
                using (new PawnGenerationBoundary.CancellationScope(true))
                {
                    wasDrafted = pawn.Drafted;
                    var destinations = new DomainReturnDestinations(group.Areas);
                    DomainReturnDestination destination = destinations.Resolve(origin?.Source ?? area.Source,
                        origin?.Position ?? (area.Anchor + previous - area.MapCenter));
                    destinationMap = destination.Map;
                    IntVec3 cell = destination.Cell;
                    if (!DomainShellRules.PlaceArrival(pawn, destinationMap, ref cell)) return false;
                    TransferTo(pawn, destinationMap, cell);
                }
            }
            catch (Exception error) when (error is Core.RegenerationDeniedException || error is InvalidOperationException)
            {
                bool cancelled = error is Core.RegenerationDeniedException;
                bool settledInDomain = SettledOn(pawn, group.Map);
                if (!settledInDomain && !PawnLife.Dead(pawn) && !pawn.Destroyed)
                {
                    using (new PawnGenerationBoundary.SuspendCancellationScope(true))
                    try
                    {
                        TransferTo(pawn, group.Map, previous);
                        pawn.Rotation = previousRotation;
                        if (wasDrafted && pawn.drafter != null) pawn.drafter.Drafted = true;
                    }
                    catch (Exception restore) when (restore is InvalidOperationException || restore is Core.RegenerationDeniedException)
                    {
                        Log.WarningOnce("[LihuatLib.Domain] Member release rollback did not finish: " + restore.Message, pawn.thingIDNumber ^ 179647924);
                    }
                    settledInDomain = SettledOn(pawn, group.Map);
                }
                if (settledInDomain)
                {
                    RememberContained(pawn);
                    if (!cancelled)
                        Log.WarningOnce("[LihuatLib.Domain] Member release could not finish: " + error.Message, pawn.thingIDNumber ^ 158761173);
                    return false;
                }
                if (!PawnLife.Dead(pawn) && !pawn.Destroyed && SettledOn(pawn, destinationMap))
                {
                    Log.WarningOnce("[LihuatLib.Domain] Member release rollback could not reclaim pawn from destination; releasing membership.", pawn.thingIDNumber ^ 182491037);
                }
                else
                {
                    if (!PawnLife.Dead(pawn) && !pawn.Destroyed)
                        Log.WarningOnce("[LihuatLib.Domain] Member release could not verify pawn on domain map: " + error.Message, pawn.thingIDNumber ^ 158761173);
                    return false;
                }
            }
            foreach (Pawn member in departing)
            {
                if (member != pawn && member.MapHeld == group.Map) continue;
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
                positionChanged?.Invoke(member);
                Refresh(member, false);
            }
            SyncHints();
            if (pawn.jobs?.curJob != null) pawn.jobs.EndCurrentJob(JobCondition.InterruptForced, startNewJob: false);
            return true;
        }
    }
}
