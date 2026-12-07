using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LihuatLib.Core
{
    public sealed class RetainedTable<TOwner, TState> where TOwner : class where TState : class, new()
    {
        private readonly IntPtr handle;

        public RetainedTable()
        {
            var table = new ConditionalWeakTable<TOwner, TState>();
            handle = GCHandle.ToIntPtr(GCHandle.Alloc(table));
        }

        public TState Get(TOwner owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            var table = (ConditionalWeakTable<TOwner, TState>)GCHandle.FromIntPtr(handle).Target;
            return table.GetOrCreateValue(owner);
        }

        ~RetainedTable()
        {
            if (handle != IntPtr.Zero) GCHandle.FromIntPtr(handle).Free();
        }
    }
}
