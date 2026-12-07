using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace LihuatLib.Mechanisms
{
    internal static class RuntimeDelegateSlots
    {
        private const int PageSize = 32;
        private static readonly ConditionalWeakTable<ModuleBuilder, ModuleSlots> modules = new();

        internal static FieldInfo Allocate(ModuleBuilder module, Type delegateType)
            => modules.GetValue(module, static _ => new ModuleSlots()).Allocate(module, delegateType);

        private sealed class ModuleSlots
        {
            private readonly object gate = new();
            private readonly Dictionary<Type, SignatureSlots> signatures = new();
            private readonly List<Type> templates = new();

            internal FieldInfo Allocate(ModuleBuilder module, Type delegateType)
            {
                lock (gate)
                {
                    if (!signatures.TryGetValue(delegateType, out SignatureSlots slots))
                    {
                        slots = new SignatureSlots();
                        signatures.Add(delegateType, slots);
                    }

                    if (slots.Next == slots.Fields.Length)
                    {
                        int page = slots.Page + 1;
                        if (page == templates.Count)
                        {
                            int count = page switch { 0 => 1, 1 => 4, _ => PageSize };
                            templates.Add(CreateTemplate(module, count));
                        }
                        slots.Fields = templates[page].MakeGenericType(delegateType)
                            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                        slots.Page = page;
                        slots.Next = 0;
                    }

                    return slots.Fields[slots.Next++];
                }
            }
        }

        private sealed class SignatureSlots
        {
            internal int Page = -1;
            internal int Next;
            internal FieldInfo[] Fields = Array.Empty<FieldInfo>();
        }

        private static Type CreateTemplate(ModuleBuilder module, int count)
        {
            TypeBuilder holder = module.DefineType("Publication_" + Guid.NewGuid().ToString("N") + "`1",
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            Type delegateParameter = holder.DefineGenericParameters("TDelegate")[0];
            for (int i = 0; i < count; i++)
                holder.DefineField("Target" + i, delegateParameter, FieldAttributes.Public | FieldAttributes.Static);
            return holder.CreateType();
        }
    }
}
