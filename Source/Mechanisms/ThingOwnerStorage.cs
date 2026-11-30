using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class ThingOwnerStorage
    {
        private static readonly ConcurrentDictionary<Type, Func<ThingOwner, Thing, bool, bool>> storage = new();

        internal static bool Process(ThingOwner holder, Thing target, bool remove)
            => holder != null && storage.GetOrAdd(holder.GetType(), Resolve)(holder, target, remove);

        private static Func<ThingOwner, Thing, bool, bool> Resolve(Type type)
        {
            for (Type current = type; current != null; current = current.BaseType)
            {
                if (!current.IsGenericType || current.GetGenericTypeDefinition() != typeof(ThingOwner<>)) continue;
                MethodInfo method = typeof(Contents<>).MakeGenericType(current.GetGenericArguments())
                    .GetMethod(nameof(Contents<Thing>.Process), BindingFlags.Static | BindingFlags.NonPublic);
                return method.CreateDelegate<Func<ThingOwner, Thing, bool, bool>>();
            }
            throw new InvalidOperationException("Unsupported pawn holder: " + type.FullName);
        }

        private static class Contents<T> where T : Thing
        {
            private static readonly AccessTools.FieldRef<ThingOwner<T>, List<T>> items =
                AccessTools.FieldRefAccess<ThingOwner<T>, List<T>>("innerList");

            internal static bool Process(ThingOwner holder, Thing target, bool remove)
                => target is T item && RegistrationStorage.List(items((ThingOwner<T>)holder), item, remove);
        }
    }
}
