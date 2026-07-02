using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using SkyrimPatcherMcp.Engine;

namespace SkyrimPatcherMcp.Tools;

[McpServerToolType]
public static class PlacementTools
{
    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web); // compact output — saves agent tokens

    /// <summary>Record header flag: Initially Disabled (placed references never spawn).</summary>
    private const int InitiallyDisabledFlag = 0x800;

    [McpServerTool(Name = "disable_plugin_placements")]
    [Description(
        "Neutralizes a plugin's hand-placed spawns WITHOUT removing the plugin — the way to 'patch out' a " +
        "spawn mod that other patches depend on as a master (it must stay in the load order, but its " +
        "placements never appear). For every placed NPC and/or placed object ORIGINATING in the given " +
        "plugin, the patch overrides the WINNING version of the placement (respecting any existing patches " +
        "that touch it) and sets the Initially Disabled flag. The plugin, its records, and its master role " +
        "all remain intact. The resulting patch should be placed LATE in the load order — after anything " +
        "else that overrides those placements. Dry-run by default, staging folder only.")]
    public static string DisablePluginPlacements(
        [Description("File name for the new patch, e.g. 'SMCP_HPE_Disabled.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("The plugin whose placements should be disabled (file name, e.g. 'Hand Placed Enemies - Light.esp').")]
        string plugin,
        [Description("What to disable: 'npc' (placed NPCs/enemies — usual choice), 'object' (placed items/statics), or 'all'. Default 'npc'.")]
        string placementTypes = "npc",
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
        bool reload = false) => PatchTools.RunWrite("disable_plugin_placements", () =>
    {
        var doNpcs = placementTypes.Equals("npc", StringComparison.OrdinalIgnoreCase) ||
                     placementTypes.Equals("all", StringComparison.OrdinalIgnoreCase);
        var doObjects = placementTypes.Equals("object", StringComparison.OrdinalIgnoreCase) ||
                        placementTypes.Equals("all", StringComparison.OrdinalIgnoreCase);

        if (!doNpcs && !doObjects)
        {
            throw new ToolInputException("invalid_input",
                $"Unknown placementTypes '{placementTypes}'. Use 'npc', 'object', or 'all'.");
        }

        var patchTarget = PatchTools.PreparePatch(patchName, mo2Root, profile, reload, updateExisting);
        var loadOrder = patchTarget.LoadOrder;

        var source = loadOrder.Plugins.FirstOrDefault(p =>
                p.Entry.FileName.Equals(plugin, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolInputException("plugin_not_found",
                $"'{plugin}' is not an enabled, loadable plugin in the load order.");

        var sourceKey = source.Mod.ModKey;
        var linkCache = loadOrder.LinkCache;
        var mod = patchTarget.BaseMod;

        object? npcResult = null;
        object? objectResult = null;

        if (doNpcs)
        {
            var (disabled, already, unresolved, samples) =
                Process<IPlacedNpc, IPlacedNpcGetter>(
                    source.Mod, sourceKey, linkCache, mod, g => g.Base.FormKey);

            npcResult = new { disabled, alreadyDisabled = already, unresolved, samples };
        }

        if (doObjects)
        {
            var (disabled, already, unresolved, samples) =
                Process<IPlacedObject, IPlacedObjectGetter>(
                    source.Mod, sourceKey, linkCache, mod, g => g.Base.FormKey);

            objectResult = new { disabled, alreadyDisabled = already, unresolved, samples };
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
            sourcePlugin = source.Entry.FileName,
            npcPlacements = npcResult,
            objectPlacements = objectResult,
            userReview = dryRun ? new
            {
                instruction = "Show the user the counts and samples and confirm scope before writing — " +
                              "especially whether placed OBJECTS should be included (usually not; items " +
                              "and markers other patches expect may vanish).",
            } : null,
            masterWarnings = staging.Warnings,
            nextSteps = staging.Written && !patchTarget.IsUpdate
                ? "Install the staged .esp as a new mod in MO2 and place it LATE in the load order " +
                  "(after anything else overriding these placements), then verify a few placements in xEdit."
                : PatchTools.NextSteps(staging.Written, patchTarget),
        }, Json);
    });

    private static (int Disabled, int Already, int Unresolved, List<object> Samples)
        Process<TMajor, TMajorGetter>(
            ISkyrimModGetter sourceMod,
            ModKey sourceKey,
            ILinkCache<ISkyrimMod, ISkyrimModGetter> linkCache,
            SkyrimMod patchMod,
            Func<TMajorGetter, FormKey> baseSelector)
        where TMajor : class, IMajorRecord, TMajorGetter
        where TMajorGetter : class, IMajorRecordGetter
    {
        var disabled = 0;
        var already = 0;
        var unresolved = 0;
        var samples = new List<object>();
        var seen = new HashSet<FormKey>();

        foreach (var record in sourceMod.EnumerateMajorRecords<TMajorGetter>())
        {
            // Only placements ORIGINATING in the source plugin — overrides it makes of
            // other plugins' placements are content that exists without it.
            if (record.FormKey.ModKey != sourceKey || !seen.Add(record.FormKey)) continue;

            // Winning context, so existing patches' edits are preserved in our override.
            var context = linkCache
                .ResolveAllContexts<TMajor, TMajorGetter>(record.FormKey)
                .FirstOrDefault();

            if (context is null)
            {
                unresolved++;
                continue;
            }

            if ((context.Record.MajorRecordFlagsRaw & InitiallyDisabledFlag) != 0)
            {
                already++;
                continue;
            }

            var overrideRecord = context.GetOrAddAsOverride(patchMod);

            // Update-mode idempotency: a previous version of this patch may already disable it.
            if ((overrideRecord.MajorRecordFlagsRaw & InitiallyDisabledFlag) != 0)
            {
                already++;
                continue;
            }

            overrideRecord.MajorRecordFlagsRaw |= InitiallyDisabledFlag;
            disabled++;

            if (samples.Count < 25)
            {
                var baseKey = baseSelector(record);
                linkCache.TryResolve<IMajorRecordGetter>(baseKey, out var baseRecord);
                samples.Add(new
                {
                    placement = record.FormKey.ToString(),
                    baseRecord = baseKey.ToString(),
                    baseEditorId = baseRecord?.EditorID,
                });
            }
        }

        return (disabled, already, unresolved, samples);
    }
}
