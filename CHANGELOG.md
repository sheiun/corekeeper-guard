# Changelog

## 0.4.1 (source only, no release zip)

- Added `1.3.1.1-93a1`, the 1.3.1.1 hotfix, to the built-in tested versions, so binding stays on with that build without editing `extra_tested_versions`. The game code CKBind relies on is identical in 1.3.1.0-bf08 and 1.3.1.1-93a1. This covers StartGameRPCSystem, CharacterData, PlayerDisconnectSystem, SerializeWorldSystem, SaveSkillsSystem and PlayerCommand.

## 0.4.0

- Added `mods/CKGuard/config.ini`, created with the defaults on first start. Settings: `bind_enabled`, `first_join` (new|any), `on_outside_gain` (restore|reject), `refund_outside_losses`, `on_untested_version` (disable|enforce), `extra_tested_versions`.
- Added a game version check. On a version this build was not tested on, binding is off for that run unless `on_untested_version = enforce`.
- While binding is off (`bind-off`, config or version), characters with no record are still given a baseline record, so they are not refused when binding comes back.
- New log fields:
  - `ready`: `ver tested enforce [off] first_join on_gain refund`
  - `bind`: `baseline=`
  - `reject`: `extra=` and the `gain_*` reasons
  - `allow`: `refund=`
  - `off`: `why= [bound=1]`

## 0.3.0

- Changed: items a bound character lost outside this world are no longer given back. They are taken out of the server's copy before the character enters (`gone=` in `allow`).
- Kept as before:
  - gear changed outside under another variation keeps the server's version
  - bags and pouches are never taken out
  - after a crash rollback the server's copy stays whole

## 0.2.0

- Added CKBind (world-bound characters):
  - a character the world has never seen must be brand new
  - a bound character's inventory always comes from the server
  - skill XP, coins and souls above the record are set back
  - talent trees with too many points spent are reset

## 0.1.0

- CKGuard observer: log-only records of every join, leave and change (inventory, skills, coins, souls).
