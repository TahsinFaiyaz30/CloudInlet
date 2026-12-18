# Provider connectors

The x64 EXE, MSI, portable and MSIX builds use the same in-app catalog and download provider code on demand. In **Cloud services**, choose **Install connector**. When no connectors are installed, use **Browse Inlet Gallery**. The gallery loads signed catalog metadata and includes both available and installed packages. Grid, Cards and List are available in both views. CloudInlet saves each layout independently. Hold the pointer over a connector for a quick preview or select it for features, release notes and dependencies. Expand **Signature and source** for the full publisher fingerprint, package hash and copy controls. Select an HTTPS catalog address to open it in your default browser. Installing the reviewed plan fetches the selected provider and its required dependencies. Backblaze B2 and OneDrive use the same signed package format and transfer SDK. This PC is part of the host. S3, Azure Blob Storage, Google Cloud Storage and Google Drive are prospective connectors.

## Folder deletions in SDK 1.9

The host can supply `ICloudTrashGroup` on the deletion progress sink. A non-null `GroupId` identifies one deleted folder across all its reviewed versions. `Depth` counts the path components below the selected folder, starting at zero for its own directory marker. For example, deleting `Shares/IT` gives the marker depth zero and `Shares/IT/setup.txt` depth one. Keep the original key and immutable source version for each object.

In `ListTrashAsync`, set `CloudObject.TrashOrigin` to `new TrashOrigin(sourceVersion, folder, group)` after verifying the receipt. Use the exact backup-relative folder without a trailing slash. Return `new TrashOrigin(sourceVersion)` for an individual file. The host uses these hints for display and to let users keep a deleted folder on this PC. Each destructive operation still requires a specific, revalidated object. A connector without these hints retains its own paths.

B2 1.0.16 and CloudInlet Web store new receipts in `<backup prefix>/.cloudinlet/trash/v1/` regardless of the key's scope. The optional metadata field `cloudinlet_trash_group` contains the 32 lowercase hexadecimal digits of the group ID, a dot and the decimal depth. Remove it when restoring the content. If permitted, also read and validate older receipts from the bucket root. A restricted key cannot list a private location outside its grant.

## Request completion and Trash moves in SDK 1.8

For concurrent storage operations, use a request lease from the host progress sink. Call `using var request = await progress.BeginRequestAsync(token)` before sending each part. Release it after validating and reporting that part. The host stops admitting requests immediately when the user requests a pause and shows Pausing while leases remain. An older sink can still use ordinary checkpoints.

An unchanged file moved out of a projected Trash folder retains `IsTrashPlaceholder` on the source passed to `ICloudMoveStore`. Reject it unless the connector can verify its private recovery metadata and scope. Return a live object from the copy step. Recheck the destination and remove only the matching recovery version during the finish step. A missing placeholder alone never authorizes a purge.

## Cloud moves and controls in SDK 1.7

SDK 1.7 adds optional operation checkpoints. For a progress sink supplied by the host, await `progress.CheckpointAsync(token)` before sending a new part, while streaming payload blocks, before finalizing, and before retiring any source. The extension delegates to `ICloudOperationCheckpoint` if provided. Always forward cancellation to the provider. A pause holds new requests. Work already committed by the provider stays committed. Keep confirmed part receipts for a deliberate retry and report actual outcomes. Never infer completion from a cancellation or a missing reply.

Implement `ICloudMoveStore` to handle moves of unchanged Windows placeholders in one backup root or object drive. The host supplies a stable operation ID, the immutable source and an exact destination. Verify source ownership, destination scope and identity. Recover only a matching receipt. Return the independently confirmed object from `CopyForMoveAsync` and recheck both ends in `FinishMoveAsync` before retiring the reviewed original. Report `CopyingInStorage` and `VerifyingCopy` through the progress sink. CloudInlet updates the local placeholder identity without changing its resident ranges. For mounted drives with a provider-native rename or reparent operation, implement `IConnectorDriveMove` and verify the moved item by provider ID. The Web gateway can independently advertise `activity` and `backgroundActions` to owners for background jobs and safe controls. The protocol is documented in the CloudInlet Web README.

## Windows Trash and live activity in SDK 1.6

A writable Trash view implements <code>ICloudStore.PurgeTrashItemAsync</code>. Only an explicit Windows delete of a projected file can call it. Match the current bucket, backup prefix, immutable version and recovery metadata before removing that exact object. Return only on confirmation. Refuse unrelated objects and ambiguous version chains. The default implementation rejects the request and keeps the file. A missing item in a scan, an incomplete listing or a move to another path is never permission for permanent deletion.

B2 1.0.13 uses resumable parts for large Trash moves starting at 256 MiB when provider part sizes allow. Each confirmed part contributes once. An uncertain single copy reports <code>AwaitingConfirmation</code> while it checks the existing receipt. The source stays in place until the connector verifies the copy.

Hosted gateways can advertise <code>activity</code> in their owner capabilities. The Windows app shares progress for matching live accounts, containers and prefixes. Independent gateways provide their own owner-only <code>GET /v1/activity</code> snapshots. See the [CloudInlet Web gateway contract](https://github.com/TahsinFaiyaz30/CloudInlet-Web#live-activity).

## Windows sync and web access in SDK 1.5

SDK 1.5 adds `ICloudStore.DeleteReviewedAsync` for cloud deletion progress. Older packs still use `HideReviewedAsync` or `DeleteHistoryReviewedAsync`. Report `CloudDeletionProgress` inline while the operation runs. Use acknowledged bytes for server-side copies, include resumed parts once and count versions only after the provider confirms removal. Leave unknown totals null. Verify the reviewed source and recovery copy before removing the original. Return successfully only when removal is confirmed. The Windows app shows these stages separately from PC uploads and downloads.

B2 1.0.12 reports copy, verification, removal and permanent version deletion. A single server-side copy has no intermediate byte receipts. Multipart copies report each verified part.

A provider with the **WindowsSync** capability can implement `IWindowsSyncConnector` on an authenticated account session. Return the selected location's immutable storage identity, container, normalized prefix and version-aware store. CloudInlet uses this binding to register a Windows Files On-Demand folder, hydrate ranges, reconcile changes and retain its SQLite checkpoint. The owner chooses **Folder backup → Sync a Windows folder with a connector**. Keep the storage identity stable across credential renewals. The original B2 setup continues to open its historical registrations.

Implement `ICloudChangeFeed` when the provider offers delta queries, a journal or push. An initial read or reconnect with `waitForChanges=false` returns immediately. A subsequent read may wait. Return absolute keys under the configured prefix and an opaque cursor. Return `Reset=true` when history has a gap. Return `CoversExternalChanges=false` for a feed that only sees your own writes. CloudInlet independently verifies immutable versions before applying changes. [Change feed contract](../CloudInlet.ConnectorSdk/Backup/ICloudChangeFeed.cs)

### Cloud Trash

With **Permanently delete cloud versions** off, a sync session uses `HideReviewedAsync`. A connector can also implement `ListTrashAsync` to expose deleted objects as on-demand Windows placeholders. Return paths relative to the backup, with a trailing slash for directory markers, and the immutable version to read on open. Return null for unsupported roots. Throw if a page fails so Windows keeps the previous view. The reserved local `.cloudinlet` directory is displayed as **Trash** and excluded from ordinary sync. Web Trash supports recovery and permanent removal. SDK 1.6 also supports deleting individual Trash files in Explorer.

The B2 connector coordinates directly with B2. It copies the reviewed version into `.cloudinlet/trash/v1/` under the selected backup prefix. The receipt key is the lowercase SHA-256 of `cloudinlet-trash-v1\n<full name>\n<source file ID>` in UTF-8. The metadata includes `cloudbay_source_id` and the base64url-encoded original name in `cloudinlet_trash_path`. CloudInlet verifies the copy before deleting the exact source version. Starting in B2 1.0.18, the connector requires deleteFiles permission for a move. It keeps the current upload in place while it copies and verifies any earlier uploads that would reappear. Each has its own recovery entry. It removes those exact versions first and the current upload last. An existing hide marker ends this search. No new hide marker is needed. Restoring verifies the destination before removing the matching Trash copy. Trash copies and retained history count toward B2 storage. Bucket lifecycle and retention policies still apply. A PC that disconnects midway must reconnect for remaining commands. No Web connection is required for desktop deletion.

For live web access, implement `IWebLiveConnector` and return an independently reachable `gateway-v1` HTTPS origin, or a protocol installed on the hosted API. The browser works with the common listing, ranged-read, share-ticket and capability contracts. `UpdateWebAsync` reapplies an existing connection after a pack upgrade. `IWebNotificationConnector` can register a provider's signed notification receiver. [Web provisioning contract](../CloudInlet.ConnectorSdk/WebReadGrant.cs) · [Hosted service](https://github.com/TahsinFaiyaz30/CloudInlet-Web)

SDK 1.4.1 adds optional `IWebLiveConnector.SetupAdvice` for the CloudInlet Web page. A connector can explain credential provisioning, mark credential fields optional, and request explicit consent for a provider key that also covers parent folders. The desktop passes the selected value through the connector's named field. Hosted connectors must independently validate key scope and enforce the selected location and access mode on each operation.

## Virtual drives

**Storage → Virtual drives → Mount drive** uses accounts from installed connectors with both `Browse` and `Read`. The app maps a temporary Windows network drive through a private loopback WebDAV endpoint. It owns the letter, local access checks and connection lifetime. Each mount uses an existing connector account and a selected `TransferLocation`. No connector-specific drive code, backup registration or Web deployment is required.

Implement `ITransferEndpoint.ListDirectoryAsync(parent, cursor, token)` to return the immediate files and folders of one directory, using the selected location as the root when `parent` is null. Keep every `RelativePath` relative to that location, including ancestor names. Return stable folder IDs, unique file IDs, immutable versions, file sizes and a fresh cursor until the final page. Older endpoints fall back to filtered paged discovery. B2 uses a delimiter and OneDrive uses Graph child listings. Each file read opens the requested byte range via `OpenSource`. Validate versions on every read and honor cancellation during eject.

For writable drives, implement the existing upload and receipt verification contract and advertise `Write` and `Verify`. The host turns an Explorer write into a replayable, delete-on-close temporary source. A connector must enforce its account permissions on every operation. Moves and deletes require `DeleteExactVersion`. Empty folder cleanup uses `ITransferFolderCleanup` or a scoped object-store binding. Compatible object stores can reuse the existing cloud Trash implementation through `IWindowsSyncConnector`. The binding opens storage only. No sync root is registered.

The host can delegate same-name moves and copies to `IWebOrganizeEndpoint` when supported. Other moves copy and verify every destination before removing reviewed sources. Keep server-side copies inside the connector and reject stale versions. Cross-drive operations are controlled by Explorer. Interrupted multi-file operations can leave partial destinations.

The drive omits reserved CloudInlet metadata, unsafe Windows names, desktop.ini and autorun.inf. Ambiguous names that differ only by case fail the directory listing. The host keeps a bounded set of Windows attributes and timestamps for the mounted versions in memory. There is no offline sync tree. Windows can cache file contents and imposes its own WebClient limits.

## Try the published connectors

In version 1.2.7, **Cloud services** groups connectors under **Installed services** and **Available to install**. Select **… → Connector details** for versions, permissions, publisher and source. The **Catalog** menu offers refresh, package import and additional sources. In version 1.2.6 the groups are called **Available now** and **Connector catalog**. Version 1.2.5 calls the catalog **Connectors**. Transfer source and destination pickers show installed providers that support the chosen operation. From the source checkout on Windows x64 with .NET 8, publish to a fresh directory and launch the isolated lab profile. This profile has its own accounts, checkpoints, instance and connector storage.

```powershell
dotnet publish CloudInlet/CloudInlet.csproj -c Release -r win-x64 --self-contained true -p:PublishTrimmed=false "-p:CloudInletLiveDirectory=$PWD/artifacts/connector-try/marker" -o artifacts/connector-try/App
& .\artifacts\connector-try\App\CloudInlet.exe --connector-lab --page=connectors
```

Select a provider and choose **Install**. The dialog shows the signed publisher and immutable release URL. Discovery and installation work before connecting an account. The app downloads each chosen pack into its writable profile. [Public catalog](https://raw.githubusercontent.com/TahsinFaiyaz30/CloudInlet-Connectors/main/catalog.json) · [Package sizes and verification](CONNECTOR_VERIFICATION.md)

## Try the local development fixtures

From the repository root, run PowerShell 7 on Windows with the .NET 8 SDK.

```powershell
pwsh -File scripts/build-connectors.ps1 -OutputDirectory artifacts/connector-preview -Preview
& .\artifacts\connector-preview\App\CloudInlet.exe --connector-lab --page=connectors
```

Choose a new output directory for each build. The command builds the app and separately signs the two provider test packs, a local catalog and a private sample. The preview trusts the local catalog key embedded in its distribution configuration. Local development keys are unique to the build unless you pass an existing `-KeyFile`. Keep the preview and its catalog together. The lab uses its own per-build profile, instance mutex and pipe. Windows startup management is disabled in this mode. In the lab, use **Inlet Gallery → Catalog → Refresh catalog** to refresh the test catalog. The normal installed desktop edition also checks for app updates.

- Choosing **Install** beside a provider in **Cloud services** opens the full plan, including the publisher fingerprint, actual download location, version, dependencies and release notes. One approval installs the group. When a publisher supplies mirrors, select a location in this dialog. An alternative publisher or subscription requires separate review.
- To try a transfer without cloud credentials, use **Import packages** and select `example.cipack` from the build output. Review the displayed developer fingerprint against the build log. Open **Cloud transfer**, choose **Private sample files → Sample files** as source, **This PC** and a new empty folder as destination, then choose **Copy**. The engine verifies and writes `welcome.txt`.
- A saved job or account with missing providers has an **Install required connectors** action. Recovery preserves the saved endpoint IDs and checkpoints. Reopen the connection flow after installing if authentication is still required.
- Search by name, provider ID, feature or publisher. A connector can be disabled while its saved accounts remain on disk. Pause its active transfers before disabling or uninstalling. CloudInlet blocks removal while the connector owns a mounted backup root or another installed package requires it. Removing a subscription leaves installed code and accounts in place.
- **Cloud services** lists installed connectors. Select **Check for updates**, then **Review updates** to compare versions. Update one connector or review them together. A required dependency is included in the plan. Optional packages stay optional. If the previous version is still loaded, **Restart CloudInlet** activates the new code and returns to Cloud services. You can roll back while the previous package is retained.
- **Install updates automatically** honors each connector’s automatic update preference. New dependencies require review. Local imports receive updates by importing a newer package signed with the same key.
- **Settings → Notifications → Connector updates** controls Windows alerts independently of automatic installation. **Manage** opens Cloud services. **Close** dismisses the alert. A pending activation offers **Restart**. **Updates and about** manages the desktop app and links to Cloud services.

## Engine and SDK## Engine and SDK

| Owner | Responsibilities |
| --- | --- |
| WinUI host and CloudInlet.Core | Account selection, protected credentials, configuration, queues, SQLite jobs, conflict decisions, progress, cancellation, bandwidth budgets, verified moves, Windows integration and migration. |
| CloudInlet.ConnectorSdk | Shared endpoint types, versioned provider and session interfaces, optional account setup, and optional contracts for existing backup and OneDrive account workflows. |
| B2 pack | Application-key authorization, bucket and version listing, API errors, single/multipart transfers, checksums, upload recovery, server-side version-preserving copy and B2 folder backup transport. |
| OneDrive pack | Existing delegated device-code and refresh flows, Microsoft Graph requests, drives and item identities, resumable upload sessions, version checks and exact deletion. |
| Custom connector or component | Its declared provider operations or reusable managed libraries. Each depends on the public SDK and its declared components. |

Each transfer has a source location and a destination location. The controller opens the account session for each provider and supplies both endpoints to the same transfer engine. A OneDrive-to-B2 job streams independent, version-bound ranges from Graph into B2. Verification finishes before a move deletes its exact source version. The database contains metadata, receipts and protected checkpoints. Cloud payload stays in bounded memory on this path. Native Downloads and Files On-Demand retain their existing staging and validation behavior.

Desktop connector code, source pins and servicing preferences live under `%LOCALAPPDATA%\CloudInlet\ProviderPacks\<flavor>`. MSIX uses the package's writable LocalState directory, under `ProviderPacks\<flavor>`. The legacy and canonical account profiles share the connector location for their edition and build flavor. A pending profile migration can install B2 before resuming without modifying the reviewed folder inventory. Private connector account vaults remain inside the active protected account profile. Lab and test profiles have separate connector stores.

The SDK assembly name is `CloudInlet.ConnectorSdk`. Some type namespaces retain `CloudInlet.Core` for source compatibility. The engine assembly is a separate artifact. Provider DLLs reference the SDK. SQLite, the application engine, WinUI and the runtime remain with the host.

## Contract version 1

The transfer picker uses the capabilities of each installed connector. The same connector can supply both ends of a copy or move. Select the account, bucket or drive, and folder independently on each side. Selecting a root transfers its contents and preserves relative paths. CloudInlet owns exclusions, conflicts, scheduling, progress, checkpoints and verified deletion.

In **Cloud services**, open a provider to manage its saved accounts. You can give each account a recognizable name and select a default for new transfers. On the Backblaze B2 page, **Add account** opens the same form as the first connection. Enable the local backup folder option to sync a bucket or prefix with its own Windows folder. Use **Edit connection** to replace the key for a saved B2 account. Existing transfers keep their selected accounts.

Under **Folder backup**, select a B2 account to manage its Windows folder mappings. For an ongoing one-way copy, choose **Add folder backup**, select a local folder, then choose the remote account and destination folder. Each backup has its own destination. Later passes copy new and changed files. Removing a local file leaves its remote backup in place. For a synced B2 folder, CloudInlet can also apply a reviewed local deletion to the current cloud listing. B2 retains historical versions according to the bucket's settings.

With SDK 1.1 and B2 pack 1.0.2, the B2 connector can also connect accounts used only for transfers. The existing folder backup connection remains available in the picker. Within one B2 account, the connector copies immutable versions directly between prefixes or buckets. Files below 5,000,000,000 bytes use one copy request. Larger files use resumable server-side ranges. Across B2 accounts, the same job engine streams through bounded memory using each account's own key. A move deletes the reviewed source version only after destination verification. [Backblaze copy file](https://www.backblaze.com/apidocs/b2-copy-file) · [Backblaze copy part](https://www.backblaze.com/apidocs/b2-copy-part)

Moving a cloud root into its own subfolder always skips the destination subtree, including its existing contents. Copy offers an option to include the original destination contents once. The engine freezes discovery before writing. Providers can skip walking that subtree during discovery and implement `ITransferFolderCleanup` to remove verified source folder markers or conditionally empty folders after the files finish. A OneDrive folder without a content tag stays at the source to protect concurrent additions.

SDK 1.2 adds optional cleanup for cancelled uploads and version-aware purge. Implement `DiscardUploadAsync` to discard only the interrupted operation's upload session or partial file. Implement `IConnectorVersionPurgeEndpoint` to offer permanent removal of reviewed versions. Enumerate newest first for each path, and refuse a deletion that would expose an older version.

SDK 1.3 adds optional direct web access. A pack declaring `WebReadGrant` implements `IWebReadGrantEndpoint` on its transfer endpoint. For each reviewed entry return an HTTPS GET permission for the exact immutable version and a UTC expiry bounded by the requested deadline. Only the selected file may be readable with that URL. Refuse the grant when version binding or permissions cannot be established. Older packs retain their existing operations.

For gateway editing, declare `Write` and `WebConditionalEdit` and implement `IConditionalWebEditEndpoint.ReplaceIfCurrentAsync`. The provider must atomically compare the reviewed item identity, version and path inside the approved root and any selected ancestor when committing the replacement. Return a fresh immutable version. If any condition changed, throw `TransferSourceChangedException` before modifying the file. Only implement the interface when the storage system enforces these guarantees for all writers. The owner enables this feature explicitly on the gateway. Web edits are limited to 1 MiB.

For owner file management, declare `WebOrganize` and implement `IWebOrganizeEndpoint`. Advertise copy and move independently for each authenticated location. The provider must fail on a destination collision, preserve the approved source and destination scope, and reconcile retries through the operation ID and protected checkpoint. A move must retain the original identity atomically or remove only a verified original after verifying the destination. The OneDrive pack implements same-drive organization at an explicitly selected drive root. The B2 pack keeps these browser actions unavailable when it cannot guarantee a collision-safe destination.

SDK 1.1 adds an optional asynchronous account-opening method and `IConnectorFolderScope`. Return the physical account namespace, canonical folder path and case sensitivity. Use an empty account scope for a shared container. Set `IsFixedPrefix` only for immutable path addresses, which allow discovery and copying to overlap. For older connectors, the host checks opaque folder IDs against the current folder tree and inventories a shared container before writing. A connector can use `ITransferSourceFile.ProviderSource` to recognize its own source and select a native copy internally. The host never needs a new source–destination pair registered for a new connector.

Implement a public, concrete `IProviderConnector` with a public parameterless constructor. Its ID and capability flags must match the signed manifest. `Open(ConnectorContext)` receives an account ID, shared bandwidth budget, optional provider options and an opaque credential. A refresh calls the supplied credential-save callback. `IConnectorSession.GetRootsAsync` returns the actual containers accessible to that account. `OpenEndpoint` binds one reviewed location to an `ITransferEndpoint`. Container, folder and immutable item IDs are opaque strings. Relative paths name the file presented to the transfer engine.

| Capability | Contract |
| --- | --- |
| Browse | Expose roots and paged child folders. An object store can synthesize folders from prefixes. |
| Read | Enumerate stable entries and open a replayable source range. Revalidate the source identity and version. |
| Write and Verify | Reconcile prior intent, upload or resume, return a version-bound receipt and independently verify the destination. The host requires both for a copy destination. |
| DeleteExactVersion | Delete only the reviewed unchanged version. Moves require this capability on the source. |
| ResumableUpload | Persist acknowledged offsets and opaque session metadata through the engine callback. |
| ServerCopy | Provider has a direct copy operation. B2 uses it for eligible same-account transfers and its native backup import. |
| Purge | Implement `IConnectorPurgeEndpoint` and remove only the previewed file version at its reviewed path. Recheck identity before deletion and reject changed items. Set `SupportsFolderMarkers` only for individually addressable object markers. |
| Checksums | The provider exposes content digests. The SHA-1 fields in existing transfer records are optional. A provider without a suitable digest must supply equally sound destination verification to advertise Verify. |
| ObjectKeys / HierarchicalFolders | Describe object namespaces or hierarchical drives. They do not imply a provider supports all copy policies or Windows backup. |
| FolderBackup | Optional Windows backup transport. The v1 built-in workflow uses B2's published versioned-store semantics. |
| AccountSetup | Implement `IConnectorAccountSetup`. The host renders the requested text or password fields. Return a stable ID, display name and opaque credential, which the host protects with current-user DPAPI. |

Providers implement supported endpoint methods and throw `NotSupportedException` for unavailable operations. The host checks required capabilities before starting or resuming a job. Respect cancellation, use the shared directional bandwidth budget for network payload, and retain immutable identities across retries. Return translated errors without secrets. Before any destination mutation, validate the source. After losing an acknowledgement, reconcile the operation ID before attempting creation again. Respect the engine's deterministic keep-both filename rules. `HasContentBoundVersion` is a positive guarantee of immutable content binding.

Optional native backup and device-code contracts preserve B2 workflows, saved OneDrive connections, environment overrides, drive and account IDs, and transfer checkpoints. The host supplies its Microsoft application registration for new OneDrive connections.

## Purging cloud files

Open **Folder backup → Purge cloud files**, choose a connected account, and select a bucket, drive or folder. Add file or folder paths, wildcard patterns, or a file-path regular expression. **Import from exclusions** copies enabled rules for all backups or for a selected backup folder. Changes to purge rules are saved for the chosen cloud location. A connector that lacks purge support shows an explanation in the account picker.

Exclusions and purge both offer eight optional folder suggestions: `**/node_modules/**`, `**/.pnpm/**`, `**/.next/**`, `**/.turbo/**`, `**/.cache/**`, `**/pycache/**`, `**/.venv/**` and `**/venv/**`. They apply at the root and in nested folders.

Select **Preview matches** to inspect the complete list before confirming deletion. New or replaced files require a new preview. CloudInlet protects its recovery metadata and files managed by active folder backups. B2 stops a current-version purge if removing the selected version would expose an earlier upload. Select the permanent history option to preview matching older versions and hide markers for removal. OneDrive moves matching files to its recycle bin and keeps folder containers. Purge sends requests only to the selected cloud service. Other apps syncing that location can reflect the deletions locally.

## Package, dependencies and trust

A `.cipack` is a ZIP containing `manifest.json`, a 64-byte binary ECDSA P-256/SHA-256 signature in `manifest.sig`, and its signed inventory of flat managed DLLs and optional `LICENSE.txt` or `README.md`. The signature covers the exact UTF-8 manifest bytes and uses fixed-width IEEE P1363 encoding. The manifest includes a SHA-256 digest for every file. The SDK, runtime and engine are shared. The loader validates assembly identities, SDK compatibility, platform, architecture, entry point and file hashes before activation. It reads signed DLL bytes directly from the package. Paths, ZIP links, duplicate entries, undeclared files and incomplete inventories are rejected.

The [manifest schema](../connectors/manifest.schema.json), [B2 template](../connectors/BackblazeB2/connector.json), [OneDrive template](../connectors/OneDrive/connector.json) and [SDK interfaces](../CloudInlet.ConnectorSdk/Connector.cs) define the fields. Build templates leave the public key and hashes empty. Packaging fills these fields. The signed catalog supplies the full-archive hash, release metadata, download locations and catalog subscription used for updates.

To add your connector’s logo, put a static PNG named `logo.png` next to its `connector.json` and add `"logo.png": ""` to the template’s `files` object. Use artwork up to 256 × 256 pixels and 32 KiB. The packer embeds the bytes in the signed manifest’s optional `logoPng` field. Cloud services can then show it from the catalog before installation and from the installed pack offline. Connectors without artwork use a generic icon. The B2 and OneDrive connectors use artwork supplied by the respective brand owners. [Backblaze](https://www.backblaze.com/partners/resources) · [Microsoft OneDrive](https://adoption.microsoft.com/en-us/onedrive/)

A library component sets `kind` to `component` and implements `IConnectorComponent`. A consumer can reference its managed library when compiling. Package the library only with the component. Both of the following dependency examples use an illustrative publisher fingerprint.

```json
"dependencies": [
  { "id": "example.shared", "publisherKey": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "versions": { "min": "1.2.0", "max": "2.0.0" }, "optional": false },
  { "id": "example.metadata", "publisherKey": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "versions": { "min": "1.0.0", "max": "1.5.0" }, "optional": true }
]
```

Ranges include the minimum and exclude the maximum. The planner considers constraints from installed dependents, resolves required components in dependency order, lists disabled components to enable, and explains unavailable optional functionality. Optional code must tolerate an absent dependency. Cycles, ambiguous publishers, conflicting assembly names and conflicting bytes for one version fail validation or activation. Components with the same ID are shared only when publisher identity and version satisfy the dependency.

A public key is canonical Base64 DER SubjectPublicKeyInfo. Its fingerprint is uppercase SHA-256 of those bytes. The publisher name is a label. The key proves continuity. Compare personal or community fingerprints using a separate trusted channel. For local imports the approval applies to the displayed package and publisher ID. Catalog subscription pins the key. Official IDs are reserved to the distribution's pinned publisher. Installed IDs retain publisher ownership even after uninstall. A local pack cannot silently replace a catalog subscription. Production key replacement requires an explicit distribution and ownership migration.

**Executable connectors run inside CloudInlet with the user's Windows access.** They can access files, network resources and secrets available to that process. Assembly load contexts resolve dependencies and versions. They provide no security sandbox. Use only publishers whose code you trust.

## Build a private connector

The scaffolder makes a standalone working project with a copy of the SDK for compilation. It can live outside this repository and needs no public listing or commercial certificate.

```powershell
$project = Join-Path $PWD 'artifacts/my-personal-provider'
pwsh -File scripts/new-connector.ps1 -Id personal.samples -Publisher 'My private publisher' -Destination $project
dotnet build "$project/personal.samples.csproj" -c Release
$tool = 'tools/CloudInlet.ConnectorTool/bin/Release/net8.0-windows/CloudInlet.ConnectorTool.dll'
dotnet build tools/CloudInlet.ConnectorTool/CloudInlet.ConnectorTool.csproj -c Release
dotnet $tool keygen "$project/publisher.dpapi"
dotnet $tool pack "$project/connector.json" "$project/bin/Release/net8.0" "$project/publisher.dpapi" "$project/personal-1.0.0.cipack"
dotnet $tool validate "$project/personal-1.0.0.cipack"
```

Import the resulting file from **Cloud services → Catalog → Import packages**. The starter exposes a single read-only file. Replace its session, endpoints, ID, features, license, documentation and release notes as appropriate. Add provider-specific managed DLLs to the manifest inventory and build output. A standalone pack does not need to include a self-contained .NET publish. Preserve the key to update the connector. For a new local version, increase the connector's three-part version, rebuild and import the new signed package. The CLI refuses to overwrite an existing pack.

The example key is protected for the current Windows user using DPAPI. Keep private keys outside source control, catalogs, releases and the app. The normal desktop app does not need the signing tool or a private key.

## Publish a community or private catalog

1. Build and validate each pack. Select a publisher-controlled HTTPS location, a GitHub repository of your own, or a local catalog file shared privately with its sibling packs.
2. Use the same publisher key to sign a catalog. For example, run `dotnet $tool catalog "$project/publisher.dpapi" "$project/catalog.json" "$project/personal-1.0.0.cipack"`. Include all packages and versions needed by the intended install plans. A publisher may depend on a separately subscribed publisher's pinned component.
3. To specify alternatives, add `--locations map.json` before the package filenames. The map associates each connector ID with an ordered array of package URLs or sibling filenames. The signature covers that list. First-party and community catalogs follow the same format.
4. For GitHub, attach packs to immutable versioned releases and serve the cumulative signed catalog at a dedicated stable URL, for example `https://raw.githubusercontent.com/OWNER/CONNECTORS/main/catalog.json`. Each package location in a hosted catalog must resolve to its own versioned asset. Publish the public fingerprint separately. Create a new version and new bytes for each update. [GitHub release documentation](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository)
5. Subscribers choose **Add source**, enter the catalog URL or select a local catalog file, and verify its publisher. Self-hosted HTTPS can be private to a network or VPN. V1 does not forward GitHub tokens, browser cookies or custom HTTP credentials. Local import also works entirely offline.

CloudInlet pins the official discovery URL and ECDSA public key in `connectors/official-source.json`. Every app package carries this small public file. Official manifests also sign the full source commit. The central directory lists the current version and SDK range for each provider. Each provider's history links to its original 1.0.0 download and subsequent independently versioned releases. In **Settings → Updates and about**, app and connector updates have separate controls. **Review updates** lists the providers with compatible updates. [Central directory](https://github.com/TahsinFaiyaz30/CloudInlet-Connectors) · [Backblaze B2 history](https://github.com/TahsinFaiyaz30/CloudInlet-Connector-B2) · [OneDrive history](https://github.com/TahsinFaiyaz30/CloudInlet-Connector-OneDrive) · [Official connector release procedure](CONNECTOR_RELEASES.md)

## Servicing and compatibility

The entire plan downloads into the connector-owned package directory for this installation or test profile. The installer verifies each signed archive and its expected digest, then commits a single registry replacement. A failed or interrupted plan leaves the previous registry authoritative. Later maintenance reclaims abandoned partials and unreferenced archives. One writer owns the cross-process installation lock. The registry retains one previous version for rollback. Loaded code keeps its original package and dependency context through process exit. Activation of its replacement waits for restart, so active streams keep their transport and checkpoints.

Automatic servicing is opt-in globally and can be disabled per connector. It checks subscribed enabled connectors on the existing update scheduler, with a six-hour interval. A plan requiring new dependencies or re-enabling a package needs manual review. A removed or offline source can be restored at its original location with the pinned key. The Microsoft Store services the host MSIX. CloudInlet services the reviewed connector subscriptions. [Store policy and certification notes](STORE_CONNECTORS.md)

SDK v1 uses assembly identity 1.0.0.0. Compatible additions use new optional interfaces, capability flags or default interface methods. A mandatory signature or behavioral change requires a new contract major and an explicit supported range. Deprecations must document their replacement and last supported contract. Saved provider IDs, the interpretation of saved immutable item identities, and checkpoint upgrade readers have their own compatibility obligations. An older app explains the need for an upgrade when a package declares an unknown feature and can still install compatible entries from that catalog. A newer app may reject a connector whose range excludes its SDK and show the required versions.

The automated connector tests cover package integrity, real shared-library dependencies, interrupted installs and upgrades, source and publisher pins, edition-independent acquisition, recovery across process restarts, private imports and a OneDrive-to-B2 job using both loaded packs with mock HTTP transports. The verification report identifies the builds, public downloads, measured sizes and external acceptance work. [Connector verification](CONNECTOR_VERIFICATION.md)
