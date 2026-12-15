namespace PicoYaml;

public class YamlOptions : SerOptions
{
    public bool Indented { get; set; } = false;

    /// <summary>
    /// Controls when properties are skipped based on their value. Default:
    /// <see cref="PicoIgnoreCondition.Never"/>. A null <b>member</b> is omitted
    /// whatever this is set to; null elements and null dictionary values keep their
    /// <c>null</c> literal. <see cref="PicoIgnoreCondition.Always"/> has no global meaning
    /// either: as a default it behaves like <see cref="PicoIgnoreCondition.Never"/>.
    /// </summary>
    public PicoIgnoreCondition DefaultIgnoreCondition { get; set; } = PicoIgnoreCondition.Never;

    /// <summary>
    /// The token budget a <see cref="YamlReader"/> enforces while reading a document.
    /// Default: 100_000. This is a budget <b>we</b> set, not a YAML limit: a document that
    /// needs more tokens is not invalid, it only exceeds what we are willing to read in one
    /// call - raise this to read it. Exceeding it throws <see cref="FormatException"/>.
    /// </summary>
    public int MaxTokens { get; set; } = 100_000;
}
