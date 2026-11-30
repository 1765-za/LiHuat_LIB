using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;

namespace LihuatLib.Mechanisms
{
    public sealed class SharedHarmonyEntry
    {
        [ThreadStatic] private static int active;
        [ThreadStatic] private static int pending;
        private static int sequence;
        private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        private static readonly FieldInfo activeField = typeof(SharedHarmonyEntry).GetField(nameof(active), PrivateStatic);
        private static readonly FieldInfo pendingField = typeof(SharedHarmonyEntry).GetField(nameof(pending), PrivateStatic);
        internal static readonly MethodInfo ConsumeMethod = typeof(SharedHarmonyEntry).GetMethod(nameof(Consume));
        private readonly MethodInfo original;
        internal readonly int Id;
        internal readonly DynamicMethod Continuation;

        internal SharedHarmonyEntry(MethodInfo original)
        {
            this.original = original;
            Id = Interlocked.Increment(ref sequence);
            if (Id <= 0) throw new InvalidOperationException("Shared method identifier exhausted.");
            Continuation = Scope(original, true);
        }

        // The public method consumes the request before executing any Harmony callback or game code.
        public static bool Consume(int id)
        {
            if (id <= 0 || pending != id || active != id) return false;
            pending = 0;
            active = 0;
            return true;
        }

        internal DynamicMethod Bind(MethodInfo guarded) => Scope(guarded, false);

        private DynamicMethod Scope(MethodInfo body, bool continuation)
        {
            DynamicMethod wrapper = IndependentIl.New(original);
            ILGenerator il = wrapper.GetILGenerator();
            int arguments = IndependentIl.Parameters(original).Length;
            if (continuation)
            {
                Label inside = il.DefineLabel();
                il.Emit(OpCodes.Ldsfld, activeField);
                il.Emit(OpCodes.Ldc_I4, Id);
                il.Emit(OpCodes.Beq, inside);
                Call(il, original, arguments);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(inside);
            }

            LocalBuilder previous = il.DeclareLocal(typeof(int));
            LocalBuilder previousRequest = continuation ? il.DeclareLocal(typeof(int)) : null;
            LocalBuilder result = original.ReturnType == typeof(void) ? null : il.DeclareLocal(original.ReturnType);
            il.Emit(OpCodes.Ldsfld, activeField);
            il.Emit(OpCodes.Stloc, previous);
            if (continuation)
            {
                il.Emit(OpCodes.Ldsfld, pendingField);
                il.Emit(OpCodes.Stloc, previousRequest);
            }
            il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldc_I4, Id);
            il.Emit(OpCodes.Stsfld, continuation ? pendingField : activeField);
            Call(il, body, arguments);
            if (result != null) il.Emit(OpCodes.Stloc, result);
            il.BeginFinallyBlock();
            if (continuation)
            {
                il.Emit(OpCodes.Ldloc, previousRequest);
                il.Emit(OpCodes.Stsfld, pendingField);
            }
            il.Emit(OpCodes.Ldloc, previous);
            il.Emit(OpCodes.Stsfld, activeField);
            il.EndExceptionBlock();
            if (result != null) il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
            return wrapper;
        }

        private static void Call(ILGenerator il, MethodInfo method, int arguments)
        {
            for (int i = 0; i < arguments; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, method);
        }
    }
}
