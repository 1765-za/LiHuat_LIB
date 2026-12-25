using System;
using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static class ErasureBody
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "mapIndexOrState")]
        private static extern ref sbyte MapState(Thing thing);
        public static long Verified { get; private set; }
        public static long Incomplete { get; private set; }
        public static string LastFailure { get; private set; }

        private static void Commit(Pawn pawn)
        {
            if (pawn.health != null) Core.PawnHealthStateAccess.Write(pawn.health, PawnHealthState.Dead);
            pawn.markedForDiscard = true;
            MapState(pawn) = -3;
            pawn.holdingOwner = null;
        }

        public static bool Apply(Pawn pawn) => Remove(pawn, true);

        public static bool Withdraw(Pawn pawn) => Remove(pawn, false);

        public static bool HasResidue(Pawn pawn) => RegistrationStorage.HasResidue(pawn);

        public static bool ApplyThing(Thing thing)
        {
            if (thing == null) return false;
            if (thing is Pawn pawn) return Apply(pawn);
            using (new OperationScope(OperationKind.TerminalDeath, thing))
            {
                try { return ApplyNonPawnBody(thing); }
                catch (Exception e) { LastFailure = e.GetType().Name + ": " + e.Message; Incomplete++; return false; }
            }
        }

        private static bool ApplyNonPawnBody(Thing thing)
        {
            LastFailure = null;
            ThingOwner container = thing.holdingOwner;
            Map map = thing.MapHeld;
            CellRect footprint = MapRegistrationStorage.Footprint(thing);
            // Allow standard Destroy/DeSpawn lifecycle cleanup (e.g. MapComponent unregistration, audio/mesh release)
            // before falling back to raw unpatched departure for entities that override Destroy/DeSpawn to no-op.
            if (!thing.Destroyed)
            {
                try { thing.Destroy(DestroyMode.Vanish); }
                catch { }
            }
            if (thing.Spawned)
            {
                try { thing.DeSpawn(DestroyMode.Vanish); }
                catch { }
            }
            ErasureDeparture.Remove(thing);
            RegistrationStorage.Process(thing, container, footprint, true);
            if (RegistrationStorage.Process(thing, container, footprint, false))
            { LastFailure = "Terminal thing registration retained."; Incomplete++; return false; }
            MapState(thing) = -3;
            thing.holdingOwner = null;
            RenderDefenseRules.OnThingSuppressed(thing, map, footprint);
            bool result = MapState(thing) == -3 && thing.Destroyed && !thing.Spawned && thing.holdingOwner == null;
            if (result) Verified++;
            else { LastFailure = "Terminal thing state retained."; Incomplete++; }
            return result;
        }

        private static bool Remove(Pawn pawn, bool stopObservers)
        {
            if (pawn == null) return false;
            if (LihuatGame.Current?.Lifecycle.BlocksInfrastructure(pawn, DestructiveEntry.Destroy) == true) return false;
            using (new OperationScope(OperationKind.TerminalDeath, pawn))
            {
                try { return ApplyBody(pawn, stopObservers); }
                catch (Exception e) { LastFailure = e.GetType().Name + ": " + e.Message; Incomplete++; return false; }
            }
        }

        private static bool ApplyBody(Pawn pawn, bool stopObservers)
        {
            LastFailure = null;
            ThingOwner container = pawn.holdingOwner;
            Corpse corpse = container?.Owner as Corpse;
            Map map = pawn.MapHeld ?? corpse?.MapHeld;
            CellRect footprint = MapRegistrationStorage.Footprint(pawn);
            CellRect corpseFootprint = corpse != null ? MapRegistrationStorage.Footprint(corpse) : CellRect.Empty;
            LihuatGame.Current?.Admission.Forget(pawn);
            RegenerationRecordScribe.CaptureLineage(pawn);
            if (stopObservers) ErasureObservers.Stop(pawn);
            ErasureRelations.Remove(pawn);
            ErasureCorpse.Retire(corpse);
            ErasureDeparture.Remove(pawn);
            RegistrationStorage.Process(pawn, container, footprint, true);
            if (RegistrationStorage.Process(pawn, container, footprint, false))
            { LastFailure = "Terminal registration retained."; Incomplete++; return false; }
            Commit(pawn);
            RenderDefenseRules.OnPawnErased(pawn, corpse, map, footprint, corpseFootprint);
            Find.ColonistBar?.MarkColonistsDirty();
            bool result = (PawnLife.Dead(pawn) || !stopObservers && pawn.health == null)
                && MapState(pawn) == -3 && pawn.markedForDiscard && pawn.holdingOwner == null
                && LihuatGame.Current?.Admission.Contains(pawn) != true;
            if (result) { ErasureReferences.Remove(pawn); Verified++; }
            else { LastFailure = "Terminal state or registration retained."; Incomplete++; }
            return result;
        }
    }
}
