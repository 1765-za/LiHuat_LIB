using System;
using System.Collections.Generic;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static class CorpseRegistration
    {
        private static readonly AccessTools.FieldRef<Thing, sbyte> mapIndex =
            AccessTools.FieldRefAccess<Thing, sbyte>("mapIndexOrState");
        private static readonly AccessTools.FieldRef<Corpse, ThingOwner<Pawn>> container =
            AccessTools.FieldRefAccess<Corpse, ThingOwner<Pawn>>("innerContainer");
        private static readonly AccessTools.FieldRef<ThingOwner<Pawn>, List<Pawn>> contents =
            AccessTools.FieldRefAccess<ThingOwner<Pawn>, List<Pawn>>("innerList");
        private static readonly Action<ThingOwner, Thing> notifyAdded = OriginalMethods.Create<Action<ThingOwner, Thing>>(
            AccessTools.DeclaredMethod(typeof(ThingOwner), "NotifyAdded"), true);

        internal static void Attach(Corpse corpse, Pawn pawn)
        {
            ThingOwner<Pawn> owner = container(corpse);
            List<Pawn> pawns = contents(owner);
            if (pawn?.health == null || ReferenceListStorage<Pawn>.Count(pawns) != 0)
                throw new InvalidOperationException("Corpse assembly requires a pawn health tracker and an empty corpse.");
            using (new OperationScope(OperationKind.TerminalDeath, pawn))
            {
                MapTransfer.Detach(pawn);
                PawnHealthStateAccess.Write(pawn.health, PawnHealthState.Dead);
                ReferenceListStorage<Pawn>.Ensure(pawns, pawn);
                pawn.holdingOwner = owner;
                if (corpse is IThingHolderEvents<Pawn> events) events.Notify_ItemAdded(pawn);
                notifyAdded(owner, pawn);
            }
        }

        public static Corpse OwnedCorpse(Pawn pawn)
            => pawn?.Corpse is Corpse corpse && !corpse.Destroyed && ReferenceEquals(corpse.InnerPawn, pawn) ? corpse : null;

        public static bool Cleared(Pawn pawn, Map source, CellRect footprint)
            => mapIndex(pawn) < 0 && !MapRegistrationStorage.HasPawnBody(source, pawn, footprint)
                && (!OperationScope.Terminates(pawn) || !RenderDefenseRules.ProcessTemporaryDrawing(pawn, false));

        public static bool Settle(Pawn pawn) => Settle(pawn, pawn.MapHeld, MapRegistrationStorage.Footprint(pawn));

        public static bool Settle(Pawn pawn, Map source, CellRect footprint)
        {
            if (!OperationScope.Terminates(pawn))
                throw new InvalidOperationException("Corpse registration settlement requires a terminal operation.");
            Corpse corpse = OwnedCorpse(pawn);
            if (pawn.health == null || (corpse == null && Find.WorldPawns?.AllPawnsDead.Contains(pawn) != true)) return false;
            if (corpse == null && pawn.holdingOwner?.Owner is IThingHolder holder && holder is not Map) return false;

            int index = mapIndex(pawn);
            if (index >= 0)
            {
                mapIndex(pawn) = -1;
                if (index < Find.Maps.Count)
                {
                    Map registered = Find.Maps[index];
                    CellRect occupied = MapRegistrationStorage.Footprint(pawn);
                    MapTransferResidue.Clear(registered, pawn, occupied);
                    if (MapRegistrationStorage.HasPawnBody(registered, pawn, occupied)) return false;
                }
            }
            // The corpse remains drawable. Only retire transient submissions of the live pawn.
            RenderDefenseRules.ProcessTemporaryDrawing(pawn, true);
            if (MapRegistrationStorage.HasPawnBody(source, pawn, footprint))
                MapTransferResidue.Clear(source, pawn, footprint);
            if (!Cleared(pawn, source, footprint)) return false;

            if (corpse != null)
            {
                if (!ReferenceEquals(OwnedCorpse(pawn), corpse)) return false;
                if (corpse.MapHeld != null && Find.WorldPawns?.Contains(pawn) == true)
                {
                    WorldRegistrationStorage.Process(Find.WorldPawns, pawn, true);
                    if (Find.WorldPawns.Contains(pawn)) return false;
                }
            }
            else
            {
                if (pawn.holdingOwner?.Owner is Map) pawn.holdingOwner = null;
                if (pawn.holdingOwner != null || !Find.WorldPawns.AllPawnsDead.Contains(pawn)) return false;
            }
            PawnHealthStateAccess.Write(pawn.health, PawnHealthState.Dead);
            if (index >= 0) LifecycleComponentRelease.Killed(pawn);
            return PawnLife.Dead(pawn);
        }

        internal static void SettleDeveloperDeath(Pawn pawn, Map previousMap, CellRect previousFootprint)
        {
            if (pawn?.health == null || !PawnLife.Dead(pawn)) return;
            int index = mapIndex(pawn);
            Map activeMap = index >= 0 && index < Find.Maps.Count ? Find.Maps[index] : null;
            Map source = activeMap ?? previousMap;
            CellRect footprint = activeMap != null ? MapRegistrationStorage.Footprint(pawn) : previousFootprint;
            bool hasPreviousResidue = previousMap != null && previousMap != source && !previousMap.Disposed
                && MapRegistrationStorage.HasPawnBody(previousMap, pawn, previousFootprint);
            bool hasSourceResidue = source != null && !source.Disposed && MapRegistrationStorage.HasPawnBody(source, pawn, footprint);
            if (index < 0 && !hasSourceResidue && !hasPreviousResidue) return;

            using (new OperationScope(OperationKind.TerminalDeath, pawn))
            {
                if (!Settle(pawn, source, footprint))
                {
                    if (index >= 0) mapIndex(pawn) = -1;
                    if (activeMap != null && !activeMap.Disposed) MapTransferResidue.Clear(activeMap, pawn, footprint);
                    if (source != null && source != activeMap && !source.Disposed) MapTransferResidue.Clear(source, pawn, footprint);
                    if (index >= 0) LifecycleComponentRelease.Killed(pawn);
                }
                if (hasPreviousResidue) MapTransferResidue.Clear(previousMap, pawn, previousFootprint);
            }
            Find.ColonistBar?.MarkColonistsDirty();
        }
    }
}
