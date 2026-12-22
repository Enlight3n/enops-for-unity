using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EnOps
{
    internal static class Framing
    {
        public const int MaxFrameBytes = 64 * 1024 * 1024;

        public static async Task WriteFrameAsync(Stream stream, string json, CancellationToken ct)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            int len = payload.Length;
            var header = new byte[4]
            {
                (byte)(len & 0xFF),
                (byte)((len >> 8) & 0xFF),
                (byte)((len >> 16) & 0xFF),
                (byte)((len >> 24) & 0xFF)
            };

            await stream.WriteAsync(header, 0, 4, ct).ConfigureAwait(false);
            await stream.WriteAsync(payload, 0, payload.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public static async Task<string> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var header = new byte[4];
            int hRead = await ReadExactAsync(stream, header, 4, ct).ConfigureAwait(false);
            if (hRead == 0)
                return null;
            if (hRead < 4)
                throw new EndOfStreamException("Truncated 4-byte frame header.");

            int length = header[0] | (header[1] << 8) | (header[2] << 16) | (header[3] << 24);
            if (length < 0 || length > MaxFrameBytes)
                throw new InvalidDataException($"Invalid frame length {length}.");

            var body = new byte[length];
            int bRead = await ReadExactAsync(stream, body, length, ct).ConfigureAwait(false);
            if (bRead < length)
                throw new EndOfStreamException("Truncated JSON frame body.");

            return Encoding.UTF8.GetString(body);
        }

        private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = await stream.ReadAsync(buffer, offset, count - offset, ct).ConfigureAwait(false);
                if (n == 0)
                    return offset;
                offset += n;
            }

            return offset;
        }
    }
}
