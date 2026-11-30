using RimWorld;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class ErasureReferences
    {
        internal static void Remove(Pawn pawn)
        {
            Find.PlayLog?.Notify_PawnDiscarded(pawn, true);
            Find.BattleLog?.Notify_PawnDiscarded(pawn, true);
            Find.TaleManager?.Notify_PawnDiscarded(pawn, true);
            Find.QuestManager?.Notify_PawnDiscarded(pawn);
            foreach (Pawn observer in PawnsFinder.AllMapsWorldAndTemporary_Alive)
                observer.needs?.mood?.thoughts.memories.Notify_PawnDiscarded(pawn);
        }
    }
}
