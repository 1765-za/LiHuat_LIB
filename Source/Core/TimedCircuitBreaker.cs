using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Core
{
    public sealed class TimedCircuitBreaker : IExposable
    {
        private sealed class BreakerState
        {
            internal int UntilTick = -1;
        }

        private static readonly RetainedTable<TimedCircuitBreaker, BreakerState> states = new();

        public int UntilTick
        {
            get => states.Get(this).UntilTick;
            [MethodImpl(MethodImplOptions.NoInlining)]
            set
            {
                if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                    throw new InvalidOperationException("Circuit breaker changes require infrastructure authority.");
                states.Get(this).UntilTick = value;
            }
        }

        public bool Active(int now) => states.Get(this).UntilTick > now;
        public int Remaining(int now) => Math.Max(0, states.Get(this).UntilTick - now);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool Trip(int now, int duration)
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                throw new InvalidOperationException("Circuit breaker changes require infrastructure authority.");
            if (duration <= 0) throw new ArgumentOutOfRangeException(nameof(duration));
            int until = checked(now + duration);
            BreakerState state = states.Get(this);
            if (state.UntilTick >= until) return false;
            state.UntilTick = until;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool ClearExpired(int now)
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                throw new InvalidOperationException("Circuit breaker changes require infrastructure authority.");
            BreakerState state = states.Get(this);
            if (state.UntilTick < 0 || now < state.UntilTick) return false;
            state.UntilTick = -1;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool TryReset(int now, int cost, Func<int, bool> spend)
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                throw new InvalidOperationException("Circuit breaker changes require infrastructure authority.");
            BreakerState state = states.Get(this);
            if (state.UntilTick <= now || cost < 0 || spend == null) return false;
            if (cost > 0 && !spend(cost)) return false;
            state.UntilTick = -1;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Clear()
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                throw new InvalidOperationException("Circuit breaker changes require infrastructure authority.");
            states.Get(this).UntilTick = -1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ExposeData() => ExposeTick("untilTick", ScribeReadContext.LoadingValues(this));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ExposeData(string label)
        {
            bool loading = Scribe.mode == LoadSaveMode.LoadingVars
                && InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly())
                && ScribeReadContext.LoadingInlineValues();
            ExposeTick(label, loading);
        }

        private void ExposeTick(string label, bool loading)
        {
            if (!loading && Scribe.mode != LoadSaveMode.Saving) return;
            BreakerState state = states.Get(this);
            int untilTick = state.UntilTick;
            Scribe_Values.Look(ref untilTick, label, -1);
            if (loading) state.UntilTick = untilTick;
        }
    }
}
