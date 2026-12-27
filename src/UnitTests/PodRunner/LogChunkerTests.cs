using System.Text;
using PodRunner.Client;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class LogChunkerTests
{
    [Fact]
    public void Split_EmptyString_ReturnsSingleEmptyChunk()
    {
        var chunks = LogChunker.Split(string.Empty);

        Assert.Single(chunks);
        Assert.Equal(string.Empty, chunks[0]);
    }

    [Fact]
    public void Split_ShortAscii_ReturnsSingleChunk()
    {
        var text = "hello world";
        var chunks = LogChunker.Split(text, maxChunkBytes: 64);

        Assert.Single(chunks);
        Assert.Equal(text, chunks[0]);
    }

    [Fact]
    public void Split_LargeText_RespectsMaxChunkBytesAndPreservesContent()
    {
        var text = new string('a', ProtocolConstants.MaxLogChunkBytes * 2 + 123);

        var chunks = LogChunker.Split(text, ProtocolConstants.MaxLogChunkBytes);

        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, c => Assert.True(Encoding.UTF8.GetByteCount(c) <= ProtocolConstants.MaxLogChunkBytes));
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void Split_MultibyteAndSurrogatePairs_DoesNotSplitMidCharacter()
    {
        // Mix of Cyrillic (2 bytes in UTF-8) and emoji surrogate pairs (4 bytes in UTF-8)
        var text = string.Concat(Enumerable.Repeat("Привет🚀", 50));

        var chunks = LogChunker.Split(text, maxChunkBytes: 17);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk =>
        {
            Assert.True(Encoding.UTF8.GetByteCount(chunk) <= 17);
            Assert.False(char.IsHighSurrogate(chunk[^1]));
            Assert.False(char.IsLowSurrogate(chunk[0]));
        });
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void Split_ThreeByteCharsAndUnpairedSurrogates_AtMinimumChunkSize_DoesNotLoopOrExceedLimit()
    {
        var text = "€€中文\uD800a\uDC00🚀";

        var chunks = LogChunker.Split(text, maxChunkBytes: 4);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.True(Encoding.UTF8.GetByteCount(chunk) <= 4));
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void Split_InvalidArguments_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => LogChunker.Split(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => LogChunker.Split("abc", maxChunkBytes: 3));
    }
}
