using Verse.AI;

namespace LihuatLib.Mechanisms
{
    internal static class JobContinuation
    {
        internal static bool Owns(JobDriver driver, Job job) => job != null && ReferenceEquals(driver.job, job)
            && ReferenceEquals(driver.pawn.jobs.curDriver, driver) && ReferenceEquals(driver.pawn.CurJob, job);
    }
}
