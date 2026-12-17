using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Core
{
    public enum RegenerationKind { Resurrection, Replacement, Preparation }

    public readonly struct RegenerationOrigin
    {
        public readonly Pawn Source;
        public readonly string RootPawnId;
        public readonly RegenerationKind Kind;
        public readonly Pawn Candidate;
        public RegenerationOrigin(Pawn source, string rootPawnId, RegenerationKind kind)
            : this(source, rootPawnId, kind, null) { }
        private RegenerationOrigin(Pawn source, string rootPawnId, RegenerationKind kind, Pawn candidate)
        { Source = source; RootPawnId = rootPawnId; Kind = kind; Candidate = candidate; }
        internal RegenerationOrigin ForBody(Pawn pawn) => new RegenerationOrigin(Source, RootPawnId, Kind, pawn);
    }

    internal sealed class RegenerationLink : IExposable
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "loadedObjectDirectory")]
        private static extern ref LoadedObjectDirectory Objects(CrossRefHandler crossRefs);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "allObjectsByLoadID")]
        private static extern ref Dictionary<string, ILoadReferenceable> ByLoadId(LoadedObjectDirectory directory);

        public Pawn Body;
        public Pawn Source;
        public string RootPawnId;
        public bool Activated;
        internal bool Persisted;
        private string bodyId, sourceId;

        public void ExposeData()
        {
            LookPawn(ref Body, ref bodyId, "body");
            LookPawn(ref Source, ref sourceId, "source");
            Scribe_Values.Look(ref RootPawnId, "rootPawnId");
            Scribe_Values.Look(ref Activated, "activated");
        }

        private static void LookPawn(ref Pawn pawn, ref string loadId, string label)
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                string saved = pawn?.GetUniqueLoadID();
                Scribe_Values.Look(ref saved, label);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
                Scribe_Values.Look(ref loadId, label);
            else if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs && loadId != null)
            {
                // A mod can deep-save a reserve without giving it a ThingOwner.
                pawn = ByLoadId(Objects(Scribe.loader.crossRefs)).GetValueOrDefault(loadId) as Pawn;
                loadId = null;
            }
        }
    }
}
