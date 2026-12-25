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
        private static readonly Assembly libraryAssembly = typeof(OperationScope).Assembly;
        [ThreadStatic] private static int transfer;
        [ThreadStatic] private static int rebirth;
        [ThreadStatic] private static int terminal;
        [ThreadStatic] private static OperationScope current;
        private static int activeScopeCount;
        private readonly OperationKind kind;
        private readonly Thing subject;
        private readonly Assembly owner;
        private readonly bool isInfrastructure;
        private readonly OperationScope previous;
        private readonly bool entered;
        private bool disposed;

        public static bool Transferring
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get => Volatile.Read(ref activeScopeCount) > 0 && transfer > 0
                && HasKindForCaller(OperationKind.Transfer, Assembly.GetCallingAssembly());
        }
        public static bool Rebirthing
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get => Volatile.Read(ref activeScopeCount) > 0 && rebirth > 0
                && HasKindForCaller(OperationKind.Rebirth, Assembly.GetCallingAssembly());
        }
        public static bool Terminating
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get => Volatile.Read(ref activeScopeCount) > 0 && terminal > 0
                && HasKindForCaller(OperationKind.TerminalDeath, Assembly.GetCallingAssembly());
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool MedicalFor(Thing thing) =>
            (Volatile.Read(ref activeScopeCount) > 0 && AllowsForCaller(OperationKind.Medical, thing, Assembly.GetCallingAssembly()))
            || DeveloperExecution.Allows(thing);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool ControlsDamage(Thing thing) =>
            Volatile.Read(ref activeScopeCount) > 0 && AllowsForCaller(OperationKind.ControlledDamage, thing, Assembly.GetCallingAssembly());
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool CheckingTerminalInjury(Pawn pawn) =>
            Volatile.Read(ref activeScopeCount) > 0 && AllowsForCaller(OperationKind.TerminalInjury, pawn, Assembly.GetCallingAssembly());

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool Terminates(Thing thing) =>
            Volatile.Read(ref activeScopeCount) > 0 && HasTerminalIntentForCaller(thing, Assembly.GetCallingAssembly());

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool HasTerminalIntent(Thing thing) =>
            Volatile.Read(ref activeScopeCount) > 0 && HasTerminalIntentForCaller(thing, Assembly.GetCallingAssembly());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool AuthorizesOwner(Assembly scopeOwner, Assembly targetOwner)
        {
            if (ReferenceEquals(scopeOwner, libraryAssembly)) return true;
            if (targetOwner == null) return InfrastructureAssemblies.ContainsUnobserved(scopeOwner);
            return ReferenceEquals(scopeOwner, targetOwner);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TransferringFor(Assembly ownerAssembly) =>
            Volatile.Read(ref activeScopeCount) > 0 && transfer > 0 && HasKindForOwner(OperationKind.Transfer, ownerAssembly);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool RebirthingFor(Assembly ownerAssembly) =>
            Volatile.Read(ref activeScopeCount) > 0 && rebirth > 0 && HasKindForOwner(OperationKind.Rebirth, ownerAssembly);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TerminatesFor(Thing thing, Assembly ownerAssembly) =>
            Volatile.Read(ref activeScopeCount) > 0 && thing != null && HasTerminalIntentForOwner(thing, ownerAssembly);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool MedicalForOwner(Thing thing, Assembly ownerAssembly) =>
            (Volatile.Read(ref activeScopeCount) > 0 && thing != null && AllowsForOwner(OperationKind.Medical, thing, ownerAssembly))
            || DeveloperExecution.Allows(thing);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool HasLibraryTerminalIntent(Thing thing)
        {
            if (Volatile.Read(ref activeScopeCount) == 0 || thing == null) return false;
            Pawn corpseInner = thing is Corpse corpse ? corpse.InnerPawn : null;
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.kind == OperationKind.TerminalDeath && ReferenceEquals(scope.owner, libraryAssembly)
                    && (ReferenceEquals(scope.subject, thing) || corpseInner != null && ReferenceEquals(scope.subject, corpseInner)))
                    return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool HasInfrastructureScope(OperationKind kind, Thing thing)
        {
            if (Volatile.Read(ref activeScopeCount) == 0 || thing == null) return false;
            Pawn corpseInner = kind == OperationKind.TerminalDeath && thing is Corpse corpse ? corpse.InnerPawn : null;
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.isInfrastructure && scope.kind == kind
                    && (ReferenceEquals(scope.subject, thing) || corpseInner != null && ReferenceEquals(scope.subject, corpseInner)))
                    return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool HasInfrastructureKind(OperationKind kind)
        {
            if (Volatile.Read(ref activeScopeCount) == 0) return false;
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.isInfrastructure && scope.kind == kind) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool BypassesHandler(OperationKind kind, Thing thing, Assembly handlerOwner, bool handlerIsInfrastructure)
        {
            if (Volatile.Read(ref activeScopeCount) == 0 || thing == null) return false;
            Pawn corpseInner = kind == OperationKind.TerminalDeath && thing is Corpse corpse ? corpse.InnerPawn : null;
            for (OperationScope scope = current; scope != null; scope = scope.previous)
            {
                if (scope.kind != kind) continue;
                if (!ReferenceEquals(scope.subject, thing) && (corpseInner == null || !ReferenceEquals(scope.subject, corpseInner))) continue;
                if (ReferenceEquals(scope.owner, libraryAssembly) || ReferenceEquals(scope.owner, handlerOwner)
                    || scope.isInfrastructure && !handlerIsInfrastructure)
                    return true;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool AppliesToCaller(OperationScope scope, Assembly caller)
        {
            if (ReferenceEquals(scope.owner, libraryAssembly)) return true;
            if (ReferenceEquals(caller, libraryAssembly)) return scope.isInfrastructure;
            if (ReferenceEquals(scope.owner, caller)) return true;
            return scope.isInfrastructure && !InfrastructureAssemblies.ContainsUnobserved(caller);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool AppliesToOwner(OperationScope scope, Assembly ownerAssembly)
        {
            if (ReferenceEquals(scope.owner, libraryAssembly)) return true;
            if (ownerAssembly == null) return scope.isInfrastructure;
            return ReferenceEquals(scope.owner, ownerAssembly);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasKindForCaller(OperationKind kind, Assembly caller)
        {
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.kind == kind && AppliesToCaller(scope, caller)) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasKindForOwner(OperationKind kind, Assembly ownerAssembly)
        {
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.kind == kind && AppliesToOwner(scope, ownerAssembly)) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool AllowsForCaller(OperationKind kind, Thing thing, Assembly caller)
        {
            if (thing == null) return false;
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.kind == kind && ReferenceEquals(scope.subject, thing) && AppliesToCaller(scope, caller)) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool AllowsForOwner(OperationKind kind, Thing thing, Assembly ownerAssembly)
        {
            if (thing == null) return false;
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.kind == kind && ReferenceEquals(scope.subject, thing) && AppliesToOwner(scope, ownerAssembly)) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasTerminalIntentForCaller(Thing thing, Assembly caller)
        {
            if (thing == null) return false;
            Pawn corpseInner = thing is Corpse corpse ? corpse.InnerPawn : null;
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.kind == OperationKind.TerminalDeath
                    && (ReferenceEquals(scope.subject, thing) || corpseInner != null && ReferenceEquals(scope.subject, corpseInner))
                    && AppliesToCaller(scope, caller))
                    return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasTerminalIntentForOwner(Thing thing, Assembly ownerAssembly)
        {
            if (thing == null) return false;
            Pawn corpseInner = thing is Corpse corpse ? corpse.InnerPawn : null;
            for (OperationScope scope = current; scope != null; scope = scope.previous)
                if (scope.kind == OperationKind.TerminalDeath
                    && (ReferenceEquals(scope.subject, thing) || corpseInner != null && ReferenceEquals(scope.subject, corpseInner))
                    && AppliesToOwner(scope, ownerAssembly))
                    return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public OperationScope(OperationKind kind) : this(kind, null, Assembly.GetCallingAssembly(), InfrastructureAssemblies.ResolveInfrastructureCaller(Assembly.GetCallingAssembly())) { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public OperationScope(OperationKind kind, Thing subject) : this(kind, subject, Assembly.GetCallingAssembly(), InfrastructureAssemblies.ResolveInfrastructureCaller(Assembly.GetCallingAssembly())) { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private OperationScope(OperationKind kind, Thing subject, Assembly observedCaller, Assembly infrastructureOwner)
        {
            if (kind < OperationKind.Transfer || kind > OperationKind.TerminalInjury)
                throw new ArgumentOutOfRangeException(nameof(kind));
            if (subject == null && kind != OperationKind.Transfer && kind != OperationKind.Rebirth)
                throw new ArgumentNullException(nameof(subject));
            this.kind = kind;
            this.subject = subject;
            bool isInfra = infrastructureOwner != null;
            Assembly resolvedOwner = isInfra ? infrastructureOwner
                : (observedCaller != null && !observedCaller.IsDynamic && ConsumerAssemblies.ContainsUnobserved(observedCaller) ? observedCaller : null);
            if (resolvedOwner == null || !InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly(), typeof(OperationScope).Assembly)) return;
            owner = resolvedOwner;
            isInfrastructure = isInfra;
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

        private bool HasOuterTransferForOwner()
        {
            for (OperationScope scope = previous; scope != null; scope = scope.previous)
                if (scope.kind == OperationKind.Transfer && AuthorizesOwner(scope.owner, owner)) return true;
            return false;
        }

        public void Dispose()
        {
            if (disposed || !entered) return;
            if (!ReferenceEquals(current, this)) throw new InvalidOperationException("Operation scopes must exit in reverse entry order.");
            try
            {
                if (kind == OperationKind.Transfer && !HasOuterTransferForOwner()) StarBlood.PawnContinuity.AcceptTransfers(owner);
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
