using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal static class ExecutableWriteProtection
    {
        private sealed class RangeSnapshot
        {
            internal static readonly RangeSnapshot Empty = new(Array.Empty<long>(), long.MaxValue, long.MinValue);
            internal readonly long[] Entries;
            internal readonly long Min;
            internal readonly long MaxExclusive;
            internal RangeSnapshot(long[] entries, long min, long maxExclusive)
            {
                Entries = entries;
                Min = min;
                MaxExclusive = maxExclusive;
            }
        }

        private static readonly SortedSet<long> entries = new SortedSet<long>();
        private static long[] published = Array.Empty<long>();
        private static RangeSnapshot snapshot = RangeSnapshot.Empty;
        [ThreadStatic] private static int writing;
        internal static bool IsWriting => writing != 0;
        internal static long Rejected { get; private set; }

        private static void PublishSnapshotLocked()
        {
            var copy = new long[entries.Count];
            entries.CopyTo(copy);
            Volatile.Write(ref published, copy);
            if (copy.Length == 0)
            {
                Volatile.Write(ref snapshot, RangeSnapshot.Empty);
                return;
            }
            long last = copy[copy.Length - 1];
            long maxExclusive = last <= long.MaxValue - 16 ? last + 16 : long.MaxValue;
            Volatile.Write(ref snapshot, new RangeSnapshot(copy, copy[0], maxExclusive));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Run(Action action)
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly(), typeof(ExecutableWriteProtection).Assembly))
                throw new InvalidOperationException("Executable writes require the library publication gateway.");
            writing++;
            try { NativeWriteOperation.Execute(action); }
            finally { writing--; }
        }

        internal static void Install()
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.NativeProtection) return;
            MethodInfo copy = AccessTools.Method(typeof(Marshal), nameof(Marshal.Copy), new[] { typeof(byte[]), typeof(int), typeof(IntPtr), typeof(int) });
            PatchIntegrity.RegisterProtectedHub(copy);
            NativeIlGuards.Guard(
                copy,
                AccessTools.Method(typeof(ExecutableWriteProtection), nameof(RequireWrite)), 2, 3);
            Integrations.HarmonyNativeDetourBoundary.Install();
        }

        internal static void Track(IntPtr address)
        {
            if (address == IntPtr.Zero) return;
            lock (entries)
            {
                if (!entries.Add(address.ToInt64())) return;
                PublishSnapshotLocked();
            }
        }

        internal static void TrackBatch(IReadOnlyList<IntPtr> addresses)
        {
            if (addresses == null || addresses.Count == 0) return;
            lock (entries)
            {
                bool added = false;
                for (int i = 0; i < addresses.Count; i++)
                {
                    IntPtr address = addresses[i];
                    if (address != IntPtr.Zero && entries.Add(address.ToInt64())) added = true;
                }
                if (!added) return;
                PublishSnapshotLocked();
            }
        }

        internal static void RequireWrite(IntPtr destination, int length)
        {
            if (writing != 0 || length <= 0 || destination == IntPtr.Zero) return;
            long start = destination.ToInt64();
            if (start < 0 || start > long.MaxValue - length) return;
            long end = start + length;
            RangeSnapshot current = Volatile.Read(ref snapshot);
            bool overlapsManaged = false;
            if (end > current.Min && start < current.MaxExclusive)
            {
                long[] addresses = current.Entries;
                int low = 0, high = addresses.Length;
                while (low < high)
                {
                    int middle = low + ((high - low) >> 1);
                    if (addresses[middle] < end) low = middle + 1;
                    else high = middle;
                }
                overlapsManaged = low > 0 && addresses[low - 1] + 16 > start;
            }
            if (!overlapsManaged && !NativeEntryBackend.Overlaps(destination, length)) return;
            Rejected++;
            ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.ExecutableWriteTamper, detail: "0x" + start.ToString("X"));
            throw new UnauthorizedAccessException("Cannot overwrite a protected executable entry at 0x" + start.ToString("X") + ".");
        }
    }
}
