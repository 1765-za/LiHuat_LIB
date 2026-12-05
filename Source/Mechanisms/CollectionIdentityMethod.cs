using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace LihuatLib.Mechanisms
{
    internal static class CollectionIdentityMethod
    {
        internal static bool Matches(MethodInfo method)
        {
            if (method.IsStatic || method.ReturnType != typeof(bool) && method.ReturnType != typeof(int)) return false;
            MethodInfo definition = method.GetBaseDefinition();
            if (definition.DeclaringType == typeof(object)
                && (definition.Name == nameof(object.Equals) || definition.Name == nameof(object.GetHashCode))) return true;

            Type owner = method.DeclaringType;
            if (owner == null || owner.IsInterface) return false;
            foreach (Type contract in owner.GetInterfaces())
            {
                Type protocol = contract.IsGenericType ? contract.GetGenericTypeDefinition() : contract;
                if (protocol != typeof(IEqualityComparer<>) && protocol != typeof(IEqualityComparer)
                    && protocol != typeof(IComparer<>) && protocol != typeof(IComparer)
                    && protocol != typeof(IEquatable<>) && protocol != typeof(IComparable<>) && protocol != typeof(IComparable)) continue;
                InterfaceMapping map = owner.GetInterfaceMap(contract);
                foreach (MethodInfo target in map.TargetMethods)
                    if (target == method || target.GetBaseDefinition() == definition) return true;
            }
            return false;
        }
    }
}
