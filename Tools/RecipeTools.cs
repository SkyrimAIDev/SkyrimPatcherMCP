using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using SkyrimPatcherMcp.Engine;
using SkyrimPatcherMcp.Mo2;

namespace SkyrimPatcherMcp.Tools;

/// <summary>
/// Constructible Object (COBJ / crafting recipe) tools. These exist so an agent never has to
/// decipher the raw COBJ field layout or Skyrim's typed condition system: a recipe is presented
/// and written in its natural vocabulary — output item, count, workbench station, ingredients,
/// conditions. read/write/forward/adapt mirror the generic record tools but are recipe-aware.
/// </summary>
[McpServerToolType]
public static class RecipeTools
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // COBJ field names behind each recipe "component" — the agent thinks in components,
    // Mutagen's copy machinery works in field names.
    private static readonly string[] IngredientFields = { "Items" };
    private static readonly string[] ConditionFields = { "Conditions" };
    private static readonly string[] WorkbenchFields = { "WorkbenchKeyword" };
    private static readonly string[] OutputFields = { "CreatedObject", "CreatedObjectCount" };

    // ------------------------------------------------------------------
    // read_recipe
    // ------------------------------------------------------------------

    [McpServerTool(Name = "read_recipe")]
    [Description(
        "Decodes a crafting recipe (COBJ) into its real vocabulary — OUTPUT item (+count), WORKBENCH " +
        "station, INGREDIENTS (item + quantity), and CONDITIONS (perks etc.) — instead of the opaque " +
        "field blob read_record gives for COBJ. Identify the recipe directly with 'recipe' (a COBJ " +
        "FormKey/editor ID), OR pass 'forItem' (an item FormKey/editor ID) to find every recipe that " +
        "PRODUCES that item — the reverse lookup you usually want ('how is the iron sword crafted?'). " +
        "Exactly one of recipe/forItem. Reads the winning (final in-game) version. Read-only.")]
    public static string ReadRecipe(
        [Description("A COBJ FormKey ('012EB7:Skyrim.esm') or exact editor ID. Omit if using forItem.")]
        string? recipe = null,
        [Description("An item (FormKey or exact editor ID) to find recipes FOR. Omit if using recipe.")]
        string? forItem = null,
        [Description(ToolText.Mo2Root)]
        string? mo2Root = null,
        [Description(ToolText.Profile)]
        string? profile = null,
        [Description(ToolText.Reload)]
        bool reload = false) => ToolGuard.Run("read_recipe", () =>
    {
        if (string.IsNullOrWhiteSpace(recipe) == string.IsNullOrWhiteSpace(forItem))
        {
            throw new ToolInputException("invalid_input",
                "Pass exactly one of 'recipe' (a COBJ) or 'forItem' (an item to find recipes for).");
        }

        var kind = RecordTypeRegistry.Resolve("cobj");
        var paths = Mo2Paths.Discover(LoadOrderTools.ResolveRoot(mo2Root));
        var loadOrder = LoadOrderCache.Get(paths, profile, reload);

        var recipes = new List<RecipeView>();
        if (!string.IsNullOrWhiteSpace(recipe))
        {
            var chain = RecordResolver.FindChain(loadOrder, kind, recipe);
            var winner = (IConstructibleObjectGetter)chain[^1].Record;
            recipes.Add(RecipeEngine.Decode(
                loadOrder, winner, winner.FormKey.ModKey.FileName.ToString(), chain[^1].Plugin, chain.Count));
        }
        else
        {
            var itemKey = RecipeEngine.ResolveAnyFormKey(loadOrder, forItem!);
            foreach (var (cobj, definedIn, winnerPlugin, overrides) in RecipeEngine.RecipesProducing(loadOrder, itemKey))
            {
                recipes.Add(RecipeEngine.Decode(loadOrder, cobj, definedIn, winnerPlugin, overrides));
            }
        }

        return JsonSerializer.Serialize(new
        {
            profile = loadOrder.ProfileName,
            mode = recipe is not null ? "byRecipe" : "byOutputItem",
            query = recipe ?? forItem,
            recipeCount = recipes.Count,
            recipes = recipes.Select(RenderRecipe),
        }, Json);
    });

    // ------------------------------------------------------------------
    // write_recipe
    // ------------------------------------------------------------------

    [McpServerTool(Name = "write_recipe")]
    [Description(
        "Creates a NEW crafting recipe or edits an existing one, in recipe vocabulary — the gap " +
        "set_record_fields can't fill (it can't build the structured Items/Conditions). To EDIT, pass " +
        "'recipe' (an existing COBJ); to CREATE, omit it and give at least 'output'. Provided aspects are " +
        "applied; omitted ones are left unchanged (on edit) or empty (on create). 'ingredients' and " +
        "'conditions' REPLACE the whole list when given. Conditions support the full system (any function/" +
        "operator/value/parameters) — the common gate is HasPerk. Same safety model as create_patch: " +
        "dry-run by default, writes only to the staging folder, never touches existing plugins. Balance note: " +
        "recipe contents (ingredients, quantities, perk gate, station) are judgment calls — confirm via the dry-run unless the user stated them.")]
    public static string WriteRecipe(
        [Description("File name for the patch, e.g. 'SMCP_Recipes.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("Existing COBJ to EDIT (FormKey or editor ID). Omit to CREATE a new recipe.")]
        string? recipe = null,
        [Description("Editor ID for a newly created recipe (auto-generated from the output if omitted).")]
        string? editorId = null,
        [Description("The item the recipe produces (FormKey or editor ID). Required when creating. 'null' clears it.")]
        string? output = null,
        [Description("How many of the output are produced (default in-game is 1).")]
        int? outputCount = null,
        [Description("Crafting station keyword (FormKey or editor ID), e.g. 'CraftingSmithingForge'. 'null' clears it.")]
        string? workbench = null,
        [Description("Ingredient lines (item + count). When given, REPLACES the whole ingredient list.")]
        IngredientSpec[] ingredients = null!,
        [Description("Conditions (requirements). When given, REPLACES all conditions. Empty array clears them.")]
        ConditionSpec[] conditions = null!,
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
        bool reload = false) => PatchTools.RunWrite("write_recipe", () =>
    {
        var kind = RecordTypeRegistry.Resolve("cobj");
        var target = PatchTools.PreparePatch(patchName, mo2Root, profile, reload, updateExisting);
        var loadOrder = target.LoadOrder;

        ConstructibleObject cobj;
        bool createdNew;
        string? basedOn = null;

        if (!string.IsNullOrWhiteSpace(recipe))
        {
            var chain = RecordResolver.FindChain(loadOrder, kind, recipe);
            cobj = (ConstructibleObject)kind.GetOrAddAsOverride(target.BaseMod, chain[^1].Record);
            createdNew = false;
            basedOn = chain[^1].Plugin;
            if (editorId is not null) cobj.EditorID = editorId;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(output))
            {
                throw new ToolInputException("invalid_input",
                    "Creating a recipe requires 'output' (the item it produces). To edit an existing recipe, pass 'recipe'.");
            }
            cobj = new ConstructibleObject(target.BaseMod.GetNextFormKey(), SkyrimRelease.SkyrimSE);
            target.BaseMod.ConstructibleObjects.Add(cobj);
            createdNew = true;
        }

        var notes = new List<string>(RecipeEngine.Apply(
            loadOrder, cobj, output, outputCount, workbench,
            ingredients, conditions));

        if (createdNew)
        {
            cobj.EditorID = editorId ?? AutoEditorId(loadOrder, cobj.CreatedObject.FormKey, target.BaseMod);
            if (cobj.CreatedObject.FormKey.IsNull)
            {
                throw new ToolInputException("invalid_input", "A new recipe must have an output item.");
            }

            // Guard against silently duplicating a recipe when create mode is re-run in update mode: the
            // previous patch (loaded as the base) already carries a COBJ with this editor ID, so a second
            // create would append a duplicate under a fresh FormKey. Excludes the record we just added.
            if (target.BaseMod.ConstructibleObjects.Any(r =>
                    !ReferenceEquals(r, cobj) &&
                    string.Equals(r.EditorID, cobj.EditorID, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ToolInputException("duplicate_editor_id",
                    $"This patch already contains a recipe with editor ID '{cobj.EditorID}'. Re-running " +
                    "write_recipe in create mode would add a DUPLICATE COBJ under a new FormKey. Pass 'recipe' " +
                    "to EDIT the existing one, or choose a different editorId.");
            }
        }

        var staging = PatchTools.WritePatch(target, patchName, dryRun, overwriteExisting);
        var view = RecipeEngine.Decode(loadOrder, cobj, patchName, patchName, 1);

        return JsonSerializer.Serialize(new
        {
            dryRun,
            staging.Written,
            staging.OutputPath,
            staging.BackupPath,
            patchName,
            mode = PatchTools.Mode(target),
            profile = loadOrder.ProfileName,
            action = createdNew ? "created" : "edited",
            basedOnPlugin = basedOn,
            notes,
            recipe = RenderRecipe(view),
            userReview = dryRun ? new
            {
                instruction = "Show this preview and confirm the recipe before writing. Ingredients, " +
                              "quantities, the perk gate and the station are design choices — confirm any " +
                              "you chose rather than the user.",
            } : null,
            masterWarnings = staging.Warnings,
            nextSteps = PatchTools.NextSteps(staging.Written, target),
        }, Json);
    });

    // ------------------------------------------------------------------
    // forward_recipe
    // ------------------------------------------------------------------

    [McpServerTool(Name = "forward_recipe")]
    [Description(
        "Conflict resolution for crafting recipes — the recipe-aware version of create_patch. For each " +
        "COBJ, the winning override is forwarded into the patch, then chosen recipe COMPONENTS can be " +
        "taken from a specific plugin in the override chain ('ingredients from Mod A, the perk gate from " +
        "Mod B') without the agent needing to know those map to Items/Conditions/etc. Omit the per-" +
        "component sources to simply re-assert the winner. Use read_recipe (forItem) first to see who " +
        "changes what. Same safety model: dry-run by default, staging folder only, existing plugins " +
        "untouched.")]
    public static string ForwardRecipe(
        [Description("File name for the patch, e.g. 'SMCP_RecipeConflicts.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("Recipes to forward, each with optional per-component source plugins.")]
        RecipeForwardSpec[] recipes,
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
        bool reload = false) => PatchTools.RunWrite("forward_recipe", () =>
    {
        if (recipes is null || recipes.Length == 0)
        {
            throw new ToolInputException("invalid_input", "No recipes given — nothing to forward.");
        }

        var kind = RecordTypeRegistry.Resolve("cobj");
        var target = PatchTools.PreparePatch(patchName, mo2Root, profile, reload, updateExisting);
        var loadOrder = target.LoadOrder;

        var results = new List<object>();
        foreach (var spec in recipes)
        {
            var chain = RecordResolver.FindChain(loadOrder, kind, spec.Recipe);
            var cobj = (ConstructibleObject)kind.GetOrAddAsOverride(target.BaseMod, chain[^1].Record);

            // component -> source plugin, grouped so each source needs one masked copy.
            var picks = new (string Component, string[] Fields, string? Source)[]
            {
                ("ingredients", IngredientFields, spec.IngredientsFrom),
                ("conditions", ConditionFields, spec.ConditionsFrom),
                ("workbench", WorkbenchFields, spec.WorkbenchFrom),
                ("output", OutputFields, spec.OutputFrom),
            }.Where(p => p.Source is not null).ToArray();

            var applied = new List<object>();
            foreach (var bySource in picks.GroupBy(p => p.Source!, StringComparer.OrdinalIgnoreCase))
            {
                var src = chain.LastOrDefault(c => c.Plugin.Equals(bySource.Key, StringComparison.OrdinalIgnoreCase));
                if (src.Record is null)
                {
                    throw new ToolInputException("plugin_not_found",
                        $"Plugin '{bySource.Key}' is not in the override chain of {spec.Recipe}. " +
                        $"Chain: {string.Join(" -> ", chain.Select(c => c.Plugin))}");
                }

                var fields = bySource.SelectMany(p => p.Fields).Distinct().ToArray();
                var mask = PatchBuilder.BuildTranslationMask(kind, fields);
                kind.DeepCopyIn(cobj, src.Record, mask);
                foreach (var p in bySource) applied.Add(new { component = p.Component, from = src.Plugin });
            }

            results.Add(new
            {
                formKey = cobj.FormKey.ToString(),
                editorId = cobj.EditorID,
                winner = chain[^1].Plugin,
                overrideChain = chain.Select(c => c.Plugin),
                forwarded = applied,
                recipe = RenderRecipe(RecipeEngine.Decode(loadOrder, cobj, patchName, chain[^1].Plugin, chain.Count)),
            });
        }

        var staging = PatchTools.WritePatch(target, patchName, dryRun, overwriteExisting);
        return JsonSerializer.Serialize(new
        {
            dryRun,
            staging.Written,
            staging.OutputPath,
            staging.BackupPath,
            patchName,
            mode = PatchTools.Mode(target),
            profile = loadOrder.ProfileName,
            recipeCount = results.Count,
            recipes = results,
            masterWarnings = staging.Warnings,
            nextSteps = PatchTools.NextSteps(staging.Written, target),
        }, Json);
    });

    // ------------------------------------------------------------------
    // adapt_recipe
    // ------------------------------------------------------------------

    [McpServerTool(Name = "adapt_recipe")]
    [Description(
        "Gives a NEW item a crafting recipe modeled on a comparable, well-integrated item's recipe — the " +
        "big compute saver for integrating new gear. Finds every recipe that produces 'referenceItem' " +
        "(e.g. an item often has BOTH a forge recipe and a tempering recipe), clones each into the patch " +
        "as a new COBJ, and points the output at 'newItem'. Ingredients, conditions (perk gates) and the " +
        "workbench station are copied by default so the new item crafts/tempers exactly like the reference; " +
        "toggle any off to leave it out. Same safety model: dry-run by default, staging folder only, " +
        "existing plugins untouched. Balance note: cloning a user-named reference verbatim is fine; if you chose " +
        "the reference or changed ingredients/quantities, that's a judgment call — confirm via the dry-run.")]
    public static string AdaptRecipe(
        [Description("File name for the patch, e.g. 'SMCP_SwordRecipe.esp'. The 'SMCP_' prefix is auto-prepended if omitted.")]
        string patchName,
        [Description("The well-integrated reference ITEM whose recipe(s) to model on (FormKey or editor ID).")]
        string referenceItem,
        [Description("The NEW item that should become craftable (FormKey or editor ID). Becomes the output.")]
        string newItem,
        [Description("Editor ID base for the new recipe(s) (auto-generated from newItem if omitted; suffixed when multiple).")]
        string? editorId = null,
        [Description("Copy the reference recipe's ingredients (default true).")]
        bool copyIngredients = true,
        [Description("Copy the reference recipe's conditions / perk gates (default true).")]
        bool copyConditions = true,
        [Description("Copy the reference recipe's workbench station (default true).")]
        bool copyWorkbench = true,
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
        bool reload = false) => PatchTools.RunWrite("adapt_recipe", () =>
    {
        var kind = RecordTypeRegistry.Resolve("cobj");
        var target = PatchTools.PreparePatch(patchName, mo2Root, profile, reload, updateExisting);
        var loadOrder = target.LoadOrder;

        var refKey = RecipeEngine.ResolveAnyFormKey(loadOrder, referenceItem);
        var newKey = RecipeEngine.ResolveAnyFormKey(loadOrder, newItem);
        if (refKey == newKey)
        {
            throw new ToolInputException("invalid_input",
                "referenceItem and newItem resolve to the same item — nothing to adapt.");
        }

        var refRecipes = RecipeEngine.RecipesProducing(loadOrder, refKey);
        if (refRecipes.Count == 0)
        {
            throw new ToolInputException("no_reference_recipe",
                $"No recipe produces the reference item '{referenceItem}', so there's nothing to model on. " +
                "Pick a reference item that is itself craftable, or use write_recipe to author one from scratch.");
        }

        // Which components to clone from each reference recipe.
        var fields = new List<string> { "CreatedObjectCount" };
        if (copyIngredients) fields.AddRange(IngredientFields);
        if (copyConditions) fields.AddRange(ConditionFields);
        if (copyWorkbench) fields.AddRange(WorkbenchFields);
        var mask = PatchBuilder.BuildTranslationMask(kind, fields.ToArray());

        var baseId = editorId ?? AutoEditorId(loadOrder, newKey, target.BaseMod);
        var created = new List<object>();
        var index = 0;

        foreach (var (refCobj, _, _, _) in refRecipes)
        {
            var cobj = new ConstructibleObject(target.BaseMod.GetNextFormKey(), SkyrimRelease.SkyrimSE);
            target.BaseMod.ConstructibleObjects.Add(cobj);
            kind.DeepCopyIn(cobj, refCobj, mask);   // clone chosen components from the reference recipe
            cobj.CreatedObject.SetTo(newKey);        // …but produce the NEW item
            cobj.EditorID = refRecipes.Count == 1 ? baseId : $"{baseId}_{++index}";

            // Guard against silently duplicating recipes when this call is re-run in update mode: a prior
            // run's clone with the same generated editor ID is already in the base. (Excludes the record we
            // just added; distinct suffixes keep same-run clones from tripping this.)
            if (target.BaseMod.ConstructibleObjects.Any(r =>
                    !ReferenceEquals(r, cobj) &&
                    string.Equals(r.EditorID, cobj.EditorID, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ToolInputException("duplicate_editor_id",
                    $"This patch already contains a recipe with editor ID '{cobj.EditorID}'. Re-running " +
                    "adapt_recipe would add DUPLICATE recipes under new FormKeys. Choose a different editorId " +
                    "base, or remove the earlier recipes first.");
            }

            created.Add(new
            {
                modeledOn = new { formKey = refCobj.FormKey.ToString(), editorId = refCobj.EditorID },
                recipe = RenderRecipe(RecipeEngine.Decode(loadOrder, cobj, patchName, patchName, 1)),
            });
        }

        var staging = PatchTools.WritePatch(target, patchName, dryRun, overwriteExisting);
        return JsonSerializer.Serialize(new
        {
            dryRun,
            staging.Written,
            staging.OutputPath,
            staging.BackupPath,
            patchName,
            mode = PatchTools.Mode(target),
            profile = loadOrder.ProfileName,
            referenceItem = RenderRef(RecipeEngine.Resolve(loadOrder, refKey)),
            newItem = RenderRef(RecipeEngine.Resolve(loadOrder, newKey)),
            copied = new { ingredients = copyIngredients, conditions = copyConditions, workbench = copyWorkbench },
            recipesCreated = created.Count,
            recipes = created,
            userReview = dryRun ? new
            {
                instruction = "Show this preview and confirm before writing. If YOU picked the reference " +
                              "item (rather than the user naming it), that choice is a judgment call — ask first. " +
                              "Copied conditions occasionally reference the original item's context; review them.",
            } : null,
            masterWarnings = staging.Warnings,
            nextSteps = PatchTools.NextSteps(staging.Written, target),
        }, Json);
    });

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    private static string AutoEditorId(LoadedLoadOrder loadOrder, Mutagen.Bethesda.Plugins.FormKey output, ISkyrimModGetter _)
    {
        var r = RecipeEngine.Resolve(loadOrder, output);
        var basis = r.EditorId;
        if (string.IsNullOrWhiteSpace(basis))
        {
            basis = output.IsNull ? "Item" : output.ID.ToString("X6");
        }

        var clean = new StringBuilder("Recipe_");
        foreach (var ch in basis!)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_') clean.Append(ch);
        }

        return clean.ToString();
    }

    private static object RenderRecipe(RecipeView v) => new
    {
        formKey = v.FormKey,
        editorId = v.EditorId,
        definedIn = v.DefinedIn,
        winner = v.WinningPlugin,
        hasConflicts = v.OverrideCount > 1,
        overrideCount = v.OverrideCount,
        output = RenderRef(v.Output),
        outputCount = v.OutputCount,
        workbench = RenderRef(v.Workbench),
        ingredients = v.Ingredients.Select(i => new
        {
            item = RenderRef(i.Item),
            count = i.Count,
        }),
        conditions = v.Conditions.Select(c => new
        {
            function = c.Function,
            @operator = c.Operator,
            value = c.Value,
            runOn = c.RunOn,
            reference = RenderRef(c.Reference),
            parameters = c.Parameters.Count == 0 ? null : c.Parameters,
            flags = c.Flags.Count == 0 ? null : c.Flags,
        }),
    };

    private static object? RenderRef(ResolvedRef? r) =>
        r is null ? null : new { formKey = r.FormKey, editorId = r.EditorId, name = r.Name };
}

/// <summary>One recipe to forward, with optional per-component source plugins for conflict resolution.</summary>
public sealed class RecipeForwardSpec
{
    [Description("The recipe (COBJ) to forward: a FormKey or exact editor ID.")]
    public required string Recipe { get; set; }

    [Description("Take the INGREDIENT list from this plugin in the override chain (file name).")]
    public string? IngredientsFrom { get; set; }

    [Description("Take the CONDITIONS from this plugin in the override chain (file name).")]
    public string? ConditionsFrom { get; set; }

    [Description("Take the WORKBENCH station from this plugin in the override chain (file name).")]
    public string? WorkbenchFrom { get; set; }

    [Description("Take the OUTPUT item and count from this plugin in the override chain (file name).")]
    public string? OutputFrom { get; set; }
}
