using System;
using System.Reflection;
using System.Reflection.Emit;

namespace LihuatLib.Mechanisms
{
    internal static class RuntimeBodyEvents
    {
        internal static object Gate { get; } = new();
        internal static int ActiveWrites { get; private set; }
        internal static event Action<MethodBase> ExternalBodyMutating;
        internal static event Action<MethodBase> BodyWriting;
        internal static event Action<MethodBase> BodyWritten;
        internal static void NotifyExternalMutating(MethodBase method) => ExternalBodyMutating?.Invoke(method);
        internal static void NotifyWriting(MethodBase method)
        {
            lock (Gate)
            {
                ActiveWrites++;
                try { BodyWriting?.Invoke(method); }
                catch { ActiveWrites--; throw; }
            }
        }
        internal static void NotifyWritten(MethodBase method)
        {
            lock (Gate)
            {
                ActiveWrites--;
                BodyWritten?.Invoke(method);
            }
        }
    }

    internal static class RuntimeMethodBodies
    {
        private delegate void ReplaceCall<TOffset>(MethodBase method, ReadOnlySpan<byte> body, ReadOnlySpan<TOffset> offsets, object keepAlive);
        private delegate void ReplaceBatchCall<TOffset>(ReadOnlySpan<RuntimeMethodHandle> methods, ReadOnlySpan<byte> bodies,
            ReadOnlySpan<int> lengths, ReadOnlySpan<TOffset> offsets, ReadOnlySpan<int> offsetCounts, ReadOnlySpan<object> keepAlives);
        private static class Replacement<TOffset>
        {
            private static readonly ReplaceCall<TOffset> invoke = updater.GetMethod("ReplaceMethodBody",
                new[] { typeof(MethodBase), typeof(ReadOnlySpan<byte>), typeof(ReadOnlySpan<TOffset>), typeof(object) })
                .CreateDelegate<ReplaceCall<TOffset>>();
            private static readonly ReplaceBatchCall<TOffset> invokeBatch = updater.GetMethod("ReplaceMethodBodies",
                new[] { typeof(ReadOnlySpan<RuntimeMethodHandle>), typeof(ReadOnlySpan<byte>), typeof(ReadOnlySpan<int>),
                    typeof(ReadOnlySpan<TOffset>), typeof(ReadOnlySpan<int>), typeof(ReadOnlySpan<object>) })
                ?.CreateDelegate<ReplaceBatchCall<TOffset>>();
            internal static void Invoke(MethodBase method, byte[] body) => invoke(method, body, default, null);
            internal static void InvokeBatch(RuntimeMethodHandle[] handles, byte[] bodies, int[] lengths)
                => invokeBatch(handles, bodies, lengths, default, default, default);
            internal static bool HasBatch => invokeBatch != null;
        }
        [ThreadStatic] private static int writing;
        internal static bool Writing => writing != 0;

        private static readonly Type updater = typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater", true);
        private static readonly Action<MethodBase, byte[]> replace = CreateReplace();
        private static readonly Action<RuntimeMethodHandle[], byte[], int[]> replaceBatch = CreateReplaceBatch();
        private static readonly Func<MethodBase, byte[]> read = CreateRead("TryGetDefaultMethodBody");
        private static readonly Func<MethodBase, byte[]> readCurrent = CreateRead("TryGetCurrentMethodBody");
        private static readonly Action<MethodBase> revert = updater.GetMethod("Revert", new[] { typeof(MethodBase) }).CreateDelegate<Action<MethodBase>>();
        private static readonly Func<Module, MethodBase, int> methodToken = updater.GetMethod("GetTokenFor", new[] { typeof(Module), typeof(MethodBase) }).CreateDelegate<Func<Module, MethodBase, int>>();
        private static readonly Func<Module, FieldInfo, int> fieldToken = updater.GetMethod("GetTokenFor", new[] { typeof(Module), typeof(FieldInfo) }).CreateDelegate<Func<Module, FieldInfo, int>>();
        private static readonly Func<Module, Type, int> typeToken = updater.GetMethod("GetTokenFor", new[] { typeof(Module), typeof(Type) }).CreateDelegate<Func<Module, Type, int>>();
        private static readonly Func<MethodBase, int, object> resolveToken = updater.GetMethod("ResolveToken", new[] { typeof(MethodBase), typeof(int) })?.CreateDelegate<Func<MethodBase, int, object>>();
        internal static bool Supported => (bool)updater.GetProperty("IsSupported").GetValue(null);
        internal static byte[] Read(MethodBase method)
        {
            using var _ = ScannerSuppressionRegistry.EnterInternalRead();
            return read(method);
        }
        internal static byte[] ReadCurrent(MethodBase method)
        {
            using var _ = ScannerSuppressionRegistry.EnterInternalRead();
            return readCurrent(method);
        }
        internal static bool BatchReplaceSupported => replaceBatch != null;
        internal static void Replace(MethodBase method, byte[] body)
        {
            RuntimeBodyEvents.NotifyWriting(method);
            writing++;
            try { replace(method, body); }
            finally { writing--; RuntimeBodyEvents.NotifyWritten(method); }
        }
        internal static void ReplaceBatch(RuntimeMethodHandle[] handles, byte[] bodies, int[] lengths)
        {
            if (handles == null || handles.Length == 0) return;
            writing++;
            try { replaceBatch(handles, bodies, lengths); }
            finally { writing--; }
        }
        internal static void Revert(MethodBase method)
        {
            RuntimeBodyEvents.NotifyWriting(method);
            writing++;
            try { revert(method); }
            finally { writing--; RuntimeBodyEvents.NotifyWritten(method); }
        }
        internal static int Token(MethodBase method, MethodBase member) => methodToken(method.Module, member);
        internal static int Token(MethodBase method, FieldInfo member) => fieldToken(method.Module, member);
        internal static int Token(MethodBase method, Type type) => typeToken(method.Module, type);
        internal static object ResolveToken(MethodBase method, int token) => resolveToken?.Invoke(method, token);

        private static Action<MethodBase, byte[]> CreateReplace()
        {
            Type offset = typeof(object).Assembly.GetType("WaylithClr.ILOffsetMapEntry", true);
            return typeof(Replacement<>).MakeGenericType(offset).GetMethod("Invoke", BindingFlags.NonPublic | BindingFlags.Static)
                .CreateDelegate<Action<MethodBase, byte[]>>();
        }

        private static Action<RuntimeMethodHandle[], byte[], int[]> CreateReplaceBatch()
        {
            Type offset = typeof(object).Assembly.GetType("WaylithClr.ILOffsetMapEntry", true);
            Type generic = typeof(Replacement<>).MakeGenericType(offset);
            if (!(bool)generic.GetProperty("HasBatch", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null))
                return null;
            return generic.GetMethod("InvokeBatch", BindingFlags.NonPublic | BindingFlags.Static)
                .CreateDelegate<Action<RuntimeMethodHandle[], byte[], int[]>>();
        }

        private static Func<MethodBase, byte[]> CreateRead(string name)
        {
            Assembly core = typeof(object).Assembly;
            Type view = core.GetType("WaylithClr.MethodBodyView", true);
            Type clauses = typeof(Span<>).MakeGenericType(core.GetType("WaylithClr.MethodBodyClause", true));
            MethodInfo target = updater.GetMethod(name, new[] { typeof(MethodBase), clauses, view.MakeByRefType() });
            var bridge = new DynamicMethod("LihuatReadBody", typeof(byte[]), new[] { typeof(MethodBase) }, typeof(RuntimeMethodBodies).Module, true);
            ILGenerator il = bridge.GetILGenerator();
            LocalBuilder exceptions = il.DeclareLocal(clauses), body = il.DeclareLocal(view), code = il.DeclareLocal(typeof(ReadOnlySpan<byte>));
            Label found = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, exceptions); il.Emit(OpCodes.Ldloca, body);
            il.Emit(OpCodes.Call, target); il.Emit(OpCodes.Brtrue_S, found);
            il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Ret);
            il.MarkLabel(found); il.Emit(OpCodes.Ldloca, body); il.Emit(OpCodes.Call, view.GetProperty("IL").GetMethod);
            il.Emit(OpCodes.Stloc, code); il.Emit(OpCodes.Ldloca, code);
            il.Emit(OpCodes.Call, typeof(ReadOnlySpan<byte>).GetMethod("ToArray")); il.Emit(OpCodes.Ret);
            return bridge.CreateDelegate<Func<MethodBase, byte[]>>();
        }
    }
}
