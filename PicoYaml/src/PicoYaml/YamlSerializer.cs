namespace PicoYaml;

/// <summary>Format marker isolating SerRegistry/DesRegistry entries for PicoYaml.</summary>
public readonly struct YamlFormat { }

public static partial class YamlSerializer
{
    /// <summary>HTTP Content-Type header value for PicoYaml.</summary>
    public const string ContentType = "text/yaml";

    // Serialization/deserialization registries live in PicoSerDe.Core
    // (SerRegistry/DesRegistry), isolated per format via YamlFormat.
    // All shared methods forward to SerializerFacade<YamlFormat>.

    private static class StreamingCache<T>
        where T : notnull
    {
        internal static StreamingFunc<YamlReader, T>? Func;
    }

    /// <summary>
    /// Registers the streaming deserializer delegate emitted by the source
    /// generator (also callable by hand-written code).
    /// </summary>
    /// <param name="func">Resumable per-chunk deserialization step.</param>
    /// <typeparam name="T">DTO type; must be non-nullable (<c>notnull</c>).</typeparam>
    public static void RegisterStreaming<T>(StreamingFunc<YamlReader, T> func)
        where T : notnull => StreamingCache<T>.Func = func;

    /// <summary>True when a streaming deserializer has been registered for T.</summary>
    public static bool HasStreamingDelegate<T>()
        where T : notnull => StreamingCache<T>.Func is not null;

    /// <summary>Register a delegate-based serializer (SG primary path).</summary>
    public static void Register<T>(SerDelegate<T> handler)
        where T : allows ref struct => SerializerFacade<YamlFormat>.Register(handler);

    /// <summary>
    /// Register serializer + deserializer delegates (SG primary path). The deserializer
    /// receives the per-call <see cref="YamlOptions"/>, so <see cref="YamlOptions.MaxTokens"/>
    /// reaches the <see cref="YamlReader"/>.
    /// </summary>
    public static void Register<T>(SerDelegate<T> serializer, DeserializeDelegate<T> deserializer)
        where T : allows ref struct =>
        SerializerFacade<YamlFormat>.Register(serializer, deserializer);

    /// <summary>
    /// Register serializer + deserializer (compat path for hand-written ISerializer/IDeserializer).
    /// Options are not forwarded to hand-written implementations.
    /// </summary>
    public static void Register<T>(ISerializer<T> serializer, IDeserializer<T> deserializer) =>
        SerializerFacade<YamlFormat>.Register(serializer, deserializer);

    /// <summary>
    /// Register a user serializer pair that ALSO overrides SG-generated serialization
    /// wherever T appears as a nested value (object property, sequence element, dictionary
    /// value). Deserialization override applies at the top level only - nested reads
    /// still use the SG deserializer.
    /// </summary>
    /// <remarks>
    /// YAML carries a value as TEXT, so a registered ISerializer&lt;T&gt; writes the
    /// member's text and YamlWriter quotes/escapes it as the format requires.
    /// The format never reinterprets those bytes.
    /// </remarks>
    public static void RegisterCustom<T>(ISerializer<T> serializer, IDeserializer<T> deserializer)
    {
        Register(serializer, deserializer);
        SerRegistry<YamlFormat, T>.CustomHandler = (writer, value, _) =>
            serializer.Serialize(writer, value);
    }

    /// <summary>True when a custom serializer overriding nested occurrences of T is registered.</summary>
    public static bool HasCustomSerializer<T>()
        where T : allows ref struct => SerRegistry<YamlFormat, T>.CustomHandler is not null;

    /// <summary>Invokes the custom serializer registered via RegisterCustom&lt;T&gt;. Called by SG-generated nested emit paths.</summary>
    public static void SerializeCustom<T>(IBufferWriter<byte> writer, T value)
        where T : allows ref struct
    {
        if (SerRegistry<YamlFormat, T>.CustomHandler is { } h)
            h(writer, value, null);
        else
            SerializerExtensions.ThrowNoSerializer<T>("RegisterCustom");
    }

    /// <summary>Register a deserializer only.</summary>
    public static void RegisterDeserializer<T>(IDeserializer<T> deserializer) =>
        SerializerFacade<YamlFormat>.RegisterDeserializer(deserializer);

    public static byte[] SerializeToUtf8Bytes<T>(T value, YamlOptions? options = null)
        where T : allows ref struct =>
        SerializerFacade<YamlFormat>.SerializeToUtf8Bytes(value, options);

    public static string Serialize<T>(T value, YamlOptions? options = null)
        where T : allows ref struct => SerializerFacade<YamlFormat>.Serialize(value, options);

    public static void Serialize<T>(
        IBufferWriter<byte> writer,
        T value,
        YamlOptions? options = null
    )
        where T : allows ref struct =>
        SerializerFacade<YamlFormat>.Serialize(writer, value, options);

    public static T? Deserialize<T>(ReadOnlySpan<byte> data, YamlOptions? options = null) =>
        SerializerFacade<YamlFormat>.Deserialize<T>(data, options);

    public static ValueTask<T> DeserializeFromStreamAsync<T>(
        Stream stream,
        CancellationToken ct = default
    )
        where T : notnull => DeserializeFromStreamAsync<T>(stream, null, ct);

    public static async ValueTask<T> DeserializeFromStreamAsync<T>(
        Stream stream,
        YamlOptions? options,
        CancellationToken ct = default
    )
        where T : notnull
    {
        var func = StreamingCache<T>.Func;
        if (func is not null)
            return await StreamingRunner.RunAsync<YamlReader, YamlReaderState, T>(
                stream,
                func,
                options,
                Step<T>,
                ct
            );

        // No streaming delegate (struct/propertyless/constructor types): buffer
        // the payload and use the synchronous path, which is always correct.
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return Deserialize<T>(ms.GetBuffer().AsSpan(0, (int)ms.Length), options)!;
    }

    private static ReadStatus Step<T>(
        ReadOnlySequence<byte> buffer,
        bool isFinalBlock,
        YamlReaderState state,
        SerOptions? options,
        StreamingFunc<YamlReader, T> func,
        T? partial,
        out T? result,
        out YamlReaderState next,
        out SequencePosition advanceTo
    )
        where T : notnull
    {
        var opts = (YamlOptions?)options;
        var reader = new YamlReader(buffer, isFinalBlock, state, opts?.MaxTokens ?? 100_000);
        var status = func(ref reader, partial, out result);
        next = reader.ExportState();
        advanceTo = next.Position;
        reader.Dispose();
        return status;
    }
}
