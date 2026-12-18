using System.Buffers.Binary;

namespace HomeOps.Api.Operations;

internal static class BoundedPng
{
    internal const int MaxBytes = 512 * 1024;
    internal const int MaxDimension = 1024;

    // Keep the stored image and the decoded dimensions bounded.
    internal static bool IsValid(ReadOnlySpan<byte> bytes, bool staticOnly = false)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length is < 57 or > MaxBytes || !bytes.StartsWith(signature) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
            return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) is 0 or > MaxDimension ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) is 0 or > MaxDimension ||
            bytes[24] is not (1 or 2 or 4 or 8 or 16) || bytes[25] is not (0 or 2 or 3 or 4 or 6) ||
            bytes[26] != 0 || bytes[27] != 0 || bytes[28] > 1)
            return false;

        var foundImageData = false;
        for (var offset = 33; offset + 12 <= bytes.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (length > bytes.Length - offset - 12) return false;
            var kind = bytes.Slice(offset + 4, 4);
            offset += (int)length + 12;
            if (staticOnly && (kind.SequenceEqual("acTL"u8) || kind.SequenceEqual("fcTL"u8) || kind.SequenceEqual("fdAT"u8)))
                return false;
            if (kind.SequenceEqual("IDAT"u8) && length > 0) foundImageData = true;
            if (kind.SequenceEqual("IEND"u8))
                return foundImageData && length == 0 && offset == bytes.Length;
        }
        return false;
    }
}
