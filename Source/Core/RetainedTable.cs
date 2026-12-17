using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LihuatLib.Core
{
    public sealed class RetainedTable<TOwner, TState> where TOwner : class where TState : class, new()
    {
        private sealed class Binding
        {
            internal readonly TOwner Owner;
            internal readonly TState Value = new();
            internal Binding(TOwner owner) => Owner = owner;
        }

        private sealed class Entries
        {
            internal readonly ConditionalWeakTable<TOwner, Binding> Table = new();
            internal readonly WeakReference<Binding> Latest = new(null);

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal TState Add(TOwner owner)
            {
                Binding entry = Table.GetValue(owner, static item => new Binding(item));
                Latest.SetTarget(entry);
                return entry.Value;
            }
        }

        private readonly IntPtr handle;

        public RetainedTable() => handle = GCHandle.ToIntPtr(GCHandle.Alloc(new Entries()));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TState Get(TOwner owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            var entries = (Entries)GCHandle.FromIntPtr(handle).Target;
            // The weak reference points into the table. Holding it must not keep a retired owner alive.
            if (entries.Latest.TryGetTarget(out Binding item) && ReferenceEquals(item.Owner, owner)) return item.Value;
            return entries.Table.TryGetValue(owner, out item) ? item.Value : entries.Add(owner);
        }

        ~RetainedTable()
        {
            if (handle != IntPtr.Zero) GCHandle.FromIntPtr(handle).Free();
        }
    }
}
