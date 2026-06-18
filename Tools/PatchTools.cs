using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using SkyrimPatcherMcp.Engine;
using SkyrimPatcherMcp.Mo2;

namespace SkyrimPatcherMcp.Tools;

/// <summary>Everything a write tool needs to know about where its patch comes from and goes.</summary>
internal sealed record PatchTarget(
    Mo2Paths Paths,
    LoadedLoadOrder LoadOrder,
    SkyrimMod BaseMod,
    bool IsUpdate,
    string? ExistingPath,
    bool BasedOnInstalled);

[McpServerToolType]
public static class PatchTools
{
    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web); // compact output — saves agent tokens

    // Write tools mutate shared state — the LoadOrderCache and the in-memory base SkyrimMod —
    // and are not reentrant. Running several in one parallel batch raced that state and surfaced
    // as a TargetInvocationException (Bug 3). Funnel every write tool through one process-wide gate
    // so concurrent calls serialize instead of corrupting each other. Correctness over throughput:
    // patch builds are short and infrequent, so a single coarse lock is the right trade.
    private static readonly object WriteGate = new();

    /// <summary>Runs a write-tool body under <see cref="ToolGuard"/> and the shared write gate.</summary>
    internal static string RunWrite(string tool, Func<string> body) =>
        ToolGuard.Run(tool, () =>
        {
            lock (WriteGate)
            {
                return body();
            }
        });

    /// <summary>
    /// Every patch file name written by this server starts with this prefix so users can
    /// instantly tell which .esps were machine-generated. The prefix is auto-prepended when
    /// the caller omits it.
    /// </summary>
    internal const string PatchPrefix = "SMCP_";

    // Windows reserved device names — invalid as the first segment of any file name.
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    [McpServerTool(Name = "create_patch")]
    [Description(
        "Creates a conflict-resolution patch plugin (.esp). For each requested record, the winning " +
        "override is forwarded into the patch, then selected fields are replaced with values from other " +
        "plugins in the chain ('damage from A, keywords from B') — use diff_record first to see fields and " +
        "sources. SAFETY: dry-run by default (nothing written until dryRun=false); output goes to a staging " +
        "folder, NEVER into mods/ — the live load order and existing plugins are never touched; existing " +
        "staged files are backed up before overwrite. Install the result manually in MO2 to use it. " +
        "Balance note: confirm any field selection that was your judgment call (not the user's) via the dry-run.")]
    public static string CreatePatch(
        [Description("File name for the new patch, e.g. 'SMCP_ConflictPatch.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("Records to include, each with optional per-field source selections.")]
        PatchRecordSpec[] records,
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
        bool reload = false,
        [Description("Record types allowed for high-blast-radius support-record writes, e.g. ['VoiceType'] or ['VTYP']. Only listed sensitive types are write-enabled.")]
        string[] allowSensitiveWritesFor = null!) => RunWrite("create_patch", () =>
    {
        if (records.Length == 0)
        {
            throw new ToolInputException("invalid_input", "No records given — nothing to patch.");
        }

        var sensitiveWriteTypes = SensitiveWriteTypes(allowSensitiveWritesFor);
        var target = PreparePatch(patchName, mo2Root, profile, reload, updateExisting);
        var plan = PatchBuilder.Build(target.LoadOrder, records, target.BaseMod, sensitiveWriteTypes);
        var staging = WritePatch(target, patchName, dryRun, overwriteExisting);
        var sensitiveRecords = plan.Where(r => r.RequiresSensitiveWriteOptIn).ToList();

        return JsonSerializer.Serialize(new
        {
            dryRun,
            staging.Written,
            staging.OutputPath,
            staging.BackupPath,
            patchName,
            mode = Mode(target),
            profile = target.LoadOrder.ProfileName,
            recordCount = plan.Count,
            records = plan.Select(r => new
            {
                recordType = r.RecordType,
                formKey = r.FormKey,
                editorId = r.EditorId,
                basedOnWinner = r.BasedOnWinner,
                requiresSensitiveWriteOptIn = r.RequiresSensitiveWriteOptIn,
                appliedFields = r.AppliedFields.Select(f => new
                {
                    field = f.Field,
                    sourcePlugin = f.SourcePlugin,
                    resultingValue = f.ResultingValue,
                }),
            }),
            userReview = dryRun ? new
            {
                instruction = "Show this preview to the user and confirm every item below before writing. " +
                               "Flag any selection that was your judgment call rather than their explicit request.",
                items = sensitiveRecords.Select(SensitiveForwardReviewItem)
                    .Concat(plan.SelectMany(r => r.AppliedFields.Select(f =>
                        $"{r.EditorId ?? r.FormKey}: {f.Field} <- {f.SourcePlugin} = {Truncate(f.ResultingValue)}"))),
            } : null,
            sensitiveWritesAllowedFor = sensitiveWriteTypes,
            sensitiveRecordTypesTouched = sensitiveRecords.Select(r => r.RecordType).Distinct(),
            masterWarnings = staging.Warnings,
            nextSteps = NextSteps(staging.Written, target),
        }, Json);
    });

    [McpServerTool(Name = "adapt_record")]
    [Description(
        "Integrates records into the modpack's ecosystem by copying integrated state from a well-established " +
        "REFERENCE record of the same type onto one or more TARGET records (typically from a newly added mod " +
        "with no conflicts). The reference's winning override is used, which already includes distributed " +
        "tags from Synthesis/KID-style framework outputs late in the load order. Keywords are merged " +
        "additively by default (targets keep their own tags and gain the reference's) — to wholesale-replace " +
        "a field instead, list it in 'fields' (e.g. ['Keywords'] replaces). Use search_records/read_record " +
        "to pick a good reference first. Same safety model as create_patch: dry-run by default, staging " +
        "folder only, never touches existing plugins. Balance note: copying a user-named reference verbatim is fine; " +
        "any deviation you choose (armor class, stats, value, slots) is a judgment call — confirm via the dry-run.")]
    public static string AdaptRecord(
        [Description("File name for the new patch, e.g. 'SMCP_HelmetIntegration.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("Record type of both source and targets, e.g. 'armor'. See list_record_types.")]
        string recordType,
        [Description("The well-integrated reference record: FormKey or exact editor ID. Its WINNING version is read.")]
        string sourceRecord,
        [Description("The records to adapt (the new items): FormKeys or exact editor IDs.")]
        string[] targetRecords,
        // NOTE: typed string[] (non-nullable) with a null-forgiving default rather than string[]?.
        // A nullable 'string[]?' makes the MCP SDK emit a union schema (type ["array","null"]) — or,
        // on some SDK builds, a typeless schema — which the client cannot marshal an argument into, so
        // the call fails as the opaque "An error occurred invoking 'adapt_record'." BEFORE the tool
        // body runs (ToolGuard never sees it). string[]=null! emits the same clean {type:array,
        // items:string} schema as the working 'targetRecords' while staying optional; the body below
        // is already null-safe. (Root cause of the adapt_record fields bug.)
        [Description("Fields to copy wholesale from the reference (replaces the target's value), e.g. ['ObjectEffect', 'Value']. Field names as shown by read_record/diff_record. Omit to merge keywords only.")]
        string[] fields = null!,
        [Description("Additively merge the reference's keywords into each target (default true). The usual way tag-driven frameworks are satisfied.")]
        bool mergeKeywords = true,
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
        bool reload = false,
        [Description("Record types allowed for high-blast-radius support-record writes, e.g. ['VoiceType'] or ['VTYP']. Only listed sensitive types are write-enabled.")]
        string[] allowSensitiveWritesFor = null!) => RunWrite("adapt_record", () =>
    {
        if (targetRecords.Length == 0)
        {
            throw new ToolInputException("invalid_input", "No target records given — nothing to adapt.");
        }

        if (!mergeKeywords && (fields is null || fields.Length == 0))
        {
            throw new ToolInputException("invalid_input",
                "Nothing to do: mergeKeywords is false and no fields were given.");
        }

        var kind = RecordTypeRegistry.Resolve(recordType);
        var sensitiveWriteTypes = SensitiveWriteTypes(allowSensitiveWritesFor);
        var target = PreparePatch(patchName, mo2Root, profile, reload, updateExisting);

        var plan = PatchBuilder.BuildAdaptation(
            target.LoadOrder, kind, sourceRecord, targetRecords, fields, mergeKeywords, target.BaseMod,
            sensitiveWriteTypes);

        var staging = WritePatch(target, patchName, dryRun, overwriteExisting);
        var sensitiveRecords = plan.Where(r => r.RequiresSensitiveWriteOptIn).ToList();

        return JsonSerializer.Serialize(new
        {
            dryRun,
            staging.Written,
            staging.OutputPath,
            staging.BackupPath,
            patchName,
            mode = Mode(target),
            profile = target.LoadOrder.ProfileName,
            recordType = kind.Name,
            source = new
            {
                formKey = plan.FirstOrDefault()?.SourceFormKey,
                editorId = plan.FirstOrDefault()?.SourceEditorId,
                readFromPlugin = plan.FirstOrDefault()?.SourcePlugin,
            },
            targetCount = plan.Count,
            targets = plan.Select(r => new
            {
                formKey = r.TargetFormKey,
                editorId = r.TargetEditorId,
                requiresSensitiveWriteOptIn = r.RequiresSensitiveWriteOptIn,
                copiedFields = r.CopiedFields.Select(f => new
                {
                    field = f.Field,
                    resultingValue = f.ResultingValue,
                }),
                keywordsAdded = r.AddedKeywords.Count,
                addedKeywords = r.AddedKeywords,
            }),
            userReview = dryRun ? new
            {
                instruction = "Show this preview to the user and confirm every item below before writing. " +
                              "Field copies that change the item's nature (armor class, stats, value, slots) " +
                              "are judgment calls — ask explicitly.",
                items = sensitiveRecords.Select(SensitiveAdaptReviewItem)
                    .Concat(plan.SelectMany(r =>
                        r.CopiedFields.Select(f =>
                                $"{r.TargetEditorId ?? r.TargetFormKey}: {f.Field} <- reference = {Truncate(f.ResultingValue)}")
                            .Append($"{r.TargetEditorId ?? r.TargetFormKey}: +{r.AddedKeywords.Count} keywords from reference"))),
            } : null,
            sensitiveWritesAllowedFor = sensitiveWriteTypes,
            sensitiveRecordTypesTouched = sensitiveRecords.Select(r => r.RecordType).Distinct(),
            masterWarnings = staging.Warnings,
            nextSteps = NextSteps(staging.Written, target),
        }, Json);
    });

    [McpServerTool(Name = "set_record_fields")]
    [Description(
        "Direct record editing — the 'type into the xEdit cell' tool. For each record, the winning override " +
        "is forwarded into a patch, then fields are SET to explicit values (numbers, text, names, enums/" +
        "flags, form links by FormKey, 'null') and keywords are added/removed by name. Use this when the " +
        "desired value doesn't exist on any reference record (e.g. 'set value to 350', 'rename it', " +
        "'remove the vendor-exclusion keyword'). Use read_record first to see field names and current " +
        "values. Structured fields (lists, nested data) can't be set from text — copy those with " +
        "adapt_record/create_patch. Same safety model: dry-run by default, staging folder only, existing " +
        "plugins never touched. Balance note: explicit values must come from the user's stated intent; confirm any you chose via the dry-run.")]
    public static string SetRecordFields(
        [Description("File name for the new patch, e.g. 'SMCP_Tweaks.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("Records to edit, each with field assignments and/or keyword changes.")]
        FieldEditSpec[] edits,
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
        bool reload = false,
        [Description("Record types allowed for high-blast-radius support-record writes, e.g. ['VoiceType'] or ['VTYP']. Only listed sensitive types are write-enabled.")]
        string[] allowSensitiveWritesFor = null!) => RunWrite("set_record_fields", () =>
    {
        if (edits.Length == 0)
        {
            throw new ToolInputException("invalid_input", "No edits given — nothing to do.");
        }

        var sensitiveWriteTypes = SensitiveWriteTypes(allowSensitiveWritesFor);
        var target = PreparePatch(patchName, mo2Root, profile, reload, updateExisting);
        var plan = PatchBuilder.BuildEdits(target.LoadOrder, edits, target.BaseMod, sensitiveWriteTypes);
        var staging = WritePatch(target, patchName, dryRun, overwriteExisting);
        var sensitiveRecords = plan.Where(r => r.RequiresSensitiveWriteOptIn).ToList();

        return JsonSerializer.Serialize(new
        {
            dryRun,
            staging.Written,
            staging.OutputPath,
            staging.BackupPath,
            patchName,
            mode = Mode(target),
            profile = target.LoadOrder.ProfileName,
            recordCount = plan.Count,
            records = plan.Select(r => new
            {
                recordType = r.RecordType,
                formKey = r.FormKey,
                editorId = r.EditorId,
                basedOnWinner = r.BasedOnWinner,
                requiresSensitiveWriteOptIn = r.RequiresSensitiveWriteOptIn,
                setFields = r.SetFields.Select(f => new { field = f.Field, resultingValue = f.ResultingValue }),
                addedKeywords = r.AddedKeywords,
                removedKeywords = r.RemovedKeywords,
                warnings = r.Warnings,
            }),
            userReview = dryRun ? new
            {
                instruction = "Show this preview to the user and confirm every value below before writing — " +
                              "explicit values must reflect the user's stated intent, not your own choices.",
                items = sensitiveRecords.Select(SensitiveEditReviewItem)
                    .Concat(plan.SelectMany(r =>
                        r.SetFields.Select(f => $"{r.EditorId ?? r.FormKey}: {f.Field} = {Truncate(f.ResultingValue)}")
                            .Concat(r.AddedKeywords.Select(k => $"{r.EditorId ?? r.FormKey}: +keyword {k}"))
                            .Concat(r.RemovedKeywords.Select(k => $"{r.EditorId ?? r.FormKey}: -keyword {k}")))),
            } : null,
            sensitiveWritesAllowedFor = sensitiveWriteTypes,
            sensitiveRecordTypesTouched = sensitiveRecords.Select(r => r.RecordType).Distinct(),
            masterWarnings = staging.Warnings,
            nextSteps = NextSteps(staging.Written, target),
        }, Json);
    });

    /// <summary>
    /// Resolves where a patch's base comes from. New patch: fresh mod, name must be unique.
    /// Update: the existing .esp (installed in MO2, or staged) is verified as OURS via the
    /// header author marker, then loaded fully into memory as the base. The revised copy is
    /// always WRITTEN to the staging folder — installed plugins are read but never rewritten
    /// in place; the user re-installs/overwrites manually in MO2.
    /// </summary>
    internal static PatchTarget PreparePatch(
        string patchName, string? mo2Root, string? profile, bool reload,
        bool updateExisting)
    {
        if (!patchName.EndsWith(".esp", StringComparison.OrdinalIgnoreCase) ||
            patchName.Contains('\\') || patchName.Contains('/'))
        {
            throw new ToolInputException("invalid_patch_name",
                "patchName must be a bare file name ending in .esp, e.g. 'SMCP_MyPatch.esp'.");
        }

        // Auto-prepend the SMCP_ prefix when the caller omits it.
        if (!patchName.StartsWith(PatchPrefix, StringComparison.OrdinalIgnoreCase))
            patchName = PatchPrefix + patchName;

        // Windows reserves a handful of device names (CON, NUL, COM1-9, LPT1-9) for any
        // file whose first dot-separated segment matches — 'CON.esp' would throw a cryptic
        // IO error at write time, so reject it up front with a clear reason. (AUDIT L4.)
        var firstSegment = patchName.Split('.', 2)[0];
        if (ReservedDeviceNames.Contains(firstSegment))
        {
            throw new ToolInputException("invalid_patch_name",
                $"'{patchName}' starts with the Windows reserved device name '{firstSegment}'. Reserved " +
                "names (CON, PRN, AUX, NUL, COM1-9, LPT1-9) can't be used as file names — pick another patchName.");
        }

        var paths = Mo2Paths.Discover(LoadOrderTools.ResolveRoot(mo2Root));
        var loadOrder = LoadOrderCache.Get(paths, profile, reload);

        var installed = loadOrder.Plugins.FirstOrDefault(p =>
            p.Entry.FileName.Equals(patchName, StringComparison.OrdinalIgnoreCase));

        var stagedPath = Path.Combine(StagingDir(paths), patchName);

        string? existingPath = null;
        var basedOnInstalled = false;

        if (installed is not null)
        {
            if (!updateExisting)
            {
                var isOurs = PatchBuilder.IsOurs(installed.Mod.ModHeader.Author);

                throw new ArgumentException(isOurs
                    ? $"'{patchName}' already exists in the load order and IS a patch this server created. " +
                      "To revise it (recommended over creating a parallel patch), re-run with " +
                      "updateExisting=true — the revised copy is written to the staging folder for you to " +
                      "re-install over the current one in MO2."
                    : $"'{patchName}' already exists in the load order and belongs to the user's modlist — " +
                      "it can never be modified or replaced by this server. Pick a unique patchName; to " +
                      "change that plugin's records, a new patch overriding them achieves the same result " +
                      "non-destructively.");
            }

            if (!PatchBuilder.IsOurs(installed.Mod.ModHeader.Author))
            {
                throw new ToolInputException("provenance_refused",
                    $"updateExisting refused: '{patchName}' was not created by this server (its header " +
                    $"author is '{installed.Mod.ModHeader.Author}'; this server stamps its own patches " +
                    $"with '{PatchBuilder.PatchAuthor}'). WHY: updateExisting loads an existing patch as the " +
                    "base and rewrites it under this server's authorship — only patches this server itself " +
                    "created may be revised that way; user files are never claimed. WHAT TO DO INSTEAD: to " +
                    "change records from that plugin, create a NEW patch under a different name " +
                    "(create_patch / set_record_fields / adapt_record) — it overrides the records " +
                    "non-destructively by loading after the original, which achieves the same in-game " +
                    "result and is reversible by removing the patch.");
            }

            existingPath = installed.Entry.FilePath
                ?? throw new InvalidOperationException($"'{patchName}' has no resolvable file path.");
            basedOnInstalled = true;
        }
        else if (updateExisting)
        {
            if (!File.Exists(stagedPath))
            {
                throw new ArgumentException(
                    $"updateExisting=true, but '{patchName}' is neither in the load order nor staged at " +
                    $"'{stagedPath}'. Drop updateExisting to create it fresh.");
            }

            using (var overlay = SkyrimMod.CreateFromBinaryOverlay(new ModPath(stagedPath), SkyrimRelease.SkyrimSE))
            {
                if (!PatchBuilder.IsOurs(overlay.ModHeader.Author))
                {
                    throw new ToolInputException("provenance_refused",
                        $"updateExisting refused: the staged file '{patchName}' was not created by this " +
                        $"server (header author is '{overlay.ModHeader.Author}', not " +
                        $"'{PatchBuilder.PatchAuthor}'), so someone placed a foreign .esp in the staging " +
                        "folder. WHY: only files this server authored may ever be revised. WHAT TO DO " +
                        "INSTEAD: pick a different patchName to create a fresh patch, or ask the user about " +
                        "the unexpected file.");
                }
            }

            existingPath = stagedPath;
        }

        SkyrimMod baseMod;
        if (existingPath is not null)
        {
            // Full in-memory import (not an overlay) so the file handle is released before any write.
            baseMod = SkyrimMod.CreateFromBinary(new ModPath(existingPath), SkyrimRelease.SkyrimSE);
        }
        else
        {
            baseMod = new SkyrimMod(ModKey.FromNameAndExtension(patchName), SkyrimRelease.SkyrimSE);
            baseMod.ModHeader.Author = PatchBuilder.PatchAuthor;
        }

        return new PatchTarget(paths, loadOrder, baseMod, existingPath is not null, existingPath, basedOnInstalled);
    }

    /// <summary>
    /// Writes the patch. The output ALWAYS lands in the staging folder
    /// (<c>&lt;MO2 root&gt;\SkyrimPatcherMcp\output</c>) — installed plugins are read as a
    /// base when revising, but never rewritten in place; the user re-installs in MO2.
    /// An existing staged file with the same name is backed up first.
    /// </summary>
    internal static (bool Written, string OutputPath, string? BackupPath, IReadOnlyList<string> Warnings) WritePatch(
        PatchTarget target, string patchName, bool dryRun, bool overwriteExisting)
    {
        var outputPath = Path.Combine(StagingDir(target.Paths), patchName);
        var warnings = MasterParseWarnings(target);

        if (dryRun) return (false, outputPath, null, warnings);

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        string? backupPath = null;
        if (File.Exists(outputPath))
        {
            // Revising a previously staged patch (updateExisting) implies intent to replace it;
            // a brand-new patch that would clobber an unrelated staged file needs an explicit opt-in.
            if (!target.IsUpdate && !overwriteExisting)
            {
                throw new InvalidOperationException(
                    $"'{outputPath}' already exists. Pass overwriteExisting=true to replace it " +
                    "(a timestamped backup will be made first), or updateExisting=true to revise it.");
            }

            backupPath = $"{outputPath}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(outputPath, backupPath);
        }

        // Master ordering must match the live load order or the game misreads FormIDs.
        var activeKeys = target.LoadOrder.Plugins
            .Select(p => ModKey.FromNameAndExtension(p.Entry.FileName))
            .ToArray();

        // No single data folder exists in an MO2 setup (plugins live across mod folders),
        // and Skyrim doesn't need master headers resolved at write time.
        target.BaseMod.BeginWrite
            .ToPath(outputPath)
            .WithLoadOrder(activeKeys)
            .WithNoDataFolder()
            .Write();

        return (true, outputPath, backupPath, warnings);
    }

    /// <summary>
    /// Flags masters the patch references that failed to parse and are therefore absent from
    /// the written load order — their FormIDs may resolve incorrectly in-game.
    /// </summary>
    private static IReadOnlyList<string> MasterParseWarnings(PatchTarget target)
    {
        if (target.LoadOrder.LoadErrors.Count == 0) return Array.Empty<string>();

        var failed = new HashSet<string>(
            target.LoadOrder.LoadErrors.Select(e =>
            {
                var colon = e.IndexOf(':');
                return colon > 0 ? e[..colon] : e;
            }),
            StringComparer.OrdinalIgnoreCase);

        var hits = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in target.BaseMod.EnumerateMajorRecords())
        {
            var origin = record.FormKey.ModKey.FileName.ToString();
            if (failed.Contains(origin)) hits.Add(origin);

            IEnumerable<IFormLinkGetter> links;
            try
            {
                links = record.EnumerateFormLinks();
            }
            catch
            {
                continue; // a malformed link must not abort the warning scan
            }

            foreach (var link in links)
            {
                if (link.FormKey.IsNull) continue;
                var name = link.FormKey.ModKey.FileName.ToString();
                if (failed.Contains(name)) hits.Add(name);
            }
        }

        return hits
            .Select(m =>
                $"Master '{m}' failed to parse and is excluded from the written load order, so the patch's " +
                "references to it may resolve to the wrong record in-game. Fix or remove that plugin, then regenerate.")
            .ToList();
    }

    private static string StagingDir(Mo2Paths paths) =>
        Path.Combine(paths.Root, "SkyrimPatcherMcp", "output");

    internal static string Mode(PatchTarget target) => target.IsUpdate
        ? target.BasedOnInstalled ? "update (revised copy to staging)" : "update (staged)"
        : "new patch";

    internal static string NextSteps(bool written, PatchTarget target)
    {
        if (!written) return "Preview only — re-run with dryRun=false to write the file.";

        if (target.IsUpdate && target.BasedOnInstalled)
        {
            return "Wrote the revised .esp to the staging folder — your installed copy was NOT modified. " +
                   "In MO2, overwrite the installed file with this one (or reinstall the mod), then verify " +
                   "in xEdit. Never do this while the game is running.";
        }

        if (target.IsUpdate)
        {
            return "Updated the staged .esp — install it in MO2 (or overwrite the previously installed copy) to use it.";
        }

        return "Install the staged .esp as a new mod in MO2 (place it last in the load order) and verify in xEdit before playing.";
    }

    private static IReadOnlySet<string> SensitiveWriteTypes(string[]? allowSensitiveWritesFor)
    {
        if (allowSensitiveWritesFor is null || allowSensitiveWritesFor.Length == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in allowSensitiveWritesFor)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var kind = RecordTypeRegistry.Resolve(raw);
            names.Add(kind.Name);
        }

        return names;
    }

    private static string SensitiveForwardReviewItem(PatchedRecordPlan record) =>
        $"SENSITIVE: {record.RecordType} {record.EditorId ?? record.FormKey} ({record.FormKey}) forwarded from {record.BasedOnWinner}";

    private static string SensitiveAdaptReviewItem(AdaptedRecordPlan record) =>
        $"SENSITIVE: {record.RecordType} {record.TargetEditorId ?? record.TargetFormKey} ({record.TargetFormKey}) adapted from {record.SourceEditorId ?? record.SourceFormKey}";

    private static string SensitiveEditReviewItem(EditedRecordPlan record) =>
        $"SENSITIVE: {record.RecordType} {record.EditorId ?? record.FormKey} ({record.FormKey}) edited from {record.BasedOnWinner}";

    private static string Truncate(string value) =>
        value.Length <= 120 ? value : value[..117] + "...";
}
