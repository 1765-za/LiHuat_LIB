using Verse;
using Verse.AI.Group;

namespace LihuatLib.Mechanisms
{
    internal static class LordRegistrationStorage
    {
        internal static bool Process(LordManager manager, Pawn pawn, bool remove)
        {
            bool linked = ReferenceEquals(pawn.lord?.lordManager, manager);
            bool found = linked;
            foreach (Lord lord in manager.lords)
                found |= RegistrationStorage.List(lord.ownedPawns, pawn, remove);
            if (remove && linked)
            {
                pawn.lord = null;
                if (pawn.mindState != null) pawn.mindState.duty = null;
            }
            return found;
        }
    }
}
