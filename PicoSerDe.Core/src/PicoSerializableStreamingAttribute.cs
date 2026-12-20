namespace PicoSerDe.Core;

/// <summary>
/// <c>[PicoSerializable]</c> that asks for the streaming reader and nothing else.
/// <para>
/// <b>The shape the owner chose.</b> The base <see cref="PicoSerializableAttribute"/> means "generate every
/// capability this type could have" - that is what it has always meant and it must keep meaning it, or a
/// consumer who wrote <c>[PicoSerializable]</c> would silently lose serializers to a version bump. A
/// SUBCLASS narrows the request: it names the one capability the type is marked for, and the generator
/// emits only that part. An attribute's own TYPE says which capability, so the generator asks about the
/// class instead of reading a bool whose absence would have to mean something.
/// </para>
/// <para>
/// <b>Why a subclass rather than <c>[PicoSerializable(Streaming = true)]</c>.</b> A named argument needs a
/// default, and the only default a bool can have is <c>false</c> - which would turn the base attribute's
/// meaning from "all" into "carefully chosen" the moment the property exists.
/// </para>
/// <para>
/// <b>What it buys.</b> The streaming reader is a whole extra emitter per type: 96 of 134 generated lines
/// per type in a 20-variant probe, 43,537 B of its 566,474 B of native MethodCode, and nothing in the
/// call-site pipelines asked whether anything streamed it. A type that IS streamed keeps its reader
/// through its call site (<c>DeserializeFromStreamAsync&lt;T&gt;</c>) whether or not it carries this
/// attribute - the attribute is for a type reached only by attribute pipelines, which have no call site to
/// learn from.
/// </para>
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Assembly,
    AllowMultiple = true
)]
public sealed class PicoSerializableStreamingAttribute : PicoSerializableAttribute
{
    public PicoSerializableStreamingAttribute() { }

    public PicoSerializableStreamingAttribute(Type type)
        : base(type) { }
}
