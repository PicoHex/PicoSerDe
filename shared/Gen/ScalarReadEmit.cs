// One home for "read a scalar out of the wire span", so the four generators that emit a
// <Parse>(Encoding.UTF8.GetString(span)) do not each spell the replacement out by hand.
//
// WHAT IS BEING REPLACED, AND WHY IT IS SAFE. The generated readers decoded the value's
// UTF-8 bytes into a `string` and handed that to the BCL parser. The BCL parsers have a
// `ReadOnlySpan<byte>` (decimal, Guid) or `ReadOnlySpan<char>` (TimeSpan) overload, and the
// rule this file is built on is: **call the SAME parser on the same text, minus the string**.
// The equivalence is not a property of a sample — the string overload is `Parse(new
// ReadOnlySpan<char>(...)` on the very span we now hand it, so the accepted set cannot move.
// It was measured anyway before it was relied on (682 corpus rows, `.superpowers/sdd/
// perf-scalar/`): decimal 0/78 disagreed, Guid 0/27, TimeSpan 0/48, including leading and
// trailing whitespace, thousands separators, parentheses, every Guid form (N/D/B/P/X), the
// four-field `d:h:m:s` TimeSpan form, TimeSpan.MaxValue/MinValue and their overflow, decimal
// overflow, 1000-character inputs, and malformed UTF-8 (`GetString` substitutes U+FFFD; so
// does `GetChars`, and `decimal.Parse(ReadOnlySpan<byte>)`).
//
// WHAT IS DELIBERATELY NOT HERE: `System.Buffers.Text.Utf8Parser`. It is the obvious
// candidate and it is WRONG for all three types, in opposite directions, which is why this
// file does not offer it:
//   * decimal — `Utf8Parser.TryParse` **rejects** `" 12"`, `"12 "`, `"1,234.5"` and `"12,"`
//     that `decimal.Parse(_, NumberStyles.Number, _)` accepts, AND **accepts** `"1e5"`,
//     `"1e-28"` and `"7.92…e28"` that it rejects. A fast path that widens the accepted set is
//     the one failure mode a "behaviour must not change" change cannot have.
//   * Guid — `Utf8Parser` understands only the bare 'D'/'N'/'B'/'P' payloads; it rejects the
//     surrounding whitespace and the whole 'X' form (`{0x…,0x…,…}`) that `Guid.Parse(string)`
//     accepts.
//   * TimeSpan — `Utf8Parser` with 'c' rejects the four-field `"1:2:3:4"` form and every
//     whitespace-padded value that `TimeSpan.Parse(string)` accepts.
// The JSON generator has used `Utf8Parser.TryParse(…, 'O')` for DateTime since before this
// file, and there it is correct: it is a *fast path with the original call as its fallback*
// (`JsonSerializerGenerator` emits the `DateTime.TryParse` arm right behind it), so a widened
// or narrowed fast path cannot be observable. No BCL parser below needs that dance, because
// each one has an overload that takes the span itself.

using System.Text;

namespace PicoSerDe.Gen;

internal static class ScalarReadEmit
{
    /// <summary>
    /// `decimal.Parse(<span>, <numberStyles>, <provider>)` — the byte-span overload of the
    /// same parser the string overload calls. <paramref name="numberStyles"/> and
    /// <paramref name="provider"/> are literal expressions: the caller owns them, because
    /// they are exactly what differs between formats (TOML/YAML/INI pass
    /// `NumberStyles.Number`, MessagePack passes it without `AllowThousands`).
    /// </summary>
    public static string DecimalParse(string spanExpr, string numberStyles, string provider) =>
        "decimal.Parse(" + spanExpr + ", " + numberStyles + ", " + provider + ")";

    /// <summary>The `TryParse` sibling of <see cref="DecimalParse"/>, for the sites that
    /// turn a failure into their own format-specific exception.</summary>
    public static string DecimalTryParse(
        string spanExpr,
        string numberStyles,
        string provider,
        string outLocal
    ) =>
        "decimal.TryParse("
        + spanExpr
        + ", "
        + numberStyles
        + ", "
        + provider
        + ", out "
        + outLocal
        + ")";

    /// <summary>`System.Guid.Parse(<span>)` — the UTF-8 overload of the same parser.</summary>
    public static string GuidParse(string spanExpr) => "System.Guid.Parse(" + spanExpr + ")";

    /// <summary>`System.Guid.TryParse(<span>, out <paramref name="outLocal"/>)`.</summary>
    public static string GuidTryParse(string spanExpr, string outLocal) =>
        "System.Guid.TryParse(" + spanExpr + ", out " + outLocal + ")";

    /// <summary>
    /// The one type with no UTF-8 overload: `TimeSpan` parses `ReadOnlySpan<char>`. So the
    /// bytes are decoded into a stack buffer and handed to that overload — still the same
    /// parser, still no heap. <see cref="CharBudget"/> is checked first and a value that does
    /// not fit falls back to the string form, because whitespace padding has no length limit
    /// and a stack buffer does; `TimeSpan.Parse` accepts `"  1:02:03  "`.
    /// </summary>
    public const int CharBudget = 128;

    /// <summary>
    /// Emits a block that leaves the value in <paramref name="local"/> and throws whatever
    /// the string overload throws (`FormatException`, `OverflowException`) — i.e. `Parse`
    /// semantics. <paramref name="provider"/> may be `null`, which is how the generated code
    /// asks for the current culture.
    /// </summary>
    public static void EmitTimeSpanParse(
        StringBuilder s,
        string ind,
        string spanExpr,
        string provider,
        string local
    )
    {
        BeginTimeSpan(s, ind, local);
        s.Append(ind).AppendLine("if (" + spanExpr + ".Length <= " + CharBudget + ")");
        s.Append(ind).AppendLine("{");
        ReadChars(s, ind, spanExpr, local);
        s.Append(ind)
            .AppendLine(
                "    "
                    + local
                    + " = System.TimeSpan.Parse("
                    + local
                    + "Chars.Slice(0, "
                    + local
                    + "Len), "
                    + provider
                    + ");"
            );
        s.Append(ind).AppendLine("}");
        s.Append(ind).AppendLine("else");
        s.Append(ind).AppendLine("{");
        s.Append(ind)
            .AppendLine(
                "    "
                    + local
                    + " = System.TimeSpan.Parse(System.Text.Encoding.UTF8.GetString("
                    + spanExpr
                    + "), "
                    + provider
                    + ");"
            );
        s.Append(ind).AppendLine("}");
    }

    /// <summary>
    /// Emits a block that leaves the parse verdict in <paramref name="okLocal"/> and the value
    /// in <paramref name="local"/> — `TryParse` semantics, for the sites that turn a failure
    /// into their own format-specific exception. <paramref name="declareLocal"/> is false for
    /// a site that already declared the local outside the branch (MessagePack's, whose other
    /// branch assigns the same local from raw ticks).
    /// </summary>
    public static void EmitTimeSpanTryParse(
        StringBuilder s,
        string ind,
        string spanExpr,
        string provider,
        string local,
        string okLocal,
        bool declareLocal = true
    )
    {
        if (declareLocal)
        {
            BeginTimeSpan(s, ind, local);
        }

        s.Append(ind).AppendLine("bool " + okLocal + ";");
        s.Append(ind).AppendLine("if (" + spanExpr + ".Length <= " + CharBudget + ")");
        s.Append(ind).AppendLine("{");
        ReadChars(s, ind, spanExpr, local);
        s.Append(ind)
            .AppendLine(
                "    "
                    + okLocal
                    + " = System.TimeSpan.TryParse("
                    + local
                    + "Chars.Slice(0, "
                    + local
                    + "Len), "
                    + provider
                    + ", out "
                    + local
                    + ");"
            );
        s.Append(ind).AppendLine("}");
        s.Append(ind).AppendLine("else");
        s.Append(ind).AppendLine("{");
        s.Append(ind)
            .AppendLine(
                "    "
                    + okLocal
                    + " = System.TimeSpan.TryParse(System.Text.Encoding.UTF8.GetString("
                    + spanExpr
                    + "), "
                    + provider
                    + ", out "
                    + local
                    + ");"
            );
        s.Append(ind).AppendLine("}");
    }

    private static void BeginTimeSpan(StringBuilder s, string ind, string local) =>
        s.Append(ind).AppendLine("System.TimeSpan " + local + ";");

    private static void ReadChars(StringBuilder s, string ind, string spanExpr, string local)
    {
        s.Append(ind)
            .AppendLine(
                "    System.Span<char> " + local + "Chars = stackalloc char[" + CharBudget + "];"
            );
        s.Append(ind)
            .AppendLine(
                "    int "
                    + local
                    + "Len = System.Text.Encoding.UTF8.GetChars("
                    + spanExpr
                    + ", "
                    + local
                    + "Chars);"
            );
    }
}
