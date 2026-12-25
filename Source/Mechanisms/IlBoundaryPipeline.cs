using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq;

namespace LihuatLib.Mechanisms
{
    internal sealed class IlBoundaryPipeline
    {
        internal const int BodyBand = 0;
        internal const int DispatcherBand = 1;
        internal const int ConsumerBand = 2;
        internal const int InfrastructureBand = 3;

        internal sealed class Layer
        {
            internal string Id;
            internal int Band;
            internal int Order;
            internal Func<MethodInfo, DynamicMethod> Build;
        }
        private readonly List<Layer> layers = new List<Layer>();
        internal MethodInfo Source;
        internal int Count => layers.Count;
        internal IlBoundaryPipeline(MethodInfo source) { Source = source; }

        private static int ResolveBand(int order, bool consumerLayer)
        {
            if (consumerLayer) return ConsumerBand;
            if (order <= NativeIlGuards.BodyOrder) return BodyBand;
            if (order == 500) return DispatcherBand;
            return InfrastructureBand;
        }

        internal void Add(string id, int order, Func<MethodInfo, DynamicMethod> build, bool consumerLayer = false)
        {
            int band = ResolveBand(order, consumerLayer);
            foreach (Layer layer in layers)
            {
                if (layer.Id == id) throw new InvalidOperationException("IL boundary already registered: " + id);
                if (layer.Band == band && layer.Order == order) throw new InvalidOperationException("IL boundary order is ambiguous: " + id + " and " + layer.Id);
            }
            layers.Add(new Layer { Id = id, Band = band, Order = order, Build = build });
            layers.Sort((a, b) => a.Band != b.Band ? a.Band.CompareTo(b.Band) : a.Order.CompareTo(b.Order));
        }
        internal void Remove(string id) => layers.RemoveAll(layer => layer.Id == id);
        internal Layer Find(string id) => layers.Find(layer => layer.Id == id);
        internal DynamicMethod Compose(MethodInfo source = null)
        {
            source = source ?? Source;
            MethodInfo result = source;
            foreach (Layer layer in layers) result = layer.Build(result);
            Type[] arguments = IndependentIl.Parameters(source);
            if (!ReferenceEquals(result, source) && result is DynamicMethod direct && direct.ReturnType == source.ReturnType
                && arguments.SequenceEqual(IndependentIl.Parameters(direct))) return direct;
            DynamicMethod wrapper = IndependentIl.New(source);
            EmitCall(wrapper.GetILGenerator(), arguments, result);
            return wrapper;
        }

        private static void EmitCall(ILGenerator il, Type[] arguments, MethodInfo result)
        {
            Type[] expected = IndependentIl.Parameters(result);
            if (arguments.Length != expected.Length) throw new ArgumentException("IL copy argument count differs.");
            for (int i = 0; i < arguments.Length; i++)
            {
                il.Emit(OpCodes.Ldarg, (short)i);
                if (arguments[i] == expected[i] || expected[i].IsAssignableFrom(arguments[i])) continue;
                if (arguments[i].IsValueType || arguments[i].IsByRef || arguments[i].IsPointer
                    || expected[i].IsValueType || expected[i].IsByRef || expected[i].IsPointer)
                    throw new ArgumentException("IL copy argument type differs at " + i);
                il.Emit(OpCodes.Castclass, expected[i]);
            }
            il.Emit(OpCodes.Call, result);
            il.Emit(OpCodes.Ret);
        }
    }
}
