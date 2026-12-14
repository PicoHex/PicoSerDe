using System.Globalization;
using System.Text;

namespace PicoSerDe.Integration.Tests;

// ── The acceptance set of a scalar read must not move ────────────────────────────────────────
//
// The scalar readers used to decode the value's UTF-8 into a `string` and hand that to the BCL
// parser; they now hand the parser the span itself (`decimal.Parse(ReadOnlySpan<byte>, …)`,
// `Guid.Parse(ReadOnlySpan<byte>)`, `TimeSpan.Parse(ReadOnlySpan<char>, …)`). "Accepted input
// set unchanged" is the whole contract of that edit, and it is the one thing a round-trip test
// cannot see: a round-trip only ever feeds values the WRITER produced, so every awkward form a
// reader has to refuse — or happens to accept — is outside the corpus by construction.
//
// So the oracle here is the BCL itself, and the assertion is an EQUIVALENCE, never an answer:
// for each wire text, what `decimal.Parse(text, NumberStyles.Number, InvariantCulture)` does is
// by definition what the generated reader must do, and the test asserts the reader agrees —
// including the entries that must be REFUSED, because a fast path that widens the accepted set
// (say `System.Buffers.Text.Utf8Parser`, which reads `1e5` as a decimal where `decimal.Parse`
// throws) is the failure this file exists to make red.
//
// The corpus below is the one the change was measured against (`.superpowers/sdd/perf-scalar/`,
// 682 rows); the rows that were *not* equal are pinned as well, on the type they belong to, so
// "we could have used Utf8Parser" cannot come back without an argument.

[PicoTomlSerializable]
public class ScalarAcceptanceToml
{
    public decimal D { get; set; }
    public Guid Id { get; set; }
    public TimeSpan Span { get; set; }
}

[PicoYamlSerializable]
public class ScalarAcceptanceYaml
{
    public decimal D { get; set; }
    public Guid Id { get; set; }
    public TimeSpan Span { get; set; }
}

public class ScalarSpanReadEquivalenceTests
{
    /// <summary>
    /// Wire texts for <c>decimal</c>, in the order the reader parses them. Every entry is fed to
    /// both arms; the interesting ones are the disagreements — whitespace and thousands separators
    /// (accepted by <c>NumberStyles.Number</c>, refused by <c>Utf8Parser</c>) and exponent
    /// notation (refused by <c>decimal.Parse</c>, accepted by <c>Utf8Parser</c>).
    /// </summary>
    static readonly string[] DecimalCorpus =
    [
        "0",
        "-0",
        "+1",
        "12345.67",
        "-12345.67",
        "1e5",
        "1E5",
        "1e-28",
        "1.5e3", // refused by NumberStyles.Number
        "NaN",
        "Infinity",
        "-Infinity",
        "infinity",
        " 12",
        "12 ",
        "  12  ",
        "\u00A012", // accepted: leading/trailing white
        "1,234.5",
        "1,234",
        "1,,2",
        "12,", // accepted: AllowThousands
        "(123)",
        "(123.5)", // refused: no AllowParentheses
        "abc",
        "-",
        "+",
        ".",
        "1.",
        ".1",
        "",
        " ",
        "79228162514264337593543950336", // refused: overflow
        "-79228162514264337593543950336",
        "79228162514264337593543950335", // decimal.MaxValue
        "0.0000000000000000000000000001",
        new string('0', 200) + "1", // longer than any stack buffer
    ];

    /// <summary>
    /// Every form <c>Guid.Parse(string)</c> accepts: 'N' (32 hex), 'D', 'B', 'P', 'X', each with
    /// and without surrounding whitespace. <c>Utf8Parser</c> takes the first four payloads only
    /// and nothing padded — that is the difference this list pins.
    /// </summary>
    static readonly string[] GuidCorpus =
    [
        "d6c2f4c0-1a2b-4c3d-8e9f-a0b1c2d3e4f5",
        "D6C2F4C0-1A2B-4C3D-8E9F-A0B1C2D3E4F5",
        "d6c2f4c01a2b4c3d8e9fa0b1c2d3e4f5",
        "{d6c2f4c0-1a2b-4c3d-8e9f-a0b1c2d3e4f5}",
        "(d6c2f4c0-1a2b-4c3d-8e9f-a0b1c2d3e4f5)",
        "{0xd6c2f4c0,0x1a2b,0x4c3d,{0x8e,0x9f,0xa0,0xb1,0xc2,0xd3,0xe4,0xf5}}",
        " d6c2f4c0-1a2b-4c3d-8e9f-a0b1c2d3e4f5",
        "d6c2f4c0-1a2b-4c3d-8e9f-a0b1c2d3e4f5 ",
        "  d6c2f4c0-1a2b-4c3d-8e9f-a0b1c2d3e4f5  ",
        "00000000-0000-0000-0000-000000000000",
        "FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF",
        "d6c2f4c0-1a2b-4c3d-8e9f-a0b1c2d3e4f", // 35 chars
        "d6c2f4c0-1a2b-4c3d-8e9f-a0b1c2d3e4f5f", // 37 chars
        "d6c2f4c01a2b4c3d8e9fa0b1c2d3e4f", // 31 chars
        "d6c2f4c0_1a2b_4c3d_8e9f_a0b1c2d3e4f5",
        "",
        " ",
        "{}",
        "()",
        "not-a-guid",
    ];

    /// <summary>
    /// The 'c' format's own shorthand, its four-field form (which <c>Utf8Parser</c> refuses), the
    /// padded forms, and the range edges. <c>TimeSpan.Parse(string)</c> takes all of them.
    /// </summary>
    static readonly string[] TimeSpanCorpus =
    [
        "1.02:03:04.5",
        "1.02:03:04",
        "02:03:04",
        "2:03:04",
        "1:2",
        "1:02",
        "-1:02:03",
        "+1:02:03",
        "0:0:0",
        "00:00:00",
        "0",
        "1",
        "-1",
        "1.5",
        "1:2:3:4", // accepted; Utf8Parser('c') refuses it
        "1:02:03:04",
        "1.02:03:04.1234567",
        "1.02:03:04.12345678", // 8 fractional digits: refused
        " 1:02:03",
        "1:02:03 ",
        "  1:02:03  ",
        "10675199.02:48:05.4775807", // TimeSpan.MaxValue
        "-10675199.02:48:05.4775808", // TimeSpan.MinValue
        "10675199.02:48:05.4775808", // refused: overflow
        "",
        " ",
        ":",
        "::",
        "1::",
        "+.5",
        "1 02:03:04",
    ];

    /// <summary>
    /// One comparable line per outcome: the value as the reference parser produced it, or the
    /// exception type it threw. Comparing exception TYPES (not just "threw") is deliberate —
    /// `TimeSpan.Parse` answers `OverflowException` and `FormatException` for different inputs.
    /// </summary>
    static string Oracle<T>(Func<T> read)
    {
        try
        {
            return read() switch
            {
                decimal d => "decimal:" + d.ToString(CultureInfo.InvariantCulture),
                Guid g => "guid:" + g.ToString("D"),
                TimeSpan t => "timespan:" + t.Ticks.ToString(CultureInfo.InvariantCulture),
                var other => "?" + other,
            };
        }
        catch (Exception e)
        {
            return "throws:" + e.GetType().Name;
        }
    }

    /// <summary>The same line, from the generated reader (or from its failure).</summary>
    static string Reader<TRead>(Func<TRead?> deserialize, string label)
    {
        try
        {
            TRead? model = deserialize();
            return model switch
            {
                ScalarAcceptanceToml m => label switch
                {
                    "D" => "decimal:" + m.D.ToString(CultureInfo.InvariantCulture),
                    "Id" => "guid:" + m.Id.ToString("D"),
                    _ => "timespan:" + m.Span.Ticks.ToString(CultureInfo.InvariantCulture),
                },
                ScalarAcceptanceYaml y => label switch
                {
                    "D" => "decimal:" + y.D.ToString(CultureInfo.InvariantCulture),
                    "Id" => "guid:" + y.Id.ToString("D"),
                    _ => "timespan:" + y.Span.Ticks.ToString(CultureInfo.InvariantCulture),
                },
                _ => "<null>",
            };
        }
        catch (Exception e)
        {
            return "throws:" + e.GetType().Name;
        }
    }

    // ── document text, one member at a time ────────────────────────────────────────────────────
    //
    // Only the VALUE is under test, so each document is the one line this format needs, with the
    // corpus text carried verbatim inside a quoted scalar. The escaping below is the format's own
    // requirement (a basic/double-quoted string), not a restatement of the hierarchy rule.

    static string TomlEscape(string text)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in text)
        {
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                default:
                    if (c < 0x20 || c == 0x7f)
                        sb.Append("\\u")
                            .Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }

        return sb.Append('"').ToString();
    }

    static string YamlEscape(string text)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in text)
        {
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                default:
                    if (c < 0x20 || c == 0x7f)
                        sb.Append("\\u")
                            .Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }

        return sb.Append('"').ToString();
    }

    static IEnumerable<(string Label, string Text)> Corpus() =>
        DecimalCorpus
            .Select(t => ("D", t))
            .Concat(GuidCorpus.Select(t => ("Id", t)))
            .Concat(TimeSpanCorpus.Select(t => ("Span", t)));

    /// <summary>
    /// What the reader's own arm must do with <paramref name="text"/>, expressed with the BCL call
    /// that arm is a span-overload of. The two formats are NOT the same oracle, and that is not a
    /// detail of the test: TOML's emitted TimeSpan read is `TryParse` with the verdict DISCARDED
    /// (a pre-existing behaviour of that emitter — it leaves the member at `default`), while
    /// YAML's is `Parse`, which throws. Preserving each site's own arm is the contract; quietly
    /// "fixing" TOML to throw would be exactly the behaviour change this lane must not make.
    /// <para>
    /// The readers pass no <c>IFormatProvider</c>, i.e. the current culture — so the oracle must ask
    /// the SAME question. Naming InvariantCulture here would pin the runner's culture into the
    /// expectation instead of the reader's behaviour.
    /// </para>
    /// </summary>
    static string OracleFor(bool toml, string label, string text) =>
        label switch
        {
            "D" => Oracle(() =>
                decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture)
            ),
            "Id" => Oracle(() => Guid.Parse(text)),
            _ => Oracle(() =>
                !toml ? TimeSpan.Parse(text)
                : TimeSpan.TryParse(text, out TimeSpan ts) ? ts
                : default(TimeSpan)
            ),
        };

    [Test]
    public async Task Toml_ScalarRead_AcceptsExactlyWhatTheBclAccepts()
    {
        var mismatches = new List<string>();
        foreach ((string label, string text) in Corpus())
        {
            string expected = OracleFor(toml: true, label, text);
            string actual = Reader<ScalarAcceptanceToml>(
                () =>
                    TomlSerializer.Deserialize<ScalarAcceptanceToml>(
                        Encoding.UTF8.GetBytes(label + " = " + TomlEscape(text))
                    ),
                label
            );

            if (actual != expected)
            {
                mismatches.Add($"{label} {Vis(text)}: bcl={expected} reader={actual}");
            }
        }

        await Assert
            .That(mismatches)
            .IsEmpty()
            .Because(
                "the TOML scalar reader must accept and refuse exactly what the BCL parser it replaced "
                    + "accepts and refuses. A row here names the value, so the fix is either to make the "
                    + "emitted read that value's equal or to leave that type on the string path: "
                    + string.Join(" | ", mismatches)
            );
    }

    [Test]
    public async Task Yaml_ScalarRead_AcceptsExactlyWhatTheBclAccepts()
    {
        var mismatches = new List<string>();
        foreach ((string label, string text) in Corpus())
        {
            string expected = OracleFor(toml: false, label, text);
            string actual = Reader<ScalarAcceptanceYaml>(
                () =>
                    YamlSerializer.Deserialize<ScalarAcceptanceYaml>(
                        Encoding.UTF8.GetBytes(label + ": " + YamlEscape(text))
                    ),
                label
            );

            if (actual != expected)
            {
                mismatches.Add($"{label} {Vis(text)}: bcl={expected} reader={actual}");
            }
        }

        await Assert
            .That(mismatches)
            .IsEmpty()
            .Because(
                "the YAML scalar reader must agree with the BCL parser it replaced — see the TOML test "
                    + "above for what a row means. "
                    + string.Join(" | ", mismatches)
            );
    }

    /// <summary>
    /// The forms that made <c>Utf8Parser</c> the wrong answer, pinned where they are decided rather
    /// than in prose. If a future edit swaps a reader onto `Utf8Parser` because it "already works
    /// for DateTime", these are the five rows that go red.
    /// </summary>
    [Test]
    public async Task Utf8Parser_IsNotEquivalentToAnyOfTheThreeBclParsers()
    {
        // decimal: refuses white padding and group separators …
        await Assert
            .That(Utf8ParserReadsWholeDecimal(" 12"))
            .IsFalse()
            .Because(
                "decimal.Parse(\" 12\", NumberStyles.Number, Invariant) accepts it; Utf8Parser does not"
            );
        await Assert
            .That(Utf8ParserReadsWholeDecimal("1,234.5"))
            .IsFalse()
            .Because("NumberStyles.Number allows thousands separators; Utf8Parser does not");

        // The nastiest shape of all: not a refusal, a PREFIX. `Utf8Parser` reports success for
        // "1,234.5" with `bytesConsumed == 1` and the value 1 — so a caller that ignores the
        // consumed count reads a thousand times less than the document says.
        await Assert
            .That(
                System.Buffers.Text.Utf8Parser.TryParse(
                    Encoding.UTF8.GetBytes("1,234.5"),
                    out decimal prefixValue,
                    out int prefixUsed
                )
                    ? (prefixValue, prefixUsed)
                    : (-1m, -1)
            )
            .IsEqualTo((1m, 1))
            .Because(
                "this is why the emitted read must be a whole-value parse, not a prefix parse"
            );

        // … and ACCEPTS exponent notation, which is the direction that widens the accepted set.
        await Assert
            .That(Utf8ParserReadsWholeDecimal("1e5"))
            .IsTrue()
            .Because("this is the dangerous half: the string path refuses \"1e5\"");
        await Assert
            .That(
                Oracle(() =>
                    decimal.Parse("1e5", NumberStyles.Number, CultureInfo.InvariantCulture)
                )
            )
            .StartsWith("throws:")
            .Because("a fast path that accepts what the string path refused is a behaviour change");

        // Guid: only the bare payloads, never the 'X' form and never a padded one.
        const string xForm = "{0xd6c2f4c0,0x1a2b,0x4c3d,{0x8e,0x9f,0xa0,0xb1,0xc2,0xd3,0xe4,0xf5}}";
        await Assert
            .That(Utf8ParserReadsWholeGuid(xForm, 'D'))
            .IsFalse()
            .Because("Guid.Parse(string) accepts the 'X' form; Utf8Parser has no 'X' format");

        // TimeSpan: the four-field shorthand `1:2:3:4` is legal for TimeSpan.Parse …
        await Assert
            .That(Utf8ParserReadsWholeTimeSpan("1:2:3:4"))
            .IsFalse()
            .Because("TimeSpan.Parse(\"1:2:3:4\") is 1.02:03:04; Utf8Parser('c') refuses it");

        // … and it takes `1,234.5` as the prefix `1` (one day) where `TimeSpan.Parse` throws. Same
        // hazard, different type: a partial read reported as success.
        //
        // NOT asserted: "Utf8Parser('c') refuses leading white". It does not — measured, `" 1:02:03"`
        // is consumed 8/8 and yields 01:02:03, exactly as `TimeSpan.Parse` does. Recorded because
        // the assumption is easy to make and it is wrong.
        await Assert
            .That(
                System.Buffers.Text.Utf8Parser.TryParse(
                    Encoding.UTF8.GetBytes("1,234.5"),
                    out TimeSpan prefix,
                    out int tsPrefixUsed,
                    'c'
                )
                    ? (prefix.Ticks, tsPrefixUsed)
                    : (-1L, -1)
            )
            .IsEqualTo((TimeSpan.FromDays(1).Ticks, 1))
            .Because("Utf8Parser('c') reads \"1,234.5\" as one day; TimeSpan.Parse throws");
    }

    /// <summary>
    /// Full-consumption semantics — the only comparison that is meaningful against `Parse`. It is
    /// also where `Utf8Parser` is at its most dangerous: it happily takes a PREFIX and reports how
    /// much it used, so a naive caller reads `1,234.5` as `1`.
    /// </summary>
    static bool Utf8ParserReadsWholeGuid(string text, char format) =>
        System.Buffers.Text.Utf8Parser.TryParse(
            Encoding.UTF8.GetBytes(text),
            out Guid _,
            out int used,
            format
        )
        && used == Encoding.UTF8.GetByteCount(text);

    static bool Utf8ParserReadsWholeTimeSpan(string text) =>
        System.Buffers.Text.Utf8Parser.TryParse(
            Encoding.UTF8.GetBytes(text),
            out TimeSpan _,
            out int used,
            'c'
        )
        && used == Encoding.UTF8.GetByteCount(text);

    static bool Utf8ParserReadsWholeDecimal(string text) =>
        System.Buffers.Text.Utf8Parser.TryParse(
            Encoding.UTF8.GetBytes(text),
            out decimal _,
            out int used
        )
        && used == Encoding.UTF8.GetByteCount(text);

    static string Vis(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in s)
        {
            if (c == '\\')
                sb.Append(@"\\");
            else if (c == '"')
                sb.Append("\\\"");
            else if (c < 0x20 || c > 0x7e)
                sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else
                sb.Append(c);
        }

        return sb.Append('"').ToString();
    }

    // ── the helper that OWNS the TimeSpan buffer agrees with the string path it replaced ──────────
    //
    // v2026.18.4 moved the `stackalloc char[128]` out of the generated reader's frame and into one
    // assembly-wide [MethodImpl(NoInlining)] helper (ScalarReadEmit.TimeSpanHelperSource), because a
    // stackalloc written at the call site of a sequence element is reserved once per element for the
    // whole loop and a long enough `List<TimeSpan>` killed the process. Moving the buffer must not move
    // the accepted set, so the oracle is the code v2026.18.2 ran — `TimeSpan.Parse(Encoding.UTF8
    // .GetString(bytes), provider)` — and the assertions below are EQUIVALENCES, never answers.
    //
    // Why an equivalence is the right proof here, by construction: the helper's `<= 128` arm decodes the
    // SAME bytes into a char span with the SAME `Encoding.UTF8.GetChars` (UTF-8 with replacement
    // fallback) and hands it to `TimeSpan.Parse(ReadOnlySpan<char>, IFormatProvider)`, which is the very
    // overload the `string` argument converts to in the long arm. Same parser, same provider, same
    // decoding — so the two arms can only differ by a bug in this file. The corpus is what would find
    // one, and the >128 rows are the ones that make the long arm run at all.

    /// <summary>
    /// Boundary rows in addition to <see cref="TimeSpanCorpus"/>: both arms of the 128-char fast path
    /// must be entered, so the padded lengths straddle the budget exactly (127/128/129) and then go past
    /// it (200/1000), and malformed UTF-8 is included because `GetString` and `GetChars` both substitute
    /// U+FFFD — a difference there would be a real behaviour change and is not one a "looks like a
    /// TimeSpan" corpus can see.
    /// </summary>
    static IEnumerable<byte[]> TimeSpanBoundaryCorpus()
    {
        foreach (var text in TimeSpanCorpus)
            yield return Encoding.UTF8.GetBytes(text);

        foreach (var length in new[] { 127, 128, 129, 200, 1000 })
        {
            const string Core = "1:02:03";
            var pad = length - Core.Length;
            yield return Encoding.UTF8.GetBytes(
                new string(' ', pad / 2) + Core + new string(' ', pad - pad / 2)
            );
            yield return Encoding.UTF8.GetBytes(new string(' ', length));
        }

        // Malformed UTF-8: a lone continuation byte, a truncated 3-byte sequence, and a surrogate
        // half. All three decode to U+FFFD in both the string and the char-span path.
        yield return [(byte)'1', (byte)':', 0x80, (byte)'2'];
        yield return [0xE2, 0x82, (byte)':', (byte)'0'];
        yield return [0xED, 0xA0, 0x80];
        yield return [(byte)'0', 0xFF, (byte)'0'];
    }

    /// <summary>The line v2026.18.2's reader produced: the string overload, same provider.</summary>
    static string ReferenceSpanRead(byte[] utf8, bool tryParse)
    {
        var text = Encoding.UTF8.GetString(utf8);
        return Oracle(() =>
        {
            if (!tryParse)
                return TimeSpan.Parse(text);
            return TimeSpan.TryParse(text, out var value) ? value : throw new FormatException();
        });
    }

    /// <summary>
    /// The same line from the emitted helper, called directly (it is internal to this assembly).
    /// <para>
    /// The name is spelled out, not resolved by reflection, so a rename is a COMPILE error here rather
    /// than a search that quietly finds nothing. Its assembly suffix
    /// (<c>_PicoSerDe_Integration_Tests</c> — this project's assembly name, sanitized the way
    /// <c>GenPipeline.AssemblyName</c> does it) is the CS0436 fix: without it a library granting
    /// <c>InternalsVisibleTo</c> and its consumer each declare an <c>internal</c> class of one name in
    /// the global namespace, and the compiler silently picks one copy.
    /// </para>
    /// </summary>
    static string HelperSpanRead(byte[] utf8, bool tryParse)
    {
        return Oracle(() =>
        {
            if (!tryParse)
                return __PicoSerDe_TimeSpanSpanRead_Toml_PicoSerDe_Integration_Tests.Parse(
                    utf8,
                    null
                );
            return __PicoSerDe_TimeSpanSpanRead_Toml_PicoSerDe_Integration_Tests.TryParse(
                utf8,
                null,
                out var value
            )
                ? value
                : throw new FormatException();
        });
    }

    static async Task AssertAgrees(byte[] utf8, string label, bool tryParse)
    {
        var expected = ReferenceSpanRead(utf8, tryParse);
        var actual = HelperSpanRead(utf8, tryParse);
        await Assert
            .That(actual)
            .IsEqualTo(expected)
            .Because(
                $"{label}: the helper and the string path it replaced must answer the same thing for "
                    + $"{(tryParse ? "TryParse" : "Parse")} of {Show(utf8)} — a fast path that moves the "
                    + "accepted set (either direction) is the one failure a \"behaviour unchanged\" "
                    + "edit cannot have"
            );
    }

    /// <summary>Printable form of a wire value, for a failure message.</summary>
    static string Show(byte[] utf8) =>
        utf8.Length == 0
            ? "(empty)"
            : $"'{Encoding.UTF8.GetString(utf8)}' ({utf8.Length} bytes, sha-like "
                + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(utf8))[..12]
                + ")";

    [Test]
    public async Task TimeSpanHelper_AgreesWithTheStringPath_OnEveryBoundaryRow()
    {
        var rows = TimeSpanBoundaryCorpus().ToList();

        await Assert
            .That(rows.Count)
            .IsGreaterThanOrEqualTo(44)
            .Because(
                "the corpus must straddle the 128-char budget on both sides and include malformed UTF-8; "
                    + $"a corpus that shrank would make the equivalence claim cheaper than it reads (it "
                    + $"holds {rows.Count} rows)"
            );

        foreach (var utf8 in rows)
        {
            await AssertAgrees(utf8, "boundary row", tryParse: false);
            await AssertAgrees(utf8, "boundary row", tryParse: true);
        }
    }

    /// <summary>
    /// 200,000 pseudo-random wire values, from a fixed seed so the run is reproducible, over an alphabet
    /// that produces both accepted and refused text (`:`, `.`, `-`, spaces, digits, letters, NUL, and
    /// bytes that are invalid UTF-8). This is the row that covers what a hand-written corpus cannot: the
    /// parser's own edge behaviour at lengths and shapes nobody thought to type.
    /// </summary>
    [Test]
    public async Task TimeSpanHelper_AgreesWithTheStringPath_OnTwoHundredThousandRandomValues()
    {
        const int Rows = 200_000;
        var random = new Random(20261210);
        char[] alphabet = ['0', '1', '2', '5', '9', ':', '.', '-', '+', ' ', 'T', 'x'];
        var failures = new List<string>();

        for (var row = 0; row < Rows; row++)
        {
            var length = random.Next(0, 48);
            var utf8 = new byte[length];
            for (var i = 0; i < length; i++)
            {
                utf8[i] =
                    random.Next(0, 10) == 0
                        ? (byte)random.Next(0, 256)
                        : (byte)alphabet[random.Next(alphabet.Length)];
            }

            foreach (var tryParse in new[] { true, false })
            {
                var expected = ReferenceSpanRead(utf8, tryParse);
                var actual = HelperSpanRead(utf8, tryParse);
                if (actual != expected && failures.Count < 10)
                    failures.Add(
                        $"{(tryParse ? "TryParse" : "Parse")}({Show(utf8)}): reference={expected} helper={actual}"
                    );
            }
        }

        await Assert
            .That(failures)
            .IsEmpty()
            .Because(
                $"{Rows} random wire values were fed to both the emitted helper and the string path it "
                    + "replaced, and every one of them must answer identically — first disagreements: "
                    + string.Join(" | ", failures)
            );
    }
}
