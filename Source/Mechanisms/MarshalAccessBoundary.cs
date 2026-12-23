using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using LihuatLib.Core;
using LihuatLib.StarBlood;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Guards CollectionsMarshal and MemoryMarshal primitives plus direct List&lt;T&gt;._items / _size
    /// backing-field access for protected pawn/hediff/component/game/map collections, with zero overhead
    /// on unrelated primitive or utility collections.
    /// </summary>
    public static class MarshalAccessBoundary
    {
        private static long blocked;
        public static long Blocked => Interlocked.Read(ref blocked);

        private static class ListItemsCache<T>
        {
            internal static readonly HarmonyLib.AccessTools.FieldRef<List<T>, T[]> Items =
                HarmonyLib.AccessTools.FieldRefAccess<List<T>, T[]>("_items");
        }

        internal static T[] ListItems<T>(List<T> list) => ListItemsCache<T>.Items(list);

        internal static void Install()
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            NativeIlGuards.RetainEntries(new[]
            {
                typeof(MarshalAccessBoundary).GetMethod(nameof(GetArrayDataReferenceUntyped), flags)
            });
            foreach (string name in new[]
            {
                nameof(AsSpan), nameof(SetCount), nameof(GetArrayDataReference),
                nameof(CreateSpan), nameof(GetReference), nameof(CastSpan), nameof(AsBytes)
            })
            {
                GenericBodyPublication.Protect(typeof(MarshalAccessBoundary).GetMethod(name, flags));
            }
        }

        internal static bool MayBeProtectedListElement(Type type)
        {
            if (type == null || type.IsValueType) return false;
            if (type == typeof(Hediff) || type == typeof(ThingComp) || type == typeof(GameComponent)
                || type == typeof(Thing) || type == typeof(Pawn) || type == typeof(object))
                return true;
            if (InfrastructureAssemblies.Contains(type.Assembly)) return true;
            return type.IsAssignableFrom(typeof(Hediff))
                || type.IsAssignableFrom(typeof(ThingComp))
                || type.IsAssignableFrom(typeof(GameComponent))
                || type.IsAssignableFrom(typeof(Pawn));
        }

        internal static bool IsProtectedListField(FieldInfo field)
        {
            if (field == null) return false;
            string name = field.Name;
            if (name != "_items" && name != "_size") return false;
            Type declaring = field.DeclaringType;
            if (declaring == null || !declaring.IsGenericType || declaring.GetGenericTypeDefinition() != typeof(List<>))
                return false;
            return MayBeProtectedListElement(declaring.GetGenericArguments()[0]);
        }

        internal static MethodInfo Replacement(MethodInfo method)
        {
            if (method == null) return null;
            Type declaring = method.DeclaringType;
            if (declaring == typeof(CollectionsMarshal))
            {
                if (!method.IsGenericMethod) return null;
                Type[] types = method.GetGenericArguments();
                ParameterInfo[] parameters = method.GetParameters();
                if (types.Length != 1 || !MayBeProtectedListElement(types[0])) return null;
                if (method.Name == nameof(CollectionsMarshal.AsSpan) && parameters.Length == 1)
                    return typeof(MarshalAccessBoundary).GetMethod(nameof(AsSpan), BindingFlags.Public | BindingFlags.Static)
                        .MakeGenericMethod(types);
                if (method.Name == nameof(CollectionsMarshal.SetCount) && parameters.Length == 2)
                    return typeof(MarshalAccessBoundary).GetMethod(nameof(SetCount), BindingFlags.Public | BindingFlags.Static)
                        .MakeGenericMethod(types);
                return null;
            }
            if (declaring == typeof(MemoryMarshal))
            {
                ParameterInfo[] parameters = method.GetParameters();
                if (method.Name == nameof(MemoryMarshal.GetArrayDataReference))
                {
                    if (!method.IsGenericMethod && parameters.Length == 1 && parameters[0].ParameterType == typeof(Array))
                        return typeof(MarshalAccessBoundary).GetMethod(nameof(GetArrayDataReferenceUntyped), BindingFlags.Public | BindingFlags.Static);
                    if (method.IsGenericMethod && parameters.Length == 1)
                    {
                        Type[] types = method.GetGenericArguments();
                        if (types.Length == 1 && MayBeProtectedListElement(types[0]))
                            return typeof(MarshalAccessBoundary).GetMethod(nameof(GetArrayDataReference), BindingFlags.Public | BindingFlags.Static)
                                .MakeGenericMethod(types);
                    }
                    return null;
                }
                if (!method.IsGenericMethod) return null;
                Type[] args = method.GetGenericArguments();
                if (method.Name == nameof(MemoryMarshal.CreateSpan) && args.Length == 1 && parameters.Length == 2
                    && ObjectAddressCalls.MayContainReferences(args[0]))
                {
                    return typeof(MarshalAccessBoundary).GetMethod(nameof(CreateSpan), BindingFlags.Public | BindingFlags.Static)
                        .MakeGenericMethod(args);
                }
                if (method.Name == nameof(MemoryMarshal.GetReference) && args.Length == 1 && parameters.Length == 1
                    && parameters[0].ParameterType.IsGenericType
                    && parameters[0].ParameterType.GetGenericTypeDefinition() == typeof(Span<>)
                    && MayBeProtectedListElement(args[0]))
                {
                    return typeof(MarshalAccessBoundary).GetMethod(nameof(GetReference), BindingFlags.Public | BindingFlags.Static)
                        .MakeGenericMethod(args);
                }
                if (method.Name == nameof(MemoryMarshal.Cast) && args.Length == 2 && parameters.Length == 1
                    && parameters[0].ParameterType.IsGenericType
                    && parameters[0].ParameterType.GetGenericTypeDefinition() == typeof(Span<>)
                    && (ObjectAddressCalls.MayContainReferences(args[0]) || ObjectAddressCalls.MayContainReferences(args[1])))
                {
                    return typeof(MarshalAccessBoundary).GetMethod(nameof(CastSpan), BindingFlags.Public | BindingFlags.Static)
                        .MakeGenericMethod(args);
                }
                if (method.Name == nameof(MemoryMarshal.AsBytes) && args.Length == 1 && parameters.Length == 1
                    && parameters[0].ParameterType.IsGenericType
                    && parameters[0].ParameterType.GetGenericTypeDefinition() == typeof(Span<>)
                    && ObjectAddressCalls.MayContainReferences(args[0]))
                {
                    return typeof(MarshalAccessBoundary).GetMethod(nameof(AsBytes), BindingFlags.Public | BindingFlags.Static)
                        .MakeGenericMethod(args);
                }
            }
            return null;
        }

        internal static bool IsProtectedList(object candidate)
        {
            if (candidate == null) return false;
            if (candidate is List<Hediff> hediffs)
                return PinnedHediffs.OwnerOf(hediffs) != null || StarBloodOwnsHediffList(hediffs);
            if (candidate is List<ThingComp> comps)
                return PawnContinuity.ProtectsComponentList(comps);
            if (candidate is List<GameComponent> gameComps)
                return Current.Game != null && ReferenceEquals(Current.Game.components, gameComps);
            if (candidate is List<Thing> || candidate is List<Pawn>)
                return MapRegistryMutation.IsEngineCollection(candidate);
            Type type = candidate.GetType();
            return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)
                && InfrastructureAssemblies.Contains(type.GetGenericArguments()[0].Assembly);
        }

        internal static bool IsProtectedBackingArray(Array array)
        {
            if (array == null) return false;
            Type element = array.GetType().GetElementType();
            if (element != null && InfrastructureAssemblies.Contains(element.Assembly)) return true;
            if (array is Hediff[] hediffArr)
                return PinnedHediffs.OwnsBackingArray(hediffArr) || StarBloodOwnsHediffArray(hediffArr);
            if (array is ThingComp[] compArr)
                return StarBloodOwnsCompArray(compArr);
            if (array is GameComponent[] gameCompArr)
            {
                List<GameComponent> comps = Current.Game?.components;
                return comps != null && ReferenceEquals(ListItems(comps), gameCompArr);
            }
            if (array is Thing[] thingArr)
                return OwnsMapThingBackingArray(thingArr);
            if (array is Pawn[] pawnArr)
                return OwnsMapPawnBackingArray(pawnArr);
            return false;
        }

        private static bool StarBloodOwnsHediffList(List<Hediff> list)
        {
            LihuatGame game = LihuatGame.Current;
            if (game == null || !game.Subjects.HasSubjects) return false;
            var engines = game.Subjects.ActiveEngines;
            for (int i = 0; i < engines.Count; i++)
            {
                Pawn pawn = engines[i].Subject.Pawn;
                if (pawn?.health?.hediffSet != null && ReferenceEquals(pawn.health.hediffSet.hediffs, list)
                    && PawnContinuity.Protects(pawn))
                    return true;
            }
            return false;
        }

        private static bool StarBloodOwnsHediffArray(Hediff[] array)
        {
            LihuatGame game = LihuatGame.Current;
            if (game == null || !game.Subjects.HasSubjects) return false;
            var engines = game.Subjects.ActiveEngines;
            for (int i = 0; i < engines.Count; i++)
            {
                Pawn pawn = engines[i].Subject.Pawn;
                List<Hediff> list = pawn?.health?.hediffSet?.hediffs;
                if (list != null && ReferenceEquals(ListItems(list), array) && PawnContinuity.Protects(pawn))
                    return true;
            }
            return false;
        }

        private static bool StarBloodOwnsCompArray(ThingComp[] array)
        {
            LihuatGame game = LihuatGame.Current;
            if (game == null || !game.Subjects.HasSubjects) return false;
            var engines = game.Subjects.ActiveEngines;
            for (int i = 0; i < engines.Count; i++)
            {
                Pawn pawn = engines[i].Subject.Pawn;
                List<ThingComp> list = pawn?.AllComps;
                if (list != null && ReferenceEquals(ListItems(list), array) && PawnContinuity.Protects(pawn))
                    return true;
            }
            return false;
        }

        private static bool OwnsMapThingBackingArray(Thing[] array)
        {
            List<Map> maps = Find.Maps;
            if (maps == null) return false;
            for (int i = 0; i < maps.Count; i++)
            {
                Map map = maps[i];
                if (map == null || map.Disposed) continue;
                List<Thing> allThings = map.listerThings?.AllThings;
                if (allThings != null && ReferenceEquals(ListItems(allThings), array)) return true;
                if (map.spawnedThings is ThingOwner<Thing> spawnedOwner
                    && spawnedOwner.InnerListForReading is List<Thing> spawned
                    && ReferenceEquals(ListItems(spawned), array))
                    return true;
            }
            return false;
        }

        private static bool OwnsMapPawnBackingArray(Pawn[] array)
        {
            List<Map> maps = Find.Maps;
            if (maps == null) return false;
            for (int i = 0; i < maps.Count; i++)
            {
                Map map = maps[i];
                if (map == null || map.Disposed || map.mapPawns == null) continue;
                if (map.mapPawns.AllPawnsSpawned is List<Pawn> spawned && ReferenceEquals(ListItems(spawned), array)) return true;
                if (map.mapPawns.AllPawns is List<Pawn> allPawns && ReferenceEquals(ListItems(allPawns), array)) return true;
            }
            return false;
        }

        internal static bool PointsIntoArray<T>(T[] array, ref T reference)
        {
            if (array == null || array.Length == 0) return false;
            IntPtr byteOffset = Unsafe.ByteOffset(ref MemoryMarshal.GetArrayDataReference(array), ref reference);
            nuint maxBytes = (nuint)array.Length * (nuint)Unsafe.SizeOf<T>();
            return (nuint)byteOffset < maxBytes;
        }

        private static bool AliasesProtectedBackingArray<T>(ref T reference)
        {
            if (typeof(T) == typeof(Hediff))
            {
                ref Hediff hRef = ref Unsafe.As<T, Hediff>(ref reference);
                if (PinnedHediffs.AliasesBackingArray(ref hRef)) return true;
                LihuatGame game = LihuatGame.Current;
                if (game != null && game.Subjects.HasSubjects)
                {
                    var engines = game.Subjects.ActiveEngines;
                    for (int i = 0; i < engines.Count; i++)
                    {
                        Pawn pawn = engines[i].Subject.Pawn;
                        List<Hediff> list = pawn?.health?.hediffSet?.hediffs;
                        if (list != null && PawnContinuity.Protects(pawn) && PointsIntoArray(ListItems(list), ref hRef))
                            return true;
                    }
                }
                return false;
            }
            if (typeof(T) == typeof(ThingComp))
            {
                ref ThingComp cRef = ref Unsafe.As<T, ThingComp>(ref reference);
                LihuatGame game = LihuatGame.Current;
                if (game != null && game.Subjects.HasSubjects)
                {
                    var engines = game.Subjects.ActiveEngines;
                    for (int i = 0; i < engines.Count; i++)
                    {
                        Pawn pawn = engines[i].Subject.Pawn;
                        List<ThingComp> list = pawn?.AllComps;
                        if (list != null && PawnContinuity.Protects(pawn) && PointsIntoArray(ListItems(list), ref cRef))
                            return true;
                    }
                }
                return false;
            }
            if (typeof(T) == typeof(GameComponent))
            {
                List<GameComponent> comps = Current.Game?.components;
                return comps != null && PointsIntoArray(ListItems(comps), ref Unsafe.As<T, GameComponent>(ref reference));
            }
            if (typeof(T) == typeof(Pawn))
            {
                ref Pawn pRef = ref Unsafe.As<T, Pawn>(ref reference);
                List<Map> maps = Find.Maps;
                if (maps != null)
                {
                    for (int i = 0; i < maps.Count; i++)
                    {
                        Map map = maps[i];
                        if (map == null || map.Disposed || map.mapPawns == null) continue;
                        if (map.mapPawns.AllPawnsSpawned is List<Pawn> spawned && PointsIntoArray(ListItems(spawned), ref pRef))
                            return true;
                    }
                }
                return false;
            }
            if (typeof(T) == typeof(Thing))
            {
                ref Thing tRef = ref Unsafe.As<T, Thing>(ref reference);
                List<Map> maps = Find.Maps;
                if (maps != null)
                {
                    for (int i = 0; i < maps.Count; i++)
                    {
                        Map map = maps[i];
                        if (map == null || map.Disposed) continue;
                        if (map.listerThings?.AllThings is List<Thing> allThings && PointsIntoArray(ListItems(allThings), ref tRef))
                            return true;
                    }
                }
                return false;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Span<T> AsSpan<T>(List<T> list)
        {
            if (list == null) return CollectionsMarshal.AsSpan(list);
            if (InfrastructureAssemblies.Contains(typeof(T).Assembly))
            {
                Interlocked.Increment(ref blocked);
                ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.FieldWriteTamper);
                throw new UnauthorizedAccessException("CollectionsMarshal.AsSpan on protected infrastructure list was rejected.");
            }
            if (IsProtectedList(list))
            {
                // Return a detached snapshot copy so benign read-only span iterators continue functioning
                // while any Clear()/Fill()/element overwrite hits only the throwaway array and leaves live state intact.
                Interlocked.Increment(ref blocked);
                return list.ToArray().AsSpan();
            }
            return CollectionsMarshal.AsSpan(list);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SetCount<T>(List<T> list, int count)
        {
            if (list != null && (InfrastructureAssemblies.Contains(typeof(T).Assembly) || IsProtectedList(list)))
            {
                Interlocked.Increment(ref blocked);
                ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.FieldWriteTamper);
                throw new UnauthorizedAccessException("CollectionsMarshal.SetCount on protected list was rejected.");
            }
            CollectionsMarshal.SetCount(list, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ref T GetArrayDataReference<T>(T[] array)
        {
            if (array != null && IsProtectedBackingArray(array))
            {
                Interlocked.Increment(ref blocked);
                throw new UnauthorizedAccessException("MemoryMarshal.GetArrayDataReference on protected backing array was rejected.");
            }
            return ref MemoryMarshal.GetArrayDataReference(array);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ref byte GetArrayDataReferenceUntyped(Array array)
        {
            if (array != null && IsProtectedBackingArray(array))
            {
                Interlocked.Increment(ref blocked);
                throw new UnauthorizedAccessException("MemoryMarshal.GetArrayDataReference on protected backing array was rejected.");
            }
            return ref MemoryMarshal.GetArrayDataReference(array);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Span<T> CreateSpan<T>(ref T reference, int length)
        {
            if (length > 0)
            {
                if (InfrastructureAssemblies.Contains(typeof(T).Assembly))
                {
                    Interlocked.Increment(ref blocked);
                    throw new UnauthorizedAccessException("MemoryMarshal.CreateSpan on protected infrastructure type was rejected.");
                }
                if (!typeof(T).IsValueType)
                {
                    object value = Unsafe.As<T, object>(ref reference);
                    if (value != null) PointerAccessProtection.RequireAccess(value);
                    if (AliasesProtectedBackingArray(ref reference))
                    {
                        Interlocked.Increment(ref blocked);
                        throw new UnauthorizedAccessException("MemoryMarshal.CreateSpan on protected backing array was rejected.");
                    }
                }
                else if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                {
                    ObjectAddressBoundary.RequireValueTypeReference(ref reference);
                }
            }
            return MemoryMarshal.CreateSpan(ref reference, length);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ref T GetReference<T>(Span<T> span)
        {
            if (span.Length > 0 && AliasesProtectedBackingArray(ref MemoryMarshal.GetReference(span)))
            {
                Interlocked.Increment(ref blocked);
                throw new UnauthorizedAccessException("MemoryMarshal.GetReference on protected backing span was rejected.");
            }
            return ref MemoryMarshal.GetReference(span);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Span<TTo> CastSpan<TFrom, TTo>(Span<TFrom> span)
            where TFrom : struct where TTo : struct
        {
            if (RuntimeHelpers.IsReferenceOrContainsReferences<TFrom>()
                || RuntimeHelpers.IsReferenceOrContainsReferences<TTo>())
            {
                Interlocked.Increment(ref blocked);
                throw new UnauthorizedAccessException("MemoryMarshal.Cast with managed reference types was rejected.");
            }
            return MemoryMarshal.Cast<TFrom, TTo>(span);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Span<byte> AsBytes<T>(Span<T> span) where T : struct
        {
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                Interlocked.Increment(ref blocked);
                throw new UnauthorizedAccessException("MemoryMarshal.AsBytes with managed reference types was rejected.");
            }
            return MemoryMarshal.AsBytes(span);
        }
    }
}
