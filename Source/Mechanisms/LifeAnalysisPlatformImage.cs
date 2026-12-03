using System;
using System.Buffers.Binary;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace LihuatLib.Mechanisms
{
    internal static class LifeAnalysisPlatformImage
    {
        internal static string Fingerprint(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(stream, PEStreamOptions.PrefetchEntireImage | PEStreamOptions.LeaveOpen);
            MetadataReader metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly || (pe.PEHeaders.CorHeader.Flags & CorFlags.ILOnly) == 0
                || pe.PEHeaders.CorHeader.ManagedNativeHeaderDirectory.Size != 0 || metadata.DebugMetadataHeader != null)
                return Convert.ToHexString(SHA256.HashData(pe.GetEntireImage().GetContent().AsSpan()));

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            HashSections(pe, hash);
            HashMetadata(pe.GetMetadata().GetContent().AsSpan(), metadata, hash);
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        private static void HashSections(PEReader pe, IncrementalHash hash)
        {
            var headers = pe.PEHeaders;
            var image = pe.GetEntireImage().GetContent().AsSpan();
            Number(hash, (int)headers.CoffHeader.Machine);
            Number(hash, (int)headers.CorHeader.Flags);
            Number(hash, headers.CorHeader.EntryPointTokenOrRelativeVirtualAddress);
            foreach (SectionHeader section in headers.SectionHeaders)
            {
                // Win32 resources are outside the managed metadata and IL used by the analyzer.
                if (section.Name == ".rsrc") continue;
                int begin = section.PointerToRawData, end = begin + section.SizeOfRawData;
                int metadata = headers.MetadataStartOffset;
                Bytes(hash, Encoding.UTF8.GetBytes(section.Name));
                Number(hash, section.VirtualAddress);
                if (metadata >= begin && metadata < end)
                {
                    Bytes(hash, image.Slice(begin, metadata - begin));
                    metadata += headers.MetadataSize;
                    Bytes(hash, image.Slice(metadata, end - metadata));
                }
                else Bytes(hash, image.Slice(begin, end - begin));
            }
        }

        private static void HashMetadata(ReadOnlySpan<byte> raw, MetadataReader reader, IncrementalHash hash)
        {
            foreach (TableIndex table in Enum.GetValues<TableIndex>())
            {
                int count = reader.GetTableRowCount(table);
                if (count == 0 || table is TableIndex.Assembly or TableIndex.CustomAttribute) continue;
                Number(hash, (int)table);
                Bytes(hash, raw.Slice(reader.GetTableMetadataOffset(table), count * reader.GetTableRowSize(table)));
            }
            Heap(hash, raw, reader, HeapIndex.String);
            Heap(hash, raw, reader, HeapIndex.UserString);
            int guid = reader.GetHeapMetadataOffset(HeapIndex.Guid);
            int mvid = (MetadataTokens.GetHeapOffset(reader.GetModuleDefinition().Mvid) - 1) * 16;
            var guids = raw.Slice(guid, reader.GetHeapSize(HeapIndex.Guid));
            Bytes(hash, guids.Slice(0, mvid));
            Bytes(hash, guids.Slice(mvid + 16));

            AssemblyDefinition assembly = reader.GetAssemblyDefinition();
            Number(hash, MetadataTokens.GetHeapOffset(assembly.Name));
            Number(hash, MetadataTokens.GetHeapOffset(assembly.Culture));
            Number(hash, (int)assembly.Flags);
            Number(hash, (int)assembly.HashAlgorithm);
            Blob(hash, reader, assembly.PublicKey);
            foreach (CustomAttributeHandle handle in reader.CustomAttributes)
            {
                CustomAttribute attribute = reader.GetCustomAttribute(handle);
                Number(hash, MetadataTokens.GetToken(attribute.Parent));
                Number(hash, MetadataTokens.GetToken(attribute.Constructor));
                if (!BuildVersionAttribute(reader, attribute)) Blob(hash, reader, attribute.Value);
            }
            HashSignatures(reader, hash);
        }

        private static bool BuildVersionAttribute(MetadataReader reader, CustomAttribute attribute)
        {
            if (attribute.Parent.Kind != HandleKind.AssemblyDefinition || attribute.Constructor.Kind != HandleKind.MemberReference) return false;
            var reference = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (reference.Parent.Kind != HandleKind.TypeReference) return false;
            var type = reader.GetTypeReference((TypeReferenceHandle)reference.Parent);
            return reader.StringComparer.Equals(type.Namespace, "System.Reflection")
                && (reader.StringComparer.Equals(type.Name, "AssemblyFileVersionAttribute")
                    || reader.StringComparer.Equals(type.Name, "AssemblyInformationalVersionAttribute"));
        }

        private static void HashSignatures(MetadataReader reader, IncrementalHash hash)
        {
            foreach (var handle in reader.FieldDefinitions)
            {
                var field = reader.GetFieldDefinition(handle);
                Blob(hash, reader, field.Signature);
                Blob(hash, reader, field.GetMarshallingDescriptor());
            }
            foreach (var handle in reader.MethodDefinitions) Blob(hash, reader, reader.GetMethodDefinition(handle).Signature);
            foreach (var handle in reader.MemberReferences) Blob(hash, reader, reader.GetMemberReference(handle).Signature);
            foreach (var handle in reader.PropertyDefinitions) Blob(hash, reader, reader.GetPropertyDefinition(handle).Signature);
            foreach (var handle in reader.AssemblyReferences)
            {
                var reference = reader.GetAssemblyReference(handle);
                Blob(hash, reader, reference.PublicKeyOrToken);
                Blob(hash, reader, reference.HashValue);
            }
            foreach (var handle in reader.AssemblyFiles) Blob(hash, reader, reader.GetAssemblyFile(handle).HashValue);
            foreach (var handle in reader.DeclarativeSecurityAttributes) Blob(hash, reader, reader.GetDeclarativeSecurityAttribute(handle).PermissionSet);
            for (int row = 1; row <= reader.GetTableRowCount(TableIndex.Param); row++)
                Blob(hash, reader, reader.GetParameter(MetadataTokens.ParameterHandle(row)).GetMarshallingDescriptor());
            for (int row = 1; row <= reader.GetTableRowCount(TableIndex.Constant); row++)
                Blob(hash, reader, reader.GetConstant(MetadataTokens.ConstantHandle(row)).Value);
            for (int row = 1; row <= reader.GetTableRowCount(TableIndex.TypeSpec); row++)
                Blob(hash, reader, reader.GetTypeSpecification(MetadataTokens.TypeSpecificationHandle(row)).Signature);
            for (int row = 1; row <= reader.GetTableRowCount(TableIndex.MethodSpec); row++)
                Blob(hash, reader, reader.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).Signature);
            for (int row = 1; row <= reader.GetTableRowCount(TableIndex.StandAloneSig); row++)
                Blob(hash, reader, reader.GetStandaloneSignature(MetadataTokens.StandaloneSignatureHandle(row)).Signature);
        }

        private static void Heap(IncrementalHash hash, ReadOnlySpan<byte> raw, MetadataReader reader, HeapIndex heap)
            => Bytes(hash, raw.Slice(reader.GetHeapMetadataOffset(heap), reader.GetHeapSize(heap)));

        private static void Blob(IncrementalHash hash, MetadataReader reader, BlobHandle handle)
            => Bytes(hash, reader.GetBlobBytes(handle));

        private static void Bytes(IncrementalHash hash, ReadOnlySpan<byte> value)
        {
            Number(hash, value.Length);
            hash.AppendData(value);
        }

        private static void Number(IncrementalHash hash, int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            hash.AppendData(bytes);
        }
    }
}
