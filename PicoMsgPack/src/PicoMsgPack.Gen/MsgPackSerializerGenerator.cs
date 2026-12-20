namespace PicoMsgPack.Gen;

using Microsoft.CodeAnalysis.CSharp;
using AnonFieldInfo = PicoSerDe.Gen.AnonFieldInfo;
using AnonPipelineConfig = PicoSerDe.Gen.AnonPipelineConfig;
using Arity = PicoSerDe.Gen.AttributeArity;
using AttributeLookup = PicoSerDe.Gen.AttributeLookup;
using DefaultLiteralRow = PicoSerDe.Gen.DefaultLiteralRow;
using DefaultLiterals = PicoSerDe.Gen.DefaultLiterals;
using FusedEmit = PicoSerDe.Gen.FusedEmit;
using GenPipeline = PicoSerDe.Gen.GenPipeline;
using PropertyInfo = PicoSerDe.Gen.PropertyInfo;
using TypeCapability = PicoSerDe.Gen.TypeCapability;
using ScalarReadEmit = PicoSerDe.Gen.ScalarReadEmit;
using TypeInfo = PicoSerDe.Gen.TypeInfo;

[Generator(LanguageNames.CSharp)]
public sealed class MsgPackSerializerGenerator : IIncrementalGenerator
{
    private static readonly PicoSerDe.Gen.FormatConfig Config = new(
        "MsgPackSerializer",
        "PicoMsgPack",
        "msgpack",
        "MsgPackConstructorAttribute"
    );

    private static readonly DiagnosticDescriptor AnonRequiresCSharp12 = new(
        id: "PICOMSG003",
        title: "Anonymous types require C# 12+",
        messageFormat: "Anonymous type serialization requires C# 12 or later",
        category: "PicoMsgPack.Gen",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true
    );

    private static readonly DiagnosticDescriptor AnonRequiresUnsafe = new(
        id: "PICOMSG004",
        title: "Requires AllowUnsafeBlocks",
        messageFormat: "Anonymous type serialization requires AllowUnsafeBlocks to be enabled",
        category: "PicoMsgPack.Gen",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true
    );

    private static readonly PicoSerDe.Gen.AttributeHelpers Attrs = new(
        _ => false,
        _ => null,
        HasMsgPackIgnore,
        GetMsgPackConverter,
        _ => null,
        GetIntKey: GetMsgPackKey,
        OverrideKindWithStringOnConverter: true
    );

    private static readonly PicoSerDe.Gen.AnonFormatConfig AnonCfg = new(
        HasNullLiteral: true,
        EmbedsKeyInValue: false,
        ObjectStartMethod: "WriteStartObject",
        ObjectEndMethod: "WriteEndObject",
        ObjectStartNeedsCount: true,
        HasIndentedMaxDepth: false,
        KeyIsEncodedString: true,
        HasNamingPolicy: false,
        HasOptionsParam: false,
        FacadeTakesOptions: true
    );

    /// <summary>
    /// This format's anonymous-type pipeline inputs: its two configs, its two diagnostics, its emitter.
    /// </summary>
    private static readonly AnonPipelineConfig AnonPipe = new(
        Config,
        Attrs,
        AnonCfg,
        AnonRequiresCSharp12,
        AnonRequiresUnsafe,
        EmitMsgPackValue
    );

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Pipelines A–F: the shape is shared (GenPipeline, review C2); every literal below is this
        // format's own — its syntax transform, its format attribute, its two diagnostics.
        var usageDriven = GenPipeline.UsageDriven(context, Transform);
        var attrDriven = GenPipeline.AttributeDriven(context, Config, Attrs);
        var capAttrDriven = GenPipeline.CapabilityAttributeDriven(context, Config, Attrs);
        var shorthandAttr = GenPipeline.ShorthandAttributeDriven(context, Config, Attrs);
        var formatAttr = GenPipeline.FormatAttributeDriven(
            context,
            "PicoMsgPack.PicoMsgPackSerializableAttribute",
            Config,
            Attrs
        );
        var poly = GenPipeline.PolymorphicDriven(context, Config, Attrs);
        var asmName = GenPipeline.AssemblyName(context);

        // Pipeline-Anon: anonymous type serialization via interceptors
        GenPipeline.RegisterAnonOutput(context, AnonPipe, asmName);

        // Merge all pipelines into one output
        var all = GenPipeline.Merge(
            usageDriven,
            attrDriven,
            capAttrDriven,
            formatAttr,
            shorthandAttr,
            poly
        );
        // Assembly-scoped, exactly like JSON: a helper type is `internal`, and `internal` is
        // not invisible to a consumer the library grants InternalsVisibleTo — the two
        // assemblies would then declare the same helper name and the compiler would pick one
        // silently (CS0436).
        var caps = GenPipeline.CapabilityDriven(context);
        GenPipeline.RegisterAssemblyScopedTypesOutput(
            context,
            all,
            caps.Collect(),
            asmName,
            Config.FormatTag,
            GenerateAll
        );
    }

    static TypeInfo? Transform(GeneratorSyntaxContext ctx)
    {
        bool hasCtor = false;
        INamedTypeSymbol? namedType = null;
        if (
            ctx.SemanticModel.GetSymbolInfo(ctx.Node).Symbol is IMethodSymbol m
            && m.TypeArguments.Length == 1
        )
        {
            // ── Top-level List<T> (e.g. List<int>, List<SomeDto>) ──
            if (
                m.TypeArguments[0] is INamedTypeSymbol ntsList
                && PicoSerDe.Gen.GenInfrastructure.IsGenericList(ntsList)
            )
                return PicoSerDe.Gen.GenInfrastructure.TransformTopLevelList(
                    ntsList,
                    Config,
                    Attrs
                );

            if (m.TypeArguments[0] is not INamedTypeSymbol nt)
                return null;
            if (nt.IsAnonymousType)
                return null; // handled by anonDriven pipeline
            namedType = nt;
            // Ref struct: handle with includes, skip constructor detection
            if (namedType.IsRefLikeType)
            {
                return PicoSerDe.Gen.GenInfrastructure.TransformTypeSymbol(
                    namedType,
                    Config,
                    Attrs,
                    includeReadOnlyProperties: true,
                    includeFields: true
                );
            }
            // Record primary constructor auto-detection: asked of the ONE shared implementation
            // (GenInfrastructure.HasPrimaryConstructor) that the attribute pipeline asks too, so a
            // record can never be a record for a call site and a plain type for an attribute.
            if (PicoSerDe.Gen.GenInfrastructure.HasPrimaryConstructor(namedType))
                hasCtor = true;
            if (!hasCtor)
            {
                foreach (var ctor in namedType.Constructors)
                {
                    if (ctor.DeclaredAccessibility != Accessibility.Public)
                        continue;
                    if (AttributeLookup.Has(ctor, null, "MsgPackConstructorAttribute"))
                    {
                        hasCtor = true;
                        break;
                    }
                }
            }
        }

        var info = PicoSerDe.Gen.GenInfrastructure.TransformType(
            ctx,
            Config,
            Attrs,
            includeReadOnlyProperties: hasCtor
        );
        if (info is not { } ti)
            return info;

        if (hasCtor)
        {
            if (namedType is null)
                return ti;
            var ctorParams = PicoSerDe.Gen.GenInfrastructure.DetectConstructor(
                namedType,
                Config.FormatTag,
                "MsgPackConstructorAttribute"
            );
            if (ctorParams is { } cp)
                ti = ti with { CtorParams = cp };
            return ti;
        }

        // Check for [MsgPackExtensionTag] on properties and override type kind
        if (
            namedType is null
            || ctx.SemanticModel.GetSymbolInfo(ctx.Node).Symbol is not IMethodSymbol method
            || method.TypeArguments.Length != 1
            || method.TypeArguments[0] is not INamedTypeSymbol
        )
            return ti;

        var props = ti.Properties;
        var builder = ImmutableArray.CreateBuilder<PropertyInfo>();
        bool changed = false;
        foreach (var p in props)
        {
            var member = namedType.GetMembers(p.Name).FirstOrDefault();
            if (member is IPropertySymbol ps)
            {
                var extTag = GetMsgPackExtensionTag(ps);
                if (extTag.HasValue)
                {
                    builder.Add(p with { TypeKind = "extension", ExtensionTag = extTag });
                    changed = true;
                    continue;
                }
            }
            builder.Add(p);
        }
        return changed ? ti with { Properties = builder.ToImmutable() } : ti;
    }

    // ── Attribute helpers ──

    // MessagePack passes a null namespace throughout: its attributes have never been checked for a
    // declaring namespace (the other four formats require their own), and this refactor does not get
    // to change which attributes the format honours. null is the "no filter" argument, not an
    // oversight -- do not fill it in without a behaviour change to argue for.
    static bool HasMsgPackIgnore(IPropertySymbol p) =>
        AttributeLookup.Has(p, null, "MsgPackIgnoreAttribute");

    static string? GetMsgPackConverter(IPropertySymbol p) =>
        AttributeLookup.GetTypeName(p, null, "MsgPackConverterAttribute", Arity.AtLeastOne);

    static byte? GetMsgPackExtensionTag(IPropertySymbol p) =>
        AttributeLookup.GetValue<byte>(p, null, "MsgPackExtensionTagAttribute", Arity.One);

    static int? GetMsgPackKey(IPropertySymbol p) =>
        AttributeLookup.GetValue<int>(p, null, "MsgPackKeyAttribute", Arity.One);

    // ── Source generation ──

    static void GenerateAll(
        SourceProductionContext spc,
        ImmutableArray<TypeInfo> types,
        Dictionary<string, TypeCapability> capabilityUnion
    )
    {
        // Collect nested Dictionary types for inner helper generation
        var nestedDictTypes = new Dictionary<string, PropertyInfo>();
        var validTypes = types
            .Where(t =>
                !string.IsNullOrEmpty(t.FullyQualifiedName) && !string.IsNullOrEmpty(t.Name)
            )
            .ToArray();
        foreach (var t in validTypes)
            PicoSerDe.Gen.GenInfrastructure.CollectNestedDictTypes(t, nestedDictTypes);

        // Collect nested object types (from DTO properties + top-level array/list elements)
        var nestedTypes = new Dictionary<string, ImmutableArray<PropertyInfo>>();
        foreach (var t in validTypes)
            PicoSerDe.Gen.GenInfrastructure.CollectNestedTypes(t, nestedTypes);
        foreach (var t in types)
        {
            if (
                t.ArrayElementKind is "object"
                && !string.IsNullOrEmpty(t.ArrayElementName)
                && !t.ArrayElementNestedProps.IsDefaultOrEmpty
            )
            {
                // Raw FQN keeps this key identical to CollectNestedTypes' so a
                // type used both as a DTO property and as a top-level array
                // element shares one helper.
                var elemFqn = t.ArrayElementName!;
                if (!nestedTypes.ContainsKey(elemFqn))
                    nestedTypes[elemFqn] = t.ArrayElementNestedProps;
            }
        }

        // Recursive references: seed the cycle targets' helpers from their real
        // (merged) property sets, and surface per-format skips as PICOSERDE003.
        PicoSerDe.Gen.GenInfrastructure.SeedRecursiveTargets(validTypes, nestedTypes);
        PicoSerDe.Gen.GenInfrastructure.ReportSkippedRecursiveMembers(
            spc,
            validTypes,
            Config.FormatTag
        );
        // PICOSERDE004: surface extraction-time drops (see the JSON generator note).
        PicoSerDe.Gen.GenInfrastructure.ReportUnsupportedMembers(spc, validTypes, Config.FormatTag);
        // PICOSERDE001: a member whose type is unresolvable for this format is
        // recorded during extraction (it cannot be reported there — a transform must
        // stay pure), so the drop becomes visible here, once per member (D-6).
        PicoSerDe.Gen.GenInfrastructure.ReportCollectedDiagnostics(
            spc,
            PicoSerDe.Gen.GenInfrastructure.CollectUnsupportedTypeMemberDiagnostics(
                validTypes,
                Config.FormatTag
            )
        );

        var hintNames = new HashSet<string>();

        // Does any file this callback emits call the assembly-wide TimeSpan span-read helper? A LOCAL,
        // not a field: a generator instance is reused across compilations (and VBCSCompiler compiles
        // projects in parallel), so carried state would leak "needed" into the next run.
        var timeSpanHelperUsed = false;
        foreach (var kv in nestedDictTypes)
        {
            var fullName = kv.Key;
            var dictProp = kv.Value;
            var cleanName = fullName.Replace("global::", "");
            var sn = PicoSerDe.Gen.GenInfrastructure.UniqueName(cleanName);
            var hintName = $"{sn}_MsgPackDictInner.g.cs";
            if (hintNames.Add(hintName))
            {
                var dictInnerCode = GenDictInner(cleanName, sn, dictProp);
                timeSpanHelperUsed |= dictInnerCode.Contains(
                    ScalarReadEmit.TimeSpanHelperCall,
                    StringComparison.Ordinal
                );
                spc.AddSource(
                    hintName,
                    SourceText.From(
                        PicoSerDe.Gen.SourceCompaction.Compact(ScopeTimeSpanHelper(dictInnerCode)),
                        Encoding.UTF8
                    )
                );
            }
        }

        // Generate inner helpers for nested object types
        foreach (var kv in nestedTypes)
        {
            var fullName = kv.Key;
            var props = kv.Value;
            var sn = PicoSerDe.Gen.GenInfrastructure.UniqueName(fullName);
            var hintName = $"{sn}_MsgPackInner.g.cs";
            if (!hintNames.Add(hintName))
                continue;
            // validTypes, not the raw merged array: the same question the JSON generator asks of the
            // same list. (Measured: asking `types` here answers the same for every shape in the tree,
            // because the predicate itself already requires DerivedTypes - this line is CONSISTENCY,
            // not the fix. The fix for this shape was elsewhere: the member arms below now route a
            // polymorphic base through this helper instead of inlining the base's own members.)
            var polyTarget = validTypes.FirstOrDefault(t =>
                t.FullyQualifiedName == fullName && !t.DerivedTypes.IsDefaultOrEmpty
            );
            var innerCode = polyTarget.FullyQualifiedName is not null
                ? GenPolyInner(fullName, sn, polyTarget)
                : GenInner(fullName, sn, props);
            timeSpanHelperUsed |= innerCode.Contains(
                ScalarReadEmit.TimeSpanHelperCall,
                StringComparison.Ordinal
            );
            spc.AddSource(
                hintName,
                SourceText.From(
                    PicoSerDe.Gen.SourceCompaction.Compact(ScopeTimeSpanHelper(innerCode)),
                    Encoding.UTF8
                )
            );
        }

        var typeMap = new Dictionary<string, TypeInfo>();
        foreach (var t in types)
        {
            if (string.IsNullOrEmpty(t.FullyQualifiedName))
                continue;
            if (typeMap.TryGetValue(t.FullyQualifiedName, out var existing))
            {
                if (!t.DerivedTypes.IsDefaultOrEmpty && existing.DerivedTypes.IsDefaultOrEmpty)
                    typeMap[t.FullyQualifiedName] = t;
            }
            else
                typeMap[t.FullyQualifiedName] = t;
        }

        foreach (var kv in typeMap)
        {
            var t = kv.Value;
            if (string.IsNullOrEmpty(t.Name))
                continue;
            var safeFq = PicoSerDe.Gen.GenInfrastructure.UniqueName(t.FullyQualifiedName ?? "");
            var hintName = $"{safeFq}_MsgPackSerializer.g.cs";
            string code;
            if (t.IsRefLikeType)
                code = GenRefStruct(t);
            else if (t.IsTopLevelList || t.ArrayElementKind is not null)
                code = GenList(t);
            else if (!t.DerivedTypes.IsDefaultOrEmpty)
                code = GenPoly(t, typeMap);
            else
                code = Gen(t, capabilityUnion);
            if (!hintNames.Add(hintName))
            {
                PicoSerDe.Gen.GenInfrastructure.ReportHintNameCollision(
                    spc,
                    hintName,
                    t.FullyQualifiedName
                );
                continue;
            }
            timeSpanHelperUsed |= code.Contains(
                ScalarReadEmit.TimeSpanHelperCall,
                StringComparison.Ordinal
            );
            spc.AddSource(
                hintName,
                SourceText.From(
                    PicoSerDe.Gen.SourceCompaction.Compact(ScopeTimeSpanHelper(code)),
                    Encoding.UTF8
                )
            );
        }

        // ── the TimeSpan span-read helper: one file per assembly, and only when it is called ──
        //
        // LAST, so `timeSpanHelperUsed` has seen every AddSource above. `internal` makes the class
        // shareable across this assembly's generated files, which is why it may be declared only once
        // (CS0101 otherwise) - and NoInlining is what keeps the stackalloc's frame out of the reader
        // that calls it (ScalarReadEmit.TimeSpanHelperSource).
        if (timeSpanHelperUsed && hintNames.Add(TimeSpanHelperHintName))
            spc.AddSource(
                TimeSpanHelperHintName,
                SourceText.From(
                    PicoSerDe.Gen.SourceCompaction.Compact(
                        ScalarReadEmit.TimeSpanHelperSource(TimeSpanHelperScopedClass)
                    ),
                    Encoding.UTF8
                )
            );
    }

    /// <summary>
    /// This format's own name for the emitted TimeSpan span-read helper
    /// (<see cref="ScalarReadEmit.TimeSpanHelperSource"/>). Derived, not spelled, because BOTH
    /// scoping suffixes belong in it and both are real collisions: the format tag stops CS0101 when
    /// one consumer assembly references two formats' analyzers, and the assembly scope stops CS0436
    /// when a library granting <c>InternalsVisibleTo</c> and its consumer each generate a helper.
    /// </summary>
    static string TimeSpanHelperScopedClass => ScalarReadEmit.TimeSpanHelperClassFor("MsgPack");

    /// <summary>The hintName of the one file that declares the helper for the whole assembly.</summary>
    static string TimeSpanHelperHintName => ScalarReadEmit.TimeSpanHelperHintNameFor("MsgPack");

    /// <summary>
    /// Points this file's TimeSpan call sites at this format's helper: the emitters write one plain
    /// spelling, and the rename happens on the text about to be handed to <c>AddSource</c>.
    /// </summary>
    static string ScopeTimeSpanHelper(string text) =>
        ScalarReadEmit.ScopeTimeSpanCalls(text, TimeSpanHelperScopedClass);

    static string Gen(
        TypeInfo type,
        Dictionary<string, TypeCapability> capabilityUnion
    )
    {
        int c = 0;
        var s = new StringBuilder();
        s.AppendLine("// <auto-generated/>");
        s.AppendLine("#nullable enable");
        s.AppendLine(
            "using System; using System.Buffers; using System.Text; using System.Runtime.CompilerServices;"
        );
        s.AppendLine("using System.Collections.Generic; using PicoSerDe.Core; using PicoMsgPack;");
        if (!string.IsNullOrEmpty(type.Namespace))
        {
            s.Append("using ");
            s.Append(type.Namespace);
            s.AppendLine(";");
        }
        s.AppendLine();

        var sorted = type.Properties.OrderBy(p => p.IntKey ?? 0).ToImmutableArray();

        s.Append("file static class ");
        s.Append(type.Name);
        s.AppendLine("MsgPackSerializer {");
        s.Append("    public static void Serialize(IBufferWriter<byte> writer, ");
        s.Append(type.Name);
        s.AppendLine(" value, global::PicoSerDe.Core.SerOptions? options) {");
        s.AppendLine(
            "        var mw = new MsgPackWriter(writer, options: ((global::PicoMsgPack.MsgPackOptions?)options));"
        );
        var topSkips = EmitObjectHeaderWithSkips(
            s,
            sorted,
            p => $"value.{p.Name}",
            "        ",
            ref c
        );
        foreach (var p in sorted)
        {
            var bodyInd = EmitSkipGuardOpen(s, topSkips, p, "        ", out var sv);
            s.Append(bodyInd);
            s.Append("mw.WriteInt32(");
            s.Append(p.IntKey ?? 0);
            s.AppendLine(");");
            WriteSer(s, p, $"value.{p.Name}", bodyInd, ref c);
            EmitSkipGuardClose(s, sv, "        ");
        }
        s.AppendLine("        mw.WriteEndObject(); _ = mw.Buffer; } }");
        s.AppendLine();

        s.Append("file static class ");
        s.Append(type.Name);
        s.AppendLine("MsgPackDeserializer {");
        s.Append("    public static ");
        s.Append(type.Name);
        s.AppendLine(
            " Deserialize(ReadOnlySpan<byte> data, global::PicoSerDe.Core.SerOptions? options) {"
        );
        var hasCtor = !type.CtorParams.IsDefaultOrEmpty && type.CtorParams.Length > 0;
        Dictionary<string, int>? ctorMap = null;
        if (hasCtor)
        {
            ctorMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int ci = 0; ci < type.CtorParams.Length; ci++)
                ctorMap[type.CtorParams[ci].Name] = ci;
        }
        if (!hasCtor)
        {
            s.AppendLine("        var reader = new MsgPackReader(data);");
            var mpReq = type.Properties.Where(p => p.IsRequired).ToArray();
            if (mpReq.Length > 0)
            {
                s.Append("        var obj = new ");
                s.Append(type.Name);
                s.AppendLine(" {");
                foreach (var rp in mpReq)
                {
                    DefaultLiterals.EmitRequiredMemberLine(s, rp, "            ");
                }
                s.Append("        };");
            }
            else
            {
                s.Append("        var obj = new ");
                s.Append(type.Name);
                s.AppendLine("();");
            }
        }
        else
        {
            s.AppendLine("        var reader = new MsgPackReader(data);");
            for (int ci = 0; ci < type.CtorParams.Length; ci++)
            {
                var cp = type.CtorParams[ci];
                var tn = cp.TypeFullName;
                s.Append("        ");
                s.Append(tn);
                s.Append(" __cp_");
                s.Append(ci);
                s.Append(" = ");
                s.Append(DefaultLiterals.For(cp.TypeKind, DefaultLiteralRow.CtorTempNull));
                s.AppendLine(";");
            }
        }
        s.AppendLine(
            "        reader.Read(); bool __isMap = reader.TokenType == TokenType.ObjectStart; int __pos = 0;"
        );
        s.AppendLine("        while (reader.Read()) {");
        s.AppendLine(
            "            if (reader.TokenType == TokenType.ObjectEnd || reader.TokenType == TokenType.ArrayEnd) break;"
        );
        s.AppendLine("            int __k;");
        s.AppendLine("            if (__isMap) {");
        s.AppendLine(
            "                if (reader.TokenType != TokenType.Int32 && reader.TokenType != TokenType.Int64 && reader.TokenType != TokenType.UInt8 && reader.TokenType != TokenType.UInt16 && reader.TokenType != TokenType.UInt32 && reader.TokenType != TokenType.UInt64)"
        );
        s.AppendLine(
            "                    throw new System.FormatException($\"Map keys must be integers at offset {reader.BytesConsumed}\");"
        );
        s.AppendLine(
            "                if (!reader.TryGetInt32(out __k)) throw new System.FormatException($\"Map key out of range at offset {reader.BytesConsumed}\");"
        );
        s.AppendLine("                reader.Read();");
        s.AppendLine("            } else {");
        s.AppendLine("                __k = __pos;");
        s.AppendLine("            }");
        s.AppendLine("            switch (__k) {");
        foreach (var p in sorted)
        {
            s.Append("                case ");
            s.Append(p.IntKey ?? 0);
            s.AppendLine(":");
            WriteDeser(s, p, "obj", "                ", ref c, ctorMap: ctorMap);
            s.AppendLine("                    break;");
        }
        s.AppendLine("                default: if (__isMap) reader.TrySkip(); break; }");
        s.AppendLine("            __pos++;");
        s.AppendLine("        }");
        s.AppendLine(
            "        if (reader.Depth != 0) throw new System.FormatException(\"Truncated container: unexpected end of input\");"
        );
        if (hasCtor)
        {
            s.Append("        return new ");
            s.Append(type.Name);
            s.Append("(");
            for (int ci = 0; ci < type.CtorParams.Length; ci++)
            {
                if (ci > 0)
                    s.Append(", ");
                s.Append("__cp_");
                s.Append(ci);
            }
            s.AppendLine(");");
        }
        else
            s.AppendLine("        return obj;");
        s.AppendLine("    } }");
        s.AppendLine();

        // Streaming deserializer. A USAGE as well as a shape - see TomlSerializerGenerator.
        var mpStreaming =
            !hasCtor
            && PicoSerDe.Gen.GenInfrastructure.HasStreamingReader(type, capabilityUnion);
        if (!mpStreaming)
        { /* skip */
        }
        else
        {
            s.Append("file static class ");
            s.Append(type.Name);
            s.AppendLine("MsgPackStreaming {");
            s.AppendLine(
                "    internal static ReadStatus DeserializeStreaming(ref MsgPackReader reader, out "
                    + type.Name
                    + "? result) {"
            );
            s.AppendLine("        result = default;");
            var mpSrcReq = type.Properties.Where(p => p.IsRequired).ToArray();
            if (mpSrcReq.Length > 0)
            {
                s.Append("        var obj = new ");
                s.Append(type.Name);
                s.AppendLine(" {");
                foreach (var rp in mpSrcReq)
                {
                    DefaultLiterals.EmitRequiredMemberLine(s, rp, "            ");
                }
                s.Append("        };");
            }
            else
            {
                s.Append("        var obj = new ");
                s.Append(type.Name);
                s.AppendLine("();");
            }
            s.AppendLine(
                "        if (!reader.Read()) return reader.NeedsMoreData ? ReadStatus.NeedMoreData : ReadStatus.EndOfInput;"
            );
            s.AppendLine(
                "        bool __isMap = reader.TokenType == TokenType.ObjectStart; int __pos = 0;"
            );
            s.AppendLine("        while (true) {");
            s.AppendLine(
                "            if (!reader.Read()) return reader.NeedsMoreData ? ReadStatus.NeedMoreData : ReadStatus.EndOfInput;"
            );
            s.AppendLine(
                "            if (reader.TokenType == TokenType.ObjectEnd || reader.TokenType == TokenType.ArrayEnd) break;"
            );
            s.AppendLine("            int __k;");
            s.AppendLine("            if (__isMap) {");
            s.AppendLine(
                "                if (reader.TokenType != TokenType.Int32 && reader.TokenType != TokenType.Int64 && reader.TokenType != TokenType.UInt8 && reader.TokenType != TokenType.UInt16 && reader.TokenType != TokenType.UInt32 && reader.TokenType != TokenType.UInt64)"
            );
            s.AppendLine(
                "                    throw new System.FormatException($\"Map keys must be integers at offset {reader.BytesConsumed}\");"
            );
            s.AppendLine(
                "                if (!reader.TryGetInt32(out __k)) throw new System.FormatException($\"Map key out of range at offset {reader.BytesConsumed}\");"
            );
            s.AppendLine(
                "                if (!reader.Read()) return reader.NeedsMoreData ? ReadStatus.NeedMoreData : ReadStatus.EndOfInput;"
            );
            s.AppendLine("            } else {");
            s.AppendLine("                __k = __pos;");
            s.AppendLine("            }");
            s.AppendLine("            switch (__k) {");
            foreach (var p in sorted)
            {
                s.Append("                case ");
                s.Append(p.IntKey ?? 0);
                s.AppendLine(":");
                WriteDeser(s, p, "obj", "                ", ref c);
                s.AppendLine("                    break;");
            }
            s.AppendLine("                default: if (__isMap) reader.TrySkip(); break; }");
            s.AppendLine("            __pos++;");
            s.AppendLine("        }");
            // A chunk boundary is not truncation: only a complete-but-unclosed
            // document is. Checking NeedsMoreData first keeps legal chunks readable.
            s.AppendLine("        if (reader.NeedsMoreData) return ReadStatus.NeedMoreData;");
            s.AppendLine(
                "        if (reader.Depth != 0) throw new System.FormatException(\"Truncated container: unexpected end of input\");"
            );
            s.AppendLine("        result = obj;");
            s.AppendLine("        return ReadStatus.Success;");
            s.AppendLine("    }");
            s.AppendLine("}");
        } // end skip-streaming else
        s.AppendLine();

        s.Append("file static class ");
        s.Append(type.Name);
        s.AppendLine("__Reg {");
        s.AppendLine("    [ModuleInitializer] internal static void Register() {");
        s.Append("        MsgPackSerializer.Register<");
        s.Append(type.Name);
        s.Append(">(");
        s.Append(type.Name);
        s.Append("MsgPackSerializer.Serialize, ");
        s.Append(type.Name);
        s.AppendLine("MsgPackDeserializer.Deserialize);");
        if (!mpStreaming)
            s.AppendLine("        // Streaming skipped for constructor type");
        else
        {
            s.Append("        MsgPackSerializer.RegisterStreaming<");
            s.Append(type.Name);
            s.Append(">(");
            s.Append(type.Name);
            s.AppendLine("MsgPackStreaming.DeserializeStreaming);");
        }
        s.AppendLine("    } }");

        // The bulk int32 list reader is emitted only into the files that use it (a `file static`
        // class is scoped to its own file, so each generated file that needs one gets its own).
        var code = s.ToString();
        if (code.Contains("__PicoMsgPackBulk.", StringComparison.Ordinal))
            code += BulkIntListHelper;
        return code;
    }

    /// <summary>
    /// The generated helper behind the counted int32 list loop: read the whole array into the
    /// list's own storage with one <c>TryReadInt32Array</c> call.
    /// <para>
    /// <b>Why the reader's contract makes this exactly equivalent.</b> The array's header has
    /// already been consumed as a token by <c>Read()</c> and <c>TryGetCollectionCount</c> has
    /// already reported how many elements are owed, so the bulk call is standing where the
    /// per-element loop's first iteration stands. <c>TryReadInt32Array</c> spends the counted
    /// scope element by element — the state <c>n</c> × <c>Read()</c> would leave — which is why
    /// the trailing <c>Read()</c> that closes the collection still produces the end token. A
    /// sequence-mode reader, a truncated array, a non-int32 encoding or an empty array makes it
    /// return false <i>without consuming a byte</i> and without touching the list, and the
    /// caller's per-element loop then runs verbatim, exceptions included.
    /// </para>
    /// <para>
    /// <b>No storage is pre-allocated from an unvalidated header.</b> An int32 element occupies
    /// at least one byte, so a count larger than what the payload has left cannot describe a
    /// readable array: that case declines instead of reserving `count * 4` bytes.
    /// </para>
    /// </summary>
    const string BulkIntListHelper = """
file static class __PicoMsgPackBulk {
    internal static bool TryReadInt32List(ref MsgPackReader reader, List<int> list, int count) {
        if (count <= 0) return false;
        if (count > reader.RawBuffer.Length - reader.RawPos) return false;
        int __old = list.Count;
        list.EnsureCapacity(__old + count);
        global::System.Runtime.InteropServices.CollectionsMarshal.SetCount(list, __old + count);
        int __n = reader.TryReadInt32Array(global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list).Slice(__old));
        if (__n == count) return true;
        global::System.Runtime.InteropServices.CollectionsMarshal.SetCount(list, __old);
        return false;
    } }

""";

    /// <summary>
    /// True when the counted element loop may be replaced by the bulk int32 read: the element is a
    /// non-nullable <c>int</c> and the <b>target expression's declared type</b> is a
    /// <c>List<int></c>.
    /// <para>
    /// <b>The declared type is a parameter, not a guess.</b> The bulk read writes into the
    /// destination list's own backing array, so the destination must be a <c>List<int></c> at
    /// compile time. Every caller of <see cref="EmitCollectionElements"/> passes
    /// <c>targetIsList: true</c> only where the target is a <c>List&lt;int&gt;</c> by construction
    /// (a fresh <c>var __l = new List&lt;T&gt;(16)</c> local) or by declaration
    /// (<see cref="IsDeclaredList"/> on the member) - never as an assumption about the object the
    /// target happens to hold. There is deliberately no default: a new call site has to say which
    /// of the two it is.
    /// </para>
    /// </summary>
    static bool BulkIntListApplies(PropertyInfo element, string op, bool targetIsList) =>
        targetIsList
        && op == ".Add"
        && element.ElementTypeKind == "int32"
        && !element.ElementIsNullableValue
        && !element.ElementIsNullableReference;

    /// <summary>
    /// True when the declared collection type is a <c>List&lt;T&gt;</c>.
    /// <para>
    /// <b>Why both bulk paths need this.</b> Each one touches the list's own storage - the reader
    /// through <c>CollectionsMarshal.SetCount</c>, the writer through
    /// <c>CollectionsMarshal.AsSpan</c> - so the destination has to be a <c>List&lt;int&gt;</c> at
    /// compile time. A member declared as <c>IList&lt;int&gt;</c> / <c>ICollection&lt;int&gt;</c> /
    /// <c>IEnumerable&lt;int&gt;</c> resolves to the same "list" kind but binds to the interface: the
    /// read would not compile, and the write would have to probe the object's runtime type - which
    /// is exactly what a <c>TryGetInt32Span</c> helper did: one useless call and one dead fallback
    /// arm in every generated file, with the path taken depending on the object instead of on the
    /// code. Those members keep the per-element loop on both sides, which is what they had before
    /// the bulk paths existed.
    /// </para>
    /// </summary>
    static bool IsDeclaredList(PropertyInfo p) => IsDeclaredListName(p.TypeFullName);

    /// <summary>True when <paramref name="typeFullName"/> names <c>List&lt;T&gt;</c> itself.</summary>
    static bool IsDeclaredListName(string? typeFullName)
    {
        // A pattern, not `string.IsNullOrEmpty`, so the compiler narrows `tn` on netstandard2.0 -
        // where that helper carries no [NotNullWhen(false)].
        if (typeFullName is not { Length: > 0 } tn)
            return false;
        if (tn.EndsWith("?", StringComparison.Ordinal))
            tn = tn.Substring(0, tn.Length - 1);
        if (tn.StartsWith("global::", StringComparison.Ordinal))
            tn = tn.Substring("global::".Length);
        return tn.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal);
    }

    /// <summary>
    /// The argument a bulk int32 write can take for the declared target <paramref name="a"/>, or
    /// <c>null</c> when the target's <b>declared</b> type cannot be shown to have a span.
    /// <para>
    /// Two shapes qualify, and both are decided from the declaration alone: <c>int[]</c> converts
    /// to <c>ReadOnlySpan&lt;int&gt;</c> implicitly, and <c>List&lt;int&gt;</c> hands over its
    /// backing array through <c>CollectionsMarshal.AsSpan</c>. Nothing else does:
    /// <c>IList&lt;int&gt;</c>, <c>ICollection&lt;int&gt;</c>, <c>IReadOnlyList&lt;int&gt;</c> and
    /// every extended collection kind (HashSet/Queue/Stack/LinkedList/ImmutableArray/Memory) keep
    /// the per-element loop, as do a nullable element (<c>List&lt;int?&gt;</c>), a nested sequence
    /// (<c>List&lt;List&lt;int&gt;&gt;</c>) and any other element type.
    /// </para>
    /// </summary>
    static string? Int32RunArgument(PropertyInfo p, string a)
    {
        if (
            p.ElementTypeKind != "int32"
            || p.ElementIsNullableValue
            || p.ElementIsNullableReference
        )
            return null;
        if (p.TypeKind == "array")
            return a;
        if (IsDeclaredList(p))
            return "global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan(" + a + ")";
        return null;
    }

    /// <summary>
    /// Emits the element loop of a sequence member: the bulk int32 run <b>when the declared
    /// container has a span to hand over</b>, otherwise the per-element loop. No other container
    /// gets a bulk arm, so the generated code carries no runtime type probe and no fallback branch
    /// that cannot be taken: the emitted shape follows the declared type, which is the same thing
    /// the compiler binds.
    /// </summary>
    static void EmitSequenceBody(
        StringBuilder s,
        PropertyInfo sequence,
        PropertyInfo element,
        string a,
        string ind,
        ref int c
    )
    {
        if (Int32RunArgument(sequence, a) is { } run)
        {
            s.Append(ind);
            s.Append("mw.WriteInt32Array(");
            s.Append(run);
            s.AppendLine(");");
            return;
        }
        s.Append(ind);
        s.Append("foreach (var __i in ");
        s.Append(PicoSerDe.Gen.CollectionKinds.SequenceItemsExpression(sequence.TypeKind, a));
        s.AppendLine(") {");
        WriteSerElem(s, element, "__i", ind + "    ", ref c);
        s.Append(ind);
        s.AppendLine("}");
    }

    /// <summary>Inner helper for nested Dictionary types.</summary>
    static string GenDictInner(string cleanName, string shortName, PropertyInfo dp)
    {
        var s = new StringBuilder();
        s.AppendLine("// <auto-generated/>");
        s.AppendLine("#nullable enable");
        s.AppendLine("using System; using System.Buffers; using System.Text;");
        s.AppendLine("using PicoSerDe.Core; using PicoMsgPack;");
        if (PicoSerDe.Gen.GenInfrastructure.HelperNamespace(cleanName) is { } __ns)
        {
            s.Append("namespace ");
            s.Append(__ns);
            s.AppendLine(";");
        }
        s.AppendLine();
        s.Append("internal static class ");
        s.Append(shortName);
        s.AppendLine("MsgPackDictInner {");

        // Serialize
        s.Append("    internal static void Serialize(ref MsgPackWriter mw, ");
        s.Append(cleanName);
        s.AppendLine(" value) {");
        s.AppendLine("        mw.WriteStartObject(value.Count);");
        s.AppendLine("        foreach (var __dikvp in value) {");
        s.AppendLine("            mw.WriteString(__dikvp.Key);");
        switch (dp.ElementTypeKind)
        {
            case "string":
                s.AppendLine("            mw.WriteString(__dikvp.Value);");
                break;
            case "int32":
                s.AppendLine("            mw.WriteInt32(__dikvp.Value);");
                break;
            case "int64":
                s.AppendLine("            mw.WriteInt64(__dikvp.Value);");
                break;
            case "int16":
            case "uint16":
            case "sbyte":
            case "byte":
                s.AppendLine("            mw.WriteInt32(__dikvp.Value);");
                break;
            case "uint32":
                s.AppendLine("            mw.WriteInt64(__dikvp.Value);");
                break;
            case "uint64":
                s.AppendLine("            mw.WriteUInt64(__dikvp.Value);");
                break;
            case "float32":
                s.AppendLine("            mw.WriteFloat64((double)__dikvp.Value);");
                break;
            case "float64":
                s.AppendLine("            mw.WriteFloat64(__dikvp.Value);");
                break;
            case "boolean":
                s.AppendLine("            mw.WriteBoolean(__dikvp.Value);");
                break;
            case "object":
                // MsgPack uses inline serialization for objects, not inner helpers.
                // Fallback: skip complex object values in nested dict serialization.
                s.AppendLine("            // object values not supported in MsgPack dict nesting");
                break;
            case "any":
                EmitMsgPackAnySerialize(s, "__dikvp.Value", "            ");
                break;
            case "dict":
            {
                var sn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                    "MsgPackDictInner",
                    dp.ElementTypeName!
                );
                s.Append("            ");
                s.Append(sn);
                s.AppendLine(".Serialize(ref mw, __dikvp.Value);");
                break;
            }
            default:
                s.AppendLine("            mw.WriteString(__dikvp.Value.ToString());");
                break;
        }
        s.AppendLine("        }");
        s.AppendLine("        mw.WriteEndObject();");
        s.AppendLine("    }");

        // Deserialize
        s.Append("    internal static ");
        s.Append(cleanName);
        s.AppendLine(" Deserialize(ref MsgPackReader reader) {");
        s.Append("        var obj = new ");
        s.Append(cleanName);
        s.AppendLine("();");
        s.AppendLine("        if (reader.TokenType == TokenType.ObjectStart) {");
        s.AppendLine(
            "            while (reader.Read() && reader.TokenType == TokenType.PropertyName) {"
        );
        s.AppendLine(
            "                var __dk = Encoding.UTF8.GetString(reader.GetStringRaw()); reader.Read();"
        );
        switch (dp.ElementTypeKind)
        {
            case "string":
                s.AppendLine(
                    "                obj[__dk] = Encoding.UTF8.GetString(reader.GetStringRaw());"
                );
                break;
            case "int32":
                s.AppendLine(
                    "                if (!reader.TryGetInt32(out var __dv)) throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\"); obj[__dk] = __dv;"
                );
                break;
            case "int64":
                s.AppendLine(
                    "                if (!reader.TryGetInt64(out var __dv)) throw new System.FormatException($\"Expected a 64-bit integer at offset {reader.BytesConsumed}\"); obj[__dk] = __dv;"
                );
                break;
            case "int16":
                s.AppendLine(
                    "                if (!reader.TryGetInt32(out var __dv)) throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\"); obj[__dk] = checked((short)__dv);"
                );
                break;
            case "uint16":
                s.AppendLine(
                    "                if (!reader.TryGetInt32(out var __dv)) throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\"); obj[__dk] = checked((ushort)__dv);"
                );
                break;
            case "sbyte":
                s.AppendLine(
                    "                if (!reader.TryGetInt32(out var __dv)) throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\"); obj[__dk] = checked((sbyte)__dv);"
                );
                break;
            case "byte":
                s.AppendLine(
                    "                if (!reader.TryGetInt32(out var __dv)) throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\"); obj[__dk] = checked((byte)__dv);"
                );
                break;
            case "uint32":
                s.AppendLine(
                    "                if (!reader.TryGetInt64(out var __dv)) throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\"); obj[__dk] = checked((uint)__dv);"
                );
                break;
            case "uint64":
                s.AppendLine(
                    "                if (!reader.TryGetUInt64(out var __dv)) throw new System.FormatException($\"Expected a 64-bit unsigned integer at offset {reader.BytesConsumed}\"); obj[__dk] = __dv;"
                );
                break;
            case "float32":
                s.AppendLine(
                    "                if (!reader.TryGetFloat64(out var __dv)) throw new System.FormatException($\"Expected a floating-point number at offset {reader.BytesConsumed}\"); obj[__dk] = (float)__dv;"
                );
                break;
            case "float64":
                s.AppendLine(
                    "                if (!reader.TryGetFloat64(out var __dv)) throw new System.FormatException($\"Expected a floating-point number at offset {reader.BytesConsumed}\"); obj[__dk] = __dv;"
                );
                break;
            case "boolean":
                s.AppendLine(
                    "                if (!reader.TryGetBool(out var __dv)) throw new System.FormatException($\"Expected a boolean at offset {reader.BytesConsumed}\"); obj[__dk] = __dv;"
                );
                break;
            case "any":
                EmitMsgPackAnyDeserialize(s, "obj[__dk]", "                ");
                break;
            case "dict":
            {
                var sn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                    "MsgPackDictInner",
                    dp.ElementTypeName!
                );
                s.Append("                obj[__dk] = ");
                s.Append(sn);
                s.AppendLine(".Deserialize(ref reader);");
                break;
            }
            default:
                s.AppendLine(
                    "                obj[__dk] = Encoding.UTF8.GetString(reader.GetStringRaw());"
                );
                break;
        }
        s.AppendLine("            }");
        s.AppendLine("        }");
        s.AppendLine("        return obj;");
        s.AppendLine("    }");
        s.AppendLine("}");
        return s.ToString();
    }

    /// <summary>Generates inner helper for nested object types (used by top-level List&lt;SomeDto&gt;).</summary>
    /// <summary>
    /// Inner helper for a recursive reference whose target is polymorphic: the
    /// nested value goes through the discriminator-aware serializer and
    /// deserializer instead of an empty base instance.
    /// </summary>
    static string GenPolyInner(string fqn, string shortName, TypeInfo polyType)
    {
        var clean = fqn.Replace("global::", "");
        var s = new StringBuilder();
        s.AppendLine("// <auto-generated/>");
        s.AppendLine("#nullable enable");
        s.AppendLine(
            "using System; using System.Buffers; using System.Text; using System.Runtime.CompilerServices;"
        );
        s.AppendLine("using System.Collections.Generic; using PicoSerDe.Core; using PicoMsgPack;");
        if (PicoSerDe.Gen.GenInfrastructure.HelperNamespace(clean) is { } __ns)
        {
            s.Append("namespace ");
            s.Append(__ns);
            s.AppendLine(";");
            s.AppendLine();
        }
        var poly = MsgPackPolyPrefix(polyType);
        s.Append("internal static class ");
        s.Append(shortName);
        s.AppendLine("MsgPackInner");
        s.AppendLine("{");
        s.Append("    internal static void Serialize(ref MsgPackWriter mw, ");
        s.Append(clean);
        s.AppendLine(" v)");
        s.Append("        => ");
        s.Append(poly);
        s.AppendLine("MsgPackPolySer.Serialize(mw.Buffer, v, mw.Options);");
        s.AppendLine();
        s.Append("    internal static ");
        s.Append(clean);
        s.AppendLine(" Deserialize(ref MsgPackReader reader)");
        s.Append("        => ");
        s.Append(poly);
        s.AppendLine("MsgPackPolyDes.DeserializeCore(ref reader, null);");
        s.AppendLine("}");
        return s.ToString();
    }

    static string GenInner(string fqn, string shortName, ImmutableArray<PropertyInfo> props)
    {
        int c = 0;
        var clean = fqn.Replace("global::", "");
        var s = new StringBuilder();
        s.AppendLine("// <auto-generated/>");
        s.AppendLine("#nullable enable");
        s.AppendLine(
            "using System; using System.Buffers; using System.Text; using System.Runtime.CompilerServices;"
        );
        s.AppendLine("using System.Collections.Generic; using PicoSerDe.Core; using PicoMsgPack;");
        if (PicoSerDe.Gen.GenInfrastructure.HelperNamespace(clean) is { } __ns)
        {
            s.Append("namespace ");
            s.Append(__ns);
            s.AppendLine(";");
            s.AppendLine();
        }
        s.Append("internal static class ");
        s.Append(shortName);
        s.AppendLine("MsgPackInner");
        s.AppendLine("{");

        var sorted = props.OrderBy(p => p.IntKey ?? 0).ToImmutableArray();

        // Serialize
        s.Append("    internal static void Serialize(ref MsgPackWriter mw, ");
        s.Append(clean);
        s.AppendLine(" v)");
        s.AppendLine("    {");
        var innerSkips = EmitObjectHeaderWithSkips(
            s,
            sorted,
            p => $"v.{p.Name}",
            "        ",
            ref c
        );
        foreach (var p in sorted)
        {
            var bodyInd = EmitSkipGuardOpen(s, innerSkips, p, "        ", out var sv);
            s.Append(bodyInd);
            s.Append("mw.WriteInt32(");
            s.Append(p.IntKey ?? 0);
            s.AppendLine(");");
            WriteSer(s, p, $"v.{p.Name}", bodyInd, ref c);
            EmitSkipGuardClose(s, sv, "        ");
        }
        s.AppendLine("        mw.WriteEndObject();");
        s.AppendLine("    }");
        s.AppendLine();

        // Deserialize
        s.Append("    internal static ");
        s.Append(clean);
        s.AppendLine(" Deserialize(ref MsgPackReader reader)");
        s.AppendLine("    {");
        s.Append("        var obj = new ");
        s.Append(clean);
        s.AppendLine("();");
        s.AppendLine("        bool __isMap = reader.TokenType == TokenType.ObjectStart;");
        s.AppendLine("        int __pos = 0;");
        s.AppendLine("        while (reader.Read())");
        s.AppendLine("        {");
        s.AppendLine(
            "            if (reader.TokenType == TokenType.ObjectEnd || reader.TokenType == TokenType.ArrayEnd) break;"
        );
        s.AppendLine("            int __k;");
        s.AppendLine("            if (__isMap)");
        s.AppendLine("            {");
        s.AppendLine(
            "                if (reader.TokenType != TokenType.Int32 && reader.TokenType != TokenType.Int64 && reader.TokenType != TokenType.UInt8 && reader.TokenType != TokenType.UInt16 && reader.TokenType != TokenType.UInt32 && reader.TokenType != TokenType.UInt64)"
        );
        s.AppendLine(
            "                    throw new System.FormatException($\"Map keys must be integers at offset {reader.BytesConsumed}\");"
        );
        s.AppendLine(
            "                if (!reader.TryGetInt32(out __k)) throw new System.FormatException($\"Map key out of range at offset {reader.BytesConsumed}\");"
        );
        s.AppendLine("                reader.Read();");
        s.AppendLine("            }");
        s.AppendLine("            else");
        s.AppendLine("            {");
        s.AppendLine("                __k = __pos;");
        s.AppendLine("            }");
        s.AppendLine("            switch (__k)");
        s.AppendLine("            {");
        foreach (var p in sorted)
        {
            s.Append("                case ");
            s.Append(p.IntKey ?? 0);
            s.AppendLine(":");
            WriteDeser(s, p, "obj", "                    ", ref c);
            s.AppendLine("                    break;");
        }
        s.AppendLine("                default: if (__isMap) reader.TrySkip(); break;");
        s.AppendLine("            }");
        s.AppendLine("            __pos++;");
        s.AppendLine("        }");
        s.AppendLine("        return obj;");
        s.AppendLine("    }");
        s.AppendLine("}");
        return s.ToString();
    }

    // ── Any-value helpers for Dictionary<string, object?> ──

    /// <param name="emitNullArm">
    /// Whether the chain opens with the <c>== null → WriteNull()</c> arm. The dict-VALUE and
    /// ELEMENT callers own their nil branch themselves and pass <c>true</c> (the default); the
    /// MEMBER caller emits inside the <c>!= null</c> guard <see cref="WriteSer"/> already opened
    /// and closed with <c>else mw.WriteNull()</c>, so a second null test there is dead code.
    /// </param>
    static void EmitMsgPackAnySerialize(
        StringBuilder s,
        string valueExpr,
        string indent,
        bool emitNullArm = true
    )
    {
        if (emitNullArm)
        {
            s.Append(indent);
            s.Append("if (");
            s.Append(valueExpr);
            s.AppendLine(" == null) mw.WriteNull();");
            s.Append(indent);
            s.Append("else if (");
        }
        else
        {
            s.Append(indent);
            s.Append("if (");
        }
        s.Append(valueExpr);
        s.AppendLine(" is string __s) mw.WriteString(__s);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is long __l) mw.WriteInt64(__l);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is int __i) mw.WriteInt32(__i);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is uint __ui) mw.WriteInt64((long)__ui);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is ulong __ul) mw.WriteUInt64(__ul);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is short __sh) mw.WriteInt32(__sh);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is ushort __ush) mw.WriteInt32(__ush);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is sbyte __sby) mw.WriteInt32(__sby);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is byte __by) mw.WriteInt32(__by);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is double __d) mw.WriteFloat64(__d);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is float __f) mw.WriteFloat64((double)__f);");
        s.Append(indent);
        s.Append("else if (");
        s.Append(valueExpr);
        s.AppendLine(" is bool __b) mw.WriteBoolean(__b);");
        s.Append(indent);
        s.Append("else mw.WriteString(");
        s.Append(valueExpr);
        s.AppendLine(".ToString()!);");
    }

    /// <param name="nullable">
    /// Whether a nil may be assigned to the target. The dict-VALUE and ELEMENT callers always
    /// read into an <c>object?</c> slot and pass <c>true</c> (the default); the MEMBER caller
    /// passes the member's own nullability, so a nil aimed at a non-nullable <c>object</c>
    /// member fails loudly instead of writing null into a property that cannot hold it (which
    /// the consumer's nullable-enabled build reports as CS8625 inside generated code they cannot
    /// edit). That is the same contract this format states for a nil against every other
    /// non-nullable member in PicoMsgPack/README.md.
    /// </param>
    static void EmitMsgPackAnyDeserialize(
        StringBuilder s,
        string assignTarget,
        string indent,
        bool nullable = true
    )
    {
        s.Append(indent);
        s.AppendLine("if (reader.TokenType == TokenType.Null) {");
        s.Append(indent);
        if (nullable)
        {
            s.Append("    ");
            s.Append(assignTarget);
            s.AppendLine(" = null;");
        }
        else
        {
            s.AppendLine(
                "    throw new System.FormatException($\"A nil cannot be assigned to a non-nullable member at offset {reader.BytesConsumed}\");"
            );
        }
        s.Append(indent);
        s.AppendLine("} else if (reader.TokenType == TokenType.String) {");
        s.Append(indent);
        s.Append("    ");
        s.Append(assignTarget);
        s.AppendLine(" = Encoding.UTF8.GetString(reader.GetStringRaw());");
        s.Append(indent);
        s.AppendLine("} else if (reader.TokenType == TokenType.Int32) {");
        s.Append(indent);
        s.AppendLine("    reader.TryGetInt32(out var __i);");
        s.Append(indent);
        s.Append("    ");
        s.Append(assignTarget);
        s.AppendLine(" = (long)__i;");
        s.Append(indent);
        s.AppendLine("} else if (reader.TokenType == TokenType.Int64) {");
        s.Append(indent);
        s.AppendLine("    reader.TryGetInt64(out var __l);");
        s.Append(indent);
        s.Append("    ");
        s.Append(assignTarget);
        s.AppendLine(" = __l;");
        s.Append(indent);
        s.AppendLine(
            "} else if (reader.TokenType == TokenType.Float64 || reader.TokenType == TokenType.Float32) {"
        );
        s.Append(indent);
        s.AppendLine("    reader.TryGetFloat64(out var __d);");
        s.Append(indent);
        s.Append("    ");
        s.Append(assignTarget);
        s.AppendLine(" = __d;");
        s.Append(indent);
        s.AppendLine("} else if (reader.TokenType == TokenType.Bool) {");
        s.Append(indent);
        s.AppendLine("    reader.TryGetBool(out var __b);");
        s.Append(indent);
        s.Append("    ");
        s.Append(assignTarget);
        s.AppendLine(" = __b;");
        s.Append(indent);
        s.AppendLine("} else {");
        s.Append(indent);
        s.Append("    ");
        s.Append(assignTarget);
        s.AppendLine(" = Encoding.UTF8.GetString(reader.GetStringRaw());");
        s.Append(indent);
        s.AppendLine("}");
    }

    /// <summary>Ref struct serializer — static class + delegate registration.</summary>
    static string GenRefStruct(TypeInfo t)
    {
        var s = new StringBuilder();
        s.AppendLine("// <auto-generated/>");
        s.AppendLine("#nullable enable");
        s.AppendLine(
            "using System; using System.Buffers; using System.Text; using System.Runtime.CompilerServices;"
        );
        s.AppendLine("using PicoSerDe.Core; using PicoMsgPack;");
        if (!string.IsNullOrEmpty(t.Namespace))
        {
            s.Append("using ");
            s.Append(t.Namespace);
            s.AppendLine(";");
        }
        s.AppendLine();

        // Serializer
        s.Append("file static class ");
        s.Append(t.Name);
        s.AppendLine("MsgPackSer {");
        s.Append("    public static void Serialize(IBufferWriter<byte> writer, ");
        s.Append(t.Name);
        s.AppendLine(" v, global::PicoSerDe.Core.SerOptions? options) {");
        s.Append(
            "        var mw = new MsgPackWriter(writer, options: ((global::PicoMsgPack.MsgPackOptions?)options)); mw.WriteStartObject("
        );
        s.Append(t.Properties.Length);
        s.AppendLine(");");
        foreach (var p in t.Properties)
        {
            s.Append("        mw.WriteInt32(");
            s.Append($"v.{p.Name}");
            s.AppendLine(");");
        }
        s.AppendLine("        mw.WriteEndObject(); _ = mw.Buffer; } }");
        s.AppendLine();

        // Registration
        var typeRef = string.IsNullOrEmpty(t.Namespace) ? t.Name : $"{t.Namespace}.{t.Name}";
        s.Append("file static class ");
        s.Append(t.Name);
        s.AppendLine("SerDeRegistration {");
        s.AppendLine("    [ModuleInitializer]");
        s.AppendLine("    internal static void Register() {");
        s.Append("        MsgPackSerializer.Register<");
        s.Append(typeRef);
        s.AppendLine(">(");
        s.Append("            ");
        s.Append(t.Name);
        s.AppendLine("MsgPackSer.Serialize);");
        s.AppendLine("    } }");
        return s.ToString();
    }

    /// <summary>Generates serializer/deserializer for a top-level List&lt;T&gt;.</summary>
    static string GenList(TypeInfo type)
    {
        int c = 0;
        var s = new StringBuilder();
        var elemKind = type.ArrayElementKind!;
        var elemTypeName = type.ArrayElementName!;
        var listFqn = type.FullyQualifiedName;

        s.AppendLine("// <auto-generated/>");
        s.AppendLine("#nullable enable");
        s.AppendLine(
            "using System; using System.Buffers; using System.Text; using System.Runtime.CompilerServices;"
        );
        s.AppendLine("using System.Collections.Generic; using PicoSerDe.Core; using PicoMsgPack;");
        s.AppendLine();

        // ── Serializer ──
        s.Append("file static class ");
        s.Append(type.Name);
        s.AppendLine("MsgPackSerializer {");
        s.Append("    public static void Serialize(IBufferWriter<byte> writer, ");
        s.Append(listFqn);
        s.AppendLine(" value, global::PicoSerDe.Core.SerOptions? options) {");
        s.AppendLine(
            "        var mw = new MsgPackWriter(writer, options: ((global::PicoMsgPack.MsgPackOptions?)options));"
        );
        s.AppendLine("        mw.WriteStartArray(value.Count);");
        // Create a synthetic PropertyInfo for element serialization
        var elemP = new PropertyInfo(
            Name: "__item",
            JsonName: "__item",
            TypeKind: elemKind,
            TypeFullName: elemTypeName,
            IsNullable: false,
            ElementTypeKind: elemKind,
            ElementTypeName: elemTypeName,
            KeyTypeKind: null,
            KeyTypeName: null,
            NestedProperties: type.ArrayElementNestedProps.IsDefaultOrEmpty
                ? ImmutableArray<PropertyInfo>.Empty
                : type.ArrayElementNestedProps,
            ConverterTypeFullName: null
        );
        // The root entry point has exactly one container - the parameter, whose declared type is
        // `listFqn` - so this is the same declared-type gate the member path uses.
        if (
            Int32RunArgument(elemP with { TypeKind = "list", TypeFullName = listFqn }, "value") is
            { } run
        )
        {
            s.Append("        mw.WriteInt32Array(");
            s.Append(run);
            s.AppendLine(");");
        }
        else
        {
            s.AppendLine("        foreach (var __item in value) {");
            WriteSerElem(s, elemP, "__item", "            ", ref c);
            s.AppendLine("        }");
        }
        s.AppendLine("        mw.WriteEndArray();");
        s.AppendLine("        _ = mw.Buffer;");
        s.AppendLine("    } }");
        s.AppendLine();

        // ── Deserializer ──
        s.Append("file static class ");
        s.Append(type.Name);
        s.AppendLine("MsgPackDeserializer {");
        s.Append("    public static ");
        s.Append(listFqn);
        s.AppendLine(
            " Deserialize(ReadOnlySpan<byte> data, global::PicoSerDe.Core.SerOptions? options) {"
        );
        s.AppendLine("        var reader = new MsgPackReader(data);");
        s.AppendLine("        reader.Read();");
        s.Append("        var __list = new List<");
        s.Append(elemTypeName);
        s.AppendLine(">(16);");
        EmitCollectionElements(s, elemP, "__list", ".Add", "        ", ref c, targetIsList: true);
        s.AppendLine("        return __list;");
        s.AppendLine("    } }");
        s.AppendLine();

        // ── Registration ──
        s.Append("file static class ");
        s.Append(type.Name);
        s.AppendLine("MsgPackReg {");
        s.AppendLine("    [ModuleInitializer]");
        s.AppendLine("    internal static void Register() {");
        s.Append("        global::PicoMsgPack.MsgPackSerializer.Register<");
        s.Append(listFqn);
        s.Append(">(");
        s.Append(type.Name);
        s.Append("MsgPackSerializer.Serialize, ");
        s.Append(type.Name);
        s.AppendLine("MsgPackDeserializer.Deserialize);");
        s.AppendLine("    } }");

        var topCode = s.ToString();
        if (topCode.Contains("__PicoMsgPackBulk.", StringComparison.Ordinal))
            topCode += BulkIntListHelper;
        return topCode;
    }

    /// <summary>
    /// Emits the map header for an object. When any property is nullable and
    /// PicoSerDe.Core.PicoIgnoreCondition.WhenWritingNull is active at runtime, null members
    /// are skipped entirely, so the map count is computed dynamically to keep
    /// the header consistent with the number of written key/value pairs.
    /// Returns a map from property name to its skip-flag local, or null when
    /// no property is nullable (constant count, zero overhead).
    /// </summary>
    /// <summary>
    /// Opens the per-member skip guard when the member has a skip flag from
    /// EmitObjectHeaderWithSkips; returns the body indent (increased inside
    /// the guard). The caller must call EmitSkipGuardClose with the same base
    /// indent.
    /// </summary>
    static string EmitSkipGuardOpen(
        StringBuilder s,
        Dictionary<string, string>? skips,
        PropertyInfo prop,
        string ind,
        out string? skipVar
    )
    {
        skipVar = null;
        if (skips is null || !skips.TryGetValue(prop.Name, out skipVar))
            return ind;
        s.Append(ind);
        s.Append("if (!");
        s.Append(skipVar);
        s.AppendLine(") {");
        return ind + "    ";
    }

    static void EmitSkipGuardClose(StringBuilder s, string? skipVar, string ind)
    {
        if (skipVar is not null)
        {
            s.Append(ind);
            s.AppendLine("}");
        }
    }

    static Dictionary<string, string>? EmitObjectHeaderWithSkips(
        StringBuilder s,
        ImmutableArray<PropertyInfo> props,
        Func<PropertyInfo, string> accessor,
        string ind,
        ref int c,
        int extraCount = 0
    )
    {
        var nullable = props
            .Where(p =>
                (
                    PicoSerDe.Gen.GenInfrastructure.IsConditionallyOmittable(p)
                    || (
                        p.IgnoreCondition == "WhenWritingDefault"
                        && PicoSerDe.Gen.GenInfrastructure.IsValueTypeKind(p.TypeKind)
                    )
                )
                // Per-property Never exempts the member from skipping entirely
                && p.IgnoreCondition != "Never"
            )
            .ToArray();
        if (nullable.Length == 0)
        {
            s.Append(ind);
            s.Append("mw.WriteStartObject(");
            s.Append(props.Length + extraCount);
            s.AppendLine(");");
            return null;
        }
        var cnt = $"__n{c++}";
        s.Append(ind);
        s.Append("int ");
        s.Append(cnt);
        s.Append(" = ");
        s.Append(props.Length + extraCount);
        s.AppendLine(";");
        var skips = new Dictionary<string, string>();
        foreach (var p in nullable)
        {
            var sv = $"__sk{c++}";
            skips[p.Name] = sv;
            s.Append(ind);
            s.Append("bool ");
            s.Append(sv);
            // Per-property conditions skip unconditionally; otherwise the
            // global MsgPackOptions condition applies.
            switch (p.IgnoreCondition)
            {
                case "WhenWritingNull":
                    s.Append(" = ");
                    s.Append(accessor(p));
                    s.AppendLine(" == null;");
                    break;
                case "WhenWritingDefault":
                    if (p.IsNullable && !p.IsNullableReference)
                    {
                        s.Append(" = !(");
                        s.Append(accessor(p));
                        s.Append(".HasValue && ");
                        s.Append(accessor(p));
                        s.AppendLine(".Value != default);");
                    }
                    else if (PicoSerDe.Gen.GenInfrastructure.IsValueTypeKind(p.TypeKind))
                    {
                        s.Append(" = ");
                        s.Append(accessor(p));
                        s.AppendLine(" == default;");
                    }
                    else
                    {
                        s.Append(" = ");
                        s.Append(accessor(p));
                        s.AppendLine(" == null;");
                    }
                    break;
                default:
                    s.Append(
                        " = mw.Options?.DefaultIgnoreCondition == PicoSerDe.Core.PicoIgnoreCondition.WhenWritingNull && "
                    );
                    s.Append(accessor(p));
                    s.AppendLine(" == null;");
                    break;
            }
            s.Append(ind);
            s.Append("if (");
            s.Append(sv);
            s.Append(") ");
            s.Append(cnt);
            s.AppendLine("--;");
        }
        s.Append(ind);
        s.Append("mw.WriteStartObject(");
        s.Append(cnt);
        s.AppendLine(");");
        return skips;
    }

    static void WriteSer(StringBuilder s, PropertyInfo p, string a, string ind, ref int c)
    {
        if (p.ConverterTypeFullName is not null)
        {
            s.Append(ind);
            s.Append("var __cnv");
            s.Append(c);
            s.Append(" = new ");
            s.Append(p.ConverterTypeFullName);
            s.AppendLine("();");
            s.Append(ind);
            s.Append("var __bw");
            s.Append(c);
            s.Append(" = new ArrayBufferWriter<byte>();");
            s.AppendLine();
            s.Append(ind);
            s.Append("__cnv");
            s.Append(c);
            s.Append(".Write(__bw");
            s.Append(c);
            s.Append(", ");
            s.Append(a);
            s.AppendLine(");");
            s.Append(ind);
            s.Append("mw.WriteString(__bw");
            s.Append(c);
            s.Append(".WrittenSpan);");
            s.AppendLine();
            c++;
            return;
        }
        bool needsNullCheck = p.TypeKind == "string" || p.IsNullableReference;
        if (p.IsNullable && !p.IsNullableReference)
        {
            s.Append(ind);
            s.Append("if (");
            s.Append(a);
            s.AppendLine(".HasValue) {");
            ind += "    ";
            a += ".Value";
        }
        else if (needsNullCheck)
        {
            s.Append(ind);
            s.Append("if (");
            s.Append(a);
            s.AppendLine(" != null) {");
            ind += "    ";
        }
        switch (p.TypeKind)
        {
            case "string":
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "int32":
                s.Append(ind);
                s.Append("mw.WriteInt32(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "int64":
                s.Append(ind);
                s.Append("mw.WriteInt64(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "int16":
            case "uint16":
            case "sbyte":
            case "byte":
                s.Append(ind);
                s.Append("mw.WriteInt32(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "uint32":
                s.Append(ind);
                s.Append("mw.WriteInt64(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "uint64":
                s.Append(ind);
                s.Append("mw.WriteUInt64(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "float32":
                s.Append(ind);
                s.Append("mw.WriteFloat64((double)(");
                s.Append(a);
                s.AppendLine("));");
                break;
            case "float64":
                s.Append(ind);
                s.Append("mw.WriteFloat64(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "boolean":
                s.Append(ind);
                s.Append("mw.WriteBoolean(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "datetime":
                // The timestamp extension (tag 0xFF) is what every other MessagePack
                // library writes for DateTime; the writer picks 32/64/96 from the value
                // and falls back to the legacy "O" text only when MsgPackOptions asks
                // for it. The reader accepts both shapes either way.
                s.Append(ind);
                s.Append("mw.WriteDateTime(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "timespan":
                // C-14: pin the payload to the invariant culture so it never depends on the
                // ambient culture (paired with the invariant reader below).
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(
                    ".ToString(\"c\", System.Globalization.CultureInfo.InvariantCulture));"
                );
                break;
            case "dateonly":
                // Review C7 §2.5 ④: MessagePack is a binary format, but this payload is
                // TEXT — a 0xAA string header, not a timestamp extension. `DateOnly.ToString()`
                // follows the ambient culture: "06/04/2026" under the invariant culture,
                // "2026-06-04" under sv-SE, "04/06/2026" under fr-FR — so the same value was
                // three different byte sequences, and the reader below could only undo one of
                // them. "O" is the ISO 8601 shape every culture reads back identically.
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(
                    ".ToString(\"O\", System.Globalization.CultureInfo.InvariantCulture));"
                );
                break;
            case "guid":
                // Guid.ToString() is the culture-free "D" form already; no provider to add.
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(".ToString());");
                break;
            case "enum":
                // A DEFINED value is a name and stays culture-free; an UNDEFINED one is the
                // underlying number formatted by the ambient culture (sv-SE: U+2212). The
                // reader parses either shape (Enum.TryParse below), so the number stays.
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(EnumTextExpr(a));
                s.AppendLine(");");
                break;
            case "decimal":
                // C-14: a plain ToString() writes "1,5" under de-DE, which the invariant
                // reader rejects - always emit the invariant form ("1.5") instead of
                // falling through to the culture-sensitive default: branch.
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(".ToString(System.Globalization.CultureInfo.InvariantCulture));");
                break;
            case "timeonly":
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(
                    ".ToString(\"HH:mm:ss.fffffff\", System.Globalization.CultureInfo.InvariantCulture));"
                );
                break;
            // One sequence arm, asked of the table: CollectionKinds.IsSequence (nine kinds, one row each).
            case var __kind when PicoSerDe.Gen.CollectionKinds.IsSequence(__kind):
                // Extended collection kinds (S7) are sequences on the wire — the count and
                // the enumeration come from the shared helpers so Memory<T> (.Span) and
                // array (.Length) do not need a case of their own here.
                s.Append(ind);
                s.Append("mw.WriteStartArray(");
                s.Append(PicoSerDe.Gen.CollectionKinds.SequenceCountExpression(p.TypeKind, a));
                s.AppendLine(");");
                EmitSequenceBody(s, p, p, a, ind, ref c);
                s.Append(ind);
                s.AppendLine("mw.WriteEndArray();");
                break;
            case "bytes":
                s.Append(ind);
                s.Append("mw.WriteBytes(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "extension":
                s.Append(ind);
                s.Append("mw.WriteExtension(");
                s.Append(p.ExtensionTag ?? 0);
                s.Append(", ");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "dict":
                s.Append(ind);
                s.Append("mw.WriteStartObject(");
                s.Append(a);
                s.AppendLine(".Count);");
                s.Append(ind);
                s.Append("foreach (var __kv in ");
                s.Append(a);
                s.AppendLine(") {");
                s.Append(ind);
                s.Append("    mw.WriteString(__kv.Key);");
                WriteSerElem(s, p, "__kv.Value", ind + "    ", ref c);
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine("mw.WriteEndObject();");
                break;
            case "object":
                if (p.IsPolyBase)
                {
                    // A member whose declared type declares [PicoDerivedType]: the discriminator is
                    // the only thing that says which derived type is on the wire, so the value goes
                    // through the type's POLYMORPHIC helper. Inlining the base's own members - what
                    // the arm below does for an ordinary object - was this shape's whole bug: the
                    // wire carried `{Id: 3}` with no tag and no `Lives`, while JSON carried
                    // `{"$type":"cat","Id":3,"Lives":9}`. The ELEMENT position never had the bug
                    // because WriteSerElem already goes through that same helper.
                    var polySerSn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                        "MsgPackInner",
                        p.TypeFullName!
                    );
                    s.Append(ind);
                    s.Append("if (");
                    s.Append(a);
                    s.AppendLine(" == null) mw.WriteNull();");
                    s.Append(ind);
                    s.Append("else ");
                    s.Append(polySerSn);
                    s.Append(".Serialize(ref mw, ");
                    s.Append(a);
                    s.AppendLine(");");
                    break;
                }
                if (p.NestedProperties.Length == 0)
                {
                    if (p.IsRecursiveRef)
                    {
                        // Cycle-truncated member: the seeded helper serializes the
                        // target type (null here would silently drop the value).
                        var recSn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                            "MsgPackInner",
                            p.TypeFullName!
                        );
                        s.Append(ind);
                        s.Append("if (");
                        s.Append(a);
                        s.AppendLine(" == null) mw.WriteNull();");
                        s.Append(ind);
                        s.Append("else ");
                        s.Append(recSn);
                        s.Append(".Serialize(ref mw, ");
                        s.Append(a);
                        s.AppendLine(");");
                        break;
                    }
                    // BU-4: an object whose type declares ZERO members is still an object — the
                    // empty MAP (`WriteStartObject(0)`), not the null literal. `mw.WriteNull()`
                    // was the only arm here, so an empty-object member reached the wire as a null
                    // value and the reader handed back a null member.
                    var __emptySn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                        "MsgPackInner",
                        p.TypeFullName!
                    );
                    s.Append(ind);
                    s.Append("if (");
                    s.Append(a);
                    s.AppendLine(" == null) mw.WriteNull();");
                    s.Append(ind);
                    s.Append("else ");
                    s.Append(__emptySn);
                    s.Append(".Serialize(ref mw, ");
                    s.Append(a);
                    s.AppendLine(");");
                    break;
                }
                s.Append(ind);
                s.Append("if (");
                s.Append(a);
                s.AppendLine(" == null) mw.WriteNull();");
                // RegisterCustom<T> overrides the SG inline expansion for nested values
                var __ct = (p.TypeFullName ?? "").TrimEnd('?');
                s.Append(ind);
                s.Append("else if (global::PicoMsgPack.MsgPackSerializer.HasCustomSerializer<");
                s.Append(__ct);
                s.AppendLine(">())");
                s.Append(ind);
                s.Append("    global::PicoMsgPack.MsgPackSerializer.SerializeCustom<");
                s.Append(__ct);
                s.Append(">(mw.Buffer, ");
                s.Append(a);
                s.AppendLine(");");
                s.Append(ind);
                s.AppendLine("else {");
                var ns = p.NestedProperties.OrderBy(n => n.IntKey ?? 0).ToImmutableArray();
                var nSkips = EmitObjectHeaderWithSkips(
                    s,
                    ns,
                    n => $"{a}.{n.Name}",
                    ind + "    ",
                    ref c
                );
                foreach (var n in ns)
                {
                    var bodyInd = ind + "    ";
                    string? nsv = null;
                    if (nSkips is not null && nSkips.TryGetValue(n.Name, out nsv))
                    {
                        s.Append(bodyInd);
                        s.Append("if (!");
                        s.Append(nsv);
                        s.AppendLine(") {");
                        bodyInd += "    ";
                    }
                    s.Append(bodyInd);
                    s.Append("mw.WriteInt32(");
                    s.Append(n.IntKey ?? 0);
                    s.AppendLine(");");
                    WriteSer(s, n, $"{a}.{n.Name}", bodyInd, ref c);
                    if (nsv is not null)
                    {
                        s.Append(ind);
                        s.AppendLine("    }");
                    }
                }
                s.Append(ind);
                s.AppendLine("    mw.WriteEndObject(); }");
                break;
            case "any":
                // The MEMBER position reuses the ANY emitter the dict-VALUE (GenDictInner) and
                // ELEMENT (WriteSerElemCore) positions already ship instead of reaching the
                // `mw.WriteString(a.ToString())` scalar fallback in default below: an `object?`
                // holding a long wrote the TEXT "42" and its own reader handed back a string,
                // so the value's type did not survive the round trip even though the SAME value
                // inside a Dictionary<string, object?> kept it. That is the lossy-scalar-fallback
                // bug class the extended collection kinds (S7) were fixed for.
                // emitNullArm: false — the `!= null` guard this method opened above, closed with
                // `else mw.WriteNull()`, already owns the nil branch.
                EmitMsgPackAnySerialize(s, a, ind, emitNullArm: false);
                break;
            default:
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(".ToString());");
                break;
        }
        if (p.IsNullable || p.TypeKind == "string")
        {
            ind = ind.Substring(4);
            s.Append(ind);
            s.AppendLine("} else mw.WriteNull();");
        }
    }

    static void WriteSerElem(StringBuilder s, PropertyInfo p, string a, string ind, ref int c)
    {
        // Nullable elements: write null, and unwrap nullable value types for
        // the typed core emission (List<int?> must not pass int? to WriteInt32).
        if (p.ElementIsNullableValue)
        {
            s.Append(ind);
            s.Append("if (");
            s.Append(a);
            s.AppendLine(" == null) mw.WriteNull();");
            s.Append(ind);
            s.AppendLine("else {");
            WriteSerElemCore(s, p, a + ".Value", ind + "    ", ref c);
            s.Append(ind);
            s.AppendLine("}");
            return;
        }
        if (p.ElementIsNullableReference || p.ElementTypeKind is "object" or "dict")
        {
            s.Append(ind);
            s.Append("if (");
            s.Append(a);
            s.AppendLine(" == null) mw.WriteNull();");
            s.Append(ind);
            s.AppendLine("else {");
            WriteSerElemCore(s, p, a, ind + "    ", ref c);
            s.Append(ind);
            s.AppendLine("}");
            return;
        }
        WriteSerElemCore(s, p, a, ind, ref c);
    }

    static void WriteSerElemCore(StringBuilder s, PropertyInfo p, string a, string ind, ref int c)
    {
        switch (p.ElementTypeKind)
        {
            case "string":
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "int32":
                s.Append(ind);
                s.Append("mw.WriteInt32(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "int64":
                s.Append(ind);
                s.Append("mw.WriteInt64(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "int16":
            case "uint16":
            case "sbyte":
            case "byte":
                s.Append(ind);
                s.Append("mw.WriteInt32(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "uint32":
                s.Append(ind);
                s.Append("mw.WriteInt64(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "uint64":
                s.Append(ind);
                s.Append("mw.WriteUInt64(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "float32":
                s.Append(ind);
                s.Append("mw.WriteFloat64((double)(");
                s.Append(a);
                s.AppendLine("));");
                break;
            case "float64":
                s.Append(ind);
                s.Append("mw.WriteFloat64(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "boolean":
                s.Append(ind);
                s.Append("mw.WriteBoolean(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "datetime":
                // The timestamp extension (tag 0xFF) is what every other MessagePack
                // library writes for DateTime; the writer picks 32/64/96 from the value
                // and falls back to the legacy "O" text only when MsgPackOptions asks
                // for it. The reader accepts both shapes either way.
                s.Append(ind);
                s.Append("mw.WriteDateTime(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "timespan":
                // C-14: pin the payload to the invariant culture so it never depends on the
                // ambient culture (paired with the invariant reader below).
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(
                    ".ToString(\"c\", System.Globalization.CultureInfo.InvariantCulture));"
                );
                break;
            case "dateonly":
                // Review C7 §2.5 ④: MessagePack is a binary format, but this payload is
                // TEXT — a 0xAA string header, not a timestamp extension. `DateOnly.ToString()`
                // follows the ambient culture: "06/04/2026" under the invariant culture,
                // "2026-06-04" under sv-SE, "04/06/2026" under fr-FR — so the same value was
                // three different byte sequences, and the reader below could only undo one of
                // them. "O" is the ISO 8601 shape every culture reads back identically.
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(
                    ".ToString(\"O\", System.Globalization.CultureInfo.InvariantCulture));"
                );
                break;
            case "guid":
                // Guid.ToString() is the culture-free "D" form already; no provider to add.
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(".ToString());");
                break;
            case "enum":
                // A DEFINED value is a name and stays culture-free; an UNDEFINED one is the
                // underlying number formatted by the ambient culture (sv-SE: U+2212). The
                // reader parses either shape (Enum.TryParse below), so the number stays.
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(EnumTextExpr(a));
                s.AppendLine(");");
                break;
            case "decimal":
                // C-14: a plain ToString() writes "1,5" under de-DE, which the invariant
                // reader rejects - always emit the invariant form ("1.5") instead of
                // falling through to the culture-sensitive default: branch.
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(".ToString(System.Globalization.CultureInfo.InvariantCulture));");
                break;
            case "timeonly":
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(
                    ".ToString(\"HH:mm:ss.fffffff\", System.Globalization.CultureInfo.InvariantCulture));"
                );
                break;
            case "bytes":
                s.Append(ind);
                s.Append("mw.WriteBytes(");
                s.Append(a);
                s.AppendLine(");");
                break;
            case "extension":
                s.Append(ind);
                s.Append("mw.WriteExtension(");
                s.Append(p.ExtensionTag ?? 0);
                s.Append(", ");
                s.Append(a);
                s.AppendLine(");");
                break;
            // One sequence arm, asked of the table: CollectionKinds.IsSequence (nine kinds, one row each).
            case var __kind when PicoSerDe.Gen.CollectionKinds.IsSequence(__kind):
            {
                // S8: the element is itself a sequence. The descriptor chain the extractor
                // builds (NestedProperties[0]) names the INNER item kind, so this level
                // writes one array and hands each item to the next level down.
                if (p.NestedProperties.Length == 0)
                {
                    s.Append(ind);
                    s.AppendLine("mw.WriteNull();");
                    break;
                }
                var innerElem = p.NestedProperties[0];
                var lv = c++;
                var vn = $"__nl{lv}";
                s.Append(ind);
                s.Append("mw.WriteStartArray(");
                s.Append(
                    PicoSerDe.Gen.CollectionKinds.SequenceCountExpression(p.ElementTypeKind, a)
                );
                s.AppendLine(");");
                s.Append(ind);
                s.Append("foreach (var ");
                s.Append(vn);
                s.Append(" in ");
                s.Append(
                    PicoSerDe.Gen.CollectionKinds.SequenceItemsExpression(p.ElementTypeKind, a)
                );
                s.AppendLine(") {");
                WriteSerElem(s, innerElem, vn, ind + "    ", ref c);
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine("mw.WriteEndArray();");
                break;
            }
            case "any":
                EmitMsgPackAnySerialize(s, a, ind);
                break;
            case "dict":
            {
                var sn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                    "MsgPackDictInner",
                    p.ElementTypeName!
                );
                s.Append(ind);
                s.Append(sn);
                s.Append(".Serialize(ref mw, ");
                s.Append(a);
                s.AppendLine(");");
                break;
            }
            case "object":
            {
                var sn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                    "MsgPackInner",
                    p.ElementTypeName!
                );
                var elemCt = p.ElementTypeName!.TrimEnd('?');
                s.Append(ind);
                s.Append("if (global::PicoMsgPack.MsgPackSerializer.HasCustomSerializer<");
                s.Append(elemCt);
                s.AppendLine(">())");
                s.Append(ind);
                s.Append("    global::PicoMsgPack.MsgPackSerializer.SerializeCustom<");
                s.Append(elemCt);
                s.Append(">(mw.Buffer, ");
                s.Append(a);
                s.AppendLine(");");
                s.Append(ind);
                s.AppendLine("else");
                s.Append(ind);
                s.Append("    ");
                s.Append(sn);
                s.Append(".Serialize(ref mw, ");
                s.Append(a);
                s.AppendLine(");");
                break;
            }
            default:
                s.Append(ind);
                s.Append("mw.WriteString(");
                s.Append(a);
                s.AppendLine(".ToString());");
                break;
        }
    }

    /// <summary>
    /// The text of an enum value, culture-free.
    /// <para>
    /// <c>Enum.ToString()</c> is culture-free for a value that HAS a name (it returns the
    /// name) and culture-<b>sensitive</b> for one that does not (it returns the underlying
    /// number formatted by the ambient culture, so <c>sv-SE</c> writes U+2212 MINUS SIGN).
    /// <c>Enum.ToString(format, provider)</c> does not help: its provider argument is unused
    /// (and obsolete, CS0618). So the name path stays exactly as it was, and only the
    /// nameless path is re-spelled — through <see cref="decimal"/>, which every enum width
    /// converts to, so no underlying-type guess is needed (review C7 §2.5 ④).
    /// </para>
    /// </summary>
    static string EnumTextExpr(string acc) =>
        "System.Enum.IsDefined("
        + acc
        + ") ? "
        + acc
        + ".ToString() : System.Convert.ToDecimal("
        + acc
        + ").ToString(System.Globalization.CultureInfo.InvariantCulture)";

    /// <summary>
    /// Strips the Nullable&lt;T&gt; annotation from a fully-qualified type name so
    /// the shared scalar decoder sees the underlying value type (the member
    /// read already handled nil, and Enum.TryParse needs a non-nullable TEnum).
    /// </summary>
    static string? NullableUnderlyingType(string? typeFullName) =>
        typeFullName is null ? null
        : typeFullName.EndsWith("?", System.StringComparison.Ordinal)
            ? typeFullName.Substring(0, typeFullName.Length - 1)
        : typeFullName;

    /// <summary>
    /// Strict read of one scalar token into <paramref name="dst"/> (an
    /// assignable expression of the member/element type). The token shape is
    /// validated before any byte is consumed and every Try* result is checked,
    /// so a wrong-typed or truncated token raises FormatException instead of
    /// silently producing default(T). Shared by the member path and the
    /// collection-element path, which keeps both exactly as strict as each other.
    /// </summary>
    static void EmitScalarRead(
        StringBuilder s,
        string kind,
        string? typeFullName,
        string dst,
        string ind,
        ref int c
    )
    {
        var id = c++;
        switch (kind)
        {
            case "datetime":
                s.Append(ind);
                s.AppendLine("System.DateTime __dt" + id + ";");
                s.Append(ind);
                s.AppendLine("if (reader.TokenType == TokenType.Extension)");
                s.Append(ind);
                s.AppendLine("{");
                s.Append(ind);
                s.AppendLine(
                    "    if (!reader.TryGetExtension(out var __extTag"
                        + id
                        + ", out var __extData"
                        + id
                        + ") || __extTag"
                        + id
                        + " != 0xFF) throw new System.FormatException($\"Invalid timestamp extension at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.AppendLine("    switch (__extData" + id + ".Length)");
                s.Append(ind);
                s.AppendLine("    {");
                s.Append(ind);
                s.AppendLine("        case 4:");
                s.Append(ind);
                s.AppendLine(
                    "            __dt"
                        + id
                        + " = System.DateTimeOffset.FromUnixTimeSeconds(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(__extData"
                        + id
                        + ")).UtcDateTime;"
                );
                s.Append(ind);
                s.AppendLine("            break;");
                s.Append(ind);
                s.AppendLine("        case 8:");
                s.Append(ind);
                s.AppendLine("        {");
                s.Append(ind);
                s.AppendLine(
                    "            ulong __ts64 = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(__extData"
                        + id
                        + ");"
                );
                s.Append(ind);
                // timestamp64 packs (nsec << 34) | sec: the HIGH 30 bits are nanoseconds and
                // the LOW 34 bits are seconds. Reading the halves the other way round decodes
                // every timestamp64 value to the wrong century.
                s.AppendLine("            long __secs64 = (long)(__ts64 & 0x3FFFFFFFFUL);");
                s.Append(ind);
                s.AppendLine("            uint __nsec64 = (uint)(__ts64 >> 34);");
                s.Append(ind);
                s.AppendLine(
                    "            __dt"
                        + id
                        + " = System.DateTimeOffset.FromUnixTimeSeconds(__secs64).UtcDateTime.AddTicks((long)(__nsec64 / 100));"
                );
                s.Append(ind);
                s.AppendLine("            break;");
                s.Append(ind);
                s.AppendLine("        }");
                s.Append(ind);
                s.AppendLine("        case 12:");
                s.Append(ind);
                s.AppendLine("        {");
                s.Append(ind);
                s.AppendLine(
                    "            uint __nano32 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(__extData"
                        + id
                        + ");"
                );
                s.Append(ind);
                s.AppendLine(
                    "            long __secs96 = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(__extData"
                        + id
                        + ".Slice(4));"
                );
                s.Append(ind);
                s.AppendLine(
                    "            __dt"
                        + id
                        + " = System.DateTimeOffset.FromUnixTimeSeconds(__secs96).UtcDateTime.AddTicks((long)(__nano32 / 100));"
                );
                s.Append(ind);
                s.AppendLine("            break;");
                s.Append(ind);
                s.AppendLine("        }");
                s.Append(ind);
                s.AppendLine("        default:");
                s.Append(ind);
                s.AppendLine(
                    "            throw new System.FormatException($\"Unsupported timestamp extension length at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.AppendLine("    }");
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine("else if (reader.TokenType == TokenType.String)");
                s.Append(ind);
                s.AppendLine("{");
                s.Append(ind);
                s.AppendLine(
                    "    var __dtRaw"
                        + id
                        + " = Encoding.UTF8.GetString(reader.GetStringRaw()); if (!DateTime.TryParse(__dtRaw"
                        + id
                        + ", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out __dt"
                        + id
                        + ")) throw new System.FormatException($\"Invalid DateTime at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine("else");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a DateTime at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.AppendLine(" = __dt" + id + ";");
                break;
            case "timespan":
                s.Append(ind);
                s.AppendLine("System.TimeSpan __ts" + id + ";");
                s.Append(ind);
                s.AppendLine("if (reader.TokenType == TokenType.String)");
                s.Append(ind);
                s.AppendLine("{");
                PicoSerDe.Gen.ScalarReadEmit.EmitTimeSpanTryParse(
                    s,
                    ind + "    ",
                    "reader.GetStringRaw()",
                    "System.Globalization.CultureInfo.InvariantCulture",
                    "__ts" + id,
                    "__tsOk" + id,
                    declareLocal: false
                );
                s.Append(ind);
                s.AppendLine(
                    "    if (!__tsOk"
                        + id
                        + ") throw new System.FormatException($\"Invalid TimeSpan at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine(
                    "else if (reader.TokenType is TokenType.Int32 or TokenType.Int64 or TokenType.UInt8 or TokenType.UInt16 or TokenType.UInt32 or TokenType.UInt64)"
                );
                s.Append(ind);
                s.AppendLine("{");
                s.Append(ind);
                s.AppendLine(
                    "    if (!reader.TryGetInt64(out var __tsTicks"
                        + id
                        + ")) throw new System.FormatException($\"Invalid TimeSpan ticks at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.AppendLine(
                    "    __ts" + id + " = System.TimeSpan.FromTicks(__tsTicks" + id + ");"
                );
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine("else");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a TimeSpan at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.AppendLine(" = __ts" + id + ";");
                break;
            case "decimal":
                // C-14: NumberStyles.Number alone still allows group separators
                // (AllowThousands), so "1,5" would silently read as 15 - the flag
                // is cleared here, making a culture-scaled payload throw instead.
                s.Append(ind);
                s.AppendLine(
                    "if (reader.TokenType != TokenType.String || !"
                        + PicoSerDe.Gen.ScalarReadEmit.DecimalTryParse(
                            "reader.GetStringRaw()",
                            "System.Globalization.NumberStyles.Number & ~System.Globalization.NumberStyles.AllowThousands",
                            "System.Globalization.CultureInfo.InvariantCulture",
                            "var __decv" + id
                        )
                        + ") throw new System.FormatException($\"Invalid decimal at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.AppendLine(" = __decv" + id + ";");
                break;
            case "dateonly":
                s.Append(ind);
                s.AppendLine("System.DateOnly __dov" + id + ";");
                s.Append(ind);
                s.AppendLine("if (reader.TokenType == TokenType.String)");
                s.Append(ind);
                s.AppendLine("{");
                s.Append(ind);
                s.AppendLine(
                    // The writer above emits "O" (ISO 8601); reading it back through the
                    // ambient culture would undo that fix on the other half of the round trip
                    // (review C7 §2.5 ④ / §8-2).
                    "    if (!DateOnly.TryParse(Encoding.UTF8.GetString(reader.GetStringRaw()), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out __dov"
                        + id
                        + ")) throw new System.FormatException($\"Invalid DateOnly at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine(
                    "else if (reader.TokenType is TokenType.Int32 or TokenType.Int64 or TokenType.UInt8 or TokenType.UInt16 or TokenType.UInt32 or TokenType.UInt64)"
                );
                s.Append(ind);
                s.AppendLine("{");
                s.Append(ind);
                s.AppendLine(
                    "    if (!reader.TryGetInt32(out var __dayNumber"
                        + id
                        + ") || __dayNumber"
                        + id
                        + " < 1) throw new System.FormatException($\"Invalid DateOnly day number at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.AppendLine(
                    "    __dov" + id + " = DateOnly.FromDayNumber(__dayNumber" + id + ");"
                );
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine("else");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a DateOnly at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.AppendLine(" = __dov" + id + ";");
                break;
            case "timeonly":
                s.Append(ind);
                s.AppendLine("System.TimeOnly __tov" + id + ";");
                s.Append(ind);
                s.AppendLine("if (reader.TokenType == TokenType.String)");
                s.Append(ind);
                s.AppendLine("{");
                s.Append(ind);
                s.AppendLine(
                    "    if (!System.TimeOnly.TryParseExact(Encoding.UTF8.GetString(reader.GetStringRaw()), \"HH:mm:ss.fffffff\", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out __tov"
                        + id
                        + ")) throw new System.FormatException($\"Invalid TimeOnly at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine(
                    "else if (reader.TokenType is TokenType.Int32 or TokenType.Int64 or TokenType.UInt8 or TokenType.UInt16 or TokenType.UInt32 or TokenType.UInt64)"
                );
                s.Append(ind);
                s.AppendLine("{");
                s.Append(ind);
                s.AppendLine(
                    "    if (!reader.TryGetInt64(out var __toTicks"
                        + id
                        + ")) throw new System.FormatException($\"Invalid TimeOnly ticks at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.AppendLine("    __tov" + id + " = new System.TimeOnly(__toTicks" + id + ");");
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine("else");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a TimeOnly at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.AppendLine(" = __tov" + id + ";");
                break;
            case "guid":
                s.Append(ind);
                s.AppendLine(
                    "if (reader.TokenType != TokenType.String || !Guid.TryParse(reader.GetStringRaw(), out var __g"
                        + id
                        + ")) throw new System.FormatException($\"Invalid Guid at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.AppendLine(" = __g" + id + ";");
                break;
            case "enum":
                s.Append(ind);
                s.AppendLine("if (reader.TokenType == TokenType.String)");
                s.Append(ind);
                s.AppendLine("{");
                s.Append(ind);
                s.Append("    if (!Enum.TryParse<");
                s.Append(PicoSerDe.Gen.GenInfrastructure.MapEnumReadType(typeFullName!));
                s.AppendLine(
                    ">(Encoding.UTF8.GetString(reader.GetStringRaw()), out var __e"
                        + id
                        + ")) throw new System.FormatException($\"Invalid enum value at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.AppendLine(" = __e" + id + ";");
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine(
                    "else if (reader.TokenType is TokenType.Int32 or TokenType.Int64 or TokenType.UInt8 or TokenType.UInt16 or TokenType.UInt32 or TokenType.UInt64)"
                );
                s.Append(ind);
                s.AppendLine("{");
                s.Append(ind);
                s.AppendLine(
                    "    if (!reader.TryGetInt32(out var __enumInt"
                        + id
                        + ")) throw new System.FormatException($\"Invalid enum value at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.Append(" = (");
                s.Append(PicoSerDe.Gen.GenInfrastructure.MapEnumReadType(typeFullName!));
                s.AppendLine(")__enumInt" + id + ";");
                s.Append(ind);
                s.AppendLine("}");
                s.Append(ind);
                s.AppendLine("else");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an enum value at offset {reader.BytesConsumed}\");"
                );
                break;
            case "bytes":
                s.Append(ind);
                s.AppendLine(
                    "if (reader.TokenType != TokenType.Bytes) throw new System.FormatException($\"Expected binary data at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.AppendLine(" = reader.GetStringRaw().ToArray();");
                break;
            case "extension":
                s.Append(ind);
                s.AppendLine(
                    "if (reader.TokenType != TokenType.Extension) throw new System.FormatException($\"Expected an extension at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(dst);
                s.AppendLine(" = reader.GetStringRaw().ToArray();");
                break;
            default:
                break;
        }
    }

    static void WriteDeser(
        StringBuilder s,
        PropertyInfo p,
        string target,
        string ind,
        ref int c,
        bool ctorAssign = false,
        IReadOnlyDictionary<string, int>? ctorMap = null
    )
    {
        // If property is in ctorMap, redirect to __cp_N
        if (!ctorAssign && ctorMap is not null && ctorMap.TryGetValue(p.Name, out var __ci))
        {
            WriteDeser(s, p, $"__cp_{__ci}", ind, ref c, ctorAssign: true);
            return;
        }
        var t = ctorAssign ? target : $"{target}.{p.Name}";
        if (p.ConverterTypeFullName is not null)
        {
            s.Append(ind);
            s.Append("var __cnv");
            s.Append(c);
            s.Append(" = new ");
            s.Append(p.ConverterTypeFullName);
            s.AppendLine("();");
            s.Append(ind);
            s.Append(t);
            s.Append(" = __cnv");
            s.Append(c++);
            s.AppendLine(".Read(ref reader);");
            return;
        }
        switch (p.TypeKind)
        {
            case "string":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null)");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = null;");
                    s.Append(ind);
                    s.AppendLine("else if (reader.TokenType == TokenType.String)");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = Encoding.UTF8.GetString(reader.GetStringRaw());");
                    s.Append(ind);
                    s.AppendLine("else");
                    s.Append(ind);
                    s.AppendLine(
                        "    throw new System.FormatException($\"Expected a string at offset {reader.BytesConsumed}\");"
                    );
                }
                else
                {
                    s.Append(ind);
                    s.AppendLine(
                        "if (reader.TokenType != TokenType.String) throw new System.FormatException($\"Expected a string at offset {reader.BytesConsumed}\");"
                    );
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = Encoding.UTF8.GetString(reader.GetStringRaw());");
                }
                break;
            case "int32":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { int? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = __v");
                s.Append(c++);
                s.AppendLine(";");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "int64":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { long? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetInt64(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a 64-bit integer at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = __v");
                s.Append(c++);
                s.AppendLine(";");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "int16":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { short? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = checked((short)__v");
                s.Append(c++);
                s.AppendLine(");");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "uint16":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { ushort? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = checked((ushort)__v");
                s.Append(c++);
                s.AppendLine(");");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "sbyte":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { sbyte? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = checked((sbyte)__v");
                s.Append(c++);
                s.AppendLine(");");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "byte":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { byte? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = checked((byte)__v");
                s.Append(c++);
                s.AppendLine(");");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "uint32":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { uint? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetInt64(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = checked((uint)__v");
                s.Append(c++);
                s.AppendLine(");");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "uint64":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { ulong? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetUInt64(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a 64-bit unsigned integer at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = __v");
                s.Append(c++);
                s.AppendLine(";");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "float32":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { float? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetFloat64(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a floating-point number at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = (float)__v");
                s.Append(c++);
                s.AppendLine(";");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "float64":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { double? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetFloat64(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a floating-point number at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = __v");
                s.Append(c++);
                s.AppendLine(";");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "boolean":
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) { bool? __nv = null; ");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = __nv; } else {");
                }
                s.Append(ind);
                s.Append("if (!reader.TryGetBool(out var __v");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a boolean at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(t);
                s.Append(" = __v");
                s.Append(c++);
                s.AppendLine(";");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "datetime":
            case "timespan":
            case "decimal":
            case "dateonly":
            case "timeonly":
            case "guid":
            case "enum":
                // A nullable member accepts nil before the typed read runs, so
                // a missing value stays null instead of throwing.
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null)");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = null;");
                    s.Append(ind);
                    s.AppendLine("else {");
                    EmitScalarRead(
                        s,
                        p.TypeKind,
                        NullableUnderlyingType(p.TypeFullName),
                        t,
                        ind + "    ",
                        ref c
                    );
                    s.Append(ind);
                    s.AppendLine("}");
                }
                else
                {
                    EmitScalarRead(s, p.TypeKind, p.TypeFullName, t, ind, ref c);
                }
                break;
            case "bytes":
                EmitScalarRead(s, "bytes", p.TypeFullName, t, ind, ref c);
                break;
            case "extension":
                EmitScalarRead(s, "extension", p.TypeFullName, t, ind, ref c);
                break;
            // The rebuilt-from-a-temp-list kinds: CollectionKinds.IsExtendedCollection (list/array have their own arms).
            case var __kind when PicoSerDe.Gen.CollectionKinds.IsExtendedCollection(__kind):
            {
                // S7 on the read side: the wire is an array, the declared member is an
                // extended collection — read into a temp List and convert through the shared
                // helper (one copy of the seven conversions, used by all five generators).
                if (p.IsNullableReference || p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null)");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = null;");
                    s.Append(ind);
                    s.AppendLine("else {");
                    ind += "    ";
                }
                var extElemType = p.ElementTypeNameAnnotated ?? p.ElementTypeName ?? "object";
                var extList = $"__ext{c++}";
                s.Append(ind);
                s.Append("var ");
                s.Append(extList);
                s.Append(" = new List<");
                s.Append(extElemType);
                s.AppendLine(">(16);");
                // The target is a fresh `var __extN = new List<T>(16)` local: a List by
                // construction, so the bulk read's CollectionsMarshal call type-checks.
                EmitCollectionElements(s, p, extList, ".Add", ind, ref c, targetIsList: true);
                PicoSerDe.Gen.GenInfrastructure.EmitCollectionFromList(
                    s,
                    p.TypeKind!,
                    extList,
                    t,
                    extElemType,
                    ind
                );
                if (p.IsNullableReference || p.IsNullable)
                {
                    ind = ind.Substring(4);
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            }
            case "list":
                // nil means "no collection" for a nullable member: stay null
                // rather than materialising an empty list.
                if (p.IsNullableReference)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null)");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = null;");
                    s.Append(ind);
                    s.AppendLine("else {");
                    ind += "    ";
                }
                s.Append(ind);
                s.Append(t);
                s.Append(" ??= new List<");
                s.Append(p.ElementTypeNameAnnotated ?? p.ElementTypeName);
                s.AppendLine(">(16);");
                // The target is the member itself: its declared type decides.
                EmitCollectionElements(s, p, t, ".Add", ind, ref c, IsDeclaredList(p));
                if (p.IsNullableReference)
                {
                    ind = ind.Substring(4);
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "array":
                if (p.IsNullableReference || p.IsNullable)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null)");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = null;");
                    s.Append(ind);
                    s.AppendLine("else {");
                    ind += "    ";
                }
                s.Append(ind);
                s.Append("var __l = new List<");
                s.Append(p.ElementTypeNameAnnotated ?? p.ElementTypeName);
                s.AppendLine(">(16);");
                EmitCollectionElements(s, p, "__l", ".Add", ind, ref c, targetIsList: true);
                s.Append(ind);
                s.Append(t);
                s.AppendLine(" = __l.ToArray();");
                if (p.IsNullableReference || p.IsNullable)
                {
                    ind = ind.Substring(4);
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "dict":
                if (p.IsNullableReference)
                {
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null)");
                    s.Append(ind);
                    s.Append(t);
                    s.AppendLine(" = null;");
                    s.Append(ind);
                    s.AppendLine("else {");
                    ind += "    ";
                }
                s.Append(ind);
                s.Append(t);
                s.Append(" ??= new Dictionary<string, ");
                s.Append(p.ElementTypeNameAnnotated ?? p.ElementTypeName);
                s.AppendLine(">(16);");
                s.Append(ind);
                s.AppendLine("if (reader.TokenType == TokenType.ObjectStart) {");
                s.Append(ind);
                s.AppendLine(
                    "    while (reader.Read() && reader.TokenType == TokenType.PropertyName) {"
                );
                s.Append(ind);
                s.AppendLine(
                    "        var __dk = Encoding.UTF8.GetString(reader.GetStringRaw()); reader.Read();"
                );
                ReadDeserElem(s, p, $"{t}[__dk]", " =", ind + "        ", ref c);
                s.Append(ind);
                s.AppendLine("    } }");
                if (p.IsNullableReference)
                {
                    ind = ind.Substring(4);
                    s.Append(ind);
                    s.AppendLine("}");
                }
                break;
            case "object":
                if (p.IsPolyBase)
                {
                    // Mirror of the serializer arm: a polymorphic base member is read through the
                    // type's polymorphic helper, which reads the discriminator and builds the
                    // DERIVED instance. Inlining the base's members always produced a base instance
                    // with every derived member silently gone.
                    var polyDesSn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                        "MsgPackInner",
                        p.TypeFullName!
                    );
                    s.Append(ind);
                    s.AppendLine("if (reader.TokenType == TokenType.Null) {");
                    if (p.IsNullable || p.IsNullableReference)
                    {
                        s.Append(ind);
                        s.Append("    ");
                        s.Append(t);
                        s.AppendLine(" = null;");
                    }
                    s.Append(ind);
                    s.AppendLine("} else {");
                    s.Append(ind);
                    s.Append("    ");
                    s.Append(t);
                    s.Append(" = ");
                    s.Append(polyDesSn);
                    s.AppendLine(".Deserialize(ref reader);");
                    s.Append(ind);
                    s.AppendLine("}");
                    break;
                }
                if (p.NestedProperties.Length == 0)
                {
                    if (p.IsRecursiveRef)
                    {
                        // Cycle-truncated member: read via the seeded helper.
                        var recSn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                            "MsgPackInner",
                            p.TypeFullName!
                        );
                        s.Append(ind);
                        s.AppendLine("if (reader.TokenType == TokenType.Null)");
                        s.Append(ind);
                        s.Append(t);
                        s.AppendLine(" = null;");
                        s.Append(ind);
                        s.Append("else ");
                        s.Append(t);
                        s.Append(" = ");
                        s.Append(recSn);
                        s.AppendLine(".Deserialize(ref reader);");
                        break;
                    }
                    // BU-4: read the empty object back through its helper. `= default!` was the
                    // only arm here, which threw away the value the writer now emits an empty map
                    // for.
                    var __emptyDesSn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                        "MsgPackInner",
                        p.TypeFullName!
                    );
                    if (p.IsNullable)
                    {
                        s.Append(ind);
                        s.AppendLine("if (reader.TokenType == TokenType.Null)");
                        s.Append(ind);
                        s.Append(t);
                        s.AppendLine(" = null;");
                        s.Append(ind);
                        s.Append("else ");
                        s.Append(t);
                        s.Append(" = ");
                        s.Append(__emptyDesSn);
                        s.AppendLine(".Deserialize(ref reader);");
                    }
                    else
                    {
                        s.Append(ind);
                        s.Append(t);
                        s.Append(" = ");
                        s.Append(__emptyDesSn);
                        s.AppendLine(".Deserialize(ref reader);");
                    }
                    break;
                }
                var __oid = c++;
                var __oVar = $"__o{__oid}";
                var __npVar = $"__np{__oid}";
                var __nkVar = $"__nk{__oid}";
                s.Append(ind);
                s.AppendLine("if (reader.TokenType == TokenType.Null) {");
                if (p.IsNullable)
                {
                    s.Append(ind);
                    s.Append("    ");
                    s.Append(t);
                    s.AppendLine(" = null;");
                }
                s.Append(ind);
                s.AppendLine("} else {");
                s.Append(ind);
                s.Append($"    var {__oVar} = new ");
                s.Append(p.TypeFullName);
                s.AppendLine("();");
                s.Append(ind);
                s.AppendLine($"    int {__npVar} = 0; while (reader.Read()) {{");
                s.Append(ind);
                s.AppendLine(
                    "        if (reader.TokenType == TokenType.ObjectEnd || reader.TokenType == TokenType.ArrayEnd) break;"
                );
                s.Append(ind);
                s.AppendLine(
                    $"        int {__nkVar}; if (__isMap) {{ reader.TryGetInt32(out {__nkVar}); reader.Read(); }} else {{ {__nkVar} = {__npVar}; }}"
                );
                s.Append(ind);
                s.AppendLine($"        switch ({__nkVar}) {{");
                var ns = p.NestedProperties.OrderBy(n => n.IntKey ?? 0).ToImmutableArray();
                foreach (var n in ns)
                {
                    s.Append(ind);
                    s.Append("            case ");
                    s.Append(n.IntKey ?? 0);
                    s.AppendLine(":");
                    WriteDeser(s, n, __oVar, ind + "                ", ref c);
                    s.Append(ind);
                    s.AppendLine("                break;");
                }
                s.Append(ind);
                s.AppendLine("            default: if (__isMap) reader.TrySkip(); break; }");
                s.Append(ind);
                s.AppendLine($"        {__npVar}++;");
                s.Append(ind);
                s.AppendLine("    }");
                s.Append(ind);
                s.Append("    ");
                s.Append(t);
                s.AppendLine($" = {__oVar}; }}");
                break;
            case "any":
                // The MEMBER position reuses the ANY reader the dict-VALUE (GenDictInner) and
                // ELEMENT (ReadDeserElemCore) positions already ship. Before this arm the switch
                // had no case for kind "any", so the member read emitted NOTHING at all: the
                // generated `case 1: break;` left the property at its initializer, so a value
                // that had just been written came back null — silently, with no diagnostic. The
                // same silent-drop shape the JSON member reader has.
                EmitMsgPackAnyDeserialize(s, t, ind, p.IsNullable || p.IsNullableReference);
                break;
        }
    }

    private static string EmitMsgPackValue(AnonFieldInfo f, string vv, string wv) =>
        f.TypeKind switch
        {
            "string" => $"{wv}.WriteString({vv});",
            "int32" => $"{wv}.WriteInt32({vv});",
            "int64" => $"{wv}.WriteInt64({vv});",
            "int16" or "uint16" or "sbyte" or "byte" => $"{wv}.WriteInt32({vv});",
            "uint32" => $"{wv}.WriteInt64({vv});",
            "uint64" => $"{wv}.WriteUInt64({vv});",
            "float32" => $"{wv}.WriteFloat64((double){vv});",
            "float64" => $"{wv}.WriteFloat64({vv});",
            "boolean" => $"{wv}.WriteBoolean({vv});",
            "datetime" => $"{wv}.WriteDateTime({vv});",
            _ => $"{wv}.WriteString({vv}.ToString());",
        };

    /// <summary>
    /// Element kinds <see cref="ReadDeserElemCore"/> reads with a single <c>TryGetX()</c> and no nested
    /// container — the only sites spec §3.4.1 lets rule <b>E-1</b> cover in T9. Objects, lists/arrays,
    /// dictionaries, extended collections and <c>any</c>/polymorphism keep the end-token loop.
    /// </summary>
    static bool IsScalarElementKind(string? kind) =>
        kind
            is "string"
                or "int32"
                or "int64"
                or "int16"
                or "uint16"
                or "sbyte"
                or "byte"
                or "uint32"
                or "uint64"
                or "float32"
                or "float64"
                or "boolean"
                or "decimal"
                or "datetime"
                or "timespan"
                or "dateonly"
                or "timeonly"
                or "guid"
                or "enum"
                or "bytes"
                or "extension";

    /// <summary>
    /// The name this generator gives the reader local, passed to every <see cref="FusedEmit"/> shape (spec
    /// §3.4.2 C-1: the shared emitter must not hard-code it). Spelled once here rather than at each call
    /// site, so a site cannot disagree with the rest of the file about what the local is called.
    /// </summary>
    const string FusedReaderVar = "reader";

    /// <summary>The concrete reader the emitted calls are made on (spec §3.4.3: never a token-reader
    /// interface). Emitted text does not spell it — the local's declared type does — but the shared emitter
    /// takes it so a wiring mistake names the culprit instead of producing code that will not compile.</summary>
    const string FusedReaderType = "MsgPackReader";

    /// <summary>
    /// Emits one collection read loop: rule <b>E-1</b> (spec §3.4.1) where it applies, the old end-token
    /// loop (<b>E-2</b>) everywhere else. MessagePack stores the element count in every array header, so
    /// <c>reader.TryGetCollectionCount(out n)</c> right after the start token returns exactly the number
    /// the reader itself uses to decide when the collection ends (spec §3.1 contract, spec §6 S1).
    /// <para>
    /// <b>The E-1 shape is emitted by <see cref="FusedEmit"/>, not here</b> — the count probe
    /// (<see cref="FusedEmit.EmitCollectionCountProbe"/>), the counted loop opening and its
    /// element-existence guard (<see cref="FusedEmit.EmitCountedLoopBodyOpen"/>) and the explicit trailing
    /// <c>Read()</c> that closes the collection (<see cref="FusedEmit.EmitCountedCollectionEndRead"/>). Each
    /// of those shapes carries its own rationale where it is written, once, so a second format wiring E-1
    /// cannot get the trailing read — or the truncated-collection answer — subtly wrong. The bulk int-array
    /// fast path stays below, between the probe and the loop opening, because it belongs to this format
    /// only.
    /// </para>
    /// <para>
    /// <b>Static, not probed.</b> This generator only ever emits for <see cref="MsgPackReader"/>
    /// (<c>HasCountedCollections == true</c>, spec §6 S1), so the counted shape is emitted
    /// unconditionally — no generated <c>HasCountedCollections</c> test. The call is made on the
    /// concrete reader type, never through a token-reader interface (spec §3.4.3: the ban is enforced by
    /// <c>GeneratedCodeConcreteReaderGuardTests</c>, which greps this file for the interface name — so it
    /// may not even be written here in prose). See <see cref="IsScalarElementKind"/> for the element
    /// scope.
    /// </para>
    /// </summary>
    static void EmitCollectionElements(
        StringBuilder s,
        PropertyInfo element,
        string target,
        string op,
        string ind,
        ref int c,
        bool targetIsList
    )
    {
        s.Append(ind);
        s.AppendLine("if (reader.TokenType == TokenType.ArrayStart) {");
        var counted = IsScalarElementKind(element.ElementTypeKind);
        var bodyInd = ind + (counted ? "            " : "        ");
        if (counted)
        {
            // The count and the end decision are the same number (spec §3.1), so one `for` iteration is
            // one element — no end-token test per element. `id` keeps the two loop locals unique across
            // every site in one generated file.
            var id = c++;
            var bulk = BulkIntListApplies(element, op, targetIsList);
            var open = bulk ? "            " : "        ";
            FusedEmit.EmitCollectionCountProbe(s, FusedReaderVar, FusedReaderType, ind, id);
            // The bulk form: one call consumes the whole int array straight into the list's own
            // storage, instead of one `Read()` + one `TryGetInt32()` per element. It declines
            // (false, consuming nothing) whenever the payload is not a flat run of int32
            // encodings — a sequence-mode reader, a truncated array, an int64 or a nested value —
            // and the per-element loop below then runs exactly as it always did.
            if (bulk)
            {
                s.Append(ind);
                s.Append("        if (!__PicoMsgPackBulk.TryReadInt32List(ref reader, ");
                s.Append(target);
                s.Append(", __cn");
                s.Append(id);
                s.AppendLine(")) {");
            }
            FusedEmit.EmitCountedLoopBodyOpen(s, FusedReaderVar, FusedReaderType, ind + open, id);
            var elemInd = ind + open + "    ";
            ReadDeserElem(s, element, target, op, elemInd, ref c);
            s.Append(ind);
            s.Append(open);
            s.AppendLine("}");
            if (bulk)
            {
                s.Append(ind);
                s.AppendLine("        }");
            }
            FusedEmit.EmitCountedCollectionEndRead(
                s,
                FusedReaderVar,
                FusedReaderType,
                ind + "        "
            );
            s.Append(ind);
            s.AppendLine("    } else {");
            s.Append(ind);
            s.AppendLine(
                "        while (reader.Read() && reader.TokenType != TokenType.ArrayEnd) {"
            );
            ReadDeserElem(s, element, target, op, bodyInd, ref c);
            s.Append(ind);
            s.AppendLine("        }");
            s.Append(ind);
            s.AppendLine("    }");
        }
        else
        {
            s.Append(ind);
            s.AppendLine("    while (reader.Read() && reader.TokenType != TokenType.ArrayEnd) {");
            ReadDeserElem(s, element, target, op, bodyInd, ref c);
            s.Append(ind);
            s.AppendLine("    }");
        }
        s.Append(ind);
        s.AppendLine("}");
    }

    static void ReadDeserElem(
        StringBuilder s,
        PropertyInfo p,
        string target,
        string op,
        string ind,
        ref int c
    )
    {
        // Nullable elements accept a nil element before the typed read runs.
        if (
            p.ElementIsNullableValue
            || p.ElementTypeKind is "object" or "dict"
            || (p.ElementIsNullableReference && p.ElementTypeKind != "any")
        )
        {
            s.Append(ind);
            s.AppendLine("if (reader.TokenType == TokenType.Null)");
            s.Append(ind);
            s.Append(target);
            s.Append(op);
            s.AppendLine("(default!);");
            s.Append(ind);
            s.AppendLine("else {");
            ReadDeserElemCore(s, p, target, op, ind + "    ", ref c);
            s.Append(ind);
            s.AppendLine("}");
            return;
        }
        ReadDeserElemCore(s, p, target, op, ind, ref c);
    }

    static void ReadDeserElemCore(
        StringBuilder s,
        PropertyInfo p,
        string target,
        string op,
        string ind,
        ref int c
    )
    {
        switch (p.ElementTypeKind)
        {
            case "string":
                s.Append(ind);
                s.AppendLine(
                    "if (reader.TokenType != TokenType.String) throw new System.FormatException($\"Expected a string element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.AppendLine("(Encoding.UTF8.GetString(reader.GetStringRaw()));");
                break;
            case "int32":
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(__ev");
                s.Append(c++);
                s.AppendLine(");");
                break;
            case "int64":
                s.Append(ind);
                s.Append("if (!reader.TryGetInt64(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a 64-bit integer element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(__ev");
                s.Append(c++);
                s.AppendLine(");");
                break;
            case "int16":
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(checked((short)__ev");
                s.Append(c++);
                s.AppendLine("));");
                break;
            case "uint16":
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(checked((ushort)__ev");
                s.Append(c++);
                s.AppendLine("));");
                break;
            case "sbyte":
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(checked((sbyte)__ev");
                s.Append(c++);
                s.AppendLine("));");
                break;
            case "byte":
                s.Append(ind);
                s.Append("if (!reader.TryGetInt32(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(checked((byte)__ev");
                s.Append(c++);
                s.AppendLine("));");
                break;
            case "uint32":
                s.Append(ind);
                s.Append("if (!reader.TryGetInt64(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected an integer element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(checked((uint)__ev");
                s.Append(c++);
                s.AppendLine("));");
                break;
            case "uint64":
                s.Append(ind);
                s.Append("if (!reader.TryGetUInt64(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a 64-bit unsigned integer element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(__ev");
                s.Append(c++);
                s.AppendLine(");");
                break;
            case "float32":
                s.Append(ind);
                s.Append("if (!reader.TryGetFloat64(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a floating-point element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("((float)__ev");
                s.Append(c++);
                s.AppendLine(");");
                break;
            case "float64":
                s.Append(ind);
                s.Append("if (!reader.TryGetFloat64(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a floating-point element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(__ev");
                s.Append(c++);
                s.AppendLine(");");
                break;
            case "boolean":
                s.Append(ind);
                s.Append("if (!reader.TryGetBool(out var __ev");
                s.Append(c);
                s.AppendLine("))");
                s.Append(ind);
                s.AppendLine(
                    "    throw new System.FormatException($\"Expected a boolean element at offset {reader.BytesConsumed}\");"
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(__ev");
                s.Append(c++);
                s.AppendLine(");");
                break;
            case "decimal":
            case "datetime":
            case "timespan":
            case "dateonly":
            case "timeonly":
            case "guid":
            case "enum":
            case "bytes":
            case "extension":
            {
                // One shared strict scalar decoder for members and elements —
                // a wrong-typed or truncated token raises FormatException here
                // instead of silently yielding default(T).
                var id = c++;
                var ev = $"__sv{id}";
                // Declaration-position name keeps a pending "?" for nullable
                // value-type elements (List<decimal?>, List<DayOfWeek?>); the
                // enum parser needs the underlying type.
                var evType = p.ElementTypeNameAnnotated ?? p.ElementTypeName ?? "object";
                var evEnumType = evType.EndsWith("?", StringComparison.Ordinal)
                    ? evType.Substring(0, evType.Length - 1)
                    : evType;
                s.Append(ind);
                s.Append(evType);
                s.Append(" ");
                s.Append(ev);
                s.AppendLine(" = default!;");
                EmitScalarRead(s, p.ElementTypeKind!, evEnumType, ev, ind, ref c);
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(");
                s.Append(ev);
                s.AppendLine(");");
                break;
            }
            case "object":
            {
                var sn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                    "MsgPackInner",
                    p.ElementTypeName!
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(");
                s.Append(sn);
                s.AppendLine(".Deserialize(ref reader));");
                break;
            }
            // The rebuilt-from-a-temp-list kinds: CollectionKinds.IsExtendedCollection (list/array have their own arms).
            case var __kind when PicoSerDe.Gen.CollectionKinds.IsExtendedCollection(__kind):
            {
                // S8 on the read side: one array level, then the shared conversion turns
                // the temp list into the declared collection before it is added.
                var extInner = p.NestedProperties.Length > 0 ? p.NestedProperties[0] : p;
                var extElem =
                    extInner.ElementTypeNameAnnotated ?? extInner.ElementTypeName ?? "object";
                var lv = c++;
                var vn = $"__nl{lv}";
                var conv = $"__nc{lv}";
                s.Append(ind);
                s.Append("var ");
                s.Append(vn);
                s.Append(" = new List<");
                s.Append(extElem);
                s.AppendLine(">(16);");
                s.Append(ind);
                s.AppendLine("if (reader.TokenType == TokenType.ArrayStart) {");
                s.Append(ind);
                s.AppendLine(
                    "    while (reader.Read() && reader.TokenType != TokenType.ArrayEnd) {"
                );
                ReadDeserElem(s, extInner, vn, ".Add", ind + "        ", ref c);
                s.Append(ind);
                s.AppendLine("    } }");
                s.Append(ind);
                s.Append(p.ElementTypeNameAnnotated ?? p.ElementTypeName ?? "object");
                s.Append(' ');
                s.Append(conv);
                s.AppendLine(" = default!;");
                PicoSerDe.Gen.GenInfrastructure.EmitCollectionFromList(
                    s,
                    p.ElementTypeKind!,
                    vn,
                    conv,
                    extElem,
                    ind
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(");
                s.Append(conv);
                s.AppendLine(");");
                break;
            }
            case "list":
            case "array":
            {
                if (p.NestedProperties.Length == 0)
                {
                    s.Append(ind);
                    s.Append(target);
                    s.Append(op);
                    s.AppendLine("(default!);");
                    break;
                }
                var innerElem = p.NestedProperties[0];
                var lv = c++;
                var vn = $"__nl{lv}";
                var innerListType =
                    innerElem.ElementTypeNameAnnotated
                    ?? innerElem.ElementTypeName
                    ?? innerElem.TypeFullName
                    ?? "object";
                s.Append(ind);
                s.Append("var ");
                s.Append(vn);
                s.Append(" = new List<");
                s.Append(innerListType);
                s.AppendLine(">(16);");
                s.Append(ind);
                s.AppendLine("if (reader.TokenType == TokenType.ArrayStart) {");
                s.Append(ind);
                s.AppendLine(
                    "    while (reader.Read() && reader.TokenType != TokenType.ArrayEnd) {"
                );
                ReadDeserElem(s, innerElem, vn, ".Add", ind + "        ", ref c);
                s.Append(ind);
                s.AppendLine("    } }");
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                if (p.ElementTypeKind == "array")
                {
                    s.Append("(");
                    s.Append(vn);
                    s.AppendLine(".ToArray());");
                }
                else
                {
                    s.Append("(");
                    s.Append(vn);
                    s.AppendLine(");");
                }
                break;
            }
            case "any":
            {
                s.Append(ind);
                s.AppendLine("object? __av = null;");
                EmitMsgPackAnyDeserialize(s, "__av", ind);
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.AppendLine("(__av!);");
                break;
            }
            case "dict":
            {
                var sn = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                    "MsgPackDictInner",
                    p.ElementTypeName!
                );
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.Append("(");
                s.Append(sn);
                s.AppendLine(".Deserialize(ref reader));");
                break;
            }
            default:
                s.Append(ind);
                s.Append(target);
                s.Append(op);
                s.AppendLine("(default!);");
                break;
        }
    }

    /// <summary>
    /// Cross-file class prefix for a polymorphic type's generated serializer and
    /// deserializer: the recursion helper routes nested values through the
    /// discriminator dispatch (abstract bases cannot be instantiated).
    /// </summary>
    static string MsgPackPolyPrefix(TypeInfo type) =>
        PicoSerDe.Gen.GenInfrastructure.UniqueName(type.FullyQualifiedName ?? type.Name);

    static string GenPoly(TypeInfo type, Dictionary<string, TypeInfo> typeMap)
    {
        var dpn = type.DiscriminatorPropertyName ?? "$type";
        // Concrete bases get a synthesized discriminator so a base-typed
        // instance serializes as a valid value (and round-trips).
        var __baseDisc = PicoSerDe.Gen.GenInfrastructure.BaseDiscriminator(type);
        var __cases = __baseDisc is null
            ? type.DerivedTypes
            : type.DerivedTypes.Add(
                new PicoSerDe.Gen.DerivedTypeInfo(type.FullyQualifiedName!, __baseDisc)
            );

        var s = new StringBuilder();
        s.AppendLine("// <auto-generated/>");
        s.AppendLine("#nullable enable");
        s.AppendLine(
            "using System; using System.Buffers; using System.Text; using System.Runtime.CompilerServices;"
        );
        s.AppendLine("using PicoSerDe.Core; using PicoMsgPack;");
        if (!string.IsNullOrEmpty(type.Namespace))
        {
            s.Append("using ");
            s.Append(type.Namespace);
            s.AppendLine(";");
        }
        s.AppendLine();

        // ── Serializer ──
        s.Append("internal static class ");
        s.Append(MsgPackPolyPrefix(type));
        s.AppendLine("MsgPackPolySer {");
        s.Append("    public static void Serialize(IBufferWriter<byte> writer, ");
        s.Append(type.Name);
        s.AppendLine(" value, global::PicoSerDe.Core.SerOptions? options) {");
        s.AppendLine(
            "        var mw = new MsgPackWriter(writer, options: ((global::PicoMsgPack.MsgPackOptions?)options));"
        );
        int c = 0;
        s.AppendLine("        switch (value)");
        s.AppendLine("        {");
        foreach (var dt in __cases)
        {
            if (!typeMap.TryGetValue(dt.FullyQualifiedName, out var dti))
                continue;
            var dtShort = PicoSerDe.Gen.GenInfrastructure.ShortName(dt.FullyQualifiedName);
            s.Append("            case ");
            s.Append(dtShort);
            s.AppendLine(" __v:");
            s.AppendLine("            {");
            // Map count covers only this runtime type's members (+1 discriminator);
            // nullable members skipped under WhenWritingNull decrement it.
            var dtProps = dti.Properties;
            var skips = EmitObjectHeaderWithSkips(
                s,
                dtProps,
                p => $"__v.{p.Name}",
                "                ",
                ref c,
                extraCount: 1
            );
            s.Append("                mw.WriteString(\"");
            s.Append(PicoSerDe.Gen.GenInfrastructure.EscapeCSharpString(dpn));
            s.AppendLine("\");");
            s.Append("                mw.WriteString(\"");
            s.Append(PicoSerDe.Gen.GenInfrastructure.EscapeCSharpString(dt.TypeDiscriminator));
            s.AppendLine("\");");
            foreach (var prop in dtProps)
            {
                var bodyInd = EmitSkipGuardOpen(s, skips, prop, "                ", out var sv);
                s.Append(bodyInd);
                s.Append("mw.WriteString(\"");
                s.Append(PicoSerDe.Gen.GenInfrastructure.EscapeCSharpString(prop.JsonName));
                s.AppendLine("\");");
                WriteSer(s, prop, $"__v.{prop.Name}", bodyInd, ref c);
                EmitSkipGuardClose(s, sv, "                ");
            }
            s.AppendLine("                break;");
            s.AppendLine("            }");
        }
        s.AppendLine("        }");
        // The polymorphic map was written straight into the caller's buffer by the
        // case above, which never closes with WriteEndObject — commit the tail here.
        s.AppendLine("        _ = mw.Buffer;");
        s.AppendLine("    }");
        s.AppendLine("}");
        s.AppendLine();

        // ── Deserializer ──
        s.Append("internal static class ");
        s.Append(MsgPackPolyPrefix(type));
        s.AppendLine("MsgPackPolyDes {");
        s.Append("    public static ");
        s.Append(type.Name);
        s.AppendLine(
            " Deserialize(ReadOnlySpan<byte> data, global::PicoSerDe.Core.SerOptions? options) {"
        );
        s.AppendLine("        var reader = new MsgPackReader(data);");
        s.AppendLine("        reader.Read(); // map start");
        s.AppendLine("        return DeserializeCore(ref reader, options);");
        s.AppendLine("    }");
        s.AppendLine();
        s.Append("    public static ");
        s.Append(type.Name);
        s.AppendLine(
            " DeserializeCore(ref MsgPackReader reader, global::PicoSerDe.Core.SerOptions? options) {"
        );
        // Convention: the caller positioned the reader at the object start.
        s.AppendLine("        reader.Read(); // discriminator key");
        s.AppendLine("        var __discKey = reader.GetStringRaw();");
        s.AppendLine("        reader.Read(); // discriminator value");
        s.AppendLine("        var __discVal = reader.GetStringRaw();");
        s.Append("        if (!MemoryExtensions.SequenceEqual(__discKey, \"");
        s.Append(PicoSerDe.Gen.GenInfrastructure.EscapeCSharpString(dpn));
        s.AppendLine("\"u8))");
        s.Append("            throw new FormatException(\"Expected discriminator '");
        s.Append(PicoSerDe.Gen.GenInfrastructure.EscapeCSharpString(dpn));
        s.AppendLine("'\");");

        for (int i = 0; i < __cases.Length; i++)
        {
            var dt = __cases[i];
            var kw = i == 0 ? "if" : "else if";
            var dtShort = PicoSerDe.Gen.GenInfrastructure.ShortName(dt.FullyQualifiedName);
            if (!typeMap.TryGetValue(dt.FullyQualifiedName, out var dti))
                continue;

            s.Append("        ");
            s.Append(kw);
            s.Append(" (MemoryExtensions.SequenceEqual(__discVal, \"");
            s.Append(PicoSerDe.Gen.GenInfrastructure.EscapeCSharpString(dt.TypeDiscriminator));
            s.AppendLine("\"u8)) {");
            var hasCtor = !dti.CtorParams.IsDefaultOrEmpty && dti.CtorParams.Length > 0;
            if (hasCtor)
            {
                for (int ci = 0; ci < dti.CtorParams.Length; ci++)
                {
                    var cp = dti.CtorParams[ci];
                    s.Append("            ");
                    s.Append(cp.TypeFullNameAnnotated ?? cp.TypeFullName);
                    s.Append(" __cp_");
                    s.Append(ci);
                    s.Append(" = ");
                    s.AppendLine(DefaultLiterals.For(cp.TypeKind, DefaultLiteralRow.CtorTemp));
                }
            }
            else
            {
                s.Append("            var obj = new ");
                s.AppendLine(dtShort);
                s.AppendLine("();");
            }

            s.AppendLine(
                "            while (reader.Read() && reader.TokenType == TokenType.PropertyName) {"
            );
            s.AppendLine("                var __k = reader.GetStringRaw();");
            s.AppendLine("                reader.Read();");
            var first = true;
            for (int pi = 0; pi < dti.Properties.Length; pi++)
            {
                var prop = dti.Properties[pi];
                var kw2 = PicoSerDe.Gen.GenInfrastructure.ChainKeyword(ref first);
                s.Append("                ");
                s.Append(kw2);
                s.Append(" (MemoryExtensions.SequenceEqual(__k, \"");
                s.Append(PicoSerDe.Gen.GenInfrastructure.EscapeCSharpString(prop.JsonName));
                s.AppendLine("\"u8)) {");
                if (PicoSerDe.Gen.GenInfrastructure.IsComplexMember(prop))
                {
                    // Nested object/dict members use the shared property read so
                    // polymorphic output keeps them (previously dropped).
                    var __cmIdx = -1;
                    if (hasCtor)
                    {
                        for (int ci = 0; ci < dti.CtorParams.Length; ci++)
                            if (
                                string.Equals(
                                    dti.CtorParams[ci].Name,
                                    prop.Name,
                                    StringComparison.OrdinalIgnoreCase
                                )
                            )
                            {
                                __cmIdx = ci;
                                break;
                            }
                    }
                    var __cmTarget = __cmIdx >= 0 ? $"__cp_{__cmIdx}" : $"obj.{prop.Name}";
                    if (prop.TypeKind == "object")
                    {
                        // The property-level object read relies on the outer
                        // __isMap flag; the poly loop has none, so use the
                        // generated inner helper (it detects map/array itself).
                        var __cmHelper = PicoSerDe.Gen.GenInfrastructure.InnerClassName(
                            "MsgPackInner",
                            prop.TypeFullName!
                        );
                        s.Append("                    ");
                        if (prop.IsNullable)
                        {
                            s.Append("if (reader.TokenType == TokenType.Null) ");
                            s.Append(__cmTarget);
                            s.AppendLine(" = null;");
                            s.Append("                    else ");
                        }
                        else
                        {
                            s.Append("if (reader.TokenType != TokenType.Null) ");
                        }
                        s.Append(__cmTarget);
                        s.Append(" = ");
                        s.Append(__cmHelper);
                        s.AppendLine(".Deserialize(ref reader);");
                    }
                    else
                    {
                        WriteDeser(
                            s,
                            prop,
                            __cmIdx >= 0 ? $"__cp_{__cmIdx}" : "obj",
                            "                    ",
                            ref c,
                            ctorAssign: __cmIdx >= 0
                        );
                    }
                    s.AppendLine("                }");
                    continue;
                }
                // Shared property read: scalars, collections and nested objects
                // (the poly branch previously used a scalar-only read that
                // produced `default` for collections).
                var matchIdx = -1;
                if (hasCtor)
                {
                    for (int ci = 0; ci < dti.CtorParams.Length; ci++)
                        if (
                            string.Equals(
                                dti.CtorParams[ci].Name,
                                prop.Name,
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                        {
                            matchIdx = ci;
                            break;
                        }
                    if (matchIdx < 0)
                    {
                        s.AppendLine("                }");
                        continue;
                    }
                }
                WriteDeser(
                    s,
                    prop,
                    matchIdx >= 0 ? $"__cp_{matchIdx}" : "obj",
                    "                    ",
                    ref c,
                    ctorAssign: matchIdx >= 0
                );
                s.AppendLine("                }");
            }
            s.AppendLine("            }");

            if (hasCtor)
            {
                s.Append("            return new ");
                s.Append(dtShort);
                s.Append("(");
                for (int ci = 0; ci < dti.CtorParams.Length; ci++)
                {
                    if (ci > 0)
                        s.Append(", ");
                    s.Append("__cp_");
                    s.Append(ci);
                }
                s.AppendLine(");");
            }
            else
                s.AppendLine("            return obj;");

            s.AppendLine("        }");
        }

        s.AppendLine(
            "        throw new FormatException($\"Unknown discriminator: {Encoding.UTF8.GetString(__discVal)}\");"
        );
        s.AppendLine("    } }");
        s.AppendLine();

        var typeRef = string.IsNullOrEmpty(type.Namespace)
            ? type.Name
            : $"{type.Namespace}.{type.Name}";
        s.Append("file static class ");
        s.Append(type.Name);
        s.AppendLine("SerDeRegistration {");
        s.AppendLine("    [ModuleInitializer]");
        s.AppendLine("    internal static void Register() {");
        s.Append("        MsgPackSerializer.Register<");
        s.Append(typeRef);
        s.AppendLine(">(");
        s.Append("            ");
        s.Append(MsgPackPolyPrefix(type));
        s.AppendLine("MsgPackPolySer.Serialize,");
        s.Append("            ");
        s.Append(MsgPackPolyPrefix(type));
        s.AppendLine("MsgPackPolyDes.Deserialize);");
        s.AppendLine("    }");
        s.AppendLine("}");

        return s.ToString();
    }
}
