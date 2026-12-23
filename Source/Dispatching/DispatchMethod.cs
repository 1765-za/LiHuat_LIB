using System;
using System.Reflection;
using HarmonyLib;

namespace LihuatLib.Dispatching
{
    public sealed class DispatchMethod
    {
        internal readonly MethodInfo Method;
        public int priority = 400;
        public int order;
        public DispatchMethod(MethodInfo method) { Method = method ?? throw new ArgumentNullException(nameof(method)); }
        public DispatchMethod(Type owner, string name) : this(AccessTools.DeclaredMethod(owner, name)) { }
    }

    internal enum DispatchPhase { Prefix, Postfix, Transpiler, Finalizer }

    internal sealed class DispatchHandler
    {
        private ParameterInfo[] parameters;
        internal MethodInfo Method { get; init; }
        internal DispatchPhase Phase { get; init; }
        internal int Priority { get; init; }
        internal int Order { get; init; }
        internal Type StateOwner => Method.DeclaringType;
        internal ReadOnlySpan<ParameterInfo> Parameters => parameters ??= Method.GetParameters();

        internal bool SameIdentity(DispatchHandler other) => Phase == other.Phase
            && Method.MetadataToken == other.Method.MetadataToken && Method.Module.ModuleVersionId == other.Method.Module.ModuleVersionId;

        internal bool UsesArray
        {
            get
            {
                foreach (var parameter in Parameters) if (parameter.Name == "__args") return true;
                return false;
            }
        }

        internal bool AffectsOriginal
        {
            get
            {
                if (Method.ReturnType != typeof(void)) return true;
                foreach (var parameter in Parameters) if (parameter.ParameterType.IsByRef) return true;
                return false;
            }
        }
    }
}
