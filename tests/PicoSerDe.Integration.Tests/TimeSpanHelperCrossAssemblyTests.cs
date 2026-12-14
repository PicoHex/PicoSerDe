using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using PicoJetson.Gen;
using PicoSerDe.TestSupport;

namespace PicoSerDe.Integration.Tests;

/// <summary>
/// CS0436 for the <b>TimeSpan span-read helper</b> — the second helper to need an assembly-scoped name,
/// and the one place the first fix (18.1, <c>__PicoSerDe_ColdJson_&lt;asm&gt;</c>) had not reached.
/// <para>
/// <b>The defect.</b> The helper that owns the <c>stackalloc char[128]</c> was named
/// <c>__PicoSerDe_TimeSpanSpanRead_&lt;format&gt;</c> — format-scoped and nothing else, so every
/// assembly on earth that deserializes a <c>TimeSpan</c> from JSON emitted the SAME name. That looks
/// safe because the class is <c>internal</c>, and it is not: a library that grants
/// <c>InternalsVisibleTo</c> hands its internals to its consumer, whose compilation then sees BOTH its
/// own generated helper and the library's under one name in the global namespace. The compiler reports
/// <b>CS0436</b> — a <i>warning</i> — and silently picks one copy. Byte-identical copies hid it; the
/// first edit to either helper would have made a consumer run the stale one with nothing red anywhere.
/// </para>
/// <para>
/// <b>What is pinned here, and how.</b> A library and its test project are compiled in-process with the
/// real generator, in the shape the collision was reported in: the model (a <c>List&lt;TimeSpan&gt;</c>
/// member plus a string member whose read throws, so BOTH helpers are declared and called) lives in the
/// library, and BOTH assemblies serialize it with a real call site — the generator is usage-driven, so
/// a type that is merely declared would emit nothing and the comparison would be vacuous. Three
/// properties are asserted: the two assemblies' names differ
/// (<see cref="TwoAssemblies_DeclareTheHelpersUnderDifferentNames"/>), each name carries the assembly it
/// was generated into (<see cref="TheEmittedNames_CarryTheAssemblyTheyWereGeneratedInto"/>), and the
/// literal reproduction — the consumer compiled against the library's emitted image reports no CS0436
/// (<see cref="ConsumerCompiledAgainstTheLibrary_ReportsNoCS0436"/>).
/// </para>
/// <para>
/// <b>And the meta control, which is not optional.</b> A test asserting "no CS0436" passes just as
/// happily when the harness cannot produce a CS0436 at all — a wrong reference set, an
/// <c>InternalsVisibleTo</c> whose assembly name does not match, a warning filtered out.
/// <see cref="TheHarnessReportsCS0436_WhenALibraryReallyDeclaresTheName"/> therefore makes the library
/// declare the very name the consumer's own generator emits (read off the consumer's output, not
/// spelled here) and demands the warning. If that control ever stops seeing one, the three tests above
/// are measuring air.
/// </para>
/// </summary>
[NotInParallel("GenInfrastructure.AssemblyPrefix")]
public class TimeSpanHelperCrossAssemblyTests
{
    /// <summary>
    /// The library plus its test project — the ordinary shape, and the one the collision was reported
    /// in. The two names differ only in their last segment and both carry a '.', so the sanitization the
    /// generator applies (<c>GenPipeline.AssemblyName</c>: '.' → '_') is part of what has to survive.
    /// </summary>
    private const string LibraryAssembly = "SharedLib";
    private const string ConsumerAssembly = "SharedLib.Tests";

    private static readonly Assembly JsonAssembly = typeof(PicoJetson.JsonSerializer).Assembly;
    private static readonly Assembly CoreAssembly =
        typeof(PicoSerDe.Core.SerializerExtensions).Assembly;

    /// <summary>The prefix the TimeSpan helper's name starts with, before the assembly scope.</summary>
    private const string TimeSpanHelperPrefix = "__PicoSerDe_TimeSpanSpanRead_Json_";

    private const string ColdHelperPrefix = "__PicoSerDe_ColdJson_";

    // ── the collision, named twice ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Two assemblies of one solution must not declare the TimeSpan helper — or any other generated
    /// type — under one name. This is the property CS0436 is about, stated without the compiler: the
    /// same fully-qualified <c>internal</c> name in two assemblies is invisible while both copies are
    /// byte-identical and becomes a silent wrong-copy the day they diverge.
    /// </summary>
    [Test]
    public async Task TwoAssemblies_DeclareTheHelpersUnderDifferentNames()
    {
        var (library, consumer) = await Pair();

        // Non-vacuity: the fixture has to make the generator emit these two helpers at all.
        await Assert
            .That(
                library.Types.Any(t => t.StartsWith(TimeSpanHelperPrefix, StringComparison.Ordinal))
            )
            .IsTrue()
            .Because(
                "the fixture must make the generator emit the TimeSpan span-read helper, or the "
                    + "comparison below is vacuous. Declared by '"
                    + LibraryAssembly
                    + "': "
                    + Join(library.Types)
            );
        await Assert
            .That(library.Types.Any(t => t.StartsWith(ColdHelperPrefix, StringComparison.Ordinal)))
            .IsTrue()
            .Because(
                "the fixture must also make the generator emit the cold-throw helper, because BOTH "
                    + "helpers are assembly-scoped and a fix that reached only one of them would leave "
                    + "the other colliding. Declared by '"
                    + LibraryAssembly
                    + "': "
                    + Join(library.Types)
            );

        await Assert
            .That(library.Errors)
            .IsEmpty()
            .Because(
                "'"
                    + LibraryAssembly
                    + "' emits code that does not compile: "
                    + Join(library.Errors)
            );
        await Assert
            .That(consumer.Errors)
            .IsEmpty()
            .Because(
                "'"
                    + ConsumerAssembly
                    + "' emits code that does not compile: "
                    + Join(consumer.Errors)
            );

        var shared = library.Types.Intersect(consumer.Types, StringComparer.Ordinal).ToArray();
        await Assert
            .That(shared)
            .IsEmpty()
            .Because(
                "a generated type declared by BOTH assemblies is CS0436 the moment the library grants "
                    + "InternalsVisibleTo to its consumer, and the compiler silently picks one copy. "
                    + "Declared by both: "
                    + Join(shared)
                    + " - by '"
                    + LibraryAssembly
                    + "': "
                    + Join(library.Types)
                    + " - by '"
                    + ConsumerAssembly
                    + "': "
                    + Join(consumer.Types)
            );
    }

    /// <summary>
    /// And the scope is the ASSEMBLY, not merely "something that differs": each emitted name ends with
    /// its own assembly's sanitized name, and the emitted FILE name says the same thing. A suffix that
    /// did not name the assembly would pass the disjointness test above and still collide the day a
    /// third assembly generated the same shape.
    /// </summary>
    [Test]
    public async Task TheEmittedNames_CarryTheAssemblyTheyWereGeneratedInto()
    {
        var (library, consumer) = await Pair();

        foreach (
            var (shape, assembly) in new[]
            {
                (library, LibraryAssembly),
                (consumer, ConsumerAssembly),
            }
        )
        {
            var scope = Sanitized(assembly);

            await Assert
                .That(shape.Types.Contains(TimeSpanHelperPrefix + scope, StringComparer.Ordinal))
                .IsTrue()
                .Because(
                    $"'{assembly}' must declare the TimeSpan helper under its own assembly scope "
                        + $"({TimeSpanHelperPrefix + scope}); declared: "
                        + Join(shape.Types)
                );
            await Assert
                .That(shape.Types.Contains(ColdHelperPrefix + scope, StringComparer.Ordinal))
                .IsTrue()
                .Because(
                    $"'{assembly}' must declare the cold-throw helper under its own assembly scope "
                        + $"({ColdHelperPrefix + scope}); declared: "
                        + Join(shape.Types)
                );

            // The file name carries it too: a `-p:EmitCompilerGeneratedFiles` diff is how a reader sees
            // which assembly's copy a generated file is, and two identical file names is how this
            // collision stayed invisible.
            var hint = "PicoSerDeTimeSpanSpanRead_Json_" + scope + ".g.cs";
            await Assert
                .That(shape.HintNames.Contains(hint, StringComparer.Ordinal))
                .IsTrue()
                .Because(
                    $"'{assembly}' must emit the helper into {hint}; emitted files: "
                        + Join(shape.HintNames)
                );
        }
    }

    // ── the literal reproduction: the compiler's own verdict ──────────────────────────────────────

    /// <summary>
    /// The reproduction from the report, done by the compiler rather than by comparing strings: the
    /// library is compiled and emitted, the consumer is compiled <b>against its image</b> with the
    /// library granting <c>InternalsVisibleTo</c> to it, and the consumer's diagnostics must contain no
    /// CS0436 — the exact shape a downstream repository hit (library plus its test project, both
    /// serializing the library's <c>List&lt;TimeSpan&gt;</c> model).
    /// </summary>
    [Test]
    public async Task ConsumerCompiledAgainstTheLibrary_ReportsNoCS0436()
    {
        var (_, consumer) = await Pair();

        await Assert
            .That(consumer.OfId("CS0436"))
            .IsEmpty()
            .Because(
                "the consumer's own generated helpers and the library's share the global namespace "
                    + "under one name once the library grants InternalsVisibleTo, which is CS0436 - a "
                    + "warning, with the compiler silently picking one copy. Found: "
                    + Join(consumer.OfId("CS0436"))
            );

        // ...and the consumer's generated code must actually be the scoped copy: "no CS0436" is also
        // true of a compilation where the generator emitted nothing at all.
        await Assert
            .That(
                consumer.Types.Contains(
                    TimeSpanHelperPrefix + Sanitized(ConsumerAssembly),
                    StringComparer.Ordinal
                )
            )
            .IsTrue()
            .Because(
                $"'{ConsumerAssembly}' must declare its own "
                    + $"{TimeSpanHelperPrefix + Sanitized(ConsumerAssembly)}; declared: "
                    + Join(consumer.Types)
            );
    }

    /// <summary>
    /// The positive control for the test above, and the reason it can be trusted: make the LIBRARY
    /// declare the very name the consumer's own generator emits — read off the consumer's output, not
    /// spelled here, so the control cannot drift away from the convention — and the same compilation
    /// must now report CS0436. Without it, "no CS0436" could be a harness that never reports one.
    /// </summary>
    [Test]
    public async Task TheHarnessReportsCS0436_WhenALibraryReallyDeclaresTheName()
    {
        var (_, plain) = await Pair();
        var colliding = plain.Types.SingleOrDefault(t =>
            t.StartsWith(TimeSpanHelperPrefix, StringComparison.Ordinal)
        );

        await Assert
            .That(colliding)
            .IsNotNull()
            .Because(
                $"'{ConsumerAssembly}' must emit exactly one {TimeSpanHelperPrefix}* type for this "
                    + "control to have a name to collide with; declared: "
                    + Join(plain.Types)
            );

        var (_, consumer) = await Pair(StubHelper(colliding!));

        await Assert
            .That(consumer.OfId("CS0436"))
            .IsNotEmpty()
            .Because(
                "the library declares the consumer's own generated helper name under the same "
                    + "InternalsVisibleTo, so the consumer necessarily sees two declarations and the "
                    + "compiler must warn. Nothing was reported, which means the tests above are not "
                    + "measuring CS0436 at all. Errors: "
                    + Join(consumer.Errors)
            );
    }

    // ── the harness ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The pair of compilations every test works on: the library (model + call site +
    /// <c>InternalsVisibleTo</c> for the consumer) is generated, compiled and EMITTED, and the consumer
    /// (call site only — the model is the library's type, which is what makes this the real shape) is
    /// compiled against that image.
    /// </summary>
    /// <param name="libraryExtraTree">
    /// A second source file for the library, in its own syntax tree so that it can live in the global
    /// namespace — the control uses it to declare the consumer's helper name.
    /// </param>
    private static async Task<(Shape Library, Shape Consumer)> Pair(string? libraryExtraTree = null)
    {
        var library = Run(
            LibraryAssembly,
            LibrarySource(InternalsVisibleTo(ConsumerAssembly)),
            extraSource: libraryExtraTree
        );

        await Assert
            .That(library.Errors)
            .IsEmpty()
            .Because(
                "the library must compile before it can be referenced; errors: "
                    + Join(library.Errors)
            );

        using var image = new MemoryStream();
        var emit = library.Compilation.Emit(image);
        await Assert
            .That(emit.Success)
            .IsTrue()
            .Because(
                "the library must emit an assembly for the consumer to reference; diagnostics: "
                    + Join(emit.Diagnostics.Select(d => d.Id + " " + d.GetMessage()))
            );

        var consumer = Run(
            ConsumerAssembly,
            ConsumerSource(),
            [MetadataReference.CreateFromImage(image.ToArray())]
        );

        return (library, consumer);
    }

    /// <summary>
    /// One compilation of a fixture with the JSON generator applied to it: the declared non-file-local
    /// type names (the fact CS0436 is about), every diagnostic, the error subset, the emitted file names
    /// and the compilation itself so it can be emitted and referenced.
    /// </summary>
    private static Shape Run(
        string assemblyName,
        string source,
        IEnumerable<MetadataReference>? extraReferences = null,
        string? extraSource = null
    )
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var syntaxTrees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source, parseOptions) };
        if (extraSource is not null)
            syntaxTrees.Add(CSharpSyntaxTree.ParseText(extraSource, parseOptions));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees,
            RoslynProbe
                .PlatformReferences(JsonAssembly, CoreAssembly)
                .Concat(extraReferences ?? []),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        var driver = CSharpGeneratorDriver.Create(new JsonSerializerGenerator());
        var generated = driver
            .RunGenerators(compilation)
            .GetRunResult()
            .Results.SelectMany(r => r.GeneratedSources)
            .ToArray();

        var trees = generated
            .Select(s => CSharpSyntaxTree.ParseText(s.SourceText, parseOptions, path: s.HintName))
            .ToArray();
        var withGenerated = compilation.AddSyntaxTrees(trees);

        var types = new List<string>();
        foreach (var tree in trees)
        {
            var model = withGenerated.GetSemanticModel(tree);
            foreach (
                var declaration in tree.GetRoot()
                    .DescendantNodes()
                    .OfType<BaseTypeDeclarationSyntax>()
            )
            {
                if (model.GetDeclaredSymbol(declaration) is not { } symbol)
                    continue;
                // A file-local type is not visible outside its own file - two assemblies may each own
                // one of the same name and the compiler says nothing.
                if (symbol.IsFileLocal)
                    continue;
                // A nested type is only nameable through its outer type, whose own name is in this list.
                if (symbol.ContainingType is not null)
                    continue;
                if (
                    symbol.DeclaredAccessibility
                    is not (Accessibility.Internal or Accessibility.Public)
                )
                    continue;
                types.Add(symbol.ToDisplayString());
            }
        }

        var all = withGenerated
            .GetDiagnostics()
            .Select(d =>
                d.Id + " " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            )
            .ToArray();

        return new Shape(
            withGenerated,
            types.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            all,
            withGenerated
                .GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d =>
                    d.Id + " " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
                )
                .ToArray(),
            generated.Select(s => s.HintName).ToArray()
        );
    }

    /// <summary>
    /// The library's fixture: the model — a <c>List&lt;TimeSpan&gt;</c> member (the shape v2026.18.3
    /// killed the process with) and a string member (a read with a throw path, which the generator
    /// hoists into the cold-throw helper) — plus a REAL call site in both directions, because the
    /// generator is usage-driven and a type that is merely declared emits nothing.
    /// </summary>
    private static string LibrarySource(string globalAttributes = "") =>
        """
            using System.Collections.Generic;

            """
        + globalAttributes
        + """

            namespace Shared.Model;

            public class Timesheet
            {
                public string Name { get; set; } = "x";

                public List<System.TimeSpan> Spans { get; set; } = new();
            }

            public static class Probe
            {
                public static byte[] Write() =>
                    PicoJetson.JsonSerializer.SerializeToUtf8Bytes(new Timesheet());

                public static Timesheet? Read(byte[] utf8) =>
                    PicoJetson.JsonSerializer.Deserialize<Timesheet>(utf8);
            }
            """;

    /// <summary>
    /// The consumer's fixture: the SAME call sites over the LIBRARY's model, and no model of its own —
    /// a second <c>Timesheet</c> here would be a CS0436 of its own and would drown the helper's. This is
    /// also the real shape: a test project serializing the library's type.
    /// </summary>
    private static string ConsumerSource() =>
        """
            public static class ConsumerProbe
            {
                public static byte[] Write() =>
                    PicoJetson.JsonSerializer.SerializeToUtf8Bytes(
                        new Shared.Model.Timesheet { Name = "y" }
                    );

                public static Shared.Model.Timesheet? Read(byte[] utf8) =>
                    PicoJetson.JsonSerializer.Deserialize<Shared.Model.Timesheet>(utf8);
            }
            """;

    /// <summary>
    /// The library granting its consumer access to its internals — the grant that turns "internal, so
    /// nobody can see it" into a CS0436 collision.
    /// </summary>
    private static string InternalsVisibleTo(string consumer) =>
        "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"" + consumer + "\")]\n";

    /// <summary>
    /// A hand-written declaration of <paramref name="name"/> for the library, with the two overloads
    /// the generated call sites use, so the only thing wrong with the picture is that two assemblies
    /// declare one name — which is what CS0436 reports.
    /// </summary>
    private static string StubHelper(string name) =>
        $$"""
            internal static class {{name}}
            {
                internal static System.TimeSpan Parse(
                    System.ReadOnlySpan<byte> utf8,
                    System.IFormatProvider? provider
                ) => default;

                internal static bool TryParse(
                    System.ReadOnlySpan<byte> utf8,
                    System.IFormatProvider? provider,
                    out System.TimeSpan value
                )
                {
                    value = default;
                    return false;
                }
            }
            """;

    /// <summary>The assembly half of an emitted name, the way <c>GenPipeline.AssemblyName</c> spells it.</summary>
    private static string Sanitized(string assemblyName) =>
        assemblyName.Replace('.', '_').Replace('-', '_').Replace(' ', '_');

    private static string Join(IEnumerable<string> values)
    {
        var list = values.ToArray();
        return list.Length == 0 ? "(none)" : string.Join(" | ", list);
    }

    /// <param name="Compilation">The compilation with the generated trees added.</param>
    /// <param name="Types">Declared non-file-local, non-nested generated type names.</param>
    /// <param name="Diagnostics">EVERY diagnostic, warnings included — CS0436 is a warning.</param>
    /// <param name="Errors">The error-severity subset: the generated code must compile.</param>
    /// <param name="HintNames">The emitted file names.</param>
    private sealed record Shape(
        Compilation Compilation,
        string[] Types,
        string[] Diagnostics,
        string[] Errors,
        string[] HintNames
    )
    {
        /// <summary>Every diagnostic whose id is <paramref name="id"/>.</summary>
        public string[] OfId(string id) =>
            Diagnostics.Where(d => d.StartsWith(id + " ", StringComparison.Ordinal)).ToArray();
    }
}
