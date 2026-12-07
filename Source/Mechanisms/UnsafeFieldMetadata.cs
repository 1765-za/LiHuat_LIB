using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LihuatLib.Mechanisms
{
    internal static class UnsafeFieldMetadata
    {
        internal static FieldInfo Resolve(MethodInfo method)
        {
            if (method == null || !method.IsStatic || !method.ReturnType.IsByRef) return null;
            var access = method.GetCustomAttribute<UnsafeAccessorAttribute>();
            if (access == null || access.Kind != UnsafeAccessorKind.Field && access.Kind != UnsafeAccessorKind.StaticField) return null;
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != 1) return null;
            Type owner = ResolveParameterType(parameters[0]);
            if (owner == null) return null;
            FieldInfo field = owner.GetField(access.Name ?? method.Name, BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.DeclaredOnly | (access.Kind == UnsafeAccessorKind.Field ? BindingFlags.Instance : BindingFlags.Static));
            if (field == null) return null;
            Type returnType = ResolveParameterType(method.ReturnParameter);
            return field.FieldType == returnType ? field : null;
        }

        internal static Type TargetType(MethodInfo method)
        {
            if (method == null || !method.IsStatic) return null;
            var access = method.GetCustomAttribute<UnsafeAccessorAttribute>();
            if (access == null) return null;
            if (access.Kind == UnsafeAccessorKind.Constructor) return ResolveParameterType(method.ReturnParameter);
            ParameterInfo[] parameters = method.GetParameters();
            return parameters.Length == 0 ? null : ResolveParameterType(parameters[0]);
        }

        internal static bool SensitiveCall(MethodInfo method)
        {
            if (method == null || !method.IsStatic) return false;
            var access = method.GetCustomAttribute<UnsafeAccessorAttribute>();
            if (access == null) return false;
            if (access.Kind == UnsafeAccessorKind.Field || access.Kind == UnsafeAccessorKind.StaticField)
            {
                FieldInfo field = Resolve(method);
                if (field != null) return GeneratedMethodCatalogue.Sensitive(field);
                Type owner = TargetType(method);
                return owner != null && GeneratedIntegrity.Owns(owner);
            }
            Type target = TargetType(method);
            if (target == null) return false;
            if (GeneratedIntegrity.Owns(target)) return true;
            const BindingFlags baseFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            if (access.Kind == UnsafeAccessorKind.Constructor)
            {
                foreach (ConstructorInfo ctor in target.GetConstructors(baseFlags | BindingFlags.Instance))
                    if (RuntimeAuthorityCalls.Changes(ctor)) return true;
                return false;
            }
            string name = access.Name ?? method.Name;
            BindingFlags flags = baseFlags | (access.Kind == UnsafeAccessorKind.StaticMethod ? BindingFlags.Static : BindingFlags.Instance);
            foreach (MethodInfo candidate in target.GetMethods(flags))
                if (candidate.Name == name && (RuntimeAuthorityCalls.Changes(candidate) || ReverseLifecycle.Destructive(candidate)))
                    return true;
            return false;
        }

        private static Type ResolveParameterType(ParameterInfo parameter)
        {
            if (parameter == null) return null;
            Type type = parameter.ParameterType;
            if (type.IsByRef) type = type.GetElementType();
            var accessorType = parameter.GetCustomAttribute<UnsafeAccessorTypeAttribute>();
            if (accessorType == null || string.IsNullOrEmpty(accessorType.TypeName)) return type;
            return ResolveNamedType(accessorType.TypeName) ?? type;
        }

        private static Type ResolveNamedType(string name)
        {
            Type direct = Type.GetType(name, false);
            if (direct != null) return direct;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type found = assembly.GetType(name, false);
                if (found != null) return found;
            }
            int comma = name.IndexOf(',');
            if (comma > 0)
            {
                string typeName = name.Substring(0, comma).Trim();
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type found = assembly.GetType(typeName, false);
                    if (found != null) return found;
                }
            }
            return null;
        }
    }
}
