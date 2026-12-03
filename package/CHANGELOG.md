# Changelog

## 1.0.4

Fixes found in a code review:

- Multiplayer: the server now shares every boss fight with all players, so spawns near a fight are blocked even when the player handling that area is too far back to see the boss.
- New `MaxRaidDelayMinutes` (default 15): a raid never waits longer than this, so a boss left alive near a base can't stop raids for good.
- A raid that was waiting when the world was saved no longer gets used up right at the next login, before anyone is in.
- Smaller multiplayer and log fixes. Players with 1.0.3 and 1.0.4 don't share fights with each other, so everyone should update.

## 1.0.3

- README: says that the mod was made with AI (Claude by Anthropic), as Thunderstore asks. The DLL carries the same note in its metadata. No gameplay changes.

## 1.0.2

- README: notes that multiplayer and dedicated servers haven't been tested yet. No code changes.

## 1.0.1

- Added a link for feedback and bug reports: [GitHub Issues](https://github.com/aetuss/UndisturbedBossFights/issues).

## 1.0.0

- First release: raids wait until a boss fight is over (`DelayRaids`), and no new creatures spawn near a boss fight (`BlockSpawnsNearFight`, `SpawnBlockRadius`).
- Server-to-client settings sync, `DebugLog`, `ubf_status` and `ubf_raidsoon` console commands.
