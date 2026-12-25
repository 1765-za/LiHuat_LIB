using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Verse;

namespace LihuatLib.Core
{
    public static class RenderDefenseRegistry
    {
        private sealed class GameState(Game game)
        {
            internal readonly Game Game = game;
            internal readonly ConditionalWeakTable<Thing, object> SuppressedThings = new();
            internal readonly ConditionalWeakTable<object, object> SuppressedHosts = new();
            internal readonly ConditionalWeakTable<object, object> ViolatorHosts = new();
            internal int SuppressedThingCount;
            internal int SuppressedHostCount;
            internal int ViolatorHostCount;
        }

        private static readonly object stateLock = new();
        private static readonly object marker = new();
        private static GameState state = new(null);

        private static long blockedPawnDraws;
        private static long blockedThingDraws;
        private static long blockedPrintCalls;
        private static long blockedCorpseDraws;
        private static long blockedDrawableRegistrations;
        private static long blockedEntitylessDraws;
        private static long blockedSuppressedHostDraws;
        private static long blockedStrictNonVanillaDraws;
        private static long blockedEngineSubmissions;
        private static long blockedCrossMapDraws;
        private static long blockedProxyDraws;
        private static long blockedOffscreenDraws;
        private static long blockedDesktopRequests;
        private static long offscreenWindowBaseline;
        private static long restoredSubmapBarEntries;
        private static long restoredSubmapJumps;
        private static long restoredSubmapSelections;
        private static long restoredPocketMapLinks;
        private static long violatorHostDetections;
        private static long suppressedThingsRegistered;
        private static long suppressedHostsRegistered;

        public static long BlockedPawnDraws => Interlocked.Read(ref blockedPawnDraws);
        public static long BlockedThingDraws => Interlocked.Read(ref blockedThingDraws);
        public static long BlockedPrintCalls => Interlocked.Read(ref blockedPrintCalls);
        public static long BlockedCorpseDraws => Interlocked.Read(ref blockedCorpseDraws);
        public static long BlockedDrawableRegistrations => Interlocked.Read(ref blockedDrawableRegistrations);
        public static long BlockedEntitylessDraws => Interlocked.Read(ref blockedEntitylessDraws);
        public static long BlockedSuppressedHostDraws => Interlocked.Read(ref blockedSuppressedHostDraws);
        public static long BlockedStrictNonVanillaDraws => Interlocked.Read(ref blockedStrictNonVanillaDraws);
        public static long BlockedEngineSubmissions => Interlocked.Read(ref blockedEngineSubmissions);
        public static long BlockedCrossMapDraws => Interlocked.Read(ref blockedCrossMapDraws);
        public static long BlockedProxyDraws => Interlocked.Read(ref blockedProxyDraws);
        public static long BlockedOffscreenDraws => Interlocked.Read(ref blockedOffscreenDraws);
        public static long BlockedDesktopRequests => Interlocked.Read(ref blockedDesktopRequests);
        public static long BlockedOffscreenWindows => Mechanisms.OffscreenRenderDefense.BlockedWindows - Interlocked.Read(ref offscreenWindowBaseline);
        public static bool OffscreenWindowObserverActive => Mechanisms.OffscreenRenderDefense.Watching;
        public static long RestoredSubmapBarEntries => Interlocked.Read(ref restoredSubmapBarEntries);
        public static long RestoredSubmapJumps => Interlocked.Read(ref restoredSubmapJumps);
        public static long RestoredSubmapSelections => Interlocked.Read(ref restoredSubmapSelections);
        public static long RestoredPocketMapLinks => Interlocked.Read(ref restoredPocketMapLinks);
        public static long ViolatorHostDetections => Interlocked.Read(ref violatorHostDetections);
        public static long SuppressedThingsRegistered => Interlocked.Read(ref suppressedThingsRegistered);
        public static long SuppressedHostsRegistered => Interlocked.Read(ref suppressedHostsRegistered);

        private static GameState CurrentState()
        {
            Game current = Current.Game;
            GameState existing = Volatile.Read(ref state);
            if (ReferenceEquals(existing.Game, current)) return existing;
            lock (stateLock)
            {
                existing = state;
                if (ReferenceEquals(existing.Game, current)) return existing;
                var created = new GameState(current);
                Volatile.Write(ref state, created);
                return created;
            }
        }

        public static bool IsThingSuppressed(Thing thing)
        {
            if (thing == null) return false;
            GameState current = CurrentState();
            return Volatile.Read(ref current.SuppressedThingCount) != 0
                && current.SuppressedThings.TryGetValue(thing, out _);
        }

        public static bool IsHostSuppressed(object host)
        {
            if (host == null) return false;
            GameState current = CurrentState();
            return Volatile.Read(ref current.SuppressedHostCount) != 0
                && current.SuppressedHosts.TryGetValue(host, out _);
        }

        public static bool IsViolatorHost(object host)
        {
            if (host == null) return false;
            GameState current = CurrentState();
            return Volatile.Read(ref current.ViolatorHostCount) != 0
                && current.ViolatorHosts.TryGetValue(host, out _);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SuppressThing(Thing thing)
        {
            RequireInfrastructure(Assembly.GetCallingAssembly());
            SuppressThingInternal(thing);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void UnsuppressThing(Thing thing)
        {
            RequireInfrastructure(Assembly.GetCallingAssembly());
            UnsuppressThingInternal(thing);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SuppressHost(object host)
        {
            RequireInfrastructure(Assembly.GetCallingAssembly());
            SuppressHostInternal(host, violator: false);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void UnsuppressHost(object host)
        {
            RequireInfrastructure(Assembly.GetCallingAssembly());
            UnsuppressHostInternal(host);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ResetDiagnostics()
        {
            RequireInfrastructure(Assembly.GetCallingAssembly());
            ResetDiagnosticsInternal();
        }

        internal static bool SuppressThingInternal(Thing thing)
        {
            if (thing == null) return false;
            GameState current = CurrentState();
            if (!current.SuppressedThings.TryAdd(thing, marker)) return false;
            Interlocked.Increment(ref current.SuppressedThingCount);
            Interlocked.Increment(ref suppressedThingsRegistered);
            return true;
        }

        internal static bool UnsuppressThingInternal(Thing thing)
        {
            if (thing == null) return false;
            GameState current = CurrentState();
            if (!current.SuppressedThings.Remove(thing)) return false;
            Interlocked.Decrement(ref current.SuppressedThingCount);
            return true;
        }

        internal static bool SuppressHostInternal(object host, bool violator)
        {
            if (host == null) return false;
            GameState current = CurrentState();
            bool added = current.SuppressedHosts.TryAdd(host, marker);
            if (added)
            {
                Interlocked.Increment(ref current.SuppressedHostCount);
                Interlocked.Increment(ref suppressedHostsRegistered);
            }
            if (violator && current.ViolatorHosts.TryAdd(host, marker))
            {
                Interlocked.Increment(ref current.ViolatorHostCount);
                Interlocked.Increment(ref violatorHostDetections);
            }
            return added;
        }

        internal static bool UnsuppressHostInternal(object host)
        {
            if (host == null) return false;
            GameState current = CurrentState();
            bool removed = current.SuppressedHosts.Remove(host);
            if (removed) Interlocked.Decrement(ref current.SuppressedHostCount);
            if (current.ViolatorHosts.Remove(host)) Interlocked.Decrement(ref current.ViolatorHostCount);
            return removed;
        }

        internal static void ResetDiagnosticsInternal()
        {
            Interlocked.Exchange(ref blockedPawnDraws, 0L);
            Interlocked.Exchange(ref blockedThingDraws, 0L);
            Interlocked.Exchange(ref blockedPrintCalls, 0L);
            Interlocked.Exchange(ref blockedCorpseDraws, 0L);
            Interlocked.Exchange(ref blockedDrawableRegistrations, 0L);
            Interlocked.Exchange(ref blockedEntitylessDraws, 0L);
            Interlocked.Exchange(ref blockedSuppressedHostDraws, 0L);
            Interlocked.Exchange(ref blockedStrictNonVanillaDraws, 0L);
            Interlocked.Exchange(ref blockedEngineSubmissions, 0L);
            Interlocked.Exchange(ref blockedCrossMapDraws, 0L);
            Interlocked.Exchange(ref blockedProxyDraws, 0L);
            Interlocked.Exchange(ref blockedOffscreenDraws, 0L);
            Interlocked.Exchange(ref blockedDesktopRequests, 0L);
            Interlocked.Exchange(ref offscreenWindowBaseline, Mechanisms.OffscreenRenderDefense.BlockedWindows);
            Interlocked.Exchange(ref restoredSubmapBarEntries, 0L);
            Interlocked.Exchange(ref restoredSubmapJumps, 0L);
            Interlocked.Exchange(ref restoredSubmapSelections, 0L);
            Interlocked.Exchange(ref restoredPocketMapLinks, 0L);
            Interlocked.Exchange(ref violatorHostDetections, 0L);
            Interlocked.Exchange(ref suppressedThingsRegistered, 0L);
            Interlocked.Exchange(ref suppressedHostsRegistered, 0L);
        }

        internal static void RecordBlockedPawnDraw() => Interlocked.Increment(ref blockedPawnDraws);
        internal static void RecordBlockedThingDraw() => Interlocked.Increment(ref blockedThingDraws);
        internal static void RecordBlockedPrint() => Interlocked.Increment(ref blockedPrintCalls);
        internal static void RecordBlockedCorpseDraw() => Interlocked.Increment(ref blockedCorpseDraws);
        internal static void RecordBlockedDrawableRegistration() => Interlocked.Increment(ref blockedDrawableRegistrations);

        internal static void RecordBlockedEntitylessDraw()
        {
            Interlocked.Increment(ref blockedEntitylessDraws);
            Interlocked.Increment(ref blockedEngineSubmissions);
        }

        internal static void RecordBlockedSuppressedHostDraw()
        {
            Interlocked.Increment(ref blockedSuppressedHostDraws);
            Interlocked.Increment(ref blockedEngineSubmissions);
        }

        internal static void RecordBlockedStrictNonVanillaDraw()
        {
            Interlocked.Increment(ref blockedStrictNonVanillaDraws);
            Interlocked.Increment(ref blockedEngineSubmissions);
        }

        internal static void RecordBlockedCrossMapDraw() => Interlocked.Increment(ref blockedCrossMapDraws);
        internal static void RecordBlockedProxyDraw() => Interlocked.Increment(ref blockedProxyDraws);
        internal static void RecordBlockedDesktopRequest() => Interlocked.Increment(ref blockedDesktopRequests);
        internal static void RecordBlockedOffscreenDraw()
        {
            Interlocked.Increment(ref blockedOffscreenDraws);
            Interlocked.Increment(ref blockedEngineSubmissions);
        }
        internal static void RecordRestoredSubmapBarEntry() => Interlocked.Increment(ref restoredSubmapBarEntries);
        internal static void RecordRestoredSubmapJump() => Interlocked.Increment(ref restoredSubmapJumps);
        internal static void RecordRestoredSubmapSelection() => Interlocked.Increment(ref restoredSubmapSelections);
        internal static void RecordRestoredPocketMapLink() => Interlocked.Increment(ref restoredPocketMapLinks);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RequireInfrastructure(Assembly caller)
        {
            if (!InfrastructureAssemblies.IsCaller(caller))
                throw new InvalidOperationException("Render defense state mutation requires infrastructure authority.");
        }
    }
}
