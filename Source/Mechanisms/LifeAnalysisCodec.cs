using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeCodecCache
    {
        internal readonly struct FileBodyEntry
        {
            internal readonly byte[] Body;
            internal readonly byte[] Digest;
            internal FileBodyEntry(byte[] body, byte[] digest) { Body = body; Digest = digest; }
        }

        internal readonly ConcurrentDictionary<string, Type> Types = new(StringComparer.Ordinal);
        internal readonly ConcurrentDictionary<Type, Dictionary<int, MemberInfo>> Members = new();
        internal readonly ConcurrentDictionary<MethodInfo, FileBodyEntry> FileBodies = new();

        internal void Clear()
        {
            Types.Clear();
            Members.Clear();
            FileBodies.Clear();
        }
    }

    internal sealed class LifeAnalysisCodec
    {
        private const int FileBody = -2;
        private const int MinimumFileBodyBytes = 96;
        private sealed record BodyProof(MethodInfo Method, byte[] Digest);
        private static readonly ConditionalWeakTable<LifeMethodSnapshot, BodyProof> bodyProofs = new();
        private LifeIlReader fileBodies;
        private readonly Func<Guid, Module> module;
        private readonly Func<string, Assembly> assembly;
        private readonly LifeAnalysisSnapshots snapshots;
        private readonly LifeCodecCache sharedCache;
        private Dictionary<Type, int> writtenTypes;
        private List<Type> readTypes;
        private Dictionary<Module, int> writtenModules;
        private List<Module> readModules;
        private readonly Dictionary<Type, Dictionary<int, MemberInfo>> members;
        internal readonly HashSet<Module> Modules = new HashSet<Module>();
        private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        public LifeAnalysisCodec(Func<Guid, Module> module, Func<string, Assembly> assembly,
            LifeAnalysisSnapshots snapshots = null, LifeCodecCache sharedCache = null)
        {
            this.module = module;
            this.assembly = assembly;
            this.snapshots = snapshots;
            this.sharedCache = sharedCache;
            members = sharedCache == null ? new Dictionary<Type, Dictionary<int, MemberInfo>>() : null;
        }

        internal void Write(BinaryWriter writer, LifeAnalysisArtifact artifact)
        {
            LifeAnalysisResult result = artifact.Result;
            writer.Write(result.Unreadable); writer.Write(result.Limited); writer.Write(result.Retirement);
            writer.Write(result.Regeneration);
            writer.Write(result.Supplies.Length);
            foreach (RegenerationSupplySite site in result.Supplies)
            {
                Member(writer, site.Caller); Member(writer, site.Factory); writer.Write(site.Occurrence);
                writer.Write(site.SourceIndex); writer.Write(site.SourceLocal);
            }
            writer.Write(artifact.Inputs.Count);
            foreach (var input in artifact.Inputs)
            {
                Member(writer, input.Key);
                WriteBody(writer, input.Key, input.Value);
                writer.Write(input.Value.Locals.Length);
                foreach (Type local in input.Value.Locals)
                {
                    if (!local.IsFunctionPointer) { Type(writer, local); continue; }
                    Track(local);
                    writer.Write((byte)6);
                    writer.Write(FunctionPointerShape(local));
                }
            }
            writer.Write(result.Methods.Length);
            foreach (MethodInfo method in result.Methods) Member(writer, method);
            writer.Write(result.Dependencies.Length);
            foreach (LifeDependency dependency in result.Dependencies)
            { Fields(writer, dependency.Fields.ToArray()); Paths(writer, dependency.Receivers); }
            writer.Write(result.Sites.Length);
            foreach (LifeExecutionSite site in result.Sites)
            {
                Member(writer, site.Method); Member(writer, site.Operation); writer.Write(site.Occurrence);
                writer.Write(site.ReceiverArgument); Fields(writer, site.ReceiverFields); Paths(writer, site.Receivers);
                writer.Write(site.Indexed); writer.Write(site.StateOwned);
            }
            writer.Write(result.Deferred.Length);
            foreach (LifeDeferredSite site in result.Deferred)
            {
                Member(writer, site.Method); Member(writer, site.Operation); writer.Write(site.Occurrence);
                writer.Write(site.DelegateArgument); writer.Write(site.Owner.Index); writer.Write(site.Owner.Local);
                Type(writer, site.Owner.Type); Fields(writer, site.Owner.Fields);
            }
            writer.Write(result.Reconstruction);
            writer.Write(result.Availability.Length);
            foreach (var entry in result.Availability) { Member(writer, entry.Key); writer.Write(entry.Value); }
        }
        internal LifeAnalysisArtifact Read(BinaryReader reader)
        {
            var result = new LifeAnalysisResult { Unreadable = reader.ReadInt32(), Limited = reader.ReadInt32(), Retirement = reader.ReadInt32(), Regeneration = reader.ReadInt32(),
                FromCache = true };
            result.Supplies = ReadArray<RegenerationSupplySite>(reader, 1024);
            for (int i = 0; i < result.Supplies.Length; i++)
                result.Supplies[i] = new RegenerationSupplySite { Caller = (MethodInfo)Member(reader), Factory = (MethodInfo)Member(reader),
                    Occurrence = reader.ReadInt32(), SourceIndex = reader.ReadInt32(), SourceLocal = reader.ReadBoolean() };
            int count = Count(reader, 65536);
            var inputs = new Dictionary<MethodInfo, LifeMethodSnapshot>(count);
            for (int i = 0; i < count; i++)
            {
                MethodInfo method = (MethodInfo)Member(reader);
                byte[] body = ReadBody(reader, method);
                var locals = ReadArray<Type>(reader, 65536);
                for (int n = 0; n < locals.Length; n++) locals[n] = Type(reader, method, n);
                inputs.Add(method, snapshots?.ReuseOrCreate(method, body, locals) ?? new LifeMethodSnapshot(body, locals));
            }
            result.Methods = ReadArray<MethodInfo>(reader, 65536);
            for (int i = 0; i < result.Methods.Length; i++) result.Methods[i] = (MethodInfo)Member(reader);
            result.Dependencies = ReadArray<LifeDependency>(reader, 262144);
            for (int i = 0; i < result.Dependencies.Length; i++) result.Dependencies[i] = new LifeDependency(Fields(reader), Paths(reader));
            LifeIlReader il = null;
            result.Sites = ReadArray<LifeExecutionSite>(reader, 8192);
            for (int i = 0; i < result.Sites.Length; i++)
            {
                var site = new LifeExecutionSite { Method = (MethodInfo)Member(reader), Operation = Member(reader),
                    Occurrence = reader.ReadInt32(), ReceiverArgument = reader.ReadInt32(), ReceiverFields = Fields(reader),
                    Receivers = Paths(reader), Indexed = reader.ReadBoolean(), StateOwned = reader.ReadBoolean() };
                site.OriginalCode = (il ??= SiteReader(inputs)).Read(site.Method) ?? throw new InvalidDataException();
                result.Sites[i] = site;
            }
            result.Deferred = ReadArray<LifeDeferredSite>(reader, 8192);
            for (int i = 0; i < result.Deferred.Length; i++)
            {
                var site = new LifeDeferredSite { Method = (MethodInfo)Member(reader), Operation = Member(reader),
                    Occurrence = reader.ReadInt32(), DelegateArgument = reader.ReadInt32(),
                    Owner = new LifeValueSource { Index = reader.ReadInt32(), Local = reader.ReadBoolean(), Type = Type(reader), Fields = Fields(reader) } };
                site.OriginalCode = (il ??= SiteReader(inputs)).Read(site.Method) ?? throw new InvalidDataException();
                result.Deferred[i] = site;
            }
            result.Reconstruction = reader.ReadBoolean();
            result.Availability = ReadArray<KeyValuePair<MethodInfo, bool>>(reader, 8192);
            for (int i = 0; i < result.Availability.Length; i++)
                result.Availability[i] = new KeyValuePair<MethodInfo, bool>((MethodInfo)Member(reader), reader.ReadBoolean());
            return new LifeAnalysisArtifact(result, inputs);
        }

        private static LifeIlReader SiteReader(Dictionary<MethodInfo, LifeMethodSnapshot> inputs) =>
            new LifeIlReader(method => inputs.TryGetValue(method, out var input) ? input.Body : null,
                method => inputs.TryGetValue(method, out var input) ? input.Locals : System.Type.EmptyTypes,
                method => inputs.TryGetValue(method, out var input) ? input.Code(method) : null);

        private static T[] ReadArray<T>(BinaryReader reader, int maximum)
        {
            int length = Count(reader, maximum);
            return length == 0 ? Array.Empty<T>() : new T[length];
        }

        private void WriteBody(BinaryWriter writer, MethodInfo method, LifeMethodSnapshot snapshot)
        {
            byte[] body = snapshot.Body;
            if (body is { Length: >= MinimumFileBodyBytes })
            {
                if (!bodyProofs.TryGetValue(snapshot, out BodyProof proof))
                    proof = bodyProofs.GetValue(snapshot, input => new BodyProof(method, FileBodyDigest(method, input.Body)));
                if (proof.Method == method && proof.Digest != null)
                {
                    writer.Write(FileBody);
                    writer.Write(body.Length);
                    writer.Write(proof.Digest);
                    return;
                }
            }
            writer.Write(body?.Length ?? -1);
            if (body != null) writer.Write(body);
        }
        private LifeCodecCache.FileBodyEntry GetFileBodyEntry(MethodInfo method)
        {
            if (sharedCache != null && sharedCache.FileBodies.TryGetValue(method, out LifeCodecCache.FileBodyEntry cached))
                return cached;
            fileBodies ??= new LifeIlReader();
            byte[] original = fileBodies.ReadFileBody(method);
            byte[] digest = original != null ? SHA256.HashData(original) : null;
            var entry = new LifeCodecCache.FileBodyEntry(original, digest);
            sharedCache?.FileBodies.TryAdd(method, entry);
            return entry;
        }
        private byte[] FileBodyDigest(MethodInfo method, byte[] captured)
        {
            try
            {
                LifeCodecCache.FileBodyEntry entry = GetFileBodyEntry(method);
                return entry.Body != null && captured.AsSpan().SequenceEqual(entry.Body) ? entry.Digest : null;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is BadImageFormatException)
            {
                return null;
            }
        }
        private byte[] ReadBody(BinaryReader reader, MethodInfo method)
        {
            int length = reader.ReadInt32();
            if (length == FileBody)
            {
                length = reader.ReadInt32();
                if (length < MinimumFileBodyBytes) throw new InvalidDataException();
                Span<byte> expected = stackalloc byte[32];
                reader.BaseStream.ReadExactly(expected);
                LifeCodecCache.FileBodyEntry entry = GetFileBodyEntry(method);
                if (entry.Body?.Length != length || entry.Digest == null || !expected.SequenceEqual(entry.Digest))
                    throw new InvalidDataException();
                return entry.Body;
            }
            if (length < -1 || length > reader.BaseStream.Length - reader.BaseStream.Position) throw new InvalidDataException();
            if (length == -1) return null;
            byte[] body = reader.ReadBytes(length);
            if (body.Length != length) throw new EndOfStreamException();
            return body;
        }
        private void Track(Type type)
        {
            if (type.IsFunctionPointer)
            {
                Track(type.GetFunctionPointerReturnType());
                foreach (Type argument in type.GetFunctionPointerParameterTypes()) Track(argument);
                foreach (Type convention in type.GetFunctionPointerCallingConventions()) Track(convention);
                return;
            }
            Modules.Add(type.Module);
            if (type.HasElementType) Track(type.GetElementType());
            if (type.IsGenericType) foreach (Type argument in type.GetGenericArguments()) Track(argument);
        }
        private void Type(BinaryWriter writer, Type type)
        {
            if (type == null) throw new InvalidDataException();
            writtenTypes ??= new();
            if (writtenTypes.TryGetValue(type, out int index))
            {
                writer.Write((byte)0);
                writer.Write7BitEncodedInt(index);
                return;
            }
            Track(type);
            if (type.IsGenericParameter)
            {
                writer.Write((byte)1);
                MemberInfo owner = (MemberInfo)type.DeclaringMethod ?? type.DeclaringType;
                WriteModule(writer, owner.Module); writer.Write(owner.MetadataToken);
                writer.Write(type.GenericParameterPosition);
            }
            else if (type.ContainsGenericParameters && type.IsConstructedGenericType)
            {
                writer.Write((byte)2); Type(writer, type.GetGenericTypeDefinition());
                Type[] arguments = type.GetGenericArguments(); writer.Write(arguments.Length);
                foreach (Type argument in arguments) Type(writer, argument);
            }
            else if (type.ContainsGenericParameters && type.HasElementType)
            {
                writer.Write(type.IsByRef ? (byte)3 : type.IsPointer ? (byte)4 : (byte)5);
                if (type.IsArray) { writer.Write(type.IsSZArray); writer.Write(type.GetArrayRank()); }
                Type(writer, type.GetElementType());
            }
            else
            {
                string name = type.AssemblyQualifiedName ?? throw new InvalidDataException();
                writer.Write((byte)0);
                writer.Write7BitEncodedInt(writtenTypes.Count);
                writer.Write(name);
                writtenTypes.Add(type, writtenTypes.Count);
            }
        }
        private Type Type(BinaryReader reader, MethodInfo localOwner = null, int localIndex = -1)
        {
            byte kind = reader.ReadByte();
            if (kind == 6)
            {
                string expected = reader.ReadString();
                var locals = localOwner == null ? null : NativeRuntime.SourceBody(localOwner)?.LocalVariables;
                if (locals == null || (uint)localIndex >= (uint)locals.Count) throw new InvalidDataException();
                Type localType = locals[localIndex].LocalType;
                if (!localType.IsFunctionPointer || FunctionPointerShape(localType) != expected) throw new InvalidDataException();
                return localType;
            }
            if (kind == 1)
            {
                Module owner = ReadModule(reader);
                int token = reader.ReadInt32(), position = reader.ReadInt32();
                MemberInfo declaration = owner.ResolveMember(token);
                Type[] arguments = declaration is MethodInfo method ? method.GetGenericArguments()
                    : declaration is Type ownerType ? ownerType.GetGenericArguments() : throw new InvalidDataException();
                if ((uint)position >= (uint)arguments.Length) throw new InvalidDataException();
                return arguments[position];
            }
            if (kind == 2)
            {
                Type definition = Type(reader);
                var arguments = ReadArray<Type>(reader, 32);
                for (int i = 0; i < arguments.Length; i++) arguments[i] = Type(reader);
                return definition.MakeGenericType(arguments);
            }
            if (kind == 3) return Type(reader).MakeByRefType();
            if (kind == 4) return Type(reader).MakePointerType();
            if (kind == 5)
            {
                bool vector = reader.ReadBoolean(); int rank = reader.ReadInt32();
                Type element = Type(reader);
                if (rank < 1 || rank > 32 || vector && rank != 1) throw new InvalidDataException();
                return vector ? element.MakeArrayType() : element.MakeArrayType(rank);
            }
            if (kind != 0) throw new InvalidDataException();
            int index = reader.Read7BitEncodedInt();
            readTypes ??= new();
            if ((uint)index > (uint)readTypes.Count) throw new InvalidDataException();
            if (index < readTypes.Count) return readTypes[index];
            string typeName = reader.ReadString();
            Type type;
            if (sharedCache != null)
            {
                if (!sharedCache.Types.TryGetValue(typeName, out type))
                {
                    type = System.Type.GetType(typeName, identity => assembly(identity.FullName), null, true);
                    sharedCache.Types.TryAdd(typeName, type);
                }
            }
            else
            {
                type = System.Type.GetType(typeName, identity => assembly(identity.FullName), null, true);
            }
            readTypes.Add(type);
            return type;
        }
        private void WriteModule(BinaryWriter writer, Module value)
        {
            writtenModules ??= new();
            if (writtenModules.TryGetValue(value, out int index))
            {
                writer.Write7BitEncodedInt(index);
                return;
            }
            writer.Write7BitEncodedInt(writtenModules.Count);
            Span<byte> id = stackalloc byte[16];
            value.ModuleVersionId.TryWriteBytes(id);
            writer.Write(id);
            writtenModules.Add(value, writtenModules.Count);
            Modules.Add(value);
        }
        private Module ReadModule(BinaryReader reader)
        {
            int index = reader.Read7BitEncodedInt();
            readModules ??= new();
            if ((uint)index > (uint)readModules.Count) throw new InvalidDataException();
            if (index < readModules.Count) return readModules[index];
            Span<byte> id = stackalloc byte[16];
            reader.BaseStream.ReadExactly(id);
            Module value = module(new Guid(id)) ?? throw new InvalidDataException();
            readModules.Add(value);
            return value;
        }
        private static string FunctionPointerShape(Type type)
        {
            if (!type.IsFunctionPointer) return type.HasElementType
                ? type.ToString() + ":" + FunctionPointerShape(type.GetElementType()) : type.AssemblyQualifiedName;
            return type.IsUnmanagedFunctionPointer + ":" + string.Join(";", type.GetFunctionPointerCallingConventions().Select(FunctionPointerShape))
                + "(" + string.Join(";", type.GetFunctionPointerParameterTypes().Select(FunctionPointerShape)) + ")->"
                + FunctionPointerShape(type.GetFunctionPointerReturnType());
        }
        private void Member(BinaryWriter writer, MemberInfo member)
        {
            WriteModule(writer, member.Module); writer.Write(member.MetadataToken);
            Type(writer, member.DeclaringType);
            if (member is MethodInfo method && method.IsGenericMethod && !method.IsGenericMethodDefinition)
            {
                Type[] arguments = method.GetGenericArguments(); writer.Write(arguments.Length);
                foreach (Type argument in arguments) Type(writer, argument);
            }
            else writer.Write(0);
        }
        private MemberInfo Member(BinaryReader reader)
        {
            Module resolved = ReadModule(reader); int token = reader.ReadInt32(); Type declaring = Type(reader);
            int count = Count(reader, 32);
            Type[] arguments = count == 0 ? System.Type.EmptyTypes : new Type[count];
            for (int i = 0; i < arguments.Length; i++) arguments[i] = Type(reader);
            if (declaring.Module != resolved) throw new InvalidDataException();
            Dictionary<int, MemberInfo> declared;
            if (sharedCache != null)
            {
                declared = sharedCache.Members.GetOrAdd(declaring, static key =>
                {
                    var map = new Dictionary<int, MemberInfo>();
                    foreach (MemberInfo member in key.GetMembers(Members))
                        map.TryAdd(member.MetadataToken, member);
                    return map;
                });
            }
            else if (!members.TryGetValue(declaring, out declared))
            {
                declared = new Dictionary<int, MemberInfo>();
                foreach (MemberInfo member in declaring.GetMembers(Members))
                    if (!declared.ContainsKey(member.MetadataToken)) declared.Add(member.MetadataToken, member);
                members.Add(declaring, declared);
            }
            if (!declared.TryGetValue(token, out MemberInfo resolvedMember)) throw new InvalidDataException();
            return arguments.Length > 0 ? ((MethodInfo)resolvedMember).MakeGenericMethod(arguments) : resolvedMember;
        }
        private void Fields(BinaryWriter writer, FieldInfo[] fields)
        { writer.Write(fields.Length); foreach (FieldInfo field in fields) Member(writer, field); }
        private FieldInfo[] Fields(BinaryReader reader)
        {
            var fields = ReadArray<FieldInfo>(reader, 64);
            for (int i = 0; i < fields.Length; i++) fields[i] = (FieldInfo)Member(reader);
            return fields;
        }
        private void Paths(BinaryWriter writer, LifeObjectPath[] paths)
        { writer.Write(paths.Length); foreach (LifeObjectPath path in paths) Path(writer, path); }
        private LifeObjectPath[] Paths(BinaryReader reader)
        {
            var paths = ReadArray<LifeObjectPath>(reader, 4096);
            for (int i = 0; i < paths.Length; i++) paths[i] = Path(reader, 0);
            return paths;
        }
        private void Path(BinaryWriter writer, LifeObjectPath path)
        {
            if (path == LifeObjectPath.Recursive) writer.Write((byte)4);
            else if (path.Root == null) writer.Write((byte)0);
            else if (path.Root is FieldInfo field) { writer.Write((byte)1); Member(writer, field); }
            else if (path.Root is Tuple<MethodInfo, int> argument)
            { writer.Write((byte)2); Member(writer, argument.Item1); writer.Write(argument.Item2); }
            else if (path.Root is Tuple<MethodInfo, LifeObjectPath> indexed)
            { writer.Write((byte)3); Member(writer, indexed.Item1); Path(writer, indexed.Item2); }
            else if (path.Root is LifeClosureAllocation allocation)
            { writer.Write((byte)5); Member(writer, allocation.Method); writer.Write(allocation.Instruction); }
            else throw new InvalidDataException();
            Fields(writer, path.Fields);
        }
        private LifeObjectPath Path(BinaryReader reader, int depth)
        {
            if (depth >= 256) throw new InvalidDataException();
            object root;
            switch (reader.ReadByte())
            {
                case 0: root = null; break;
                case 1: root = (FieldInfo)Member(reader); break;
                case 2: root = Tuple.Create((MethodInfo)Member(reader), reader.ReadInt32()); break;
                case 3: root = Tuple.Create((MethodInfo)Member(reader), Path(reader, depth + 1)); break;
                case 4: Fields(reader); return LifeObjectPath.Recursive;
                case 5: root = new LifeClosureAllocation((MethodInfo)Member(reader), reader.ReadInt32()); break;
                default: throw new InvalidDataException();
            }
            LifeObjectPath result = LifeObjectPath.Symbol(root);
            foreach (FieldInfo field in Fields(reader)) result = result.Append(field);
            return result;
        }
        internal static int Count(BinaryReader reader, int maximum)
        { int count = reader.ReadInt32(); if (count < 0 || count > maximum) throw new InvalidDataException(); return count; }
    }
}
