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

        private static bool Remove(Pawn pawn, bool stopObservers)
        {
            if (pawn == null) return false;
            if (LihuatGame.Current?.Lifecycle.Block(pawn, DestructiveEntry.Destroy) == true) return false;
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
            CellRect footprint = MapRegistrationStorage.Footprint(pawn);
            LihuatGame.Current?.Admission.Forget(pawn);
            if (stopObservers) ErasureObservers.Stop(pawn);
            ErasureRelations.Remove(pawn);
            ErasureCorpse.Retire(corpse);
            ErasureDeparture.Remove(pawn);
            RegistrationStorage.Process(pawn, container, footprint, true);
            bool releasedFromContainer = !RegistrationStorage.Holder(container, pawn, false);
            if (releasedFromContainer) Commit(pawn);
            Find.ColonistBar?.MarkColonistsDirty();
            bool result = releasedFromContainer && (PawnLife.Dead(pawn) || !stopObservers && pawn.health == null)
                && MapState(pawn) == -3 && pawn.markedForDiscard && pawn.holdingOwner == null
                && LihuatGame.Current?.Admission.Contains(pawn) != true
                && !RegistrationStorage.Process(pawn, container, footprint, false);
            if (result) { ErasureReferences.Remove(pawn); Verified++; }
            else { LastFailure = "Terminal state or registration retained."; Incomplete++; }
            return result;
        }
    }
}
