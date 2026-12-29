using System.Security.Cryptography;

namespace StellaTide.Infrastructure;

// Sample the indexed prefix, including its former end after a log grows.
// File identity and the decision to resume belong to each reader.
internal static class TokenLogSample
{
    private const int Region = 256;
    internal const int FullCoverage = 3 * Region;

    internal static byte[] Compute(Stream stream, long length)
    {
        Span<byte> bytes = stackalloc byte[FullCoverage];
        try
        {
            stream.Position = 0;
            if (length <= FullCoverage)
            {
                var prefix = bytes[..(int)length];
                stream.ReadExactly(prefix);
                return SHA256.HashData(prefix);
            }

            stream.ReadExactly(bytes[..Region]);
            stream.Position = (length - Region) / 2;
            stream.ReadExactly(bytes[Region..(2 * Region)]);
            stream.Position = length - Region;
            stream.ReadExactly(bytes[(2 * Region)..]);
            return SHA256.HashData(bytes);
        }
        finally
        {
            bytes.Clear();
        }
    }
}
