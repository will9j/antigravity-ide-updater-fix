# antigravity-ide-updater-fix

**English** | [繁體中文](README.zh-TW.md)

An official-installer recovery and background-update protection utility for **Antigravity IDE** on Windows x64. Starting in v1.1, it recovers broken installations by **running a Google LLC Authenticode-verified official installer directly** while keeping the official updater intact. The release artifact is a self-contained single-file EXE bundling the .NET 10 runtime.

## When to Use

Use this tool if a Windows background update leaves `Antigravity IDE.exe` missing, launching fails with `CreateProcess` error code 2, or the updated files remain stuck inside the installation's `_` staging directory. Local incident logs showed the updater terminating after acquiring a large number of file handles, though logs alone cannot definitively prove the root cause.

This tool strictly targets Antigravity IDE installations where `applicationName=antigravity-ide`; it does not touch the standalone Antigravity App.

## Usage

```powershell
.\dist\antigravity-ide-updater-fix.exe status --no-pause
.\dist\antigravity-ide-updater-fix.exe repair --installer-path 'C:\path\AntigravitySetup-stable-COMMIT.exe' --no-backup --yes --no-pause
.\dist\antigravity-ide-updater-fix.exe prepare --yes --no-pause
.\dist\antigravity-ide-updater-fix.exe repair --ide-dir 'D:\Apps\AntigravityIDE' --installer-path 'C:\path\AntigravitySetup-stable-COMMIT.exe'
```

You can also invoke `.\antigravity-ide-updater-fix.cmd` as a convenience wrapper for `dist\antigravity-ide-updater-fix.exe`.

Installation discovery combines uninstall registration and App Paths (current user/system, 32/64-bit views), running IDE executables, Desktop/Start menu shortcut targets, CLI entries on PATH, and the default location. Matching paths are merged and show their version, evidence, running state, and whether only an `_` staged update exists. Recovery copies and links are excluded. Discovery does not search entire drives.

With multiple installations, choose a numbered candidate or enter another existing installation path. Running processes and default locations never override that choice. `--ide-dir` selects exactly one target and never falls back if it is invalid. `--yes` cannot choose between installations; unattended runs must specify `--ide-dir` when ambiguous. `status` and `--dry-run` never prompt and return `2` when a target must be selected. If no candidate is found, interactive repair offers manual path entry. Before making changes, the tool shows the selected target and asks for confirmation (unless `--yes` is supplied). Backup, installer `/DIR=`, verification, and launch all use this selected path.

In **v1.2.1**, launching without a command recommends `update` when the selected installation is healthy but a newer trusted installer is available. Existing repair conditions still recommend `repair`; otherwise it performs settings-only preparation and explicitly says no installation will run. Versions from other installation directories never determine whether the selected copy needs an update. For example, selecting a custom 2.7.0 copy with a cached 2.8.0 installer updates that copy even when the default location already contains 2.8.0.

### Selected-directory verification

Before changing processes or creating a backup, the tool verifies that the selected installation still matches the diagnosis and probes write access in its existing application directories. An unavailable, read-only, overlapping, or unsafe target stops the operation without selecting another location. The official installer receives separate `/CURRENTUSER`, absolute `/DIR=`, and `/SAVEINF=` arguments; previews show the destination and versions.

Success requires all of the following: the saved `[Setup] Dir` matches the selected path; the selected core files and version pass verification; current-user uninstall registration matches that path and version; installer-managed launch entries target that copy; and no new or changed IDE installation is detected at the other known/default locations. The comparison checks main executable and product metadata hashes/timestamps, including staged updates. It does not back up unselected installations. Existing unrelated installations are not uninstalled. Optional launch uses the selected executable and refuses to forward to a running different installation.

The recovery folder includes `installer-settings.inf`, `placement-before.json`, and `placement-after.json`; `operation.json` records the selected path, source/target versions, arguments, and successful placement checks. Missing destination evidence or any mismatch returns failure, retains recovery data, and prevents launch and success-only cleanup. These runtime records contain real local paths and must stay local. This is verification of known/default/discovered locations, not a machine-wide filesystem write sandbox; unexpected installer side effects are reported and are not automatically rolled back.

The IDE can register its `antigravity-ide:` URL handler at runtime, leaving an older installation's command after setup. After destination, registration, version, and core checks pass, repair relocates an existing current-user handler only when it has recognized IDE arguments and points to a known IDE installation. It preserves arguments and the original registry snapshot, records the before/after entries, and rechecks all launch entries before success. Unknown handlers remain unchanged and fail verification.

When `--installer-path` is omitted, `repair` and `update` only scan `%TEMP%\antigravity-stable-user-x64\AntigravitySetup-stable-*.exe`. Every candidate installer must pass Windows Authenticode verification, exact `Google LLC` publisher verification, `Antigravity IDE Setup` product metadata verification, and version checks. Candidates are selected by version (not modification time), downgrades are refused, and there is no flag to skip signature verification. The installer stub itself may be an x86 Inno Setup binary (which does not reflect the IDE's architecture); this tool targets Windows x64, `stable`, user-level installations.

In **v1.2.2**, full backup is optional. When installation is needed, interactive runs ask `Create a full recovery backup? [y/N]`; Enter skips it. Use `--backup` to explicitly copy the installation directory, `%USERPROFILE%\AppData\Roaming\Antigravity IDE`, `%USERPROFILE%\.antigravity-ide`, any external settings file, and related registry keys, with file-by-file SHA-256 verification. `--no-backup` skips those directory copies and bulk backup hashes. `--yes` does not choose this policy: unattended installation requires one of the two mutually exclusive flags. Same-version updates that skip reinstall do not ask. Preview never prompts or writes files.

Both modes keep recovery data outside the installation at `<install-dir>.agy-recovery\<timestamp>-<id>`. Skipping full backup retains a small settings snapshot, related registry exports, the verified installer copy, operation logs, and placement evidence. It does not provide a full restore of the old IDE/profile/extensions. Metadata-only filesystem-link checks remain mandatory. Working space is the installer plus settings snapshot plus 2 GiB; full mode additionally requires space for all copied data. A requested full backup failure stops installation and never falls back to skipping it.

Any existing `_` staging folder is moved into `quarantined-staging`. Full mode also retains its verified copy under `installation\_`; records-only mode preserves the original by move without making a duplicate. The official installer is then executed directly with `/NORESTART` and `/NOCLOSEAPPLICATIONS` (without `/update=`), preserving existing installation tasks while only suppressing auto-launch (`/MERGETASKS=!runcode`). If the installer exceeds the 10-minute timeout, only identifiable installer processes started by this tool are terminated, while all recovery data is preserved. On failure, the tool does not claim automatic rollback and will not proceed to patch settings or launch the IDE.

After a successful installation, the tool verifies the x64 main executable, product version, required assets, and all core file checksums listed in `product.json`, then sets `"update.enableWindowsBackgroundUpdates": false`. This disables Windows staged background updates while keeping normal update checks and notifications active. Other unrelated update issues may still occur.

| Command | Behavior |
| --- | --- |
| *(no command)* | Diagnose and recommend `repair`, an available newer `update`, or settings-only `prepare` |
| `status` | Read-only diagnosis of files, settings, and Windows registration. Exit `0` = healthy and protected, `2` = action needed, `1` = diagnosis error |
| `prepare` | Patch background-update setting only, preserving JSONC comments and other preferences |
| `repair` | Verify signature, choose optional full backup, preserve `_`, run official installer, verify, and configure |
| `update` | Same as `repair`; skips reinstall if already healthy on the same version |
| `restore` | Restore only the setting changed by this tool and any recognized v1.0 legacy updater backup |
| `backups` | List recovery backups, sizes, outcomes, and cleanup eligibility; no changes |
| `cleanup-backups` | Permanently delete explicitly selected successful recovery backups |

Options: `--ide-dir`, `--settings-path`, `--temp-dir`, `--installer-path`, `--backup`, `--no-backup`, `--backup-id` (cleanup only), `--dry-run`, `--kill-ide`, `--launch`, `-y` / `--yes`, `--no-pause`, `--help`, `--version`.

`--dry-run` creates no backups, moves no files, terminates no processes, and runs no installer. In **v1.2.3**, target IDE and setup processes share a single 5-second graceful shutdown window (`CloseMainWindow`, oldest-first) instead of waiting per process. If any target process remains after that window, interactive runs without `--kill-ide` warn about potential unsaved changes and ask `Force-close remaining target process(es)? [y/N]` (Enter/default cancels safely before creating backups or starting setup). `--yes` does not grant permission to force-kill processes; unattended runs must pass `--kill-ide` explicitly to allow terminating verified target IDE/setup processes after the grace period. Failures (including optional `--launch` failures) return exit code `1`; if the official installer requests a reboot, the tool returns exit code `3010` and does not auto-reboot.

### Windows registration and duplicate installations

In **v1.2.4**, `status --ide-dir <path>` checks the selected copy against both current-user registry views. It reports the expected path and the conflicting uninstall, App Paths, file association, or `antigravity-ide:` entry. Missing or mismatched uninstall registration returns `2` even when the core files pass verification.

After a verified interactive install, the tool can offer to remove one unchanged copy of the same IDE build. Select its numbered entry to inspect it, then type `DELETE <full path>` to confirm permanent removal. Enter keeps the copy. The tool checks file contents, rejects extra files or portable data, and checks known Windows references and running processes. It removes only the selected copy's exact user PATH `bin` entry and retains the other entries in order. `--yes`, `--dry-run`, `--launch`, redirected input, and skipped reinstalls do not offer this cleanup.

The selected duplicate is first moved to a sibling directory on the same drive. The tool rechecks the retained IDE, discovery, and PATH before deleting the isolated files. A failed pre-deletion check rolls back the move and PATH change. If deletion stops partway, the remaining files stay in the sibling directory. `duplicate-cleanup.json` in the local recovery folder records the outcome separately from the verified repair.

## Settings Backup and Manual Recovery

For backward compatibility with earlier releases, settings backups retain the `.agy-fixer` suffix: the initial backup is saved as `settings.json.agy-fixer.bak`, the latest pre-edit snapshot as `.agy-fixer.latest.bak`, and the change record as `.agy-fixer.state.json`. `restore` reverts only the single setting key modified by this tool while preserving all other preferences and JSONC comments; if the user has since changed that setting value, restore stops rather than overwriting it. A newly created `settings.json` is kept after restore (either empty `{}` or containing any preferences the user added later).

Inside each full recovery backup folder, `manifest.json` records original paths and SHA-256 hashes, while `recovery.log`, `installer.log`, and `operation.json` / `failure.txt` capture progress and outcomes. To restore files manually, close Antigravity IDE and any setup processes first, then restore from `installation`, `user-data`, and `extensions-and-profile` according to `manifest.json`. Exported registry files (`registry-*.reg`) are intended as targeted reference backups and should not be blindly bulk-imported.

### Confirmed backup cleanup

After a successful repair with full backup, interactive runs list backups and let you select numbers (comma separated). Enter keeps everything; deleting requires typing `DELETE` after the exact paths and sizes are shown. Deletion is permanent and releases disk space. Runs using `--yes` or redirected input retain backups and print the cleanup command. Cleanup failures are reported separately and do not change a successful repair result.

Records-only runs print their recovery location without an extra full-backup deletion prompt. `backups` labels full backups separately from `operation records (no full backup)`; both successful types can be explicitly cleaned. Manifest format 2 records the mode as `full` / `records-only`, with states `backup-complete` / `recovery-ready`; older full-backup manifests remain supported. Failed or incomplete records remain protected. Existing manually named directories are not automatically deleted.

```powershell
.\dist\antigravity-ide-updater-fix.exe backups --ide-dir 'D:\Apps\AntigravityIDE'
.\dist\antigravity-ide-updater-fix.exe cleanup-backups --ide-dir 'D:\Apps\AntigravityIDE'
.\dist\antigravity-ide-updater-fix.exe cleanup-backups --ide-dir 'D:\Apps\AntigravityIDE' --backup-id '<timestamp-id>' --dry-run
# Unattended deletion of exactly one explicitly identified backup:
.\dist\antigravity-ide-updater-fix.exe cleanup-backups --ide-dir 'D:\Apps\AntigravityIDE' --backup-id '<timestamp-id>' --yes --no-pause
```

Use the exact folder identifier printed by `backups` in place of `<timestamp-id>`. Backup commands also work when the original installation has been removed; `--ide-dir` then means its original path. Without `--ide-dir`, `backups` lists backups for all detected installations. Backup management does not require an installer or a valid settings file.

Only complete backups with a matching `verified` operation and no failure record are eligible. Older backup formats are supported. Failed, incomplete, pending-reboot, unrecognized, linked, or in-use backups are protected. Cleanup validates the installation/backup metadata, permits only direct children of the corresponding `.agy-recovery` directory, rejects links anywhere in the tree, and shares the repair lock. Settings snapshots beside `settings.json` are not part of this cleanup. If deletion fails partway through, remaining files are retained and the partial result is reported.

Legacy v1.0 features—manual `_` directory swapping, updater binary hot-swapping, and `--gc`—have been removed. If no trusted installer is found in cache, `_` is left untouched; download an official installer from the [official download page](https://antigravity.google/download) and pass it via `--installer-path`. If a legacy v1.0 updater shim is detected, prefer running `repair` with an official installer; if a recognized `inno_updater.orig.exe` backup is present, `restore` can also revert it.

## Build and Test

Requires the .NET 10 SDK. There are no third-party runtime packages; the first self-contained publish downloads Microsoft runtime packs from NuGet, after which `-Offline` can be used when the local NuGet cache is populated.

```powershell
pwsh -File .\build.ps1
```

The build script publishes to an isolated folder under `artifacts`, runs internal unit tests simulating installer success, failure, and timeout, and executes end-to-end CLI tests against the actual published EXE (verifying safety refusals and removal of legacy modes). `dist\antigravity-ide-updater-fix.exe` is atomically replaced only after all tests pass; any build or test failure preserves the previous release binary. Test fixtures and results are saved under `artifacts\tests-*`. Production builds include no mock signature validators or signature-bypass flags.

The v1.2.1 suite also reproduces item-2 selection with custom 2.7.0/default 2.8.0, false installer success, destination drift, extra installations, bad registration/launch entries, unavailable/read-only targets, and real child-process argument quoting. A temporary drive-letter alias is limited to isolated test artifacts and removed with an exact-target check. `placement-acceptance.json` identifies this evidence as fixture testing, not a real official cross-volume installation.

Real-package acceptance on another Windows computer remains a separate step: record the selected and default versions before running; select the custom copy; confirm the displayed update path/versions; then inspect the generated recovery evidence and verify that the selected copy changed to the target version while the existing default copy stayed unchanged (or remained absent). No isolated Windows VM/Sandbox is configured in the current development environment, so simulated passes must not be reported as completed real-package cross-machine acceptance.
