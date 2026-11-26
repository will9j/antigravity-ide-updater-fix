# antigravity-ide-updater-fix

[English](README.md) | **繁體中文**

Windows x64 的 Antigravity IDE 官方安裝包救援與背景更新防護工具。v1.1 起使用 **Google LLC 已驗簽安裝包直接覆蓋安裝**，保留官方更新器；發布版為包含 .NET 10 執行階段的單一 EXE。

## 適用情況

背景更新後 `Antigravity IDE.exe` 遺失、啟動出現 `CreateProcess` 代碼 2，或新版留在安裝目錄的 `_`。本機案例的日誌顯示更新器集中取得大量檔案控制代碼後中止，無法僅憑日誌確定中止原因。

本工具只處理 `applicationName=antigravity-ide` 的 IDE 安裝，不處理獨立的 Antigravity App。

## 使用

```powershell
.\dist\antigravity-ide-updater-fix.exe status --no-pause
.\dist\antigravity-ide-updater-fix.exe repair --installer-path 'C:\path\AntigravitySetup-stable-COMMIT.exe' --yes --no-pause
.\dist\antigravity-ide-updater-fix.exe prepare --yes --no-pause
.\dist\antigravity-ide-updater-fix.exe repair --ide-dir 'D:\Apps\AntigravityIDE' --installer-path 'C:\path\AntigravitySetup-stable-COMMIT.exe'
```

也可透過專案根目錄的 `.\antigravity-ide-updater-fix.cmd` 啟動腳本呼叫 `dist\antigravity-ide-updater-fix.exe`。

安裝偵測整合解除安裝登錄與 App Paths（目前使用者／系統、32／64 位元檢視）、執行中的 IDE 主程式、桌面／開始功能表捷徑、PATH 中的 CLI 入口及預設位置。同一路徑合併顯示版本、來源、執行狀態，以及是否僅有 `_` 更新暫存；排除救援副本與連結，不掃描整個磁碟。

找到多份安裝時，請選擇候選編號或輸入其他既有安裝路徑，執行中的版本與預設位置不會優先代選。`--ide-dir` 只使用指定目標，無效時不會退回其他位置。`--yes` 不會代選安裝；多份安裝的無人值守操作須指定 `--ide-dir`。`status` 與 `--dry-run` 不要求互動，需要選擇目標時回傳 `2`。找不到候選時，互動式修復可手動輸入路徑。執行變更前會顯示目標並要求確認（指定 `--yes` 時略過確認）；備份、安裝器 `/DIR=`、驗證與啟動皆使用同一個選定路徑。

`repair` 與 `update` 未指定安裝包時，只搜尋 `%TEMP%\antigravity-stable-user-x64\AntigravitySetup-stable-*.exe`。安裝包必須通過 Windows Authenticode、`Google LLC` 發行者、`Antigravity IDE Setup` 產品識別與版本檢查。按版本選擇（而非修改時間），拒絕降版；不接受略過驗簽參數。安裝器本身可能是 x86 Inno stub，不代表 IDE 的架構；本版目標為 Windows x64、`stable`、user 安裝。

安裝前備份安裝目錄、`%USERPROFILE%\AppData\Roaming\Antigravity IDE`、`%USERPROFILE%\.antigravity-ide`、指定設定檔（若位於前述目錄外）與相關 `HKCU` 登錄資訊，並逐檔進行 SHA-256 校驗。備份保留於安裝目錄外的 `<安裝路徑>.agy-recovery\<時間>-<識別碼>`（為維持向後相容而保留 `.agy-recovery` 後綴），不自動刪除。需要足夠空間容納完整備份及 2 GiB 安裝工作空間。遇到檔案系統連結（Reparse Point / Symlink）或備份失敗時立即停止。

備份完成後，原始 `_` 移入備份的 `quarantined-staging`，完整複本也保留於 `installation\_`。接著以 `/NORESTART`、`/NOCLOSEAPPLICATIONS` 直接執行官方安裝程式，不帶 `/update=`；沿用既有安裝 tasks，只取消自動啟動（`/MERGETASKS=!runcode`）。十分鐘逾時會停止自己啟動且可識別的安裝程序，保留日誌與備份。失敗不宣稱自動回滾，不繼續修改設定或啟動 IDE。

成功後驗證 x64 主程式、產品版本、必要資源及 `product.json` 列出的核心校驗，並設定 `"update.enableWindowsBackgroundUpdates": false`。此設定關閉 Windows 背景分段更新，正常的更新檢查與提醒保留。其他故障仍可能發生。

| 指令 | 行為 |
| --- | --- |
| 無參數 | 診斷並確認後選擇 `repair` 或 `prepare` |
| `status` | 唯讀診斷；`0`=健康且設定完成，`2`=待救援／待設定，`1`=診斷失敗 |
| `prepare` | 只修補背景更新設定，保留 JSONC 註解與其他偏好 |
| `repair` | 驗簽、備份、保全 `_`、官方安裝、校驗及設定 |
| `update` | 同 `repair`；相同版本且健康時略過重裝 |
| `restore` | 只還原工具修改的設定值；可還原可識別的 v1.0 更新器備份 |
| `backups` | 唯讀列出救援備份、容量、結果與可清理狀態 |
| `cleanup-backups` | 永久刪除明確選取且修復成功的救援備份 |

選項：`--ide-dir`、`--settings-path`、`--temp-dir`、`--installer-path`、`--backup-id`（僅供清理）、`--dry-run`、`--kill-ide`、`--launch`、`-y` / `--yes`、`--no-pause`、`--help`、`--version`。

`--dry-run` 不建立備份、不移動檔案、不終止程序或啟動安裝器。`--yes` 不代表允許強制終止程序；`--kill-ide` 才允許強制結束已確認屬於目標的程序。操作失敗與選用的 `--launch` 啟動失敗回傳 `1`；官方安裝要求重開機回傳 `3010`，工具不會自動重開機。

## 設定備份與還原

為維持與舊版的向後相容，設定檔備份維持 `.agy-fixer` 後綴：首次設定備份為 `settings.json.agy-fixer.bak`，最近一次修改前為 `.agy-fixer.latest.bak`，本次變更紀錄為 `.agy-fixer.state.json`。`restore` 只恢復工具修改的那個鍵，保留其餘偏好與註解；若目前值已由使用者變更則停止覆寫。新建立的設定檔還原後保留為空物件或包含使用者後續內容的檔案。

完整救援備份內的 `manifest.json` 記錄來源與 SHA-256；`recovery.log`、`installer.log`、`operation.json`／`failure.txt` 記錄進度與結果。需要手動回復檔案時，先關閉 IDE 與安裝程序，再依 `manifest.json` 從 `installation`、`user-data`、`extensions-and-profile` 回復。登錄備份（`registry-*.reg`）僅供有針對性的復原參考，不應不加判斷整批匯入。

### 確認後清理備份

互動式修復成功後會列出備份，可輸入編號選取多份（以逗號分隔）；直接 Enter 保留全部。工具顯示完整路徑與容量後，必須輸入 `DELETE` 才會永久刪除並釋放空間。使用 `--yes` 或重新導向輸入時，修復會保留備份並列出清理指令。清理失敗獨立回報，不改變已成功的修復結果。

```powershell
.\dist\antigravity-ide-updater-fix.exe backups --ide-dir 'D:\Apps\AntigravityIDE'
.\dist\antigravity-ide-updater-fix.exe cleanup-backups --ide-dir 'D:\Apps\AntigravityIDE'
.\dist\antigravity-ide-updater-fix.exe cleanup-backups --ide-dir 'D:\Apps\AntigravityIDE' --backup-id '<timestamp-id>' --dry-run
# 無人值守時，明確指定要刪除的單份備份：
.\dist\antigravity-ide-updater-fix.exe cleanup-backups --ide-dir 'D:\Apps\AntigravityIDE' --backup-id '<timestamp-id>' --yes --no-pause
```

請將 `<timestamp-id>` 替換為 `backups` 列出的完整資料夾識別碼。原安裝目錄已移除時仍可使用備份指令，此時 `--ide-dir` 指原本的安裝路徑。未指定路徑的 `backups` 會列出所有偵測到的安裝所屬備份；備份管理不要求安裝包或有效的設定檔。

只有完整備份、操作紀錄為相符的 `verified` 且沒有失敗紀錄時才允許清理，也支援舊版備份格式。失敗、未完成、待重開機、無法辨識、包含連結或使用中的備份會保留。清理會核對安裝與備份中繼資料，只接受對應 `.agy-recovery` 內的直接子目錄，拒絕目錄樹中的任何連結，並與修復共用操作鎖。`settings.json` 旁的設定快照不在清理範圍。若刪除中途失敗，會保留剩餘檔案並回報部分刪除的結果。

v1.0 的自行搬移 `_`、更新器熱替換及 `--gc` 已移除。無可信安裝包時保留 `_`，請從 [官方下載頁](https://antigravity.google/download) 取得 IDE 安裝包並透過 `--installer-path` 指定。偵測到舊版替身時，優先使用官方安裝包執行 `repair`；若有可識別的 `inno_updater.orig.exe`，亦可執行 `restore`。

## 建置與測試

需要 .NET 10 SDK。沒有第三方執行期套件；首次自含式發布需要由 NuGet 下載 Microsoft runtime packs，之後有完整快取時可使用 `-Offline`。

```powershell
pwsh -File .\build.ps1
```

先發布到 `artifacts`，以內部隔離介面模擬安裝成功、失敗及逾時，並測試實際發布 EXE 的 CLI、安全拒絕與移除舊入口。測試通過才原子替換 `dist\antigravity-ide-updater-fix.exe`；建置或測試失敗保留原發布版。測試資料與結果保留於 `artifacts\tests-*`，正式 CLI 不含測試驗簽替身或略過驗簽旗標。
