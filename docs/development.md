# Development guide

The .NET 10 CLI backs up SharePoint Embedded (SPE) to Azure Blob Storage.
It supports Azure China (the default) and Azure Global. The CLI does not
provision Azure or SPE resources. See the [README](../README.md) for build
and deployment commands and [configuration](./configuration.md) for
operator setup.

## Code and infrastructure

`SpeBackup` and `SpeSeed` are separate executables. Both reference
`SpeBackup.Core`, an in-repository class library for Azure credentials,
SPE Graph access, transfer and metadata types, and scratch I/O. It grants
internal access to the two executables and the test project. The backup
executable still owns Blob archive storage and its backup/restore workflows.

| Area | Entry points |
|---|---|
| CLI and shared Azure configuration | [Program.cs](../src/SpeBackup/Program.cs), [AzureServices.cs](../src/SpeBackup.Core/AzureServices.cs) |
| SPE access and backup workflow | [GraphDrive.cs](../src/SpeBackup.Core/GraphDrive.cs), [Backup.cs](../src/SpeBackup/Backup.cs), [Archive.cs](../src/SpeBackup/Archive.cs) |
| Synthetic test data | [SpeSeed](../src/SpeSeed/), [shared SPE library](../src/SpeBackup.Core/) |
| Restore and logs | [Restore.cs](../src/SpeBackup/Restore.cs), [FileMetadataRestore.cs](../src/SpeBackup/FileMetadataRestore.cs), [OperationLog.cs](../src/SpeBackup/OperationLog.cs) |
| Azure infrastructure | [main.bicep](../infra/main.bicep), [resource modules](../infra/modules), [schedules.bicep](../infra/schedules.bicep) |
| Hybrid Worker | [PowerShell Runbook launcher](../infra/runbooks/hybrid-launcher.ps1), [worker dispatch](../scripts/Invoke-SpeHybridWorker.ps1), [backup schedule script](../scripts/Invoke-SpeBackup.ps1) |

### Backup and restore invariants

- The SPE container ID is used as the Graph drive ID. The first run uses full
  `driveItem` delta enumeration. Subsequent runs follow the committed cursor;
  an expired cursor triggers a new full baseline. Checkpoints reflect file
  moves, renames, and deletions.
- File bytes are addressed by SHA-256 and stored with create-only writes.
  The JSONL manifest is written before the catalog and cursor are advanced
  together using an Azure Blob ETag. Failed or concurrent runs do not make
  incomplete manifests selectable. A daily run writes a complete manifest
  without retransferring unchanged files.
- Hourly and daily restore points resolve from the last full manifest plus
  committed changes. Independently readable monthly manifests do not require
  the catalog. Verification checks manifest and file integrity.
- Restore plans against an **existing** SPE destination. It writes no SPE
  content without `--apply`, skips existing files by default, and verifies
  uploaded bytes. Applied restores record start and completion audits.
  [Operational logs](./configuration.md#run-logs) are separate from these audits.

## Run offline tests

Use the .NET 10 SDK and PowerShell 7.5 or later. Run from the repository root:

```powershell
dotnet restore .\SpeBackup.slnx --locked-mode
dotnet test .\SpeBackup.slnx -c Release --no-restore -warnaserror
pwsh -NoProfile -File .\tests\automation\Test-WorkerScripts.ps1
pwsh -NoProfile -File .\tests\automation\Test-Runbook.ps1
pwsh -NoProfile -File .\tests\automation\Test-InitializeSpeApplication.ps1
pwsh -NoProfile -File .\tests\automation\Test-PrivacyCheck.ps1
```

Tests use synthetic data and fake Azure and Graph services. The tests do not
authenticate to cloud resources. Before production use, validate app
permissions, delta and transfer endpoints, large-file behavior, and recovery
times with a test container in the selected cloud.

For local development on Windows, publish an executable for the current host
without using the Linux deployment directory:

```powershell
dotnet publish .\src\SpeBackup\SpeBackup.csproj -c Release --no-restore -o .\artifacts\spe-backup-win
& .\artifacts\spe-backup-win\SpeBackup.exe --help
```

For Ubuntu deployment, use the [Linux x64 publish command](../README.md#build).

## Before committing

The [repository privacy rules](../AGENTS.md) apply to every commit, including
documentation. With Git and PowerShell 7.5 or later, enable the versioned
pre-commit hook in each clone:

```powershell
git config --local core.hooksPath .githooks
git hook run pre-commit
```

On Unix, make [pre-commit](../.githooks/pre-commit) executable with
`chmod +x .githooks/pre-commit` before enabling it. If the clone already uses
hooks, integrate the check rather than replacing those hooks. The Git setting
is local to each clone.

After staging the intended files, run the same check manually when needed:

```powershell
pwsh -NoProfile -File ./scripts/Test-StagedPrivacy.ps1
```

The check reads staged filenames and file bytes, not unstaged edits. It
blocks common credentials and private identifiers, sensitive file types,
binary or non-UTF-8 files, and files over 4 MiB. It reports categories
without printing names or matching values. Correct or unstage flagged files;
do not bypass the hook.

To check your known customer names, domains, or other private literals,
set `SPE_PRIVACY_DENYLIST_FILE` to an absolute path to a private UTF-8 file
outside the repository, with one term per line. Matching is case-insensitive.
The list is not required for generic checks, but a configured list must be
readable. Automated checks cannot recognize every name; also review the
staged diff privately before committing.

## Recovery boundaries

Restore points capture observed current file bytes, folder structure, size,
ETags, and last-modified metadata, not a transactional snapshot of a live
drive. File restore does not rebuild native SharePoint version chains,
reapply item-level permissions, sharing links, or sensitivity labels, or
create containers or change their settings. Use the separate opt-in
[target provisioning command](./configuration.md#create-a-recovery-target)
or provide an existing authorized target. An opt-in
[container property capture and restore](./configuration.md#back-up-and-restore-container-properties)
handles supported metadata separately, without replaying access grants.
[File metadata capture and restore](./configuration.md#back-up-and-restore-file-metadata)
is also opt-in. It keeps original system-managed authors and times for
audit and reapplies supported custom column values only to verified restored
files.
[Historical version capture](./configuration.md#back-up-retained-file-versions)
archives previous file bytes. A
[historical file restore](./configuration.md#recover-one-historical-file-version)
can recover one archived version as a separate new file without changing the
checkpoint's current-file restore.

Sensitivity-labeled files can restrict app-only writes. After process failure,
backup resumes from the last committed checkpoint, not a saved Graph page.
The [download workspace](../src/SpeBackup.Core/ScratchDisk.cs) independently resumes
large SPE and Blob downloads from locally confirmed ranges. It flushes bytes
before advancing each marker and checks source versions. The local
[restore journal](../src/SpeBackup/RestoreJournal.cs) fixes the plan, records
write intent, and distinguishes verified writes from uncertain writes.
An interrupted Graph upload can continue from its server-reported offset.
An unverifiable final write stops the job rather than repeating it.
Scale-test in-memory catalog and manifest materialization before setting
production RPO or RTO.

Public API references: [SPE file management](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/build/manage-files),
[national cloud endpoints](https://learn.microsoft.com/en-us/graph/deployments),
[delta](https://learn.microsoft.com/en-us/graph/api/driveitem-delta?view=graph-rest-1.0),
and [upload sessions](https://learn.microsoft.com/en-us/graph/api/driveitem-createuploadsession?view=graph-rest-1.0).

### Version history recovery constraints

Microsoft documents Graph v1.0 support in China and Global for
[listing file versions](https://learn.microsoft.com/en-us/graph/api/driveitem-list-versions?view=graph-rest-1.0),
[reading current version metadata](https://learn.microsoft.com/en-us/graph/api/driveitemversion-get?view=graph-rest-1.0)
and [downloading historical bytes](https://learn.microsoft.com/en-us/graph/api/driveitemversion-get-contents?view=graph-rest-1.0).
The historical content endpoint cannot download the current version. When the
list is nonempty, backup checks its first version against `versions/current`
before copying the other versions, and rechecks the current source before
committing. This behavior is tested offline; validate it with the configured
SPE app in the selected cloud.

[Graph `restoreVersion`](https://learn.microsoft.com/en-us/graph/api/driveitemversion-restoreversion?view=graph-rest-1.0)
turns a version already on the **same item** into a new current version.
It is not a version-import API. Even if sequential uploads create a new
version chain, that does not reproduce original version IDs, authors, or
timestamps. Keep those values as audit evidence and validate target
versioning and retention before considering replay. The existing
`--conflict version` option is not a historical replay.

Single-version recovery reuses the ordinary transfer engine. Its journal
binds the selected version and version report checksum, and uses a separate
schema so older clients cannot resume it as a current-file restore. Its
completion records are not accepted by current-file metadata restore.

### Permission recovery constraints

- **Container roles.** The Graph v1.0
  [list](https://learn.microsoft.com/en-us/graph/api/filestoragecontainer-list-permissions?view=graph-rest-1.0)
  and [add](https://learn.microsoft.com/en-us/graph/api/filestoragecontainer-post-permissions?view=graph-rest-1.0)
  APIs document app-only `FileStorageContainer.Selected` in Global and China.
  The SPE container-type permissions for these operations are
  `EnumeratePermissions` and `AddPermissions`, respectively. Keep the backup
  app read-only. An added role applies throughout the target container.
  [Inspection](./configuration.md#inspect-archived-container-access) reads the
  default container-scoped audit, not the list of all users with item access.
- **Identity and role matching.** Require an explicitly approved mapping to
  a verified target tenant and principal before any writes. A display name,
  email address, or site-local user ID is not a stable mapping. The
  documented add example uses the destination user's current UPN; check it
  against the approved target Entra object ID before adding a missing grant.
  Do not replace existing roles or expand group membership during recovery.
  [Read-only comparison](./configuration.md#compare-mapped-users-with-target-container-access)
  compares backed-up roles to the target using explicit Entra user mappings.
  An opt-in check uses the operator's Azure CLI login to verify mapped target
  users' directory status without adding directory scopes to the SPE worker
  apps. Comparison never authorizes or performs any planned write.
  [Grant recovery](./configuration.md#restore-approved-container-grants)
  uses a separate credential, approved roles and a confirmed preview digest.
  It adds missing direct roles with conflict behavior `fail` and verifies
  their identity and role; it does not replace existing grants.
  `principalOwner` is a separate lifecycle role, not an ordinary `owner`
  assignment. Its [transfer API](https://learn.microsoft.com/en-us/graph/api/filestoragecontainer-transferprincipalownership?view=graph-rest-beta)
  is beta, delegated-only, and not documented for China; do not replay it.
- **Item grants and links.** SPE supports
  [additive item permissions](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/build/share-files-manage-permissions)
  but not breaking inheritance. The Graph
  [permission resource](https://learn.microsoft.com/en-us/graph/api/resources/permission?view=graph-rest-1.0)
  notes that SharePoint libraries can omit `inheritedFrom`. Absence of that
  field is not proof of a direct grant. Confirm app-only visibility and
  classification on test files with known container, folder and direct
  permissions before enabling item recovery. Do not copy share tokens or
  URLs, create broader links, or invite new guests to recreate a grant.

These are public API contracts, not live tenant results. Before enabling
writes, confirm the target identities, conflict behavior and SPE sharing
policy in a test container for the selected cloud.

### Purview file label limits

Graph v1.0 [extractSensitivityLabels](https://learn.microsoft.com/en-us/graph/api/driveitem-extractsensitivitylabels?view=graph-rest-1.0)
explicitly excludes SharePoint Embedded containers, even though its general
cloud availability table includes China. The CLI does not use it to capture
SPE file labels or infer a label from custom columns.
[assignSensitivityLabel](https://learn.microsoft.com/en-us/graph/api/driveitem-assignsensitivitylabel?view=graph-rest-1.0)
is not available in China. In Global it is protected and metered, requires
`appliedByUser` for app-only SPE requests, and has restrictions for some
encrypted files. The CLI does not call it or report labels as restored.

File verification establishes byte identity, not effective sensitivity
labeling or policy in the recovery container. An administrator can manage
[SPE container-level labels](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/plan/security-compliance-governance#sensitivity-labels)
separately; they do not relabel existing files.

## Backup download TODOs

- [x] Download large source files in chunks using HTTP `Range` requests.
- [x] Resume interrupted source-file downloads across runs by persisting
      completed ranges and checking that the source version still matches.
      Requires chunked downloads.
- [x] Download multiple source files concurrently with a configurable limit,
      while honoring Graph throttling and preserving checkpoint consistency.

## Restore TODOs

- [x] Persist per-file restore progress and resume interrupted jobs. Verify
      writes whose outcome is uncertain before retrying to avoid duplicate
      files or versions.
- [x] Download large archive blobs using explicit byte ranges.
- [x] Resume partial Blob downloads across runs by persisting completed ranges
      and checking the Blob ETag.
- [x] Resume valid SPE upload sessions after restart from the server-confirmed
      offset. Handle expired sessions without duplicating writes. Requires
      durable progress; keep session URLs out of logs.
- [x] Restore multiple files concurrently after their parent folders are ready.
      Limit concurrency and scratch space, respect Graph throttling, and send
      chunks for each individual upload in order.

### SPE disaster recovery requirements

- [x] Add opt-in provisioning of a replacement SPE container without changing
      normal restore or replaying access grants.
- [x] Complete container property backup, including `customProperties`. Apply
      supported properties and settings during restore; preserve read-only
      properties such as status for audit.
- [x] Capture container-level owner, manager, writer, and reader
      assignments and add approved direct grants without replacing roles.
      Verify the selected cloud's behavior in an authorized test tenant
      before enabling production writes.
- [x] Compare archived container roles against target grants for explicitly
      mapped users, without writing or inferring effective access.
- [x] Back up the retained file versions exposed by Graph, including their
      bytes and available metadata.
- [x] Recover a selected archived version as a new verified file without
      overwriting existing content.
- [ ] Replay archived versions in a new target history where supported,
      without claiming the original version IDs, authors or times are restored.
- [x] Capture creation and modification authors and times, and custom column
      values. Restore supported writable fields; retain system-managed values
      for audit.
- [ ] Capture only unique, non-inherited item permissions and sharing settings.
      Restore approved grants and recreate supported sharing links without
      broadening access or reusing the original link credentials.
- [ ] Capture and reapply per-file Purview sensitivity labels when a
      supported SPE workflow is available. See the
      [current Graph limits](#purview-file-label-limits).

Validate Graph v1.0 capabilities and permissions for each cloud before
implementing these tasks. Keep existing folder and current-file restore
working for older backups. Do not treat captured metadata as successfully
restored when an operation is unsupported.
