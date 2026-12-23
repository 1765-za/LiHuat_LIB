using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace LihuatLib.Core
{
    internal sealed class GuardInstallFailures
    {
        private sealed record Failure(string Detail);
        private readonly Dictionary<(string Guard, MemberInfo Target), Failure> pending = new();
        private int count;

        internal int Count => Volatile.Read(ref count);

        internal void Record(string guard, MemberInfo target, string reason)
        {
            string name = target == null ? "<method>" : (target.DeclaringType?.FullName ?? target.Name) + "." + target.Name;
            string detail = guard + ": " + name + " (" + (reason ?? "Error") + ")";
            lock (pending)
            {
                pending[(guard, target)] = new Failure(detail);
                Volatile.Write(ref count, pending.Count);
            }
        }

        internal Action BeginRetry(string guard, MemberInfo target)
        {
            if (Count == 0) return null;
            lock (pending)
            {
                return pending.TryGetValue((guard, target), out Failure previous)
                    ? Resolution((guard, target), previous) : null;
            }
        }

        private Action Resolution((string Guard, MemberInfo Target) key, Failure previous) => () =>
        {
            lock (pending)
            {
                // An isolated scope may commit after this target failed again, even with the same message.
                if (!pending.TryGetValue(key, out Failure current) || !ReferenceEquals(previous, current)) return;
                pending.Remove(key);
                Volatile.Write(ref count, pending.Count);
            }
        };

        internal string[] Snapshot()
        {
            lock (pending)
            {
                if (pending.Count == 0) return Array.Empty<string>();
                var details = new string[pending.Count];
                int i = 0;
                foreach (Failure failure in pending.Values) details[i++] = failure.Detail;
                return details;
            }
        }
    }
}
