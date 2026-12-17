using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Verse;

namespace LihuatLib.Core
{
    public sealed partial class RegenerationFlow : IExposable
    {
        internal sealed class Cursor { public RegenerationOrigin[] Frames = new RegenerationOrigin[8]; public int Count; public SnapshotFrame Snapshot; }
        public readonly struct Scope : IDisposable
        {
            private readonly RegenerationFlow owner;
            private readonly Cursor cursor;
            private readonly int slot;
            private readonly object bindingRecord;
            private readonly Func<object, Pawn> bindingResolver;
            internal Scope(RegenerationFlow owner, Cursor cursor, int slot)
            { this.owner = owner; this.cursor = cursor; this.slot = slot; bindingRecord = null; bindingResolver = null; }
            internal Scope(RegenerationFlow owner, object bindingRecord, Func<object, Pawn> bindingResolver)
            { this.owner = owner; cursor = null; slot = -1; this.bindingRecord = bindingRecord; this.bindingResolver = bindingResolver; }
            public void Dispose()
            {
                if (owner == null) return;
                if (cursor != null) owner.Leave(cursor, slot);
                if (bindingRecord != null && bindingResolver != null)
                {
                    Pawn bound = bindingResolver(bindingRecord);
                    if (bound != null) owner.BindRecord(bindingRecord, bound, initial: true);
                }
            }
        }
        private sealed class Storage
        {
            internal readonly RegenerationHistory History = new RegenerationHistory();
            internal List<RegenerationLink> Links = new List<RegenerationLink>();
            internal ConditionalWeakTable<Pawn, RegenerationLink> ByPawn = new ConditionalWeakTable<Pawn, RegenerationLink>();
            internal readonly ConditionalWeakTable<object, RecordOrigin> RecordOrigins = new();
        }
        private static readonly RetainedTable<RegenerationFlow, Storage> storage = new();
        private Storage State => storage.Get(this);
        private readonly LifecycleChannel channel;
        private readonly GenerationAdmission admission;
        private readonly ThreadLocal<Cursor> cursor = new ThreadLocal<Cursor>(() => new Cursor());
        public long DeniedRequests { get; private set; }
        public long DeniedAdmissions { get; private set; }
        public long DeniedGenerations { get; private set; }
        public int RecordedBodies => State.Links.Count;
        public bool HasScope => cursor.IsValueCreated && cursor.Value.Count > 0;
        internal RegenerationFlow(LifecycleChannel channel, GenerationAdmission admission)
        { this.channel = channel; this.admission = admission; }
        public string RootFor(Pawn pawn) => pawn != null && State.ByPawn.TryGetValue(pawn, out RegenerationLink link) ? link.RootPawnId : null;
        public int CountFor(string root) => State.History.Count(root);
        public bool WasActivated(string root, Pawn pawn) => pawn != null
            && State.ByPawn.TryGetValue(pawn, out RegenerationLink link) && link.RootPawnId == root && link.Activated;

        public bool Begin(Pawn source, RegenerationKind kind, out Scope scope)
        {
            LibraryCapabilities.Require(LibraryCapability.Regeneration);
            scope = default;
            if (source == null) return true;
            string root = RootFor(source) ?? source.ThingID;
            var origin = new RegenerationOrigin(source, root, kind);
            return Enter(origin, out scope);
        }
        internal bool BeginIdentity(string identity, RegenerationKind kind, out Scope scope)
        {
            scope = default;
            if (string.IsNullOrEmpty(identity)) return true;
            return Enter(new RegenerationOrigin(null, State.History.RootForBody(identity) ?? identity, kind), out scope);
        }
        private bool Enter(RegenerationOrigin origin, out Scope scope)
        {
            scope = default;
            if (!AllowsContext() || !channel.AllowsRegeneration(origin)
                || origin.Kind == RegenerationKind.Resurrection && !channel.AllowsRestore(origin.Source))
            { DeniedRequests++; return false; }
            if (origin.Source != null && !State.ByPawn.TryGetValue(origin.Source, out _))
                Activate(State, origin.Source, Link(origin.Source, origin.RootPawnId));
            Cursor stack = cursor.Value;
            if (stack.Count == stack.Frames.Length) Array.Resize(ref stack.Frames, stack.Frames.Length * 2);
            int slot = stack.Count++;
            stack.Frames[slot] = origin;
            scope = new Scope(this, stack, slot);
            return true;
        }
        internal bool BeginPreparation(out Scope scope)
        {
            scope = default;
            if (!HasScope || Current.Kind == RegenerationKind.Preparation) return true;
            return Enter(new RegenerationOrigin(Current.Source, Current.RootPawnId, RegenerationKind.Preparation), out scope);
        }
        private RegenerationOrigin Current => cursor.Value.Frames[cursor.Value.Count - 1];
        private void Leave(Cursor stack, int slot)
        {
            if (slot != stack.Count - 1) throw new InvalidOperationException("Regeneration scopes must close in reverse order.");
            stack.Frames[slot] = default; stack.Count--;
        }
        private RegenerationLink Link(Pawn pawn, string root, Pawn source = null)
        {
            Storage state = State;
            if (!state.ByPawn.TryGetValue(pawn, out RegenerationLink link))
            {
                link = new RegenerationLink { Source = source, RootPawnId = root };
                state.ByPawn.Add(pawn, link);
            }
            return link;
        }
        private static void Persist(Storage state, Pawn pawn, RegenerationLink link)
        {
            if (link == null || pawn == null) return;
            link.Body = pawn;
            if (link.Persisted) return;
            link.Persisted = true;
            state.Links.Add(link);
        }
        private static void Activate(Storage state, Pawn pawn, RegenerationLink link)
        {
            link.Activated = true;
            link.Source = null;
            Persist(state, pawn, link);
        }
        internal void Created(Pawn pawn)
        {
            if (pawn == null || !HasOrigin || HasScope && Current.Kind == RegenerationKind.Preparation) return;
            RegenerationOrigin origin = CausalOrigin;
            if (!ReferenceEquals(pawn, origin.Source)) Link(pawn, origin.RootPawnId, origin.Source);
        }
        internal void Registered(Pawn pawn)
        {
            if (pawn?.Spawned != true) return;
            Storage state = State;
            RegenerationLink link;
            if (HasOrigin)
            {
                if (HasScope && Current.Kind == RegenerationKind.Preparation) return;
                RegenerationOrigin origin = CausalOrigin;
                if (ReferenceEquals(pawn, origin.Source))
                { if (!state.ByPawn.TryGetValue(pawn, out link) || link.Activated) return; }
                else link = Link(pawn, origin.RootPawnId, origin.Source);
            }
            else if (!state.ByPawn.TryGetValue(pawn, out link)) return;
            if (link.Activated)
            {
                if (!link.Persisted) Persist(state, pawn, link);
                return;
            }
            state.History.Record(link.RootPawnId, pawn);
            Activate(state, pawn, link);
        }
        internal void BeforeGeneration()
        {
            if (!TryAdmitGeneration()) throw new RegenerationDeniedException();
        }
        internal bool TryAdmitGeneration()
        {
            if (channel.AllowsGeneration() && !SnapshotDenied && AllowsContext()) return true;
            DeniedGenerations++;
            return false;
        }
        internal bool AllowsRestoration(Pawn pawn)
        {
            if (pawn == null) return true;
            if (!channel.AllowsRestore(pawn)) return false;
            var origin = new RegenerationOrigin(pawn, RootFor(pawn) ?? pawn.ThingID, RegenerationKind.Resurrection);
            return !SnapshotDenied && AllowsContext(pawn) && channel.AllowsRegeneration(origin.ForBody(pawn));
        }
        internal bool Admit(Pawn pawn)
        {
            if (pawn == null) return true;
            if (SnapshotDenied) { DeniedAdmissions++; return false; }
            if (!AllowsContext(pawn)) { DeniedAdmissions++; return false; }
            if (!State.ByPawn.TryGetValue(pawn, out RegenerationLink link)) return true;
            if (link.Activated && admission.Contains(pawn) && !PawnLife.Dead(pawn)) return true;
            RegenerationKind kind = link.Activated ? RegenerationKind.Resurrection : RegenerationKind.Replacement;
            Pawn source = link.Activated ? pawn : link.Source;
            if (channel.AllowsRegeneration(new RegenerationOrigin(source, link.RootPawnId, kind).ForBody(pawn))) return true;
            DeniedAdmissions++; return false;
        }
        public void ExposeData()
        {
            Storage state = State;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var saved = new List<RegenerationLink>(state.Links.Count);
                int write = 0;
                for (int i = 0; i < state.Links.Count; i++)
                {
                    RegenerationLink link = state.Links[i];
                    if (link?.Body == null || link.Body.Discarded)
                    {
                        if (link != null) { link.Body = null; link.Persisted = false; }
                        continue;
                    }
                    state.Links[write++] = link;
                    saved.Add(link);
                }
                if (write < state.Links.Count) state.Links.RemoveRange(write, state.Links.Count - write);
                // Preserve lineage for any live unactivated reserve still held by external mods (including temporarily denied substitutes).
                foreach (KeyValuePair<Pawn, RegenerationLink> pair in state.ByPawn)
                {
                    Pawn body = pair.Key;
                    RegenerationLink link = pair.Value;
                    if (body == null || body.def == null || body.Discarded || link == null || link.Persisted) continue;
                    saved.Add(new RegenerationLink
                    {
                        Body = body,
                        Source = link.Source,
                        RootPawnId = link.RootPawnId,
                        Activated = link.Activated
                    });
                }
                Scribe_Collections.Look(ref saved, "regenerationLinks", LookMode.Deep);
            }
            else Scribe_Collections.Look(ref state.Links, "regenerationLinks", LookMode.Deep);
            state.History.ExposeData();
            if (state.Links == null) state.Links = new List<RegenerationLink>();
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                state.ByPawn = new ConditionalWeakTable<Pawn, RegenerationLink>();
                List<RegenerationLink> loaded = state.Links;
                state.Links = new List<RegenerationLink>();
                foreach (RegenerationLink link in loaded)
                {
                    if (link?.Body == null || string.IsNullOrEmpty(link.RootPawnId)) continue;
                    Pawn body = link.Body;
                    if (state.ByPawn.TryGetValue(body, out RegenerationLink existing) && existing.Persisted)
                    {
                        existing.Persisted = false;
                        existing.Body = null;
                        state.Links.Remove(existing);
                    }
                    state.ByPawn.Remove(body);
                    state.ByPawn.Add(body, link);
                    if (link.Activated)
                    {
                        link.Persisted = true;
                        state.Links.Add(link);
                    }
                    else
                    {
                        link.Body = null;
                        link.Persisted = false;
                    }
                }
            }
        }
    }
}
