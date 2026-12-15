using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PicoSerDe.TestSupport;
using PicoToml;
using PicoToml.Gen;

namespace PicoToml.Tests;

/// <summary>
/// PICOSERDE006 for TOML: a member whose C# kind has no arm in this generator's emit switches is
/// DROPPED and reported, instead of being emitted as code that does not compile.
/// <para>
/// <b>What was measured before this existed.</b> A per-cell matrix (30 element types × four
/// positions: <c>List&lt;T&gt;</c>, <c>Dictionary&lt;string,T&gt;</c>, <c>T[]</c>,
/// <c>List&lt;List&lt;T&gt;&gt;</c>) left these TOML cells red, all in the consumer's build and
/// none with a diagnostic: <c>List&lt;decimal|Guid|DateTime|TimeSpan|DateOnly|TimeOnly|enum&gt;</c>
/// and the same seven as <c>T[]</c> — CS1503, because the leaf emitter's <c>default:</c> appended
/// <c>Encoding.UTF8.GetString(r.ValueSpan)</c>, a string, to a list that is not a list of strings;
/// <c>Dictionary&lt;string, …&gt;</c> with a <c>float|decimal|Guid|DateTime|TimeSpan|DateOnly|
/// TimeOnly|enum</c> VALUE — CS0029, because the inline-table reader's arm list was missing
/// <c>float32</c> and three of the four dictionary-value switches were missing the rest; and
/// <c>char[]</c>/<c>List&lt;List&lt;char&gt;&gt;</c> — <c>char</c> is named <c>object</c> by the
/// shared resolver for a format without <c>Decision.ScalarKindResolves</c>, so TOML wrote an empty
/// table per element and read back <c>'\0'</c>.
/// </para>
/// <para>
/// <b>The verdict is ⏸, not ⛔.</b> TOML holds every one of these shapes — a scalar is a value and
/// a number is a number — so the missing arm is this generator's debt, with a <c>reopen:</c>
/// pointer; the message must never blame the format. That is why these tests assert the wording
/// as well as the id: a "cannot be represented by the toml format" sentence would be a lie in the
/// direction the repository's format-capability rule forbids.
/// </para>
/// <para>
/// <b>What each cell must satisfy</b> (the brief's three, per cell, not sampled):
/// ① the emitted code COMPILES (it was CS#### before); ② <c>PICOSERDE006</c> is reported for the
/// member; ③ the member is DROPPED — absent from the generated serializer, and the rest of the
/// document still writes and reads.
/// </para>
/// </summary>
public class TomlMemberKindGapTests
{
    private const string Id = "PICOSERDE006";

    /// <summary>The member name every case in this file gives the gap position.</summary>
    private const string Member = "V";

    // ── the cell matrix: sequence leaves (List<T> and T[] are the same leaf emitter) ─────

    [Test]
    [Arguments("System.Collections.Generic.List<decimal>")]
    [Arguments("System.Collections.Generic.List<System.Guid>")]
    [Arguments("System.Collections.Generic.List<System.DateTime>")]
    [Arguments("System.Collections.Generic.List<System.TimeSpan>")]
    [Arguments("System.Collections.Generic.List<System.DateOnly>")]
    [Arguments("System.Collections.Generic.List<System.TimeOnly>")]
    [Arguments("System.Collections.Generic.List<ElemEnum>")]
    [Arguments("decimal[]")]
    [Arguments("System.Guid[]")]
    [Arguments("System.DateTime[]")]
    [Arguments("System.TimeSpan[]")]
    [Arguments("System.DateOnly[]")]
    [Arguments("System.TimeOnly[]")]
    [Arguments("ElemEnum[]")]
    public async Task SequenceLeafWithoutAnArm_CompilesReportsPicoserde006AndDropsTheMember(
        string declared
    )
    {
        var result = Generate($"public {declared} {Member} {{ get; set; }} = default!;");

        await ThenGapIsReportedAndDropped(result, declared);
    }

    // ── char: resolved as an unnamed scalar OBJECT, so it must be a gap and not an empty table

    [Test]
    [Arguments("char[]")]
    [Arguments("System.Collections.Generic.List<char>")]
    [Arguments("System.Collections.Generic.List<System.Collections.Generic.List<char>>")]
    public async Task CharWithoutAnyArm_CompilesReportsPicoserde006AndDropsTheMember(
        string declared
    )
    {
        var result = Generate($"public {declared} {Member} {{ get; set; }} = default!;");

        await ThenGapIsReportedAndDropped(result, declared);
    }

    // ── a dictionary element: the CS0400 cell (its TomlDictInner helper was never generated)

    [Test]
    public async Task DictionaryElement_IsAGapNotACs0400()
    {
        const string declared =
            "System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, int>>";

        var result = Generate($"public {declared} {Member} {{ get; set; }} = default!;");

        await ThenGapIsReportedAndDropped(result, declared);
    }

    // ── the dictionary VALUE axis, all eight measured cells ──────────────────────────────

    [Test]
    [Arguments("float")]
    [Arguments("decimal")]
    [Arguments("System.Guid")]
    [Arguments("System.DateTime")]
    [Arguments("System.TimeSpan")]
    [Arguments("System.DateOnly")]
    [Arguments("System.TimeOnly")]
    [Arguments("ElemEnum")]
    public async Task DictionaryValueWithoutAnArm_CompilesReportsPicoserde006AndDropsTheMember(
        string valueType
    )
    {
        var declared = $"System.Collections.Generic.Dictionary<string, {valueType}>";

        var result = Generate($"public {declared} {Member} {{ get; set; }} = default!;");

        await ThenGapIsReportedAndDropped(result, declared);
    }

    // ── the wording, and how many times it is said ───────────────────────────────────────

    /// <summary>
    /// ⏸ and a <c>reopen:</c> pointer, and NOT a claim about the format. One report per member:
    /// a second one would be noise the reader has to filter, and zero is the silent failure this
    /// whole file exists to prevent (the counter-example ablation: deleting the
    /// <c>ReportMemberKindNotEmittable</c> call turns every case above red).
    /// </summary>
    [Test]
    public async Task TheMessage_IsTheSharedDeferredVerdict_WithAReopenPointer()
    {
        var result = Generate(
            "public System.Collections.Generic.List<decimal> V { get; set; } = default!;"
        );

        var messages = result
            .Diagnostics.Where(d => d.Id == Id)
            .Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();

        await Assert.That(messages.Length).IsEqualTo(1);
        var message = messages[0] ?? string.Empty;
        await Assert
            .That(message)
            .Contains("⏸")
            .Because("the verdict is our debt, not a format limit");
        await Assert
            .That(message)
            .Contains("reopen:")
            .Because("a ⏸ with no pointer is a shrug; the shared message must carry one");
        await Assert
            .That(message)
            .Contains("not a limit of the toml format")
            .Because(
                "the format CAN hold this shape — saying otherwise breaks the capability rule"
            );
        await Assert
            .That(message)
            .DoesNotContain("cannot be represented")
            .Because("that is PICOSERDE004's ⛔ wording, and it would be false here");
        await Assert
            .That(message)
            .Contains("kind 'decimal'")
            .Because(
                "the kind named must be the ELEMENT kind the emit switch switches on, not the "
                    + "member's own `list`"
            );
    }

    // ── the other direction: no false positive on the kinds that DO have an arm ──────────

    [Test]
    [Arguments("System.Collections.Generic.List<double>")]
    [Arguments("System.Collections.Generic.List<int>")]
    [Arguments("System.Collections.Generic.List<object>")]
    [Arguments("System.Collections.Generic.List<ElemObj>")]
    [Arguments("System.Collections.Generic.List<System.Collections.Generic.List<int>>")]
    [Arguments("System.Collections.Generic.Dictionary<string, double>")]
    [Arguments("System.Collections.Generic.Dictionary<string, string>")]
    [Arguments("System.Collections.Generic.Dictionary<string, bool>")]
    [Arguments("System.Collections.Generic.Dictionary<string, object>")]
    [Arguments("System.Collections.Generic.Dictionary<string, List<int>>")]
    [Arguments("System.Collections.Generic.Dictionary<string, ElemObj>")]
    [Arguments("System.Collections.Generic.List<ZeroMemberMark>")]
    public async Task KindWithAnArm_IsEmittedAndNotReported(string declared)
    {
        var result = Generate($"public {declared} {Member} {{ get; set; }} = default!;");

        await Assert.That(result.Ids).DoesNotContain(Id);
        await Assert
            .That(result.Generated)
            .Contains($"\"{Member}\"u8")
            .Because("the member must still be written");
        await Assert.That(result.Errors).IsEmpty();
    }

    // ── the behavioural half: the dropped member is GONE and the document still round-trips ──

    /// <summary>
    /// The generated-code half of "dropped, and the rest of the document still writes and reads":
    /// a real model in this test assembly, so the generator runs for the real compilation.
    /// <c>Prices</c> has no arm (List&lt;decimal&gt;) and <c>K</c> does.
    /// </summary>
    [Test]
    public async Task ARoundTrip_WritesAndReadsTheRestOfTheDocument_WithoutTheDroppedMember()
    {
        var doc = new TomlGapDoc
        {
            K = "k",
            Prices = new List<decimal> { 1.5m, 2.5m },
        };

        var bytes = TomlSerializer.SerializeToUtf8Bytes(doc);
        var text = Encoding.UTF8.GetString(bytes);
        var back = TomlSerializer.Deserialize<TomlGapDoc>(bytes);

        await Assert.That(text).Contains("K = \"k\"");
        await Assert
            .That(text)
            .DoesNotContain("Prices")
            .Because("the member is dropped at generation time, so it is never written");
        await Assert.That(back).IsNotNull();
        await Assert.That(back!.K).IsEqualTo("k");
        await Assert
            .That(back!.Prices.Count)
            .IsEqualTo(0)
            .Because("the reader leaves a dropped member at whatever the model initialised it to");
    }

    // ── the harness ──────────────────────────────────────────────────────────────────────

    private sealed record GapResult(
        string[] Ids,
        Diagnostic[] Diagnostics,
        string Generated,
        string[] Errors
    );

    /// <summary>
    /// Compiles ONE model whose <paramref name="memberDeclaration"/> is the gap position, runs
    /// the generator, and then COMPILES the emitted text — the "改后编译通过" half. The reference
    /// set is the whole shared framework: this is about what the emitted code says, so the
    /// reference list must not be the variable under test.
    /// </summary>
    private static GapResult Generate(string memberDeclaration)
    {
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using PicoToml;

            namespace Probe;

            public enum ElemEnum { A, B, C }

            public class ElemObj
            {
                public string Name { get; set; } = string.Empty;
                public int N { get; set; }
            }

            public sealed class ZeroMemberMark { }

            public class GapDoc
            {
                public string K { get; set; } = "k";
                {{memberDeclaration}}
            }

            public static class Probe
            {
                public static byte[] Run(GapDoc d) => TomlSerializer.SerializeToUtf8Bytes(d);
                public static GapDoc Back(byte[] b) => TomlSerializer.Deserialize<GapDoc>(b);
            }
            """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "MemberKindGapAsm",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            RoslynProbe.AllPlatformReferences(
                typeof(TomlSerializer).Assembly,
                typeof(PicoSerDe.Core.SerializerExtensions).Assembly
            ),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: true,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );

        var driver = CSharpGeneratorDriver.Create(
            [new TomlSerializerGenerator().AsSourceGenerator()],
            parseOptions: parseOptions
        );
        var result = driver.RunGenerators(compilation).GetRunResult();
        var generated = string.Concat(
            result.GeneratedTrees.Select(tree => tree.GetText().ToString())
        );

        var withGenerated = compilation.AddSyntaxTrees(
            result.GeneratedTrees.Select(tree =>
                CSharpSyntaxTree.ParseText(tree.GetText().ToString(), parseOptions, tree.FilePath)
            )
        );
        var errors = withGenerated
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToArray();

        return new GapResult(
            result.Diagnostics.Select(d => d.Id).ToArray(),
            result.Diagnostics.ToArray(),
            generated,
            errors
        );
    }

    /// <summary>
    /// The three per-cell requirements, in the order a failure is easiest to read: it compiles;
    /// it says PICOSERDE006 once; the member is gone from the emitted text.
    /// </summary>
    private static async Task ThenGapIsReportedAndDropped(GapResult result, string declared)
    {
        await Assert
            .That(result.Errors)
            .IsEmpty()
            .Because($"'{declared}' must compile now — it was CS1503/CS0029 before");
        await Assert.That(result.Errors.Length).IsEqualTo(0);

        var reports = result.Ids.Where(id => id == Id).ToArray();
        await Assert
            .That(reports.Length)
            .IsEqualTo(1)
            .Because($"'{declared}' must be reported exactly once");

        await Assert
            .That(result.Generated)
            .DoesNotContain($"\"{Member}\"u8")
            .Because("a reported member is dropped, not written");
        await Assert
            .That(result.Generated)
            .DoesNotContain($".{Member} ")
            .Because("the reader must not touch a dropped member either");
        await Assert
            .That(result.Generated)
            .Contains("\"K\"u8")
            .Because("the rest is still emitted");

        // The kind named is the ELEMENT kind the emit switch switches on, not the member's own
        // container kind: "kind 'list'" would send the reader to the wrong switch, and "list" is
        // the member TypeKind the drop predicate was asked about.
        var message =
            result
                .Diagnostics.Where(d => d.Id == Id)
                .Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
                .SingleOrDefault()
            ?? string.Empty;
        await Assert.That(message).DoesNotContain("kind 'list'");
        await Assert.That(message).DoesNotContain("kind 'array'");
        await Assert
            .That(message)
            .Contains("Member 'V'")
            .Because("the message names the member, and the declared type beside it");
    }
}

/// <summary>
/// The real model for the round-trip half. Namespace-level, because the generator skips nested
/// types. <c>Prices</c> is the gap (PICOSERDE006, dropped); <c>K</c> is not.
/// </summary>
public class TomlGapDoc
{
    public string K { get; set; } = "k";
    public List<decimal> Prices { get; set; } = new();
}
