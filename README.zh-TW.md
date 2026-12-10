# antigravity-ide-updater-fix

[English](README.md) | **繁體中文**

Windows x64 的 Antigravity IDE 官方安裝包救援與背景更新防護工具。v1.1 起使用 **Google LLC 已驗簽安裝包直接覆蓋安裝**，保留官方更新器；發布版為包含 .NET 10 執行階段的單一 EXE。

## 適用情況

背景更新後 `Antigravity IDE.exe` 遺失、啟動出現 `CreateProcess` 代碼 2，或新版留在安裝目錄的 `_`。本機案例的日誌顯示更新器集中取得大量檔案控制代碼後中止，無法僅憑日誌確定中止原因。

本工具只處理 `applicationName=antigravity-ide` 的 IDE 安裝，不處理獨立的 Antigravity App。

## 使用

```powershell
.\dist\antigravity-ide-updater-fix.exe status --no-pause
.\dist\antigravity-ide-updater-fix.exe repair --installer-path 'C:\path\AntigravitySetup-stable-COMMIT.exe' --no-backup --yes --no-pause
.\dist\antigravity-ide-updater-fix.exe prepare --yes --no-pause
.\dist\antigravity-ide-updater-fix.exe repair --ide-dir 'D:\Apps\AntigravityIDE' --installer-path 'C:\path\AntigravitySetup-stable-COMMIT.exe'
```

也可透過專案根目錄的 `.\antigravity-ide-updater-fix.cmd` 啟動腳本呼叫 `dist\antigravity-ide-updater-fix.exe`。

安裝偵測整合解除安裝登錄與 App Paths（目前使用者／系統、32／64 位元檢視）、執行中的 IDE 主程式、桌面／開始功能表捷徑、PATH 中的 CLI 入口及預設位置。同一路徑合併顯示版本、來源、執行狀態，以及是否僅有 `_` 更新暫存；排除救援副本與連結，不掃描整個磁碟。

找到多份安裝時，請選擇候選編號或輸入其他既有安裝路徑，執行中的版本與預設位置不會優先代選。`--ide-dir` 只使用指定目標，無效時不會退回其他位置。`--yes` 不會代選安裝；多份安裝的無人值守操作須指定 `--ide-dir`。`status` 與 `--dry-run` 不要求互動，需要選擇目標時回傳 `2`。找不到候選時，互動式修復可手動輸入路徑。執行變更前會顯示目標並要求確認（指定 `--yes` 時略過確認）；備份、安裝器 `/DIR=`、驗證與啟動皆使用同一個選定路徑。

**v1.2.1** 無參數啟動時，若所選安裝健康但有較新的可信安裝包，會建議 `update`；既有修復條件仍建議 `repair`，其餘才只處理設定，並明確說明不會執行安裝。其他安裝目錄的版本不參與所選副本的升級判斷。例如自訂位置是 2.7.0、快取安裝包是 2.8.0，即使預設位置已有 2.8.0，選擇自訂位置仍會更新該份副本。

### 選定安裝目錄的核對

變更程序或建立備份前，工具會核對選定安裝仍符合診斷結果，並在既有程式目錄探測寫入權限。目標不可用、不可寫、與其他安裝重疊或不安全時直接停止，不改用其他位置。官方安裝器透過獨立參數接收 `/CURRENTUSER`、絕對路徑 `/DIR=` 與 `/SAVEINF=`；預覽會顯示目標及版本。

成功必須同時符合：保存的 `[Setup] Dir` 與所選路徑一致、所選位置的核心檔案及版本驗證通過、目前使用者的解除安裝登錄符合該路徑與版本、安裝器維護的啟動入口指向該份副本，以及其他已知／預設位置未出現新增或變動的 IDE 安裝。比較內容包含主程式與產品資訊的雜湊、時間及更新暫存，不會備份未選取的安裝，也不會解除其他既有安裝。選用的啟動操作使用所選主程式；若另一位置的 IDE 正在執行，會拒絕轉交啟動。

救援目錄新增 `installer-settings.inf`、`placement-before.json` 與 `placement-after.json`；`operation.json` 記錄選定路徑、原始／目標版本、參數及通過的放置位置檢查。缺少目的地證據或發生任何不符時回傳失敗、保留復原資料，不繼續啟動或提供成功備份清理。這些執行紀錄包含真實本機路徑，應只保留在本機。核對範圍是已知、預設及偵測到的位置，並非限制整台電腦寫入的沙箱；安裝器出現非預期副作用時會回報，不宣稱自動回滾。

IDE 可能在執行時登記 `antigravity-ide:` 網址協定，造成安裝後仍殘留舊位置的命令。目的地、登錄、版本與核心檢查通過後，修復只會遷移具有可辨識 IDE 參數、且指向已知 IDE 安裝的既有目前使用者協定入口。保留原參數與登錄快照，記錄變更前後資料，再重新核對全部啟動入口。無法辨識的入口不改寫，並判定驗收失敗。

`repair` 與 `update` 未指定安裝包時，只搜尋 `%TEMP%\antigravity-stable-user-x64\AntigravitySetup-stable-*.exe`。安裝包必須通過 Windows Authenticode、`Google LLC` 發行者、`Antigravity IDE Setup` 產品識別與版本檢查。按版本選擇（而非修改時間），拒絕降版；不接受略過驗簽參數。安裝器本身可能是 x86 Inno stub，不代表 IDE 的架構；本版目標為 Windows x64、`stable`、user 安裝。

**v1.2.2** 完整備份改為選用。確定需要安裝時，互動提示 `Create a full recovery backup? [y/N]`，直接 Enter 略過。指定 `--backup` 才完整複製安裝目錄、`%USERPROFILE%\AppData\Roaming\Antigravity IDE`、`%USERPROFILE%\.antigravity-ide`、外部設定檔及相關登錄，並逐檔進行 SHA-256 校驗；`--no-backup` 略過這些目錄複製與大量備份雜湊。`--yes` 不代選備份，非互動安裝必須明確指定其中一個互斥旗標。同版本略過重裝時不詢問；預覽不詢問也不寫入。

兩種模式都將復原資料保存在安裝目錄外的 `<安裝路徑>.agy-recovery\<時間>-<識別碼>`。略過完整備份仍保留單份設定檔快照、相關登錄匯出、已驗證安裝包副本、作業日誌與路徑驗收資料，但無法完整還原舊 IDE、個人資料與擴充套件。仍會進行僅讀取中繼資料的檔案系統連結檢查。空間需求為安裝包、設定快照及 2 GiB 工作空間；完整模式另加全部備份資料的容量。明選完整備份後若備份失敗，會停止安裝，不自動改成略過。

原始 `_` 仍移入 `quarantined-staging` 保全。完整模式另保留 `installation\_` 的校驗副本；僅作業紀錄模式只移動原件，不再重複複製。接著以 `/NORESTART`、`/NOCLOSEAPPLICATIONS` 直接執行官方安裝程式，不帶 `/update=`；沿用既有安裝 tasks，只取消自動啟動（`/MERGETASKS=!runcode`）。十分鐘逾時會停止自己啟動且可識別的安裝程序，保留所有復原資料。失敗不宣稱自動回滾，不繼續修改設定或啟動 IDE。

成功後驗證 x64 主程式、產品版本、必要資源及 `product.json` 列出的核心校驗，並設定 `"update.enableWindowsBackgroundUpdates": false`。此設定關閉 Windows 背景分段更新，正常的更新檢查與提醒保留。其他故障仍可能發生。

| 指令 | 行為 |
| --- | --- |
| 無參數 | 診斷並建議 `repair`、可用的較新版 `update` 或僅設定的 `prepare` |
| `status` | 唯讀檢查檔案、設定與 Windows 登錄。`0` 為健康且設定完成，`2` 為需要處理，`1` 為診斷失敗 |
| `prepare` | 只修補背景更新設定，保留 JSONC 註解與其他偏好 |
| `repair` | 驗簽、選用完整備份、保全 `_`、官方安裝、校驗及設定 |
| `update` | 同 `repair`；相同版本且健康時略過重裝 |
| `restore` | 只還原工具修改的設定值；可還原可識別的 v1.0 更新器備份 |
| `backups` | 唯讀列出救援備份、容量、結果與可清理狀態 |
| `cleanup-backups` | 永久刪除明確選取且修復成功的救援備份 |

選項：`--ide-dir`、`--settings-path`、`--temp-dir`、`--installer-path`、`--backup`、`--no-backup`、`--backup-id`（僅供清理）、`--dry-run`、`--kill-ide`、`--launch`、`-y` / `--yes`、`--no-pause`、`--help`、`--version`。

`--dry-run` 不建立備份、不移動檔案、不終止程序或啟動安裝器。**v1.2.3** 起，所有目標 IDE 與安裝程序共用單一 5 秒溫和關閉寬限期（由根程序起依序送出 `CloseMainWindow`），避免多程序逐一等待累加延遲。寬限期結束後若仍有目標程序存活，未指定 `--kill-ide` 的互動模式會提示未儲存變更風險並詢問 `Force-close remaining target process(es)? [y/N]`（直接 Enter 或預設安全取消，不建立備份也不啟動安裝器）。`--yes` 不代表允許強制終止程序；無人值守操作仍須明確指定 `--kill-ide`，才允許在寬限期後強制結束已確認屬於目標的程序。操作失敗與選用的 `--launch` 啟動失敗回傳 `1`；官方安裝要求重開機回傳 `3010`，工具不會自動重開機。

### Windows 登錄與重複安裝

**v1.2.4** 起，`status --ide-dir <路徑>` 會比對目前使用者的兩個 Windows 登錄檢視，列出所選路徑與有衝突的解除安裝登錄、App Paths、檔案關聯或 `antigravity-ide:` 協定。即使核心檔案通過檢查，解除安裝登錄缺失或不符仍會回傳 `2`。

互動式安裝通過驗收後，可以選擇清理一份原先就存在、且屬於同一個 IDE build 的副本。輸入編號檢查副本，接著輸入 `DELETE <完整路徑>` 確認永久移除，直接按 Enter 即保留。工具比對程式檔內容，拒絕額外檔案或可攜式資料，並核對已知 Windows 入口和執行程序。使用者 PATH 只移除精確符合該副本的 `bin` 項目。指定 `--yes`、`--dry-run`、`--launch`、重新導向輸入或略過重裝時，均不提供清理提示。

副本會先在同磁碟改名隔離。工具重新驗收保留的 IDE、安裝偵測和 PATH，通過後才刪除隔離檔案。刪除前驗收失敗會復原目錄與 PATH。若刪除中途停止，剩餘檔案會留在隔離目錄。清理結果另記在本機救援目錄的 `duplicate-cleanup.json`。

## 設定備份與還原

為維持與舊版的向後相容，設定檔備份維持 `.agy-fixer` 後綴：首次設定備份為 `settings.json.agy-fixer.bak`，最近一次修改前為 `.agy-fixer.latest.bak`，本次變更紀錄為 `.agy-fixer.state.json`。`restore` 只恢復工具修改的那個鍵，保留其餘偏好與註解；若目前值已由使用者變更則停止覆寫。新建立的設定檔還原後保留為空物件或包含使用者後續內容的檔案。

完整救援備份內的 `manifest.json` 記錄來源與 SHA-256；`recovery.log`、`installer.log`、`operation.json`／`failure.txt` 記錄進度與結果。需要手動回復檔案時，先關閉 IDE 與安裝程序，再依 `manifest.json` 從 `installation`、`user-data`、`extensions-and-profile` 回復。登錄備份（`registry-*.reg`）僅供有針對性的復原參考，不應不加判斷整批匯入。

### 確認後清理備份

選用完整備份的互動式修復成功後會列出備份，可輸入編號選取多份（以逗號分隔）；直接 Enter 保留全部。工具顯示完整路徑與容量後，必須輸入 `DELETE` 才會永久刪除並釋放空間。使用 `--yes` 或重新導向輸入時，修復會保留備份並列出清理指令。清理失敗獨立回報，不改變已成功的修復結果。

僅作業紀錄模式只列出復原目錄，不追加完整備份的刪除提示。`backups` 會區分完整備份與 `operation records (no full backup)`，兩種成功資料都可明確選取清理。新版 manifest 格式 2 記錄 `full`／`records-only`，分別使用 `backup-complete`／`recovery-ready` 狀態；舊版完整備份格式仍可辨識。失敗、未完成的紀錄繼續保護，手動命名的既有目錄不自動刪除。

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

v1.2.1 測試另外重現選第 2 項、自訂版 2.7.0／預設版 2.8.0，以及安裝器假成功、目的地偏移、額外安裝、錯誤登錄／啟動入口、目標離線／不可寫與真正子程序的參數傳遞。暫時的磁碟代號別名僅指向隔離測試產物，並核對完整目標後移除；`placement-acceptance.json` 明確標示這是替身驗證，不是真實官方安裝包的跨實體磁碟安裝。

另一台 Windows 的真實安裝包驗收仍需另行完成：執行前記錄所選及預設位置的版本，選擇自訂副本，核對顯示的更新路徑與版本，再檢查救援目錄中的驗收紀錄，確認所選副本更新至目標版本，而原有預設副本維持原狀（或仍不存在）。目前開發環境未配置隔離 Windows VM／Sandbox，不得將模擬測試通過宣稱為已完成真實安裝包的跨機驗收。
