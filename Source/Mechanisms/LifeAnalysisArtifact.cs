using System.Collections.Generic;
using System.Reflection;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeAnalysisArtifact
    {
        internal readonly LifeAnalysisResult Result;
        internal readonly Dictionary<MethodInfo, LifeMethodSnapshot> Inputs;
        internal readonly bool Persistable;
        internal readonly IReadOnlyDictionary<Assembly, bool> TrustObservations;
        internal Dictionary<MethodInfo, string> Unavailable;

        internal LifeAnalysisArtifact(LifeAnalysisResult result, Dictionary<MethodInfo, LifeMethodSnapshot> inputs, bool persistable = true)
            : this(result, inputs, persistable, null) { }

        internal LifeAnalysisArtifact(LifeAnalysisResult result, Dictionary<MethodInfo, LifeMethodSnapshot> inputs,
            bool persistable, IReadOnlyDictionary<Assembly, bool> trustObservations)
        { Result = result; Inputs = inputs; Persistable = persistable; TrustObservations = trustObservations; }
    }
}
