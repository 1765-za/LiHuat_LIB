using System;
using System.Collections.Generic;
using System.Reflection;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class ErasureCollectionEntries
    {
        private static readonly Dictionary<Type, Func<object, object, bool>> removers = new Dictionary<Type, Func<object, object, bool>>();
        private static readonly Dictionary<Type, Func<object, Pawn, int>> pawnKeys = new Dictionary<Type, Func<object, Pawn, int>>();

        internal static bool IsPawnIndex(Type type) => type == typeof(List<Pawn>) || type == typeof(HashSet<Pawn>)
            || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) && type.GetGenericArguments()[0] == typeof(Pawn);

        internal static int RemovePawn(object collection, Type type, Pawn pawn)
        {
            if (collection is List<Pawn> list) return ReferenceListStorage<Pawn>.Remove(list, pawn);
            if (collection is HashSet<Pawn> set) return ReferenceSetStorage<Pawn>.Remove(set, pawn) ? 1 : 0;
            if (!pawnKeys.TryGetValue(type, out Func<object, Pawn, int> remove))
            {
                MethodInfo method = typeof(ErasureCollectionEntries).GetMethod(nameof(RemovePawnKey), BindingFlags.NonPublic | BindingFlags.Static)
                    .MakeGenericMethod(type.GetGenericArguments()[1]);
                pawnKeys.Add(type, remove = method.CreateDelegate<Func<object, Pawn, int>>());
            }
            return remove(collection, pawn);
        }

        private static int RemovePawnKey<TValue>(object collection, Pawn pawn)
        {
            var dictionary = (Dictionary<Pawn, TValue>)collection;
            foreach (var entry in dictionary)
                if (ReferenceEquals(entry.Key, pawn))
                    return dictionary.Remove(pawn) ? 1 : 0;
            return 0;
        }

        internal static bool Remove(object collection, object value)
        {
            Type type = collection.GetType();
            if (!removers.TryGetValue(type, out Func<object, object, bool> remove))
            {
                if (!type.IsGenericType || type.GetGenericArguments()[0].IsValueType) return false;
                Type definition = type.GetGenericTypeDefinition();
                string name = definition == typeof(List<>) ? nameof(RemoveList) : definition == typeof(HashSet<>) ? nameof(RemoveSet) : null;
                if (name == null) return false;
                MethodInfo method = typeof(ErasureCollectionEntries).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(type.GetGenericArguments());
                removers[type] = remove = (Func<object, object, bool>)Delegate.CreateDelegate(typeof(Func<object, object, bool>), method);
            }
            return remove(collection, value);
        }

        private static bool RemoveList<T>(object collection, object value) where T : class
            => ReferenceListStorage<T>.Remove((List<T>)collection, (T)value) != 0;
        private static bool RemoveSet<T>(object collection, object value) where T : class
            => ReferenceSetStorage<T>.Remove((HashSet<T>)collection, (T)value);
    }
}
