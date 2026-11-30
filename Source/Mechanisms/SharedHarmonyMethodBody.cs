using System;
using System.Buffers.Binary;
using System.Reflection;

namespace LihuatLib.Mechanisms
{
    internal static class SharedHarmonyMethodBody
    {
        // Harmony's serializer emits a fat header and, when needed, a single fat exception section.
        // Fall through into the original first instruction so a try block can still begin there.
        internal static byte[] Compose(MethodBase method, SharedHarmonyEntry shared, byte[] harmony, byte[] forwarder)
        {
            const int prefix = 16;
            int header = HeaderSize(harmony), stubHeader = HeaderSize(forwarder);
            int length = Int32(harmony, 4), stubLength = Int32(forwarder, 4);
            int combined = checked(prefix + length + stubLength);
            bool hasExceptions = (harmony[0] & 8) != 0;
            int section = Align(header + length), nextSection = Align(header + combined);
            int sectionBytes = hasExceptions ? harmony.Length - section : 0;
            if (length < 0 || stubLength < 1 || header + length > harmony.Length || stubHeader + stubLength > forwarder.Length
                || hasExceptions && (sectionBytes < 4 || harmony[section] != 0x41 || (sectionBytes - 4) % 24 != 0))
                throw new BadImageFormatException("Invalid Harmony method body.");
            var result = new byte[checked(hasExceptions ? nextSection + sectionBytes : header + combined)];
            harmony.AsSpan(0, header).CopyTo(result);
            var code = result.AsSpan(header);
            code[0] = 0x20;
            BinaryPrimitives.WriteInt32LittleEndian(code[1..], shared.Id);
            code[5] = 0x28;
            BinaryPrimitives.WriteInt32LittleEndian(code[6..], RuntimeMethodBodies.Token(method, SharedHarmonyEntry.ConsumeMethod));
            code[10] = 0x39;
            BinaryPrimitives.WriteInt32LittleEndian(code[11..], length + 1);
            harmony.AsSpan(header, length).CopyTo(code[prefix..]);
            forwarder.AsSpan(stubHeader, stubLength).CopyTo(code[(prefix + length)..]);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), combined);
            ushort stack = Math.Max(BinaryPrimitives.ReadUInt16LittleEndian(harmony.AsSpan(2)),
                BinaryPrimitives.ReadUInt16LittleEndian(forwarder.AsSpan(2)));
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(2), stack);
            if (hasExceptions)
            {
                harmony.AsSpan(section).CopyTo(result.AsSpan(nextSection));
                for (int clause = nextSection + 4; clause < result.Length; clause += 24)
                {
                    Shift(result, clause + 4, prefix);
                    Shift(result, clause + 12, prefix);
                    if (Int32(result, clause) == (int)ExceptionHandlingClauseOptions.Filter) Shift(result, clause + 20, prefix);
                }
            }
            return result;
        }

        private static int HeaderSize(byte[] body)
        {
            if (body.Length < 12 || (body[0] & 3) != 3) throw new BadImageFormatException("Expected a fat method header.");
            int size = (body[1] >> 4) * 4;
            if (size < 12 || size > body.Length) throw new BadImageFormatException("Invalid method header size.");
            return size;
        }
        private static int Align(int offset) => checked(offset + 3) & ~3;
        private static int Int32(byte[] body, int offset) => BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(offset));
        private static void Shift(byte[] body, int offset, int delta) =>
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(offset), checked(Int32(body, offset) + delta));
    }
}
