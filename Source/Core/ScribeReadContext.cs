using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Core
{
    public static class ScribeReadContext
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool LoadingValues(IExposable owner)
        {
            if (Scribe.mode != LoadSaveMode.LoadingVars || Scribe.loader?.curXmlParent == null
                || !ReferenceEquals(Scribe.loader.curParent, owner)) return false;
            MethodBase entry = new StackFrame(2, false).GetMethod();
            return entry?.DeclaringType == typeof(ScribeExtractor) && entry.Name == nameof(ScribeExtractor.SaveableFromNode);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool LoadingInlineValues()
        {
            if (Scribe.mode != LoadSaveMode.LoadingVars || Scribe.loader?.curXmlParent == null
                || Scribe.loader.curParent is not IExposable host) return false;
            MethodBase entry = new StackFrame(3, false).GetMethod();
            if (entry?.DeclaringType != typeof(ScribeExtractor) || entry.Name != nameof(ScribeExtractor.SaveableFromNode))
                return false;
            MethodBase caller = new StackFrame(2, false).GetMethod();
            if (caller is not MethodInfo method) return false;
            var expose = host.GetType().GetInterfaceMap(typeof(IExposable));
            foreach (MethodInfo implementation in expose.TargetMethods)
                if (implementation == method || implementation.Module == method.Module
                    && implementation.MetadataToken == method.MetadataToken) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool ResolvingReferences(IExposable owner)
        {
            if (Scribe.mode != LoadSaveMode.ResolvingCrossRefs || owner == null
                || !ReferenceEquals(Scribe.loader?.curParent, owner)) return false;
            MethodBase entry = new StackFrame(2, false).GetMethod();
            return entry?.DeclaringType == typeof(CrossRefHandler) && entry.Name == nameof(CrossRefHandler.ResolveAllCrossReferences);
        }
    }
}
