using System;
using System.Threading;

namespace LihuatLib.Experimental.VirtualEntities
{
    [Flags]
    public enum VmHostPhase
    {
        None = 0,
        Input = 1,
        Simulation = 2,
        Projection = 4,
        All = Input | Simulation | Projection
    }

    internal sealed class VmHostPhaseState(VmHostPhase supportedPhases)
    {
        private int paused;

        internal VmHostPhase SupportedPhases { get; } = supportedPhases;
        internal VmHostPhase PausedPhases => (VmHostPhase)Volatile.Read(ref paused);

        internal bool CanRun(VmHostPhase phases)
            => phases != VmHostPhase.None && (phases & ~SupportedPhases) == 0 && (PausedPhases & phases) == 0;

        internal void SetPausedPhases(VmHostPhase phases)
        {
            if ((phases & ~SupportedPhases) != 0) throw new ArgumentOutOfRangeException(nameof(phases));
            Volatile.Write(ref paused, (int)phases);
        }
    }
}
