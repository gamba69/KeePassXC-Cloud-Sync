# User guide

## Automatic updates

The portable application checks published stable GitHub releases on startup and
once per day. In **Settings / Updates**, automatic checks and background downloads
can be enabled or disabled. Install a prepared update on exit (default), by
accepting a restart prompt, or manually. **Check for updates** also initiates
an on-demand check.

For an immutable GitHub release the updater cryptographically verifies GitHub's
signed release attestation using Sigstore and the pinned GitHub TUF root. If the
release is not immutable, the user sees an explicit authenticity warning; the
ZIP SHA-256 check is still required. If immutable verification fails, the update
is rejected. No GitHub CLI or separate updater is required on the user's machine.

In **Settings / Updates**, when no newer release is available the Install now
button becomes **Repair…**. It can also retry after a failed update check without
hiding the error. Repair first requests confirmation, then downloads and
authenticates the published current release before reinstalling the application's
own files. Cancel leaves the application unchanged. If a newer release appears
instead, installation requires a separate normal upgrade confirmation.

The same operation is available from the command line: exit the running
application (including its tray instance) and launch
`KeyPassXCCloudSync.exe --reinstall`. This one-shot command
accepts the same version or a newer published release, but never downgrades. A
same-version reinstall requires GitHub Release Immutability, full Sigstore/TUF
verification and explicit confirmation; cancelling does not schedule an
automatic reinstall on exit. The option is never written to autostart settings
or passed to the newly installed executable on restart. It is not a cloud sync
diagnostic and does not intentionally change database content.

Updates replace application-owned files only. KDBX databases, the local INI,
user data, credentials and an external Proton CLI are never upgraded or deleted.
The application completes in-flight cloud operations and closes before a
short-lived copy of its EXE replaces runtime files. The previous version is
retained for recovery if the update is interrupted; a later launch cleans the
temporary files. Without write access to the installed directory, installation
is refused rather than requesting elevation.

## Obsolete application files

Updates track the installed files per portable directory using SHA-256 in
`%LOCALAPPDATA%\KeyPassXCCloudSync\updates\owned`. On later upgrades, runtime
files removed from the new release are deleted **only** if the updater recorded
them in a prior successful installation and their bytes are unchanged. Files
from manual/legacy installations have no ownership record and are retained;
changed files are also retained. Deleted files are backed up for rollback.

## Requirements and deployment

- Windows x64, a working copy of KeePassXC or another application that can safely save `.kdbx` files, and sufficient disk space for local history and startup backups.
- At least one supported cloud account; each cloud requires its own provider-specific setup.
- Optional official Proton Drive CLI if that cloud is used. The desktop Proton Drive application alone does not replace the CLI.
- Published NativeAOT builds do not require a system-wide .NET runtime. Developers building source need the .NET 10 SDK.

Extract the release to a directory of your choice. There is no installer. For multiple independent vaults, use separate configuration and local state paths. Run `KeyPassXCCloudSync.exe`; the app starts normally in the foreground. Close the window to keep background synchronization in the tray when configured; use **Exit** from the tray when you want to terminate the process.

## First configuration

1. Make a manual, offline backup of your encrypted vault **outside the synchronized remote folders**. Include your separately protected key file in your own recovery plan.
2. Open **Settings**. Select the actual KDBX on this computer; do not pick a cloud-drive mirror that another sync utility already modifies. Choose a separate writable directory for `state.json`, local backups, history, conflicts and test reports.
3. Keep synchronization disabled until cloud connectivity and conflict preflight are verified.
4. Open **Clouds**, add a connection, give it a unique display name, and choose a new empty remote subdirectory (for example `KeePassSync`). The directory must not contain a different vault or another application's incompatible data layout.
5. Authorize the provider, save the connection and run **Diagnostics → Cloud tests**. The tests use an isolated randomly named test folder, not your working database.
6. Review the read-only preflight and enable synchronization. When local and remote KDBX files disagree without a provable common history, the application must not select one silently.
7. Make a non-sensitive test change in KeePassXC, save and verify successful synchronization. Recheck from a second device before depending on the setup.

## Provider setup

### Google Drive

The application connects via the Google Drive API using OAuth. Use the configured Desktop OAuth client; the refresh token is stored in the local Windows Credential Manager. Select the intended Google account in the sign-in browser and verify that the account shown in the application matches. Google scope restrictions may mean that an existing folder created outside the application is not visible; allow the app to create its own remote directory. A missing or revoked refresh token requires a new sign-in. The built-in Google Desktop OAuth client ID and client secret identify the publicly distributed application and are not confidential credentials. Never commit refresh/access tokens, user passwords or service-account keys. Existing connections with a different Client ID or an explicit ClientSecretCredential retain those overrides; sign in again if changing the OAuth client.

### Proton Drive

The official `proton-drive.exe` is **not included in the portable ZIP**. On creating/editing a Proton connection, the application offers to download it from Proton when it cannot find an executable, validates the published SHA-512 and installs it under the current user's local application data folder. Alternatively, install the CLI manually. The application searches beside its executable (including `tools/`), then its managed local tools directory, then Windows `PATH`. The cloud editor offers Browse to choose a custom path and Auto to restore automatic discovery. Authorize with the same Windows user account. The writable root is `/my-files`; the configured **Cloud directory** is relative to that root and may be nested. The CLI manages its own cache and session; no CLI cache directory is exposed by the GUI. Use **Diagnostics** to verify access and check the CLI account separately. In Settings, the independent Proton CLI update checkbox checks the official release index once per day. The manual version check shows its current stage, the selected executable and the published version. An unrecognized version response is not treated as proof that the installed CLI is outdated; open the result details for the exact version command and technical error. Updates download, verify SHA-512 and wait for Proton synchronization to become idle before replacing the binary; a restart is not required. An explicitly selected but missing CLI path never silently falls back to a different binary. If a CLI is already installed in the managed directory, the editor offers to switch to automatic discovery rather than downloading again. After the user approves download or reuse for an existing connection, the obsolete executable selection is saved immediately, even when the dialog is later closed without saving other edits. Newly created connections still require Save connection.

### S3 or Cloudflare R2

Create the bucket and scoped application credentials at the provider. Configure the HTTPS endpoint, bucket name (the S3-specific root), region and access key. The key pair is stored in Windows Credential Manager. Cloudflare R2 often uses `auto` for the region; AWS S3 uses the actual region. Providers must support the operations and consistency needed by the V2 protocol. Do not put the bucket into the remote directory field a second time.

### HTTPS WebDAV

Use the actual WebDAV endpoint (not merely the provider's web management login page) and a dedicated account or application password with appropriate access. Verify the TLS certificate; disabling certificate verification is not supported. Some NAS and commercial-drive plans require WebDAV to be enabled separately. For reliable competing writes, strong ETags and `If-Match`/`If-None-Match` behavior are required; servers that do not provide CAS have limited concurrency guarantees.

## Synchronization and status

### Enabling with temporarily unavailable replicas

An unauthenticated cloud, unreachable server or provider timeout does **not** require you to remove that cloud from your configuration. Activation preflight examines each configured replica independently, then permits a **partial** start when at least one replica is fully inspected and its visible version graph and the local KDBX have a safe, consistent interpretation. The confirmation identifies each unverified cloud and warns that its versions have **not** been checked. The application performs the same read-only inspection again just before enabling; changed observations cancel activation.

Clouds that were skipped retain their configuration and will be retried by the normal worker. An available cloud can receive the current revision while unavailable replicas remain `NEEDS_AUTH` or `ERROR`; the overall status is `PARTIAL`, never `SYNCED`. Recovery triggers a fresh scan. A replica with the expected ancestry can catch up; independent heads require manual conflict resolution. An incompatible vault identity, invalid immutable history, unreliable remote revision, conflicting topology or missing confirmed history still blocks activation or publication. If **no** cloud can be verified, activation is denied. Preflight cannot rule out a conflict in a cloud that was offline; keep an independent backup before continuing.

The **Status** page uses one balanced horizontal panel with synchronization state and live activity, followed by clearly labeled vault, last-check and last-change fields. Each metadata field has a caption above its value. The panel uses comfortable inner spacing and compact 40-DIP actions rather than oversized buttons. Long paths, dates and status messages have full-text tooltips. At narrow widths the actions become icon-only, without stacking the panel into multiple rows.

The **Status** page summarizes the local vault and per-cloud states. **SYNCED** means the current version has been confirmed at all configured, available replicas *on this computer*. **PARTIAL** means only a subset is confirmed. **CONFLICT** means independent revisions need a user decision. **NEEDS_AUTH** means local access is not configured; **ERROR** indicates a failure. Not every network error is an authentication failure.

Each enabled cloud has its own asynchronous polling worker and interval. A slow provider cannot postpone routine checks of other providers. A change to the local KDBX triggers a safety reconciliation after debounce and stability checks. Remote checks primarily inspect metadata and device pointers; unchanged KDBX bodies should not be downloaded repeatedly. A paused vault does not publish KDBX changes, but topology and status checks can continue.

Use the compact refresh button on an individual cloud card to request **Sync now** for that provider without waiting for its normal interval. A repeated click during an active check schedules at most one additional check, never a concurrent duplicate of the same worker. The card displays the current transport stage and elapsed time while active, then the countdown to its next scan. Hover over the activity line to see the current or last operation’s queue and Proton-session waits, execution duration, requests, attempts, retries and payload counters; these are separate from the historical usage table. A long request is not automatically considered failed: the underlying provider's timeout and retry policy decide whether a transport operation has failed. If a new KDBX version is found, the coordinator must inspect other possible heads before installing or publishing a result; this necessary safety sweep can wait for a slow or unavailable peer.

On an individual cloud, **Connection diagnostics** opens immediately and runs a read-only check in the background. The window shows actual transport stages, individual diagnostic step results as soon as they are available, total and current-stage elapsed time, the configured operation timeout, HTTP/CLI counters, and final statistics for that operation alone. **Cancel** requests cancellation without blocking the interface; the window retains the journal while the provider finishes cancellation. The final report includes completed, interrupted and not-run configuration, authentication and directory results, even on cancellation. Waiting for the shared Proton session or a connection queue is distinguished from waiting for a cloud response. A resource wait timeout is shown separately from an offline cloud. Use **Copy log** to copy the journal for troubleshooting.

The **Clouds** page shows the provider, remote directory, last check, countdown and operation statistics. The **Computers** page shows known and archived participants. The **History** page provides revision and local startup-backup information. Diagnostics can emit detailed technical messages; treat them as potentially sensitive environment data and redact before sharing. The interface translates recognized network and OS failures into the selected RU/UA/EN language. Raw Windows/provider exception details are preserved for technical diagnosis and may be in the operating system language; never publish unredacted diagnostics.

## Interface walkthrough

The screenshots below reflect the current Windows desktop interface used in the
repository, README and public Pages site.

### Promotional overview

The following banner is a visual illustration; the individual screenshots
below show actual pages of the Windows desktop application.

![KeyPassXC Cloud Sync promotional banner](images/hero-collage.png)

### Status page

The main **Status** page summarizes the global result, the local vault path,
the last completed check, the timestamp of the last local change, the next
polling target and the immediate **Synchronize** / **Stop** actions.

![Status page](images/status-page.png)

When the window continues below the initial banner, the same page shows the
**Clouds** and **Computers** sections in one dashboard. This lets the operator
compare the global state with the per-cloud and per-computer cards without
leaving the page.

![Status page with cloud and computer sections](images/status-sections.png)

### Clouds page

The **Clouds** page is the administrative view for configured providers. It is
used to inspect status, edit provider settings, remove a connection or open the
provider-specific account dialog when one exists. The same card layout is reused
for WebDAV, S3/R2, Google Drive and Proton Drive.

![Clouds page](images/clouds-page.png)

### Computers page

The **Computers** page manages the shared topology. It lists known computers,
shows the current computer, exposes rename/remove actions, and includes the
local **Leave synchronization** action in a clearly separated danger zone.

![Computers page](images/computers-page.png)

### Settings page

The **Settings** page is split into local settings for the current computer and
shared settings that propagate through the topology. The upper part shows path
selection, file-stability settings and synchronization timing defaults.

![Settings page top](images/settings-page-top.png)

The lower part continues with backup retention, local computer behavior and the
remaining shared history/statistics options, followed by the save/reload
commands.

![Settings page bottom](images/settings-page-bottom.png)

### Diagnostics page

The **Diagnostics** page runs isolated checks. It contains test categories,
cloud selection, notification test support and a live execution log area. The
working KDBX is not modified by the isolated cloud test folder.

![Diagnostics page](images/diagnostics-page.png)

### History page

The **History** page combines manual conflict-resolution controls with the
protected-data inventory. The protected-data table lists startup backups, backup
copies, conflict copies and the JSON version-history metadata directory.

![History page](images/history-page.png)

### About page

The **About** page combines the connection-performance table with library,
platform and rendering information. This page is also the most convenient place
for copying sanitized diagnostics before reporting an issue.

![About page](images/about-page.png)

## Conflicts, disappearance and recovery



When manually resolving a conflict, **Prepare Merge** makes a fresh folder under `data/merge/` with working copies of the active branches. Merge in KeePassXC, verify the result, and either save it as a new KDBX or overwrite **one prepared working copy**. Then select that saved file using **Confirm Merge**. Never edit `data/conflicts/`: those files are immutable originals, and the program verifies them against the original version hashes. If the result is byte-identical to one original version, the program requires an additional explicit confirmation because the other branch’s changes are being deliberately discarded. All original branches remain in history.
If independent KDBX revisions appear, do not manually overwrite one remote file with another. Preserve both copies and merge in KeePassXC, then save a deliberate resolved revision. Never delete the sole known good revision to make a status look green. If the remote working file disappears, the application must not delete the local KDBX to mirror that deletion. If a cloud is inaccessible, distinguish network failure, permissions, missing identity and conflicting history before resuming writes.

Keep at least the configured retention set: by default, a minimum of 20 backups and all backups younger than 30 days (subject to the documented ancestry and protected-conflict rules). Optional startup backups are local and disabled by default; if enabled they run before the first synchronization cycle. Local startup-backup errors produce warnings, not silent destructive recovery.

### Offline USB backups

In Settings, under the local backup options, select a folder on the connected backup drive, enable automatic USB backups, set the interval and retention count, and save. The filesystem serial identifies the drive regardless of its letter. Formatting requires selecting the drive again. A fixed local volume may also be selected because some USB SSDs and encrypted devices report themselves as fixed drives.

For example, a backup of `Passwords.kdbx` is named `Passwords 2026-12-29 20-45-49.kdbx` using the computer’s local time. If the name is taken, the next copy gets a suffix such as `-2`. Older `-usb-` names still count toward the interval and retention limit. Reserve these filename patterns for automatic backups in the selected folder.

The application checks approximately every ten seconds while running, including in the tray and with synchronization disabled. It backs up only the local encrypted KDBX, without cloud access or decryption. The most recent published USB backup for the same database filename in the selected folder sets the minimum interval (24 hours per day). Use separate folders for unrelated databases with the same filename. Old copies are removed only after a verified new copy is published. A desktop notification reports success or failure. Keep the drive disconnected between backups and use Windows safe removal after copying finishes.

## New computer and multi-cloud topology

Every computer must have a unique installation identity and **its own state directory**. Do not copy `state.json` from a different PC. On a new computer, connect to a known remote vault and complete local provider authorization; the program may advertise cloud connections as suggestions, but secrets do not propagate in topology. Shared topology changes may be queued; publication and acknowledgment are distinct events. Deleting an archived cloud record does **not** erase remote KDBX history. Removing a computer from topology does **not** revoke its credentials at the cloud provider: rotate or revoke those separately.

## Tray, startup and shutdown

The tray icon may change color to represent attention/error states. The taskbar uses a platform-specific status indicator when Windows ignores dynamically replaced icons. On Windows, optional autostart is stored under the user's Run registry key. **Exit** terminates the process; closing the main window does not necessarily stop synchronization. Use the visible status and logs to confirm the service is idle or stopped before maintenance.

## Local files and privacy

The encrypted database is a user-chosen `.kdbx` file. `state.json`, `backup/`, `startup-backups/`, `history/`, `conflicts/`, topology cache and logs belong to the private local data directory, not a shared copy of another machine's state. UI geometry and view flags are stored locally under the application data `ui/` folder. OAuth and S3/WebDAV secrets are kept in Windows Credential Manager; Proton CLI uses its own session. Never upload these files or unredacted diagnostic logs to GitHub.

## Existing installations and initial configuration

This repository is a clean initial-release distribution. It does not upgrade or rewrite configuration/state from earlier unpublished builds. Do not install over a running sync process. Take an independent copy of the local KDBX and protected data, use a separate working folder when evaluating this release, and configure each provider explicitly. An enabled cloud with unsupported options will be rejected rather than silently redirected to another remote path. Never reuse another machine's `state.json` or remove a remote directory to force a new start. The protocol retains schema 2 for safe interpretation of supported cloud data; this does not provide a general-purpose local migration path.

## Performance statistics in 7.1

Operation duration statistics start afresh with the 7.1 statistics format. Both the median and nearest-rank P₉₅ are calculated from exact millisecond duration counts, without coarse bins or upper-bound approximations. Existing exact-duration measurements from 7.1 are retained, including when earlier JSON has an unused interval field. Other recorded counters (operations, transferred bytes and failures) are retained on upgrade. Older peer duration snapshots are ignored until the remote computer upgrades and publishes its 7.1 statistics. This affects performance statistics only: vault versions, KDBX backups, merge history, connection settings and synchronization safety state are never reset.
