// The one post-processing step every generator runs over its emitted source before `AddSource`
// (`SourceCompaction.Compact`). It removes the LAYOUT — leading indentation, trailing whitespace,
// entirely blank lines — and keeps the line structure, the newlines and the generated header.
//
// WHY A POST-PASS AND NOT 1,286 EDITS. The generators build their text with hand-written
// `AppendLine("    …")` calls: 1,286 of them across the five `.Gen` projects and `shared/Gen`
// (measured: `grep -c 'AppendLine("    '`). Nothing reads that indentation — it does not reach the
// compiler as anything but trivia — yet on the checked-in baseline it is **178,393 of 623,787 bytes
// (28.6%)**, plus 1,030 lines that are entirely blank. Removing it at each of those 1,286 sites would
// be 1,286 chances to change an emitted LINE, each one invisible in review; removing it once, at the
// boundary where a finished string becomes a source file, is one function with one contract. The
// emitters are untouched by design: this file is the only place that knows generated text may be
// re-laid-out, and the 15 `AddSource` call sites are the only place it is called.
//
// WHAT "LAYOUT" CANNOT MEAN. C# is position-sensitive inside a literal. A continued verbatim literal
// (`@"one⏎        two"`) and a raw literal (`"""⏎    body⏎    """`) carry their leading whitespace as
// **data**, and stripping it changes what the emitted program does — silently, and only for the shapes
// whose literals happened to be indented. So the transform cannot be a regular expression over lines,
// nor a `Split('\n')` with `TrimStart()`; it has to know which characters are code and which are
// literal text. That is the whole reason this file is a scanner and not three lines:
//
//   * `"` opens a string only where the lexer says a string can start, so `"` inside a comment, `'`
//     inside a literal, and `//` inside a string are all inert;
//   * `""` inside a verbatim literal is an escaped quote, not two closes;
//   * a raw literal is closed by a run of at least as many quotes as opened it;
//   * `@` and `$` are prefixes, so `@"`, `$@"`, `@$"` and `$"` all reach the same opening quote;
//   * a line that BEGINS inside a multi-line literal keeps every character it has, indentation included.
//
// DESIGNED SCOPE, STATED. Three simplifications, each of which can only ever KEEP text (never damage
// it), so a gap here cannot produce a wrong program:
//
//   1. **Interpolation holes are not re-lexed.** `$"…{x}…"` is scanned like the plain literal it
//      shares its delimiters with. A hole containing a further string literal would therefore end the
//      scan early at that literal's opening quote. Measured on the baseline: 311 `$"` literals, every
//      one with a plain expression in its hole and none with a nested literal, so this costs nothing
//      today; if an emitter ever writes one, the consequence is that the rest of that line is treated
//      as code and its leading whitespace is stripped — a shorter line, not a different program.
//   2. **`{` and `}` are not tracked.** They only matter for the case above; `{{`/`}}` escapes change
//      nothing about where a literal ends.
//   3. **Whitespace inside a block comment is treated as layout** (stripped). It is comment prose, not
//      data, and the baseline carries no block comments at all (measured: 0 occurrences of `/*`).
//
// LINE ENDINGS ARE PRESERVED, AND THAT IS LOAD-BEARING. The generators use `StringBuilder.AppendLine`,
// so the emitted bytes carry `Environment.NewLine` (CRLF here, LF on CI), while the checked-in baseline
// is stored with CRLF. A transform that normalised or re-joined separators would rewrite the end of
// every line of every generated file, and `GeneratedBaselineRegenerationGateTests` would report a
// difference in all 96 of them for a reason nobody asked for. So each kept line is re-emitted with the
// separator that actually terminated it.
//
// THE CONTRACT, in one sentence: each line is rebuilt from the characters that are not code-level
// whitespace, blank lines are dropped, and the surviving lines keep the separator they arrived with.
// `SourceCompactionTests` pins each clause, including an ablation that runs the naive transform over the
// same payload and requires it to destroy the literal it must not touch.

namespace PicoSerDe.Gen;

using System;
using System.Text;

/// <summary>
/// Removes layout from emitted source text without touching literal contents. See the file comment for
/// the contract, the reasons it is a scanner rather than a regular expression, and the three stated
/// simplifications.
/// </summary>
internal static class SourceCompaction
{
    /// <summary>
    /// <paramref name="source"/> with its layout removed: no line begins with whitespace, no line ends with
    /// whitespace, no line is blank. Literal contents, comments, the file's line separator and the order of
    /// every surviving line are unchanged. Idempotent: compacting the result returns it unchanged.
    /// </summary>
    public static string Compact(string source)
    {
        // Nothing to lay out. Returned as the caller's own instance rather than rebuilt, so that "this is
        // already compact" is the same string, not merely an equal one.
        if (source.Length == 0)
            return source;

        var output = new StringBuilder(source.Length);
        var lexer = new Lexer();
        var wroteLine = false;
        var pendingSeparator = string.Empty;

        var lineStart = 0;
        while (lineStart < source.Length)
        {
            var lineEnd = lineStart;
            while (lineEnd < source.Length && source[lineEnd] != '\r' && source[lineEnd] != '\n')
                lineEnd++;

            // The separator that terminated this line: CRLF where the generator emitted CRLF, LF where it
            // emitted LF, and nothing on a final line with no break. Read here and re-emitted only if the
            // line survives, so dropping a blank line takes its separator with it.
            var separator = string.Empty;
            if (lineEnd < source.Length)
                separator =
                    source[lineEnd] == '\r'
                    && lineEnd + 1 < source.Length
                    && source[lineEnd + 1] == '\n'
                        ? "\r\n"
                        : source[lineEnd].ToString();

            // One pass over the line: run the lexer and record the first and last character that is NOT
            // code-level whitespace. Everything outside that range is layout.
            var firstContent = -1;
            var lastContent = -1;
            var position = lineStart;
            while (position < lineEnd)
            {
                var stateBefore = lexer.State;
                var consumed = lexer.Advance(source, position, lineEnd);
                if (consumed < 1)
                    consumed = 1;

                // Which of the characters just consumed are layout? Only whitespace, and only where no
                // literal is open: inside a verbatim or raw literal, whitespace is the VALUE.
                var stop = Math.Min(position + consumed, lineEnd);
                for (var k = position; k < stop; k++)
                {
                    var isLayout = IsLayoutWhitespace(source[k], stateBefore);

                    // Leading layout is skipped, trailing layout is trimmed: the range runs from the first
                    // character that is not layout to the last one, so interior whitespace (between tokens,
                    // or at the end of a line inside a literal) is kept because it falls inside the range.
                    if (isLayout && firstContent < 0)
                        continue;

                    if (firstContent < 0)
                        firstContent = k;

                    if (!isLayout)
                        lastContent = k + 1;
                }

                position = stop;
            }

            // A line has ended, so the states that cannot outlive one are reset. `//` genuinely ends here;
            // a regular string and a char literal cannot contain a raw newline in C#, so reaching this point
            // still inside one means this scanner lost its place, and carrying that loss into every
            // following line would be worse than starting the next line honestly in code.
            lexer.EndLine();

            // A line with no content is a blank line (or a line that was nothing but indentation): pure
            // layout, dropped with its separator. A line that began inside a literal never reaches this
            // branch, because every character of it counts as content.
            if (firstContent >= 0)
            {
                if (wroteLine)
                    output.Append(pendingSeparator);

                output.Append(source, firstContent, lastContent - firstContent);
                pendingSeparator = separator;
                wroteLine = true;
            }

            lineStart = lineEnd + separator.Length;
            if (lineStart > source.Length)
                lineStart = source.Length;
        }

        // The file's own final line break is structure, not layout: a file that ended with one still does,
        // so the last kept line re-emits the separator it arrived with.
        if (wroteLine)
            output.Append(pendingSeparator);

        return output.ToString();
    }

    /// <summary>
    /// Is <paramref name="c"/> a character this transform may remove, given the lexer was in
    /// <paramref name="state"/> where it appears? Only horizontal whitespace qualifies, and only outside a
    /// literal — whitespace inside a verbatim or raw literal is part of the value C# will produce.
    /// </summary>
    static bool IsLayoutWhitespace(char c, LexerState state)
    {
        if (c != ' ' && c != '\t')
            return false;

        return state is LexerState.Code or LexerState.LineComment or LexerState.BlockComment;
    }

    /// <summary>
    /// The states this transform has to distinguish. Deliberately small: everything the layout decision
    /// needs is "am I inside something whose characters are data", and the finer distinctions below exist
    /// only because they end differently.
    /// </summary>
    enum LexerState
    {
        /// <summary>Ordinary C# text: indentation here is layout.</summary>
        Code,

        /// <summary>A <c>//</c> comment. Ends at the end of the line, which is why the caller resets it.</summary>
        LineComment,

        /// <summary>A <c>/* */</c> comment. Spans lines; held so a quote inside it cannot open a literal.</summary>
        BlockComment,

        /// <summary>A <c>"…"</c> string, <c>$"…"</c> included (see simplification 1 in the file comment).</summary>
        RegularString,

        /// <summary>A <c>'…'</c> char literal.</summary>
        CharLiteral,

        /// <summary>An <c>@"…"</c> string, <c>$@"…"</c> and <c>@$"…"</c> included. Spans lines; <c>""</c> is one quote.</summary>
        VerbatimString,

        /// <summary>A <c>"""…"""</c> raw string, opened by a run of three or more quotes. Spans lines.</summary>
        RawString,
    }

    /// <summary>
    /// A single-document C# lexical scanner — enough of the real lexer to answer one question: is this
    /// character code, or is it part of a literal that carries it as data? It tracks no syntax, resolves no
    /// names and reports no errors; it only has to end every literal where the compiler would.
    /// </summary>
    struct Lexer
    {
        /// <summary>The state to resume in. Carried across lines, because a verbatim or raw literal can.</summary>
        public LexerState State;

        /// <summary>How many quotes opened the current raw literal; a run at least that long closes it.</summary>
        int _rawDelimiterLength;

        /// <summary>
        /// The line this scanner was reading has ended. Three of the states cannot span one: a <c>//</c>
        /// comment ends at the newline by definition, and a regular string or char literal cannot contain a
        /// raw newline in C#. Verbatim and raw literals can and do, so those two are carried across.
        /// </summary>
        public void EndLine()
        {
            if (
                State
                is LexerState.LineComment
                    or LexerState.RegularString
                    or LexerState.CharLiteral
            )
                State = LexerState.Code;
        }

        /// <summary>
        /// Consume the token that starts at <paramref name="index"/> and report how many characters it used
        /// — never zero, never past <paramref name="end"/>, so the caller's one-pass loop always advances.
        /// </summary>
        public int Advance(string source, int index, int end)
        {
            var c = source[index];

            switch (State)
            {
                case LexerState.Code:
                    return AdvanceCode(source, index, end, c);

                case LexerState.RegularString:
                    // A backslash escape makes the next character a literal character, whatever it is —
                    // which is how \" stays inside the string instead of closing it.
                    if (c == '\\')
                        return index + 1 < end ? 2 : 1;
                    if (c == '"')
                        State = LexerState.Code;
                    return 1;

                case LexerState.CharLiteral:
                    if (c == '\\')
                        return index + 1 < end ? 2 : 1;
                    if (c == '\'')
                        State = LexerState.Code;
                    return 1;

                case LexerState.VerbatimString:
                    // No escapes at all: a doubled quote is the escape, and a single one closes the literal.
                    if (c != '"')
                        return 1;
                    if (index + 1 < end && source[index + 1] == '"')
                        return 2;
                    State = LexerState.Code;
                    return 1;

                case LexerState.RawString:
                    if (c != '"')
                        return 1;
                    var run = QuoteRun(source, index, end);
                    if (run < _rawDelimiterLength)
                        return run; // a shorter run is content, not a close
                    State = LexerState.Code;
                    return run;

                case LexerState.LineComment:
                    // The caller resets this state at the end of the line; nothing here can end it early.
                    return 1;

                case LexerState.BlockComment:
                    if (c == '*' && index + 1 < end && source[index + 1] == '/')
                    {
                        State = LexerState.Code;
                        return 2;
                    }
                    return 1;

                default:
                    return 1;
            }
        }

        /// <summary>
        /// The <see cref="LexerState.Code"/> arm: the only place a literal or a comment can OPEN. Order
        /// matters — the two-character forms are tested before the single-character ones they start with.
        /// </summary>
        int AdvanceCode(string source, int index, int end, char c)
        {
            switch (c)
            {
                case '/':
                    if (index + 1 < end && source[index + 1] == '/')
                    {
                        State = LexerState.LineComment;
                        return 2;
                    }
                    if (index + 1 < end && source[index + 1] == '*')
                    {
                        State = LexerState.BlockComment;
                        return 2;
                    }
                    return 1;

                case '\'':
                    State = LexerState.CharLiteral;
                    return 1;

                // `@"` opens a verbatim string, and `@$"` / `$@"` are the same literal with interpolation
                // in front of it. The `$` needs no arm of its own below: as a bare prefix it changes
                // nothing about where the literal ends, so it is consumed as an ordinary character and the
                // quote behind it opens the string.
                case '@':
                    if (index + 1 < end && source[index + 1] == '$')
                        return index + 2 < end && source[index + 2] == '"'
                            ? OpenLiteral(source, index + 2, end, verbatim: true) + 2
                            : 1;
                    return index + 1 < end && source[index + 1] == '"'
                        ? OpenLiteral(source, index + 1, end, verbatim: true) + 1
                        : 1;

                case '"':
                    return OpenLiteral(source, index, end, verbatim: false);

                default:
                    return 1;
            }
        }

        /// <summary>
        /// A literal starts at the quote at <paramref name="quote"/>: a run of three or more quotes is a raw
        /// string (and the run length is its delimiter), anything shorter is an ordinary or verbatim string.
        /// Returns how many characters the opening consumed.
        /// </summary>
        int OpenLiteral(string source, int quote, int end, bool verbatim)
        {
            var run = QuoteRun(source, quote, end);
            if (run >= 3)
            {
                State = LexerState.RawString;
                _rawDelimiterLength = run;
                return run;
            }

            State = verbatim ? LexerState.VerbatimString : LexerState.RegularString;
            return 1;
        }

        /// <summary>How many consecutive quotes begin at <paramref name="index"/> (stopping at the line's end).</summary>
        static int QuoteRun(string source, int index, int end)
        {
            var run = 0;
            while (index + run < end && source[index + run] == '"')
                run++;
            return run;
        }
    }
}
