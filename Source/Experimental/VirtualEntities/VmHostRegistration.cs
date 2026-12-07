using System;

namespace LihuatLib.Experimental.VirtualEntities
{
    public sealed class VmHostRegistration : IDisposable
    {
        private readonly VmTarget target;
        private readonly VmHostPhaseState state;

        internal VmHostRegistration(VmTarget target, VmHostPhase supportedPhases)
        {
            this.target = target;
            state = new VmHostPhaseState(supportedPhases);
        }

        public ulong Generation => target.Generation;
        public VmHostPhase SupportedPhases => state.SupportedPhases;
        public bool IsDisposed => target.IsDisposed;
        public VmHostPhase PausedPhases => IsDisposed ? VmHostPhase.None : state.PausedPhases;

        public bool CanRun(VmHostPhase phases) => state.CanRun(phases) && !target.IsDisposed;

        public void SetPausedPhases(VmHostPhase phases)
        {
            target.Session.RequireActive();
            ObjectDisposedException.ThrowIf(target.IsDisposed, this);
            state.SetPausedPhases(phases);
        }

        public void Dispose() => target.Dispose();
    }
}
