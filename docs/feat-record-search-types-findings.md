# Findings: `feat/record-search-types` (sensitive-gated lookup record types)

**Evaluated:** 2026-07-02 · **Verdict:** works end-to-end, kept as a local preview branch.

## What this branch is

- Upstream commit **`5ac0cfb` "Add sensitive-gated lookup record types"** by **Gerkinfeltser**
  (author date 2026-06-18), pushed to `origin/feat-record-search-types`.
- Local branch `feat/record-search-types` = that commit **rebased cleanly onto our `main`**
  (i.e. it sits on top of the merged `fix/write-gate-and-duplicate-guards` work).
- **Not merged into `upstream/main`** as of the eval date — it is upstream's own unmerged WIP.
  Treat the `allowSensitiveWritesFor` API as provisional until upstream lands it.

## What it adds

Five new **NPC-generation / support** record types, all flagged `requiresSensitiveWriteOptIn: true`:

| Type | Signature | Aliases |
| --- | --- | --- |
| VoiceType | `VTYP` | voice, voices, vtyp, voicetype |
| Package | `PACK` | pack, aiPackage, aiPackages |
| HeadPart | `HDPT` | headparts, headpart, hdpt |
| ColorRecord | `CLFM` | color, colors, clfm, colorrecord |
| Class | `CLAS` | classes, clas |

Registry count goes **23 → 28** top-level types.

### The design idea — a "sensitive write opt-in" tier

These records are high-blast-radius: one edit cascades to every NPC that references it. So the
branch adds a second safety tier on top of the existing dry-run/staging model:

- `RecordKind` refactored from a `record` into a `class` carrying `RequiresSensitiveWriteOptIn`
  and an `EnsureWritable()` guard that fires inside `GetOrAddAsOverride` / `DeepCopyIn`.
- **Reads/lookups are never gated** — `search_records`, `read_record`, `diff_record`,
  `get_conflicts` work unchanged. The gate is on **writes only**.
- The generic write tools (`create_patch`, `adapt_record`, `set_record_fields`) gain a
  `allowSensitiveWritesFor` parameter (e.g. `["VoiceType"]` or `["VTYP"]`). Only named types
  become write-enabled; anything else throws `sensitive_write_requires_opt_in`.
- Dry-run responses surface `sensitiveRecordTypesTouched` / `sensitiveWritesAllowedFor` and
  prefix sensitive edits with `SENSITIVE:` in the `userReview` digest.
- `list_record_types` now reports `requiresSensitiveWriteOptIn` per type.

Files touched: `Engine/RecordTypeRegistry.cs`, `Engine/PatchBuilder.cs`, `Tools/PatchTools.cs`,
`Tools/ConflictTools.cs`, `README.md` (172 insertions).

## Verification performed (2026-07-02)

1. **Builds:** `dotnet build -c Release` → succeeded, 0 warnings, 0 errors.
2. **Rebase:** applied onto current `main` with no conflicts (orthogonal to the process-wide
   write lock from `fix/write-gate-and-duplicate-guards`).
3. **`list_record_types`** (live MCP): 28 types; the five above report
   `requiresSensitiveWriteOptIn: true`, every pre-existing type reports `false`.
4. **Read side ungated:** `search_records` (VoiceType, "Male") → 126 matches; `read_record` on
   `DLC1MaleUniqueDexion` (`0181C3:Dawnguard.esm`) → full field dump. No opt-in needed.
5. **Write gate fires:** `set_record_fields` on that VoiceType **without** `allowSensitiveWritesFor`
   → `{"error":true,"reason":"sensitive_write_requires_opt_in"}`.
6. **Write gate passes with opt-in:** same call **with** `allowSensitiveWritesFor:["VoiceType"]`,
   `dryRun:true` → preview only (`written:false`); `Flags="1"` rendered back as `AllowDefaultDialog`;
   response echoed `sensitiveWritesAllowedFor:["VoiceType"]` and marked the edit `SENSITIVE:`.

Net: reads open, writes gated precisely to the five types, nothing else regressed. Nothing was
ever written to disk.

## How to revive this branch later

If upstream abandons it and we want the feature:

```sh
git checkout feat/record-search-types      # this branch (pushed to origin)
git rebase main                            # re-base onto whatever main is by then
dotnet build -c Release
```

The registered MCP server points at `bin/Release/net8.0/SkyrimPatcherMcp.exe`, so a client
reconnect after building this branch runs it directly (kill the exe / disconnect the client
before rebuilding — a connected client locks the binary).
