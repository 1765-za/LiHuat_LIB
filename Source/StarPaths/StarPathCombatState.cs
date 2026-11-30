using Verse;

namespace LihuatLib.StarPaths
{
    internal sealed class StarPathCombatState : IExposable
    {
        internal int HitCounter;
        internal int LastCombatTick = -360;
        internal int NextCounterPulseTick;
        internal int NextPhaseDodgeTick;

        public void ExposeData()
        {
            Scribe_Values.Look(ref HitCounter, "hitCounter");
            Scribe_Values.Look(ref LastCombatTick, "lastCombatTick", -360);
            Scribe_Values.Look(ref NextCounterPulseTick, "nextCounterPulseTick");
            Scribe_Values.Look(ref NextPhaseDodgeTick, "nextPhaseDodgeTick");
        }
    }
}
