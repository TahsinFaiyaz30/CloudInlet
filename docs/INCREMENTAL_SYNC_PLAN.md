# OneDrive-style incremental sync for CloudInlet

**Implemented in the Windows and web sources in December 2026.** CloudInlet now keeps a durable per-root Windows inventory and an independent remote-change cursor. The initial inventory, a lost journal and a manual sync can still require full reconciliation.

## Change delivery and recovery

```mermaid
flowchart LR
    F[Windows file change] --> W[Directory watcher and Windows change journal]
    W --> Q[(Local SQLite queue)]
    Q --> E[CloudInlet sync engine]
    P[Storage provider] --> C[Connector feed or signed webhook]
    C --> H[(Hosted encrypted change hints)]
    H --> E
    E <-->|Verify current version and apply changes| P
    E --> X[Windows Files On-Demand status]
```

CloudInlet commits local paths to SQLite before acknowledging Windows. On restart it reopens the journal, checks the root identity and replays pending paths. A lost journal invalidates the cached inventory. Provider changes are hints. The engine verifies the current cloud version and advances the saved cursor after reconciliation. A conflict, partial listing, locked file or pending deletion review keeps the associated evidence available for retry. Ordinary local saves use an exact object lookup. A local folder rename refreshes its old and new cloud prefixes. Deleting a folder also checks for children newly created in the same cloud prefix before removing reviewed versions.

A connector can supply a durable change feed directly or use the CloudInlet Web receiver. For B2, enable notifications in the Windows workspace settings. If B2 reports that its API is disabled, request Event Notifications from Backblaze Support. CloudInlet continues checking metadata in the meantime. Incoming notifications are authenticated before acknowledgement and may arrive twice or out of order. The hosted service retains seven days of encrypted hints. An old cursor triggers inventory recovery. A healthy feed also receives a six-hour inventory audit. Without full external change coverage, quiet cloud metadata checks back off to fifteen minutes at the default settings. Windows processes each available change on resume. [Microsoft file change tracking](https://learn.microsoft.com/en-us/windows/apps/develop/files/change-tracking-filesystem) · [B2 event delivery](https://www.backblaze.com/docs/cloud-storage-event-notifications-reference-guide)

## What happens during ordinary work

Windows notifies the engine when files move, change or disappear. The engine groups bursts over 150 ms. When at least 256 changed paths share an immediate parent below the root, a single branch reconciliation covers those siblings. Separate changes elsewhere stay queued. If more than 8,192 distinct paths still remain in the watcher after grouping, the engine schedules a recovery walk. A normal save checks the affected path against the provider and runs the verified upload pipeline. An idle cloud listing can yield to a save. CloudInlet discards the incomplete listing and retries it after a short delay. A second pass gets time to finish even during continuous edits.

The journal records pending paths in SQLite before Windows receives an acknowledgment. The same transaction that publishes the local inventory carries forward unresolved paths. A cloud cursor advances only after that transaction. A file in use, an access error or a pending decision can therefore survive a restart while unrelated work continues. Automatic retries back off from two seconds to one minute. **Retry** requests an earlier check. **Review** applies only to the exact versions displayed. The activity feed shows the latest attempt while the diagnostic log retains earlier errors.

A missing checkpoint, loss of watcher coverage, replacement of the sync root or a change to file rules can require a new local inventory. Changing appearance or bandwidth preserves the inventory. **Sync now** remains an explicit full check. A connector without a reliable change feed still needs periodic cloud listings.

## Why the app repeatedly checks files

The owner saw “Checking local files”, “Comparing local and cloud files”, “Checking folder changes”, and “Checking Windows file status” recur on a backup with over 60,000 files. The goal is to make the cost of a typical save follow the number of changed files and let an idle PC stay quiet.

At the time of the research, a recursive Windows file watcher and a timer both woke the same reconciliation path after a 700 ms delay. The default idle wait after a pass was 60 seconds. A normal completed pass read the SQLite baseline, walked the local folder, listed the configured B2 prefix, compared both sides, then walked the local folder again to refresh storage totals and report scan issues. The counter measures entries inspected. The scanner reads size, write time, and Windows placeholder state. Upload and integrity checks can separately read file contents. Look for `Start`, `BackgroundAsync`, `ReconcileAsync`, `ScanLocal`, and `ReadLocal`. [Sync engine](../CloudInlet.Core/Sync/SyncEngine.cs) · [PollSeconds default](../CloudInlet.Core/Models.cs) · [SQLite manifest](../CloudInlet.Core/Sync/SyncManifest.cs)

## What the research established

- **OneDrive desktop sync.** For Microsoft 365, Microsoft documents that Windows Push Notification Services wakes the client for cloud changes. The client queues the work and can process metadata changes such as renames separately from file downloads. OneDrive can still run a full sync after a reset. [How OneDrive sync works](https://learn.microsoft.com/en-us/sharepoint/sync-process) · [Reset OneDrive](https://support.microsoft.com/en-us/onedrive/reset-onedrive)
- **Microsoft’s public API for other apps.** Graph’s drive delta API returns an initial inventory, followed by a checkpoint for subsequent changes, including deletions. Follow every page before accepting the new checkpoint. An expired checkpoint can return HTTP 410 and require rebuilding the inventory. This is a design reference and a possible capability for a future native OneDrive connector. [Graph drive delta](https://learn.microsoft.com/en-us/graph/api/driveitem-delta?view=graph-rest-1.0) · [Microsoft’s guidance for sync and backup apps](https://learn.microsoft.com/en-us/onedrive/developer/rest-api/concepts/scan-guidance)
- **Discovery and transfer costs.** Files On-Demand lets Explorer show online-only files using placeholders. Differential sync reduces the bytes transferred when parts of a large file change. Incremental discovery addresses the owner’s idle-scan problem first. [Files On-Demand](https://support.microsoft.com/en-us/onedrive/save-disk-space-with-onedrive-files-on-demand-for-windows) · [OneDrive differential sync](https://learn.microsoft.com/en-us/sharepoint/network-utilization-planning)
- **Windows feasibility test.** An unelevated, unpackaged .NET desktop process watched a temporary folder and detected an edit and both paths of a rename. It obtained the folder tracker with `StorageFolder.TryGetChangeTracker()`, enabled it, established a baseline, and exited. A file was created while the process was closed. A fresh process reopened the tracker and read the change. The test covered an ordinary local folder. The current unpackaged build also passed a registered-root check with an online-only child and recovered a file changed while CloudInlet was closed. The Store build still needs this acceptance check. Windows documents how to acknowledge batches and recover when change history overflows. [Windows change tracking](https://learn.microsoft.com/en-us/windows/apps/develop/files/change-tracking-filesystem)
- **B2 has a different remote interface.** B2 is CloudInlet’s current native Windows backup connector. Its `nextFileName` value advances through an inventory by name. Reusing it tomorrow would skip changes to earlier names. B2 offers event notifications for uploads, deletes, and hide markers through a reachable HTTPS receiver. The basic desktop design should work without that infrastructure. [B2 listing API](https://www.backblaze.com/apidocs/b2-list-file-names) · [B2 event notifications](https://www.backblaze.com/docs/cloud-storage-event-notifications-reference-guide) · [Current listing contract](../CloudInlet.ConnectorSdk/Backup/ICloudStore.cs)

## Original implementation plan

1. **Start with local changes.** Count full local walks, paths inspected, content bytes read, and B2 list requests separately. Reuse the SQLite manifest for a durable queue per backup root. Coalesce repeated saves, retain both sides of renames, and inspect the affected subtree for a folder moved into the root. For an ordinary file edit, compare that path with its baseline and current cloud version. Update storage totals from affected entries, including hydration and eviction.
2. **Make restart and recovery reliable.** Start tracking before the first inventory and drain changes that arrive during it. Save each batch as durable local work before acknowledging it to Windows. Replaying a batch after a crash must be safe. Preserve upload receipts, conflict copies, deletion review, and exclusion rules. Treat an unavailable folder or incomplete cloud listing as unknown. If tracking is unavailable or a checkpoint is lost, reconcile the affected root. Retain an explicit full check for manual recovery. [Existing sync safeguards](../CloudInlet.Core/Sync/SyncEngine.cs) · [Backup connector contract](../CloudInlet.ConnectorSdk/Backup/IBackupSession.cs)
3. **Schedule cloud discovery independently.** A B2 inventory can run without walking the PC. Back off during quiet periods and choose a maximum interval based on acceptable delay for edits made on another device. Local saves should start promptly at any point in that interval. The B2 connector now supports the optional notification receiver described above. If native OneDrive sync is added, its connector can use Graph delta checkpoints. Keep provider-specific capabilities compatible with existing connector packs.

## How to tell it worked

On December 10, an isolated Windows run exercised 60,000 real files in 120 folders using a test connector without a push feed. After the initial inventory, ten idle minutes produced zero file-state reads, zero full local walks, zero uploads and three remote metadata listings. Editing one file then took 313 ms to reach the test connector, with two file-state reads and zero additional root listings. Network upload latency depends on the provider.

A separate check against a private B2 test bucket recovered an interrupted upload and verified deletion. An Edge browser previewed and downloaded the exact bytes with direct browser access to B2 blocked. That account reported that its Event Notifications API was disabled. The Store-installed sync root and end-to-end notification delivery on an enabled B2 account require separate acceptance.

| Scenario | Expected result |
| --- | --- |
| Healthy baseline, 60,000 files, ten idle minutes | Zero full local walks and zero file-content reads by the idle scanner. Record B2 list requests separately. |
| Save one file several times | The latest version syncs promptly. Work stays within the affected paths. Unrelated file contents stay untouched. |
| Edit while closed, restart, or interrupt a batch before acknowledgement | Changes are replayed. Repeated events converge on the same result without duplicate uploads. |
| Rename a folder, lose change history, or disconnect a drive mid-scan | A rename covers its descendants. Lost tracking triggers recovery for that root. Partial information never authorizes deletion. |
| Change a file on a second device, or edit both copies offline | Independent cloud discovery finds the remote version. Existing conflict and deletion protections still apply. |
| Use a registered Cloud Files root in the unpackaged and Store builds | Idle checks preserve online-only files. Explicit opens hydrate as expected. Storage totals remain correct after pinning and freeing space. |
