# Skyrim Patcher MCP

![Skyrim Patcher MCP](logo_banner.png)

An MCP (Model Context Protocol) server for plain-language Skyrim load-order analysis, conflict patching, and modpack integration, built on [Mutagen](https://github.com/Mutagen-Modding/Mutagen). Connect it to an MCP client like Claude Code or Claude Desktop and work on your load order conversationally: *"what conflicts with this mod?"*, *"make my new helmet fit into this modpack"*, *"patch these spawns out"*.

It reads a Mod Organizer 2 installation directly (no VFS) and exposes 30 tools covering inspection, conflict detection, field-level diffing, patch creation and updating, item adaptation and distribution, leveled-list reading/auditing/authoring, world-space placement analysis and removal, crafting-recipe reading and authoring, SPID/KID config reading, and load-order health.

## Requirements

- Windows (plugin files are accessed via memory-mapped overlays; paths and clients assume Windows)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or newer
- Mod Organizer 2 (portable **or** instance install — see [Telling the server where your MO2 is](#telling-the-server-where-your-mo2-is))
- **Skyrim Special Edition only** (this includes Anniversary Edition and the GOG build — all run as `SkyrimSE.exe`). The server reads and writes plugins as `SkyrimRelease.SkyrimSE`. **Legendary Edition / "Oldrim" (Form 43) and Skyrim VR are NOT supported** — LE plugins use a different record format and will mis-parse or be reported as parse errors. Support for other editions may come later.
- An MCP client (Claude Code, Claude Desktop, or any other MCP-capable client)

> The server refuses to read or write the load order while `SkyrimSE.exe` is running. Close the game (and let MO2 finish releasing files) before using it.

Tested against a live 3,500+ plugin Wabbajack modlist.

## Installation

```
git clone <this repo>
cd SkyrimPatcherMcp
dotnet build -c Release
```

The server binary lands at `bin\Release\net8.0\SkyrimPatcherMcp.exe`.

### Telling the server where your MO2 is

Every tool resolves the MO2 root in this order:

1. Explicit `mo2Root` tool parameter (an agent can always pass it)
2. The `MO2_ROOT` environment variable — the recommended setup
3. Auto-detection: walking up from the server executable until a folder containing `ModOrganizer.ini` is found (works if you place this project inside your MO2 folder)

The active MO2 profile is detected automatically from `ModOrganizer.ini`; every tool also takes an optional `profile` parameter.

Whatever you point at must be a folder that **directly contains `ModOrganizer.ini`** (alongside `mods\` and `profiles\`, or with their locations set inside the ini). That's true for both MO2 layouts:

**Portable install** — the `ModOrganizer.ini` sits next to `ModOrganizer.exe`. Point `MO2_ROOT` at that folder (Wabbajack lists install this way).

**Instance install** (MO2's default when you install it normally) — the `.exe` lives under Program Files, but your `ModOrganizer.ini`, `mods\`, and `profiles\` live in a per-instance data folder under:

```
%LOCALAPPDATA%\ModOrganizer\<InstanceName>
```

Paste `%LOCALAPPDATA%\ModOrganizer` into Explorer's address bar to find your instance folder(s), then point `MO2_ROOT` at the one containing `ModOrganizer.ini`. Not sure which instance you use? In MO2: **top-left menu → Manage instances…** shows the active instance and its location.

### Register with Claude Code

```
claude mcp add --scope user --transport stdio skyrim-patcher --env MO2_ROOT=C:\path\to\your\MO2 -- C:\path\to\SkyrimPatcherMcp\bin\Release\net8.0\SkyrimPatcherMcp.exe
```

Argument order matters with current `claude` CLI versions: the server name (`skyrim-patcher`) must come **before** `--env`, whose value list is variadic and will otherwise swallow the name (you'll get `error: missing required argument`). The `--` then separates the env vars from the server command. If any path contains spaces, quote it — in **PowerShell** wrap the whole `KEY=value` and the `.exe` path in double quotes:

```powershell
claude mcp add --scope user --transport stdio skyrim-patcher --env "MO2_ROOT=C:\Games\My MO2" -- "C:\path\to\SkyrimPatcherMcp\bin\Release\net8.0\SkyrimPatcherMcp.exe"
```

Verify it registered and is reachable with `claude mcp get skyrim-patcher` (Status should read `✔ Connected`), then restart Claude Code so the tools load into your session.

### Register with Claude Desktop

Settings → Developer → Edit Config, then add under `mcpServers`:

```json
{
  "mcpServers": {
    "skyrim-patcher": {
      "command": "C:\\path\\to\\SkyrimPatcherMcp\\bin\\Release\\net8.0\\SkyrimPatcherMcp.exe",
      "env": { "MO2_ROOT": "C:\\path\\to\\your\\MO2" }
    }
  }
}
```

### Smoke test without a client

```
npx @modelcontextprotocol/inspector bin/Release/net8.0/SkyrimPatcherMcp.exe
```

Call `list_profiles` with `mo2Root` set to your MO2 folder — you should see your profiles. Note: when rebuilding, kill running server instances first (`taskkill /IM SkyrimPatcherMcp.exe /F`) — connected clients keep the exe locked.

## Getting started: your first conversation

You don't drive this server with commands or scripts — you talk to it in plain English through your MCP client (Claude Code or Claude Desktop) and the assistant picks the right tool. **You do not need to be a Mutagen or xEdit user.** Mutagen is just the library this server is built on; it parses your plugins for you. Knowing basic modding vocabulary (load order, masters, conflicts, leveled lists) helps you read the answers, but you never write code or open xEdit.

Everything in this section is **read-only** — a safe way to confirm the server sees your setup. Writing patches is a separate, opt-in step that is dry-run by default and only ever lands in a staging folder (see [Safety model](#safety-model)).

Ask these one at a time, in your MCP client:

1. **"Which MO2 profiles do I have, and which one is active?"**
   Reads `ModOrganizer.ini` and lists your profiles, marking the selected one — a good first check that `MO2_ROOT` points at the right place.

2. **"Show me the first 20 plugins in my load order."**
   Each plugin with its load-order position, whether it's enabled, and which mod folder (or `overwrite`/game data) physically supplies the file.

3. **"Run a health check on my load order."**
   The load-order "hello world." It scans for what actually breaks a game and reports plugin-slot usage against the engine's 254 full-slot limit. On a healthy 600+ plugin list it looks like this:

   ```json
   {
     "profile": "Witcher in Skyrim",
     "pluginsScanned": 613,
     "slotUsage": { "fullSlots": 79, "fullSlotLimit": 254, "fullSlotsRemaining": 175, "lightSlots": 534 },
     "issues": {
       "missingOrDisabledMasters":     { "count": 0, "entries": [] },
       "mastersLoadingAfterDependent": { "count": 0, "entries": [] },
       "missingPluginFiles":           { "count": 0, "entries": [] },
       "failedToParse":                { "count": 0, "entries": [] }
     },
     "eslFlagCandidates": { "count": 4, "entries": [ /* plugins that could be ESL-flagged to free full slots */ ] }
   }
   ```

   All-zero `issues` means nothing is obviously broken; a non-empty `mastersLoadingAfterDependent` or `missingOrDisabledMasters` is the usual culprit behind a crash on load. (The first record-scanning call opens every enabled plugin, so it takes ~a minute on a 3,500-plugin list, a few seconds on a small one; results are cached for the session — pass `reload` after you change something in MO2.)

4. **"Open the header of `Dawnguard.esm`."**
   Author, masters, record count, and ESM/ESL flags for one plugin — a quick way to confirm a specific file parses and see what it depends on.

That's the core load-order loop: **list → inspect → audit.** From there you can go deeper — *"what conflicts with Skyrim.esm's weapons?"*, *"diff the Iron Sword across my load order"*, or the snapshot workflow below.

### Around a modlist change

5. **"Snapshot my load order and call it `before-update`."** — saves every plugin's name, enabled state, source, and file size/timestamp to the staging area.
6. *(now make your change in MO2 — add, remove, or reorder mods)*
7. **"Compare my current load order to the `before-update` snapshot."** — reports exactly what was added, removed, enabled/disabled, moved in order, or changed on disk: the answer to *"what changed since it last worked?"*

> The server refuses to read or write while `SkyrimSE.exe` is running — close the game (and let MO2 finish releasing files) first.

## Why no VFS

MO2's virtual file system is unreliable for long-running processes, and an MCP server is exactly that. Instead the server parses MO2's own bookkeeping:

- `profiles/<profile>/loadorder.txt` — full plugin order, including force-loaded base masters
- `profiles/<profile>/plugins.txt` — managed plugins; `*` prefix = enabled
- `profiles/<profile>/modlist.txt` — mod folders, highest priority first; `+` enabled, `-` disabled, `*` unmanaged
- `ModOrganizer.ini` — selected profile, game path, optional directory overrides (`@ByteArray(...)` values handled)

Physical file resolution mirrors MO2 priority: `overwrite/` first, then enabled mods in modlist order, then the game `Data` folder. Plugins absent from `plugins.txt` but present in `loadorder.txt` are force-loaded base/CC content and treated as always enabled.

## Tools

| Tool | What it does |
| --- | --- |
| `search_records` | Plain language → FormKey: substring search over editor IDs and in-game names for one record type, with conflict counts |
| `read_record` | Dumps all fields of one record as rendered values — winning version by default, or any plugin's version via `fromPlugin` |
| `list_profiles` | Lists MO2 profiles and which is selected |
| `list_load_order` | Resolved load order with source mod + physical path per plugin. Paged (`offset`/`limit`), filterable (`filter`), `includeDisabled` |
| `get_plugin_header` | Opens one plugin with Mutagen (read-only overlay): author, masters, record count, ESM/ESL flags |
| `list_record_types` | The supported record types, with aliases |
| `get_conflicts` | Override chains for one record type across the whole load order: which plugins touch each record and who wins. Filters: `plugin`, `editorIdFilter`; paged. First call opens every enabled plugin (cached afterwards; `reload` to refresh after MO2 changes) |
| `diff_record` | Field-level diff of one record (by FormKey or editor ID) across its override chain: which fields change, every value transition, who supplies the final value, which overrides are ITMs |
| `compare_records` | Side-by-side diff of two *different* records' winning versions (new item vs reference) — only differing fields by default |
| `create_patch` | Builds a conflict-resolution .esp: forwards each record's winning override, then applies per-field selections from other plugins in the chain ("damage from A, keywords from B") |
| `adapt_record` | Integration/adaptation: copies integrated state from a well-established reference record onto new records of the same type — additive keyword merge (default) and/or wholesale field copies. Reads the reference's winning override, so Synthesis/KID framework outputs are included automatically |
| `set_record_fields` | Direct editing ("type into the xEdit cell"): set fields to explicit values (numbers, text, enums/flags, form links, null) and add/remove keywords by name |
| `read_recipe` | Decodes a crafting recipe (COBJ) into plain terms — output item + count, workbench station, ingredients with quantities, conditions — instead of the raw COBJ field blob. `forItem` does the reverse lookup: every recipe that *produces* a given item ("how is the iron sword crafted?") |
| `write_recipe` | Creates a new recipe or edits one: sets output/count/workbench and builds the structured ingredient and condition lists `set_record_fields` can't (perk gates and any condition function) |
| `forward_recipe` | Recipe-aware conflict resolution: forwards the winning COBJ, then optionally takes whole components (ingredients, conditions, workbench, output) from a chosen plugin in the override chain |
| `adapt_recipe` | Gives a new item a recipe modeled on a comparable item's: clones every recipe that produces the reference (e.g. both the forge *and* tempering recipes) onto the new item — the recipe analog of `adapt_record` |
| `find_references` | Reverse lookup: which leveled lists, NPCs, outfits, containers, recipes, or form lists reference a record — "how does this item enter the game world?" |
| `add_to_leveled_lists` | Distribution: adds an item to leveled lists, either explicitly or by mirroring a comparable item's placements (same lists, levels, counts). Additive |
| `read_leveled_list` | Decodes a leveled list (LVLI/LVLN) into chance-none %, flags, and entries (reference + level + count, with sublists flagged) — and with `flatten` recursively expands nested sublists to the concrete leaf items that can actually drop, with cycle detection |
| `audit_leveled_lists` | Health scan of every leveled list: empty lists, null/dangling entry references, circular sublist nesting, and runaway depth — the breakages behind silent loot/spawn bugs |
| `create_leveled_list` | Builds a brand-new LVLI/LVLN from scratch (entries, flags, chance-none, optional `mirrorList` to clone a reference list) and returns its FormKey for distribution elsewhere |
| `remove_from_leveled_lists` | Inverse of `add_to_leveled_lists`: removes an item's entries from leveled lists (all, or named lists) to stop it being distributed. The patch loads late to win |
| `find_world_placements` | Finds where a base object is actually placed in the world — interior/exterior cells, worldspace, grid coords, world position, and whether already disabled — the cell/WRLD coverage `find_references` lacks |
| `summarize_worldspace_footprint` | Summarizes a plugin's world placement footprint: new references vs overrides, grouped by worldspace, with object/NPC counts, distinct cells, and samples — "what does this mod add to Tamriel?" |
| `remove_from_world_placements` | Targeted complement to `disable_plugin_placements`: sets Initially Disabled on the world placements of one base object, optionally scoped to a source plugin and/or worldspace. Non-destructive; the patch loads late |
| `get_distribution_rules` | Parses SPID (`*_DISTR.ini`) and KID (`*_KID.ini`) configs across enabled mod folders — the runtime distribution rules invisible to plugin tools. Substring-searchable, paged |
| `disable_plugin_placements` | "Patches out" a spawn mod that other patches require as a master: overrides the winning version of every placement originating in it and sets Initially Disabled. The plugin and its master role stay intact; its spawns never appear |
| `audit_load_order` | Health scan: missing/disabled/out-of-order masters, missing files, parse failures, ESL-flag candidates (header heuristic), full/light slot usage vs the 254 limit |
| `save_load_order_snapshot` | Persists the current load order (names, enabled state, sources, file sizes/timestamps) as JSON in the staging area |
| `compare_load_order_snapshots` | Diffs a snapshot against current state (or another snapshot): added/removed/enabled/source/content changes plus genuine order moves (LIS-based, insertion-tolerant) |

## Safety model

Read tools parse profile files as text and open plugins as memory-mapped binary overlays — nothing is ever written. The eleven write tools (`create_patch`, `adapt_record`, `set_record_fields`, `add_to_leveled_lists`, `remove_from_leveled_lists`, `create_leveled_list`, `disable_plugin_placements`, `remove_from_world_placements`, `write_recipe`, `forward_recipe`, `adapt_recipe`) follow strict rules:

- **Dry-run by default.** Nothing is written until an explicit `dryRun=false`, and every dry-run response includes a `userReview` digest of the concrete changes for the user to approve.
- **Staging only — no exceptions.** Every write lands in the fixed staging folder `<MO2 root>\SkyrimPatcherMcp\output\`. There is no way to redirect output into `mods\`, `overwrite\`, or the game folder. Installing a generated patch is always a manual MO2 step.
- **Your files are never touched.** `plugins.txt`/`modlist.txt`/`loadorder.txt` are never modified; existing plugins (yours *or* this server's previously installed patches) are only ever read, never rewritten in place; a patch name may not collide with an active plugin unless you're revising your own patch (see below); overwriting a staged file requires `overwriteExisting=true` and makes a timestamped backup first.
- **Not while the game is running.** All tools refuse to read or write when `SkyrimSE.exe` is detected.

### Updating previous patches

All write tools accept `updateExisting=true` to revise a patch this server previously created instead of producing a new .esp. Safety rests on a provenance marker: every patch is written with a known header author, and update mode verifies that marker before reading anything — patches authored by anyone else (i.e. your own mods) are refused, preserving the "never modify existing plugins" invariant for all foreign files. The existing patch — whether installed in the load order or still staged — is loaded fully into memory as the base and new operations apply on top, but **the revised copy is always written to the staging folder**, never back over an installed file. If you'd already installed the patch in MO2, overwrite the installed copy with the new staged one yourself (and never while the game is running). Re-running over an existing *staged* file makes a timestamped backup first.

The record-*creating* tools (`create_leveled_list`, `write_recipe` in create mode, `adapt_recipe`) additionally guard against silent duplication under `updateExisting=true`: if the base patch already carries a record with the same editor ID, the call is refused (`duplicate_editor_id`) rather than appending a second copy under a fresh FormKey. Pick a different editor ID, or edit the existing record in place instead.

### Agent judgment-call policy

The server pushes a consultation policy to agents at three levels: the MCP server instructions contain a standing "ask the user first" rule for any value reflecting agent inference rather than explicit instruction or verbatim reference copy (armor class, stats, value, slots, balance decisions); each write tool's description repeats the directive at call time; and every dry-run response includes a `userReview` block listing the concrete items to confirm before `dryRun=false`.

## Semantics notes

**Patching** (`create_patch`): per record, the winning override is pulled into the patch via `GetOrAddAsOverride`, then each selected field is copied from its chosen source plugin with a single-field Loqui translation mask (`DeepCopyIn`) — the standard "merge the winners" patch xEdit users build by hand. Field names are exactly those reported by `diff_record`. Masters are emitted in live load-order sequence.

**Adaptation** (`adapt_record`): for integrating new items into keyword-driven modpacks, the reference record's *winning override* is read — by definition the final integrated state, because framework distribution outputs (Synthesis patches, KID-generated plugins, etc.) sit late in the load order and win. Keywords merge additively (the target's own tags survive); fields listed in `fields` are copied wholesale. Multiple targets can adapt from one reference in a single patch. Also check `get_distribution_rules` — if an existing SPID/KID rule already covers the new item, no plugin patch may be needed at all.

**Recipes** (`read_recipe` / `write_recipe` / `forward_recipe` / `adapt_recipe`): Constructible Object (COBJ) records are decoded into the vocabulary a recipe actually has — an output item produced in some count, at a workbench station (a keyword), from an ingredient list, gated by conditions — so an agent never has to reverse-engineer the raw `Items`/`Conditions`/`CreatedObject`/`WorkbenchKeyword` layout or Skyrim's per-function condition-data types. FormKeys are resolved to editor IDs and in-game names via a load-order link cache. `read_recipe` also does reverse lookup (recipes that *produce* an item, the usual question). `write_recipe` builds the structured ingredient/condition lists that text-based `set_record_fields` cannot, and supports the full condition system (any function/operator/value/parameters, e.g. a `HasPerk` gate); creating a recipe adds a brand-new COBJ record to the patch (not an override). `forward_recipe` is the recipe-aware analog of `create_patch` (component-level source selection). `adapt_recipe` clones every recipe producing a comparable reference item — often both a forge and a tempering recipe — onto a new item via Loqui `DeepCopyIn`, then repoints the output; it's the recipe analog of `adapt_record`. Same staging/dry-run safety model as every other write tool.

**Leveled lists** (`read_leveled_list` / `audit_leveled_lists` / `create_leveled_list` / `remove_from_leveled_lists`): LVLI and LVLN records are decoded into their real shape — a chance-none percentage (Mutagen's 0..1 `Percent` rendered as 0–100), the flag bitfield by name, and entries of (reference, level, count) where a reference may itself be a leveled list of the same kind (a sublist). `read_leveled_list` with `flatten` walks that nesting to the concrete leaf records that can actually appear, tracking the lowest level each leaf shows up at and refusing to follow cycles. `audit_leveled_lists` scans every winning list for empty lists, null/dangling references, circular nesting, and excessive depth. `create_leveled_list` adds a brand-new list (optionally cloned from a reference via `mirrorList`) and returns its FormKey; `remove_from_leveled_lists` forwards each affected winning list and drops the item's entries. Together with the additive `add_to_leveled_lists`, these cover read, audit, build, add, and remove.

**World-space placements** (`find_world_placements` / `summarize_worldspace_footprint` / `remove_from_world_placements`): the hand-placed half of distribution lives in the CELL/WRLD block hierarchy rather than in records the generic tools reach. A single structural traversal (interior cells under `mod.Cells`, exterior cells under `Worldspace.SubCells` + `TopCell`, reading each cell's persistent and temporary references) yields placement "hits" carrying the placed reference, the base object it instantiates, and its cell/worldspace/grid/position. `find_world_placements` answers "where is this object placed?", `summarize_worldspace_footprint` answers "what does this plugin add to the world?" (new references vs overrides), and `remove_from_world_placements` non-destructively sets Initially Disabled on a chosen base object's placements (winning context preserved, like `disable_plugin_placements` but scoped to one object). The first such call indexes the whole load order and is slow on large modlists.

**Conflicts**: a "conflict" = a FormKey defined/overridden by 2+ plugins (an override chain), including harmless identical-to-master overrides — use `diff_record` to separate real conflicts from ITMs. The full load order is opened as lazy binary overlays and cached in-process per (root, profile); the first record-scanning call does the real work, subsequent calls reuse it. The cache does not watch the disk — pass `reload=true` after changing anything in MO2.

**Diffing**: `diff_record` reflects over the record's Mutagen getter interface, renders each field to a canonical string (form links as FormKeys, collections truncated with counts, byte blobs as lengths, nested structures recursively), and compares strings. Bookkeeping fields (FormVersion, VersionControl, etc.) are excluded.

**Record types**: a curated set of 23 top-level groups (see `list_record_types`) plus placed NPCs/objects, read across the CELL/WRLD hierarchy for `disable_plugin_placements`, `find_world_placements`, `summarize_worldspace_footprint`, and `remove_from_world_placements`. Cell/worldspace *record* edits (interior lighting, music, water) are not yet supported — the worldspace tools read placements and toggle the Initially-Disabled header flag, they do not edit cell records.

## Pinned versions — read before bumping

- `ModelContextProtocol` **1.3.0** (stable). Hosting pattern: `AddMcpServer().WithStdioServerTransport().WithToolsFromAssembly()`, attribute-based tools (`[McpServerToolType]` / `[McpServerTool]`).
- `Mutagen.Bethesda.Skyrim` **0.53.1**. Mutagen is pre-1.0 and code-generated — API names used here were written against this version. If a build after bumping reports missing members, fix against the installed version's IntelliSense rather than reverting blindly.

## Roadmap

1. Leveled-list merging (bashed-patch-style union across an override chain) — reading, auditing, authoring, adding to, and removing from leveled lists now ship (`read_leveled_list`, `audit_leveled_lists`, `create_leveled_list`, `add_to_leveled_lists`, `remove_from_leveled_lists`); the remaining piece is automatic union of an override chain
2. Cell/worldspace record edits (lighting, music, water) via Mutagen's contexts API — world-space *placement* analysis and non-destructive removal now ship (`find_world_placements`, `summarize_worldspace_footprint`, `remove_from_world_placements`); editing cell records themselves is still open
3. Duplicate-as-new-record for item variants (crafting-recipe reading, authoring, forwarding, and adaptation now ship — see the `*_recipe` tools)
4. Asset verification (do a record's mesh/texture paths resolve across mod folders?)
5. Optional xEdit shell-out (QuickAutoClean) as a separate, clearly-labeled tool
