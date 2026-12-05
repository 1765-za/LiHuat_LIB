using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class OriginalGameMetadata
    {
        private sealed class Identity
        {
            internal readonly bool Replica;
            internal Identity(Module module) => Replica = !module.Assembly.IsDynamic
                && module.ModuleVersionId == original.ModuleVersionId
                && string.Equals(module.Assembly.FullName, original.Assembly.FullName, StringComparison.Ordinal);
        }

        private static readonly Module original = typeof(Pawn).Module;
        private static readonly ConditionalWeakTable<Module, Identity> modules = new();
        private static readonly ConditionalWeakTable<MethodBase, MethodBase> methods = new();
        private static readonly ConditionalWeakTable<FieldInfo, FieldInfo> fields = new();

        internal static bool IsReplica(Module module) => module != null && !ReferenceEquals(module, original)
            && modules.GetValue(module, value => new Identity(value)).Replica;

        internal static MethodBase Definition(MethodBase method) => method == null || method is DynamicMethod
            || method.DeclaringType == null || method.DeclaringType.IsArray || !IsReplica(method.Module) ? method
            : methods.GetValue(method, value => original.ResolveMethod(value.MetadataToken));

        internal static FieldInfo Definition(FieldInfo field) => field == null || !IsReplica(field.Module) ? field
            : fields.GetValue(field, value => original.ResolveField(value.MetadataToken));
    }
}
