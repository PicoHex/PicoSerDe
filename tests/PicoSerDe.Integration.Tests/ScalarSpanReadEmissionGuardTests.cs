namespace PicoSerDe.Integration.Tests;

// ── The emitted scalar read must not go back to decoding a string ────────────────────────────
//
// `ScalarSpanReadEquivalenceTests` proves the span overloads are EQUIVALENT to the string ones;
// this file is the other half, and it is the half a behavioural test structurally cannot cover:
// nothing the public API does distinguishes "reads the span" from "decodes into a string and
// reads that", because both produce the same values by design. The difference is an allocation
// per scalar, which no assertion about a value can see.
//
// So the pin is on the emitted TEXT — the same evidence `FusedMemberEmissionGuardTests` keeps for
// "this fused member is actually called": the checked-in baseline
// (`tests/FormatCapabilities.Probe/generated-baseline/`) is what the generators emit today, and
// `GeneratedBaselineRegenerationGateTests` keeps it byte-identical to a fresh rebuild. Together
// the two mean a row here is a fact about the code that ships, not about a stale snapshot.
//
// Deliberately NOT asserting an exact emitted line: the block shape is a detail, "the value's
// bytes are never decoded into a string to be parsed" is the contract. A count of ZERO is the
// only number that describes it, and it is also the one that cannot be satisfied by accident.

public class ScalarSpanReadEmissionGuardTests
{
    /// <summary>
    /// The three types whose read was moved onto a span. `float`/`double`/`long`/`DateOnly`/
    /// `TimeOnly`/`enum` are deliberately absent: they are still on the string path, so their
    /// absence here is not an omission in the guard but the scope of the change it guards.
    /// </summary>
    static readonly string[] Types = ["decimal", "Guid", "TimeSpan"];

    static string[] BaselineFiles() =>
        Directory.GetFiles(
            Path.Combine(
                TestRepo.Root(),
                "tests",
                "FormatCapabilities.Probe",
                "generated-baseline"
            ),
            "*.g.cs",
            SearchOption.AllDirectories
        );

    static List<string> Sites(Func<string, bool> predicate, bool includeIni = true)
    {
        var sites = new List<string>();
        foreach (var file in BaselineFiles())
        {
            if (!includeIni && file.Contains("PicoIni.Gen", StringComparison.Ordinal))
                continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
                if (predicate(lines[i]))
                    sites.Add($"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}");
        }

        return sites;
    }

    [Test]
    public async Task NoGeneratedReader_DecodesAScalarIntoAStringToParseIt()
    {
        var sites = Sites(line =>
            Types.Any(t =>
                line.Contains(t + ".Parse(Encoding.UTF8.GetString(", StringComparison.Ordinal)
                || line.Contains(t + ".TryParse(Encoding.UTF8.GetString(", StringComparison.Ordinal)
            )
        );

        await Assert
            .That(sites)
            .IsEmpty()
            .Because(
                "each of these decodes the value into a `string` (one allocation per scalar) and hands it "
                    + "to a parser that has an overload for the span. Replace it with "
                    + "ScalarReadEmit.DecimalParse / GuidParse / EmitTimeSpanParse. Found: "
                    + string.Join(" | ", sites)
            );
    }

    /// <summary>
    /// The tempting wrong fix, pinned. `Utf8Parser` is allocated-free too, and would pass every
    /// value assertion for the shapes the JSON generator already uses it on — but it refuses
    /// white padding, group separators and TimeSpan's four-field form, and it ACCEPTS exponent
    /// notation as a decimal. It is right for DateTime (with the original call as its fallback
    /// arm) and wrong for these three, so no reader may use it for them.
    /// </summary>
    [Test]
    public async Task NoGeneratedReader_UsesUtf8ParserForTheseThreeTypes()
    {
        var sites = Sites(
            line =>
                Types.Any(t =>
                    line.Contains("Utf8Parser.TryParse", StringComparison.Ordinal)
                    && (
                        line.Contains("out " + t + " ", StringComparison.Ordinal)
                        || line.Contains("out System." + t + " ", StringComparison.Ordinal)
                    )
                ),
            includeIni: false
        );

        await Assert
            .That(sites)
            .IsEmpty()
            .Because(
                "Utf8Parser is not equivalent to decimal.Parse(NumberStyles.Number), Guid.Parse or "
                    + "TimeSpan.Parse — see Utf8Parser_IsNotEquivalentToAnyOfTheThreeBclParsers. If this "
                    + "is a DateTime fast path, its fallback arm is what makes it safe; these three have "
                    + "an equivalent overload and need no fallback. Found: "
                    + string.Join(" | ", sites)
            );
    }

    /// <summary>
    /// INI is the one format whose generated reader already used `Utf8Parser`, and it was NOT
    /// converted — the reason is the same rule as above, pointed the other way. Its accepted set
    /// today IS `Utf8Parser`'s (it refuses `1,234.5` and `1:2:3:4` and every padded value that
    /// TOML/YAML/JSON/MsgPack accept), so handing it the equivalent BCL parser would not be a
    /// like-for-like swap: it would silently WIDEN what an existing INI document may contain.
    /// That is a format-behaviour decision with its own tests and its own commit, not a
    /// performance edit. Pinned here so the exception is a recorded fact rather than a hole in
    /// the guard above — and so that whoever does make that decision deletes this test on purpose.
    /// </summary>
    [Test]
    public async Task IniStillUsesUtf8Parser_WhichIsWhyItWasNotConverted()
    {
        var sites = Sites(line =>
            Types.Any(t =>
                line.Contains("Utf8Parser.TryParse", StringComparison.Ordinal)
                && (
                    line.Contains("out " + t + " ", StringComparison.Ordinal)
                    || line.Contains("out System." + t + " ", StringComparison.Ordinal)
                )
            )
        );

        // v2026.20.0 note: this number fell from 6+ to 3 when the streaming readers stopped being
        // emitted for a type nobody streams (the probe corpus is attribute-free POCOs reached through
        // Deserialize, so it has no streaming call site). The INI streaming reader carried the same
        // Utf8Parser sites as the synchronous one; it is the SYNCHRONOUS set this guard is about, and
        // that set is unchanged. The threshold is lowered to the synchronous count with that reason
        // recorded rather than the guard being deleted - what it protects (using Utf8Parser is a
        // deliberate widening decision, not a refactor) still holds for every site that remains.
        await Assert
            .That(sites.Count)
            .IsGreaterThanOrEqualTo(3)
            .Because(
                "INI's reader reads decimal/Guid/TimeSpan through Utf8Parser, which is the narrower "
                    + "parser; converting it would widen the accepted set rather than preserve it. If "
                    + "this count drops, someone converted INI without a behaviour decision: "
                    + string.Join(" | ", sites)
            );
    }

    // ── the stack buffer's LIFETIME, which is the one thing a value assertion cannot see ──────────
    //
    // v2026.18.3 shipped `stackalloc char[128]` written at the CALL SITE of every TimeSpan read, and
    // the call site of a sequence element is inside the reader's per-element loop. A stackalloc is
    // reclaimed when its METHOD returns, so the buffer was reserved once per element for the whole
    // loop: a 20,000-element `List<TimeSpan>` asked for 5 MB of stack and the process died with
    // `Stack overflow.` — uncatchable, unreportable, and a green test suite could not see it because
    // the test that would have noticed was the one that got killed.
    //
    // The fix moved the buffer into ONE assembly-wide helper (ScalarReadEmit.TimeSpanHelperSource)
    // that carries [MethodImpl(NoInlining)] for a reason worth restating: an inlined helper puts its
    // frame back in the caller's method, and the defect returns byte for byte. So the pin is two-sided
    // — no reader owns the buffer, and the helper that does exists and says NoInlining.
    //
    // And its NAME carries the assembly, which is the second half and the one a first version got
    // wrong: `__PicoSerDe_TimeSpanSpanRead_<format>` named only the format, so a library granting
    // `InternalsVisibleTo` and its consumer each declared a class of that one name in the global
    // namespace - CS0436, a warning, with the compiler silently picking one copy. The suffix is the
    // same fix 18.1 made for `__PicoSerDe_ColdJson_<asm>`; the positive control below pins that the
    // emitted file name and the class name agree, and that both end in the assembly they were
    // generated into.

    /// <summary>
    /// The file name stem every TimeSpan span-read helper file starts with. Spelled once: the negative
    /// test below excludes these files and the positive control counts them, and the two must agree
    /// about which files they are talking about.
    /// </summary>
    const string TimeSpanHelperFileStem = "PicoSerDeTimeSpanSpanRead_";

    /// <summary>
    /// The assembly every file of this baseline was generated into — the probe's assembly name,
    /// sanitized the way <c>GenPipeline.AssemblyName</c> does it. The emitted helper's name and its
    /// file name both end in it; without that suffix one helper name is declared by every assembly
    /// that deserializes a TimeSpan, which is CS0436 the moment a library grants
    /// <c>InternalsVisibleTo</c> to its consumer.
    /// </summary>
    const string BaselineAssemblyScope = "FormatCapabilities_Probe";

    [Test]
    public async Task NoGeneratedReader_ReservesTheTimeSpanBufferInItsOwnFrame()
    {
        var sites = Sites(line => line.Contains("stackalloc char[128]", StringComparison.Ordinal))
            .Where(site => !site.StartsWith(TimeSpanHelperFileStem, StringComparison.Ordinal))
            .ToList();

        await Assert
            .That(sites)
            .IsEmpty()
            .Because(
                "each of these reserves 256 bytes in the frame of the method that contains the read loop, "
                    + "and a stackalloc's lifetime is that whole method. N elements therefore cost N x 256 "
                    + "bytes of stack (6,000 was enough to kill the process on JSON, 20,000 is 5 MB). The "
                    + "read must call ScalarReadEmit.TimeSpanHelperSource's helper instead, whose frame is "
                    + "reclaimed on every return. Found: "
                    + string.Join(" | ", sites)
            );
    }

    /// <summary>
    /// The positive control for the test above, and not optional: "no reader holds the buffer" is also
    /// true of a reader that decodes the value into a `string`, which is the allocation v2026.18.3
    /// removed. A ZERO on one side is only meaningful while the other side is exactly four files — one
    /// per text/binary format in the probe corpus — each declaring the attribute twice.
    /// </summary>
    [Test]
    public async Task TheTimeSpanHelper_IsEmittedOncePerFormat_AndDeclaresNoInlining()
    {
        var helpers = BaselineFiles()
            .Where(f =>
                Path.GetFileName(f).StartsWith(TimeSpanHelperFileStem, StringComparison.Ordinal)
            )
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        await Assert
            .That(helpers.Count)
            .IsEqualTo(4)
            .Because(
                "four formats read a TimeSpan in the probe corpus (JSON, YAML, MessagePack, TOML) and each "
                    + "needs its own copy of the helper, because two analyzers can emit into one consumer "
                    + "assembly and two `internal` classes of one name there is CS0101. Found: "
                    + string.Join(" | ", helpers.Select(Path.GetFileName))
            );

        foreach (var helper in helpers)
        {
            var text = File.ReadAllText(helper);
            var name = Path.GetFileName(helper);

            // The class name IS the file name: `PicoSerDe<X>.g.cs` declares `__PicoSerDe<X>`. Pinning
            // the two against each other is what makes this about the NAME rather than about a string
            // somebody typed twice, and the assembly scope is in both, so a rename that reaches only
            // one of them breaks here instead of shipping.
            await Assert
                .That(name)
                .EndsWith("_" + BaselineAssemblyScope + ".g.cs", StringComparison.Ordinal)
                .Because(
                    $"{name} must end in the assembly it was generated into ({BaselineAssemblyScope}): "
                        + "a helper named for the format alone is declared by every assembly using that "
                        + "format, which is CS0436 under InternalsVisibleTo - a warning, and the "
                        + "compiler silently picks one copy"
                );

            // The emitted file name and the emitted class name are the same name: the file drops the
            // leading `__` and inserts nothing, the class keeps `__PicoSerDe_` - so the tail after
            // `PicoSerDe` is identical in both, assembly scope included.
            var tail = name["PicoSerDe".Length..^".g.cs".Length];
            var declaredClass = "__PicoSerDe_" + tail;
            await Assert
                .That(text)
                .Contains("internal static class " + declaredClass)
                .Because(
                    $"{name} must declare the class its file name names ({declaredClass}) - the two "
                        + "places the name is written have to agree, and the assembly scope is in both"
                );

            await Assert
                .That(Count(text, "MethodImplOptions.NoInlining"))
                .IsEqualTo(2)
                .Because(
                    $"{name} must mark BOTH overloads NoInlining: an inlined helper puts the stackalloc "
                        + "back in the calling reader's frame, which is the whole defect"
                );

            await Assert
                .That(Count(text, "stackalloc char[128]"))
                .IsEqualTo(2)
                .Because(
                    $"{name} is the ONLY place the 128-char buffer may live — one per overload "
                        + "(Parse and TryParse)"
                );
        }
    }

    static int Count(string text, string needle)
    {
        var n = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; )
        {
            n++;
            i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal);
        }

        return n;
    }
}
