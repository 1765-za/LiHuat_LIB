using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Mechanisms;

namespace LihuatLib.Integrations
{
    internal sealed class HarmonyPublishedBody
    {
        private delegate int SignatureToken(Module module, ReadOnlySpan<byte> signature);
        private static readonly Type updater = typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater", true);
        private static readonly MethodInfo generate = AccessTools.DeclaredMethod(
            typeof(Harmony).Assembly.GetType("HarmonyLib.MethodBodyGenerator", true), "GenerateBody");
        private static readonly Func<Module, Type, int> instantiation = Token<Type>("GetTokenForInstantiation");
        private static readonly Func<Module, MethodBase, int> methodDefinition = Token<MethodBase>("GetTokenForDefinition");
        private static readonly Func<Module, FieldInfo, int> fieldDefinition = Token<FieldInfo>("GetTokenForDefinition");
        private static readonly Func<Module, string, int> text = Token<string>("GetTokenFor");
        private static readonly SignatureToken signature = updater.GetMethod("GetTokenForSignature",
            new[] { typeof(Module), typeof(ReadOnlySpan<byte>) }).CreateDelegate<SignatureToken>();
        private readonly List<Action> publications = new();
        internal readonly byte[] Body;

        private static Func<Module, T, int> Token<T>(string name) => updater.GetMethod(name, new[] { typeof(Module), typeof(T) })
            .CreateDelegate<Func<Module, T, int>>();

        internal HarmonyPublishedBody(MethodBase target, MethodInfo replacement, object definition)
        {
            Func<object, int> import = value => Import(target, value);
            Body = (byte[])generate.Invoke(null, new object[] { definition, replacement ?? target, import, publications });
        }

        internal void Commit()
        {
            foreach (Action publication in publications) publication();
        }

        private static int Import(MethodBase target, object value)
        {
            Module module = target.Module;
            return value switch
            {
                Type type => RuntimeMethodBodies.Token(target, type),
                KeyValuePair<Type, bool> { Value: true } type => instantiation(module, type.Key),
                KeyValuePair<MemberInfo, bool> { Key: MethodBase method, Value: true } => RuntimeMethodBodies.Token(target, method),
                KeyValuePair<MemberInfo, bool> { Key: FieldInfo field, Value: true } => RuntimeMethodBodies.Token(target, field),
                MethodBase method when method.DeclaringType?.IsGenericTypeDefinition == true || method.IsGenericMethodDefinition =>
                    method.DeclaringType?.IsConstructedGenericType == true ? 0 : methodDefinition(module, method),
                MethodBase method => RuntimeMethodBodies.Token(target, method),
                FieldInfo field when field.DeclaringType?.IsGenericTypeDefinition == true => fieldDefinition(module, field),
                FieldInfo field => RuntimeMethodBodies.Token(target, field),
                string literal => text(module, literal),
                byte[] blob => signature(module, blob),
                _ => throw new NotSupportedException("Unsupported Harmony method-body token: " + value)
            };
        }
    }
}
