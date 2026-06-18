using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Mutagen.Bethesda.Plugins;
using SkyrimPatcherMcp.Engine;
using SkyrimPatcherMcp.Mo2;

namespace SkyrimPatcherMcp.Tools;

[McpServerToolType]
public static class ConflictTools
{
    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web); // compact output — saves agent tokens

    [McpServerTool(Name = "list_record_types")]
    [Description("Lists supported record types, aliases, and whether each type requires allowSensitiveWritesFor for patch-writing tools.")]
    public static string ListRecordTypes() => ToolGuard.Run("list_record_types", () =>
    {
        return JsonSerializer.Serialize(new
        {
            recordTypes = RecordTypeRegistry.All.Select(k => new
            {
                name = k.Name,
                aliases = k.Aliases,
                requiresSensitiveWriteOptIn = k.RequiresSensitiveWriteOptIn,
            }),
        }, Json);
    });

    [McpServerTool(Name = "get_conflicts")]
    [Description(
        "Finds record-level conflicts for one record type across the whole load order: records that " +
        "more than one plugin defines or overrides. The last override in load order wins in-game. " +
        "Note: this reports override CHAINS, including overrides that are identical to the original " +
        "(harmless ITMs) — use diff_record on a specific record to see what actually changes. Read-only.")]
    public static string GetConflicts(
        [Description("Record type to scan, e.g. 'weapon', 'armor', 'npc', 'leveledItem'. See list_record_types.")]
        string recordType,
        [Description(ToolText.Mo2Root)]
        string? mo2Root = null,
        [Description(ToolText.Profile)]
        string? profile = null,
        [Description("Only show conflicts that involve this plugin (file name, e.g. 'Lux Via.esp').")]
        string? plugin = null,
        [Description("Only show conflicts whose editor ID contains this text (case-insensitive).")]
        string? editorIdFilter = null,
        [Description("Skip this many conflicts (paging).")]
        int offset = 0,
        [Description("Maximum conflicts to return. 0 = no limit.")]
        int limit = 100,
        [Description(ToolText.Reload)]
        bool reload = false) => ToolGuard.Run("get_conflicts", () =>
    {
        var kind = RecordTypeRegistry.Resolve(recordType);
        var paths = Mo2Paths.Discover(LoadOrderTools.ResolveRoot(mo2Root));
        var loadOrder = LoadOrderCache.Get(paths, profile, reload);

        // FormKey -> every plugin that defines or overrides it, in load order.
        var occurrences = new Dictionary<FormKey, List<(string Plugin, string? EditorId)>>();

        foreach (var loaded in loadOrder.Plugins)
        {
            foreach (var record in kind.Records(loaded.Mod))
            {
                if (!occurrences.TryGetValue(record.FormKey, out var list))
                {
                    list = [];
                    occurrences[record.FormKey] = list;
                }

                list.Add((loaded.Entry.FileName, record.EditorID));
            }
        }

        IEnumerable<KeyValuePair<FormKey, List<(string Plugin, string? EditorId)>>> conflicts =
            occurrences.Where(kv => kv.Value.Count > 1);

        if (!string.IsNullOrEmpty(plugin))
        {
            conflicts = conflicts.Where(kv => kv.Value.Any(
                o => o.Plugin.Equals(plugin, StringComparison.OrdinalIgnoreCase)));
        }

        if (!string.IsNullOrEmpty(editorIdFilter))
        {
            conflicts = conflicts.Where(kv => kv.Value.Any(
                o => o.EditorId?.Contains(editorIdFilter, StringComparison.OrdinalIgnoreCase) == true));
        }

        var matched = conflicts
            .OrderByDescending(kv => kv.Value.Count)
            .ThenBy(kv => kv.Key.ToString(), StringComparer.Ordinal)
            .ToList();

        var page = limit > 0
            ? matched.Skip(offset).Take(limit).ToList()
            : matched.Skip(offset).ToList();

        return JsonSerializer.Serialize(new
        {
            profile = loadOrder.ProfileName,
            recordType = kind.Name,
            pluginsScanned = loadOrder.Plugins.Count,
            pluginLoadErrors = loadOrder.LoadErrors.Count,
            loadErrorSample = loadOrder.LoadErrors.Take(10),
            totalRecords = occurrences.Count,
            conflictingRecords = matched.Count,
            returned = page.Count,
            offset,
            conflicts = page.Select(kv => new
            {
                formKey = kv.Key.ToString(),
                editorId = kv.Value.LastOrDefault(o => o.EditorId is not null).EditorId,
                definedIn = kv.Key.ModKey.FileName.ToString(),
                overrideChain = kv.Value.Select(o => o.Plugin),
                winner = kv.Value[^1].Plugin,
                overrideCount = kv.Value.Count,
            }),
        }, Json);
    });
}
