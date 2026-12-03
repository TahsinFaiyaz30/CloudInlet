# CloudInlet configuration and verification handoff

## Deferred sync work · 3 December 2026

The owner deferred the OneDrive-style sync work. For questions about the repeated “Checking local files” passes or the plan for a quieter backup engine, the research handoff records the sources, the Windows restart test, and where to resume. [Incremental sync plan](INCREMENTAL_SYNC_PLAN.md)

## CloudInlet 1.2.6 · 26 November 2026

GitHub published 1.2.6 from `94c1c7c3f52820637cc9ed745ff0baaa7424695d`. Cloud services now contains both setup and connector management. OneDrive and Backblaze B2 remain independently versioned at 1.0.0. Windows CI passed, including EXE/MSI upgrade tests. [Release](https://github.com/TahsinFaiyaz30/CloudInlet/releases/tag/v1.2.6) · [Windows CI](https://github.com/TahsinFaiyaz30/CloudInlet/actions/runs/45838222723)

The original release run published all nine assets. Its nested Store job stopped before authentication because its environment credentials were empty. The standalone **Microsoft Store** workflow verified the published MSIX, uploaded it and committed submission `1152921505702517236`. Microsoft returned `PreProcessing` on 26 November. Future release jobs dispatch the standalone workflow and follow its result. Check the existing submission before retrying an upload. [Publication run](https://github.com/TahsinFaiyaz30/CloudInlet/actions/runs/45839992683) · [Accepted Store submission](https://github.com/TahsinFaiyaz30/CloudInlet/actions/runs/45855842687)

## CloudInlet 1.2.5 · 26 November 2026

The modular host builds from `main`. Both providers have independent 1.0.0 releases. The central signed catalog supplies their download locations and can advertise a Microsoft Store package for an approved provider version. The GitHub downloads are available now. [Connector directory](https://github.com/TahsinFaiyaz30/CloudInlet-Connectors)

CloudInlet 1.2.2 was the final version that converted CloudBay installations. Current installers update in place. Fresh profiles use CloudInlet, and previously selected profiles retain their locations. Historical migration test results below describe older versions. [Upgrade compatibility](REBRANDING.md)

## Provider distribution · 25 November 2026

Each provider has its own release repository for future versions. The central signed catalog and both original 1.0.0 downloads retain their URLs. Its protected publisher routes each new version to the selected repository and refreshes the directories from signed metadata. [Central directory](https://github.com/TahsinFaiyaz30/CloudInlet-Connectors) · [Backblaze B2 history](https://github.com/TahsinFaiyaz30/CloudInlet-Connector-B2) · [OneDrive history](https://github.com/TahsinFaiyaz30/CloudInlet-Connector-OneDrive)

The connector-enabled host and provider source are on `codex/separate-provider-packs`. Backblaze B2 and OneDrive 1.0.0 are publicly available as independent signed packs. All four local base formats contain only the shared host and common components. A separate local-validation MSIX acquired both published connectors under Windows package identity. The existing 1.2.1 app release predates the connector host. Microsoft certification of this delivery model remains open. [Verification and package measurements](CONNECTOR_VERIFICATION.md) · [Connector release procedure](CONNECTOR_RELEASES.md) · [Store assessment](STORE_CONNECTORS.md)

## Version 1.2.2 startup fix published and submitted — 2026-11-25

[CloudInlet 1.2.2](https://github.com/TahsinFaiyaz30/CloudInlet/releases/tag/v1.2.2)
is published from `337c399d35b43d3a7571e2d6b631dbb87f29e59d`. This is the
non-modular maintenance line: empty profile folders no longer block startup,
and a retained supported profile with a missing route is verified before reuse.
Saved data remains protected; startup failures provide copyable support details.
The separate connector branch is unchanged.

Windows CI, Release/Debug packaging, Store packaging and publication all passed.
The exact public MSIX (1.2.2.0, x64) was validated and submitted to Partner Center.
Submission 2 is **In certification / Pre-processing**, with automatic publication
after approval. See [the publication record](RELEASE_1.2.2_PUBLICATION.md) for
workflow links, package hash and validation limits. Store approval and customer
delivery remain pending; no additional native test batch is queued.

## Version 1.2.1 published and Store resubmission completed — 2026-11-18

[CloudInlet 1.2.1](https://github.com/TahsinFaiyaz30/CloudInlet/releases/tag/v1.2.1)
is published from `a09f34cbd2e4576c419d4da9fa7a3844cea6acd3`, including migration
work and the user-verified tray placement, page-entry animation and icon fixes.
Release and Debug each passed 1,278 hosted tests; all nine public assets, updater
variants and displayed hashes were verified. The Store package 1.2.1.0 was saved
as Validated, then resubmitted with direct support and expanded capability
justifications. Partner Center confirms **In certification / Pre-processing**;
publishing remains automatic after approval. Microsoft approval is pending.

See [RELEASE_1.2.1_PUBLICATION.md](RELEASE_1.2.1_PUBLICATION.md) for exact workflow,
package and submission evidence. This publication batch is complete; no further
test is queued. The natural-3010/full-app UI combination and other previously
unverified acceptance limits below remain explicit, not silently declared passed.

## Natural MSI restart and deferred cleanup verified — 2026-11-17

The isolated administrator/per-machine DLL fixture returned native **3010** without `ScheduleReboot`, `ForceReboot` or a manually populated pending queue. Windows installed the new DLL, renamed the loaded old DLL to `C:\Config.Msi\9a8dd.rbf`, and queued deletion of that old file. Its exact 3,072 bytes matched the baseline DLL and were preserved before restart. A normal Windows restart advanced both OS boot time and Kernel-General event 12, removed the queued old file, cleared the queue, and retained target version 1.2.3 with native product/Main-feature states 5/3. No installer was rerun. This is the behavior described in [Microsoft's reboot-request logging documentation](https://learn.microsoft.com/en-us/windows/win32/msi/logging-of-reboot-requests).

The host verified **54 exported files and 17 guest-authenticated record pairs**; the guest rehashed all **3,952 protected files** and verified unchanged Shell mappings. Final evidence: `artifacts/migration-review/native-admin-role-fix-20261117/cleanup-final-host-verification.json`; archive SHA-256 `A6EC7227E8F0F73F5CDE102CC584EF11BD06A1161FFB07FACDBAAA091A3E6895`. The VM shut down normally at `2026-11-17T17:06:21Z` (23:06:21 Dhaka), with both checkpoints retained and networking disconnected. The batch is finished; no further test is queued.

Scope remains explicit: this proves natural native 3010 and actual restart cleanup in the isolated per-machine fixture. It does not prove a queued **new-file replacement** or full-application recovery UI driven by this native fixture; the earlier full-app UI evidence remains the separate synthetic-restart case. The original new-file-replacement assertion failed and remains authenticated in the export. Two earlier launches stopped before installation because the harness used the string `IsInRole('Administrator')` overload; corrected, separately pinned scripts use the built-in role enum and retain the originals. Unrelated Windows pending changes observed during diagnosis were cleared by an earlier normal restart. No product source, account permissions, host installation or published package changed.

## Migration implementation and final repair closure — 2026-11-10

Implementation is committed as `989517d`. Read [MIGRATION_TEST_STATUS.md](https://github.com/TahsinFaiyaz30/CloudInlet/blob/v1.2.2/docs/MIGRATION_TEST_STATUS.md) and `artifacts/migration-review/final-repair-summary-20261110.json`. Folder Move/Explorer/external conflict/restoration, corrected full-app synthetic MSI restart recovery, fresh missing-input Retry and scoped uninstall pass. The final standard-user locked-file maintenance attempt returned **1603**; after normal holder release and a verified Windows restart, one explicit unlocked repair returned **0**. All **617** installed files and **3,240** protected files verified, with healthy native registration and unchanged Shell mappings. The host rehashed **658** exported files and checked thirteen guest-authenticated record pairs. Normal shutdown is verified at `2026-11-10T06:59:55Z`; the VM is Off, both checkpoints remain, and the controller closed without persisting credentials.

The original natural **3010** acceptance expectation remains **unproven**, not waived or replaced by the passing 1603-to-repair case. The earlier normal-load update returned 0 and its pending-path verifier failed; those failures and the final locked-file failure remain retained. Existing 3010 recovery coverage uses a test-only `ScheduleReboot` action. This execution batch is finished, with no queued test or background native operation. No full-acceptance or release-ready claim is made. Do not repeat completed tests, refresh the live host app, or resume another fixture solely from an older dated plan.

## Release presentation completed — 2026-10-11

The user-approved one-time recreation of the **1.2.0 release object** is complete. Replacement release `409803658` is published as latest; original object `409447363` was removed only after all sixteen original assets were backed up and verified. Tag `v1.2.0` remains at `7c1b42f6edd3c1c7b0b1a8a89b92cb24916fe478`. All six desktop packages, the Store MSIX and `updates-v2.json` remain byte-identical. The nine public assets are the six Release/Debug desktop packages, current Store MSIX, update feed and regenerated `SHA256SUMS.txt`. The MSIXUPLOAD, Store identity record, validation report and duplicate installer checksum sidecars are retained internally. GitHub also displays its two automatic source archives.

The published page has 28 categorized change entries with implementing commit links, download badges, vertically stacked Release (x64) / Debug (x64) / Metadata tables, full linked filenames, plain file-format types, native SHA-256 Copy buttons, and collapsed verification, installation and validation details. All nine public URLs returned the expected lengths; the downloaded feed and checksum index matched their uploaded hashes. The duplicate body title was removed. All nine clipboard controls were checked against their exact 64-character displayed hashes, and the native Copy action showed GitHub's Copied confirmation. The in-app browser clipboard-read API returned an empty value, so the evidence records control values and UI feedback, not an independent OS-clipboard read. Evidence: `artifacts/release-presentation/checksum-copy-controls.json` and `release-copy-buttons.jpg`. Evidence and the complete original backup are under `artifacts/release-presentation/v1.2.0-c16aabc9d6594cb5ad25a31c59f4a30a/`, especially `published-verification.json`, `public-download-verification.json`, `release-before.json`, `release-after.json` and `original-assets/`. The checksum index now has SHA-256 `0117a6eedb95374d98e5f394564c5b346e21f04f0a02bfd7d406bc1b51fd46c2`.

For future releases, follow [RELEASE_STYLE.md](RELEASE_STYLE.md), [RELEASING.md](RELEASING.md) and `AGENTS.md`. Commit curated `docs/releases/<version>.json` before committing a version bump. The generator and publisher enforce categorized curated notes, in-range commit links, final hashes, all six desktop variants, and eight public files (nine when Store packaging is configured). Internal validation and submission artifacts still gate publication and remain CI artifacts. Routine category/editorial choices require no further user handholding. The version-bump preflight rejects missing or invalid committed notes; generic fallback notes are removed. Normal tag/package immutability remains enforced; this recreation is not a reusable permission. The later verified Microsoft Store installer transition is documented, not completed or scheduled.

The release-presentation automation passed **141 isolated assertions**, PowerShell parse checks, actionlint and `git diff --check`; the final independent review found no actionable issue. Evidence: `artifacts/release-script-tests/current-suite-final.log`, `artifacts/release-script-tests/d4b27bc18860475a82c23785ddb80c7d/results.json` and `artifacts/release-presentation/script-parse-results.json`. These checks cover the new automation; the existing 1.2.0 application verification below still applies to the unchanged packages. The historical sixteen-file publication descriptions below describe the original inventory, superseded by this cleanup.

## Application audit and original publication — 2026-10-11

**1.2.0 is published:** immutable tag `v1.2.0` points to `7c1b42f6edd3c1c7b0b1a8a89b92cb24916fe478`. Windows CI `38114892013` and release workflow `38115258247` succeeded. Each hosted Debug/Release build passed 828 tests with zero failures/skips (Native and LiveProvider excluded); the unchanged application source also has the 959-test local desktop gate below. All sixteen release assets are present, and schema 2 exposes six desktop variants. The downloaded Store upload, its embedded MSIX, metadata, updater manifest and validation/checksum files were checked against GitHub SHA-256 digests and lengths. Production identity, manifest capability scope, stable Windows IDs and required notices passed inspection; no obsolete `CloudBay.exe` launcher is present. Evidence is under `artifacts/store-certification/release-v1.2.0-7c1b42f/`, particularly `verified-release-summary.json`, `manifest-verification.json`, `payload-verification.json` and `workflow-success.json`. Do not replace any published release bytes.

**Store resubmission completed on 2026-10-11:** the verified `CloudInlet-1.2.0-win-x64-release-store.msixupload` replaced 1.1.2 in Partner Center submission `1152921505702060020` for product `9N63JNRR5VB4`. The overview confirmed the package as Validated before resubmission, then showed **In certification**, with **Pre-processing** in progress and automatic publishing after approval unchanged. Microsoft certification is pending; this is not an approval claim. The 5,922-character reviewer notes were saved and reloaded, preserving the five masked reviewer credential entries. Proof: `artifacts/store-certification/submitted-1.2.0.jpg` and `reviewer-notes-final-saved.jpg`. The upload page's progress display had remained stale at 99%; a fresh package-page read confirmed the server had finished, and Save succeeded there. No duplicate upload was necessary. The prior failed release attempts below are historical and must not be resumed or used for replacement assets.

The second publication attempt (`9e7bdc1`, Windows CI `38084530945`, release `38084981643`) again passed CI and all Debug/Release/Store packaging jobs. Its merged workflow inventory also contains the four per-installer `.sha256` sidecars emitted by `build-installers.ps1`, which the earlier nine/twelve-file fixtures omitted. Publication now accepts only their complete exact-name group and verifies every digest and referenced filename against the final installer bytes. Signing refreshes those sidecars after successful Authenticode verification. Per-flavor evidence now uses `Debug-build-validation.json` and `Release-build-validation.json`, avoiding the case-insensitive Windows collision between the old `Release-validation.json` and combined `release-validation.json`. A Store-enabled workflow therefore publishes sixteen files; the updater still offers six desktop variants. Partial, stale and unexpected inventories remain rejected before GitHub mutation. The expanded regression suite passed 116 assertions without network access (`artifacts/store-certification/release-scripts-workflow-sidecars-final.log`). The certification notes now explicitly identify local validation-package removal/re-registration and distinguish it from untested production Store delivery and Windows 10 execution.

The first 1.2.0 source push (`b6acd76`) passed Windows CI, but release run `38014788075` failed its Debug stale-import regression before publishing a release. Equal-size writes with restored modification timestamps can also retain the same native change timestamp; the metadata-only review was insufficient. The follow-up uses guarded file USNs (content hashes for available files without a journal), rejects active writers including named streams, binds the reviewed plan to the copy's initial snapshot, and checks versions under the copy guard. Native tests also cover the no-hydration preview requirement: read-data access can hydrate a placeholder even with no-recall flags, so online-only guards use DELETE access solely for sharing protection, never to delete anything. If that access is unavailable, download-first guidance avoids weakening validation. All earlier local 1.2.0 packages predate this fix and must not be uploaded. Use the final verification entry below when available.

Final import-fix verification passed: Release solution build, zero warnings/errors (`artifacts/store-certification/build-import-verified.log`), then **959/959 desktop tests, zero failures/skips**, excluding LiveProvider (`tests-import-verified.log`, `tests/release-import-verified.trx`). The focused 64-case suite includes deterministic native timestamp restoration, file and directory stream writers, readonly ACLs, native online-only preview/copy, named streams and collision preservation (`import-ads-acl-final.log`). A preceding 44-case Debug copy/import suite passed; hosted Debug/Release gates run again from the final committed source. Earlier failed experiments and the corrected ACL-test cleanup failure are retained. The failed ACL fixture was removed after exact path/content/rule checks; its cleanup evidence is `acl-fixture-cleanup-5471d5e39743443090faa3414481d688.json`. Evidence names without an explicit prefix in this paragraph are beneath `artifacts/store-certification/`.

Source `4fc7ca4` passed Windows CI `38064293477` and the Debug, Release and Store packaging jobs of release run `38064720751`. Publication alone failed before tag creation: the retired-compatibility inventory check allowed nine desktop release files while the configured Store adds three canonical files. The publishing fix explicitly allows the complete matching three-file Store group, checks its version/revision/production identity flag, and still rejects partial or unexpected inventories. The updater manifest retains exactly six desktop variants. No 1.2.0 tag or release existed when this follow-up began. The new local app is `artifacts/store-certification/app-1.2.0-verified/CloudInlet.exe`; its isolated unpackaged/candidate-Store removal-and-reinstall acceptance passed at `parity/a6058b624b044716bd5e000f0a487090/summary.json` beneath that evidence directory. The follow-up release-script suite passed all 94 assertions without network access (`artifacts/store-certification/release-scripts-store-group.log`), covering both nine-file desktop and twelve-file Store releases, incomplete/invalid groups and immutable remote bytes. Use the eventual successful release assets for Partner Center upload.

Start with [FULL_AUDIT.md](FULL_AUDIT.md) for the current fixes, evidence and remaining acceptance boundaries. The working tree now contains the continuing UI redesign, backend fixes, small-window layout work and compatibility retirement; the original three-file setup scope below is historical. Final Release build/publish passed without warnings/errors; 947 desktop tests and the later 58-test updater rerun passed. Final light/dark UI suites passed with 452 full-sweep and 104 focused-layout captures. Live provider acceptance remains unrun. The latest local app is `artifacts/full-audit/audit-final-app/CloudInlet.exe`; validation metadata is `artifacts/full-audit/audit-final-summary.json`.

The user approved retiring obsolete compatibility code **after the frozen 1.1.2 bridge**. Future releases use canonical CloudInlet schema 2 and packages only: no newly generated CloudBay assets, schema-1 manifest or launcher. Preserve existing registered install directories and durable data/Windows identities, as specified by `AGENTS.md` and [REBRANDING.md](REBRANDING.md). This policy supersedes the old launcher-preservation wording. The user selected **1.2.0** for the next release; locally compiled acceptance packages must not replace published 1.1.2 bytes.

The Store certification report (completed 2026-10-09, product `9N63JNRR5VB4`) denied `unvirtualizedResources` under 10.6.3 and requested uninstall details. The user requires Store, EXE and MSI feature/data-safety parity. See [the distribution parity contract and remaining acceptance](INSTALLERS.md#store-exe-and-msi-feature-parity).

The continuing 1.2.0 remediation adds the missing `windows.cloudFiles` extension (packaged native registration previously failed with 0x80070490), narrows Windows 11 virtualization exclusions, and fixes recovery after package removal deletes online-only placeholders. A durable baseline guard is committed before registering a missing root; sync restores OS-removed entries instead of hiding cloud files. Initial regression tests reproduced the remote-deletion bug before the fix. Real isolated removal/reinstallation passes for all four tested policies in `artifacts/store-certification/parity/7d2bdc8e9a744079a2f7c98a1b56ad8d/summary.json`, including online-only, downloaded and pinned placeholders. Downloaded/pinned bytes were verified before reconnect, so rehydration could not mask their loss. Cleanup preserved real user state. No live B2/OneDrive acceptance or real personal-folder redirection was performed. Earlier activation-only evidence must not be presented as lifecycle coverage.

The final 1.2.0 Release build passed with zero warnings/errors (`build-1.2.0-final.log`) and self-contained publish completed (`publish-1.2.0-final.log`). The 951-test run passed 950 and exposed a missing fixture-prefix whitelist entry in the new test's cleanup; the new native test had reached its cleanup. After fixing that test-only whitelist, all six `NativeRegistrationTests` passed (`native-registration-final.log`, TRX in `tests/`). Preserve the original failure log rather than claiming a single clean 951-test run. Release automation previously passed all 73 assertions (`release-scripts.log`); product recovery changes did not alter those release rules. Final app: `artifacts/store-certification/app-1.2.0-final/CloudInlet.exe`. All paths in this paragraph are under `artifacts/store-certification/` unless fully stated.

The active Partner Center draft is submission `1152921505702060020`. On 2026-10-10 its Additional Testing Info page contained five masked reviewer credential entries (B2 bucket/key ID/key and Microsoft email/password); their values were not read or tested locally. The published 1.1.2 release remains untouched. Check current browser/package state before continuing an upload or submission.

## Historical configuration snapshot — 2026-10-07

Checked on **2026-10-07** in `C:\Users\tahsi\Documents\CloudInlet`.
Baseline source: `ebd61f65898a9909009d55722c3268ba429cba0d`, `main`, version **1.1.2**. Start with `git status` and `git diff`; setup edits are uncommitted.

## Completed configuration audit

CloudInlet retains the original source repository (GitHub ID `1389995455`, created September 27). The current CloudBay repository is the recreated, archived static upgrade bridge (ID `1407896272`, created October 6). Do not copy its archived state or disabled issue/wiki features into CloudInlet.

Local origin and `main` tracking already point to `TahsinFaiyaz30/CloudInlet`. All projects, canonical release names, four active workflows and schema-2 updater trust use CloudInlet. Actions permissions/settings, default branch and merge settings require no parity repair. All four `CLOUDINLET_STORE_*` identity/application variables are present. `github-release` exists; signing secrets are optional and absent.

Automated Partner Center submission still lacks the `microsoft-store` environment and its `CLOUDINLET_STORE_TENANT_ID`, `CLOUDINLET_STORE_CLIENT_ID`, `CLOUDINLET_STORE_CLIENT_SECRET` credentials. Neither repository has credentials to copy. Store package-only builds already work; submission needs separately supplied owner credentials.

Already successful at the baseline revision:

- [Windows CI](https://github.com/TahsinFaiyaz30/CloudInlet/actions/runs/37530626936): solution build/tests and silent EXE/MSI install/update fixtures.
- [GitHub release](https://github.com/TahsinFaiyaz30/CloudInlet/actions/runs/37531584421): Debug/Release packages and canonical 1.1.2 publication.
- [Microsoft Store](https://github.com/TahsinFaiyaz30/CloudInlet/actions/runs/37538745268): packaging passed; submission skipped.

Canonical 1.1.2 has 20 assets; bridge 1.1.2 has seven. Both manifests list six update variants. All 12 manifest lengths/SHA-256 values match GitHub asset metadata; all six legacy aliases match across repositories. Existing published bytes/tags were not changed. GitHub server-side release immutability is disabled; source release scripts enforce their own existing-release checks.

## Setup changes

- `scripts/test-store-runtime.ps1`: accept the intentionally stable manifest application ID `CloudBay` and derive the activation AUMID from that validated ID. The migrated test previously expected `CloudInlet` and could not activate the generated package. Executable stays `CloudInlet.exe`; isolated package stays `CloudInlet.LocalValidation`.
- `AGENTS.md`: compact project map, commands, validation boundaries and preserved identities for subsequent work.
- This handoff: configuration facts, evidence pointers and remaining full acceptance.

## Fresh local verification

Evidence root: `artifacts/repository-setup/` (ignored, available in this checkout).
GitHub settings and bridge checks are saved in `github-configuration.json` and `github-release-bridge.json`.

| Gate | Result | Evidence |
|---|---|---|
| Release solution build | Pass, 0 warnings/errors | `release-build.json`, `release-build.log` |
| Final desktop tests, excluding LiveProvider | Pass, 938/938, 0 skipped | `release-tests-final.trx`, `release-tests-final.json` |
| Isolated release automation | Pass, 82 assertions | `release-script-tests-result.json`, `release-script-tests.log` |
| PowerShell parser | 19 scripts, 0 errors | `powershell-syntax-result.json` |
| Workflow actionlint 1.7.12 | All 4 workflows pass, 0 diagnostics | `workflow-actionlint-result.json` |
| Initial desktop tests, excluding LiveProvider | 937 passed, 1 failed, 0 skipped | `release-tests.trx`, `release-tests.log` |
| Native failure follow-up | Target passed in 3 fresh processes; class passed 5/5 | `native-recheck/summary.json` |
| Actual Store publish/package/activation | Pass, version 1.1.2, process exit 0 | `store-runtime-summary.json` |

The initial native failure was `SameMetadataSaveAfterUploadCannotBeMarkedCleanOrEvicted`, final `FreeSpaceAsync`, with Windows oplock contention `0x80070322` at `CloudInlet/Windows/CloudFiles/WindowsPlaceholderService.cs:538`. The owning process/cause is unproven; the product implementation is unchanged from before the rename. Three fresh-process follow-ups and the final full 938-test rerun passed without product/test changes. Original failed evidence is retained; investigate if it recurs.

The corrected Store test actually registered the isolated package and activated `!CloudBay`; it confirmed the Store channel, notifications and disabled `CloudBayStartup`. Cleanup removed the test registration, preserved client state and folder mappings, and changed neither certificate trust nor Developer Mode. This verifies local runtime acceptance, not Store certification/submission.
`store-script-syntax-final.json` records the changed script's successful parse and hash; the Store runtime summary records the tested script hashes. Portable actionlint was downloaded from the official release and its SHA-256 verified before execution.

## Astra full check

Read this file and `AGENTS.md`, inspect the three-file diff, and use the compact JSON evidence before opening large logs. Recheck only uncertain or affected setup facts; complete the requested broader source review and acceptance. `docs/VALIDATION.md` contains historical results, not fresh evidence for this checkout.

Use .NET 8 and PowerShell 7. On this machine the available PowerShell 7 executable is `C:\Users\tahsi\.cache\codex-runtimes\codex-primary-runtime\dependencies\native\powershell\pwsh.exe`; use it when `pwsh` is absent from PATH.

```powershell
dotnet build CloudInlet.sln -c Release -v:minimal
dotnet test CloudInlet.Tests/CloudInlet.Tests.csproj -c Release --no-build --filter 'TestCategory!=LiveProvider' -v:minimal
pwsh -NoProfile -File scripts/test-release-scripts.ps1
pwsh -NoProfile -File scripts/test-installers.ps1
```

For full UI acceptance, publish the app and run its isolated `--ui-smoke` / tray-focus probes; save fresh evidence. Installer acceptance above is hosted baseline evidence and was not rerun locally during setup. Live B2/OneDrive tests need explicitly isolated provider accounts/prefixes and opt-in credentials. Keep cloud payloads in bounded RAM and preserve restart checkpoints.

Preserve the durable CloudBay identities documented in `docs/REBRANDING.md`, especially state/DPAPI, native registrations, installer IDs and Store application/startup IDs. Preserve the already-published 1.1.2 launcher/schema-1 bridge bytes and historical tags, but do not ship a launcher or generate schema 1 in future releases. A remaining old name is not by itself a migration bug. The current audit addendum above supersedes this snapshot where the upgrade policy or validation state has changed.
