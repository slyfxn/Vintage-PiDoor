# Auto Keep Alive (`autokeepalive`)

Server-only Vintage Story v1.22.7 (`.NET 10`) mod that automatically keeps chunk columns loaded while configured autonomous machines are actively running, then cleanly unloads them once idle or removed.

No client installation is required (`"side": "Server"`, `"requiredOnClient": false`).

## Default Config (`ModConfig/autokeepalive.json`)

Generated automatically on first server start:

```json
{
  "Enabled": true,
  "SweepIntervalMs": 10000,
  "UnloadClearanceBlocks": 320,
  "BorderMarginBlocks": 4,
  "IdleGraceSeconds": 30,
  "MaxKeptTargets": 16,
  "Targets": [
    {
      "TypeName": "AlegacySteamworks.Modules.Blueprints.BEDrillRig",
      "Enabled": true,
      "BorderMarginBlocks": 4,
      "ActiveProperties": [
        {
          "Property": "State",
          "EqualsAny": ["Working"]
        }
      ]
    }
  ]
}
```

### Extending to Other Machines
Add another entry to `Targets` with the full CLR type name of any `BlockEntity` subclass and one or more readable instance properties/fields in `ActiveProperties`. No hard DLL dependency or recompilation is required. Missing mod types are safely skipped with an informational log message.

## Commands
- `/autokeepalive status` — Shows enabled state, kept count, and limit (`controlserver` also sees target list, coordinates, idle age, and chunk columns).
- `/autokeepalive reload` — Reloads `ModConfig/autokeepalive.json` and re-evaluates rules (`controlserver`).
- `/autokeepalive clear` — Releases all kept chunk columns (respecting `UnloadClearanceBlocks`) and clears the saved list (`controlserver`).

## Building
```powershell
dotnet build src/mods/autokeepalive/AutoKeepAlive.csproj -c Release -p:VintageStoryDir="F:\Games\Vintagestory"
```
Package `modinfo.json` and `bin/Release/autokeepalive.dll` flat at the root of `autokeepalive_1.0.0.zip`, then deploy to the server's `/data/Mods`.
