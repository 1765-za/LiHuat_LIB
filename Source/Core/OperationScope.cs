using System;

namespace LihuatLib.Core
{
    using Verse;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading;
    public enum OperationKind { Transfer, Rebirth, TerminalDeath, Medical, ControlledDamage, TerminalInjury }

    public sealed class OperationScope : IDisposable
    {
        [ThreadStatic] private static int transfer;
        [ThreadStatic] private static int rebirth;
        [ThreadStatic] private static int terminal;
        [ThreadStatic] private static OperationScope current;
        private static int activeScopeCount;
        private readonly OperationKind kind;
        private readonly Thing subject;
        private readonly OperationScope previous;
        private readonly bool entered;
        private bool disposed;

        public static bool Transferring
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Volatile.Read(ref activeScopeCount) > 0 && transfer > 0;
        }
        public static bool Rebirthing
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Volatile.Read(ref activeScopeCount) > 0 && rebirth > 0;
        }
        public static bool Terminating
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Volatile.Read(ref activeScopeCount) > 0 && terminal > 0;
        }
        public static bool MedicalFor(Thing thing) => Allows(OperationKind.Medical, thing) || DeveloperExecution.Allows(thing);
        public static bool ControlsDamage(Thing thing) => Allows(OperationKind.ControlledDamage, thing);
        public static bool CheckingTerminalInjury(Pawn pawn) => Allows(OperationKind.TerminalInjury, pawn);

        public static bool Terminates(Thing thing) => HasTerminalIntent(thing);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasTerminalIntent(Thing thing) => Volatile.Read(ref activeScopeCount) > 0
            && (Allows(OperationKind.TerminalDeath, thing)
                || thing is Corpse corpse && Allows(OperationKind.TerminalDeath, corpse.InnerPawn));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Allows(OperationKind kind, Thing thing)
        {
            if (Volatile.Read(ref activeScopeCount) == 0 || thing == null) return false;
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.kind == kind && ReferenceEquals(scope.subject, thing)) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public OperationScope(OperationKind kind) : this(kind, null, InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly())) { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public OperationScope(OperationKind kind, Thing subject) : this(kind, subject, InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly())) { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private OperationScope(OperationKind kind, Thing subject, bool authorized)
        {
            if (kind < OperationKind.Transfer || kind > OperationKind.TerminalInjury)
                throw new ArgumentOutOfRangeException(nameof(kind));
            if (subject == null && kind != OperationKind.Transfer && kind != OperationKind.Rebirth)
                throw new ArgumentNullException(nameof(subject));
            this.kind = kind;
            this.subject = subject;
            if (!authorized || !InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly(), typeof(OperationScope).Assembly)) return;
            entered = true;
            previous = current;
            current = this;
            Interlocked.Increment(ref activeScopeCount);
            Adjust(1);
        }

        private void Adjust(int change)
        {
            switch (kind)
            {
                case OperationKind.Transfer: transfer += change; break;
                case OperationKind.Rebirth: rebirth += change; break;
                case OperationKind.TerminalDeath: terminal += change; break;
            }
        }

        public void Dispose()
        {
            if (disposed || !entered) return;
            if (!ReferenceEquals(current, this)) throw new InvalidOperationException("Operation scopes must exit in reverse entry order.");
            try
            {
                if (kind == OperationKind.Transfer && transfer == 1) StarBlood.PawnContinuity.AcceptTransfers();
            }
            finally
            {
                current = previous;
                Adjust(-1);
                Interlocked.Decrement(ref activeScopeCount);
                disposed = true;
            }
        }
    }
}
