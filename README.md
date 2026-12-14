# CloudInlet

For removal and recovery, see [uninstalling CloudInlet and managing retained data](docs/UNINSTALL.md).

New users can install CloudInlet 1.2.5 directly. If you still use CloudBay, complete the upgrade to CloudInlet 1.2.2 first. Version 1.2.5 opens an existing CloudInlet profile in place. [Upgrade instructions](docs/REBRANDING.md)

CloudInlet is a native Windows backup, sync and file transfer client. Install the free **Backblaze B2** connector for backup and sync, or add **OneDrive** for file transfers. It runs in the background, uses **WinUI 3 Mica Alt**, and integrates with File Explorer through the Windows Cloud Files API. Mountain Duck is not required.


## Provider connectors

The connector-enabled EXE, MSI, portable and MSIX builds start with the shared engine. Open **Cloud services** and select **Install** next to Backblaze B2 or OneDrive. You can also import a signed private pack. **Settings → Updates and about** manages connector updates. [Try the public packs](docs/CONNECTORS.md#try-the-published-connectors) · [Measured package sizes](docs/CONNECTOR_VERIFICATION.md) · [Distribution workflow](docs/CONNECTOR_RELEASES.md) · [Store policy and certification](docs/STORE_CONNECTORS.md)

The central directory lists the current version and SDK compatibility of each provider. [Connector directory](https://github.com/TahsinFaiyaz30/CloudInlet-Connectors) · [Backblaze B2 release history](https://github.com/TahsinFaiyaz30/CloudInlet-Connector-B2) · [OneDrive release history](https://github.com/TahsinFaiyaz30/CloudInlet-Connector-OneDrive)

## Features

### CloudInlet Web

Open **CloudInlet Web** in the Windows sidebar, configure your website and connect a storage location. Update both the Windows app and the web service before starting a new pairing.

1. Choose **Pair a browser** and keep that page open. **Open in browser** copies the ten-character code and opens your website. **Copy link** copies only the public website address.
2. On another device, scan the QR with your camera or choose **Scan QR code** or **Enter code** on the website. Treat the QR like the code. Each browser submits its own request.
3. On the PC, expand the request and check the browser, device, IP address and time. Choose **Confirm pairing** only for the browser you recognize. All other requests for that code are declined. Cancelling, replacing the code, leaving the page or reaching the five-minute deadline ends pending requests.

**Pairing history** shows code, QR and password attempts. Search by device, username or other details, filter by outcome, sign-in method, device and date, or sort by time. Windows encrypts history for the current user. Password history shows whether the server verified a sign-in, without recording the password. **Revoke access** signs out an active browser. Deleting history keeps access unchanged. Use **Manage devices** to review access independently. Pairing notifications can be turned off in **Settings → Notifications**.

Manage optional password sign-in in the app. Share links can expire, require a separate password, or be limited to invited email addresses when the deployment has email delivery. The active owner's browser opens the original file or folder in My files.

The Store install appears in the Windows Share sheet. With the EXE or MSI install, select **Show more options → Share with CloudInlet**, or use **Send to → CloudInlet** for several files and folders. All distributions also offer **Share files** and **Share a folder** under CloudInlet Web in the app. Choose a backup, set link permissions and select **Create link**. Items outside the chosen backup are copied to its **Shared files** folder. CloudInlet verifies the cloud copies before enabling **Copy link**.

The Windows app can publish version-specific, temporary file permissions from a compatible connector. Those versions stay available while the PC is off until the permissions expire. For a live folder or a connector that keeps its credentials on the owner's machine, run a gateway on a separate always-on host. File contents travel directly between the browser and the storage or gateway. [Gateway setup and supported operations](tools/CloudInlet.WebGateway/README.md) · [Connector development](docs/CONNECTORS.md)

### Windows desktop

- Notification area icon and activity flyout with live per-file uploads/downloads, waiting counts, recent history, pause/resume, quick settings, and full settings. Activity includes All activity, In progress, Queued, and History filters.
- Native Windows notifications with action buttons for reviewing problems, retrying sync, opening folders, and downloading or installing the matching update. Notification categories, completion summaries, and sound are configurable under Settings → Notifications.
- Files On-Demand, native Explorer status, download progress, always-available files, and freeing local space.
- Virtual drives in File Explorer. Choose a letter and access mode for each connected location.
- Windows Storage Sense integration for eligible clean, unpinned cloud content. Windows owns cache retention; configure it through **Settings → Files and storage → Windows Storage Sense**.
- Backup for Desktop, Documents, Pictures, Music, Videos, Downloads, Favorites, Contacts, Saved Games, Links, Searches, and 3D Objects where Windows makes them available. Choose the current Windows folder, its matching folder in another cloud account, or a browsed folder. Copy, verified move, and turning on without importing are explicit choices before changing the real Windows default location.
- Custom personal folder backup in its existing location, with its own native sync root. No symlinks or mounted drives.
- Reviewed imports from local folders, external drives, mounted drives, and existing Windows cloud folders. Whole-account shortcuts appear on Folder backup; personal-folder setup shows only matching folders from each account. Independent folder choices stay available while another change is queued or applying.
- Stopping personal-folder backup offers a selected local or existing cloud location with Copy or Move, or stopping without restoring files. Optional freeing of downloaded CloudInlet copies keeps B2 files; unsynced local contents remain on this PC. Verified moves retain changed or blocked originals and report them. Moving out of CloudInlet removes its current B2 copies through normal deletion sync; older versions follow bucket policy.
- Direct server-side import from Backblaze B2 buckets accessible to the connected account, with immutable source versions, explicit destination review, and interrupted-import history. OneDrive accounts are available through the direct transfer dialog; other planned connectors retain their Coming soon status.
- Direct OneDrive ↔ Backblaze B2 transfers through CloudInlet, with real cloud accounts and folder browsing, Copy/Move, exclusions, conflict review, durable progress and bounded RAM streaming. The same endpoint adapters also support explicit local sources and destinations. See [cloud transfer behavior and validation](docs/CLOUD_TRANSFERS.md).
- Persistent B2 connections, reusable exclusive upload sessions for small files, resumable multipart uploads, parallel resumable downloads, separate upload/download concurrency, and shared speed caps.
- Original Windows and custom folder icons are retained when personal folders are backed up. Standard Windows compatibility junctions inside Documents are skipped without following their targets.
- Durable sync state, conflict copies, exact-set review of large deletion batches, version-preserving B2 deletion, empty-folder sync, and previous-version restore.
- Visual exclusions: browse for files or folders, choose file types, match names, or assemble advanced path patterns from named parts. Rules can apply to all backups, one backup, or a specific folder, and can be edited, disabled, or removed.
- Optional pause on metered connections or Battery Saver, sign-in startup, and Windows light/dark/system themes.
- Application keys, OneDrive tokens and upload-session checkpoints protected with current-user Windows DPAPI. Account disconnect offers **Disconnect only**, **Download files, then disconnect**, and **Remove local cloud copies, then disconnect**. Disconnect only is the default; local cleanup removes only verified unchanged copies and retains other files.
- GitHub updates retain the installed Debug/Release flavor and EXE/MSI installer. Settings → About CloudInlet offers manual checks, an automatic check interval, optional automatic download, and optional silent installation. Microsoft Store packages use Store updates.

## Run

Use the complete self-contained x64 release folder. For a source build with a local connector catalog, run these commands in PowerShell 7. Choose a new output folder for each preview.

```powershell
pwsh -File scripts/build-connectors.ps1 -OutputDirectory artifacts/connector-preview -Preview
& '.\artifacts\connector-preview\App\CloudInlet.exe' --connector-lab --page=connectors
```

Windows 11 on x64 is recommended for Mica Alt. The project minimum is Windows 10 build 19041; Files On-Demand requires a **local fixed NTFS drive**. The release includes its .NET and Windows App SDK runtime files. Keep all files in the release's `App` folder together.

For a per-user installation, run **`Install.ps1` from the extracted release folder**. It adds a Start menu shortcut and a Windows Installed apps entry, without elevation. Before uninstalling, choose **Download files, then disconnect** if online-only files need to become independent local files.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1
```

## Use a cloud location as a drive

Starting in 1.5.0, CloudInlet uses the built-in Windows network drive support. If you used a read-only drive in 1.4.4, mount it once in this version and choose the access you want. CloudInlet no longer requires WinFsp.

1. Connect an account in **Cloud services**. For Backblaze B2, clear **Sync a folder on this PC** to skip local backup setup. Enter a bucket name to preselect it for new drives or leave it blank. CloudInlet selects the only accessible bucket automatically when there is just one.
2. Go to **Storage → Virtual drives → Mount drive** and choose a free letter, an account and a folder or storage root. You can choose any bucket accessible to the account. Set **Name in File Explorer** to give the drive a name that survives a restart, or leave it blank to use the storage root and selected subfolder.
3. Leave **Allow changes in File Explorer** checked to edit cloud files. Turn it off to limit this drive to browsing, opening and copying files out. Available operations depend on the connector and account permissions.
4. Choose **Mount drive**, then **Open**. Find the drive under **This PC → Network locations** by its display name. Repeat with another letter for additional folders or accounts.

File Explorer shows a network drive while CloudInlet runs, including in the system tray. Close open files before quitting. CloudInlet disconnects drives on quit and reconnects them when it starts. If a letter is occupied, free it and choose **Retry**, or **Remove** the saved entry and choose another letter. **Eject** disconnects the drive and forgets its startup setting. Cloud files stay in place.

Drives operate independently of folder backup and CloudInlet Web. Changes go to cloud storage, including deletions. The connector determines whether deleted files can be recovered. B2 uses the cloud Trash preference for a drive with a Trash binding. A move can involve several storage operations. If interrupted, check both locations before retrying.

Drives require an internet connection and the built-in [Windows WebClient redirector](https://learn.microsoft.com/en-us/iis/publish/using-webdav/using-the-webdav-redirector). Microsoft has [deprecated WebClient](https://learn.microsoft.com/en-us/windows/whats-new/deprecated-features), so it may be unavailable on some systems. Windows limits file transfers to 50,000,000 bytes by default and limits the size of directory listings. Use **Activity → New cloud transfer** for larger items. CloudInlet leaves these system settings alone. Windows may cache files, and previews or indexing can incur provider charges. CloudInlet uses a temporary file during an Explorer upload and deletes it when the write closes.

## Connect B2

In a connector-enabled build, open **Cloud services**, select **Install** next to **Backblaze B2**, then choose **Connect**.

1. Create or select a private B2 bucket. Use a bucket-scoped application key with `listFiles`, `readFiles`, and `writeFiles` access and **Allow List All Bucket Names** enabled. Previous-version server-side restore also needs access to the version being restored.
2. Open **Settings → Account**, enter the bucket name, key ID, and application key. Advanced connection options let you choose a dedicated local CloudInlet folder and a cloud prefix such as `CloudInlet/`.
3. Connect. CloudInlet discovers the account and bucket, registers its native Explorer folder, and starts syncing. Keep keys out of screenshots and diagnostic attachments.
4. Open **Folder backup** to see the destination and its folders. Select a folder to see its PC and cloud paths. Use its switch to review Windows save locations, or **Show all** for more Windows folders. Use **Add folder** to sync another folder in place or choose a separate destination for one-way backup or two-way sync. Redirected cloud folders require explicit review, and Windows policy restrictions remain enforced. Use **Import files** to copy an existing folder without changing its Windows location, or to import directly from an accessible B2 bucket.
5. In Explorer, use availability commands for offline access. The **Storage** page can pin/free files and folders, browse B2 versions, and restore a selected version. Its folder selector includes custom backup roots.

Closing the main window keeps CloudInlet running. After an account is configured, normal launches, Windows sign-in startup and ordinary duplicate launches keep it in the tray. First-time or incomplete setup shows the window. Use the tray menu's **Open CloudInlet** to show it and **Quit CloudInlet** to exit; explicit `--show` also opens the window.

For OneDrive, open **Activity → New cloud transfer** or **Import files → Cloud storage → OneDrive ↔ Backblaze B2**. Choose **Sign in with Microsoft**, then browse the actual account and cloud folder. CloudInlet supplies its public application registration; users do not need to configure Entra. Review both locations, Copy/Move, conflicts and exclusions before starting. The OneDrive sync client is optional. Direct cloud transfers retain metadata-only restart checkpoints and stream their payloads through bounded RAM. See [provider behavior, recovery and measured validation](docs/CLOUD_TRANSFERS.md).

Right-click the notification icon for a Fluent menu with **Open CloudInlet**, **Open folder**, **Pause/Resume syncing**, **Settings**, and **Quit CloudInlet**. The activity window and menu request foreground input when opened by the user, support keyboard focus, and dismiss when another window becomes active. The icon moves during active file work; periodic checking, up-to-date, paused, offline, and attention states have distinct still badges. Windows' reduced-motion and high-contrast preferences suppress animation.

Activity rows offer **Open folder** when their local folder is available. **View in cloud** opens that exact file's retained B2 versions under **Storage → Backed-up files**. Actions retain the event's backup root, bucket, and prefix and are hidden when those no longer match. Old history without saved location identity remains readable without guessing a destination.

## Choose exclusions

Open **Folder backup → Tools → Exclusions** or **Settings → Files and storage → Exclusions**, then select **Add exclusion**. File and folder selections use the Windows picker and stay tied to the backup containing the selected item. File-type and name rules use ordinary text and matching choices. The advanced builder offers literal text, any text within a name, one character, folder separators, and any number of subfolders; parts can be moved or removed. Its preview and optional example check show how a rule behaves before saving.

Choose whether a rule matches files, folders and their contents, or both, then choose its scope. Exclusions skip backup and sync; existing local files and cloud copies are retained. Removing or disabling a rule resumes normal reconciliation. Previously saved patterns keep their original behavior until explicitly edited; disabling them preserves their exact pattern.

**Choose an example file** opens the native Windows chooser and fills in its extension without opening the file. Cancelling keeps the current draft. For a file without an extension, choose that individual file or use a Name rule. Selecting an entire backup folder as the scope applies the rule to that whole backup, including its subfolders.

## Data and recovery

New profiles live in `%LOCALAPPDATA%\CloudInlet\Client`. Existing profiles use the location selected in 1.2.2, which can be `%LOCALAPPDATA%\CloudBay\Client`. That folder holds settings, protected credentials, sync databases, backup selections and activity history. Recovery copies under the sync root’s excluded `.cloudbay\Recovery` remain available for review.

Uploads of **64 MiB or larger** use streaming multipart transfer. Confirmed B2 parts survive an interruption and app restart when the source is unchanged; smaller uploads are atomic and retry that file from its beginning. Download staging saves confirmed chunks under the excluded `.cloudbay\transfers` directory, verifies saved bytes before reuse, and verifies the completed file before installation. Native on-demand reads can resume from Windows' retained cache after provider restart. Before releasing clean cloud data to an app, CloudInlet checks the assembled native cache, including the retained prefix, against the cloud version's whole-file checksum. A failed check gets one automatic fresh download; another failure stops the read. Unsent local edits are preserved. Foreign legacy versions without a whole-file checksum receive transport, identity, and length checks but cannot receive the same checksum guarantee.

Open **Settings → Transfers and power → Transfer performance** to choose Intelligent, Maximum throughput, or Manual. These preferences apply to local → cloud, cloud → local and cloud → cloud transfers. Intelligent uses a bounded CPU/memory-aware budget; Manual exposes separate upload and download request limits shared across connected accounts, files and large-file parts. Existing aggregate speed caps still apply. Hashing and verification have their own shared limits, so increasing network slots does not create the same number of disk-hashing workers. Bounded preparation supplies tiny files while large sources prepare, and upload/download workers can start another file while earlier transfers are verified or installed. HTTP/TLS connections and upload sessions are reused across files. Each cloud file still requires provider requests, so tiny-file throughput depends on network latency as well as bandwidth. Live Activity and the tray show measured per-file and total upload/download speeds, with smoothing and idle expiry. Checkpoint bytes do not inflate rates, and verification shows its own phase before a native download enters completed history.

Private unfinished download parts older than seven days are removed during periodic maintenance when unlocked. Managed unfinished uploads are cancelled when their source disappears or their checkpoint has been inactive for seven days. These scratch checkpoints are separate from Windows' downloaded-file cache and from retained Recovery copies.

With the B2 connector updated to 1.0.11, deleting a synced file on your PC normally moves its cloud copy to Cloud Trash. **Settings → Files and storage → Permanently delete cloud versions** bypasses Trash and deletes reviewed versions. Bucket lifecycle rules still apply. CloudInlet reconciles changes made on multiple computers and preserves conflicting edits as separate files. Folder backup does not create a Windows disk image or a consistent snapshot of locked applications and the registry.

Microsoft's **Windows Backup** app remains tied to Microsoft accounts and OneDrive. CloudInlet uses the documented Windows folder defaults and Cloud Files integration. Files On-Demand supports eligible NTFS folders. Virtual drives use the Windows network redirector independently.

## Build and verify

```powershell
dotnet build CloudInlet.sln -c Release -v:minimal
dotnet test CloudInlet.Tests\CloudInlet.Tests.csproj -c Release --no-build -v:minimal
.\scripts\build-release.ps1
```

The central product version is in `version.json`. The release script creates `artifacts\release\CloudInlet-<version>-win-x64.zip`, an extracted portable package, and its SHA256 checksum. `CloudInlet.exe --ui-smoke` captures the UI into `artifacts\ui-smoke` using fresh processes for both themes, isolated storage, and presentation fixtures for all seven client states. It checks focused Settings routes, retained drafts, keyboard focus, activity scrolling, provider discovery, and tray action reachability. These fixtures do not connect to a provider or modify the controller's account. The [live validation CLI](tools/CloudInlet.Validation/README.md) uses a separately provisioned bucket-restricted key and a generated test prefix; it never redirects real Windows personal folders.

See [architecture and primary documentation](docs/ARCHITECTURE.md), [Windows 11 interface design](docs/UI-DESIGN.md), and [verified release scope](docs/VALIDATION.md). Public distribution needs the publisher's code-signing certificate; this local release is unsigned.

The [roadmap](docs/ROADMAP.md) lists available storage modes and planned providers. Virtual drives support both read-only and writable access with compatible connector accounts.

## Live development window

`scripts/run-dev-live.ps1 -Watch` keeps an isolated development copy open. While the watcher is enabled, every successful app build automatically writes `artifacts/live/build-ready.json` and refreshes the window. It copies completed binaries away from the build folder, so the open app does not lock the next build. A refresh gracefully restarts the window and restores its selected page, including a focused Settings detail page. Failed builds leave the current copy open; the last working build is retained for rollback.

Start the watcher in one PowerShell session, then build normally in another:

```powershell
.\scripts\run-dev-live.ps1 -Watch
dotnet build CloudInlet.sln -c Release -v:minimal
```

The development copy uses `--ui-live`, separate per-user state, and a separate instance identity. It does not modify the regular account's state or the Windows sign-in startup entry. UI smoke captures run in a separate instance as well. This developer workflow is independent of public release updates.
