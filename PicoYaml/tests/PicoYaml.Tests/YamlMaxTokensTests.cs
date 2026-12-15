namespace PicoYaml.Tests;

public class MaxTokensProbeDto
{
    public List<int> Values { get; set; } = new();
}

/// <summary>
/// <see cref="YamlOptions.MaxTokens"/> is a budget we set for one read — not a YAML limit:
/// the default (100_000) leaves every ordinary document alone, and lowering it must reach
/// the <see cref="YamlReader"/> the deserializers actually build — the synchronous one, the
/// streaming one, and the reader a chunk boundary resumes into.
/// </summary>
public class YamlMaxTokensTests
{
    private const int Items = 40;
    private static readonly byte[] Doc = Encoding.UTF8.GetBytes(BuildDoc(Items));

    /// <summary>~Items tokens (one per sequence item) plus the mapping/sequence frames.</summary>
    private static string BuildDoc(int items)
    {
        var sb = new StringBuilder("Values:\n");
        for (int i = 0; i < items; i++)
            sb.Append("- ").Append(i).Append('\n');
        return sb.ToString();
    }

    [Test]
    public async Task Default_Budget_Is_Still_100_000()
    {
        await Assert.That(new YamlOptions().MaxTokens).IsEqualTo(100_000);
    }

    [Test]
    public async Task Default_Budget_Reads_The_Document_Unchanged()
    {
        var viaNoOptions = YamlSerializer.Deserialize<MaxTokensProbeDto>(Doc);
        var viaDefaultOptions = YamlSerializer.Deserialize<MaxTokensProbeDto>(
            Doc,
            new YamlOptions()
        );

        await Assert.That(viaNoOptions!.Values.Count).IsEqualTo(Items);
        await Assert.That(viaDefaultOptions!.Values.Count).IsEqualTo(Items);
    }

    [Test]
    public async Task MaxTokens_20_Rejects_The_Same_Document_Through_Deserialize()
    {
        var thrown = Assert.Throws<FormatException>(() =>
            YamlSerializer.Deserialize<MaxTokensProbeDto>(Doc, new YamlOptions { MaxTokens = 20 })
        );

        await Assert.That(thrown.Message).Contains("MaxTokens");
        await Assert.That(thrown.Message).Contains("token budget");
        await Assert
            .That(thrown.Message)
            .DoesNotContain("infinite loop")
            .Because("the budget is ours; the document is not accused of looping");
    }

    [Test]
    public async Task MaxTokens_Large_Enough_Reads_The_Same_Document()
    {
        var dto = YamlSerializer.Deserialize<MaxTokensProbeDto>(
            Doc,
            new YamlOptions { MaxTokens = 1_000 }
        );

        await Assert.That(dto!.Values.Count).IsEqualTo(Items);
    }

    [Test]
    public async Task Reader_With_MaxTokens_20_Rejects_The_Same_Document()
    {
        var thrown = Assert.Throws<FormatException>(() =>
        {
            using var reader = new YamlReader(Doc, maxTokens: 20);
            while (reader.Read()) { }
        });

        await Assert.That(thrown.Message).Contains("MaxTokens");
    }

    [Test]
    public async Task Streaming_Default_Budget_Reads_The_Document_Across_Chunks()
    {
        using var stream = new OneByteStream(Doc);

        var dto = await YamlSerializer.DeserializeFromStreamAsync<MaxTokensProbeDto>(stream);

        await Assert.That(dto!.Values.Count).IsEqualTo(Items);
    }

    [Test]
    public async Task Streaming_MaxTokens_20_Rejects_The_Document()
    {
        using var stream = new MemoryStream(Doc);

        await Assert.ThrowsAsync<FormatException>(() =>
            YamlSerializer
                .DeserializeFromStreamAsync<MaxTokensProbeDto>(
                    stream,
                    new YamlOptions { MaxTokens = 20 }
                )
                .AsTask()
        );
    }

    /// <summary>
    /// The budget is per document, not per chunk: one byte per read never puts 20 tokens in
    /// a single chunk, so this only fails if the resumed reader keeps the caller's
    /// <see cref="YamlOptions.MaxTokens"/> <b>and</b> the tokens already spent.
    /// </summary>
    [Test]
    public async Task Streaming_Resume_Keeps_The_Budget_Across_Chunks()
    {
        using var stream = new OneByteStream(Doc);

        var thrown = await Assert.ThrowsAsync<FormatException>(() =>
            YamlSerializer
                .DeserializeFromStreamAsync<MaxTokensProbeDto>(
                    stream,
                    new YamlOptions { MaxTokens = 20 }
                )
                .AsTask()
        );

        await Assert.That(thrown!.Message).Contains("MaxTokens");
    }

    private sealed class OneByteStream(byte[] data) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;

        public override long Position
        {
            get => _pos;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= data.Length || count == 0)
                return 0;
            buffer[offset] = data[_pos++];
            return 1;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
