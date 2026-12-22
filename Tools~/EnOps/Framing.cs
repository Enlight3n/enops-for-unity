using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EnOps.Cli
{
    internal static class Framing
    {
        public const int MaxFrameBytes = 64 * 1024 * 1024;

        public static async Task WriteFrameAsync(Stream stream, string json, CancellationToken ct)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            await stream.WriteAsync(header.AsMemory(0, 4), ct).ConfigureAwait(false);
            await stream.WriteAsync(payload.AsMemory(), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var header = new byte[4];
            int headerRead = await ReadExactAsync(stream, header, 4, ct).ConfigureAwait(false);
            if (headerRead == 0)
                return null;
            if (headerRead < 4)
                throw new EndOfStreamException("Truncated 4-byte frame length header.");

            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length < 0 || length > MaxFrameBytes)
                throw new InvalidDataException($"Invalid frame payload length: {length}.");

            var buffer = new byte[length];
            int bodyRead = await ReadExactAsync(stream, buffer, length, ct).ConfigureAwait(false);
            if (bodyRead < length)
                throw new EndOfStreamException("Truncated frame JSON body.");

            return Encoding.UTF8.GetString(buffer);
        }

        private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
                if (n == 0)
                    return offset;
                offset += n;
            }

            return offset;
        }
    }
}
