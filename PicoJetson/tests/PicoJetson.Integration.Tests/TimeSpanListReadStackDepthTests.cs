namespace PicoJetson.Tests;

/// <summary>A "list of durations" member — the shape that made the stack overflow.</summary>
[PicoSerializable]
public class TimeSpanListModel
{
    public List<TimeSpan> Spans { get; set; } = new();
}

/// <summary>
/// The element read must not hold a per-element stack allocation for the whole loop.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect this pins (v2026.18.3).</b> The generated reader for a <c>TimeSpan</c> element
/// lifted the value's UTF-8 into a <c>stackalloc char[128]</c> (256 bytes) and then called
/// <c>TimeSpan.Parse</c>. <c>stackalloc</c>'s lifetime ends when the <i>method</i> returns, not at
/// the end of the iteration that declared it, so those 256 bytes were reserved once per element
/// for the whole <c>while (reader.Read())</c> loop. 20,000 elements is 5 MB — more than the
/// thread's stack — and the process died with <c>Stack overflow.</c>, which is unrecoverable:
/// no <c>catch</c>, no <c>try</c>, no test framework can report it.
/// </para>
/// <para>
/// <b>Why this test and not a threshold.</b> The element count is chosen to be far above the
/// measured cliff (5,800 OK / 6,000 overflow on JSON) rather than at it: the defect is a
/// per-element multiply, so the assertion is "a list a user could plausibly write is read back",
/// not "element 5,999 behaves like element 6,000". The verification is the exit status of the
/// test *process* — a green run is the only outcome that proves the stack was released.
/// </para>
/// <para>
/// <b>What it cannot see.</b> The stack allocation is still emitted behind the fixed helper, so
/// a re-inline of that helper passes every value assertion in the repository and fails only
/// here. That is the reason the count is this large.
/// </para>
/// </remarks>
public class TimeSpanListReadStackDepthTests
{
    /// <summary>20,000 × 256 bytes ≈ 5 MB of un-reclaimed stack under the defect.</summary>
    public const int ElementCount = 20_000;

    internal static List<TimeSpan> Build(int count)
    {
        var spans = new List<TimeSpan>(count);
        for (var i = 0; i < count; i++)
            // Distinct, non-zero, and spanning the "-d.hh:mm:ss.fffffff" range.
            spans.Add(TimeSpan.FromTicks(i * 7_919_000_003L));
        return spans;
    }

    [Test]
    public async Task TwentyThousandTimeSpans_RoundTripWithoutExhaustingTheStack()
    {
        var model = new TimeSpanListModel { Spans = Build(ElementCount) };

        var json = JsonSerializer.SerializeToUtf8Bytes(model);
        var back = JsonSerializer.Deserialize<TimeSpanListModel>(json);

        await Assert.That(back).IsNotNull();
        await Assert.That(back!.Spans.Count).IsEqualTo(ElementCount);
        await Assert.That(back.Spans[0]).IsEqualTo(model.Spans[0]);
        await Assert.That(back.Spans[ElementCount - 1]).IsEqualTo(model.Spans[ElementCount - 1]);
    }

    /// <summary>
    /// The second half of the repair, and the half a 20,000-element run cannot prove on its own: the
    /// helper must be a method the JIT <b>refuses to inline</b>. `MethodImplOptions.NoInlining` is an
    /// instruction to the JIT, so the attribute is what is asked of the runtime here — asserted on the
    /// <b>compiled</b> type, not on the generator's text, so a generator that stopped writing it fails
    /// here instead of waiting for a user's long list to kill their process.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "The helper is resolved by a name the generator derives from this assembly's "
            + "own name, and it is not reachable-by-reflection-only: the generated reader calls both "
            + "overloads from its own body, so trimming cannot remove them. The lookup exists to read "
            + "back [MethodImpl(NoInlining)] as the runtime sees it."
    )]
    [Test]
    public async Task TheEmittedHelper_CarriesNoInlining_OnBothOverloads()
    {
        var helper = typeof(TimeSpanListReadStackDepthTests).Assembly.GetType(
            ExpectedHelperName(),
            throwOnError: false
        );

        await Assert
            .That(helper)
            .IsNotNull()
            .Because(
                "this assembly deserializes a JSON TimeSpan, so its generated code must carry the "
                    + $"assembly-wide helper under {ExpectedHelperName()}; without it the reader has no "
                    + "way to release the buffer"
            );

        foreach (var overload in new[] { "Parse", "TryParse" })
        {
            var method = helper!.GetMethod(
                overload,
                System.Reflection.BindingFlags.Static
                    | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Public
            );
            await Assert.That(method).IsNotNull().Because($"the helper must declare {overload}");

            var flags = method!.GetMethodImplementationFlags();
            await Assert
                .That(flags.HasFlag(System.Reflection.MethodImplAttributes.NoInlining))
                .IsTrue()
                .Because(
                    $"{ExpectedHelperName()}.{overload} carries {flags}; an inlined helper returns the "
                        + "stackalloc to the calling reader's frame and a long enough List<TimeSpan> "
                        + "overflows the stack again"
                );
        }
    }

    /// <summary>
    /// The exact type name this assembly's generated helper must have — <b>including the assembly
    /// scope</b>. That suffix is not decoration: <c>internal</c> is not invisible to a consumer the
    /// library grants <c>InternalsVisibleTo</c>, so a name that named only the format
    /// (<c>__PicoSerDe_TimeSpanSpanRead_Json</c>) was declared by the library AND by this test project
    /// under one name — CS0436, a warning, with the compiler silently picking one copy. The scope is
    /// derived the way the generator derives it (<c>GenPipeline.AssemblyName</c>: '.', '-' and ' ' →
    /// '_'), so this is a statement about THIS assembly rather than a copy of a constant.
    /// </summary>
    static string ExpectedHelperName() =>
        "__PicoSerDe_TimeSpanSpanRead_Json_"
        + typeof(TimeSpanListReadStackDepthTests)
            .Assembly.GetName()
            .Name!.Replace('.', '_')
            .Replace('-', '_')
            .Replace(' ', '_');
}
