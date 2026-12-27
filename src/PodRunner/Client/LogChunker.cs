using System.Text;
using Shared.Protocol;

namespace PodRunner.Client;

internal static class LogChunker
{
    public static IReadOnlyList<string> Split(string text, int maxChunkBytes = ProtocolConstants.MaxLogChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (maxChunkBytes < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkBytes), "maxChunkBytes must be at least 4 to fit any UTF-8 scalar value.");
        }

        if (text.Length == 0)
        {
            return [string.Empty];
        }

        if (Encoding.UTF8.GetByteCount(text) <= maxChunkBytes)
        {
            return [text];
        }

        var chunks = new List<string>();
        var startIndex = 0;

        while (startIndex < text.Length)
        {
            var currentBytes = 0;
            var endIndex = startIndex;

            while (endIndex < text.Length)
            {
                var charLen = char.IsHighSurrogate(text[endIndex]) &&
                              endIndex + 1 < text.Length &&
                              char.IsLowSurrogate(text[endIndex + 1])
                    ? 2
                    : 1;

                var runeBytes = Encoding.UTF8.GetByteCount(text.AsSpan(endIndex, charLen));
                if (currentBytes + runeBytes > maxChunkBytes)
                {
                    break;
                }

                currentBytes += runeBytes;
                endIndex += charLen;
            }

            chunks.Add(text.Substring(startIndex, endIndex - startIndex));
            startIndex = endIndex;
        }

        return chunks;
    }
}
