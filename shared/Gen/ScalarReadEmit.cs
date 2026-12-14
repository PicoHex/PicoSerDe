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
    /// The one type with no UTF-8 overload: `TimeSpan` parses `ReadOnlySpan<char>`. So the bytes
    /// are decoded into a stack buffer and handed to that overload — still the same parser, still
    /// no heap. <see cref="CharBudget"/> is checked first and a value that does not fit falls back
    /// to the string form, because whitespace padding has no length limit and a stack buffer does;
    /// `TimeSpan.Parse` accepts `"  1:02:03  "`.
    /// <para>
    /// <b>WHERE that buffer lives is the whole point of this file's second half.</b> Up to
    /// v2026.18.3 the emitters below wrote the <c>stackalloc</c> AT THE CALL SITE, which is inside
    /// the per-element loop of a generated sequence reader. A <c>stackalloc</c>'s lifetime ends when
    /// its METHOD returns, not at the end of the iteration that declared it, so a list of N
    /// TimeSpans reserved 256 bytes per element for the whole loop: 20,000 elements is 5 MB, which
    /// is more stack than the thread has, and the process died with <c>Stack overflow.</c> — an
    /// unrecoverable failure (on JSON, 6,000 elements was enough).
    /// </para>
    /// <para>
    /// The emitters therefore write a CALL into a helper, and the helper
    /// (<see cref="TimeSpanHelperSource"/>) owns the buffer, so the frame is reclaimed on every
    /// return and the loop's depth is constant. The helper is <c>[MethodImpl(NoInlining)]</c>
    /// because an inlined helper puts its frame back in the caller and the defect returns byte for
    /// byte — <c>TimeSpanListReadStackDepthTests</c> in the JSON, YAML and MessagePack suites goes
    /// red (by killing the test process) if that is ever lost.
    /// </para>
    /// <para>
    /// <b>Why the helper is emitted into the CONSUMER's assembly</b> (once per compilation, as an
    /// <c>internal static class</c>) rather than added to <c>PicoSerDe.Core</c>: generated code lives
    /// in the caller's assembly and can only call a public member of Core, and a crash fix is a patch
    /// release — adding public surface would force a minor version bump for it. The shape is the one
    /// `JsonSerializerGenerator` already uses for its cold-throw helper (`__PicoSerDe_ColdJson`), for
    /// the same reason and with the same one-per-assembly bookkeeping.
    /// </para>
    /// <para>
    /// <b>And why the emitted name carries the FORMAT <i>and</i> the ASSEMBLY.</b> Two axes, two
    /// collisions, both of them real:
    /// <list type="bullet">
    /// <item>
    /// <b>Format</b> — one consumer assembly can reference both PicoJetson and PicoYaml, and two
    /// analyzers can emit into it. Two <c>internal</c> declarations of one name in one assembly is
    /// CS0101, so the format tag is part of the name.
    /// </item>
    /// <item>
    /// <b>Assembly</b> — <c>internal</c> is not "invisible outside this assembly": a library that
    /// grants <c>InternalsVisibleTo</c> hands its internals to its consumer, and the consumer's
    /// compilation then sees BOTH its own generated helper and the library's under one name in the
    /// global namespace. That is CS0436 — a WARNING, with the compiler silently picking one copy, so
    /// the byte-identical copies hid it and the first edit to the helper would have made the
    /// consumer run the stale one with nothing red anywhere. The format tag does not fix that: every
    /// assembly using JSON emits the same <c>…_Json</c>. This is the defect 18.1 fixed for
    /// <c>__PicoSerDe_ColdJson_&lt;asm&gt;</c> and 18.2 for the helper namespaces, and the assembly
    /// suffix here is the same fix, spelled the same way — see
    /// <c>JsonSerializerGenerator.ColdHelperScopedClass</c>.
    /// </item>
    /// </list>
    /// </para>
    /// </summary>
    public const int CharBudget = 128;

    /// <summary>
    /// The format- and assembly-agnostic stem. It is NOT a class name on its own and is never
    /// emitted: everything that declares or calls the helper goes through
    /// <see cref="TimeSpanHelperClassFor"/>, which is the one place the two scoping suffixes are
    /// derived.
    /// </summary>
    public const string TimeSpanHelperStem = "__PicoSerDe_TimeSpanSpanRead";

    /// <summary>
    /// The name every emitted call site is written with, before <see cref="ScopeTimeSpanCalls"/>
    /// points it at the format's own copy: <c>&lt;stem&gt;_&lt;asm&gt;</c>. Left format-agnostic on
    /// purpose — the emitters write one spelling and the format tag is added on the text about to be
    /// handed to <c>AddSource</c>, the same division of labour as the cold-throw helper.
    /// <para>
    /// It is a property and not a <c>const</c> because it is derived from the compilation being
    /// emitted (<c>GenInfrastructure.AssemblyPrefix</c>), which is per-compilation state: a constant
    /// spelling is the very thing that produced CS0436.
    /// </para>
    /// </summary>
    public static string TimeSpanHelperClass => TimeSpanHelperStem + "_" + AssemblyScope;

    /// <summary>
    /// What a call site looks like in emitted text. Used to decide whether a compilation needs the
    /// helper file at all, so it must match what the emitters write — including the trailing dot,
    /// which keeps a mention of the class name in a comment from counting as a call.
    /// </summary>
    public static string TimeSpanHelperCall => TimeSpanHelperClass + ".";

    /// <summary>
    /// The class actually declared in the emitted file for <paramref name="formatTag"/>:
    /// <c>&lt;stem&gt;_&lt;format&gt;_&lt;asm&gt;</c> — the shape of
    /// <c>__PicoSerDe_ColdJson_&lt;asm&gt;</c>, with the format tag in the middle because the format
    /// axis already existed and this adds the second one.
    /// </summary>
    public static string TimeSpanHelperClassFor(string formatTag) =>
        TimeSpanHelperStem + "_" + formatTag + "_" + AssemblyScope;

    /// <summary>
    /// The <c>hintName</c> of the one file that declares the helper for the whole assembly. It
    /// carries the same two suffixes as the class name so the emitted file name says which assembly's
    /// copy it is — the file name is what a <c>-p:EmitCompilerGeneratedFiles</c> diff shows, and a
    /// diff that cannot tell two assemblies' copies apart is how the collision went unnoticed.
    /// </summary>
    public static string TimeSpanHelperHintNameFor(string formatTag) =>
        "PicoSerDeTimeSpanSpanRead_" + formatTag + "_" + AssemblyScope + ".g.cs";

    /// <summary>
    /// The assembly half of the emitted name, read out of <see cref="GenInfrastructure.AssemblyPrefix"/>: that
    /// prefix is <c>__PicoSerDe_&lt;sanitized assembly name&gt;</c> and is already the discriminator
    /// the helper namespaces use, so the class name and the namespace say the same thing instead of
    /// inventing a second convention. The name rather than a hash of it: two assemblies with one name
    /// cannot both be referenced from a single compilation, so it already discriminates, and it keeps
    /// the emitted text readable.
    /// <para>
    /// <b>The fallback, and why it is spelled out instead of guessed.</b> A null prefix would mean
    /// "emitted outside any assembly-scoped output", and there is no other per-compilation fact this
    /// file can read. <c>Unknown</c> is that case stated rather than hidden: it makes the emitted name
    /// deterministic (the same compilation always emits the same bytes, which the byte-for-byte
    /// baseline gate needs) and it is obviously not an assembly name, so a collision it would cause is
    /// findable rather than plausible. It matches <c>ColdHelperScopedClass</c>'s own fallback for the
    /// same reason. Today it is unreachable for all four formats that emit this helper: every one of
    /// them registers through <c>GenPipeline.RegisterAssemblyScopedTypesOutput</c>, which sets the
    /// prefix from the compilation's assembly name before calling <c>emitAll</c>.
    /// </para>
    /// </summary>
    private static string AssemblyScope
    {
        get
        {
            var prefix = GenInfrastructure.AssemblyPrefix;
            return
                prefix is { Length: > 0 }
                && prefix.StartsWith("__PicoSerDe_", StringComparison.Ordinal)
                ? prefix.Substring("__PicoSerDe_".Length)
                : "Unknown";
        }
    }

    /// <summary>
    /// Emits a read that leaves the value in <paramref name="local"/> and throws whatever the string
    /// overload throws (`FormatException`, `OverflowException`) — i.e. `Parse` semantics.
    /// <paramref name="provider"/> may be `null`, which is how the generated code asks for the
    /// current culture.
    /// </summary>
    public static void EmitTimeSpanParse(
        StringBuilder s,
        string ind,
        string spanExpr,
        string provider,
        string local
    ) =>
        s.Append(ind)
            .AppendLine(
                "System.TimeSpan "
                    + local
                    + " = "
                    + TimeSpanHelperClass
                    + ".Parse("
                    + spanExpr
                    + ", "
                    + provider
                    + ");"
            );

    /// <summary>
    /// Emits a read that leaves the parse verdict in <paramref name="okLocal"/> and the value in
    /// <paramref name="local"/> — `TryParse` semantics, for the sites that turn a failure into their
    /// own format-specific exception. <paramref name="declareLocal"/> is false for a site that
    /// already declared the local outside the branch (MessagePack's, whose other branch assigns the
    /// same local from raw ticks).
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
            s.Append(ind).AppendLine("System.TimeSpan " + local + ";");
        }

        s.Append(ind)
            .AppendLine(
                "bool "
                    + okLocal
                    + " = "
                    + TimeSpanHelperClass
                    + ".TryParse("
                    + spanExpr
                    + ", "
                    + provider
                    + ", out "
                    + local
                    + ");"
            );
    }

    /// <summary>
    /// Points every TimeSpan call site in <paramref name="text"/> at this format's copy of the helper.
    /// One pass here rather than a name parameter on every emitter: the call sites are written with
    /// the plain <see cref="TimeSpanHelperClass"/>, so a reader of the generators meets one spelling.
    /// The placeholder already carries the assembly scope, so this replacement only ever adds the
    /// format tag — the assembly half of the name is the same on both sides of it.
    /// </summary>
    public static string ScopeTimeSpanCalls(string text, string scopedClass) =>
        text.Contains(TimeSpanHelperCall, StringComparison.Ordinal)
            ? text.Replace(TimeSpanHelperCall, scopedClass + ".")
            : text;

    /// <summary>
    /// The helper, as a generated source file of its own — ONE per compilation per format, added only
    /// when some emitted file calls it.
    /// <para>
    /// <paramref name="scopedClass"/> is the format's own name for the class, built by
    /// <see cref="TimeSpanHelperClassFor"/>: <c>&lt;stem&gt;_&lt;format&gt;_&lt;asm&gt;</c>. It has to
    /// be distinct per FORMAT because two analyzers can emit into one consumer assembly (a project
    /// that serializes both JSON and YAML — CS0101 for two <c>internal</c> declarations of one name),
    /// and distinct per ASSEMBLY because <c>internal</c> + <c>InternalsVisibleTo</c> puts the
    /// library's copy and the consumer's own copy in one compilation (CS0436).
    /// </para>
    /// <para>
    /// The two methods are byte-for-byte the block the emitters used to write at the call site —
    /// same budget, same branch on the BYTE length, same <c>GetChars</c>, same <c>Slice(0, len)</c>,
    /// same parser overload, same provider — so the accepted set cannot move. The only difference is
    /// which frame owns the buffer.
    /// </para>
    /// </summary>
    public static string TimeSpanHelperSource(string scopedClass)
    {
        var s = new StringBuilder(1400);
        s.AppendLine("// <auto-generated/>");
        s.AppendLine("#nullable enable");
        s.AppendLine();
        s.Append("internal static class ");
        s.AppendLine(scopedClass);
        s.AppendLine("{");
        AppendTimeSpanHelperAttribute(s);
        s.AppendLine(
            "    internal static System.TimeSpan Parse(System.ReadOnlySpan<byte> utf8, System.IFormatProvider? provider)"
        );
        s.AppendLine("    {");
        AppendTimeSpanHelperBody(s, tryParse: false);
        s.AppendLine("    }");
        s.AppendLine();
        AppendTimeSpanHelperAttribute(s);
        s.AppendLine(
            "    internal static bool TryParse(System.ReadOnlySpan<byte> utf8, System.IFormatProvider? provider, out System.TimeSpan value)"
        );
        s.AppendLine("    {");
        AppendTimeSpanHelperBody(s, tryParse: true);
        s.AppendLine("    }");
        s.AppendLine("}");
        return s.ToString();
    }

    /// <summary>
    /// `[MethodImpl(MethodImplOptions.NoInlining)]`, spelled out in full: the helper file has no
    /// <c>using</c> lines, and this attribute is the one thing in it whose absence silently brings
    /// the stack overflow back.
    /// </summary>
    private static void AppendTimeSpanHelperAttribute(StringBuilder s) =>
        s.AppendLine(
            "    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]"
        );

    /// <summary>
    /// The shared body of both overloads: the `&lt;= CharBudget` arm decodes into a buffer THIS
    /// method owns and hands the char span to the parser; the long arm keeps the string call the
    /// pre-v2026.18.2 code used, because only it can answer a value longer than the budget.
    /// </summary>
    private static void AppendTimeSpanHelperBody(StringBuilder s, bool tryParse)
    {
        var parser = tryParse ? "System.TimeSpan.TryParse" : "System.TimeSpan.Parse";
        var call = tryParse ? ", provider, out value);" : ", provider);";

        s.Append("        if (utf8.Length <= ").Append(CharBudget).AppendLine(")");
        s.AppendLine("        {");
        s.Append("            System.Span<char> chars = stackalloc char[")
            .Append(CharBudget)
            .AppendLine("];");
        s.AppendLine("            int len = System.Text.Encoding.UTF8.GetChars(utf8, chars);");
        s.Append("            return ")
            .Append(parser)
            .Append("(chars.Slice(0, len)")
            .AppendLine(call);
        s.AppendLine("        }");
        s.Append("        return ")
            .Append(parser)
            .Append("(System.Text.Encoding.UTF8.GetString(utf8)")
            .AppendLine(call);
    }
}
