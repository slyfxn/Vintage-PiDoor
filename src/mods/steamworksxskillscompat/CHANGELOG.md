# Changelog

## 1.0.0 (2026-12-26)
- Initial server-only release (`mod/steamworksxskillscompat`).
- Added `BESteamForge` Metalworking bonus integration (`Blacksmith`, `Duplicator`, `HammerExpert`, `HeatingHits`, `MetalRecovery`, safe `FinishingTouch`).
- Added `BESteamSmelter` online-owner integration (`BloomeryExpert` speed bonus, `Smelter` non-combustible cassette casting 1-unit input refund).
- Explicitly excludes XP awarding and offline queueing until v1.1.0 balancing.
- Uses cached runtime reflection + dynamic Harmony patches with zero compile-time references to third-party mod DLLs.
