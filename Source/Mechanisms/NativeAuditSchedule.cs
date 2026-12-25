namespace LihuatLib.Mechanisms
{
    internal sealed class NativeAuditSchedule
    {
        private const int NormalInterval = 15;
        private const int AlertInterval = 4;
        private const int BurstInterval = 2;
        private const int RecentActivityFrames = 90;

        private ulong lastGeneration;
        private long lastRepairs;
        private int frames;
        private int burstRemaining;
        private int alertRemaining;

        internal bool Due(ulong generation, long repairs, out bool refreshModules)
        {
            refreshModules = generation != lastGeneration;
            if (repairs != lastRepairs)
            {
                lastRepairs = repairs;
                alertRemaining = RecentActivityFrames;
            }
            if (refreshModules)
            {
                lastGeneration = generation;
                burstRemaining = RecentActivityFrames;
                frames = 0;
                return true;
            }

            int interval = burstRemaining > 0 ? BurstInterval : alertRemaining > 0 ? AlertInterval : NormalInterval;
            if (burstRemaining > 0) burstRemaining--;
            if (alertRemaining > 0) alertRemaining--;
            if (++frames < interval) return false;
            frames = 0;
            return true;
        }
    }
}
