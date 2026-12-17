using System;
using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Core
{
    public sealed partial class RegenerationFlow
    {
        private sealed class RecordOrigin
        {
            internal readonly string Root;
            internal RecordOrigin(string root) { Root = root; }
        }

        internal void BindRecord(object record, Pawn pawn, bool initial = false)
        {
            if (record == null || pawn == null) return;
            string root = RootFor(pawn) ?? pawn.ThingID;
            if (string.IsNullOrEmpty(root)) return;
            RecordOrigin origin = State.RecordOrigins.GetValue(record, _ => new RecordOrigin(root));
            RegenerationLink link = Link(pawn, origin.Root);
            if (initial) Activate(State, pawn, link);
        }

        internal void ExposeRecord(object record, Pawn source, string identity)
        {
            if (Scribe.mode != LoadSaveMode.Saving && Scribe.mode != LoadSaveMode.LoadingVars) return;
            ConditionalWeakTable<object, RecordOrigin> origins = State.RecordOrigins;
            string root = origins.TryGetValue(record, out RecordOrigin origin) ? origin.Root
                : RecordRoot(source, identity);
            Scribe_Values.Look(ref root, "lihuatRegenerationRoot");
            if (Scribe.mode != LoadSaveMode.LoadingVars || string.IsNullOrEmpty(root)) return;
            origins.Remove(record);
            origins.Add(record, new RecordOrigin(root));
        }

        private string RecordRoot(Pawn source, string identity) => source != null ? RootFor(source) ?? source.ThingID
            : string.IsNullOrEmpty(identity) ? null : State.History.RootForBody(identity) ?? identity;

        internal bool BeginRecord(object record, Pawn source, string identity, RegenerationKind kind, out Scope scope, Func<object, Pawn> slotResolver = null)
        {
            scope = default;
            if (record == null) return true;
            ConditionalWeakTable<object, RecordOrigin> origins = State.RecordOrigins;
            if (!origins.TryGetValue(record, out RecordOrigin origin))
            {
                string root = RecordRoot(source, identity);
                if (root == null)
                {
                    if (slotResolver != null) scope = new Scope(this, record, slotResolver);
                    return true;
                }
                origin = origins.GetValue(record, _ => new RecordOrigin(root));
            }
            // A recovery record retains its lineage when its current body is replaced or cleared.
            return Enter(new RegenerationOrigin(source, origin.Root, kind), out scope);
        }
    }
}
