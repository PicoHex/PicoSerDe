namespace PicoMsgPack.Tests;

/// <summary>A "list of durations" member — the shape that made the stack overflow.</summary>
public class MsgPackTimeSpanListModel
{
    public List<TimeSpan> Spans { get; set; } = new();
}

/// <summary>
/// The MessagePack sibling of <c>PicoJetson.Tests.TimeSpanListReadStackDepthTests</c>: the same
/// <c>stackalloc char[128]</c> was emitted into the per-element <c>for</c> loop that reads a
/// <c>array</c> of <c>TimeSpan</c> (<c>MsgPackSerializerGenerator.EmitScalarRead</c>, reached from
/// the element-read switch), so a 20,000-element array killed the process with
/// <c>Stack overflow.</c>
/// </summary>
/// <remarks>
/// A green run is the evidence: the pre-fix emission never got past element ~4,000, so no
/// assertion inside this method could ever have reported anything.
/// </remarks>
public class TimeSpanListReadStackDepthTests
{
    /// <summary>20,000 × 256 bytes ≈ 5 MB of un-reclaimed stack under the defect.</summary>
    public const int ElementCount = 20_000;

    internal static List<TimeSpan> Build(int count)
    {
        var spans = new List<TimeSpan>(count);
        for (var i = 0; i < count; i++)
            spans.Add(TimeSpan.FromTicks(i * 7_919_000_003L));
        return spans;
    }

    [Test]
    public async Task TwentyThousandTimeSpans_RoundTripWithoutExhaustingTheStack()
    {
        var model = new MsgPackTimeSpanListModel { Spans = Build(ElementCount) };

        var bytes = MsgPackSerializer.SerializeToUtf8Bytes(model);
        var back = MsgPackSerializer.Deserialize<MsgPackTimeSpanListModel>(bytes);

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
                "this assembly deserializes a MessagePack TimeSpan, so its generated code must carry "
                    + $"the assembly-wide helper under {ExpectedHelperName()}; without it the reader has "
                    + "no way to release the buffer"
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
    /// (<c>__PicoSerDe_TimeSpanSpanRead_MsgPack</c>) was declared by the library AND by this test
    /// project under one name — CS0436, a warning, with the compiler silently picking one copy. The
    /// scope is derived the way the generator derives it (<c>GenPipeline.AssemblyName</c>: '.', '-' and
    /// ' ' → '_'), so this is a statement about THIS assembly rather than a copy of a constant.
    /// </summary>
    static string ExpectedHelperName() =>
        "__PicoSerDe_TimeSpanSpanRead_MsgPack_"
        + typeof(TimeSpanListReadStackDepthTests)
            .Assembly.GetName()
            .Name!.Replace('.', '_')
            .Replace('-', '_')
            .Replace(' ', '_');
}
