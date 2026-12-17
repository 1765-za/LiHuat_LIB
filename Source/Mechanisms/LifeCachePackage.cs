using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeCachePackage
    {
        internal const int MaximumPayload = 8 * 1024 * 1024;
        private const long Magic = 0x314843414354494C;
        private const int Published = 0x5A17CACE;
        private const int MaximumKeyBytes = 64 * 1024;
        private const int AppendBufferBytes = 256 * 1024;
        private readonly object gate = new object();
        private readonly Dictionary<string, Entry> index = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly LifeCacheOwner owner;
        private readonly string revision;
        private string staging;
        private bool initialized;
        private int fileRevision;
        private long validEnd, knownLength, staleBytes;
        private int reservations;
        internal readonly string Path;
        internal string OwnerId => owner.Id;
        internal bool Used { get; private set; }

        private readonly struct Entry
        {
            internal readonly long Offset;
            internal readonly int Length, FrameLength;
            internal Entry(long offset, int length, int frameLength) { Offset = offset; Length = length; FrameLength = frameLength; }
        }

        internal readonly struct Frame
        {
            internal readonly string Key;
            internal readonly byte[] KeyBytes, Payload;
            internal Frame(string key, byte[] payload)
            {
                if (payload.Length > MaximumPayload) throw new InvalidDataException("Cache payload is too large.");
                Key = key;
                KeyBytes = Encoding.UTF8.GetBytes(key);
                if (KeyBytes.Length > MaximumKeyBytes) throw new InvalidDataException("Cache key is too large.");
                Payload = payload;
            }
        }

        internal sealed class ReadBatch : IDisposable
        {
            private LifeCachePackage package;
            private FileStream stream;
            private string path;
            private int revision;

            // A batch consumes each slice before opening the next one on the same stream.
            internal FileStream Open(LifeCachePackage owner)
            {
                if (stream == null || package != owner || path != owner.WorkingPath || revision != owner.fileRevision)
                {
                    Dispose();
                    stream = owner.OpenReader();
                    package = owner;
                    path = owner.WorkingPath;
                    revision = owner.fileRevision;
                }
                return stream;
            }

            public void Dispose()
            {
                FileStream reader = stream;
                stream = null;
                package = null;
                path = null;
                reader?.Dispose();
            }
        }

        internal sealed class WriteBatch : IDisposable
        {
            internal static Action<LifeCachePackage> BeforeFlushForTest { get; set; }
            private LifeCachePackage package;
            internal BinaryWriter Writer;
            private readonly List<LifePreparedCacheWrite> staged = new();
            private readonly Dictionary<string, long> latestStagedOffset = new(StringComparer.Ordinal);

            internal void Enter(LifeCachePackage owner)
            {
                if (package == owner) return;
                if (staged.Count > 0)
                    throw new InvalidOperationException("Cannot switch cache package with uncommitted staged writes.");
                Dispose();
                if (!Monitor.TryEnter(owner.gate)) throw Busy();
                package = owner;
            }

            internal bool HasNewerStaged(string key, long offset)
                => latestStagedOffset.TryGetValue(key, out long latest) && latest > offset;

            internal void AddStaged(LifePreparedCacheWrite write)
            {
                staged.Add(write);
                if (!latestStagedOffset.TryGetValue(write.Key, out long latest) || write.Offset > latest)
                    latestStagedOffset[write.Key] = write.Offset;
            }

            internal void CommitPackage()
            {
                LifeCachePackage owner = package;
                BinaryWriter writer = Writer;
                package = null;
                Writer = null;
                try
                {
                    if (owner != null && staged.Count > 0) BeforeFlushForTest?.Invoke(owner);
                    if (writer != null)
                    {
                        writer.Flush();
                        writer.Dispose();
                        writer = null;
                    }
                    if (owner != null && staged.Count > 0) owner.ApplyStaged(staged);
                }
                catch
                {
                    if (writer != null)
                    {
                        try { writer.Dispose(); }
                        catch { }
                    }
                    throw;
                }
                finally
                {
                    staged.Clear();
                    latestStagedOffset.Clear();
                    if (owner != null) Monitor.Exit(owner.gate);
                }
            }

            public void Dispose()
            {
                LifeCachePackage owner = package;
                BinaryWriter writer = Writer;
                package = null;
                Writer = null;
                staged.Clear();
                latestStagedOffset.Clear();
                try { writer?.Dispose(); }
                finally { if (owner != null) Monitor.Exit(owner.gate); }
            }
        }

        internal LifeCachePackage(string directory, LifeCacheOwner owner, string context)
        { this.owner = owner; revision = owner.Revision + "\n" + context; Path = System.IO.Path.Combine(directory, owner.FileName); }

        private string WorkingPath => staging ?? Path;
        private static IOException Busy() => new IOException("Cache package is being prepared.", unchecked((int)0x80070020));

        private FileStream OpenReader() => new FileStream(WorkingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        internal Stream Open(string key, ReadBatch batch = null)
        {
            lock (gate)
            {
                Initialize();
                if (!index.TryGetValue(key, out Entry entry)) return null;
                FileStream stream = batch == null ? OpenReader() : batch.Open(this);
                try { return new LifeCacheSlice(stream, entry.Offset, entry.Length, leaveOpen: batch != null); }
                catch
                {
                    if (batch == null) stream.Dispose();
                    else batch.Dispose();
                    throw;
                }
            }
        }

        internal void Accept() => Used = true;

        internal LifePreparedCacheWrite[] Prepare(IReadOnlyList<Frame> frames)
        {
            var writes = new LifePreparedCacheWrite[frames.Count];
            lock (gate)
            {
                Initialize();
                if (reservations == 0 && staleBytes >= 4 * 1024 * 1024 && staleBytes >= validEnd / 2) Compact();
                bool create = validEnd == 0;
                if (create)
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
                    if (staging != null) File.Delete(staging);
                    staging = Path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
                }
                int bufferBytes = Math.Clamp(frames.Sum(frame => 12 + frame.KeyBytes.Length + frame.Payload.Length), 4096, AppendBufferBytes);
                long start, end;
                using (var content = new BinaryWriter(new FileStream(WorkingPath, create ? FileMode.CreateNew : FileMode.Open,
                    FileAccess.ReadWrite, FileShare.Read, bufferBytes)))
                {
                    Stream stream = content.BaseStream;
                    if (create) WriteHeader(content);
                    else
                    {
                        if (stream.Length != knownLength) ReadIndex(stream);
                        if (stream.Length != validEnd) stream.SetLength(validEnd);
                        stream.Position = validEnd;
                    }
                    start = end = stream.Position;
                    for (int i = 0; i < frames.Count; i++)
                    {
                        Frame frame = frames[i];
                        content.Write(frame.KeyBytes.Length);
                        content.Write(frame.Payload.Length);
                        content.Write(frame.KeyBytes);
                        long offset = stream.Position;
                        content.Write(frame.Payload);
                        content.Write(0);
                        int length = checked((int)(stream.Position - end));
                        end = stream.Position;
                        writes[i] = new LifePreparedCacheWrite(this, frame.Key, offset, frame.Payload.Length, length);
                    }
                }
                // Report a prepared batch only after the stream has flushed every uncommitted frame.
                knownLength = validEnd = end;
                staleBytes += end - start;
                Interlocked.Add(ref reservations, writes.Length);
            }
            return writes;
        }

        internal void Commit(LifePreparedCacheWrite write, WriteBatch batch)
        {
            using var single = batch == null ? new WriteBatch() : null;
            WriteBatch target = batch ?? single;
            StageCommit(write, target);
            if (single != null) single.CommitPackage();
        }

        private void StageCommit(LifePreparedCacheWrite write, WriteBatch batch)
        {
            batch.Enter(this);
            try
            {
                bool replaced = index.TryGetValue(write.Key, out Entry previous);
                if (replaced && previous.Offset > write.Offset) return;
                if (batch.HasNewerStaged(write.Key, write.Offset)) return;
                if (staging != null)
                {
                    if (File.Exists(Path)) File.Replace(staging, Path, null);
                    else File.Move(staging, Path);
                    staging = null;
                }
                BinaryWriter writer = batch.Writer ??= new BinaryWriter(new FileStream(Path, FileMode.Open, FileAccess.Write, FileShare.Read));
                writer.BaseStream.Position = write.Offset + write.Length;
                writer.Write(Published);
                batch.AddStaged(write);
            }
            catch { batch.Dispose(); throw; }
        }

        private void ApplyStaged(List<LifePreparedCacheWrite> staged)
        {
            for (int i = 0; i < staged.Count; i++)
            {
                LifePreparedCacheWrite write = staged[i];
                bool replaced = index.TryGetValue(write.Key, out Entry previous);
                if (replaced && previous.Offset > write.Offset) continue;
                if (replaced) staleBytes += previous.FrameLength;
                index[write.Key] = new Entry(write.Offset, write.Length, write.FrameLength);
                staleBytes -= write.FrameLength;
                Used = true;
            }
        }

        internal void Release() => Interlocked.Decrement(ref reservations);

        private void Initialize()
        {
            if (initialized) return;
            fileRevision++;
            if (File.Exists(Path))
            {
                using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                ReadIndex(stream);
            }
            initialized = true;
        }

        private void ReadIndex(Stream stream)
        {
            fileRevision++;
            index.Clear(); staleBytes = validEnd = 0; knownLength = stream.Length;
            stream.Position = 0;
            using var reader = new BinaryReader(stream, Encoding.UTF8, true);
            try
            {
                if (reader.ReadInt64() != Magic || ReadString(reader) != owner.Id || ReadString(reader) != revision) return;
                validEnd = stream.Position;
                while (knownLength - stream.Position >= 12)
                {
                    long start = stream.Position;
                    int keyLength = reader.ReadInt32(), length = reader.ReadInt32();
                    if (keyLength <= 0 || keyLength > MaximumKeyBytes || length < 0 || length > MaximumPayload
                        || knownLength - stream.Position < keyLength + (long)length + 4) break;
                    string key = Encoding.UTF8.GetString(reader.ReadBytes(keyLength));
                    long offset = stream.Position;
                    stream.Position += length;
                    int marker = reader.ReadInt32();
                    if (marker != 0 && marker != Published) break;
                    int frameLength = checked((int)(stream.Position - start));
                    if (marker == Published)
                    {
                        if (index.TryGetValue(key, out Entry old)) staleBytes += old.FrameLength;
                        index[key] = new Entry(offset, length, frameLength);
                    }
                    else staleBytes += frameLength;
                    validEnd = stream.Position;
                }
            }
            catch (EndOfStreamException) { }
            catch (InvalidDataException) { }
        }

        private void WriteHeader(BinaryWriter writer)
        { writer.Write(Magic); WriteString(writer, owner.Id); WriteString(writer, revision); }

        private static void WriteString(BinaryWriter writer, string value)
        { byte[] bytes = Encoding.UTF8.GetBytes(value); writer.Write(bytes.Length); writer.Write(bytes); }

        private static string ReadString(BinaryReader reader)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > MaximumKeyBytes || reader.BaseStream.Length - reader.BaseStream.Position < count) throw new InvalidDataException();
            return Encoding.UTF8.GetString(reader.ReadBytes(count));
        }

        internal static string ReadOwner(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream);
            return reader.ReadInt64() == Magic ? ReadString(reader) : null;
        }

        internal void Maintain()
        {
            lock (gate)
            {
                if (reservations != 0) return;
                if (staging != null && index.Count == 0)
                { File.Delete(staging); staging = null; validEnd = knownLength = staleBytes = 0; }
                else if (staleBytes > 0 || knownLength > validEnd) Compact();
                if (Used && File.Exists(Path)) File.SetLastWriteTimeUtc(Path, DateTime.UtcNow);
                index.Clear(); index.TrimExcess();
                initialized = false; validEnd = knownLength = staleBytes = 0;
            }
        }

        private void Compact()
        {
            if (reservations != 0 || validEnd == 0) return;
            string temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var next = new Dictionary<string, Entry>(StringComparer.Ordinal);
                using (var source = new FileStream(WorkingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.Read, AppendBufferBytes))
                using (var writer = new BinaryWriter(target))
                {
                    WriteHeader(writer);
                    foreach (var item in index.OrderBy(e => e.Value.Offset))
                    {
                        byte[] key = Encoding.UTF8.GetBytes(item.Key);
                        writer.Write(key.Length); writer.Write(item.Value.Length); writer.Write(key);
                        long offset = target.Position;
                        source.Position = item.Value.Offset;
                        Copy(source, target, item.Value.Length);
                        writer.Write(Published);
                        next.Add(item.Key, new Entry(offset, item.Value.Length, item.Value.FrameLength));
                    }
                    writer.Flush();
                }
                if (File.Exists(WorkingPath)) File.Replace(temporary, WorkingPath, null);
                else File.Move(temporary, WorkingPath);
                fileRevision++;
                index.Clear(); foreach (var item in next) index.Add(item.Key, item.Value);
                knownLength = validEnd = new FileInfo(WorkingPath).Length; staleBytes = 0;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static void Copy(Stream source, Stream destination, int length)
        {
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Min(65536, Math.Max(1, length)));
            try
            {
                while (length > 0)
                {
                    int count = Math.Min(buffer.Length, length);
                    source.ReadExactly(buffer.AsSpan(0, count)); destination.Write(buffer, 0, count); length -= count;
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        }
    }
}
