using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace LihuatLib.Mechanisms
{
    internal sealed class RuntimeDelegateBody
    {
        private static readonly ConditionalWeakTable<Module, ConcurrentDictionary<FieldInfo, MethodBase>> sources = new();
        private readonly FieldInfo target;
        private Delegate current;
        internal readonly byte[] Body;
        internal bool Intact => ReferenceEquals(target.GetValue(null), current);

        internal RuntimeDelegateBody(MethodBase original, ModuleBuilder module)
        {
            Type[] signature = IndependentIl.Parameters(original);
            Type delegateType = Expression.GetDelegateType(signature.Concat(new[] { IndependentIl.ResultType(original) }).ToArray());
            target = RuntimeDelegateSlots.Allocate(module, delegateType);
            using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
            writer.Write((byte)0x7e); writer.Write(RuntimeMethodBodies.Token(original, target));
            for (int i = 0; i < signature.Length; i++)
            {
                if (i < 4) writer.Write((byte)(0x02 + i));
                else { writer.Write((byte)0xfe); writer.Write((byte)0x09); writer.Write((ushort)i); }
            }
            writer.Write((byte)0x6f); writer.Write(RuntimeMethodBodies.Token(original, delegateType.GetMethod("Invoke")));
            writer.Write((byte)0x2a);
            Body = MethodBodyBlob.CreateForwarder(stream.ToArray(), signature.Length + 1, original.GetMethodBody());
            if (!sources.GetOrCreateValue(target.Module).TryAdd(target, original))
                throw new InvalidOperationException("A runtime delegate field already has a source.");
        }

        internal static MethodInfo SourceOf(FieldInfo field) => field?.DeclaringType != null
            && sources.TryGetValue(field.Module, out var fields) && fields.TryGetValue(field, out MethodBase original)
                ? original as MethodInfo : null;

        internal void Publish(MethodInfo replacement)
        {
            Delegate next = replacement.CreateDelegate(target.FieldType);
            target.SetValue(null, next);
            current = next;
        }
    }
}
