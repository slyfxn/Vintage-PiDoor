# Steamworks xSkills Compat

Server-only Vintage Story v1.22.7 compatibility mod that applies `xSkills Fork` (`xLeveling`) **Metalworking** specialization bonuses to `Alegacy Steamworks` machines.

## v1.0.0 Scope
- **Server-only** (`requiredOnClient: false`). Players do not need to download anything.
- **Bonuses only (no XP awarding yet).** XP balancing is intentionally deferred to v1.1.0.
- **Online players only.** No offline queueing or offline bonuses.
- **Zero compile-time dependency on third-party mod DLLs.** Uses cached runtime reflection and dynamic Harmony patches; never touches `ArcanumLib` or `Initialize` methods.

### Supported Machines (Phase 1)
- **`BESteamForge` (Steam Anvil):**
  - `Blacksmith` — quality & `xskillsBaseQuality` (×0.7 for quenchable items, respecting `MetalworkingConfig.qualitySteps`) and `forged` counter (`<= 200`).
  - `Duplicator` — clone chance (skips plates, `fromSafeQuenching`, and non-duplicatable combustibles via `Metalworking.IsDuplicatable`).
  - `HammerExpert` — durability refund for hammers based on tracked strikes.
  - `HeatingHits` — heats work item on strike (capped at melting point) and applies 15s cooldown delay.
  - `MetalRecovery` — returns `metalbit-*` from splits (scaled by `MetalRecoveryVoxelsPerSplit`, default `4`, because `ForgeGrid` is 32×6×32 vs vanilla 16×6×16). Skipped if the standalone `metalrecovery` mod is enabled.
  - `FinishingTouch` — safe excess-voxel trim only (never allows `current < required`).
- **`BESteamSmelter` (Steam Smelter):**
  - Tracks the active online owner in memory when a player changes tier (packet `1002`) or mold (packet `1003`); cleared on block break/removal.
  - `BloomeryExpert` — configurable progress speed bonus per tier (default `+10%`/tier) while owner is online.
  - `Smelter` — when casting into a cassette mold with non-combustible outputs, rolls a chance (from `Smelter` ability value × `SmelterRefundMultiplier`) to refund 1 unit of a consumed metallic (non-coke) input slot without exceeding `MaxStackSize`.

### Deferred to v1.1.0
- Balanced XP awarding across stations.
- `BEStampingPress`, `BEAssemblyBench`, `BEDraftingTable`, and `BEQuenchVat` (no direct vanilla xSkills specialization bonuses).
- Phase 2 machines (`BEGantryDrill`, `BEDrillRig`, `BEPanningMachine`, `BECharcoalKiln`, `BESteamStove`, `BESteamPress`, `BEUtilizer`).

## Configuration
Generated automatically at `ModConfig/steamworksxskillscompat.json`:
- `Enabled` (`true`)
- `IgnoreCreativeMode` (`true`)
- `DebugLogging` (`false`)
- `SteamForge`: per-ability toggles + `MetalRecoveryVoxelsPerSplit` (`4`)
- `SteamSmelter`: `Enabled`, `EnableSmelterInputRefund`, `SmelterRefundMultiplier` (`1.0`), `EnableBloomeryExpertSpeed`, `BloomeryExpertSpeedPerTier` (`0.10`)

## Build
```powershell
dotnet build -c Release
```
Only requires the base Vintage Story installation (`VINTAGE_STORY` or `F:\Games\Vintagestory`).
