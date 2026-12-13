# Changelog

All notable changes to **WinThumbsPreloader** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [3.7.0] - 2026-12-13

### Added
- **Option A WebView2 Recovery Dialog (`WebView2MissingDialog`)**: Replaced all 11 legacy WinForms fallback dialogs (`AboutForm`, `CacheForm`, `BulkPreloaderForm`, `ScheduleForm`, `CodecsForm`, `WindowsOptimizerForm`, `SettingsForm`, `Advanced*Form`, `LicenseForm`) and unused `demo.gif` with a lightweight `WebView2MissingDialog` when Microsoft Edge WebView2 Runtime or `wwwroot/` assets are unavailable—offering a validated HTTPS Microsoft Evergreen Runtime download link, live **Retry** availability check, and basic `CacheService` **Backup Cache** / **Restore Cache** controls while keeping CLI and Explorer context-menu preloading fully functional.
- **Unified E2E Test & Build Scripts (`scripts/run-e2e-tests.ps1`, `Directory.Build.targets`)**: Unified WebUI (`tsc`, Vitest, Vite), Rust (`cargo test --locked`, `cargo clippy --locked --all-targets -- -D warnings`, Release build), and C# Release build/xUnit execution into `scripts/run-e2e-tests.ps1`, and stripped unused `Microsoft.Web.WebView2.Wpf` references via `Directory.Build.targets` to eliminate `MSB3277` build warnings.

### Changed
- **Modular C#, Rust & WebUI Architecture**:
  - **C# Core & Services**: Decoupled `Services/` from `Forms/`, removed dead legacy WinForms classes and unused settings/resources, extracted `CacheBackupEngine`, `CacheBackupLock`, `CacheBackupPathPolicy`, `CacheInventory`, `CacheResetDetector`, `StartupAndProtectionService`, `ExplorerShellController`, `LogFolderValidator`, `PreloadBatchRunner`, `ShellHostLifecycle`, `SingleInstanceActivator`, `PreloadRunReporter`, `RegistryHiveScope`, `OptimizationModels`, `CodecCatalog`, `CodecBackupStore`, `CodecHandlerDetector`, `ThumbCacheStreamWalker`, `ThumbCacheSanitizer`, `ThumbCacheCompactor`, `OrphanAnalyzer`, `OrphanCacheSwapper`, `OrphanMaintenanceLock`, `OrphanModels`, `NetworkShareProber`, `VolumeModels`, `VolumeNativeMethods`, and `WindowsFileMetadataProbe`, and decomposed `WebBridge` into typed `IReadOnlyDictionary<string, IpcCommandHandler>` dispatch across `Services/Commands/*`.
  - **Rust Codecs (`WinThumbsCodecs/src/`)**: Extracted `runtime.rs` to break the `lib.rs` <-> `com_provider.rs` cycle, added `ScopedBitmapHandle` RAII and capped `image` decoding (`MAX_DECODE_DIM`, `decode_image_capped`), and added single-pass XMP scanning in `stream.rs` (`find_earliest_subslice`).
  - **WebUI (`WebUI/src/`)**: Isolated `mockBridge` into dev/test-only dynamic imports (with `mock/*` modules and `sourcemap: false` so zero mock symbols ship in `wwwroot/assets/*.js`), introduced `CacheTelemetryContext`, extracted custom state hooks (`useCacheState`, `usePreloadState`, `useScheduleState`, `useOptimizeState`, `useOrphanCleanupState`, `useDropzone`), decomposed views into focused subcomponents (`<= 448` lines per view/component with a single `<ConfirmDialog>` in `CacheView`), and split `components.css` into `tokens.css`, `base.css`, `layout.css`, `primitives.css`, and `views.css`.

### Security
- **WebView2 Host, IPC & Path Security Hardening (`MainShellForm`, `WebBridge`, `PathSecurity`, `NativeSqlite`, `CacheBackupEngine`)**: Blocked subframe navigation (`FrameNavigationStarting`), enforced `403 Forbidden` + `X-Content-Type-Options: nosniff` + strict CSP on `index.html` (`WebResourceRequested`), verified `IsTrustedWebOrigin` prior to inspecting `e.AdditionalObjects`, disabled zoom/pinch/reputation checks, isolated admin WebView2 user-data profiles (`WebView2-Admin`), enforced UTF-8 byte bounds + `MaxDepth = 16` + native-drop-only file imports in `WebBridge`, enforced fail-closed Win32 error handling (`ERROR_FILE_NOT_FOUND`/`ERROR_PATH_NOT_FOUND` allowlist) in `PathSecurity` across SQLite WAL/SHM/journal sidecars and `TryOpenCacheFolder`, and added `[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` in `AssemblyInfo.cs`.
- **Rust Native Codec Hardening (`WinThumbsCodecs`)**: Pinned `WinThumbsCodecs.dll` on global state initialization (`DllCanUnloadNow` / `pin_module_for_global_state`), removed unsafe GDI WMF rendering in `eps.rs`, enforced pixel/byte/decompression/ZIP caps and checked arithmetic across PSD/PSB, EPS/EPSI, INDD/IDML/XD, SVG/SVGZ, PDF/AI (with 6s progressive render timeout), CDR, Affinity, and RAW decoders, bounded `IStream` reads/allocations, and resolved all Clippy warnings (`-D warnings`).
- **Installer, Updater & Supply-Chain Hardening (`installer.iss`, `AutoUpdater`, `build-codecs.ps1`, CI)**: Restricted elevated installer cleanup strictly to machine-owned `Program Files` paths with `HasNoReparsePointInHierarchy`, aligned `AppMutex` with `SingleInstanceCoordinator`, hardened `AutoUpdater` redirect/MZ/PE/SHA-256 verification and `ArgumentList` launch, enforced unconditional `pdfium.dll` SHA-256 checks in `build-codecs.ps1`, upgraded `zip` to `9.9` with zero ignored `cargo-audit` advisories, and added `.cargo/audit.toml`, `.github/dependabot.yml`, and `cargo-audit` / `npm audit` CI gates.

### Fixed
- **Bootstrap Navigation Race, Locks, Tray Write Storm, Pin Drift & Preloader Reliability (`App.tsx`, `CacheMaintenanceLock`, `ThumbCacheBinaryCodec`, `ThumbnailCatalogWriterQueue`, `TrayHostController`, `ExplorerShellController`, `ThumbnailPreloader`, `ThumbnailsPreloader`, `DirectoryScanner`, `bridge.ts`)**: Decoupled `bridge.getBootstrap()` from slow subsystem queries and guarded against overwriting prior user or `shell:navigate` transitions (`hasNavigatedRef`), unified lock ordering via `CacheMaintenanceLock` (`OrphanMaintenanceLock -> CacheBackupLock`), fixed tray `ResetRecognized` write storms and volume pin drift, eliminated `IMMM`/`CMMM` compaction and rollback edge cases, isolated Explorer restarts via `ExplorerShellController`, prevented `ThumbnailCatalogWriterQueue` stalls, fixed `Options` / `Program` CLI validation, and hardened WebUI IPC timeout handling.
- **WebUI WCAG 2.2 AA & Form State Fixes (`WebUI`)**: Restored `--ds-control-border` contrast tokens and `.ds-title:focus-visible` focus rings, fixed `ModalDialog` `closedby="none"` / backdrop pointer lock, stabilized `LiveAnnouncer` duplicate announcements (`role="region"` on `ToastRegion`), preserved schedule drafts, and fixed rapid preset validation races.

### Testing
- **Expanded Full-Stack Regression Coverage & Host Isolation**: Expanded verification across **321** C# xUnit tests (`WinThumbsPreloader.Tests`, incl. `WebUiHostAndBridgeTests`, `VisualAndUserSimulationE2ETests`, `SecurityHardeningTests`, `CacheBackupAndLockTests`, `CatalogAndOrphanCliTests`, `OrphanScheduleServiceTests`, `OrphanCleanupAtomicTests`, `ThumbCacheBinaryCodecTests`), **39** Vitest + `vitest-axe` WebUI tests (5 files), and **26** Rust tests (`WinThumbsCodecs`), with `HKCU`, Task Scheduler, and live host cache isolation (`LiveHostCacheSpike` trait).

## [3.6.1] - 2026-12-07

### Changed
- **Virtual/Cloud Drive Auto-Exclusion (`VolumeIdentityService`, `ThumbnailCatalogIndexer`)**: Added `QueryDosDeviceW` and virtual/cloud drive classification (`IsVirtualOrCloudDrive`) so cloud-streaming drives such as Google Drive for Desktop (`0x19831116`), Dokan/WinFsp/CbFs/SUBST, and virtual non-disk targets are skipped during default auto-cataloging while remaining protected in volume snapshots and orphan analysis.
- **High-Throughput Parallel Cataloging (`ThumbnailIdResolver.ShellIdSession`, `DirectoryScanner`, `ThumbnailCatalogStore`, `ThumbnailCatalogIndexer`)**: Replaced per-file `SHGetPropertyStoreFromParsingName` + ancestor reparse checks with multi-threaded scanning, parallel STA workers using parent-cached `IShellItem2.GetUInt64`, zero-syscall `FileSystemEntry` attribute/timestamp reading, directory pruning (`Windows`, `Program Files`, `ProgramData`, `AppData\Local\Temp`, `node_modules`, `.git`), unchanged-file timestamp skipping (`GetIndexedFileTimestampsForVolume`), and a persistent bulk SQLite WAL session (`BulkUpsertSession`).

### Fixed
- **Prominent Cancel Button & Live Cataloging Telemetry (`OrphanCleanupPanel`, `OrphanThumbnailService`, `WebBridge`, `types`, `mockBridge`)**: Replaced the faint header `Cancel` action with a danger-styled **Cancel** button inside the active progress card, emitted immediate `Canceling` status from `CancelActiveJob()`, and surfaced smooth intra-drive progress, live throughput (`items/s`), and periodic catalog stats refreshes.

### Testing
- **Catalog Performance, Cloud Detection & Cancel UX Coverage**: Added regression tests across `VolumeIdentityServiceTests`, `ThumbnailCatalogIndexerTests`, and `OrphanCleanupPanel.test.tsx` (`7` new tests) verifying cloud drive exclusion, directory pruning, unchanged-file skips, `ShellIdSession` hash parity, immediate job cancellation, and Dark/Light accessibility.

## [3.6.0] - 2026-12-07

### Added
- **Orphan Thumbnail Cleanup & Fail-Closed Disconnected Drive Protection**:
  - **SQLite Thumbnail Catalog (`NativeSqlite`, `ThumbnailCatalogStore`, `ThumbnailCatalogIndexer`, `ThumbnailCatalogWriterQueue`)**: Added a zero-dependency local catalog at `%LocalAppData%\WinThumbsPreloader\Catalog\thumb-catalog.db` powered by Windows 10/11 built-in `winsqlite3.dll` (`System32`, WAL mode), recording non-blocking passive thumbnail hashes during normal preloading alongside an explicit metadata-only connected drive indexer (`PKEY_ThumbnailCacheId`, skipping OneDrive/cloud placeholders without hydration and canonicalizing NTFS junction targets).
  - **Hardware & Network Volume Identity (`VolumeIdentityService`)**: Classifies fixed local disks, USB/external removable drives (`IOCTL_STORAGE_QUERY_PROPERTY` / `FindFirstVolumeW`), and persistent/remembered/session-mapped network shares (`WNetOpenEnumW`, `WNetGetConnectionW`, `HKCU\Network`) with bounded non-blocking offline UNC probes.
  - **Fail-Closed Binary Compaction & Logical Eviction (`ThumbCacheBinaryCodec`, `OrphanThumbnailService`, `RestartManagerHelper`)**: Performs 4-tier classification (**Alive**, **Protected Offline/Pinned**, **Confirmed Orphans**, **Unattributed Legacy**) where entries on disconnected USB drives, offline network shares, pinned volumes, or any volume encountering transient errors or mid-run disconnections are strictly preserved, while `Unattributed Legacy` entries remain opt-in (`false` by default). Supports physical **Compact** (rewriting contiguous `CMMM` streams with `HeaderCrc64` validation and `IMMM` v32 slot tombstones) and **Logical Only** cleanup modes with Restart Manager lock lookup, session-isolated Explorer shutdown and unelevated restart, rollback snapshots, cross-process maintenance locking (`.orphan_maintenance.lock`), and post-cleanup backup sync / suppression guards.
  - **Scheduled Orphan Cleanup, CLI & WebUI (`OrphanScheduleService`, `Options`, `Program`, `WebBridge`, `OrphanCleanupPanel`, `CacheView`, `AboutTab`)**: Added the fail-closed Task Scheduler task `WinThumbsPreloaderOrphanCleanup`, CLI switches `-catalog` and `-clean-orphans` (`-dry-run`, `-compact`, `-logical-only`, `-no-sync-backup`), 9 typed `cache.*` WebBridge IPC commands, and the `Orphan Cleanup & Disconnected Drive Protection` panel inside **Cache Manager**.

### Security & Testing
- **Offline Drive, Binary & IPC Hardening**: Enforced `IMMM` v32 and `CMMM` v32 header + `HeaderCrc64` verification, `thumbcache_idx.db`-last atomic swap/rollback ordering, NTFS reparse/junction guards on catalog, staging, and WAL sidecars, `[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` on P/Invokes, strict JSON IPC type validation, and SessionId/LUA Explorer restarts.
- **Automated Test Coverage**: Added `ThumbCacheBinaryCodecTests`, `VolumeIdentityServiceTests`, `ThumbnailCatalogStoreTests`, `ThumbnailCatalogIndexerTests`, `OrphanThumbnailServiceTests`, `OrphanCleanupAtomicTests`, and Vitest + `vitest-axe` `OrphanCleanupPanel.test.tsx` tests covering offline USB/NAS protection, mid-analysis disconnects, atomic rollback, and WCAG 2.1 AA compliance.

## [3.5.0] - 2026-12-07

### Added
- **Cross-Process Live Preloading Telemetry (`PreloadProgressTracker`, `PreloadRunReporter`, `Options`)**: Added atomic JSON progress snapshots under `%LocalAppData%\WinThumbsPreloader\Progress`, stale-PID cleanup, named-event cross-process cancellation, and the `-scheduled` CLI flag so Task Scheduler runs report live progress to the desktop GUI and can be stopped cleanly.
- **Live Schedule Progress Bar & Execution Controls (`ScheduleService`, `TrayHostController`, `WebBridge`, `ScheduleView`, `OverviewView`, `Shell`)**: Added a live progress banner on the **Schedule** view displaying determinate/indeterminate progress bar, percentage, processed/total file counts, active folder path, throughput, elapsed time, ETA, completion summary, and **Run Now** / **Stop Preloading** IPC controls (`schedule:runNow`, `schedule:stop`), alongside live running indicators in the **Overview** cockpit and left sidebar navigation.

### Fixed
- **Schedule Form Draft Preservation (`App.tsx`, `ScheduleView.tsx`)**: Memoized `onScheduleUpdated` and stabilized callback/completion refs in `ScheduleView` to stop parent re-renders from re-fetching schedule state and clearing in-progress custom path edits.

### Testing
- **Live Progress & Accessibility Coverage**: Added `PreloadProgressTrackerTests` and expanded `OptionsTests`, `WebBridgeAndServicesTests`, and Vitest + `vitest-axe` `App.test.tsx` tests for `-scheduled` parsing, cross-process cancellation, IPC run/stop handling, and Schedule progress accessibility.

## [3.4.0] - 2026-11-23

### Added
- **Option A Grouped Left Sidebar Workspace (`WebUI`)**: Replaced the floating top bar and footer chrome with a persistent 236px left `.ds-sidebar` (`WORKSPACE`, `SYSTEM`, `PREFERENCES` navigation groups), pinned `.ds-sidebar-health` cache status indicator, utility strip (`Theme`, `Minimize`, `Quit`), and responsive drawer/mobile breakpoints (`<= 860px` / `<= 599px`).
- **System Overview Cockpit (`OverviewView`)**: Set `"overview"` as the default landing view (`MainShellForm.NormalizeViewName`, `WebBridge`) with cache health metrics, native drag-and-drop folder queueing, and quick navigation cards across subsystems.
- **About & Updates Credits and Project Links (`AboutTab`)**: Added a copyable GitHub repository URL box, `GitHub Repository` and `View Releases` quick actions, and a `Credits & GitHub Projects` panel acknowledging predecessor repositories (`WinThumbsPreloader` and `WinThumbsPreloader-V2`), alongside `CLI Reference` and `MIT License` panels.

### Changed
- **Spatial Zone Separation Across Views**: Reorganized `PreloadView`, `CacheView`, `ScheduleView`, `CodecsView`, `OptimizeView`, and Settings tabs (`GeneralTab`, `ExtensionsTab`, `LoggingTab`) into explicit primary action zones and isolated bottom `.ds-danger-zone` blocks, removing hidden overflow `"..."` menus.
- **Semantic Status & Surface Tokens**: Extended `tokens.css`, `components.css`, and `StatusPill` with dedicated `--ds-ok*` and `--ds-danger-zone-*` design tokens for Dark (*Polished Obsidian*) and Light (*Liquid Light*) themes.

### Security & Testing
- **External URL Allowlisting (`UpdateService`)**: Added exact-match allowlist validation in `IsAllowedExternalUrl` for trusted credit repository URLs alongside project and release URLs.
- **Expanded Verification Coverage**: Updated Vitest + `vitest-axe` accessibility test suites and extended `WebUiHostAndBridgeTests` to capture all 7 WebView2 views (`overview`, `preload`, `cache`, `schedule`, `codecs`, `optimizer`, `settings`) and verify trusted external credit URLs.

## [3.3.0] - 2026-11-22

### Added
- **Built-in Open-Source Native Thumbnail Codecs (`WinThumbsCodecs.dll` + `pdfium.dll`)**:
  - Added a standalone native Rust x64 Windows `IThumbnailProvider` (`IInitializeWithStream`) COM extension built from `storytold/craft-libs` (`craft-psd`, `craft-cms`, `craft-eps`, `craft-ps`, `craft-cdr`, `craft-affinity`, `craft-raw`), `resvg`, and dynamically loaded non-V8/non-XFA `pdfium.dll` (`chromium/8165`, SHA-256 verified), running strictly out-of-process in `dllhost.exe` (never setting `DisableProcessIsolation`).
  - Added 10 independently toggleable format families (`mask 0x000..0x3FF`):
    - **Adobe Photoshop** (`.psd`, `.psb` with CMYK ICC inversion & resource 1033 BGR swap)
    - **PDF Documents** (`.pdf`)
    - **Adobe Illustrator** (`.ai`, PDF-compatible & legacy PS)
    - **Encapsulated PostScript** (`.eps`)
    - **Adobe InDesign** (`.indd`, `.idml`)
    - **Adobe XD** (`.xd`, ZIP preview extraction with 16 MiB zip-bomb guard)
    - **SVG / SVGZ Vector Graphics** (`.svg`, `.svgz` with external URL/XXE loading disabled and decompression caps)
    - **CorelDRAW** (`.cdr`)
    - **Affinity Suite** (`.afphoto`, `.afdesign`, `.afpub`, `.af`)
    - **Camera RAW** (`.dng`, `.cr2`, `.cr3`, `.crw`, `.nef`, `.nrw`, `.arw`, `.raf`, `.orf`, `.rw2`, `.pef`, `.srw`, `.3fr`, `.fff`, `.mrw`, `.x3f`, `.erf`, `.mef`, `.rwl`, `.iiq` with EXIF orientation & JXL preview support)
- **Built-in Codecs Management UI (`CodecsForm`) & Entry Points**:
  - Added the **Codecs** button on the main window (`AboutForm`) and `SettingsForm`, plus **Thumbnail Codecs...** in the system tray context menu.
  - Added live conflict detection against existing handlers (`Ardfry PSD Codec`, `Adobe Acrobat`, `Microsoft PowerToys`, etc.), idempotent JSON backup/restore of prior handlers (`codecs-backup.json`), safe `UserChoice\ProgId` `ShellEx` overrides (never touching `UserChoice`), optional Settings extension list synchronization, and UAC-elevated HKLM+HKCU install/uninstall (`-reopencodecs`, `-apply-codecs -codecs-mask:0x...`, `-uninstall-codecs`).
- **Build Pipeline, Packaging & Automated Tests**:
  - Added `scripts/build-codecs.ps1` with fail-closed PDFium SHA-256 verification and `--locked` Cargo builds.
  - Updated `InnoSetup/installer.iss` to bundle `{app}\Codecs\{WinThumbsCodecs.dll, pdfium.dll, PDFIUM-LICENSE.txt}` with `restartreplace uninsrestartdelete`, `[UninstallRun]` `-uninstall-codecs` cleanup, and alternate directory cleanup.
  - Updated `.github/workflows/build-and-release.yml` to build/test `WinThumbsCodecs` cleanly in CI, and added Rust integration/COM tests plus C# `CodecManagerTests`, `VisualAndUserSimulationE2ETests`, and `SecurityHardeningTests` coverage.

---

## [3.2.2] - 2026-11-10

### Fixed
- **CI/CD Deterministic Lockfile Restore Across .NET 10 Servicing SDKs (`WinThumbsPreloader.csproj`, `packages.lock.json`, `SecurityHardeningTests`)**: Set `<PublishSingleFile>false</PublishSingleFile>` (matching the multi-file Inno Setup layout) to stop `EnableSingleFileAnalyzer` from injecting an SDK-servicing-bound `Microsoft.NET.ILLink.Tasks` package reference into `packages.lock.json`, resolving `NU1004` failures under fail-closed `dotnet restore --locked-mode` when GitHub Actions advances to newer `.NET 10.0.x` patch SDKs (`10.0.404` / `10.0.15`), and added a regression test guarding lockfiles against SDK-servicing pack coupling.

---

## [3.2.1] - 2026-11-10

### Security
- **Elevated Installer EoP & Reparse-Point Hardening (`installer.iss`)**: Eliminated elevated execution of `unins000.exe` from user-writable or `HKCU`-derived directories and removed recursive `DelTree` on `HKCU` registry paths, replacing legacy `%LocalAppData%\Programs\WinThumbsPreloader` cleanup with Win32 `GetFileAttributesW` `FILE_ATTRIBUTE_REPARSE_POINT` verification, strict regular-file allowlisting, and non-recursive `RemoveDir`, and aligned the `_Shutdown` kernel event identifier with `SingleInstanceCoordinator.DefaultScopeId`.
- **Single-Instance IPC & Foreground Least Privilege (`SingleInstanceCoordinator`)**: Scoped user-SID kernel `Mutex` and `EventWaitHandle` DACLs from `FullControl` down to `Synchronize | Modify`, switched external signaling to `OpenEventW(EVENT_MODIFY_STATE)`, restricted `WTP_SINGLE_INSTANCE_SCOPE` overrides to prefixed ASCII identifiers (`<= 80` chars), and scoped `AllowSetForegroundWindow` strictly to peer `WinThumbsPreloader` process IDs instead of `ASFW_ANY`.
- **Centralized Reparse-Point Guard, Cycle-Safe Scanner & Bounded Memory (`PathSecurity`, `DirectoryScanner`, `ThumbnailsPreloader`, `CacheForm`, `WindowsOptimizer`, `AutoUpdater`, `Logger`)**: Added `PathSecurity` to block reads/writes/deletions through NTFS junctions and symlinks across cache backup/restore, icon cache cleanup, post-update markers, and log rotation; added canonical `GetFinalPathNameByHandleW` cycle detection (`MaxDirectoryDepth = 128`) in sequential/parallel `DirectoryScanner` with a bounded 65,536-item `Channel<ScannedItem>` backpressure queue; enforced a 256 MB pre-allocation header/size cap in `CacheForm.SanitizeThumbCacheDirectory`; added random GUID suffixes to `_staging_*` / `_restore_*` directories; and made `WindowsOptimizer.RestartExplorerCleanly` fail closed if `%SystemRoot%\explorer.exe` is missing.
- **Safe XML Migration, Explicit UAC Profile Passing & Supply-Chain Gate (`Settings`, `WindowsOptimizer`, `Options`, `ProgressDialog`, `build-and-release.yml`)**: Hardened `Settings.ApplyUserConfigXmlFile` with `XmlReaderSettings` (`DtdProcessing.Prohibit`, `XmlResolver = null`, 1 MB limit, and reparse-point rejection), passed explicit `-profile-mask` / `-icon-cache-kb` CLI parameters across the UAC helper boundary, scoped `ProgressDialog` `FindWindowEx` lookup to the current PID with `UnmanagedType.Bool` COM marshaling, disabled `<RegisterForComInterop>`, enabled `<NuGetAudit>true</NuGetAudit>`, and enforced fail-closed `dotnet restore --locked-mode`, `DOTNET_CLI_UI_LANGUAGE=en`, and `ISCC.exe` Authenticode verification in CI.

### Fixed
- **Inno Setup 6.7+ Identifier Compatibility & Test Process Teardown (`installer.iss`, `SingleInstanceAndInstallerTests`, `run-e2e-tests.ps1`)**: Prefixed custom Pascal Script file-attribute constants (`WTP_*`) to avoid colliding with built-in `FILE_ATTRIBUTE_DIRECTORY` in Inno Setup 6.7.3+, switched GUI E2E child termination to `Kill(entireProcessTree: true)`, and added workspace-scoped test-process teardown so background test processes never hold locks (`MSB3027`) on `WinThumbsPreloader.dll`.

---

## [3.2.0] - 2026-11-05

### Added
- **Windows Optimizer Module (`WindowsOptimizer`, `WindowsOptimizerForm`)**: Added a dedicated Windows OS & Explorer optimization window accessible from `SettingsForm` (**Optimize OS**), `CacheForm` (**Optimize OS**), and the system tray context menu (**Windows Optimizer...**), featuring:
  - **Thumbnail Cache Protection**: Disables Windows Automatic Maintenance cache purge (`Autorun = 0` across `HKCU`, `HKLM`, and `WOW6432Node` under `VolumeCaches\Thumbnail Cache`), clears Disk Cleanup `StateFlagsXXXX` entries, and supports toggling the `\Microsoft\Windows\DiskCleanup\SilentCleanup` scheduled task.
  - **SMB / NAS & Thumbnail Policies**: Disables `Thumbs.db` creation on network shares (`DisableThumbsDBOnNetworkFolders = 1`) and enforces active thumbnail rendering and local caching (`IconsOnly = 0`, `DisableThumbnailCache = 0`, `NoThumbnailCache = 0`).
  - **Windows Explorer Performance**: Disables Automatic Folder Type Discovery (`FolderType = NotSpecified` under `Bags\AllFolders\Shell`) for instant loading of large media directories, expands folder view cache capacity (`BagMRU Size = 20000`), and expands the Windows Icon Cache (`Max Cached Icons` = `4096` / `8192` / `16384` KB).
  - **Shell Integration & Safe Maintenance**: Registers or removes the cascading Explorer right-click context menu in both Portable mode (`HKCU\Software\Classes`) and Administrator mode (`HKLM\Software\Classes`), rebuilds the Windows Icon Cache (`iconcache_*.db` + `ie4uinit.exe -show`) while keeping `thumbcache_*.db` untouched, restarts Windows Explorer cleanly (`TerminateProcess` exit code `1`), and restores standard Windows defaults.
  - **Smart Hybrid UAC Elevation**: Applies user-scoped (`HKCU`) tweaks immediately without requiring elevation and provides an on-demand **Elevate & Apply (UAC)** helper (`-apply-optimizations` / `-restore-defaults`) for system-wide (`HKLM` / Scheduled Task) settings.

### Fixed
- **Single-Instance GUI Enforcement & System Tray Deduplication (`SingleInstanceCoordinator`, `Program`, `CacheForm`, `Options`)**: Added session-local single-instance coordination (`Mutex` + `EventWaitHandle` IPC) so launching `WinThumbsPreloader.exe` from the Start Menu or Explorer while already running (including when minimized to the system tray) restores and focuses the existing window instead of spawning duplicate processes, ensured only one `NotifyIcon` is ever active per process, and routed all exits through `Program.ExitApplication` / `-shutdown` so tray icons are cleanly removed without leaving ghost icons.
- **Single Canonical Installation Replacement (`installer.iss`)**: Enforced a single canonical installation path (`{commonpf}\WinThumbsPreloader`) with `DisableDirPage=yes` and `UsePreviousAppDir=no`, and added `PrepareToInstall` cleanup that signals `-shutdown`, terminates lingering instances, uninstalls/removes duplicate installations from alternate directories (`%LocalAppData%\Programs\WinThumbsPreloader`, 32-bit Program Files, or prior `Uninstall` locations), removes duplicate per-user Start Menu/Desktop shortcuts, and cleans stale `HKCU\Software\Classes` context menu overrides.

---

## [3.1.3] - 2026-11-03

### Fixed
- **False Cache Reset Alerts & Icon Cache Exclusion (`CacheForm`, `AboutForm`)**: Scoped cache size calculation, backup, restore, and cleanup strictly to `thumbcache_*.db` files and automatically purged legacy `iconcache_*.db` files from backup folders so routine Windows Icon Cache resets (`IconCacheToDelete`) no longer trigger false thumbnail cache reset alerts or restore unsanitized icon cache files.
- **Repeated Reset Alert & Auto-Restore Loop (`AboutForm`, `CacheForm`)**: Fixed the inverted `!recognizedLogged` early-return condition in `AboutForm.CheckForCacheReset` that caused `UpdateTimer_Tick` to re-evaluate cache resets every 250 ms after the first check, synchronized `RestoreThumbsCache` with `CacheBackupLock`, and guarded `ResetRecognized` state transitions while a restore or alert dialog is active.
- **Clean Explorer Termination During Force Restore (`CacheForm`)**: Switched `CloseExplorerAsync` from `Process.Kill()` (exit code `-1`) to Win32 `TerminateProcess` with exit code `1` so `winlogon.exe` does not treat intentional Explorer closure as an unexpected shell crash (Event ID 1002) and prematurely respawn `explorer.exe` mid-restore.

---

## [3.1.2] - 2026-11-03

### Fixed
- **Automatic Settings Migration Across Updates (`Settings`)**: Added `LastUpgradedVersion` tracking and automatic `EnsureSettingsUpgraded()` migration inside the `Settings` constructor (before static `Logger` initialization), invoking `Upgrade()` and overlaying prior `<Version>\user.config` settings in ascending version order so custom backup paths, intervals, and preferences are never reset when installing a new release.
- **Silent Update Auto-Relaunch & Windows Startup Sync (`AutoUpdater`, `installer.iss`, `CacheForm`)**: Removed `skipifsilent` from the Inno Setup `postinstall` `[Run]` entry so silent in-app updates reliably relaunch `WinThumbsPreloader.exe` as the interactive user even when UAC elevation strips custom command-line switches, persisted a short-lived `.post_update_launch` marker to preserve minimized tray state across UAC restarts, wired the system tray **Start with Windows** menu item, and ensured Windows `StartupApproved\Run` state is re-enabled when startup is active.
- **Minimize to System Tray on Window Close (`AboutForm`, `CacheForm`, `Program`)**: Closing the main window (`AboutForm` or top-level `CacheForm`) via the **Close** button or title-bar **X** now keeps the application running in the system tray with background thumbnail cache auto-backup/auto-restore timers active instead of terminating the process (holding `Shift` switches **Close** to **Exit** for immediate termination), and added a **Main Window...** entry to the tray context menu.

---

## [3.1.1] - 2026-11-03

### Security
- **Fail-Closed Updater Verification (`AutoUpdater`)**: Enforced mandatory SHA-256 checksum verification (`requireSha256: true` with `CryptographicOperations.FixedTimeEquals`) before downloading and before launching the installer, restricted initial asset URLs strictly to `github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/` while allowing GitHub CDN hosts only after HTTP redirect, and enforced TLS 1.2/1.3 with post-redirect API URI validation.
- **System Binary Path Qualification & Argument Hardening**: Qualified Windows system executables (`cleanmgr.exe`, `explorer.exe`, `taskschd.msc`) with absolute `System32` / `Windows` paths to prevent binary planting, stripped embedded quotes and blocked leading `-` flags in scheduled task path arguments, and quoted `%V` in `Drive\shell` context menu registry entries.
- **Defensive I/O Bounds, Log Sanitization & Rollback Isolation**: Added 1 MB file size limits, `FileAttributes.ReparsePoint` checks, and `JsonSerializerOptions { MaxDepth = 16 }` to preset loading and drag-and-drop file reads, sanitized CR/LF characters in `Logger.WriteLine` against log injection, and moved temporary cache restore rollback folders from shared `%TEMP%` to user-scoped `%LocalAppData%\WinThumbsPreloader` with random GUID suffixes.
- **CI/CD & Supply-Chain Lockfiles**: Pinned all GitHub Actions in `.github/workflows/build-and-release.yml` to full 40-character commit SHAs with `persist-credentials: false`, committed authoritative NuGet `packages.lock.json` files with `dotnet restore --locked-mode`, and expanded `.gitignore` secret exclusions.

### Fixed
- **Task Scheduler Thread Count Parsing (`ScheduleForm`)**: Replaced raw `int.Parse` with `int.TryParse` and `Math.Clamp` when reading `-m:<threads>` from existing scheduled tasks to prevent `ArgumentOutOfRangeException` on out-of-bounds values.

---

## [3.1.0] - 2026-11-03

### Added
- **Automatic In-App & System Tray Updater (`AutoUpdater`)**: Checks GitHub Releases via `System.Text.Json`, resolves the `-setup.exe` installer asset, downloads atomically to a `.part` file with live progress and MZ/size verification, and launches the Inno Setup installer with `/SILENT /CLOSEAPPLICATIONS` and automatic relaunch (`/AUTOLAUNCH` or `/AUTOLAUNCHMINIMIZED`).
- **System Tray Update Menu & Notifications**: Added a **Check for Updates...** item to the Cache Manager tray context menu and silent startup update checks with balloon tip notifications when launched with `-startminimized`.
- **Automatic Thumbcache Bucket Spillover**: When a primary Windows `thumbcache_*.db` bucket reaches the 1.6 GB soft ceiling guard (`IsBucketSaturated`), thumbnail extraction automatically spills over into the next larger cache bucket (`256` -> `768` -> `1280` -> `1920` -> `2560`) instead of dropping thumbnails or risking Explorer cache resets.
- **Thumbcache Retention & Ceiling Guards**: Added `WTS_SLOWRECLAIM` retention flag during extraction, a per-DB 1.6 GB soft ceiling guard (`MaxSafeThumbcacheDbFileBytes`), and startup `SilentCleanup` scheduled-task protection to prevent Windows Disk Cleanup from wiping the thumbnail cache.
- **CLI Parallelism Shorthand (`-p:<n>`)**: Added `-p:<n>` as a concise CLI alias for `-maxinstances:<n>` to cap concurrent folder preload instances.
- **Automated CI/CD Build & Release Pipeline**: Added GitHub Actions workflow (`.github/workflows/build-and-release.yml`) to run the xUnit test suite, build the `win-x64` Release binary on .NET 10, compile the Inno Setup installer with SHA-256 checksums, and publish GitHub Releases on `v*` tags.

### Changed
- **Start with Windows Enabled by Default**: Enabled `StartWithWindows` by default across application settings, startup registry synchronization, and the Inno Setup installer so thumbnail cache protection is active out of the box.
- **Expanded Documentation & Attribution**: Expanded `README.md` with full v3 architecture diagrams, CLI reference, and v1/v2/v3 lineage credits; synchronized copyright headers across `LICENSE`, `AssemblyInfo.cs`, `LicenseForm`, and localized resources (`EN`/`RU`).

### Fixed
- **Thumbcache Backup & Restore Sanitization**: Sanitized `thumbcache_*.db` IMMM headers and `thumbcache_idx.db` index headers during backup and restore, and switched to `FileShare.ReadWrite | FileShare.Delete` streaming to prevent corruption or lock failures when Windows Explorer holds open handles.
- **Network Drive & UI Stability**: Fixed STA thread crashes on unavailable network drives, throttled high-frequency progress bar UI updates, resolved timer `NullReferenceException` edge cases on form disposal, and excluded heavy raw/video formats from default preload extensions unless opted in.

### Performance
- **Directory Scanner & STA Shell Item Caching**: Optimized recursive directory enumeration, cached parent `IShellItem` COM folders per STA worker thread, and streamlined cache reset checks.

---

## [3.0.0] - 2026-10-29

### Added
- **.NET 10 Windows Desktop Migration**: Upgraded the target framework and build pipeline to `.NET 10.0` (`net10.0-windows7.0`, `win-x64`).
- **Streaming Producer-Consumer Preloader Pipeline**: Replaced upfront full-directory memory buffering with an asynchronous `Channel<string>` streaming pipeline feeding a dedicated pool of STA COM worker threads (`IShellItemImageFactory`).
- **UNC & Mapped Network Drive Resolver (`PathResolver`)**: Added resilient path normalization and mapped-drive-to-UNC fallback (`WNetGetUniversalName`) for NAS and SMB shares.
- **Redesigned Bulk Preloader UI**: Replaced the legacy bulk preloader dialog with a responsive multi-path editor supporting comments (`#`), environment variable expansion, live path validation, and bounded concurrency (`-maxinstances:<n>`).
- **Automated xUnit Test Suite**: Added unit, concurrency regression, and real STA COM integration tests (`WinThumbsPreloader.Tests`).

### Fixed
- **24-Hour Scheduler & Resource Leaks**: Fixed 24-hour interval truncation in scheduled tasks and eliminated GDI `HBITMAP`, COM `IShellItem`, timer, and process handle leaks during long preloading runs.
- **Cleanup of Tracked Build Artifacts**: Removed tracked `.vs/` and build output artifacts from version control and hardened `.gitignore`.
