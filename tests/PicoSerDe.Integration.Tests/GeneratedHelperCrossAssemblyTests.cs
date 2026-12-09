using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using PicoIni.Gen;
using PicoJetson.Gen;
using PicoMsgPack.Gen;
using PicoSerDe.TestSupport;
using PicoToml.Gen;
using PicoYaml.Gen;

namespace PicoSerDe.Integration.Tests;

/// <summary>
/// CS0436 across two assemblies of ONE solution — the shape every library plus its test project has.
/// <para>
/// The generators emit helpers the user never names: a per-type serializer (<c>file</c>, so it can
/// never collide) and, for a type that appears in a member/element position, a <c>internal static
/// class</c> helper the emitters call. <c>internal</c> is NOT invisible when the declaring assembly
/// grants <c>InternalsVisibleTo</c>: the consumer's compilation then sees its own copy AND the
/// library's copy under the same fully-qualified name, which is CS0436 — a warning, with the
/// compiler silently preferring one. Both copies happen to be identical today, so nothing is red;
/// the day they differ, a consumer runs the library's stale helper with no diagnostic pointing at it.
/// </para>
/// <para>
/// The property pinned per format is deliberately the compiler's own: <b>no non-file-local generated
/// type name is declared by both assemblies</b>. That is the fact CS0436 is about — not the naming
/// mechanism, which may change (an assembly-scoped namespace in four formats, a name suffix in the
/// fifth). <c>file</c>-local types are excluded because they are not visible outside their file, and
/// nested types because duplicating one duplicates its outer, which is already asserted.
/// </para>
/// <para>
/// The model is the smallest shape that makes each format emit the member-position helper: an
/// envelope with a member of another user type. Both assemblies serialize the SAME type — a library
/// and a test project that round-trips the library's own model is the ordinary case, and the one
/// where the collision was reported.
/// </para>
/// </summary>
[NotInParallel("GenInfrastructure.AssemblyPrefix")]
public class GeneratedHelperCrossAssemblyTests
{
    // Two names that differ only in the last segment, with a '.' in both: the sanitization
    // ('.' → '_') is part of what an assembly-scoped name has to survive.
    private const string LibraryAssembly = "SharedLib";
    private const string ConsumerAssembly = "SharedLib.Tests";

    [Test]
    public async Task Json_IsTheReferenceRow_TwoAssembliesDoNotDeclareTheSameGeneratedType() =>
        await AssertNoTypeIsDeclaredByBothAssemblies(
            new JsonSerializerGenerator(),
            typeof(PicoJetson.JsonSerializer).Assembly,
            """
            public static string Run() => PicoJetson.JsonSerializer.Serialize(new Envelope());
            """
        );

    [Test]
    public async Task Toml_TwoAssembliesDoNotDeclareTheSameGeneratedType() =>
        await AssertNoTypeIsDeclaredByBothAssemblies(
            new TomlSerializerGenerator(),
            typeof(PicoToml.TomlSerializer).Assembly,
            """
            public static string Run() => PicoToml.TomlSerializer.Serialize(new Envelope());
            """
        );

    [Test]
    public async Task Yaml_TwoAssembliesDoNotDeclareTheSameGeneratedType() =>
        await AssertNoTypeIsDeclaredByBothAssemblies(
            new YamlSerializerGenerator(),
            typeof(PicoYaml.YamlSerializer).Assembly,
            """
            public static string Run() => PicoYaml.YamlSerializer.Serialize(new Envelope());
            """
        );

    [Test]
    public async Task MsgPack_TwoAssembliesDoNotDeclareTheSameGeneratedType() =>
        await AssertNoTypeIsDeclaredByBothAssemblies(
            new MsgPackSerializerGenerator(),
            typeof(PicoMsgPack.MsgPackSerializer).Assembly,
            """
            public static void Run(System.Buffers.IBufferWriter<byte> w) =>
                PicoMsgPack.MsgPackSerializer.Serialize(w, new Envelope());
            """
        );

    /// <summary>
    /// INI is the fifth row, and it is the one row that cannot collide for a reason worth stating
    /// outright instead of leaving as a vacuous pass: the INI generator emits no member-position
    /// helper at all (a nested object is a member-level section written inline by the top-level
    /// serializer), so the only type it declares is the <c>file</c> serializer. The assertion is
    /// therefore "the set is empty BECAUSE there is nothing to collide", not "the sets happen to be
    /// disjoint" — a future INI helper that landed in the user's namespace would make this red.
    /// </summary>
    [Test]
    public async Task Ini_DeclaresNoMemberPositionHelper_SoThereIsNothingToCollide()
    {
        const string call = """
            public static string Run() => PicoIni.IniSerializer.Serialize(new Envelope());
            """;

        var library = Run(
            LibraryAssembly,
            new IniSerializerGenerator(),
            typeof(PicoIni.IniSerializer).Assembly,
            call
        );
        var consumer = Run(
            ConsumerAssembly,
            new IniSerializerGenerator(),
            typeof(PicoIni.IniSerializer).Assembly,
            call
        );

        await Assert
            .That(library.Helpers)
            .IsEmpty()
            .Because(
                "the INI row of the cross-assembly table rests on 'INI generates no inner helper'; "
                    + "if it grew one, it needs the same assembly scoping as the other four. Declared: "
                    + Join(library.Types)
            );
        await Assert
            .That(library.Types.Intersect(consumer.Types, StringComparer.Ordinal).ToArray())
            .IsEmpty()
            .Because(
                "even the file serializer must not be declared by both under one name; lib: "
                    + Join(library.Types)
                    + " - consumer: "
                    + Join(consumer.Types)
            );
    }

    private static async Task AssertNoTypeIsDeclaredByBothAssemblies(
        IIncrementalGenerator generator,
        Assembly formatAssembly,
        string call
    )
    {
        var library = Run(LibraryAssembly, generator, formatAssembly, call);
        var consumer = Run(ConsumerAssembly, generator, formatAssembly, call);

        // A fixture that emits no helper at all passes the intersection test vacuously, which is
        // the failure mode the Evidence section of AGENTS.md is about: name the shape first.
        await Assert
            .That(library.Helpers)
            .IsNotEmpty()
            .Because(
                "the fixture must actually make this format emit a member-position helper, or the "
                    + "comparison below is vacuous. Declared by '"
                    + LibraryAssembly
                    + "': "
                    + Join(library.Types)
            );

        // The generated code must still COMPILE in each assembly on its own: a fix that moves the
        // declaration but leaves a reference behind (CS0400/CS0246) passes nothing.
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

        await Assert
            .That(library.Types.Intersect(consumer.Types, StringComparer.Ordinal).ToArray())
            .IsEmpty()
            .Because(
                "a generated type declared by BOTH assemblies is CS0436 the moment the library grants "
                    + "InternalsVisibleTo to its consumer, and the compiler silently picks one copy. "
                    + "Declared by both: "
                    + Join(
                        library.Types.Intersect(consumer.Types, StringComparer.Ordinal).ToArray()
                    )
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
    /// One compilation of the fixture, its generator output applied, and the two facts the
    /// assertion needs: the type names the output declares that are visible to a friend assembly,
    /// and the errors the output introduces.
    /// </summary>
    private static Shape Run(
        string assemblyName,
        IIncrementalGenerator generator,
        Assembly formatAssembly,
        string call
    )
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [
                CSharpSyntaxTree.ParseText(
                    Source(call),
                    new CSharpParseOptions(LanguageVersion.Latest)
                ),
            ],
            RoslynProbe.PlatformReferences(
                formatAssembly,
                typeof(PicoSerDe.Core.SerializerExtensions).Assembly
            ),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        var driver = CSharpGeneratorDriver.Create(generator);
        var trees = driver
            .RunGenerators(compilation)
            .GetRunResult()
            .Results.SelectMany(r => r.GeneratedSources)
            .Select(s =>
                CSharpSyntaxTree.ParseText(
                    s.SourceText,
                    new CSharpParseOptions(LanguageVersion.Latest),
                    path: s.HintName
                )
            )
            .ToArray();

        var withGenerated = compilation.AddSyntaxTrees(trees);
        var declared = new List<string>();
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
                // A file-local type is not visible outside its own file - two assemblies may each
                // own one of the same name and the compiler says nothing.
                if (symbol.IsFileLocal)
                    continue;
                // A nested type can only be named through its outer type, so a duplicate nested
                // declaration is the outer one's collision, already in this list.
                if (symbol.ContainingType is not null)
                    continue;
                if (
                    symbol.DeclaredAccessibility
                    is not (Accessibility.Internal or Accessibility.Public)
                )
                    continue;
                declared.Add(symbol.ToDisplayString());
            }
        }

        var errors = withGenerated
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d =>
                d.Id + " " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            )
            .ToArray();

        return new Shape(
            declared.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            errors
        );
    }

    /// <summary>The model, in the USER's namespace, plus the format's own call site.</summary>
    private static string Source(string call) =>
        """
            using System.Buffers;

            namespace Shared.Model;

            public class Payload
            {
                public string Name { get; set; } = "x";
                public int Count { get; set; }
            }

            public class Envelope
            {
                public string Id { get; set; } = "e";
                public Payload Item { get; set; } = new();
            }

            public static class Probe
            {
            """
        + call
        + """

            }
            """;

    private static string Join(IReadOnlyList<string> values) =>
        values.Count == 0 ? "(none)" : string.Join(", ", values);

    private sealed record Shape(string[] Types, string[] Errors)
    {
        /// <summary>
        /// The member-position helpers: every generated type name ends in "Inner" (TomlInner,
        /// YamlDictInner, ...). Derived from the names the output actually declares, so the
        /// non-vacuity assertion cannot be satisfied by a comment.
        /// </summary>
        public string[] Helpers =>
            Types.Where(t => t.EndsWith("Inner", StringComparison.Ordinal)).ToArray();
    }
}
