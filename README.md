# antigravity-ide-updater-fix

**English** | [繁體中文](README.zh-TW.md)

An official-installer recovery and background-update protection utility for **Antigravity IDE** on Windows x64. Starting in v1.1, it recovers broken installations by **running a Google LLC Authenticode-verified official installer directly** while keeping the official updater intact. The release artifact is a self-contained single-file EXE bundling the .NET 10 runtime.

## When to Use

Use this tool if a Windows background update leaves `Antigravity IDE.exe` missing, launching fails with `CreateProcess` error code 2, or the updated files remain stuck inside the installation's `_` staging directory. Local incident logs showed the updater terminating after acquiring a large number of file handles, though logs alone cannot definitively prove the root cause.

This tool strictly targets Antigravity IDE installations where `applicationName=antigravity-ide`; it does not touch the standalone Antigravity App.

## Usage

```powershell
.\dist\antigravity-ide-updater-fix.exe status --no-pause
.\dist\antigravity-ide-updater-fix.exe repair --installer-path 'C:\path\AntigravitySetup-stable-COMMIT.exe' --yes --no-pause
.\dist\antigravity-ide-updater-fix.exe prepare --yes --no-pause
```

You can also invoke `.\antigravity-ide-updater-fix.cmd` as a convenience wrapper for `dist\antigravity-ide-updater-fix.exe`.

When `--installer-path` is omitted, `repair` and `update` only scan `%TEMP%\antigravity-stable-user-x64\AntigravitySetup-stable-*.exe`. Every candidate installer must pass Windows Authenticode verification, exact `Google LLC` publisher verification, `Antigravity IDE Setup` product metadata verification, and version checks. Candidates are selected by version (not modification time), downgrades are refused, and there is no flag to skip signature verification. The installer stub itself may be an x86 Inno Setup binary (which does not reflect the IDE's architecture); this tool targets Windows x64, `stable`, user-level installations.

Before running the installer, the tool performs a file-by-file SHA-256 verified backup of the installation directory, `%USERPROFILE%\AppData\Roaming\Antigravity IDE`, `%USERPROFILE%\.antigravity-ide`, the explicit `settings.json` (if outside those directories), and related `HKCU` registry keys. Backups are stored outside the installation directory at `<install-dir>.agy-recovery\<timestamp>-<id>` (kept as `.agy-recovery` for backward compatibility) and are never auto-deleted. Sufficient free disk space is required for the full backup plus 2 GiB of installer working space. Execution aborts immediately if any filesystem reparse point/symlink is encountered or if backup fails.

After backup completes, any existing `_` staging folder is moved into the backup's `quarantined-staging` directory (with a full copy also retained under `installation\_`). The official installer is then executed directly with `/NORESTART` and `/NOCLOSEAPPLICATIONS` (without `/update=`), preserving existing installation tasks while only suppressing auto-launch (`/MERGETASKS=!runcode`). If the installer exceeds the 10-minute timeout, only identifiable installer processes started by this tool are terminated, while all logs and backups are preserved. On failure, the tool does not claim automatic rollback and will not proceed to patch settings or launch the IDE.

After a successful installation, the tool verifies the x64 main executable, product version, required assets, and all core file checksums listed in `product.json`, then sets `"update.enableWindowsBackgroundUpdates": false`. This disables Windows staged background updates while keeping normal update checks and notifications active. Other unrelated update issues may still occur.

| Command | Behavior |
| --- | --- |
| *(no command)* | Diagnose and prompt to run `repair` or `prepare` |
| `status` | Read-only diagnosis; exit `0` = healthy & protected, `2` = repair or setup needed, `1` = diagnosis error |
| `prepare` | Patch background-update setting only, preserving JSONC comments and other preferences |
| `repair` | Verify signature, back up, quarantine `_`, run official installer, verify, and configure |
| `update` | Same as `repair`; skips reinstall if already healthy on the same version |
| `restore` | Restore only the setting changed by this tool and any recognized v1.0 legacy updater backup |

Options: `--ide-dir`, `--settings-path`, `--temp-dir`, `--installer-path`, `--dry-run`, `--kill-ide`, `--launch`, `-y` / `--yes`, `--no-pause`, `--help`, `--version`.

`--dry-run` creates no backups, moves no files, terminates no processes, and runs no installer. `--yes` does not grant permission to force-kill processes; pass `--kill-ide` explicitly to allow terminating verified target IDE/setup processes. Failures (including optional `--launch` failures) return exit code `1`; if the official installer requests a reboot, the tool returns exit code `3010` and does not auto-reboot.

## Settings Backup and Manual Recovery

For backward compatibility with earlier releases, settings backups retain the `.agy-fixer` suffix: the initial backup is saved as `settings.json.agy-fixer.bak`, the latest pre-edit snapshot as `.agy-fixer.latest.bak`, and the change record as `.agy-fixer.state.json`. `restore` reverts only the single setting key modified by this tool while preserving all other preferences and JSONC comments; if the user has since changed that setting value, restore stops rather than overwriting it. A newly created `settings.json` is kept after restore (either empty `{}` or containing any preferences the user added later).

Inside each full recovery backup folder, `manifest.json` records original paths and SHA-256 hashes, while `recovery.log`, `installer.log`, and `operation.json` / `failure.txt` capture progress and outcomes. To restore files manually, close Antigravity IDE and any setup processes first, then restore from `installation`, `user-data`, and `extensions-and-profile` according to `manifest.json`. Exported registry files (`registry-*.reg`) are intended as targeted reference backups and should not be blindly bulk-imported.

Legacy v1.0 features—manual `_` directory swapping, updater binary hot-swapping, and `--gc`—have been removed. If no trusted installer is found in cache, `_` is left untouched; download an official installer from the [official download page](https://antigravity.google/download) and pass it via `--installer-path`. If a legacy v1.0 updater shim is detected, prefer running `repair` with an official installer; if a recognized `inno_updater.orig.exe` backup is present, `restore` can also revert it.

## Build and Test

Requires the .NET 10 SDK. There are no third-party runtime packages; the first self-contained publish downloads Microsoft runtime packs from NuGet, after which `-Offline` can be used when the local NuGet cache is populated.

```powershell
pwsh -File .\build.ps1
```

The build script publishes to an isolated folder under `artifacts`, runs internal unit tests simulating installer success, failure, and timeout, and executes end-to-end CLI tests against the actual published EXE (verifying safety refusals and removal of legacy modes). `dist\antigravity-ide-updater-fix.exe` is atomically replaced only after all tests pass; any build or test failure preserves the previous release binary. Test fixtures and results are saved under `artifacts\tests-*`. Production builds include no mock signature validators or signature-bypass flags.
