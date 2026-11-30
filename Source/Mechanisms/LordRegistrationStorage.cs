using Verse;
using Verse.AI.Group;

namespace LihuatLib.Mechanisms
{
    internal static class LordRegistrationStorage
    {
        internal static bool Process(LordManager manager, Pawn pawn, bool remove)
        {
            bool found = false;
            foreach (Lord lord in manager.lords)
                found |= RegistrationStorage.List(lord.ownedPawns, pawn, remove);
            return found;
        }
    }
}
