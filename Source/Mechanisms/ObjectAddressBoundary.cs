using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LihuatLib.Mechanisms
{
    public static class ObjectAddressBoundary
    {
        internal static void Install()
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            NativeIlGuards.RetainEntries(new[] { typeof(PointerAccessProtection).GetMethod(nameof(PointerAccessProtection.RequireAccess), flags) });
            foreach (string name in new[] { nameof(Cast), nameof(Reinterpret), nameof(Address), nameof(Unbox) })
                GenericBodyPublication.Protect(typeof(ObjectAddressBoundary).GetMethod(name, flags));
        }

        public static T Cast<T>(object value) where T : class
        {
            if (value != null && value is not T) PointerAccessProtection.RequireAccess(value);
            return Unsafe.As<T>(value);
        }

        public static ref TTo Reinterpret<TFrom, TTo>(ref TFrom value)
            where TFrom : allows ref struct where TTo : allows ref struct
        {
            if (!typeof(TFrom).IsValueType)
            {
                object target = Unsafe.As<TFrom, object>(ref value);
                if (target != null && !typeof(TTo).IsInstanceOfType(target))
                    PointerAccessProtection.RequireAccess(target);
            }
            else if (RuntimeHelpers.IsReferenceOrContainsReferences<TFrom>())
            {
                if (typeof(TFrom) != typeof(TTo))
                    RequireValueTypeReference(ref value);
            }
            else if (RuntimeHelpers.IsReferenceOrContainsReferences<TTo>())
            {
                // Forging a managed reference or ref-containing struct from raw unmanaged storage is never permitted.
                throw new UnauthorizedAccessException("Cannot reinterpret unmanaged storage into a managed reference type.");
            }
            return ref Unsafe.As<TFrom, TTo>(ref value);
        }

        public static unsafe void* Address<T>(ref T value) where T : allows ref struct
        {
            if (!typeof(T).IsValueType) PointerAccessProtection.RequireAccess(Unsafe.As<T, object>(ref value));
            else if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) RequireValueTypeReference(ref value);
            return Unsafe.AsPointer(ref value);
        }

        public static ref T Unbox<T>(object value) where T : struct
        {
            if (value != null && value.GetType() != typeof(T)) PointerAccessProtection.RequireAccess(value);
            return ref Unsafe.Unbox<T>(value);
        }

        internal static void RequireValueTypeReference<T>(ref T value) where T : allows ref struct
        {
            if (typeof(T).IsByRefLike)
                throw new UnauthorizedAccessException("Cannot reinterpret or expose the native address of a ref struct containing managed references.");
            object boxed = BoxValue(ref value);
            if (boxed != null) PointerAccessProtection.RequireStructGraphAccess(boxed);
        }

        private static object BoxValue<T>(ref T value) where T : allows ref struct
        {
            // Only reached when !typeof(T).IsByRefLike; use Unsafe.BitCast-free helper via boxed delegate or direct check.
            return BoxNonRefStruct(ref value);
        }

        private static object BoxNonRefStruct<T>(ref T value) where T : allows ref struct
        {
            // Direct boxing is invalid in C# syntax for `allows ref struct`, so use RuntimeHelpers.GetObjectValue via a typed helper
            // compiled without `allows ref struct` constraint via reflection-free generic indirection.
            return NonRefStructBoxer.Box(ref value);
        }
    }

    internal static class NonRefStructBoxer
    {
        private static readonly MethodInfo boxDef = typeof(NonRefStructBoxer).GetMethod(nameof(BoxCore), BindingFlags.NonPublic | BindingFlags.Static);

        private static class Cache<T> where T : allows ref struct
        {
            internal delegate object BoxDelegate(ref T value);
            internal static readonly BoxDelegate Invoke = Create();

            private static BoxDelegate Create()
            {
                if (typeof(T).IsByRefLike) return null;
                return (BoxDelegate)boxDef.MakeGenericMethod(typeof(T)).CreateDelegate(typeof(BoxDelegate));
            }
        }

        internal static object Box<T>(ref T value) where T : allows ref struct
        {
            var invoker = Cache<T>.Invoke;
            return invoker == null ? null : invoker(ref value);
        }

        private static object BoxCore<T>(ref T value) => value;
    }
}
