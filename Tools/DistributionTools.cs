using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using SkyrimPatcherMcp.Engine;
using SkyrimPatcherMcp.Mo2;

namespace SkyrimPatcherMcp.Tools;

[McpServerToolType]
public static class DistributionTools
{
    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web); // compact output — saves agent tokens

    /// <summary>Record types where references to items/NPCs typically live.</summary>
    private static readonly string[] DefaultScanTypes =
        ["LeveledItem", "LeveledNpc", "Npc", "Outfit", "Container", "ConstructibleObject", "FormList"];

    [McpServerTool(Name = "find_references")]
    [Description(
        "Reverse lookup: finds the records that REFERENCE a given record — which leveled lists contain an " +
        "item, which NPCs/outfits/containers carry it, which recipes craft it, which form lists include it. " +
        "Answers 'how does this item enter the game world?' — essential before distributing a new item. " +
        "Scans the WINNING version of each potential referencer. Read-only.")]
    public static string FindReferences(
        [Description("The record being referenced: a FormKey ('012EB7:Skyrim.esm') or an exact editor ID (then recordType is required).")]
        string record,
        [Description("Record type of the target — only needed when identifying it by editor ID.")]
        string? recordType = null,
        [Description("Record types to scan for references. Defaults to the usual distribution carriers: LeveledItem, LeveledNpc, Npc, Outfit, Container, ConstructibleObject, FormList.")]
        string[] scanTypes = null!, // non-nullable => clean MCP array schema; null-safe below (see adapt_record's fields note)
        [Description(ToolText.Mo2Root)]
        string? mo2Root = null,
        [Description(ToolText.Profile)]
        string? profile = null,
        [Description("Skip this many results (paging).")]
        int offset = 0,
        [Description("Maximum results to return. 0 = no limit.")]
        int limit = 100,
        [Description(ToolText.Reload)]
        bool reload = false) => ToolGuard.Run("find_references", () =>
    {
        var paths = Mo2Paths.Discover(LoadOrderTools.ResolveRoot(mo2Root));
        var loadOrder = LoadOrderCache.Get(paths, profile, reload);

        FormKey targetKey;
        if (FormKey.TryFactory(record, out var parsed))
        {
            targetKey = parsed;
        }
        else
        {
            if (recordType is null)
            {
                throw new ToolInputException("invalid_input",
                    "When identifying the record by editor ID, recordType is required (or pass a FormKey).");
            }

            var targetKind = RecordTypeRegistry.Resolve(recordType);
            targetKey = RecordResolver.FindChain(loadOrder, targetKind, record)[0].Record.FormKey;
        }

        var kinds = (scanTypes ?? DefaultScanTypes)
            .Select(RecordTypeRegistry.Resolve)
            .DistinctBy(k => k.Name)
            .ToList();

        var references = new List<(string Type, FormKey FormKey, string? EditorId, string? Name, string Winner)>();

        foreach (var kind in kinds)
        {
            foreach (var (plugin, winner) in Winners(loadOrder, kind))
            {
                bool referencesTarget;
                try
                {
                    referencesTarget = winner.EnumerateFormLinks().Any(l => l.FormKey == targetKey);
                }
                catch
                {
                    continue; // malformed record — skip, don't kill the scan
                }

                if (referencesTarget)
                {
                    references.Add((kind.Name, winner.FormKey, winner.EditorID,
                        RecordTools.GetName(winner), plugin));
                }
            }
        }

        var ordered = references
            .OrderBy(r => r.Type, StringComparer.Ordinal)
            .ThenBy(r => r.EditorId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var page = limit > 0
            ? ordered.Skip(offset).Take(limit).ToList()
            : ordered.Skip(offset).ToList();

        return JsonSerializer.Serialize(new
        {
            profile = loadOrder.ProfileName,
            target = targetKey.ToString(),
            scannedTypes = kinds.Select(k => k.Name),
            totalReferences = ordered.Count,
            countsByType = ordered.GroupBy(r => r.Type)
                .ToDictionary(g => g.Key, g => g.Count()),
            returned = page.Count,
            offset,
            references = page.Select(r => new
            {
                type = r.Type,
                formKey = r.FormKey.ToString(),
                editorId = r.EditorId,
                name = r.Name,
                winningPlugin = r.Winner,
            }),
        }, Json);
    });

    [McpServerTool(Name = "add_to_leveled_lists")]
    [Description(
        "Makes an item actually appear in the game world by adding it to leveled lists (the standard " +
        "distribution mechanism for loot and NPC equipment). Two modes: pass 'lists' to name the leveled " +
        "lists explicitly (with one level/count), OR pass 'mirrorItem' to copy a comparable item's " +
        "placements — the new item is added to every list containing the mirror item, at the same " +
        "level/count. Additions are additive (existing entries untouched); lists already containing the " +
        "item are skipped. Same safety model as create_patch: dry-run by default, staging folder only. " +
        "Balance note: which lists/levels/counts is a judgment call — confirm via the dry-run unless the user named them.")]
    public static string AddToLeveledLists(
        [Description("File name for the new patch, e.g. 'SMCP_HelmetDistribution.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("Record type of the item being distributed, e.g. 'armor', 'weapon'.")]
        string itemRecordType,
        [Description("The item to distribute: FormKey or exact editor ID.")]
        string item,
        [Description("Explicit leveled lists to add the item to (FormKeys or editor IDs). Mutually exclusive with mirrorItem.")]
        string[] lists = null!, // non-nullable => clean MCP array schema; null-safe below (see adapt_record's fields note)
        [Description("A comparable item whose leveled-list placements should be mirrored (same record type as the item). Mutually exclusive with lists.")]
        string? mirrorItem = null,
        [Description("Minimum player level for the entry (used in explicit-lists mode; mirror mode copies the mirror's levels). Default 1.")]
        int level = 1,
        [Description("Item count for the entry (explicit-lists mode; mirror mode copies the mirror's counts). Default 1.")]
        int count = 1,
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
        bool reload = false) => PatchTools.RunWrite("add_to_leveled_lists", () =>
    {
        if ((lists is null or { Length: 0 }) == (mirrorItem is null))
        {
            throw new ToolInputException("invalid_input", "Provide exactly one of 'lists' or 'mirrorItem'.");
        }

        if (level is < 1 or > short.MaxValue || count is < 1 or > short.MaxValue)
        {
            throw new ToolInputException("invalid_input", "level and count must be between 1 and 32767.");
        }

        var itemKind = RecordTypeRegistry.Resolve(itemRecordType);
        var llKind = RecordTypeRegistry.Resolve("LeveledItem");
        var patchTarget = PatchTools.PreparePatch(patchName, mo2Root, profile, reload, updateExisting);
        var loadOrder = patchTarget.LoadOrder;

        var itemChain = RecordResolver.FindChain(loadOrder, itemKind, item);
        var itemKey = itemChain[0].Record.FormKey;

        // Targets: (winning list getter, its plugin, placements to add).
        var targets = new List<(ILeveledItemGetter List, string Plugin, List<(short Level, short Count)> Placements)>();

        if (mirrorItem is not null)
        {
            var mirrorKey = RecordResolver.FindChain(loadOrder, itemKind, mirrorItem)[0].Record.FormKey;
            if (mirrorKey == itemKey)
            {
                throw new ToolInputException("invalid_input", "mirrorItem resolves to the same record as item.");
            }

            foreach (var (plugin, winner) in Winners(loadOrder, llKind))
            {
                var list = (ILeveledItemGetter)winner;
                var placements = list.Entries?
                    .Where(e => e.Data?.Reference.FormKey == mirrorKey)
                    .Select(e => (e.Data!.Level, e.Data!.Count))
                    .ToList();

                if (placements is { Count: > 0 })
                {
                    targets.Add((list, plugin, placements));
                }
            }

            if (targets.Count == 0)
            {
                throw new ToolInputException("record_not_found",
                    $"Mirror item '{mirrorItem}' does not appear in any leveled list — " +
                    "pick a different reference or use explicit 'lists'.");
            }
        }
        else
        {
            foreach (var id in lists!)
            {
                var chain = RecordResolver.FindChain(loadOrder, llKind, id);
                targets.Add(((ILeveledItemGetter)chain[^1].Record, chain[^1].Plugin,
                    new List<(short, short)> { ((short)level, (short)count) }));
            }
        }

        var mod = patchTarget.BaseMod;
        var plan = new List<object>();

        foreach (var (list, plugin, placements) in targets)
        {
            if (list.Entries?.Any(e => e.Data?.Reference.FormKey == itemKey) == true)
            {
                plan.Add(new
                {
                    listFormKey = list.FormKey.ToString(),
                    listEditorId = list.EditorID,
                    action = "skipped — list already contains the item",
                });
                continue;
            }

            var target = (LeveledItem)llKind.GetOrAddAsOverride(mod, list);

            // Update-mode idempotency: a previous version of this patch may already carry the entry.
            if (target.Entries?.Any(e => e.Data?.Reference.FormKey == itemKey) == true)
            {
                plan.Add(new
                {
                    listFormKey = list.FormKey.ToString(),
                    listEditorId = list.EditorID,
                    action = "skipped — this patch already adds the item to this list",
                });
                continue;
            }

            foreach (var (lvl, cnt) in placements)
            {
                var entry = new LeveledItemEntry
                {
                    Data = new LeveledItemEntryData { Level = lvl, Count = cnt },
                };
                entry.Data!.Reference.SetTo(itemKey);
                (target.Entries ??= new ExtendedList<LeveledItemEntry>()).Add(entry);
            }

            plan.Add(new
            {
                listFormKey = list.FormKey.ToString(),
                listEditorId = list.EditorID,
                listWinningPlugin = plugin,
                action = "added",
                placements = placements.Select(p => new { level = p.Level, count = p.Count }),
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
            profile = loadOrder.ProfileName,
            item = new { formKey = itemKey.ToString(), editorId = itemChain[^1].Record.EditorID },
            mode = mirrorItem is not null ? $"mirror of '{mirrorItem}'" : "explicit lists",
            listsTouched = plan.Count,
            results = plan,
            userReview = dryRun ? new
            {
                instruction = "Show this preview to the user before writing: which lists the item enters " +
                              "and at what level/count is a balance decision they should approve.",
            } : null,
            masterWarnings = staging.Warnings,
            nextSteps = PatchTools.NextSteps(staging.Written, patchTarget),
        }, Json);
    });

    /// <summary>The winning (last-override) version of every record of one type, in arbitrary order.</summary>
    private static IEnumerable<(string Plugin, IMajorRecordGetter Record)> Winners(
        LoadedLoadOrder loadOrder, RecordKind kind)
    {
        var winners = new Dictionary<FormKey, (string Plugin, IMajorRecordGetter Record)>();

        foreach (var loaded in loadOrder.Plugins)
        {
            foreach (var record in kind.Records(loaded.Mod))
            {
                winners[record.FormKey] = (loaded.Entry.FileName, record);
            }
        }

        return winners.Values;
    }
}
