using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeAnalysisDiskCache
    {
        private const int Format = 11;
        private const byte TrustedModuleFlag = 0x80;
        private const byte PlatformModuleMask = 0x3F;
        private const int MaximumBytes = 8 * 1024 * 1024;
        private static readonly Module[] platformModules = { typeof(Verse.Pawn).Module, typeof(UnityEngine.Mathf).Module };
        private static readonly Lazy<string> platformPolicy = new(() => string.Join(":", platformModules
            .Select(module => LifeAnalysisPlatformImage.Fingerprint(module.FullyQualifiedName))
            .Append(FileHash(typeof(HarmonyLib.Harmony).Module))));

        private sealed class Bindings
        {
            internal readonly Dictionary<Guid, Module> Modules = new();
            internal readonly Dictionary<string, Assembly> Assemblies = new(StringComparer.Ordinal);
        }

        private readonly LifeCacheStorage storage;
        private readonly ConcurrentDictionary<Guid, Module> modules = new ConcurrentDictionary<Guid, Module>();
        private readonly ConcurrentDictionary<string, Assembly> assemblies = new ConcurrentDictionary<string, Assembly>();
        private readonly ConcurrentDictionary<Module, Lazy<string>> hashes = new ConcurrentDictionary<Module, Lazy<string>>();
        private readonly string analyzer = typeof(LifeAnalysisDiskCache).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "LifeAnalysisPolicy").Value + ":" + LifePlatformAssemblies.PolicyKey
            + ":" + platformPolicy.Value + (LibraryMod.ActiveAnalysisCacheRevision == 0
                ? "" : ":" + LibraryMod.ActiveAnalysisCacheRevision.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + (LibraryMod.UseDualNative ? ":dual-native" : "");
        private readonly LifeAnalysisSnapshots snapshots;
        private readonly LifeCodecCache codecCache = new();
        private readonly Func<Guid, Module> resolveModule;
        private readonly Func<string, Assembly> resolveAssembly;
        private int hits, misses, invalid, writes, failures;
        private string lastFailure;
        public int Hits => Volatile.Read(ref hits);
        public int Misses => Volatile.Read(ref misses);
        public int Invalid => Volatile.Read(ref invalid);
        public int Writes => Volatile.Read(ref writes);
        public int Failures => Volatile.Read(ref failures);
        internal string LastFailure => Volatile.Read(ref lastFailure);
        private void Failed(string stage, Exception error)
        {
            Interlocked.Increment(ref failures);
            Volatile.Write(ref lastFailure, stage + ": " + error.GetType().Name + " 0x" + error.HResult.ToString("X8") + ": " + error.Message);
        }
        public LifeAnalysisDiskCache(string directory) : this(directory, null) { }
        internal LifeAnalysisDiskCache(string directory, LifeAnalysisSnapshots snapshots)
            : this(directory, snapshots, null) { }
        internal LifeAnalysisDiskCache(string directory, LifeAnalysisSnapshots snapshots, IEnumerable<LifeCacheOwner> owners)
        {
            storage = new LifeCacheStorage(directory, owners, analyzer + ":f" + Format);
            this.snapshots = snapshots;
            resolveModule = id => modules.GetValueOrDefault(id);
            resolveAssembly = name => assemblies.GetValueOrDefault(name);
            RegisterAssemblies();
        }
        internal Task MaintainAsync() => storage.MaintainAsync();
        internal int RemovedFiles => storage.Removed;
        internal long RemovedBytes => storage.RemovedBytes;
        internal int CleanupFailures => storage.CleanupFailures;
        public void RegisterAssemblies()
        {
            bool added = false;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic || assemblies.ContainsKey(assembly.FullName)) continue;
                assemblies.TryAdd(assembly.FullName, assembly);
                foreach (Module module in assembly.GetModules()) modules.TryAdd(module.ModuleVersionId, module);
                added = true;
            }
            if (added) codecCache.Clear();
        }
        internal void ClearDecodeCaches() => codecCache.Clear();
        private LifeAnalysisCodec Codec(Bindings bindings = null) => bindings == null
            ? new LifeAnalysisCodec(resolveModule, resolveAssembly, snapshots, codecCache) : ReboundCodec(bindings);
        private LifeAnalysisCodec ReboundCodec(Bindings bindings) => new LifeAnalysisCodec(
            id => bindings.Modules.TryGetValue(id, out Module rebound) ? rebound : resolveModule(id),
            name => bindings.Assemblies.TryGetValue(name, out Assembly rebound) ? rebound : resolveAssembly(name),
            snapshots);
        private string FileName(LifeAnalysisKey key) => storage.Package(key).Path;
        internal void Accept(LifeAnalysisKey key) => storage.Package(key).Accept();
        internal byte[] ReadPayload(LifeAnalysisKey key)
        {
            using Stream stream = storage.Package(key).Open(key.ToString());
            if (stream == null) return null;
            var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes); return bytes;
        }
        private string Hash(Module module) => hashes.GetOrAdd(module,
            m => new Lazy<string>(() =>
            {
                if (NativePePrescan.TryGetVerifiedSha256(m, out string prescanned)) return prescanned;
                string path = m.FullyQualifiedName;
                return Path.IsPathFullyQualified(path) && File.Exists(path) ? FileHash(m) : null;
            }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        private static string FileHash(Module module)
        {
            using (var stream = new FileStream(module.FullyQualifiedName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(stream));
        }
        private static string Hex(byte[] hash) => BitConverter.ToString(hash).Replace("-", string.Empty);
        public LifeAnalysisArtifact Load(LifeAnalysisKey key, LifeCachePackage.ReadBatch batch = null)
        {
            try
            {
                string name = key.ToString();
                using Stream stream = storage.Package(key).Open(name, batch);
                if (stream == null) { Interlocked.Increment(ref misses); return null; }
                long rawLength = stream.Length;
                if (rawLength < 32 || rawLength > MaximumBytes) throw new InvalidDataException();
                int length = (int)rawLength;
                byte[] rented = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    stream.ReadExactly(rented, 0, length);
                    LifeAnalysisArtifact result = ReadBuffer(name, rented, length);
                    Accept(key); Interlocked.Increment(ref hits); return result;
                }
                finally { ArrayPool<byte>.Shared.Return(rented); }
            }
            catch (Exception) { Interlocked.Increment(ref invalid); return null; }
        }
        internal LifeAnalysisArtifact Decode(LifeAnalysisKey key, byte[] encoded, bool fromCache)
        {
            try
            {
                if (encoded == null || encoded.Length < 32 || encoded.Length > MaximumBytes) throw new InvalidDataException();
                LifeAnalysisArtifact result = ReadBuffer(key.ToString(), encoded, encoded.Length);
                result.Result.FromCache = fromCache;
                return result;
            }
            catch (Exception) { Interlocked.Increment(ref invalid); return null; }
        }
        internal byte[] ReadPreparedPayload(LifeAnalysisKey key, LifeCachePackage.ReadBatch batch)
        {
            try
            {
                string name = key.ToString();
                using Stream stream = storage.Package(key).Open(name, batch);
                if (stream == null) return null;
                using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true);
                ReadHeader(name, reader);
                stream.Position = 0;
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                return bytes;
            }
            catch (Exception) { return null; }
        }
        private Bindings ReadHeader(string name, BinaryReader reader)
        {
            Stream stream = reader.BaseStream;
            if (stream.Length < 32 || stream.Length > MaximumBytes) throw new InvalidDataException();
            Span<byte> digest = stackalloc byte[32];
            stream.ReadExactly(digest);
            if (reader.ReadInt32() != Format || reader.ReadString() != analyzer || reader.ReadString() != name)
                throw new InvalidDataException();
            int count = LifeAnalysisCodec.Count(reader, 512);
            Bindings bindings = null;
            for (int i = 0; i < count; i++)
            {
                Guid id = Guid.ParseExact(reader.ReadString(), "N");
                byte flags = reader.ReadByte();
                if ((flags & ~(TrustedModuleFlag | PlatformModuleMask)) != 0) throw new InvalidDataException();
                int platform = flags & PlatformModuleMask;
                bool wasTrusted = (flags & TrustedModuleFlag) != 0;
                string identity = reader.ReadString();
                if (platform == 0)
                {
                    if (!modules.TryGetValue(id, out Module module) || Hash(module) != identity
                        || Core.InfrastructureAssemblies.ContainsUnobserved(module.Assembly) != wasTrusted)
                        throw new InvalidDataException();
                    continue;
                }
                if (wasTrusted || platform > platformModules.Length) throw new InvalidDataException();
                Module current = platformModules[platform - 1];
                if (id == current.ModuleVersionId && identity == current.Assembly.FullName) continue;
                if ((modules.TryGetValue(id, out Module existingModule) && existingModule != current)
                    || (assemblies.TryGetValue(identity, out Assembly existingAssembly) && existingAssembly != current.Assembly))
                    throw new InvalidDataException();
                var previous = new AssemblyName(identity);
                AssemblyName currentName = current.Assembly.GetName();
                if (previous.Name != currentName.Name || previous.CultureName != currentName.CultureName
                    || !previous.GetPublicKeyToken().AsSpan().SequenceEqual(currentName.GetPublicKeyToken()))
                    throw new InvalidDataException();
                bindings ??= new Bindings();
                bindings.Modules.Add(id, current);
                bindings.Assemblies.Add(identity, current.Assembly);
            }
            int trustCount = LifeAnalysisCodec.Count(reader, 256);
            for (int i = 0; i < trustCount; i++)
            {
                string assemblyName = reader.ReadString();
                bool wasTrusted = reader.ReadBoolean();
                if (!assemblies.TryGetValue(assemblyName, out Assembly observedAssembly)
                    || Core.InfrastructureAssemblies.ContainsUnobserved(observedAssembly) != wasTrusted)
                    throw new InvalidDataException();
            }
            return bindings;
        }
        private LifeAnalysisArtifact ReadBuffer(string name, byte[] buffer, int length)
        {
            Span<byte> actual = stackalloc byte[32];
            if (!SHA256.TryHashData(buffer.AsSpan(32, length - 32), actual, out int written)
                || written != 32 || !actual.SequenceEqual(buffer.AsSpan(0, 32)))
                throw new InvalidDataException();
            using var stream = new MemoryStream(buffer, 0, length, false);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true);
            Bindings bindings = ReadHeader(name, reader);
            LifeAnalysisArtifact result = Codec(bindings).Read(reader);
            if (result.Result.Unreadable < 0 || result.Result.Limited < 0 || stream.Position != length) throw new InvalidDataException();
            return result;
        }
        public byte[] Encode(LifeAnalysisKey key, LifeAnalysisArtifact result)
        {
            if (!result.Persistable) return null;
            try
            {
                var codec = Codec();
                using (var data = new MemoryStream())
                using (var content = new BinaryWriter(data))
                using (var header = new MemoryStream())
                using (var writer = new BinaryWriter(header))
                {
                    codec.Write(content, result); content.Flush();
                    codec.Modules.Add(key.Root.Module);
                    writer.Write(Format); writer.Write(analyzer); writer.Write(key.ToString());
                    writer.Write(codec.Modules.Count);
                    var coveredAssemblies = new HashSet<Assembly>();
                    foreach (Module module in codec.Modules.OrderBy(m => m.ModuleVersionId))
                    {
                        int platform = Array.IndexOf(platformModules, module) + 1;
                        string identity = platform == 0 ? Hash(module) : module.Assembly.FullName;
                        if (identity == null) return null;
                        bool wasTrusted = false;
                        if (platform == 0)
                        {
                            coveredAssemblies.Add(module.Assembly);
                            wasTrusted = result.TrustObservations != null
                                && result.TrustObservations.TryGetValue(module.Assembly, out bool observedTrust)
                                ? observedTrust : Core.InfrastructureAssemblies.ContainsUnobserved(module.Assembly);
                        }
                        byte flags = (byte)(platform | (wasTrusted ? TrustedModuleFlag : 0));
                        writer.Write(module.ModuleVersionId.ToString("N"));
                        writer.Write(flags);
                        writer.Write(identity);
                    }
                    List<(string Name, bool Trusted)> extraTrust = null;
                    if (result.TrustObservations != null)
                    {
                        foreach (var pair in result.TrustObservations)
                        {
                            Assembly observedAssembly = pair.Key;
                            if (observedAssembly == null || coveredAssemblies.Contains(observedAssembly)) continue;
                            if (!pair.Value && LifePlatformAssemblies.Contains(observedAssembly)) continue;
                            if (observedAssembly.IsDynamic) return null;
                            string fullName = observedAssembly.FullName;
                            if (string.IsNullOrEmpty(fullName)) return null;
                            (extraTrust ??= new List<(string Name, bool Trusted)>()).Add((fullName, pair.Value));
                        }
                    }
                    if (extraTrust == null || extraTrust.Count == 0) writer.Write(0);
                    else
                    {
                        extraTrust.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                        writer.Write(extraTrust.Count);
                        for (int i = 0; i < extraTrust.Count; i++)
                        {
                            writer.Write(extraTrust[i].Name);
                            writer.Write(extraTrust[i].Trusted);
                        }
                    }
                    writer.Flush();
                    long length = 32 + header.Length + data.Length;
                    if (length > MaximumBytes) return null;
                    var encoded = new byte[(int)length];
                    Buffer.BlockCopy(header.GetBuffer(), 0, encoded, 32, (int)header.Length);
                    Buffer.BlockCopy(data.GetBuffer(), 0, encoded, 32 + (int)header.Length, (int)data.Length);
                    SHA256.HashData(encoded.AsSpan(32), encoded.AsSpan(0, 32));
                    return encoded;
                }
            }
            catch (Exception error) { Failed("encode " + key, error); return null; }
        }
        internal LifeCachePackage Package(LifeAnalysisKey key) => storage.Package(key);
        internal LifePreparedCacheWrite PrepareWrite(LifeAnalysisKey key, byte[] bytes)
        {
            try
            {
                return Package(key).Prepare(new[] { new LifeCachePackage.Frame(key.ToString(), bytes) })[0];
            }
            catch (Exception error)
            {
                Failed("prepare " + key, error);
                return null;
            }
        }
        internal void PreparationFailed(LifeAnalysisKey key, Exception error) => Failed("prepare " + key, error);
        internal bool Commit(LifePreparedCacheWrite write, bool finalAttempt, LifeCachePackage.WriteBatch batch = null)
        {
            try { write.Commit(batch); Interlocked.Increment(ref writes); }
            catch (IOException error) when (!finalAttempt && Retryable(error)) { return false; }
            catch (Exception error) { Failed("commit", error); }
            write.Dispose(); return true;
        }
        internal bool TryCommitPackage(IReadOnlyList<LifePreparedCacheWrite> items, out Exception error)
        {
            error = null;
            if (items == null || items.Count == 0) return true;
            try
            {
                using (var batch = new LifeCachePackage.WriteBatch())
                {
                    for (int i = 0; i < items.Count; i++) items[i].Commit(batch);
                    batch.CommitPackage();
                }
                Interlocked.Add(ref writes, items.Count);
                return true;
            }
            catch (Exception failure)
            {
                error = failure;
                return false;
            }
        }
        internal void CommitFailed(Exception error) => Failed("commit", error);
        internal static bool Retryable(IOException error)
        {
            int code = error.HResult & 0xffff;
            return code == 32 || code == 33 || code == 1175;
        }
    }
}
