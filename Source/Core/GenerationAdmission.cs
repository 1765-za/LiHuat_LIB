using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Core
{
    public sealed class GenerationAdmission
    {
        private sealed class Identity
        {
            internal ulong Value;
            internal volatile bool DeathCommitted;
        }
        public sealed class RecoveryPermit : IDisposable
        {
            private readonly GenerationAdmission owner;
            private readonly ulong ticket;
            private bool disposed;
            internal RecoveryPermit(GenerationAdmission owner, ulong ticket) { this.owner = owner; this.ticket = ticket; }
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Dispose()
            {
                if (disposed) return;
                NativeGenerationAdmission.EndRecovery(owner.session, ticket);
                disposed = true;
            }
        }
        private sealed class Storage
        {
            internal readonly ConditionalWeakTable<Pawn, Identity> Identities = new();
            internal readonly Dictionary<string, bool> Prohibitions = new();
        }
        private static readonly RetainedTable<GenerationAdmission, Storage> storage = new();
        private Storage State => storage.Get(this);
        private readonly ulong session = NativeGenerationAdmission.Open();
        private readonly object publications = new();
        private long nextIdentity;
        private ulong revision;
        private bool published;
        internal bool Ready { get; private set; }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal GenerationAdmission() { }
        ~GenerationAdmission() { NativeGenerationAdmission.Close(session); }
        private Identity FindIdentity(Pawn pawn) => pawn != null && State.Identities.TryGetValue(pawn, out Identity value) ? value : null;
        private Identity Identify(Pawn pawn) => State.Identities.GetValue(pawn,
            _ => new Identity { Value = (ulong)Interlocked.Increment(ref nextIdentity) });
        public bool AllowsGeneration => DeveloperExecution.AllowsGlobalActions || NativeGenerationAdmission.Unrestricted(session)
            || NativeGenerationAdmission.Check(session, 0, 0);
        public bool AllowsArrival(Pawn pawn)
        {
            if (pawn == null || DeveloperExecution.Allows(pawn) || NativeGenerationAdmission.Unrestricted(session)) return true;
            Identity subject = FindIdentity(pawn);
            bool recovering = subject?.DeathCommitted == true || PawnLife.Dead(pawn) || pawn.Discarded || pawn.Destroyed;
            return NativeGenerationAdmission.Check(session, subject?.Value ?? 0, recovering ? 2 : 1);
        }
        public bool AllowsRestore(Pawn pawn) => pawn == null || DeveloperExecution.Allows(pawn) || NativeGenerationAdmission.Unrestricted(session)
            || NativeGenerationAdmission.Check(session, FindIdentity(pawn)?.Value ?? 0, 2);
        internal bool AllowsContinuityRepair(Pawn pawn) => AllowsRestore(pawn)
            || FindIdentity(pawn)?.DeathCommitted != true && pawn.Corpse?.InnerPawn != pawn
                && Find.WorldPawns?.AllPawnsDead.Contains(pawn) != true;
        public bool Contains(Pawn pawn)
        {
            Identity subject = FindIdentity(pawn);
            return subject != null && !subject.DeathCommitted && NativeGenerationAdmission.Check(session, subject.Value, 3);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Publish(string owner, bool blocked)
        {
            RequireCaller(InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()));
            if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("A prohibition owner is required.", nameof(owner));
            lock (publications)
            {
                State.Prohibitions[owner] = blocked;
                PublishCurrent();
            }
        }
        private void PublishCurrent()
        {
            if (!Ready) return;
            bool blocked = State.Prohibitions.ContainsValue(true);
            if (revision != 0 && published == blocked) return;
            NativeGenerationAdmission.Publish(session, revision + 1, blocked);
            revision++;
            published = blocked;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void CompleteLoad()
        {
            RequireCaller(InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()));
            lock (publications) { Ready = true; PublishCurrent(); }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void Registered(Pawn pawn)
        {
            if (pawn?.Spawned != true || PawnLife.Dead(pawn)) return;
            Remember(pawn);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void Remember(Pawn pawn)
        {
            RequireCaller(InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()));
            if (pawn == null || PawnLife.Dead(pawn)) return;
            Identity subject = Identify(pawn);
            lock (subject)
            {
                if (!PawnLife.Dead(pawn) && NativeGenerationAdmission.Remember(session, subject.Value, true))
                    subject.DeathCommitted = false;
            }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void MarkDead(Pawn pawn)
        {
            RequireCaller(InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()));
            if (pawn == null) return;
            Identity subject = Identify(pawn);
            lock (subject)
            {
                subject.DeathCommitted = true;
                NativeGenerationAdmission.Remember(session, subject.Value, false);
            }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void Forget(Pawn pawn)
        {
            RequireCaller(InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()));
            Identity subject = FindIdentity(pawn);
            if (subject != null) NativeGenerationAdmission.Remember(session, subject.Value, false);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public RecoveryPermit Recover(Pawn pawn)
        {
            RequireCaller(InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()));
            if (pawn == null) throw new ArgumentNullException(nameof(pawn));
            return new RecoveryPermit(this, NativeGenerationAdmission.Recover(session, Identify(pawn).Value));
        }
        private void RequireCaller(bool authorized)
        {
            if (!ReferenceEquals(LihuatGame.Current?.Admission, this)
                || !authorized)
                throw new InvalidOperationException("Admission changes require the current game's infrastructure authority.");
        }
    }
}
