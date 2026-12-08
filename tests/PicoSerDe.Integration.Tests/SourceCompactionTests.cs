namespace PicoSerDe.Integration.Tests;

using PicoSerDe.Gen;
using PicoSerDe.TestSupport;

/// <summary>
/// The gate for <see cref="SourceCompaction"/> — the one text transform every generator now runs over
/// its emitted source before <c>AddSource</c>.
/// <para>
/// <b>What it is for.</b> Measured on the 96-file baseline
/// (<c>tests/FormatCapabilities.Probe/generated-baseline/</c>, 623,787 bytes): <b>178,393 bytes (28.6%)</b>
/// are leading indentation and a further 1,030 lines are entirely blank. None of it is read by the
/// compiler. The generators build that text at 1,286 hand-written <c>AppendLine("    …")</c> sites, so the
/// cheap place to remove it is <b>once, at the end</b> — one shared helper called from each
/// <c>AddSource</c> site — rather than 1,286 edits that would each have to be re-checked.
/// </para>
/// <para>
/// <b>What it must not do.</b> C# is position-sensitive inside a literal: <c>"  hello"</c> and a multi-line
/// verbatim literal carry their whitespace as <b>data</b>. A transform that strips "every line's leading
/// whitespace" with a regular expression or a naive <c>Trim()</c> over the whole file changes what the
/// generated program <i>does</i> — silently, and only for the shapes whose literals happened to carry
/// indentation. That is the failure this file exists to make impossible.
/// </para>
/// <para>
/// <b>Every payload below carries its leading whitespace, and that was a bug in this file first.</b> The
/// assertions originally named the literal text <i>without</i> the indentation in front of it
/// (<c>"line two keeps four spaces"</c>), and a naive <c>Trim()</c> satisfied them all: the first run of
/// these tests against the naive transform was <b>8 passed / 1 failed</b>, the single red being line
/// endings. A literal test that a whitespace-stripping transform passes is measuring nothing. The payloads
/// are now built with <see cref="Sp"/>, which spells the exact indent count, so the data <i>includes</i> the
/// whitespace that has to survive.
/// </para>
/// <para>
/// <b>The line-ending contract is not decoration.</b> The generators use <c>StringBuilder.AppendLine</c>,
/// so the emitted text carries <see cref="Environment.NewLine"/>; the checked-in baseline is CRLF. A
/// compaction that normalised or re-joined lines would rewrite the end of every line of every file, and
/// <c>GeneratedBaselineRegenerationGateTests</c> would call that a difference in all 96 of them. Compaction
/// is therefore a <b>line-content</b> transform: each line is rebuilt from its own content and re-joined
/// with the <b>same</b> separator it arrived with.
/// </para>
/// </summary>
public class SourceCompactionTests
{
    // ─────────────────────────── 1. literals are data, not layout ───────────────────────────

    /// <summary>
    /// The headline requirement: an indented string literal survives <b>byte for byte</b>.
    /// <para>
    /// Every literal form the C# lexer has that can carry leading whitespace as data is in this payload —
    /// plain, verbatim, interpolated, verbatim-interpolated, raw multi-line, and a char literal holding a
    /// space — plus the ways a literal can be made to <i>look</i> like the start of one without being one:
    /// quotes inside a comment, <c>@"</c> inside a line comment, an escaped quote, and a doubled quote inside
    /// a verbatim literal (<c>""</c>, which ends nothing).
    /// </para>
    /// <para>
    /// Three of these payloads are the ones that actually bite a whitespace-stripping transform: the
    /// continued verbatim literal and the two raw-literal body lines, whose indentation <b>is</b> their
    /// value. The mid-line ones (<c>"  hello"</c>, <c>'"'"' '"'"'</c>) are here as controls — a correct
    /// transform must not damage those either, and a transform that fails them is wrong in a different way.
    /// </para>
    /// </summary>
    [Test]
    public async Task EveryLiteralForm_KeepsItsWhitespaceByteForByte()
    {
        var source = LiteralPayloadSource();

        var compacted = SourceCompaction.Compact(source);

        foreach (var (payload, what, _) in LiteralPayloads())
        {
            await Assert
                .That(compacted)
                .Contains(payload)
                .Because(
                    $"the {what} is {Show(payload)} — its whitespace is DATA and must survive compaction "
                        + "byte for byte. It did not, so the transform stripped indentation inside a literal "
                        + "and the generated program would behave differently.\n"
                        + $"Compacted text:\n{compacted}"
                );
        }
    }

    /// <summary>
    /// The naive transform must actually fail the test above — otherwise that test is a decoration.
    /// <para>
    /// This is the ablation, kept in the suite instead of a commit message: it drives the naive transform
    /// (every line's leading whitespace stripped, empty lines dropped) over the same payload and requires the
    /// <b>line-leading</b> payloads to be destroyed. A one-time measurement in a pull request cannot go red
    /// the day somebody re-introduces the naive shape; this can.
    /// </para>
    /// <para>
    /// <b>Only line-leading payloads are in scope here, and the first version of this test got that wrong.</b>
    /// A line-leading <c>Trim()</c> cannot touch <c>"  hello"</c>, because those spaces are in the middle of
    /// a source line — the transform only eats whitespace at the <i>start</i> of a line. So the mid-line
    /// payloads survive the naive transform by construction, and demanding that <b>all</b> payloads be
    /// destroyed made this test red for the wrong reason. The two halves are now separate facts: mid-line
    /// literals are protected by a correct transform, and line-leading ones are what a naive one destroys.
    /// </para>
    /// </summary>
    [Test]
    public async Task TheNaiveTransform_LosesLiteralWhitespace_SoTheAssertionAboveCanBite()
    {
        var source = LiteralPayloadSource();
        var naive = NaiveCompaction(source);

        foreach (var (payload, what, atLineStart) in LiteralPayloads())
        {
            if (!atLineStart)
                continue;

            await Assert
                .That(naive.Contains(payload, StringComparison.Ordinal))
                .IsFalse()
                .Because(
                    $"the naive transform is expected to destroy the {what} ({Show(payload)}) — that loss is "
                        + "the bug the assertions above exist to catch. It survived, so this payload cannot "
                        + $"tell a correct transform from a naive one.\nNaive output:\n{naive}"
                );
        }

        // The control, so "it destroyed everything" cannot pass for "it destroyed the right thing": a
        // mid-line payload must SURVIVE the naive transform. If this went red, the payloads stopped being
        // placed where this file claims they are, and the ablation would be measuring nothing.
        var midLine = Sp(2) + "hello";
        await Assert
            .That(naive.Contains(midLine, StringComparison.Ordinal))
            .IsTrue()
            .Because(
                $"a naive line-leading trim cannot reach {Show(midLine)}, which sits mid-line inside its "
                    + "literal — it must survive, and if it did not, these payloads are not laid out the way "
                    + $"this file claims.\nNaive output:\n{naive}"
            );
    }

    // ─────────────────────────── 2. the layout is what gets removed ───────────────────────────

    /// <summary>
    /// Leading indentation goes, including tabs, and <b>trailing</b> whitespace goes with it — a bare
    /// trailing space is layout by the same argument and costs the same bytes.
    /// </summary>
    [Test]
    public async Task LeadingIndentationAndTrailingWhitespace_AreRemoved()
    {
        var source = string.Join(
            "\n",
            "file static class Shaped",
            "{",
            "\tstatic void M()",
            "\t{",
            "\t\tint a = 1;   ",
            "\t\tint b = 2;\t",
            "\t}",
            "}"
        );

        var compacted = SourceCompaction.Compact(source);

        foreach (var line in Lines(compacted))
        {
            await Assert
                .That(line.Length == 0 || !char.IsWhiteSpace(line[0]))
                .IsTrue()
                .Because(
                    $"every line must start at column 0, and {Show(line)} does not:\n{compacted}"
                );

            await Assert
                .That(line.TrimEnd())
                .IsEqualTo(line)
                .Because($"no line may end in whitespace, and {Show(line)} does:\n{compacted}");
        }

        // ...and the code itself is still there, in the same order, so "removed the indentation" did not
        // become "removed the program". Joined and compared as ONE string because the order of lines is
        // part of what a source file means — a set comparison would call "}; {" a pass.
        await Assert
            .That(string.Join("\n", Lines(compacted)))
            .IsEqualTo(
                string.Join(
                    "\n",
                    "file static class Shaped",
                    "{",
                    "static void M()",
                    "{",
                    "int a = 1;",
                    "int b = 2;",
                    "}",
                    "}"
                )
            )
            .Because($"compaction must only remove layout, never syntax. Got:\n{compacted}");
    }

    /// <summary>
    /// Lines that are empty, or hold nothing but whitespace, are dropped — they are pure layout.
    /// <para>
    /// The comparison keeps empty entries, so a transform that left the blank lines in place fails here
    /// instead of having them filtered away by its own helper.
    /// </para>
    /// </summary>
    [Test]
    public async Task BlankLines_AreRemoved()
    {
        var source = "a\n\n   \n\t\nb\n \n\n";

        var compacted = SourceCompaction.Compact(source);

        await Assert
            .That(string.Join("|", Lines(compacted)))
            .IsEqualTo("a|b")
            .Because(
                "blank and whitespace-only lines must go and nothing else — the separator makes a remaining "
                    + $"empty line visible instead of invisible:\n{Show(compacted)}"
            );
    }

    /// <summary>
    /// The header survives. <c>// &lt;auto-generated/&gt;</c> is how a tool recognises generated text and
    /// <c>#nullable enable</c> is what makes the emitted code nullability-clean; both sit at the top of
    /// every emitted file.
    /// </summary>
    [Test]
    public async Task TheGeneratedHeader_Survives()
    {
        var source = "// <auto-generated/>\n#nullable enable\n\nclass C\n{\n}\n";

        var compacted = SourceCompaction.Compact(source);

        await Assert
            .That(
                compacted.StartsWith(
                    "// <auto-generated/>\n#nullable enable\n",
                    StringComparison.Ordinal
                )
            )
            .IsTrue()
            .Because(
                "the generated header must be the first thing in the compacted file, unchanged and still "
                    + "first: `// <auto-generated/>` is the marker tools key off, `#nullable enable` is what "
                    + $"keeps the emission nullability-clean. Got:\n{compacted}"
            );
    }

    // ─────────────────────────── 3. the transform is total and repeatable ───────────────────────────

    /// <summary>
    /// Compaction is <b>idempotent</b>: compacting an already-compacted file changes nothing.
    /// <para>
    /// The transform is applied at 15 call sites, and a future one may hand it text that already ran through
    /// it (an inner helper reused, a generator calling another's emitter). If the second pass were not a
    /// no-op the emitted bytes would depend on the call path — a difference diagnosable only by reading
    /// generated files.
    /// </para>
    /// </summary>
    [Test]
    public async Task Compaction_IsIdempotent()
    {
        var source = LiteralPayloadSource();

        var once = SourceCompaction.Compact(source);
        var twice = SourceCompaction.Compact(once);

        await Assert
            .That(twice)
            .IsEqualTo(once)
            .Because(
                "compacting an already-compacted file must be a no-op — otherwise the output depends on how "
                    + $"many times a code path happened to run the transform.\nFirst pass:\n{once}\n"
                    + $"Second pass:\n{twice}"
            );
    }

    /// <summary>
    /// The line separator found in the input is the one that comes out: CRLF stays CRLF, LF stays LF.
    /// <para>
    /// The generators emit <see cref="Environment.NewLine"/> (via <c>StringBuilder.AppendLine</c>) and the
    /// checked-in baseline is stored with CRLF; a transform that normalised to one of them would rewrite
    /// every line ending in all 96 baseline files and turn the byte gate red for a reason nobody asked for.
    /// Checked per line, and the two directions separately, because "contains a CR" is satisfied by a single
    /// stray one somewhere in the file.
    /// </para>
    /// </summary>
    [Test]
    public async Task TheLineSeparator_IsPreserved()
    {
        var crlf = SourceCompaction.Compact("class A\r\n{\r\n    int x;\r\n}\r\n");
        await Assert
            .That(crlf.Contains("\r\n", StringComparison.Ordinal) && !HasBareLf(crlf))
            .IsTrue()
            .Because($"a CRLF document must stay CRLF, with no bare LF behind: {Show(crlf)}");

        var lf = SourceCompaction.Compact("class A\n{\n    int x;\n}\n");
        await Assert
            .That(!lf.Contains('\r'))
            .IsTrue()
            .Because($"an LF document must stay LF, with no CR introduced: {Show(lf)}");
    }

    /// <summary>
    /// Degenerate inputs do not throw and do not invent text: empty, whitespace only, and a single line with
    /// no line break at all. A generator whose output is empty is a bug elsewhere, but this transform must
    /// not be the thing that turns it into an exception inside the compiler.
    /// </summary>
    [Test]
    public async Task DegenerateInputs_AreHandled()
    {
        await Assert
            .That(SourceCompaction.Compact(""))
            .IsEqualTo("")
            .Because("an empty document must stay an empty document");

        await Assert
            .That(SourceCompaction.Compact("   \n\n\t\n"))
            .IsEqualTo("")
            .Because(
                "a document of nothing but layout must compact to nothing, not to a stray newline"
            );

        await Assert
            .That(SourceCompaction.Compact("class A { }"))
            .IsEqualTo("class A { }")
            .Because("a single line with no break must come back unchanged");
    }

    /// <summary>
    /// The compacted text is still <b>valid C#</b>, parsed by the real compiler.
    /// <para>
    /// The tests above compare strings; this one asks the only authority that matters, and it is what
    /// catches a transform that is "correct" about literals but drops a line that mattered — or that joins
    /// two lines where a <c>//</c> comment then swallows the rest.
    /// </para>
    /// </summary>
    [Test]
    public async Task CompactedText_StillParsesAsCSharp()
    {
        var source =
            LiteralPayloadSource()
            + string.Join(
                "\n",
                "",
                "file static class Parsed",
                "{",
                "    // a line comment whose removal would swallow the next line",
                "    static int M(int x) => x + 1;",
                "    static int N() { return M(41); }",
                "}"
            );

        var compacted = SourceCompaction.Compact(source);
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(compacted);

        var errors = tree.GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();

        await Assert
            .That(string.Join("\n", errors))
            .IsEqualTo("")
            .Because(
                "the compacted text must still be valid C#, measured by the compiler rather than by us. "
                    + "A transform that removed a line break would have a `//` comment eat the next line.\n"
                    + $"Compacted text:\n{compacted}"
            );
    }

    // ─────────────────────────── 4. the real corpus, over every baseline file ───────────────────────────

    /// <summary>
    /// The strongest available evidence, over the <b>real</b> corpus rather than a handwritten payload: for
    /// every one of the 96 checked-in generated files, compaction must leave the <b>token stream</b> alone.
    /// <para>
    /// The tests above pin the clauses of the contract on text written to be adversarial. This one asks the
    /// question that actually matters about code nobody would write by hand: does the compacted file still
    /// mean the same program? It is measured with the compiler — each side is lexed with
    /// <c>CSharpSyntaxTree.ParseText</c> and reduced to the sequence of its tokens' text — so a change to any
    /// literal, identifier, keyword or operator shows up as a difference, while a change to indentation or
    /// blank lines cannot.
    /// </para>
    /// <para>
    /// <b>What this corpus cannot see, measured rather than assumed.</b> These 96 files carry <b>zero</b>
    /// verbatim literals (<c>@"</c>) and <b>zero</b> raw literals (<c>"""</c>): the probe's models are plain
    /// POCOs, so no emitter has a reason to write a multi-line literal. The ablation was run to confirm the
    /// consequence — with <see cref="SourceCompaction"/> replaced by the naive transform, this test stayed
    /// <b>green</b> while the adversarial payload tests went red. So this is a gate over the branches the
    /// corpus enters (plain and interpolated literals, comments, char literals, 624 KB of them) and it is
    /// <b>blind to the one branch that matters most</b>: a multi-line literal's indentation. Stated here, in
    /// the words <c>AGENTS.md</c> §Evidence asks for, because a green gate with no coverage behind it is worse
    /// than no gate — the next reader would believe it.
    /// </para>
    /// <para>
    /// <b>Why this is not redundant with <c>GeneratedBaselineRegenerationGateTests</c>.</b> That gate compares
    /// committed bytes against a fresh regeneration from the <i>same</i> generators, so it would happily bless
    /// a compaction that broke every literal identically on both sides — it can only see "the snapshot is
    /// stale". This test compares the compacted text against the <b>uncompacted</b> text with a third-party
    /// reader (Roslyn), which is the one thing the byte gate structurally cannot do. The corpus is also the
    /// part that matters: 96 files, both formats' emissions, ~624 KB.
    /// </para>
    /// </summary>
    [Test]
    public async Task Compaction_PreservesTheTokenStreamOfEveryBaselineFile()
    {
        var root = Path.Combine(
            TestRepo.Root(),
            "tests",
            "FormatCapabilities.Probe",
            "generated-baseline"
        );

        var files = Directory
            .GetFiles(root, "*.g.cs", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        await Assert
            .That(files.Count)
            .IsGreaterThanOrEqualTo(96)
            .Because(
                $"{root} yielded {files.Count} *.g.cs file(s); this test's whole value is the real corpus, so a "
                    + "wrong path or an empty snapshot would make it pass while measuring nothing"
            );

        var problems = new List<string>();
        foreach (var file in files)
        {
            // Read as text (the file's BOM is consumed by the reader) and uniformed, so this test does not
            // depend on the platform's newlines: Roslyn can lex either, and the comparison is about tokens.
            var original = TestText.Uniform(await File.ReadAllTextAsync(file));
            var compacted = SourceCompaction.Compact(original);

            var before = TokenTexts(original);
            var after = TokenTexts(compacted);

            if (!before.SequenceEqual(after, StringComparer.Ordinal))
            {
                var at = 0;
                while (at < before.Count && at < after.Count && before[at] == after[at])
                    at++;

                problems.Add(
                    $"{Path.GetFileName(file)}: token {at} is "
                        + $"{(at < before.Count ? Show(before[at]) : "<end>")} before compaction and "
                        + $"{(at < after.Count ? Show(after[at]) : "<end>")} after ({before.Count} → "
                        + $"{after.Count} tokens)"
                );
                continue;
            }

            // ...and the transform must still be doing its JOB on this file, checked in the direction that
            // survives the baseline being regenerated. These files are the output of an emitter that now
            // compacts, so they are ALREADY compact: compaction must leave them byte-for-byte alone, and that
            // is the idempotence contract applied to the real corpus. A transform that re-indented, or that
            // was not applied at all when the baseline was made, breaks this. (The first version of this
            // assertion demanded that every file SHRINK — which was true exactly once, before the baseline
            // was regenerated, and was a false red from the moment the checked-in bytes became the
            // compacted ones. Idempotence is the property that holds on both sides of that event.)
            if (!string.Equals(compacted, original, StringComparison.Ordinal))
                problems.Add(
                    $"{Path.GetFileName(file)}: compacting a baseline file CHANGED it "
                        + $"({original.Length} → {compacted.Length} chars) — the checked-in baseline is the "
                        + "emitters' own output, which is already compacted, so a second pass must be a no-op"
                );
        }

        await Assert
            .That(string.Join("\n  - ", problems))
            .IsEqualTo("")
            .Because(
                $"compacting the {files.Count} baseline files must preserve every token's TEXT (so the "
                    + "program means the same) and change nothing at all (the baseline is already the "
                    + $"compacted emission). Problems:\n  - "
                    + string.Join("\n  - ", problems)
            );
    }

    /// <summary>
    /// The token texts of <paramref name="text"/>, in order, with <b>trivia excluded</b> — which is precisely
    /// the definition of "the same program": whitespace and comments live in trivia and cannot appear here,
    /// while a literal's contents are part of its token and cannot escape it either.
    /// </summary>
    static List<string> TokenTexts(string text) =>
        Microsoft
            .CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(text)
            .GetRoot()
            .DescendantTokens(descendIntoTrivia: false)
            .Select(token => token.Text)
            .ToList();

    // ─────────────────────────── helpers ───────────────────────────

    /// <summary>
    /// The payload every literal test above runs over: the literal forms whose whitespace is data, plus the
    /// look-alikes that must not confuse the scanner.
    /// </summary>
    static string LiteralPayloadSource() =>
        string.Join(
            "\n",
            "// <auto-generated/>",
            "#nullable enable",
            "using System;",
            "",
            "file static class Literals",
            "{",
            "    const string Plain = \"  hello\";",
            "    const string TabsAndSpaces = \"\\t  mixed\\t\";",
            "    const string Verbatim = @\"line one",
            "        line two keeps eight spaces",
            "    line three keeps four\";",
            "    const string Interpolated = $\"{1}  padded {2}\";",
            "    const string VerbatimInterpolated = $@\"first",
            "            second keeps twelve\";",
            "    const string Raw = \"\"\"",
            "            raw body keeps twelve",
            "        raw body keeps eight",
            "        \"\"\";",
            "    const char Space = ' ';",
            "    // a comment mentioning \" and ' opens nothing",
            "    const string AfterComment = \"  still mine\";",
            "    const string DoubledQuote = @\"he said \"\"  hi\"\" to me\";",
            "    // @\" in a comment opens no literal",
            "    const string BeforeEscaped = \"a\\\"  b\";",
            "}"
        );

    /// <summary>
    /// The payloads that must survive, each with the <b>exact</b> leading whitespace its literal carries, and
    /// whether that whitespace sits at the <b>start of a source line</b>.
    /// <para>
    /// That last flag is what lets the ablation speak precisely: only a line-leading payload can be destroyed
    /// by a line-leading <c>Trim()</c>. <see cref="Sp"/> spells the indent count instead of relying on the
    /// eye — the first version of this file wrote the payloads without their indentation, which is why a
    /// naive <c>Trim()</c> passed eight of nine tests.
    /// </para>
    /// <para>
    /// For the raw-literal entries the payload is the <b>source text</b>, not the value C# will produce: the
    /// compiler strips a raw literal's common indentation itself. That is precisely why compaction must hand
    /// the compiler the same bytes it would otherwise have seen — what C# then makes of them is C#'s rule, not
    /// ours to pre-empt.
    /// </para>
    /// </summary>
    static IEnumerable<(string Payload, string What, bool AtLineStart)> LiteralPayloads() =>
        [
            (Sp(2) + "hello", "plain literal's leading spaces", false),
            ("\\t" + Sp(2) + "mixed\\t", "escaped tabs and spaces", false),
            (Sp(8) + "line two keeps eight spaces", "continued verbatim literal line", true),
            (Sp(4) + "line three keeps four", "last line of the verbatim literal", true),
            (Sp(2) + "padded ", "interpolated literal's internal padding", false),
            (Sp(12) + "second keeps twelve", "continued verbatim-interpolated line", true),
            (Sp(12) + "raw body keeps twelve", "raw literal body, first line", true),
            (Sp(8) + "raw body keeps eight", "raw literal body, second line", true),
            ("' '", "char literal holding a space", false),
            (Sp(2) + "still mine", "literal that follows a comment holding a quote", false),
            ("he said \"\"  hi\"\" to me", "verbatim literal with a doubled quote", false),
            ("a\\\"  b", "literal with an escaped quote", false),
        ];

    static string Sp(int count) => new(' ', count);

    /// <summary>
    /// The text as lines, <b>keeping empty entries</b> — a helper that dropped them would quietly hide the
    /// one thing the blank-line test is about. A single trailing empty (the file's final newline) is
    /// removed, because a file that ends in a line break is not a file with a blank line at the end.
    /// </summary>
    static string[] Lines(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>Does the text hold an LF that is not part of a CRLF?</summary>
    static bool HasBareLf(string text)
    {
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))
                return true;

        return false;
    }

    /// <summary>A payload made visible: quotes, tabs and escapes are escaped, so a failure reads exactly.</summary>
    static string Show(string text) =>
        "\""
        + text.Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\r", "\\r")
            .Replace("\n", "\\n")
            .Replace("\t", "\\t")
        + "\"";

    /// <summary>
    /// The transform <b>not</b> to write, kept as the ablation the tests above are checked against: split on
    /// every line break, strip each line's leading and trailing whitespace, drop the empty ones.
    /// <para>
    /// It is wrong in exactly one way that matters — it cannot tell layout from data, so a continued or raw
    /// literal loses the indentation that belongs to its value. It lives here rather than in a commit message
    /// because a commit message cannot go red when somebody re-introduces this shape.
    /// </para>
    /// </summary>
    static string NaiveCompaction(string source) =>
        string.Join(
            "\n",
            source
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
        );
}
