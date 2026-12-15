using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using PicoYaml.Gen;
using PicoSerDe.Gen;

namespace PicoSerDe.Integration.Tests;

/// <summary>
/// A <c>Dictionary&lt;string, T&gt;</c> member whose VALUE kind has no arm in the YAML
/// dictionary-value read emitter used to emit <c>Encoding.UTF8.GetString(...)</c> assigned to a
/// <c>double</c>/<c>bool</c>/… slot — <b>error CS0029</b> in code the consumer cannot edit. Ten
/// kinds were in that state: <c>double</c>, <c>float</c>, <c>bool</c>, <c>decimal</c>,
/// <c>Guid</c>, <c>DateTime</c>, <c>TimeSpan</c>, <c>DateOnly</c>, <c>TimeOnly</c>, <c>enum</c>.
/// <para>
/// <b>Which verdict this is (format capability rule).</b> INI carries a value as opaque text, so
/// every one of those kinds is expressible in the format (S9 x ini is ✅ in the matrix) — what is
/// missing is OUR emitter arm. So this is a ⏸ DEBT (<c>PICOSERDE006</c>, the shared descriptor
/// whose message carries a <c>reopen:</c> pointer), never a claim that the format cannot hold the
/// member: the report must not blame YAML and must not send the reader off to change a type that
/// is perfectly expressible.
/// </para>
/// <para>
/// <b>The fix, copied from JSON's shape rather than a second invention.</b> JSON already reports
/// this through <c>GenInfrastructure.ReportMemberKindNotEmittable</c> (PICOSERDE006) and switches
/// its last-resort emit arm to a throw. INI takes the same two halves: a <c>GenerateAll</c>
/// pre-scan reports PICOSERDE006 for the member and drops it before any emitter sees it (the same
/// drop-and-report shape <c>PICOSERDE008</c> already uses for an unwritable key), and the read
/// switch's catch-all becomes a throw so a future kind without an arm can never again emit a
/// non-compiling assignment.
/// </para>
/// <para>
/// <b>The value-level encoding is NOT this.</b> INI's comma-joined scalar list
/// (<c>V = 1,2,3</c>, the value-level exception in <c>AGENTS.md</c>) is untouched: its emitter
/// path and its round-trip tests stay as they are. Only the dictionary-VALUE position changes.
/// </para>
/// </summary>
public class YamlDictValueGapTests
{
    private const string Id = "PICOSERDE006";

    /// <summary>The member under test; asserted ABSENT from the generated code.</summary>
    private const string Dropped = "Values";

    /// <summary>The healthy sibling; asserted PRESENT, so the drop is about the one member.</summary>
    private const string Healthy = "TextField";

    private const string EnumDecl = "public enum ProbeColor { Red, Green }";

    /// <summary>A DTO whose second member is <c>Dictionary&lt;string, T&gt;</c>.</summary>
    private static string Source(string valueType, string extra = "") =>
        $$"""
            using System;
            using System.Collections.Generic;
            using PicoYaml;

            {{extra}}

            [PicoYamlSerializable]
            public partial class ProbeDoc
            {
                public string {{Healthy}} { get; set; } = "";

                public Dictionary<string, {{valueType}}> {{Dropped}} { get; set; } = new();
            }
            """;

    private static string Generated(GeneratorDriverRunResult run) =>
        string.Join(
            "\n",
            run.Results.SelectMany(r => r.GeneratedSources).Select(g => g.SourceText.ToString())
        );

    /// <summary>
    /// The model plus every generated tree, compiled: the assertion that was RED with CS0029 for
    /// all ten kinds before the fix.
    /// </summary>
    private static string[] CompileErrors(string source, GeneratorDriverRunResult generated)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "YamlDictGapProbeAsm",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            AllFormatReferences.References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        var trees = generated
            .Results.SelectMany(r => r.GeneratedSources)
            .Select(g =>
                CSharpSyntaxTree.ParseText(g.SourceText.ToString(), parseOptions, g.HintName)
            );
        compilation = compilation.AddSyntaxTrees(trees);
        return compilation
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Id + ": " + d.GetMessage())
            .ToArray();
    }

    /// <summary>
    /// One kind: it compiles, it reports exactly one PICOSERDE006 with the ⏸ wording and a
    /// <c>reopen:</c> pointer, and the member is dropped while its sibling is emitted.
    /// </summary>
    private static async Task AssertMissingArm(
        string valueType,
        string expectedKind,
        string? customEnum = null
    )
    {
        var source = Source(valueType, customEnum ?? "");
        var run = SilentDropDiagnosticTests.RunGenerator(new YamlSerializerGenerator(), source);
        var diagnostics = run.Diagnostics.ToArray();
        var generated = Generated(run);
        var errors = CompileErrors(source, run);

        await Assert
            .That(errors)
            .IsEmpty()
            .Because(
                $"the emitted INI code for Dictionary<string,{valueType}> must compile — "
                    + "CS0029 was the defect this arm exists to close. Errors: "
                    + string.Join(" | ", errors)
            );

        var mine = diagnostics.Where(d => d.Id == Id).ToArray();

        await Assert
            .That(mine.Length)
            .IsEqualTo(1)
            .Because(
                $"exactly one {Id} must be reported for the dictionary value kind '{expectedKind}'; "
                    + "ids seen: "
                    + string.Join(", ", diagnostics.Select(d => d.Id))
                    + " || MESSAGES: "
                    + string.Join(" || ", diagnostics.Select(d => d.ToString()))
            );

        await Assert
            .That(mine[0].Severity)
            .IsEqualTo(DiagnosticSeverity.Warning)
            .Because(
                "a dropped member is a warning in the build log (PICOSERDE003/004/006 contract)"
            );

        await Assert
            .That(mine[0].Location.Kind)
            .IsEqualTo(LocationKind.None)
            .Because(
                "the drop is decided in GenerateAll from the TypeInfo (strings, no symbols), so "
                    + "Location.None is the documented channel for PICOSERDE001/006/008"
            );

        var message = mine[0].GetMessage();

        await Assert
            .That(message.StartsWith(FormatCapabilities.DeferredMarker, StringComparison.Ordinal))
            .IsTrue()
            .Because(
                "INI can express this value (S9 x ini is ✅); the missing arm is OUR debt, so the "
                    + "message must carry the ⏸ marker: "
                    + message
            );

        await Assert
            .That(message)
            .Contains("reopen:")
            .Because("a ⏸ debt points at what reopens it: " + message);

        await Assert
            .That(message)
            .Contains("not a limit of the yaml format")
            .Because("the wording must not blame the format: " + message);

        await Assert
            .That(message)
            .DoesNotContain("cannot be represented by the ini format")
            .Because(
                "the ⛔ wording would be a false statement about the FORMAT — INI holds a scalar "
                    + "value as text: "
                    + message
            );

        await Assert
            .That(message)
            .Contains(expectedKind)
            .Because("the message must name the kind that has no arm: " + message);

        await Assert
            .That(message)
            .Contains(Dropped)
            .Because("the message must name the member: " + message);

        await Assert
            .That(generated)
            .DoesNotContain(Dropped)
            .Because(
                "the member has no emitter arm, so it is dropped from the serializer — keeping it "
                    + "would keep emitting the non-compiling code the diagnostic just refused"
            );

        await Assert
            .That(generated)
            .Contains(Healthy)
            .Because("dropping the unsupported member must not touch the rest of the type");
    }

    // ── the ten kinds that had no dict-value read arm ─────────────────────────────

    [Test]
    public async Task Yaml_DictValue_double_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("double", "float64");

    [Test]
    public async Task Yaml_DictValue_float_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("float", "float32");

    [Test]
    public async Task Yaml_DictValue_bool_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("bool", "boolean");

    [Test]
    public async Task Yaml_DictValue_decimal_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("decimal", "decimal");

    [Test]
    public async Task Yaml_DictValue_Guid_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("Guid", "guid");

    [Test]
    public async Task Yaml_DictValue_DateTime_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("DateTime", "datetime");

    [Test]
    public async Task Yaml_DictValue_TimeSpan_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("TimeSpan", "timespan");

    [Test]
    public async Task Yaml_DictValue_DateOnly_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("DateOnly", "dateonly");

    [Test]
    public async Task Yaml_DictValue_TimeOnly_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("TimeOnly", "timeonly");

    [Test]
    public async Task Yaml_DictValue_enum_ReportsPICOSERDE006_AndDropsTheMember() =>
        await AssertMissingArm("ProbeColor", "enum", EnumDecl);

    // ── the boundary: kinds that DO have an arm stay silent and emitted ───────────

    [Test]
    public async Task Yaml_DictValueKindsWithAnArm_AreEmitted_AndNotReported()
    {
        foreach (
            var valueType in new[]
            {
                "string",
                "int",
                "long",
                "short",
                "ushort",
                "byte",
                "sbyte",
                "uint",
                "ulong",
                "object",
            }
        )
        {
            var source = Source(valueType);
            var run = SilentDropDiagnosticTests.RunGenerator(new YamlSerializerGenerator(), source);
            var generated = Generated(run);
            var errors = CompileErrors(source, run);

            await Assert
                .That(errors)
                .IsEmpty()
                .Because(
                    $"Dictionary<string,{valueType}> has a read arm: {string.Join(" | ", errors)}"
                );

            await Assert
                .That(run.Diagnostics.Select(d => d.Id).ToArray())
                .DoesNotContain(Id)
                .Because(
                    $"Dictionary<string,{valueType}> has a dict-value read arm, so PICOSERDE006 "
                        + "must stay silent — a rule that fired on the supported kinds would break "
                        + "real configuration models"
                );

            await Assert
                .That(generated)
                .Contains(Dropped)
                .Because($"Dictionary<string,{valueType}> must still be emitted");
        }
    }

    // ── the wiring half: the report site is called, and from the generation path ───

    /// <summary>
    /// Deleting the single <c>ReportMemberKindNotEmittable</c> call, or unhooking the pre-scan
    /// from <c>GenerateAll</c>, is the measured ablation this pins — the behavioural tests above
    /// go red for the first, this one for the second (a pre-scan that is defined but never
    /// invoked is the "implemented, never called" state).
    /// </summary>
    [Test]
    public async Task Yaml_Prescan_IsWiredIntoGenerateAll_AndTheSiteCallsTheSharedReport()
    {
        var root = TestRepo.Root();
        var path = Path.Combine(root, "PicoYaml/src/PicoYaml.Gen/YamlSerializerGenerator.cs");
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();

        static InvocationExpressionSyntax[] Invocations(SyntaxNode node, string name) =>
            node.DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Where(call =>
                    call.Expression switch
                    {
                        IdentifierNameSyntax id => id.Identifier.Text == name,
                        MemberAccessExpressionSyntax access => access.Name.Identifier.Text == name,
                        _ => false,
                    }
                )
                .ToArray();

        var reportCalls = Invocations(tree, "ReportMemberKindNotEmittable");
        await Assert
            .That(reportCalls.Length)
            .IsEqualTo(1)
            .Because(
                "exactly one site in the YAML generator reports PICOSERDE006 (the pre-scan "
                    + "deduplicates per member); zero is the measured silent ablation"
            );

        var prescan = Invocations(tree, "DropMembersWithoutAnEmitter");
        await Assert
            .That(prescan.Length)
            .IsEqualTo(1)
            .Because("the pre-scan must be called once, from the generation entry");

        var owner = prescan[0].FirstAncestorOrSelf<MethodDeclarationSyntax>();
        await Assert.That(owner).IsNotNull();
        await Assert
            .That(owner!.Identifier.Text)
            .IsEqualTo("GenerateAll")
            .Because("inside any other method the pre-scan never runs on a real build");
        await Assert
            .That(
                owner
                    .DescendantNodes()
                    .OfType<InvocationExpressionSyntax>()
                    .Any(i => i.ToString().Contains("spc.AddSource"))
            )
            .IsTrue()
            .Because("GenerateAll is the method that registers the generated sources");
    }
}
