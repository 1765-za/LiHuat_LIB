using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class LifeDiscoveryMetadata
    {
        private static readonly LifeMetadataDiagnostics diagnostics = new(Log.Warning);
        internal static int Unavailable => diagnostics.Unavailable;
        internal static IDisposable Batch() => diagnostics.BeginBatch();

        internal static Type[] Types(Assembly assembly, Action unavailable = null)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException error)
            {
                unavailable?.Invoke();
                foreach (Exception loader in error.LoaderExceptions)
                    if (loader != null) Report(assembly.FullName, loader.Message, loader);
                return error.Types;
            }
            catch (Exception error) when (ResolutionFailure(error))
            {
                unavailable?.Invoke();
                Report(assembly.FullName, "types", error);
                return Type.EmptyTypes;
            }
        }

        private static MethodInfo[] ReadMethods(Type type, BindingFlags flags, Action unavailable)
        {
            try { return type.GetMethods(flags); }
            catch (Exception error) when (ResolutionFailure(error))
            {
                unavailable?.Invoke();
                Report(type, error);
                return Array.Empty<MethodInfo>();
            }
        }

        private static bool Resolve(MethodInfo method, Action unavailable)
        {
            try
            {
                // Enumeration alone does not resolve a method's signature on CoreCLR.
                _ = method.ReturnType;
                foreach (ParameterInfo parameter in method.GetParameters()) _ = parameter.ParameterType;
                return true;
            }
            catch (Exception error) when (ResolutionFailure(error))
            {
                unavailable?.Invoke();
                Report(method, error);
                return false;
            }
        }

        internal static IEnumerable<MethodInfo> Methods(Type type, BindingFlags flags, Action unavailable = null)
        {
            foreach (MethodInfo method in ReadMethods(type, flags, unavailable))
                if (Resolve(method, unavailable)) yield return method;
        }

        internal static MethodInfo[] ResolvedMethods(Type type, BindingFlags flags, Action unavailable)
        {
            MethodInfo[] methods = ReadMethods(type, flags, unavailable);
            int count = 0;
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo method = methods[i];
                if (!Resolve(method, unavailable)) continue;
                if (count != i) methods[count] = method;
                count++;
            }
            if (count != methods.Length) Array.Resize(ref methods, count);
            return methods;
        }

        internal static IEnumerable<FieldInfo> Fields(Type type, BindingFlags flags)
        {
            FieldInfo[] fields;
            try { fields = type.GetFields(flags); }
            catch (Exception error) when (ResolutionFailure(error))
            {
                Report(type, error);
                yield break;
            }
            foreach (FieldInfo field in fields)
            {
                bool resolved;
                try { _ = field.FieldType; resolved = true; }
                catch (Exception error) when (ResolutionFailure(error))
                {
                    Report(field, error);
                    resolved = false;
                }
                if (resolved) yield return field;
            }
        }

        internal static bool ResolutionFailure(Exception error) => error is TypeLoadException
            || error is ReflectionTypeLoadException || error is FileNotFoundException
            || error is FileLoadException || error is BadImageFormatException || error is MissingMemberException;

        internal static void Report(MemberInfo member, Exception error)
            => Report(member, error.GetType().Name + ": " + error.Message);

        internal static void Report(MemberInfo member, string reason)
        {
            string identity = member.Module.ModuleVersionId + ":0x" + member.MetadataToken.ToString("X8");
            Report(member.Module.Assembly.GetName().Name,
                (member.DeclaringType?.FullName ?? member.Name) + "." + member.Name + " [" + identity + "]", reason);
        }

        private static void Report(string assembly, string member, Exception error)
            => Report(assembly, member, error.GetType().Name + ": " + error.Message);

        private static void Report(string assembly, string member, string reason) => diagnostics.Report(assembly, member, reason);
    }
}
