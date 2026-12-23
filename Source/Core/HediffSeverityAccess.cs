using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Core
{
    internal static class HediffSeverityAccess
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "severityInt")]
        private static extern ref float Slot(Hediff hediff);

        internal static float Read(Hediff hediff) => Slot(hediff);
        internal static void Write(Hediff hediff, float value) => Slot(hediff) = value;
    }
}
