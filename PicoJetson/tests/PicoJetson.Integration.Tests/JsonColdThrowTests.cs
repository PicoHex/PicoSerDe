using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PicoJetson.Gen;
using PicoSerDe.TestSupport;

namespace PicoJetson.Tests;

// ── json-gen3 #2: the cold-path messages leave the deserializer's method body ──
//
// Every failure inside a deserializer used to build its message inline:
//
//     throw new System.FormatException($"Expected String value for property \"Name\" at offset {reader.BytesConsumed}");
//
// The interpolated string allocates its handler on the CALLER's stack frame, and the caller is the
// document-sized method (a LargeFlat deserializer carries 32 of these). They now call one
// [MethodImpl(NoInlining)] static helper instead, so the frame stays small and the message is built
// only when the throw actually happens.
//
// The exception TYPE and the MESSAGE TEXT must not move by one character — that is the whole risk of
// this change, so it is guarded by a frozen table of real messages (including their offsets), not by
// a "contains" check:
//   * ColdThrowShapeTests   — the generated file must call the helper and must not carry an inline
//                             `{reader.BytesConsumed}` interpolation in a deserializer body any more.
//   * ColdThrowMessageTests — the frozen messages below are the pre-change text, byte for byte
//                             (captured from the build before the helper existed).
//
// ── gen-cold: the helper is ONE type per assembly, not one per generated file ──
//
// It used to be `file static class __PicoJsonCold`, appended to every generated file that throws.
// `file` is FILE-scoped, so those copies could never be shared: the probe corpus compiled 20
// byte-identical copies of the same 14-line class. It is now `internal static class
// __PicoSerDe_ColdJson`, emitted once per compilation (see
// ColdHelperSharingTests, which is where "once" is measured — including over the committed
// generated-baseline, the corpus that made the 20-copy cost visible in the first place).

/// <summary>One member per throw shape: string, int32, int64, bool, double, DateTime, Guid, decimal,
/// enum, collection element, dictionary value, plus the object-level and document-level messages.</summary>
public class G3ColdModel
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
    public long Big { get; set; }
    public bool Flag { get; set; }
    public double Ratio { get; set; }
    public DateTime When { get; set; }
    public Guid Id { get; set; }
    public decimal Price { get; set; }
    public DayOfWeek Day { get; set; }
    public List<int> Items { get; set; } = new();
    public Dictionary<string, string> Map { get; set; } = new();
}

public class ColdThrowShapeTests
{
    [Test]
    public async Task DeserializerCallsTheColdHelper_InsteadOfInterpolating()
    {
        var files = RunGenerator(ColdShapeSource);
        var streaming = files.Single(f => f.Contains("DeserializeStreaming(ref JsonReader"));

        // the streaming deserializer CALLS the helper. NoInlining is not asserted here: the helper is
        // declared once per assembly now (its own file), so the attribute is checked on the
        // declaration — ColdHelperIsNoInlining_OnBothOverloads — instead of on a caller.
        // The emitted call names the assembly-scoped helper, so the assertion anchors on the prefix
        // plus the call shape rather than on a literal name that now carries an assembly suffix.
        await Assert
            .That(System.Text.RegularExpressions.Regex.IsMatch(streaming, @"throw __PicoSerDe_ColdJson_\w+\.Err\("))
            .IsTrue();

        // …and no deserializer body interpolates the reader's offset into a throw any more
        await Assert
            .That(streaming)
            .DoesNotContain(
                "throw new System.FormatException($\"Expected String value for property"
            );
        await Assert.That(streaming).DoesNotContain("at offset {reader.BytesConsumed}");

        // the two message shapes that also interpolate a VALUE still go through the helper
        await Assert.That(streaming).Contains("\" but found \" + reader.TokenType");
        await Assert.That(streaming).Contains("Encoding.UTF8.GetString(propNameSpan)");
    }

    /// <summary>
    /// The helper must never be inlined back into the caller: inlining it would rebuild the very
    /// stack frame this change removes. NoInlining is asserted as text because the generated code is
    /// the artifact under test, and it is asserted on <b>both</b> overloads — a NoInlining that
    /// survived on one of them only would still let half the throw sites back into the caller's frame.
    /// </summary>
    [Test]
    public async Task ColdHelperIsNoInlining_OnBothOverloads()
    {
        var helper = TheHelperDeclaration(RunGenerator(ColdShapeSource));

        await Assert.That(helper).Contains("MethodImplOptions.NoInlining");
        await Assert.That(helper).Contains("internal static System.FormatException Err(");
        // both overloads: with and without a constant suffix
        await Assert.That(helper).Contains("string suffix)");

        // One attribute per overload, not one for the class:
        await Assert
            .That(Occurrences(helper, "MethodImplOptions.NoInlining"))
            .IsEqualTo(2)
            .Because(
                "each of the two Err overloads needs its own [MethodImpl(NoInlining)] — an attribute "
                    + "count of 1 would let the other overload be inlined back into the frame this "
                    + $"helper exists to keep small. Declaration was:\n{helper}"
            );
    }

    /// <summary>
    /// The declaration must be <c>internal</c> and must <b>not</b> be <c>file</c>-scoped: a
    /// <c>file</c> type is visible only inside its own file, which is the reason one copy per file was
    /// unavoidable before. The two facts are asserted together because they are one decision —
    /// dropping <c>file</c> without <c>internal</c> would make the helper <c>public</c> API of the
    /// consumer's assembly.
    /// </summary>
    [Test]
    public async Task ColdHelperIsAnInternalType_NotAFileScopedOne()
    {
        var files = RunGenerator(ColdShapeSource);
        var helper = TheHelperDeclaration(files);

        await Assert.That(helper).Contains("internal static class __PicoSerDe_ColdJson_");
        await Assert
            .That(helper)
            .DoesNotContain("file static class")
            .Because(
                "a `file` type cannot be referenced from another generated file, so sharing it across "
                    + "the assembly's serializers is impossible while the modifier is there"
            );
        await Assert
            .That(helper)
            .DoesNotContain("public static class")
            .Because(
                "the helper must stay invisible outside the consumer's assembly — internal is the "
                    + "narrowest modifier that still spans the generated files that call it"
            );
    }

    /// <summary>
    /// The messages themselves: the helper takes a prefix and (optionally) a constant suffix and
    /// renders <c>prefix + offset.ToString() + suffix</c>. That concatenation IS the semantics of the
    /// interpolation it replaced, so it is pinned here as text; the end-to-end text is pinned by
    /// <see cref="ColdThrowMessageTests"/>.
    /// </summary>
    [Test]
    public async Task ColdHelperRendersPrefixOffsetSuffix_InThatOrder()
    {
        var helper = TheHelperDeclaration(RunGenerator(ColdShapeSource));

        await Assert
            .That(helper)
            .Contains("new System.FormatException(prefix + offset.ToString());");
        await Assert
            .That(helper)
            .Contains("new System.FormatException(prefix + offset.ToString() + suffix);");
    }

    /// <summary>The declaration of the one shared helper, out of everything the generator emitted.</summary>
    private static string TheHelperDeclaration(string[] files)
    {
        var declaring = files.Where(f => f.Contains("class __PicoSerDe_ColdJson_", StringComparison.Ordinal)).ToArray();
        if (declaring.Length != 1)
            throw new InvalidOperationException(
                $"expected exactly one generated file to declare __PicoSerDe_ColdJson, found {declaring.Length}"
            );

        var text = declaring[0];
        var at = text.IndexOf("internal static class __PicoSerDe_ColdJson_", StringComparison.Ordinal);
        if (at < 0)
            at = text.IndexOf("class __PicoSerDe_ColdJson_", StringComparison.Ordinal);
        return text[at..];
    }

    private static int Occurrences(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static string[] RunGenerator(string source)
    {
        var compilation = CSharpCompilation.Create(
            "ColdThrowAsm",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            RoslynProbe.PlatformReferences(typeof(JsonSerializer).Assembly, typeof(PicoSerDe.Core.SerializerExtensions).Assembly),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        var driver = CSharpGeneratorDriver.Create(new JsonSerializerGenerator());
        return driver
            .RunGenerators(compilation)
            .GetRunResult()
            .Results.SelectMany(r => r.GeneratedSources)
            .Select(s => s.SourceText.ToString())
            .ToArray();
    }

    private const string ColdShapeSource = """
        using System.Collections.Generic;
        using PicoJetson;

        public class ColdShape
        {
            public string Name { get; set; } = "";
            public int Count { get; set; }
            public List<int> Items { get; set; } = new();
        }

        public static class ColdShapeProbe
        {
            public static ColdShape? Run(byte[] data) => JsonSerializer.Deserialize<ColdShape>(data);

            // The streaming reader is emitted for a type something streams (v2026.20.0). These
            // assertions read the streaming emitter, so the probe has to ask for one.
            public static System.Threading.Tasks.ValueTask<ColdShape> RunStream(
                System.IO.Stream s) =>
                JsonSerializer.DeserializeFromStreamAsync<ColdShape>(s);
        }
        """;
}

// ── gen-cold: one helper per assembly, measured four ways ──
//
// The saving is the whole point of the change, and every way it could fail to be a saving (or to be
// correct) has its own test below. The four are independent on purpose: "declared once" without
// "still compiles" is a broken build, "still compiles" without "declared once" is zero saving, and
// neither of them says anything about the committed baseline — the corpus where the 20 copies were
// counted in the first place (and the only one whose sizes are quoted in any report).

/// <summary>
/// One shape that shares the helper across <b>two</b> generated files (a fan-out model whose nested
/// member gets its own <c>_JsonInner.g.cs</c>) plus a second, unrelated top-level model.
/// </summary>
public class ColdHelperSharingTests
{
    /// <summary>
    /// The headline: several models in one assembly still produce exactly <b>one</b> declaration, and
    /// more than one file calls it — the second half is what stops this passing when the generator
    /// emitted one helper and no call sites at all.
    /// </summary>
    [Test]
    public async Task ManyModels_ProduceExactlyOneHelperDeclaration()
    {
        var files = RunGenerator(ManyModelsSource);

        var declaring = files.Where(f => f.Contains("class __PicoSerDe_ColdJson_", StringComparison.Ordinal)).ToArray();
        var calling = files.Where(f => f.Contains("__PicoSerDe_ColdJson_", StringComparison.Ordinal)).ToArray();

        await Assert
            .That(declaring.Length)
            .IsEqualTo(1)
            .Because(
                $"{files.Length} generated files for 3 models must declare the helper once, not once per "
                    + "file. Declaring files: "
                    + (declaring.Length == 0 ? "<none>" : string.Join(", ", declaring.Select(Summarise)))
            );

        await Assert
            .That(calling.Length)
            .IsGreaterThan(1)
            .Because(
                "a single caller would make the 'one declaration' above uninteresting — the point is that "
                    + "unrelated serializers SHARE one type. Callers found: "
                    + $"{string.Join(", ", calling.Select(Summarise))}"
            );
    }

    /// <summary>
    /// Per file: a caller must never also be a declarer. This is the shape that regresses if somebody
    /// re-adds the old "append the helper to the text when it is used" line next to the new shared
    /// source — the declaration count would stay 1 only by luck of which file came first.
    /// </summary>
    [Test]
    public async Task NoFileBothDeclaresAndCallsTheHelper_AsItsOwnCopy()
    {
        var files = RunGenerator(ManyModelsSource);

        foreach (var text in files)
        {
            if (!text.Contains("class __PicoSerDe_ColdJson_", StringComparison.Ordinal))
                continue;

            await Assert
                .That(text)
                .DoesNotContain(".Err(")
                .Because(
                    "the declaring file must be the helper's own source file, not a serializer that "
                        + "carries a copy next to its call sites — that is the per-file duplication this "
                        + $"change removes"
                );
        }
    }

    /// <summary>
    /// The compile half. "One <c>internal</c> type, many files" is only useful if the compiler agrees:
    /// the emitted trees are added to a compilation and it must come back with zero errors. Without
    /// this, a helper emitted in the wrong namespace (or not at all) reads exactly like a saving.
    /// </summary>
    [Test]
    public async Task TheSharedHelperCompiles_AcrossEveryGeneratedFileThatCallsIt()
    {
        var source = ManyModelsSource;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "ColdHelperShareAsm",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            RoslynProbe.PlatformReferences(
                typeof(JsonSerializer).Assembly,
                typeof(PicoSerDe.Core.SerializerExtensions).Assembly
            ),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: true,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );

        var run = CSharpGeneratorDriver
            .Create(new JsonSerializerGenerator())
            .RunGenerators(compilation)
            .GetRunResult();

        var trees = run.Results
            .SelectMany(r => r.GeneratedSources)
            .Select(g => CSharpSyntaxTree.ParseText(g.SourceText.ToString(), parseOptions, g.HintName))
            .ToArray();

        await Assert.That(trees.Length).IsGreaterThan(1);

        var errors = compilation
            .AddSyntaxTrees(trees)
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToArray();

        await Assert
            .That(errors)
            .IsEmpty()
            .Because(
                "generated code that does not compile is not a saving: "
                    + string.Join(" | ", errors.Take(5))
            );
    }

    /// <summary>
    /// The committed corpus: <c>tests/FormatCapabilities.Probe/generated-baseline/PicoJetson.Gen</c>,
    /// 20 JSON files, 103 throw sites. It carried 20 identical copies of the helper before this
    /// change (that is where the 12 KB was measured), so it must carry exactly one now — and still
    /// carry every call site, which is what makes the count meaningful.
    /// </summary>
    [Test]
    public async Task TheCommittedBaseline_DeclaresTheHelperOnce_AndStillCallsItEverywhere()
    {
        var directory = Path.Combine(
            TestRepoRoot(),
            "tests",
            "FormatCapabilities.Probe",
            "generated-baseline",
            "PicoJetson.Gen"
        );
        var files = Directory
            .GetFiles(directory, "*.g.cs", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        await Assert.That(files.Length).IsGreaterThanOrEqualTo(20);

        var declaring = files.Count(f => File.ReadAllText(f).Contains("class __PicoSerDe_ColdJson_", StringComparison.Ordinal));
        // A CALL site, not merely a mention: the declaration file carries the name too, so counting the
        // bare name would report 21 and hide the fact that every caller still calls.
        var callingFiles = files.Count(f => System.Text.RegularExpressions.Regex.IsMatch(
            File.ReadAllText(f), @"__PicoSerDe_ColdJson_\w+\.Err\("));

        await Assert
            .That(declaring)
            .IsEqualTo(1)
            .Because(
                $"the baseline's {files.Length} JSON files are one assembly, so one of them declares the "
                    + $"helper and the rest call it; {declaring} declare it. (Before this change every one "
                    + "of the 20 declared its own `file` copy — refresh generated-baseline/ if this is red.)"
            );

        await Assert
            .That(callingFiles)
            .IsEqualTo(20)
            .Because(
                "every JSON file in the corpus throws and must still call the shared helper — if the "
                    + "call sites disappeared, 'one declaration' would be one declaration of nothing"
            );
    }

    /// <summary>
    /// The other direction of "one per assembly": an assembly with <b>no</b> throw site gets <b>no</b>
    /// helper at all. Before this change the helper was appended only to files that called it, so a
    /// serializer without a throw carried nothing; a single unconditional assembly-wide declaration
    /// would quietly start emitting a dead internal class into every compilation that uses JSON.
    /// <para>
    /// A serializer-only model ("a model with no deserializer") is not the way to build that case —
    /// <c>EmitDeserializer</c> always emits throw sites. The case that reaches it is a
    /// <b>value-type-only</b> compilation whose emission still produces files, plus the trivial proof
    /// that the count is driven by the text: the same compilation must have generated sources and no
    /// <c>.Err(</c> call anywhere.
    /// </para>
    /// </summary>
    [Test]
    public async Task AnAssemblyWithNoThrowSite_GetsNoHelperFile()
    {
        // A ref struct model: EmitSerializer + EmitRefStructRegistration only, no deserializer — and
        // therefore no throw site.
        const string source = """
            using PicoJetson;

            public ref struct SpanPair
            {
                public int Left { get; set; }
                public int Right { get; set; }
            }

            public static class SpanPairProbe
            {
                public static byte[] Run(SpanPair value) => JsonSerializer.Serialize(value);
            }
            """;

        var files = RunGenerator(source);

        // Non-vacuous: the compilation must have emitted something, or "no helper" is a tautology.
        await Assert.That(files.Length).IsGreaterThan(0);

        var calls = files.Count(f => f.Contains("__PicoSerDe_ColdJson_", StringComparison.Ordinal));
        var declares = files.Count(f => f.Contains("class __PicoSerDe_ColdJson_", StringComparison.Ordinal));

        await Assert
            .That(calls)
            .IsEqualTo(0)
            .Because(
                "this fixture is chosen BECAUSE it has no throw site — if it grew one, the assertion below "
                    + "would stop being about the no-throw case. Emitted files: "
                    + $"{string.Join(", ", files.Select(Summarise))}"
            );

        await Assert
            .That(declares)
            .IsEqualTo(0)
            .Because(
                "no call site means no helper file: an unconditional assembly-wide declaration would put a "
                    + "dead internal class into every JSON compilation, which is a regression in bytes for "
                    + "every consumer that never throws (the old per-file emitter only appended where used)"
            );
    }

    /// <summary>First line of a generated file, so a failure names the file instead of pasting it.</summary>
    private static string Summarise(string file)
    {
        var name = file.Split('\n')[0].Trim();
        return name.Length <= 60 ? $"`{name}`" : $"`{name[..60]}`…";
    }

    /// <summary>The directory that holds <c>PicoSerDe.slnx</c>, found the way <c>TestRepo.Root()</c> does.</summary>
    private static string TestRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PicoSerDe.slnx")))
            dir = dir.Parent;

        return dir?.FullName
            ?? throw new InvalidOperationException("repo root (PicoSerDe.slnx) not found");
    }

    private static string[] RunGenerator(string source)
    {
        var compilation = CSharpCompilation.Create(
            "ColdHelperShareAsm",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            RoslynProbe.PlatformReferences(
                typeof(JsonSerializer).Assembly,
                typeof(PicoSerDe.Core.SerializerExtensions).Assembly
            ),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        var driver = CSharpGeneratorDriver.Create(new JsonSerializerGenerator());
        return driver
            .RunGenerators(compilation)
            .GetRunResult()
            .Results.SelectMany(r => r.GeneratedSources)
            .Select(s => s.SourceText.ToString())
            .ToArray();
    }

    /// <summary>
    /// Three models in one assembly: <c>FanOut</c> carries a nested <c>Position</c> (own inner helper,
    /// so the helper must span two files) and each model throws from its own deserializer.
    /// </summary>
    private const string ManyModelsSource = """
        using System.Collections.Generic;
        using PicoJetson;

        public class Position
        {
            public double X { get; set; }
            public double Y { get; set; }
        }

        public class FanOut
        {
            public string Name { get; set; } = "";
            public Position Origin { get; set; } = new();
            public List<Position> Trail { get; set; } = new();
        }

        public class Second
        {
            public int Count { get; set; }
            public Dictionary<string, string> Map { get; set; } = new();
        }

        public static class ColdHelperProbe
        {
            public static FanOut? A(byte[] d) => JsonSerializer.Deserialize<FanOut>(d);
            public static Second? B(byte[] d) => JsonSerializer.Deserialize<Second>(d);
        }
        """;
}

public class ColdThrowMessageTests
{
    /// <summary>
    /// Every message a deserializer can raise for one document, with its offset, frozen. This is the
    /// pre-change text captured from the build before the cold helper existed; if a single character
    /// moves, this fails.
    /// <para>
    /// This is a SOURCE block literal, so it holds <c>\r\n</c> on a CRLF checkout and <c>\n</c> on an
    /// LF one, while the value it is compared against is a <c>string.Join("\n", …)</c>. The two sides
    /// are therefore compared through <see cref="TestText"/> — uniforming both, never one — instead of
    /// normalising this side alone (<c>ReplaceLineEndings</c>), which is the per-test patch that let the
    /// same bug in through the next block expectation. See <c>TestTextUniformTests</c>.
    /// </para>
    /// </summary>
    private const string Expected = """
        string-value: FormatException: Expected String value for property "Name" at offset 9
        int32-value: FormatException: Expected an integer value for property "Count" at offset 12
        int64-value: FormatException: Expected a 64-bit integer value for property "Big" at offset 10
        bool-value: FormatException: Expected a boolean value for property "Flag" at offset 11
        double-value: FormatException: Expected a floating-point number value for property "Ratio" at offset 12
        datetime-value: FormatException: Expected a DateTime value for property "When" at offset 11
        guid-value: FormatException: Expected a Guid value for property "Id" at offset 12
        decimal-value: FormatException: Expected a decimal number value for property "Price" at offset 12
        enum-value: FormatException: Expected an enum value value for property "Day" at offset 10
        element-value: FormatException: Expected an integer element at offset 15
        dict-value: OK Name= Count=0 Big=0 Flag=False Items=0 Map=1
        unexpected-member: FormatException: Unexpected property 'Zzz' at offset 8
        not-an-object: FormatException: Expected a JSON object at offset 1 but found ArrayStart.
        trailing-data: FormatException: Unexpected byte 0x78 at offset 12
        empty: FormatException: Expected a JSON object at offset 0 but found None.
        trailing-value: FormatException: Unexpected data after the document at offset 13
        items-not-array: OK Name= Count=0 Big=0 Flag=False Items=0 Map=0
        map-not-object: OK Name= Count=0 Big=0 Flag=False Items=0 Map=0
        int64-fallback: OverflowException: Arithmetic operation resulted in an overflow.
        """;

    private static readonly (string Name, byte[] Doc, JsonOptions? Opts)[] Cases =
    [
        ("string-value", Bytes("""{"Name":1}"""), null),
        ("int32-value", Bytes("""{"Count":"x"}"""), null),
        ("int64-value", Bytes("""{"Big":"x"}"""), null),
        ("bool-value", Bytes("""{"Flag":"x"}"""), null),
        ("double-value", Bytes("""{"Ratio":"x"}"""), null),
        ("datetime-value", Bytes("""{"When":"x"}"""), null),
        ("guid-value", Bytes("""{"Id":"nope"}"""), null),
        ("decimal-value", Bytes("""{"Price":"x"}"""), null),
        ("enum-value", Bytes("""{"Day":"x"}"""), null),
        ("element-value", Bytes("""{"Items":[1,"x"]}"""), null),
        ("dict-value", Bytes("""{"Map":{"a":1}}"""), null),
        ("unexpected-member", Bytes("""{"Zzz":1}"""), Strict),
        ("not-an-object", Bytes("[1,2]"), null),
        ("trailing-data", Bytes("""{"Count":1} x"""), null),
        ("empty", Array.Empty<byte>(), null),
        ("trailing-value", Bytes("""{"Count":1} 7"""), null),
        ("items-not-array", Bytes("""{"Items":1}"""), null),
        ("map-not-object", Bytes("""{"Map":1}"""), null),
        ("int64-fallback", Bytes("""{"Count":3000000000}"""), null),
    ];

    private static JsonOptions Strict =>
        new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private static byte[] Bytes(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    [Test]
    public async Task ColdThrowMessages_AreFrozen()
    {
        var actual = string.Join("\n", Cases.Select(c => $"{c.Name}: {Outcome(c.Doc, c.Opts)}"));
        await Assert
            .That(TestText.Uniform(actual))
            .IsEqualTo(TestText.Uniform(Expected))
            .Because(TestText.Explain(actual, Expected));
    }

    private static string Outcome(byte[] doc, JsonOptions? opts)
    {
        try
        {
            var v = JsonSerializer.Deserialize<G3ColdModel>(doc, opts);
            return "OK "
                + (
                    v is null
                        ? "null"
                        : string.Create(
                            CultureInfo.InvariantCulture,
                            $"Name={v.Name} Count={v.Count} Big={v.Big} Flag={v.Flag} Items={v.Items.Count} Map={v.Map.Count}"
                        )
                );
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }
}

// ── CS0436: a fixed helper name collides across assemblies when InternalsVisibleTo is involved ──
//
// Reported by a downstream repository that upgraded to 2026.18.0 and got ten CS0436 warnings: the type
// '__PicoSerDe_ColdJson' generated into its own assembly conflicted with the imported one from the
// library it references, because that library grants InternalsVisibleTo to its test project.
//
// The gen-cold reasoning was "nothing outside this assembly can name an internal type". That is false
// as soon as InternalsVisibleTo makes the grant: the consumer's test project sees BOTH its own generated
// helper and the library's, in the same namespace (the global one), under the same name.
//
// CS0436 is a warning and the compiler silently picks one, so this was safe only by coincidence - both
// copies were byte-identical. One upstream edit to the helper and the consumer silently uses the stale
// one, with nothing red anywhere.

/// <summary>
/// Two assemblies, one granting <c>InternalsVisibleTo</c> to the other, must not both declare a
/// generated helper under the same fully-qualified name.
/// </summary>
public class ColdHelperCrossAssemblyTests
{
    /// <summary>
    /// The regression: generate for two assemblies that differ only in name, then ask whether any
    /// generated type name is declared by both. The names are compared as the compiler would see them -
    /// namespace plus class - so a fix that only renames the class but leaves it in the global
    /// namespace still collides with another global-namespace class of that name.
    /// </summary>
    [Test]
    public async Task TwoAssemblies_DoNotDeclareTheSameHelperName()
    {
        var a = DeclaredHelperNames(RunFor("LibraryAsm"));
        var b = DeclaredHelperNames(RunFor("ConsumerAsm"));

        await Assert
            .That(a.Length)
            .IsGreaterThan(0)
            .Because("the fixture must actually declare a helper, or the comparison is vacuous");

        await Assert
            .That(a.Intersect(b, StringComparer.Ordinal).ToArray())
            .IsEmpty()
            .Because(
                "the same fully-qualified helper name in two assemblies becomes CS0436 the moment one of "
                    + "them grants InternalsVisibleTo and the other is its consumer; the consumer then "
                    + "sees two identical declarations and the compiler picks one silently. Declared by "
                    + "'LibraryAsm': "
                    + string.Join(", ", a)
                    + " - by 'ConsumerAsm': "
                    + string.Join(", ", b)
            );
    }

    /// <summary>
    /// And the declaration must be reachable from a call site in the SAME assembly without a using:
    /// the fix has to keep the helper resolvable from the user's own namespace, which is the reason the
    /// name was global in the first place. A rename that only adds a suffix passes the test above and
    /// still fails to compile here.
    /// </summary>
    [Test]
    public async Task Helper_IsStillCallableFromTheUsersOwnNamespace()
    {
        var files = RunFor("CallableAsm");
        var compilation = CompileWith("CallableAsm", files);

        await Assert
            .That(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray())
            .IsEmpty()
            .Because(
                "the generated helper must stay reachable from user-namespace call sites without an "
                    + "added using; errors: "
                    + string.Join(
                        " | ",
                        compilation
                            .GetDiagnostics()
                            .Where(d => d.Severity == DiagnosticSeverity.Error)
                            .Select(d => d.GetMessage(CultureInfo.InvariantCulture))
                    )
            );
    }

    /// <summary>
    /// Namespaces plus class name, for every generated <c>class</c> whose name starts with the product
    /// prefix - the shape a reader would have to type to reach it.
    /// </summary>
    private static string[] DeclaredHelperNames(string[] files)
    {
        var names = new List<string>();
        foreach (var file in files)
        {
            var ns =
                System.Text.RegularExpressions.Regex.Match(file, @"^namespace\s+([\w.]+)\s*;", System.Text.RegularExpressions.RegexOptions.Multiline)
                    is { Success: true } m
                    ? m.Groups[1].Value
                    : "";
            foreach (
                System.Text.RegularExpressions.Match c in System.Text.RegularExpressions.Regex.Matches(
                    file,
                    @"^(?:internal|public)\s+static\s+class\s+(__PicoSerDe_\w+)",
                    System.Text.RegularExpressions.RegexOptions.Multiline
                )
            )
                names.Add(ns.Length == 0 ? c.Groups[1].Value : ns + "." + c.Groups[1].Value);
        }
        return names.ToArray();
    }

    private static string[] RunFor(string assemblyName)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(CallableSource, new CSharpParseOptions(LanguageVersion.Latest))],
            RoslynProbe.PlatformReferences(typeof(JsonSerializer).Assembly, typeof(PicoSerDe.Core.SerializerExtensions).Assembly),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        var driver = CSharpGeneratorDriver.Create(new JsonSerializerGenerator());
        return driver
            .RunGenerators(compilation)
            .GetRunResult()
            .Results.SelectMany(r => r.GeneratedSources)
            .Select(s => s.SourceText.ToString())
            .ToArray();
    }

    private static CSharpCompilation CompileWith(string assemblyName, string[] generated)
    {
        var trees = generated
            .Select(g => CSharpSyntaxTree.ParseText(g, new CSharpParseOptions(LanguageVersion.Latest)))
            .ToList();
        trees.Add(CSharpSyntaxTree.ParseText(CallableSource, new CSharpParseOptions(LanguageVersion.Latest)));
        return CSharpCompilation.Create(
            assemblyName,
            trees,
            RoslynProbe.PlatformReferences(typeof(JsonSerializer).Assembly, typeof(PicoSerDe.Core.SerializerExtensions).Assembly),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
    }

    /// <summary>A model in the USER's namespace, so the call site is not already inside a helper ns.</summary>
    private const string CallableSource = """
        using System.Collections.Generic;
        using PicoJetson;

        namespace UserNs;

        public class CallableModel
        {
            public string Name { get; set; } = "";
            public List<int> Items { get; set; } = new();
        }

        public static class CallableProbe
        {
            public static CallableModel? Run(byte[] data) => JsonSerializer.Deserialize<CallableModel>(data);
        }
        """;
}
