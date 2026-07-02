using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using SkyrimPatcherMcp.Engine;
using SkyrimPatcherMcp.Mo2;

namespace SkyrimPatcherMcp.Tools;

/// <summary>
/// Advanced leveled-list (LVLI / LVLN) tooling. read_leveled_list decodes and flattens the
/// nested structure generic read_record can't; audit_leveled_lists finds the breakages behind
/// silent loot bugs; create_leveled_list and remove_from_leveled_lists are the write tools that
/// build a new list or subtract an item from existing ones. add_to_leveled_lists (the additive
/// distribution tool) lives in DistributionTools and pairs with these.
/// </summary>
[McpServerToolType]
public static class LeveledListTools
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ------------------------------------------------------------------
    // read_leveled_list
    // ------------------------------------------------------------------

    [McpServerTool(Name = "read_leveled_list")]
    [Description(
        "Decodes a leveled list (LVLI or LVLN) into its real structure — ChanceNone %, flags, and each " +
        "entry's reference (resolved to editor ID/name), level and count — instead of the opaque field blob " +
        "read_record gives. Crucially, with flatten=true it recursively expands nested sublists down to the " +
        "concrete leaf items/NPCs that can actually appear ('what can this BanditLootWeapon list really " +
        "drop?'), tracking the lowest level each leaf shows up at and detecting circular nesting. Identify " +
        "the list by FormKey or exact editor ID; listType is auto-detected if omitted. Reads the winning " +
        "(final in-game) version. Read-only.")]
    public static string ReadLeveledList(
        [Description("The leveled list: a FormKey ('01D4E9:Skyrim.esm') or exact editor ID.")]
        string list,
        [Description("'LeveledItem' or 'LeveledNpc'. Omit to auto-detect (tries LeveledItem, then LeveledNpc).")]
        string? listType = null,
        [Description("If true, recursively expand nested sublists to the concrete leaf records that can appear.")]
        bool flatten = false,
        [Description("Cap on the number of flattened leaves returned (paging guard for huge trees). Default 500.")]
        int flattenLimit = 500,
        [Description(ToolText.Mo2Root)]
        string? mo2Root = null,
        [Description(ToolText.Profile)]
        string? profile = null,
        [Description(ToolText.Reload)]
        bool reload = false) => ToolGuard.Run("read_leveled_list", () =>
    {
        var paths = Mo2Paths.Discover(LoadOrderTools.ResolveRoot(mo2Root));
        var loadOrder = LoadOrderCache.Get(paths, profile, reload);

        var (kind, chain) = ResolveList(loadOrder, list, listType);
        var winner = chain[^1].Record;
        var view = LeveledListEngine.Decode(
            loadOrder, winner, winner.FormKey.ModKey.FileName.ToString(), chain[^1].Plugin, chain.Count);

        object? flattened = null;
        if (flatten)
        {
            var leaves = LeveledListEngine.Flatten(loadOrder, winner);
            flattened = new
            {
                totalLeaves = leaves.Count,
                returned = Math.Min(leaves.Count, Math.Max(0, flattenLimit)),
                leaves = leaves.Take(Math.Max(0, flattenLimit)).Select(l => new
                {
                    formKey = l.Item.FormKey,
                    editorId = l.Item.EditorId,
                    name = l.Item.Name,
                    minLevel = l.MinLevel,
                    path = l.Path,
                }),
            };
        }

        return JsonSerializer.Serialize(new
        {
            profile = loadOrder.ProfileName,
            listType = view.ListType,
            formKey = view.FormKey,
            editorId = view.EditorId,
            definedIn = view.DefinedIn,
            winningPlugin = view.WinningPlugin,
            overrideCount = view.OverrideCount,
            chanceNonePercent = view.ChanceNonePercent,
            flags = view.Flags,
            global = view.Global is null ? null : new { formKey = view.Global.FormKey, editorId = view.Global.EditorId },
            entryCount = view.EntryCount,
            entries = view.Entries.Select(e => new
            {
                formKey = e.Reference.FormKey,
                editorId = e.Reference.EditorId,
                name = e.Reference.Name,
                level = e.Level,
                count = e.Count,
                isSublist = e.IsSublist,
                hasExtraData = e.HasExtraData,
            }),
            flattened,
        }, Json);
    });

    // ------------------------------------------------------------------
    // audit_leveled_lists
    // ------------------------------------------------------------------

    [McpServerTool(Name = "audit_leveled_lists")]
    [Description(
        "Scans the winning version of every leveled list in the load order for the breakages that cause " +
        "silent loot/spawn bugs: EMPTY lists (nothing can drop), NULL or DANGLING entry references (an " +
        "entry points at a record that no longer resolves — usually a deleted/disabled master), CIRCULAR " +
        "sublist nesting (a list that references itself), and nesting DEEPER than maxDepth. Returns each " +
        "finding with the list, its winning plugin, and the issue. Read-only.")]
    public static string AuditLeveledLists(
        [Description("Flag sublist nesting deeper than this as 'deep_nesting'. Default 10.")]
        int maxDepth = 10,
        [Description("Only return one issue kind: empty, null_reference, dangling_reference, circular_nesting, deep_nesting, unreadable.")]
        string? issue = null,
        [Description(ToolText.Mo2Root)]
        string? mo2Root = null,
        [Description(ToolText.Profile)]
        string? profile = null,
        [Description("Skip this many findings (paging).")]
        int offset = 0,
        [Description("Maximum findings to return. 0 = no limit.")]
        int limit = 100,
        [Description(ToolText.Reload)]
        bool reload = false) => ToolGuard.Run("audit_leveled_lists", () =>
    {
        if (maxDepth < 1)
        {
            throw new ToolInputException("invalid_input", "maxDepth must be at least 1.");
        }

        var paths = Mo2Paths.Discover(LoadOrderTools.ResolveRoot(mo2Root));
        var loadOrder = LoadOrderCache.Get(paths, profile, reload);

        var findings = LeveledListEngine.Audit(loadOrder, maxDepth);
        if (!string.IsNullOrWhiteSpace(issue))
        {
            findings = findings.Where(f => f.Issue.Equals(issue, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var page = limit > 0 ? findings.Skip(offset).Take(limit).ToList() : findings.Skip(offset).ToList();

        return JsonSerializer.Serialize(new
        {
            profile = loadOrder.ProfileName,
            maxDepth,
            issueFilter = issue,
            totalFindings = findings.Count,
            countsByIssue = findings.GroupBy(f => f.Issue).ToDictionary(g => g.Key, g => g.Count()),
            returned = page.Count,
            offset,
            findings = page.Select(f => new
            {
                listType = f.ListType,
                formKey = f.FormKey,
                editorId = f.EditorId,
                winningPlugin = f.WinningPlugin,
                issue = f.Issue,
                detail = f.Detail,
            }),
        }, Json);
    });

    // ------------------------------------------------------------------
    // remove_from_leveled_lists
    // ------------------------------------------------------------------

    [McpServerTool(Name = "remove_from_leveled_lists")]
    [Description(
        "The inverse of add_to_leveled_lists: stops an item/NPC from being distributed by REMOVING its " +
        "entries from leveled lists. For each affected list the winning override is forwarded into the patch " +
        "and every entry referencing the item is dropped (other entries untouched). By default scans both " +
        "LeveledItem and LeveledNpc lists across the load order; pass 'lists' to limit to named lists. Same " +
        "safety model as create_patch: dry-run by default, staging folder only, existing plugins never " +
        "touched; the patch loads LATE to win. Balance note: removing a drop is a judgment call — confirm via the dry-run.")]
    public static string RemoveFromLeveledLists(
        [Description("File name for the new patch, e.g. 'SMCP_RemoveDaedricFromLoot.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("The item/NPC to remove from lists: a FormKey or exact editor ID (any record type).")]
        string item,
        [Description("Limit removal to these leveled lists (FormKeys or editor IDs). Omit to scan every list.")]
        string[] lists = null!, // non-nullable => clean MCP array schema; null-safe below (see adapt_record's fields note)
        [Description(ToolText.DryRun)]
        bool dryRun = true,
        [Description(ToolText.UpdateExisting)]
        bool updateExisting = false,
        [Description(ToolText.Mo2Root)]
        string? mo2Root = null,
        [Description(ToolText.Profile)]
        string? profile = null,
        [Description(ToolText.OverwriteExisting)]
        bool overwriteExisting = false,
        [Description(ToolText.Reload)]
        bool reload = false) => PatchTools.RunWrite("remove_from_leveled_lists", () =>
    {
        var patchTarget = PatchTools.PreparePatch(patchName, mo2Root, profile, reload, updateExisting);
        var loadOrder = patchTarget.LoadOrder;
        var itemKey = RecipeEngine.ResolveAnyFormKey(loadOrder, item);
        var mod = patchTarget.BaseMod;

        // Candidate lists: explicit set, or every winning leveled list of both kinds.
        var candidates = new List<(RecordKind Kind, string Plugin, IMajorRecordGetter Record)>();
        if (lists is { Length: > 0 })
        {
            foreach (var id in lists)
            {
                var (kind, chain) = ResolveList(loadOrder, id, null);
                candidates.Add((kind, chain[^1].Plugin, chain[^1].Record));
            }
        }
        else
        {
            foreach (var kindName in new[] { LeveledListEngine.ItemKind, LeveledListEngine.NpcKind })
            {
                var kind = RecordTypeRegistry.Resolve(kindName);
                foreach (var (plugin, winner) in LeveledListEngine.Winners(loadOrder, kind))
                {
                    candidates.Add((kind, plugin, winner));
                }
            }
        }

        var plan = new List<object>();
        var listsTouched = 0;
        var entriesRemoved = 0;

        foreach (var (kind, plugin, winner) in candidates)
        {
            if (!ListReferences(winner, itemKey)) continue;

            var removed = RemoveEntries(kind, mod, winner, itemKey);
            if (removed == 0) continue; // already removed by a prior pass of this patch (idempotent)

            listsTouched++;
            entriesRemoved += removed;
            plan.Add(new
            {
                listType = kind.Name,
                listFormKey = winner.FormKey.ToString(),
                listEditorId = winner.EditorID,
                listWinningPlugin = plugin,
                entriesRemoved = removed,
            });
        }

        var staging = PatchTools.WritePatch(patchTarget, patchName, dryRun, overwriteExisting);

        return JsonSerializer.Serialize(new
        {
            dryRun,
            staging.Written,
            staging.OutputPath,
            staging.BackupPath,
            patchName,
            mode = PatchTools.Mode(patchTarget),
            profile = loadOrder.ProfileName,
            item = new { formKey = itemKey.ToString() },
            scope = lists is { Length: > 0 } ? "explicit lists" : "all leveled lists",
            listsTouched,
            entriesRemoved,
            results = plan,
            userReview = dryRun ? new
            {
                instruction = "Show this preview to the user before writing: removing an item from these lists " +
                              "changes loot/spawn balance and should be confirmed.",
            } : null,
            masterWarnings = staging.Warnings,
            nextSteps = staging.Written && !patchTarget.IsUpdate
                ? "Install the staged .esp in MO2 and place it LATE (after anything else editing these lists), then verify in xEdit."
                : PatchTools.NextSteps(staging.Written, patchTarget),
        }, Json);
    });

    // ------------------------------------------------------------------
    // create_leveled_list
    // ------------------------------------------------------------------

    [McpServerTool(Name = "create_leveled_list")]
    [Description(
        "Builds a BRAND-NEW leveled list (LVLI or LVLN) from scratch in a patch — the list the new item then " +
        "gets distributed through, or a custom sublist. Set its entries (each a reference + level + count), " +
        "ChanceNone %, and flags; optionally model it on an existing list with mirrorList (copies that " +
        "list's flags, ChanceNone, and entries, then appends yours). The new list is DEFINED by the patch, " +
        "so its FormKey is returned for you to reference elsewhere (add_to_leveled_lists, a SPID rule, an " +
        "outfit, etc.). Same safety model: dry-run by default, staging folder only. Balance note: the entry set, " +
        "levels and flags are judgment calls — confirm via the dry-run.")]
    public static string CreateLeveledList(
        [Description("File name for the new patch, e.g. 'SMCP_LootList.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("Editor ID for the new list, e.g. 'LItemMyModWeapons'. Convention: prefix LItem*/LChar*.")]
        string editorId,
        [Description("'LeveledItem' (items/loot) or 'LeveledNpc' (NPC/encounter spawns). Default LeveledItem.")]
        string listType = "LeveledItem",
        [Description("The entries to put in the list. May be empty if mirrorList supplies them.")]
        LeveledEntrySpec[] entries = null!, // non-nullable => clean MCP array schema; null-safe below
        [Description("Flag names to set: CalculateFromAllLevelsLessThanOrEqualPlayer, CalculateForEachItemInCount, " +
                     "UseAll, SpecialLoot (UseAll/SpecialLoot are LeveledItem-only). Omit for none.")]
        string[] flags = null!, // non-nullable => clean MCP array schema; null-safe below
        [Description("Chance (0-100) that the list yields NOTHING when rolled. Default 0.")]
        int chanceNone = 0,
        [Description("Optional Global (FormKey or editor ID) that overrides ChanceNone at runtime.")]
        string? global = null,
        [Description("Model the new list on this existing list of the SAME type: copies its flags, ChanceNone, and entries first, then appends your entries.")]
        string? mirrorList = null,
        [Description(ToolText.DryRun)]
        bool dryRun = true,
        [Description(ToolText.UpdateExisting)]
        bool updateExisting = false,
        [Description(ToolText.Mo2Root)]
        string? mo2Root = null,
        [Description(ToolText.Profile)]
        string? profile = null,
        [Description(ToolText.OverwriteExisting)]
        bool overwriteExisting = false,
        [Description(ToolText.Reload)]
        bool reload = false) => PatchTools.RunWrite("create_leveled_list", () =>
    {
        var kind = RecordTypeRegistry.Resolve(listType);
        if (kind.Name is not (LeveledListEngine.ItemKind or LeveledListEngine.NpcKind))
        {
            throw new ToolInputException("invalid_input", "listType must be 'LeveledItem' or 'LeveledNpc'.");
        }

        if (chanceNone is < 0 or > 100)
        {
            throw new ToolInputException("invalid_input", "chanceNone must be between 0 and 100.");
        }

        entries ??= Array.Empty<LeveledEntrySpec>();
        if (entries.Length == 0 && mirrorList is null)
        {
            throw new ToolInputException("invalid_input", "Provide entries, a mirrorList, or both — an empty list distributes nothing.");
        }

        if (string.IsNullOrWhiteSpace(editorId))
        {
            throw new ToolInputException("invalid_input", "editorId is required for a new leveled list.");
        }

        foreach (var e in entries)
        {
            if (e.Level is < 1 or > short.MaxValue || e.Count is < 1 or > short.MaxValue)
            {
                throw new ToolInputException("invalid_input", "Each entry's level and count must be between 1 and 32767.");
            }
        }

        var patchTarget = PatchTools.PreparePatch(patchName, mo2Root, profile, reload, updateExisting);
        var loadOrder = patchTarget.LoadOrder;
        var mod = patchTarget.BaseMod;

        // Guard against silently duplicating a list when this create call is re-run in update mode:
        // the previous patch (loaded as the base) already carries a list with this editor ID, and a
        // second create would append a duplicate under a fresh FormKey. A brand-new patch has an empty
        // base, and adding a DISTINCT new list to an existing patch uses a different editorId — neither trips this.
        var duplicateList = kind.Name == LeveledListEngine.ItemKind
            ? mod.LeveledItems.Any(r => string.Equals(r.EditorID, editorId, StringComparison.OrdinalIgnoreCase))
            : mod.LeveledNpcs.Any(r => string.Equals(r.EditorID, editorId, StringComparison.OrdinalIgnoreCase));
        if (duplicateList)
        {
            throw new ToolInputException("duplicate_editor_id",
                $"This patch already contains a {kind.Name} with editor ID '{editorId}'. Re-running " +
                "create_leveled_list would add a DUPLICATE list under a new FormKey. Pick a different " +
                "editorId, or edit the existing list with add_to_leveled_lists / remove_from_leveled_lists.");
        }

        var flagBits = ParseFlags(kind.Name, flags);
        var globalKey = global is null ? (FormKey?)null : RecipeEngine.ResolveAnyFormKey(loadOrder, global);

        var built = new List<object>();
        FormKey newKey;

        if (kind.Name == LeveledListEngine.ItemKind)
        {
            var record = new LeveledItem(mod.GetNextFormKey(), SkyrimRelease.SkyrimSE)
            {
                EditorID = editorId,
                ChanceNone = new Percent(chanceNone / 100.0),
                Flags = (LeveledItem.Flag)flagBits,
                Entries = new ExtendedList<LeveledItemEntry>(),
            };
            if (globalKey is { } gk) record.Global.SetTo(gk);

            if (mirrorList is not null)
            {
                var refList = (ILeveledItemGetter)ResolveList(loadOrder, mirrorList, LeveledListEngine.ItemKind).Chain[^1].Record;
                record.ChanceNone = refList.ChanceNone;
                record.Flags = refList.Flags;
                foreach (var e in refList.Entries ?? Enumerable.Empty<ILeveledItemEntryGetter>())
                {
                    built.Add(AddItemEntry(record, e.Data?.Reference.FormKey ?? FormKey.Null, e.Data?.Level ?? 1, e.Data?.Count ?? 1, loadOrder));
                }
            }

            foreach (var e in entries)
            {
                built.Add(AddItemEntry(record, RecipeEngine.ResolveAnyFormKey(loadOrder, e.Reference), e.Level, e.Count, loadOrder));
            }

            mod.LeveledItems.Add(record);
            newKey = record.FormKey;
        }
        else
        {
            var record = new LeveledNpc(mod.GetNextFormKey(), SkyrimRelease.SkyrimSE)
            {
                EditorID = editorId,
                ChanceNone = new Percent(chanceNone / 100.0),
                Flags = (LeveledNpc.Flag)flagBits,
                Entries = new ExtendedList<LeveledNpcEntry>(),
            };
            if (globalKey is { } gk) record.Global.SetTo(gk);

            if (mirrorList is not null)
            {
                var refList = (ILeveledNpcGetter)ResolveList(loadOrder, mirrorList, LeveledListEngine.NpcKind).Chain[^1].Record;
                record.ChanceNone = refList.ChanceNone;
                record.Flags = refList.Flags;
                foreach (var e in refList.Entries ?? Enumerable.Empty<ILeveledNpcEntryGetter>())
                {
                    built.Add(AddNpcEntry(record, e.Data?.Reference.FormKey ?? FormKey.Null, e.Data?.Level ?? 1, e.Data?.Count ?? 1, loadOrder));
                }
            }

            foreach (var e in entries)
            {
                built.Add(AddNpcEntry(record, RecipeEngine.ResolveAnyFormKey(loadOrder, e.Reference), e.Level, e.Count, loadOrder));
            }

            mod.LeveledNpcs.Add(record);
            newKey = record.FormKey;
        }

        var staging = PatchTools.WritePatch(patchTarget, patchName, dryRun, overwriteExisting);

        return JsonSerializer.Serialize(new
        {
            dryRun,
            staging.Written,
            staging.OutputPath,
            staging.BackupPath,
            patchName,
            mode = PatchTools.Mode(patchTarget),
            profile = loadOrder.ProfileName,
            created = new
            {
                listType = kind.Name,
                formKey = newKey.ToString(),
                editorId,
                chanceNonePercent = chanceNone,
                flags = ParseFlags(kind.Name, flags) == 0 ? Array.Empty<string>() : (flags ?? Array.Empty<string>()),
                global = globalKey?.ToString(),
                entryCount = built.Count,
                entries = built,
            },
            userReview = dryRun ? new
            {
                instruction = "Show this preview to the user before writing: the entry set, levels, and flags " +
                              "of a new list are balance decisions to confirm.",
            } : null,
            masterWarnings = staging.Warnings,
            nextSteps = staging.Written
                ? $"List created with FormKey {newKey}. Reference it where you distribute the item " +
                  "(add_to_leveled_lists with this list, a SPID rule, an outfit, etc.), then verify in xEdit."
                : "Preview only — re-run with dryRun=false to write the file.",
        }, Json);
    });

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    /// <summary>Resolves a leveled list by identifier, of the given kind or auto-detecting LVLI then LVLN.</summary>
    private static (RecordKind Kind, List<(string Plugin, IMajorRecordGetter Record)> Chain) ResolveList(
        LoadedLoadOrder loadOrder, string identifier, string? listType)
    {
        if (listType is not null)
        {
            var kind = RecordTypeRegistry.Resolve(listType);
            if (kind.Name is not (LeveledListEngine.ItemKind or LeveledListEngine.NpcKind))
            {
                throw new ToolInputException("invalid_input", $"'{listType}' is not a leveled-list type.");
            }

            return (kind, RecordResolver.FindChain(loadOrder, kind, identifier));
        }

        var itemKind = RecordTypeRegistry.Resolve(LeveledListEngine.ItemKind);
        try
        {
            return (itemKind, RecordResolver.FindChain(loadOrder, itemKind, identifier));
        }
        catch (ToolInputException)
        {
            var npcKind = RecordTypeRegistry.Resolve(LeveledListEngine.NpcKind);
            return (npcKind, RecordResolver.FindChain(loadOrder, npcKind, identifier));
        }
    }

    private static bool ListReferences(IMajorRecordGetter list, FormKey itemKey) => list switch
    {
        ILeveledItemGetter li => li.Entries?.Any(e => e.Data?.Reference.FormKey == itemKey) == true,
        ILeveledNpcGetter ln => ln.Entries?.Any(e => e.Data?.Reference.FormKey == itemKey) == true,
        _ => false,
    };

    private static int RemoveEntries(RecordKind kind, SkyrimMod mod, IMajorRecordGetter winner, FormKey itemKey)
    {
        var overrideRecord = kind.GetOrAddAsOverride(mod, winner);
        switch (overrideRecord)
        {
            case LeveledItem li:
                return li.Entries?.RemoveAll(e => e.Data?.Reference.FormKey == itemKey) ?? 0;
            case LeveledNpc ln:
                return ln.Entries?.RemoveAll(e => e.Data?.Reference.FormKey == itemKey) ?? 0;
            default:
                return 0;
        }
    }

    private static object AddItemEntry(LeveledItem list, FormKey reference, int level, int count, LoadedLoadOrder lo)
    {
        var entry = new LeveledItemEntry { Data = new LeveledItemEntryData { Level = (short)level, Count = (short)count } };
        entry.Data!.Reference.SetTo(reference);
        (list.Entries ??= new ExtendedList<LeveledItemEntry>()).Add(entry);
        return EntrySummary(reference, level, count, lo);
    }

    private static object AddNpcEntry(LeveledNpc list, FormKey reference, int level, int count, LoadedLoadOrder lo)
    {
        var entry = new LeveledNpcEntry { Data = new LeveledNpcEntryData { Level = (short)level, Count = (short)count } };
        entry.Data!.Reference.SetTo(reference);
        (list.Entries ??= new ExtendedList<LeveledNpcEntry>()).Add(entry);
        return EntrySummary(reference, level, count, lo);
    }

    private static object EntrySummary(FormKey reference, int level, int count, LoadedLoadOrder lo)
    {
        var r = RecipeEngine.Resolve(lo, reference);
        return new { formKey = r.FormKey, editorId = r.EditorId, name = r.Name, level, count };
    }

    /// <summary>Parses flag names into the combined bitfield for the given leveled-list kind.</summary>
    private static int ParseFlags(string kindName, string[]? names)
    {
        if (names is null || names.Length == 0) return 0;

        var enumType = kindName == LeveledListEngine.ItemKind ? typeof(LeveledItem.Flag) : typeof(LeveledNpc.Flag);
        var bits = 0;
        foreach (var name in names)
        {
            if (!Enum.TryParse(enumType, name.Trim(), ignoreCase: true, out var value))
            {
                throw new ToolInputException("invalid_input",
                    $"Unknown {kindName} flag '{name}'. Valid: {string.Join(", ", Enum.GetNames(enumType))}.");
            }

            bits |= Convert.ToInt32(value);
        }

        return bits;
    }
}
