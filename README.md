# CKGuard: world-bound characters for Core Keeper dedicated servers

[繁體中文說明](README.zh-TW.md)

In Core Keeper, a character can move between worlds. Anyone can bring a max-level character and a bag of end-game gear from single-player into your server, or take your server's loot out to another world. On a server where friends want to progress together, that ruins the pace for everyone else.

CKGuard is a **server-only** mod that ties characters to one world:

- **First join:** a character the world has never seen must be **brand new**. It must never have entered any world, and must have no XP, items, coins, souls or talents. Anything else is turned away **before** it enters the world.
- **Coming back:** outside gains don't come in. If a bound character played somewhere else and returns with more items, XP, coins or souls than this world's record, the surplus is removed. What it lost outside is **not** given back.
- **Logging:** every join, leave and change is written to the server log as one-line records that your own scripts can read.

Players don't install anything. The mod is `requiredOn: 2` (server only), so vanilla clients connect as usual.

> **Status: experimental.** It runs on one live server (about 10 players) on Core Keeper **1.3.1.1-93a1** (the 1.3.1.1 hotfix), and before that on 1.3.1.0-bf08. The table under [What has been tested](#what-has-been-tested) shows which paths have been exercised in-game. Read it before you rely on this mod.

## Contents

- [Install](#install)
- [Check that it works](#check-that-it-works)
- [Configuration](#configuration)
- [Rules in detail](#rules-in-detail)
- [Files it keeps](#files-it-keeps)
- [Log format](#log-format)
- [Game updates](#game-updates)
- [What has been tested](#what-has-been-tested)
- [Limitations](#limitations)
- [How it works](#how-it-works)

## Install

1. Copy the `CKGuard` folder into the server's mod folder:
   `<server install>/CoreKeeperServer_Data/StreamingAssets/Mods/CKGuard/`
   It must contain `ModManifest.json` and `Scripts/CKGuard.cs`, `Scripts/CKBind.cs`.
2. Restart the server. Mods are compiled at startup.

**Docker (`escaping/core-keeper-dedicated`).** That image deletes `StreamingAssets/Mods` on every start, so mount the mod read-only instead of copying it:

```yaml
volumes:
  - ./server-files:/home/steam/core-keeper-dedicated
  - ./server-data:/home/steam/core-keeper-data
  - ./mods/CKGuard:/home/steam/core-keeper-dedicated/CoreKeeperServer_Data/StreamingAssets/Mods/CKGuard:ro
```

**Start it on a new world.** With the default `first_join = new`, characters already in an existing world have no record and will be refused. To add CKGuard to a world that is already being played, set `first_join = any` (see [Configuration](#configuration)). Each existing character's state at its next join then becomes its baseline.

## Check that it works

After a restart, the server log should contain:

```
Successfully compiled CKGuard safetyCheck=True
[CKGuard] 1 hello t=... ver=0.4.0 poll=1 snap=60
[CKGuard] 1 bind t=... act=ready world=<world guid> records=0 loaded=1 order=ok ver=1.3.1.1-93a1 tested=1 enforce=1 first_join=new on_gain=restore refund=0
```

- `order=ok`: the check runs before the game handles the join. Anything else means it cannot block joins.
- `loaded=1`: the records file was read. Anything else means every join is refused (`why=not_ready`).
- `enforce=1`: binding is active. With `enforce=0`, the `off=` field says why (`version` or `config`).

If `Successfully compiled CKGuard` is missing, the mod did not compile, usually after a game update, and **the server runs without protection**. Watch for that line.

## Configuration

CKGuard keeps its files in the `mods` folder **inside the server's data folder**. That is the folder that holds `worlds/` and `ServerConfig.json`, and its `mods/` subfolder has a `README.txt` saying "This directory is used for mod configuration files". The mod code itself does not go there.

`mods/CKGuard/config.ini` is created with the defaults on first start. It is read once when the world loads, so restart the server after editing.

| Setting | Default | Values |
|---|---|---|
| `bind_enabled` | `true` | `false`: joins are not checked. CKGuard keeps logging. |
| `first_join` | `new` | `new`: an unknown character must be brand new. `any`: accept it as it is; its state at that join becomes its baseline. Use `any` for a world that is already being played. |
| `on_outside_gain` | `restore` | `restore`: the character joins and outside gains are removed. `reject`: the join is refused if the character brings outside items, a higher skill level, new souls or too many talent points. Smaller surpluses (XP within a level, coins) are set back silently, because a server crash can leave a client slightly ahead of the last saved record. |
| `refund_outside_losses` | `false` | `false`: losses made outside stand; lost items are taken out of the server's copy too. `true`: the server record is given back (items, XP, coins, souls). |
| `on_untested_version` | `disable` | What to do on a game version this build was not tested on. `disable`: binding is off for that run and the log says why. `enforce`: keep binding on. |
| `extra_tested_versions` | *(empty)* | Comma-separated versions you have tested yourself, exactly as the `Game version:` line in the server log shows them. A trailing `*` matches a prefix, e.g. `1.3.1.*`. |

**Instant off switch.** Create an empty file `mods/CKGuard/bind-off`. It is checked on every join, so no restart is needed. Delete it to turn binding back on.

While binding is off (`bind-off`, `bind_enabled = false`, or an untested version), joins behave as in vanilla. A character with no record is still bound with its current state, so it is not refused once binding comes back on.

## Rules in detail

### First join (`first_join = new`)

A character with no record may enter only if **all** of these hold:

| Check | Field in the character data |
|---|---|
| Never entered any world | `serverConnectCount == 0` |
| No skill XP | every skill value is 0 |
| No items | empty inventory |
| No ancient coins | `coinAmount == 0` |
| No souls | `collectedSouls` is empty |
| No talent points spent | every talent tree is at 0 |

A brand-new character really does arrive empty. The game grants the starter kit and the background's starting skill on the client, *after* the first join.

A refused character is disconnected before the game creates anything for it. The player only sees that the connection failed, so tell your players the rule.

### Coming back (bound characters)

| Kind | Above this world's record (outside gain) | Below it (outside loss) |
|---|---|---|
| Inventory | Never enters. The server's copy is used. | Taken out of the server's copy too (not refunded). |
| Skill XP | Set back to the record | Kept as the client has it |
| Ancient coins | Set back to the record | Kept |
| Souls | Set back to the record | Kept |
| Talent points | If more are spent than the (restored) level allows, that tree is reset. The client is told to refund the points, like a paid reset. | — |

"Below" becomes "given back" with `refund_outside_losses = true`. "Above" becomes "refuse the join" with `on_outside_gain = reject`.

Inventory exceptions:

- **Crash rollback.** The client last played in this server session, but the world save is older because the server crashed. The server's copy is kept whole, as in vanilla.
- **Gear changed outside.** A non-stackable item the client still has under another variation, e.g. upgraded elsewhere, keeps the server's version. It is not removed.
- **Bags and pouches** are never taken out, because they add inventory slots that may still hold items.
- **No valid session.** If the client sends no valid `lastActiveSession` and its inventory differs from the server's, the join is refused (`why=inv_unverifiable`).

## Files it keeps

All of these are in `<server data>/mods/CKGuard/`:

| File | What |
|---|---|
| `config.ini` | Settings (see above) |
| `bind-<world guid>.txt` | One line per bound character: `cid boundAt updated sid name xp(12) coins soulMask`. Each world has its own file, so a new world starts empty. It is saved every 10 s while someone is online, on every leave, and at shutdown. |
| `bind-off` | Optional off switch |

**To unbind a character** (so it can join again as a new character, or is re-baselined with `first_join = any`), stop the server and delete its line from the `bind-*.txt` file.

## Log format

Every record is one line in the server log:

```
[CKGuard] 1 <event> key=value key=value ...
```

- Match the lines with `grep -a '^\[CKGuard\] 1 '`.
- Values never contain spaces; split each token on the **first** `=`.
- Text values (`name`, `oname`, `msg`) are percent-encoded UTF-8.
- Lists are comma-separated. `?` means unknown. `t` is UTC unix seconds.

Item tokens are `<ObjectID>[.<variation>]:<amount>` for stackable items and `<ObjectID>[.<variation>]#<slots>` for non-stackable ones. For upgradeable gear, the variation is the upgrade level.

### Observer events (CKGuard)

| Event | Meaning |
|---|---|
| `hello` | The mod loaded (`ver`). |
| `world` | The world finished loading (`sess`, `chars`). |
| `item` | A dictionary entry (`id name rarity lvl type stack`), written before the first line that uses that item. |
| `stored` | An offline character found in the world save. Items only. |
| `join` | A character entered (`pre inv gain skillup`). |
| `snap` | The state of an online character, at most every 60 s, and only if it changed. |
| `leave` | A character left. |
| `gone` | An offline character entity disappeared. |
| `err` | An exception. |

Character fields, in order: `t cid name sid plat oname ctype lv xp coins souls slots ih items`. The full specification is at the top of [`CKGuard/Scripts/CKGuard.cs`](CKGuard/Scripts/CKGuard.cs).

### Binding events (CKBind), `[CKGuard] 1 bind ... act=<act>`

| `act` | Meaning |
|---|---|
| `ready` | Startup status (see [Check that it works](#check-that-it-works)). |
| `bind` | A character was bound. `baseline=<reasons>`: it was not new (`first_join = any`). `again=1`: re-bound after an unfinished first join. |
| `reject` | The join was refused. `why=` holds the reasons joined with `+`: `played`, `skills`, `items`, `coins`, `souls`, `talents`, `no_record`, `no_entity`, `inv_unverifiable`, `not_ready`, `gain_items`, `gain_levels`, `gain_talents`, `gain_souls`. Also `lv ncc coins souls [extra] items`. |
| `allow` | A bound character came back. `inv=same\|kept\|rollback`; `lost=` items that never entered; `gone=` items taken out; `restore=` and `refund=` skills set down or up (`<skill>:<clientLv>><recordLv>`); `talents=`, `coins=`, `souls=`. |
| `restored` | What was actually set back on the server after the join. |
| `talents` | Talent-tree resets sent to the client. |
| `off` | Binding is off (`why=file\|config\|version`). `bound=1`: the character was given a baseline record. |
| `err` | An exception, or a problem in `config.ini`. |

Skill index order: Mining, Running, Melee, Vitality, Crafting, Range, Gardening, Fishing, Cooking, Magic, Summoning, Explosives.

The mod sends nothing to Discord or anywhere else. To get notifications, have a script follow the log (for example from cron, remembering the byte offset) and post the lines you care about.

## Game updates

CKBind reads internal game data: the join request, the character save format and the talent-point formula. After a game update:

- If the code no longer compiles, the mod is not loaded and **the server runs without protection**. `Successfully compiled CKGuard` is missing from the log.
- If it compiles but the version is not in the tested list, binding switches itself off for that run (`act=ready ... enforce=0 off=version`). Test a few joins, then add the version to `extra_tested_versions`.

## What has been tested

Tested in-game on 1.3.1.0-bf08 (one server, about 10 players). It also runs on 1.3.1.1-93a1 (the 1.3.1.1 hotfix); the game code CKBind relies on is identical in both builds:

- ✅ An old character was refused (`why=played+skills+items+talents`); new characters were bound.
- ✅ A bound character that played single-player and came back: outside items never entered (`inv=kept`), and XP above the record was set back.
- ✅ Normal returns: `inv=same`, nothing changed.
- ✅ The system is ordered before the game's join handling (`order=ok`).

Compiled and loaded, but **not yet exercised by a real join**:

- ⚠️ Taking outside losses out of the server's inventory (0.3.0)
- ⚠️ Talent-tree reset
- ⚠️ `first_join = any`, `on_outside_gain = reject`, `refund_outside_losses = true`
- ⚠️ The version check on an actual game update

## Limitations

- **Version-bound.** Built and tested on Core Keeper 1.3.1.x. See [Game updates](#game-updates).
- **Fail-open.** If the mod fails to compile or is switched off, joins behave as in vanilla.
- **Item metadata.** Inventories are compared as a multiset of (ObjectID, variation, amount). Durability, pet XP and other per-item data are not compared; the server's copy of those is used.
- **Records are per world and stored next to it.** Moving a world file to another server without its `bind-<guid>.txt` makes every character "unknown".
- **Steam ID** (`sid`) is the ID the client reports. The authenticated ID is only in the game's own `Successful authentication` log lines.
- The player is never told why a join was refused. Only the server log knows.

## How it works

- `CKBindSystem` is an ECS `SystemBase` in `BeginSimulationSystemGroup`, ordered **before** the game's `StartGameRPCSystem`. The mod loader does not create mod systems by itself, so CKGuard adds it to the server world when the world appears.
- The client sends its whole character save in chunks (`StartGameRPC`). CKBind puts the chunks together the same way the game does and deserializes them with `SaveManager.GetCharacterDataFromSerialized`. It decides when the last chunk arrives.
- **Refuse.** It destroys the final RPC entity, so the game never spawns the character, and adds `NetworkStreamRequestDisconnect` to the connection.
- **Inventory.** The game keeps the server's inventory when the client's `lastActiveSession` matches the player entity's `PlayerLastSessionCD`. CKBind sets the disabled entity's value to the client's session, and first takes out of the server's copy what the client no longer has.
- **XP, coins and souls.** After the game applies the client's values, CKBind sets the entity's `SkillBuffer` and skill conditions, `CoinAmountCD`, and the souls buffers back to the record. The client copies the server's skill values into its own save, so the change sticks.
- **Records.** Records are written through `API.ConfigFilesystem`. The mod uses no Harmony patches and passes the game's script safety check (`safetyCheck=True`).

## License

[MIT](LICENSE)
