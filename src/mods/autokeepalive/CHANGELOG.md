# autokeepalive

## 1.0.0
- Initial server-only automatic chunk keep-alive mod for Vintage Story v1.22.7 (.NET 10).
- Defaults to `AlegacySteamworks.Modules.Blueprints.BEDrillRig` (`State == Working`, `BorderMarginBlocks: 4`, `IdleGraceSeconds: 30`, `MaxKeptTargets: 16`).
- Config-driven target rules in `ModConfig/autokeepalive.json` with zero hard compile-time dependency on target mods.
- Uses `LoadChunkColumnPriority(..., KeepLoaded = true)` and `UnloadChunkColumn(...)` with player-proximity safety check (`UnloadClearanceBlocks: 320`).
- Added `/autokeepalive status`, `/autokeepalive reload`, and `/autokeepalive clear` commands.
