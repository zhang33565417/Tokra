using System.Security.Cryptography;

namespace Tokra.Collectors;

// Compare the start and the last committed block. Never persist raw session text.
internal static class LogBoundary
{
    public static string Capture(FileStream stream, long length)
    {
        const int block = 4096;
        long saved = stream.Position;
        Span<byte> buffer = stackalloc byte[2 * block];
        try
        {
            int total = (int)Math.Min(length, buffer.Length);
            int first = Math.Min(total, block);
            stream.Position = 0;
            stream.ReadExactly(buffer[..first]);
            stream.Position = length - (total - first);
            stream.ReadExactly(buffer[first..total]);
            return Convert.ToHexString(SHA256.HashData(buffer[..total]));
        }
        finally { stream.Position = saved; }
    }
}
