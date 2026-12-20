using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PicoJetson.Gen;
using PicoSerDe.Core;

namespace PicoSerDe.Integration.Tests;

/// <summary>
/// A source generator emits the code a type is <b>used for</b>, not the code its <b>shape</b> allows.
/// <para>
/// <b>The measurement that started this.</b> A 20-variant polymorphic probe of this repository's own
/// generators showed the streaming reader was 96 of 134 generated lines per type and 43,537 B of the probe's
/// 566,474 B of native MethodCode - emitted for every type whose shape allowed it, whether or not any call
/// site streamed it. A downstream consumer measured the same shape on a 189-type domain: 158 files carried
/// <c>RegisterStreaming</c> while the whole repository calls <c>DeserializeFromStreamAsync</c> zero times.
/// </para>
/// <para>
/// <b>What decides it now.</b> The capability is recorded from the CALL SITE
/// (<c>DeserializeFromStreamAsync&lt;T&gt;</c> = <c>TypeCapability.Streaming</c>), not from the type's shape.
/// <c>[PicoSerializable]</c> - the base attribute - still means "all capabilities", which is what it has
/// always meant: a consumer who wrote it cannot lose a serializer to a version bump. A SUBCLASS narrows the
/// request to the one capability it exists for (<c>[PicoSerializableStreaming]</c>).
/// </para>
/// </summary>
public class CapabilityGatedEmissionTests
{
    private const string Dto = "CapDto";
    private const string StreamDto = "CapStreamDto";
    private const string SubclassDto = "CapSubclassDto";

    /// <summary>
    /// A plain POCO reached only through <c>Deserialize</c>: no streaming call site anywhere, so there
    /// must be no streaming reader.
    /// </summary>
    private const string PlainSource = """
        using PicoJetson;

        public class CapDto
        {
            public int A { get; set; }
            public string B { get; set; } = "";
        }

        public static class CapProbe
        {
            public static CapDto? Run(byte[] d) => JsonSerializer.Deserialize<CapDto>(d);
        }
        """;

    /// <summary>The same shape, but a call site streams it.</summary>
    private const string StreamedSource = """
        using System.IO;
        using PicoJetson;

        public class CapStreamDto
        {
            public int A { get; set; }
            public string B { get; set; } = "";
        }

        public static class CapStreamProbe
        {
            public static System.Threading.Tasks.ValueTask<CapStreamDto> Run(Stream s) =>
                JsonSerializer.DeserializeFromStreamAsync<CapStreamDto>(s);
        }
        """;

    private static string Generated(string source)
    {
        var compilation = CSharpCompilation.Create(
            "CapabilityGateProbeAsm",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            AllFormatReferences.References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        var driver = CSharpGeneratorDriver.Create(new JsonSerializerGenerator());
        return string.Join(
            "\n",
            driver
                .RunGenerators(compilation)
                .GetRunResult()
                .Results.SelectMany(r => r.GeneratedSources)
                .Select(g => g.SourceText.ToString())
        );
    }

    // ── the capability is recorded from the call site ─────────────────────────────

    [Test]
    public async Task ATypeNoCallSiteStreams_HasNoStreamingReader()
    {
        var generated = Generated(PlainSource);

        await Assert
            .That(generated)
            .DoesNotContain("RegisterStreaming")
            .Because(
                "nothing in this compilation streams CapDto - the streaming reader is a whole extra"
                    + " emitter per type and it used to be emitted for every type whose shape allowed it"
            );
        await Assert
            .That(generated)
            .DoesNotContain("DeserializeStreaming")
            .Because("the method is not emitted either, not just the registration");
    }

    [Test]
    public async Task ATypeSomethingStreams_HasAStreamingReader()
    {
        var generated = Generated(StreamedSource);

        await Assert
            .That(generated)
            .Contains("RegisterStreaming")
            .Because("DeserializeFromStreamAsync<CapStreamDto> is a call site in this compilation");
        await Assert.That(generated).Contains("DeserializeStreaming");
    }

    /// <summary>
    /// The positive control's other half: the ordinary serializer/deserializer is still there for both.
    /// Losing streaming must not cost the type its normal emitters.
    /// </summary>
    [Test]
    public async Task BothTypes_KeepTheirSerializeAndDeserialize()
    {
        foreach (var source in new[] { PlainSource, StreamedSource })
        {
            var generated = Generated(source);
            await Assert.That(generated).Contains("Serialize");
            await Assert.That(generated).Contains("Deserialize");
        }
    }

    // ── the owner's shape: base attribute = all capabilities, subclass = its one ──

    [Test]
    public async Task TheBaseAttribute_StillMeansAllCapabilities()
    {
        var source = """
            using PicoSerDe.Core;

            [PicoSerializable]
            public class CapSubclassDto
            {
                public int A { get; set; }
            }
            """;

        // [PicoSerializable] alone names no call site at all - the attribute pipeline is the only
        // discovery, and it stamps TypeCapability.All, so the streaming reader is still generated.
        var generated = Generated(source);

        await Assert
            .That(generated)
            .Contains("RegisterStreaming")
            .Because(
                "[PicoSerializable] has always meant 'generate all of it' - a consumer who wrote it"
                    + " cannot lose a serializer to a version bump"
            );
    }

    /// <summary>
    /// The owner's ruling for a disagreement: the union wins (so nothing needed is ever missing) AND a
    /// compile-time report makes the stale declaration visible.
    /// </summary>
    [Test]
    public async Task AConflictBetweenAttributeAndCallSite_IsReported()
    {
        var source = """
            using System.IO;
            using PicoSerDe.Core;
            using PicoJetson;

            [PicoSerializableStreaming]
            public class CapConflictDto
            {
                public int A { get; set; }
            }

            public static class CapConflictProbe
            {
                public static CapConflictDto? Run(byte[] d) =>
                    JsonSerializer.Deserialize<CapConflictDto>(d);
            }
            """;

        var (diagnostics, generated) = RunWithDiagnostics(source);

        await Assert
            .That(diagnostics.Any(d => d.Id == "PICOSERDE009"))
            .IsTrue()
            .Because(
                "the attribute declares Streaming only while the call site needs Deserialize -"
                    + " reporting it is what keeps a stale declaration from being found in production"
            );
        await Assert
            .That(generated)
            .Contains("Deserialize")
            .Because("the union is what is emitted: the report is a warning, not a dropped capability");
    }

    [Test]
    public async Task TheCapabilitySubclass_Exists_AndIsASubclass()
    {
        await Assert
            .That(typeof(PicoSerializableStreamingAttribute).IsSubclassOf(typeof(PicoSerializableAttribute)))
            .IsTrue()
            .Because(
                "the shape the owner chose: the base attribute means all capabilities, a SUBCLASS names"
                    + " the one it exists for"
            );
    }

    // ── a shape the attribute pipelines never saw: [assembly: GenerateSerializer(typeof(T))] ──

    /// <summary>
    /// <c>GenerateSerializerAttribute</c> declares <c>AttributeTargets.Assembly</c>, and the pipeline
    /// predicate was <c>node is TypeDeclarationSyntax</c> - so the assembly-level form compiled and did
    /// nothing. Measured before the fix: zero generated files for a type named only that way.
    /// </summary>
    [Test]
    public async Task AssemblyLevelGenerateSerializer_IsDiscovered()
    {
        var source = """
            using PicoSerDe.Core;

            [assembly: GenerateSerializer(typeof(CapAssemblyDto))]

            public class CapAssemblyDto
            {
                public int A { get; set; }
            }
            """;

        var generated = Generated(source);
        await Assert
            .That(generated)
            .Contains("CapAssemblyDto")
            .Because(
                "[assembly: GenerateSerializer(typeof(T))] is a declared usage the pipeline predicate"
                    + " made unreachable"
            );
    }

    private static (Diagnostic[] Diagnostics, string Generated) RunWithDiagnostics(string source)
    {
        var compilation = CSharpCompilation.Create(
            "CapabilityConflictProbeAsm",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            AllFormatReferences.References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        var driver = CSharpGeneratorDriver.Create(new JsonSerializerGenerator());
        var run = driver.RunGenerators(compilation).GetRunResult();
        return (
            run.Diagnostics.ToArray(),
            string.Join(
                "\n",
                run.Results.SelectMany(r => r.GeneratedSources).Select(g => g.SourceText.ToString())
            )
        );
    }
}