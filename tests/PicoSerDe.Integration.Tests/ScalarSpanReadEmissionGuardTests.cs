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

        await Assert
            .That(sites.Count)
            .IsGreaterThanOrEqualTo(6)
            .Because(
                "INI's reader reads decimal/Guid/TimeSpan through Utf8Parser, which is the narrower "
                    + "parser; converting it would widen the accepted set rather than preserve it. If "
                    + "this count drops, someone converted INI without a behaviour decision: "
                    + string.Join(" | ", sites)
            );
    }
}
