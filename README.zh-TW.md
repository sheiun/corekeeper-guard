# CKGuard：Core Keeper 專用伺服器的角色綁定 mod

[English](README.md)

Core Keeper 的角色可以在不同世界之間自由移動。有人可以把單機練滿的角色、一整包後期裝備帶進你的伺服器，也可以把伺服器上拿到的東西帶去別的世界。如果你和朋友想一起慢慢推進度，這會打亂大家的步調。

CKGuard 是**只裝在伺服器端**的 mod，會把角色綁在一個世界上：

- **第一次進入**：這個世界沒見過的角色必須是**全新角色**。它沒進過任何世界，也沒有經驗、物品、古代硬幣、靈魂或天賦。不符合的角色在**進入世界之前**就會被擋下。
- **回來時**：在外面得到的帶不進來。已綁定的角色去別處玩過再回來，比這個世界紀錄多出來的物品、經驗、硬幣、靈魂都會被拿掉。在外面失去的**不會補回**。
- **紀錄**：每次加入、離開和狀態變化，都會用單行格式寫進伺服器 log，方便你自己寫腳本讀取。

玩家不用裝任何東西。這是 `requiredOn: 2`（只在伺服器）的 mod，原版客戶端照常連線。

> **狀態：實驗性。** 目前在一台正式伺服器上運作（約 10 人），遊戲版本 **1.3.1.1-93a1**（1.3.1.1 hotfix），之前是 1.3.1.0-bf08。哪些功能真的在遊戲裡測過、哪些還沒，請看 [測試狀況](#測試狀況)。

## 安裝

1. 把 `CKGuard` 資料夾複製到伺服器的 mod 資料夾：
   `<伺服器安裝路徑>/CoreKeeperServer_Data/StreamingAssets/Mods/CKGuard/`
2. 重開伺服器。mod 會在啟動時編譯。

**Docker（`escaping/core-keeper-dedicated`）**：這個映像每次啟動都會刪掉 `StreamingAssets/Mods`，所以要用**唯讀掛載**，不要直接複製進去：

```yaml
volumes:
  - ./mods/CKGuard:/home/steam/core-keeper-dedicated/CoreKeeperServer_Data/StreamingAssets/Mods/CKGuard:ro
```

**建議在新世界使用。** 預設 `first_join = new` 時，已經在舊世界裡的角色沒有綁定紀錄，會被擋下。要在已經開始玩的世界上使用，請設 `first_join = any`。每個角色下次加入時的狀態就會成為它的基準。

## 確認有沒有正常運作

重開之後，伺服器 log 應該會有：

```
Successfully compiled CKGuard safetyCheck=True
[CKGuard] 1 hello t=... ver=0.4.0 ...
[CKGuard] 1 bind t=... act=ready ... loaded=1 order=ok ver=1.3.1.1-93a1 tested=1 enforce=1 ...
```

- `order=ok`：檢查排在遊戲處理加入之前。不是 ok 就擋不了人。
- `loaded=1`：綁定紀錄讀取成功。不是 1 的話，**所有人都會被擋下**。
- `enforce=1`：綁定正在運作。是 0 的話，`off=` 會說明原因（`version` 或 `config`）。

如果找不到 `Successfully compiled CKGuard`，代表 mod 沒有編譯成功（通常是遊戲更新造成的），**伺服器會在沒有保護的狀態下運作**。

## 設定

設定檔在伺服器**資料夾**（放 `worlds/` 和 `ServerConfig.json` 的那個資料夾）裡的 `mods/CKGuard/config.ini`。遊戲會在 `mods/` 裡放一個 `README.txt`，寫著「This directory is used for mod configuration files」，就是那個資料夾。

第一次啟動時會自動產生預設值的設定檔。設定只在世界載入時讀取一次，改完要重開伺服器。

| 設定 | 預設 | 說明 |
|---|---|---|
| `bind_enabled` | `true` | `false`：不檢查加入，CKGuard 照常記錄。 |
| `first_join` | `new` | `new`：沒見過的角色必須是全新角色。`any`：照單全收，以加入時的狀態當基準（適合已經玩一段時間的世界）。 |
| `on_outside_gain` | `restore` | `restore`：讓角色進來，外面得到的拿掉。`reject`：只要帶了外面的物品、技能等級更高、多了靈魂、天賦點數超過，就擋下來。差距較小的部分（同一等級內的經驗、硬幣）只會悄悄改回紀錄值，因為伺服器當機時，客戶端可能會比最後一次存檔多一點點。 |
| `refund_outside_losses` | `false` | `false`：外面失去的不補回，伺服器那份背包也會一起扣掉。`true`：照伺服器紀錄補回（物品、經驗、硬幣、靈魂）。 |
| `on_untested_version` | `disable` | 遇到沒測過的遊戲版本：`disable` 這次開機停用綁定並在 log 說明；`enforce` 照常綁定。 |
| `extra_tested_versions` | （空） | 你自己測過的版本，用逗號分隔，寫法要跟 log 裡的 `Game version:` 一模一樣。結尾加 `*` 代表前綴比對，例如 `1.3.1.*`。 |

**緊急關閉**：在 `mods/CKGuard/` 裡建立一個空檔案 `bind-off`，下一個加入的人就不會被檢查，不用重開。刪掉這個檔案就恢復。

綁定關閉期間，加入流程跟原版一樣。但沒有紀錄的角色仍然會以當下的狀態綁定，這樣恢復綁定後就不會被誤擋。

## 規則細節

### 第一次進入（`first_join = new`）
以下**全部**符合才放行：沒進過任何世界、所有技能經驗是 0、背包是空的、沒有古代硬幣、沒有靈魂、沒有點過天賦。

全新角色第一次進入時本來就是空的。開局物品和背景技能是遊戲在客戶端、第一次進入**之後**才給的。

被擋下的人只會看到「連線失敗」，請事先跟玩家說明規則。

### 已綁定的角色回來時

| 項目 | 比紀錄多（外面得到） | 比紀錄少（外面失去） |
|---|---|---|
| 背包 | 不會進來，用伺服器那份 | 伺服器那份也一起扣掉（不補回） |
| 技能經驗 | 改回紀錄 | 照客戶端的 |
| 古代硬幣 | 改回紀錄 | 照客戶端的 |
| 靈魂 | 改回紀錄 | 照客戶端的 |
| 天賦 | 已點的點數超過（還原後）等級允許的數量，就重置那棵天賦樹並把點數退還 | — |

- `refund_outside_losses = true` 時，「比紀錄少」的部分會補回。
- `on_outside_gain = reject` 時，「比紀錄多」會直接擋下。

背包的例外：
- **伺服器當機回溯**：照原版的處理，保留伺服器那份。
- **在外面強化過的裝備**：保留伺服器上的等級，不會整件消失。
- **擴充袋、收納袋**：不扣，因為它們提供的格子裡可能還放著東西。
- **客戶端沒有有效的連線紀錄**，而且背包又跟伺服器不同：擋下（`why=inv_unverifiable`）。

## 檔案

都在 `<伺服器資料夾>/mods/CKGuard/`：
- `config.ini`：設定。
- `bind-<世界 guid>.txt`：綁定紀錄，一個角色一行。每個世界各自一份，有人在線時每 10 秒存一次，離開和關機時也會存。
- `bind-off`：緊急關閉開關（選用）。

**解除某個角色的綁定**：先停伺服器，從 `bind-*.txt` 刪掉那一行。

## Log 格式
每筆紀錄是一行 `[CKGuard] 1 <事件> key=value ...`。完整說明請看 [英文版 README 的 Log format](README.md#log-format)，以及 `CKGuard.cs`、`CKBind.cs` 開頭的註解。

mod 本身**不會**發 Discord 或任何通知。要通知的話，自己寫腳本讀 log。

## 遊戲更新之後
- 編譯失敗：mod 不會載入，伺服器在**沒有保護**的狀態下運作。
- 能編譯、但版本不在清單裡：這次開機自動停用綁定（`enforce=0 off=version`）。實際測幾次加入沒問題後，把版本加進 `extra_tested_versions`。

## 測試狀況
在 1.3.1.0-bf08 的遊戲裡實際測過（1.3.1.1-93a1 hotfix 也在跑，CKBind 依賴的遊戲程式碼在兩個版本完全相同）：
- ✅ 舊角色被擋下、新角色綁定成功
- ✅ 綁定角色去單機玩再回來：外面的物品沒進來，多的經驗被改回
- ✅ 正常回來時不做任何變動
- ✅ 檢查排在遊戲處理加入之前

能編譯、能載入，但**還沒在遊戲裡實際觸發過**：
- ⚠️ 從伺服器背包扣掉外面失去的物品（0.3.0）
- ⚠️ 重置天賦樹
- ⚠️ `first_join = any`、`on_outside_gain = reject`、`refund_outside_losses = true`
- ⚠️ 遊戲真的更新時的版本檢查

## 授權
[MIT](LICENSE)
