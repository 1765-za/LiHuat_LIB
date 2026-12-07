using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Core
{
    public sealed class StarBloodRecord : IExposable
    {
        private sealed class DeveloperMarkerState
        {
            internal string DeveloperDeathPawnId;
            internal bool DeveloperRemovedMarker;
        }

        private static readonly RetainedTable<StarBloodRecord, DeveloperMarkerState> markers = new();

        public HashSet<string> InspectedSources = new HashSet<string>();
        public long Inspections;
        public long StrippedStructures;
        public long InjectionInspections;
        public long InjectedStructures;
        public long CounterExecutionsBlocked;

        public string DeveloperDeathPawnId
        {
            get => markers.Get(this).DeveloperDeathPawnId;
            [MethodImpl(MethodImplOptions.NoInlining)]
            set
            {
                if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                    throw new InvalidOperationException("StarBlood developer marker changes require infrastructure authority.");
                markers.Get(this).DeveloperDeathPawnId = value;
            }
        }

        public bool DeveloperRemovedMarker
        {
            get => markers.Get(this).DeveloperRemovedMarker;
            [MethodImpl(MethodImplOptions.NoInlining)]
            set
            {
                if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                    throw new InvalidOperationException("StarBlood developer marker changes require infrastructure authority.");
                markers.Get(this).DeveloperRemovedMarker = value;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void ExposeData()
        {
            Scribe_Collections.Look(ref InspectedSources, "inspectedSources", LookMode.Value);
            Scribe_Values.Look(ref Inspections, "inspections");
            Scribe_Values.Look(ref StrippedStructures, "strippedStructures");
            Scribe_Values.Look(ref InjectionInspections, "injectionInspections");
            Scribe_Values.Look(ref InjectedStructures, "injectedStructures");
            Scribe_Values.Look(ref CounterExecutionsBlocked, "counterExecutionsBlocked");
            DeveloperMarkerState marker = markers.Get(this);
            string deathPawnId = marker.DeveloperDeathPawnId;
            bool removedMarker = marker.DeveloperRemovedMarker;
            Scribe_Values.Look(ref deathPawnId, "developerDeathPawnId");
            Scribe_Values.Look(ref removedMarker, "developerRemovedMarker");
            if (ScribeReadContext.LoadingValues(this))
            {
                marker.DeveloperDeathPawnId = deathPawnId;
                marker.DeveloperRemovedMarker = removedMarker;
            }
        }
    }
}
