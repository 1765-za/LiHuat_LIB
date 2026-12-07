using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Core
{
    internal static class PawnHealthStateAccess
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "healthState")]
        private static extern ref PawnHealthState State(Pawn_HealthTracker health);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pawn")]
        private static extern ref Pawn Owner(Pawn_HealthTracker health);

        internal static PawnHealthState Read(Pawn_HealthTracker health) => State(health);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Write(Pawn_HealthTracker health, PawnHealthState value)
        {
            State(health) = value;
            if (value == PawnHealthState.Dead)
                LihuatGame.Current?.Admission.MarkDead(Owner(health));
        }
    }
}
