using System.ComponentModel;
using System.Reflection;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Aspects;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Noggog;

namespace SkyrimPatcherMcp.Engine;

/// <summary>One record the patch should carry, with optional per-field source selection.</summary>
public sealed class PatchRecordSpec
{
    [Description("Record type, e.g. 'weapon', 'npc'. See list_record_types.")]
    public required string RecordType { get; set; }

    [Description("The record: a FormKey like '012EB7:Skyrim.esm' or an exact editor ID.")]
    public required string Record { get; set; }

    [Description(
        "Optional field selections: field name (as shown by diff_record) -> plugin to take the value from, " +
        "e.g. {\"Name\": \"Mod A.esp\", \"Keywords\": \"Mod B.esp\"}. Omit to simply forward the winning " +
        "override unchanged (useful to re-assert a loser… not needed for the current winner).")]
    public Dictionary<string, string>? Fields { get; set; }
}

public sealed record AppliedField(string Field, string SourcePlugin, string ResultingValue);

/// <summary>One record plus the explicit edits to apply to it.</summary>
public sealed class FieldEditSpec
{
    [Description("Record type, e.g. 'armor'. See list_record_types.")]
    public required string RecordType { get; set; }

    [Description("The record: a FormKey like '012EB7:Skyrim.esm' or an exact editor ID.")]
    public required string Record { get; set; }

    [Description(
        "Explicit field assignments: field name (as shown by read_record) -> new value as text. " +
        "Supported: strings, names, numbers (hex with 0x), bools, enums/flags ('ArmorHeavy' or " +
        "'Flag1, Flag2'), form links (give a FormKey; 'null' clears), and 'null' for nullable fields. " +
        "Example: {\"Value\": \"350\", \"Name\": \"Forsworn Raider Helm\"}.")]
    public Dictionary<string, string>? Set { get; set; }

    [Description("Keywords to add (editor IDs or FormKeys). Already-present keywords are skipped.")]
    public string[]? AddKeywords { get; set; }

    [Description("Keywords to remove (editor IDs or FormKeys). Not-present keywords produce a warning, not an error.")]
    public string[]? RemoveKeywords { get; set; }
}

public sealed record EditedRecordPlan(
    string RecordType,
    string FormKey,
    string? EditorId,
    string BasedOnWinner,
    bool RequiresSensitiveWriteOptIn,
    IReadOnlyList<AppliedField> SetFields,
    IReadOnlyList<string> AddedKeywords,
    IReadOnlyList<string> RemovedKeywords,
    IReadOnlyList<string> Warnings);

public sealed record PatchedRecordPlan(
    string RecordType,
    string FormKey,
    string? EditorId,
    string BasedOnWinner,
    bool RequiresSensitiveWriteOptIn,
    IReadOnlyList<AppliedField> AppliedFields);

public sealed record AdaptedRecordPlan(
    string RecordType,
    string TargetFormKey,
    string? TargetEditorId,
    bool RequiresSensitiveWriteOptIn,
    string SourceFormKey,
    string? SourceEditorId,
    string SourcePlugin,
    IReadOnlyList<AppliedField> CopiedFields,
    IReadOnlyList<string> AddedKeywords);

/// <summary>
/// Builds an in-memory patch mod from record specs. Pure construction — file I/O,
/// dry-run handling, and backups live in the tool layer.
///
/// Per record: the winning override is pulled into the patch as-is, then each selected
/// field is copied from its chosen source plugin via that record type's Loqui
/// translation mask (single-field DeepCopyIn). The result is the standard "merge the
/// winners" conflict-resolution patch xEdit users build by hand.
/// </summary>
public static class PatchBuilder
{
    /// <summary>Header author stamped on every patch — the provenance marker update mode verifies.</summary>
    public const string PatchAuthor = "SkyrimPatcherMcp";

    /// <summary>
    /// Author markers accepted as "ours" — includes the pre-rename stamp so patches
    /// created while this server was named SkyrimModdingMcp remain updatable.
    /// </summary>
    public static readonly string[] AcceptedAuthors = [PatchAuthor, "SkyrimModdingMcp"];

    public static bool IsOurs(string? headerAuthor) =>
        headerAuthor is not null && AcceptedAuthors.Contains(headerAuthor, StringComparer.Ordinal);

    public static List<PatchedRecordPlan> Build(
        LoadedLoadOrder loadOrder,
        IReadOnlyList<PatchRecordSpec> specs,
        SkyrimMod mod,
        IReadOnlySet<string>? allowSensitiveWritesFor = null)
    {
        var plan = new List<PatchedRecordPlan>();

        foreach (var spec in specs)
        {
            var kind = RecordTypeRegistry.Resolve(spec.RecordType);
            kind.EnsureWritable("create_patch", allowSensitiveWritesFor);
            var chain = RecordResolver.FindChain(loadOrder, kind, spec.Record);

            var winner = chain[^1];
            var target = kind.GetOrAddAsOverride(mod, winner.Record, allowSensitiveWritesFor);

            var applied = new List<AppliedField>();

            if (spec.Fields is { Count: > 0 })
            {
                // Group by source plugin so each source needs only one masked copy.
                foreach (var bySource in spec.Fields.GroupBy(
                             f => f.Value, StringComparer.OrdinalIgnoreCase))
                {
                    var source = chain.LastOrDefault(c =>
                        c.Plugin.Equals(bySource.Key, StringComparison.OrdinalIgnoreCase));

                    if (source.Record is null)
                    {
                        throw new ArgumentException(
                            $"Plugin '{bySource.Key}' is not in the override chain of {spec.Record}. " +
                            $"Chain: {string.Join(" -> ", chain.Select(c => c.Plugin))}");
                    }

                    var fields = bySource.Select(f => f.Key).ToArray();
                    var mask = BuildTranslationMask(kind, fields);
                    kind.DeepCopyIn(target, source.Record, mask, allowSensitiveWritesFor);

                    foreach (var field in fields)
                    {
                        applied.Add(new AppliedField(
                            field, source.Plugin, RenderField(kind, target, field)));
                    }
                }
            }

            plan.Add(new PatchedRecordPlan(
                kind.Name,
                target.FormKey.ToString(),
                target.EditorID,
                winner.Plugin,
                kind.RequiresSensitiveWriteOptIn,
                applied));
        }

        return plan;
    }

    /// <summary>
    /// Builds an "adaptation" patch: overrides each target record and pulls selected
    /// fields and/or keywords from a DIFFERENT reference record of the same type.
    /// This is how a brand-new item gets integrated into a keyword-driven modpack:
    /// the reference's winning override already carries the final distributed tags
    /// (Synthesis/KID outputs are just plugins late in the load order), and we copy
    /// that integrated state onto the new record.
    ///
    /// Keywords are MERGED additively (target keeps its own, gains the reference's)
    /// rather than replaced — pass Keywords as a regular field instead to replace.
    /// </summary>
    public static List<AdaptedRecordPlan> BuildAdaptation(
        LoadedLoadOrder loadOrder,
        RecordKind kind,
        string sourceRecord,
        IReadOnlyList<string> targetRecords,
        IReadOnlyList<string>? fields,
        bool mergeKeywords,
        SkyrimMod mod,
        IReadOnlySet<string>? allowSensitiveWritesFor = null)
    {
        kind.EnsureWritable("adapt_record", allowSensitiveWritesFor);

        // The reference's WINNING override = its final integrated state.
        var sourceChain = RecordResolver.FindChain(loadOrder, kind, sourceRecord);
        var source = sourceChain[^1];

        var plan = new List<AdaptedRecordPlan>();

        foreach (var targetId in targetRecords)
        {
            var targetChain = RecordResolver.FindChain(loadOrder, kind, targetId);
            var winner = targetChain[^1];

            if (winner.Record.FormKey == source.Record.FormKey)
            {
                throw new ArgumentException(
                    $"Target '{targetId}' resolves to the same record as the source — nothing to adapt.");
            }

            var target = kind.GetOrAddAsOverride(mod, winner.Record, allowSensitiveWritesFor);

            var copied = new List<AppliedField>();
            if (fields is { Count: > 0 })
            {
                var mask = BuildTranslationMask(kind, fields);
                kind.DeepCopyIn(target, source.Record, mask, allowSensitiveWritesFor);

                foreach (var field in fields)
                {
                    copied.Add(new AppliedField(field, source.Plugin, RenderField(kind, target, field)));
                }
            }

            var addedKeywords = mergeKeywords
                ? MergeKeywords(target, source.Record)
                : new List<string>();

            plan.Add(new AdaptedRecordPlan(
                kind.Name,
                target.FormKey.ToString(),
                target.EditorID,
                kind.RequiresSensitiveWriteOptIn,
                source.Record.FormKey.ToString(),
                source.Record.EditorID,
                source.Plugin,
                copied,
                addedKeywords));
        }

        return plan;
    }

    /// <summary>
    /// Builds an explicit-edit patch: each record's winning override is forwarded, then
    /// fields are SET to given values (parsed from text) and keywords added/removed by name.
    /// This is the 'type into the xEdit cell' capability — no reference record involved.
    /// </summary>
    public static List<EditedRecordPlan> BuildEdits(
        LoadedLoadOrder loadOrder,
        IReadOnlyList<FieldEditSpec> specs,
        SkyrimMod mod,
        IReadOnlySet<string>? allowSensitiveWritesFor = null)
    {
        var keywordKind = RecordTypeRegistry.Resolve("Keyword");
        var plan = new List<EditedRecordPlan>();

        foreach (var spec in specs)
        {
            var hasWork = spec.Set is { Count: > 0 } ||
                          spec.AddKeywords is { Length: > 0 } ||
                          spec.RemoveKeywords is { Length: > 0 };
            if (!hasWork)
            {
                throw new ArgumentException(
                    $"Edit for '{spec.Record}' has no Set values and no keyword changes — nothing to do.");
            }

            var kind = RecordTypeRegistry.Resolve(spec.RecordType);
            kind.EnsureWritable("set_record_fields", allowSensitiveWritesFor);
            var chain = RecordResolver.FindChain(loadOrder, kind, spec.Record);
            var winner = chain[^1];
            var target = kind.GetOrAddAsOverride(mod, winner.Record, allowSensitiveWritesFor);

            var setFields = new List<AppliedField>();
            var warnings = new List<string>();

            if (spec.Set is { Count: > 0 })
            {
                foreach (var (field, value) in spec.Set)
                {
                    ApplyValue(kind, target, field, value);
                    setFields.Add(new AppliedField(field, "explicit", RenderField(kind, target, field)));
                }
            }

            var added = new List<string>();
            foreach (var id in spec.AddKeywords ?? Array.Empty<string>())
            {
                var key = ResolveKeyword(loadOrder, keywordKind, id);
                if (AddKeyword(target, key)) added.Add($"{id} ({key})");
                else warnings.Add($"keyword '{id}' already present — add skipped");
            }

            var removed = new List<string>();
            foreach (var id in spec.RemoveKeywords ?? Array.Empty<string>())
            {
                var key = ResolveKeyword(loadOrder, keywordKind, id);
                if (RemoveKeyword(target, key)) removed.Add($"{id} ({key})");
                else warnings.Add($"keyword '{id}' not present — remove skipped");
            }

            plan.Add(new EditedRecordPlan(
                kind.Name,
                target.FormKey.ToString(),
                target.EditorID,
                winner.Plugin,
                kind.RequiresSensitiveWriteOptIn,
                setFields,
                added,
                removed,
                warnings));
        }

        return plan;
    }

    /// <summary>Parses a text value into the property's type and assigns it.</summary>
    private static void ApplyValue(RecordKind kind, IMajorRecord target, string field, string raw)
    {
        var property = FindProperty(target.GetType(), field)
            ?? throw new ToolInputException("field_not_settable",
                $"'{field}' is not a field of {kind.Name}. Use read_record to see field names.");

        // Get-only properties: form links are mutated in place via SetTo/SetToNull.
        if (!property.CanWrite)
        {
            var current = property.GetValue(target);
            var setTo = current?.GetType().GetMethod("SetTo", [typeof(FormKey)]);
            if (current is not null && setTo is not null)
            {
                if (raw.Length == 0 || raw.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    var setToNull = current.GetType().GetMethod("SetToNull", Type.EmptyTypes)
                        ?? throw new ToolInputException("field_not_settable",
                            $"'{field}' cannot be cleared on {kind.Name}.");
                    setToNull.Invoke(current, null);
                    return;
                }

                if (!FormKey.TryFactory(raw, out var linkKey))
                {
                    throw new ToolInputException("bad_formkey",
                        $"'{field}' is a form link — give a FormKey like '012EB7:Skyrim.esm' (or 'null' to clear).");
                }

                setTo.Invoke(current, [linkKey]);
                return;
            }

            throw new ToolInputException("field_not_settable",
                $"'{field}' on {kind.Name} is a structured/read-only field this tool can't set from text. " +
                "Use adapt_record or create_patch to copy it from another record instead.");
        }

        var underlying = Nullable.GetUnderlyingType(property.PropertyType);
        var valueType = underlying ?? property.PropertyType;

        object? converted;
        if (raw.Equals("null", StringComparison.OrdinalIgnoreCase) &&
            (underlying is not null || !property.PropertyType.IsValueType))
        {
            converted = null;
        }
        else if (valueType == typeof(string))
        {
            converted = raw;
        }
        else if (valueType.IsEnum)
        {
            converted = Enum.Parse(valueType, raw, ignoreCase: true);
        }
        else if (valueType == typeof(bool))
        {
            converted = bool.Parse(raw);
        }
        else if (valueType.IsPrimitive || valueType == typeof(decimal))
        {
            converted = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? Convert.ChangeType(Convert.ToUInt64(raw[2..], 16), valueType)
                : Convert.ChangeType(raw, valueType, System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            // Types with an implicit conversion from string (e.g. translated name strings).
            var fromString = valueType.GetMethod("op_Implicit", [typeof(string)]);
            converted = fromString is not null
                ? fromString.Invoke(null, [raw])
                : throw new ToolInputException("field_not_settable",
                    $"'{field}' has type {valueType.Name}, which this tool can't set from text. " +
                    "Use adapt_record or create_patch to copy it from another record instead.");
        }

        property.SetValue(target, converted);
    }

    private static System.Reflection.PropertyInfo? FindProperty(Type type, string field)
    {
        return type.GetProperty(field, BindingFlags.Public | BindingFlags.Instance)
            ?? type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(p => p.Name.Equals(field, StringComparison.OrdinalIgnoreCase));
    }

    private static FormKey ResolveKeyword(LoadedLoadOrder loadOrder, RecordKind keywordKind, string id)
    {
        if (FormKey.TryFactory(id, out var key)) return key;
        return RecordResolver.FindChain(loadOrder, keywordKind, id)[0].Record.FormKey;
    }

    private static bool AddKeyword(IMajorRecord target, FormKey key)
    {
        if (target is not IKeyworded<IKeywordGetter> keyworded)
        {
            throw new ArgumentException($"{target.GetType().Name} records do not carry keywords.");
        }

        if (keyworded.Keywords?.Any(k => k.FormKey == key) == true) return false;

        keyworded.Keywords ??= new ExtendedList<IFormLinkGetter<IKeywordGetter>>();
        keyworded.Keywords.Add(new FormLink<IKeywordGetter>(key));
        return true;
    }

    private static bool RemoveKeyword(IMajorRecord target, FormKey key)
    {
        if (target is not IKeyworded<IKeywordGetter> keyworded)
        {
            throw new ArgumentException($"{target.GetType().Name} records do not carry keywords.");
        }

        var list = keyworded.Keywords;
        if (list is null) return false;

        var removedAny = false;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].FormKey == key)
            {
                list.RemoveAt(i);
                removedAny = true;
            }
        }

        return removedAny;
    }

    /// <summary>Adds the source's keywords to the target without removing any. Returns the added FormKeys.</summary>
    private static List<string> MergeKeywords(IMajorRecord target, IMajorRecordGetter source)
    {
        if (target is not IKeyworded<IKeywordGetter> keywordedTarget ||
            source is not IKeywordedGetter<IKeywordGetter> keywordedSource)
        {
            throw new ArgumentException(
                $"{target.GetType().Name} records do not carry keywords — set mergeKeywords=false.");
        }

        var existing = new HashSet<FormKey>(
            keywordedTarget.Keywords?.Select(k => k.FormKey) ?? Enumerable.Empty<FormKey>());

        var added = new List<string>();
        foreach (var keyword in keywordedSource.Keywords ?? Enumerable.Empty<IFormLinkGetter<IKeywordGetter>>())
        {
            if (!existing.Add(keyword.FormKey)) continue;

            keywordedTarget.Keywords ??= new ExtendedList<IFormLinkGetter<IKeywordGetter>>();
            keywordedTarget.Keywords.Add(new FormLink<IKeywordGetter>(keyword.FormKey));
            added.Add(keyword.FormKey.ToString());
        }

        return added;
    }

    /// <summary>
    /// Builds a translation mask with everything off except the requested fields.
    /// Mask members are public fields: plain bools for simple values, nested mask
    /// types (with an implicit bool conversion) for structured values.
    /// </summary>
    internal static object BuildTranslationMask(RecordKind kind, IReadOnlyList<string> fields)
    {
        var maskType = kind.TranslationMaskType;
        // System.Activator spelled out: Mutagen.Bethesda.Skyrim.Activator (the ACTI record) shadows it.
        var mask = System.Activator.CreateInstance(maskType, args: [false, true])
            ?? throw new InvalidOperationException($"Could not create {maskType.Name}.");

        foreach (var field in fields)
        {
            var member = maskType.GetField(field, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new ArgumentException(
                    $"'{field}' is not a copyable field for {kind.Name}. Copyable fields: " +
                    string.Join(", ", maskType
                        .GetFields(BindingFlags.Public | BindingFlags.Instance)
                        .Select(f => f.Name)
                        .OrderBy(n => n, StringComparer.Ordinal)));

            member.SetValue(mask, MaskMemberOn(member.FieldType, field, kind));
        }

        return mask;
    }

    /// <summary>
    /// Produces the "copy this whole field" value for a translation-mask member, based on its
    /// actual type. Scalar and FormLink-list members are plain <see cref="bool"/>. Structured
    /// sub-records are <c>MaskItem&lt;bool, TSub.TranslationMask?&gt;</c> (Noggog), whose only
    /// constructor is <c>(TItem overall, TMask? specific)</c> — there is NO <c>(bool, bool)</c>
    /// ctor, so the previous <c>Activator.CreateInstance(type, [true, true])</c> threw
    /// MissingMethodException for every structured field (BodyTemplate, ObjectBounds, Model, …).
    /// Setting Overall = true (with a null specific sub-mask) copies the entire sub-record, which
    /// is exactly what wholesale field copy means.
    /// </summary>
    private static object MaskMemberOn(Type memberType, string field, RecordKind kind)
    {
        if (memberType == typeof(bool)) return true;

        // Structured sub-records are MaskItem<bool, TSub.TranslationMask?> (Loqui). That type lives
        // in an assembly we don't reference by symbol, so match it by its generic name and build it
        // reflectively: ctor (TItem overall, TMask? specific), with overall=true / specific=null.
        if (memberType.IsGenericType &&
            memberType.GetGenericTypeDefinition().Name == "MaskItem`2")
        {
            var ctor = memberType.GetConstructors().First(c =>
            {
                var ps = c.GetParameters();
                return ps.Length == 2 && ps[0].ParameterType == typeof(bool);
            });
            return ctor.Invoke(new object?[] { true, null });
        }

        // Some masks expose the nested TranslationMask directly with a generated implicit (bool) op.
        var implicitOp = memberType.GetMethod(
            "op_Implicit", BindingFlags.Public | BindingFlags.Static, types: [typeof(bool)]);
        if (implicitOp is not null)
        {
            return implicitOp.Invoke(null, [true])
                ?? throw new InvalidOperationException(
                    $"Implicit mask conversion for '{field}' on {kind.Name} returned null.");
        }

        throw new ToolInputException("field_not_copyable",
            $"'{field}' maps to mask member type {memberType.Name} on {kind.Name}, which this server " +
            "can't enable for copying yet.");
    }

    private static string RenderField(RecordKind kind, IMajorRecord target, string field)
    {
        try
        {
            var property = kind.GetterInterface.GetInterfaces().Prepend(kind.GetterInterface)
                .Select(t => t.GetProperty(field, BindingFlags.Public | BindingFlags.Instance))
                .FirstOrDefault(p => p is not null);

            return property is null ? "<not inspectable>" : RecordDiffer.RenderValue(property.GetValue(target));
        }
        catch
        {
            return "<not inspectable>";
        }
    }
}
