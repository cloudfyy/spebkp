# SharePoint Embedded Backup and Restore

A .NET 10 command-line utility for backing up SharePoint Embedded (SPE) file
content to Azure Blob Storage in the Microsoft cloud operated by 21Vianet. It
does not create Azure resources, register applications, or run a hosted service.

## What it does

- Uses the SPE container ID as the Graph drive ID. The first run uses full
  `driveItem` delta enumeration; subsequent runs follow the committed cursor.
  An expired cursor triggers a new full baseline. File moves, renames, and
  deletions are reflected in subsequent checkpoints.
- Stores file bytes under their SHA-256, with create-only writes and content
  deduplication. A JSONL manifest is written before the catalog and cursor are
  advanced together using an Azure Blob ETag. Failed or concurrent runs do not
  make incomplete manifests selectable. A daily run writes a complete manifest
  without retransferring unchanged files.
- Verifies manifests and file bytes, and seals independently readable monthly
  manifests. Hourly/daily restore points resolve from the last full manifest
  plus the committed changes. Monthly restore points do not require the catalog.
- Restores a file, folder tree, or whole drive to an **existing** SPE container.
  It plans against the destination first and is read-only without `--apply`.
  Skipping existing files is the default. Applied restores verify the uploaded
  bytes and write start and completion audit records to private Blob storage.

## Build and test

```powershell
dotnet restore .\SpeBackup.slnx --locked-mode
dotnet test .\SpeBackup.slnx -c Release --no-restore
dotnet publish .\src\SpeBackup\SpeBackup.csproj -c Release -o .\artifacts\spe-backup
dotnet .\artifacts\spe-backup\SpeBackup.dll --help
```

Tests use synthetic data and fake services. They do not authenticate to Azure
or Graph. Validate the real app permissions, delta and transfer endpoints,
large-file behavior, and recovery times with a test container in the China
cloud before production use.

## Operator setup

1. Use a protected Azure China worker with a managed identity. Provision two
   **private** Blob containers and Key Vault in the approved China regions.
   The archive container holds manifests, SHA-256 objects, access reports, and
   monthly records. The separate mutable state container holds cursors,
   catalogs, and restore audit records.
2. Grant the backup worker Blob read and conditional write access to both
   containers. The restore worker only needs read access to the archive and
   read plus audit-write access to state. Use narrowly scoped RBAC/custom write
   permissions, not storage keys. Grant each worker access to only its own Key
   Vault secret. Treat both containers as sensitive data stores.
3. Use separate Entra applications with administrator-consented application
   permission `FileStorageContainer.Selected`. Register and authorize each app
   on the SPE container type: backup needs permission to read content;
   restore needs read and write content. `--capture-access` additionally
   requires permission to read container-scoped grants. Keep the two
   application secrets in Key Vault only. Deploy the backup and restore
   identities separately; the restore app must never be available to the
   unattended backup job.
4. Configure the following variables **outside Git** in the worker's protected
   environment. `list`, `verify`, and `seal` use only Blob Storage credentials.

| Variable | Runtime value |
|---|---|
| `SPE_BLOB_URL` | HTTPS Blob service origin ending in `.blob.core.chinacloudapi.cn` |
| `SPE_STATE_CONTAINER` / `SPE_ARCHIVE_CONTAINER` | Distinct private Blob container names |
| `SPE_MI_CLIENT_ID` | User-assigned managed identity client ID, if used; omit for system-assigned |
| `SPE_TENANT_ID` | China-cloud Entra tenant ID for the Graph app |
| `SPE_VAULT_URL` | HTTPS Key Vault origin ending in `.vault.azure.cn` |
| `SPE_BACKUP_CLIENT_ID` / `SPE_BACKUP_SECRET_NAME` | Backup application ID and its Key Vault secret **name** |
| `SPE_RESTORE_CLIENT_ID` / `SPE_RESTORE_SECRET_NAME` | Restore application ID and its Key Vault secret **name** |
| `SPE_SCRATCH_DIR` | Existing absolute path to worker-only encrypted scratch storage, outside Git |

Provision scratch with worker-only filesystem permissions. Its files are
opened exclusively with delete-on-close. Size scratch space for the largest
individual file. Restrict network egress to
the China-cloud service and SharePoint endpoints, and do not enable HTTP body,
authorization-header, or signed-URL tracing. Do not copy reference documents,
deployment configuration, logs, manifests, or backups into this repository.

### Retention and immutability

The tool only performs create-only writes to the archive and does not change
storage policy. Configure and validate Azure Storage encryption, versioning,
soft delete where applicable, and locked immutability (WORM) according to your
retention requirements. `seal` verifies content and publishes a create-only
monthly record; it does **not** lock an Azure policy. Protect shared content
for at least as long as every manifest that references it, including content
written before the monthly seal. Do not apply a simple age-based delete rule
to the content prefix. This release intentionally does not delete backup
objects or automatically prune the catalog. Incomplete runs can leave
unreferenced objects; review references under a controlled retention process
before removing them.

## Run a backup and restore

The command examples below assume `$app` is the published DLL and that
`$source` and `$target` are SPE IDs provided by the operator at runtime.

```powershell
dotnet $app backup --container $source
dotnet $app backup --container $source --daily
dotnet $app list --container $source
dotnet $app verify --container $source --checkpoint latest
dotnet $app seal --container $source --checkpoint latest
```

Use the checkpoint ID returned by `backup` or `list` as `$checkpoint`.
`--at` can select the last committed point at or before a UTC time, and
`--month` selects an already sealed `YYYY-MM` UTC month. `seal` closes the UTC
month of its selected checkpoint; schedule it only after choosing the final
checkpoint to retain for that month.

```powershell
# Preview a folder restore into a separate recovery folder.
dotnet $app restore --container $source --checkpoint $checkpoint --target-container $target --path 'Demo' --into 'Recovery'

# Execute the same request only after reviewing the preview.
dotnet $app restore --container $source --checkpoint $checkpoint --target-container $target --path 'Demo' --into 'Recovery' --apply
```

`--path` is relative to the source root, uses `/` as the SPE separator, and
includes the selected item's ancestors. Omit it to restore all content. `--into`
adds a destination folder prefix. `--conflict rename` writes a new name;
`overwrite` updates an existing item conditionally; `version` also requires
enabled versioning in the target. For a large in-place write the ETag is
checked when opening the upload session, so keep the target quiescent for the
duration. No restore deletes destination items. With `--apply`, a failure may
leave earlier successful writes in place. A start record without a completion
record indicates an incomplete or unconfirmed run; inspect the target before
retrying. The default `skip` policy does not certify existing skipped files.

Use `scripts\Invoke-SpeBackup.ps1` from a scheduler with protected arguments.
Schedule an `Hourly` job for incremental backup, a `Daily` job for a complete
manifest and verification, or a `Monthly` job on the last scheduled run of
the UTC month for verification and sealing. Avoid overlapping jobs for the
same container. `-CaptureAccess` optionally saves container settings and
container-scoped grants as a private audit object; it never replays grants.
Stdout contains JSON summaries; failures use a nonzero exit status and
diagnostics without tenant names, paths, or credentials.

## Recovery boundaries

Restore points capture observed current file bytes, folder structure, size,
ETags, and last-modified metadata. They are not a transactional snapshot of a
live drive. The tool does not copy native SharePoint version history,
item-level permissions, sharing links, sensitivity labels, custom columns,
or system-managed timestamps; it does not automatically create a container or
restore its settings. A replacement container must be provisioned and authorized
first. Sensitivity-labeled files can restrict app-only writes. Large uploads
retry transient range failures within the current session; after a process
failure backup resumes from the last committed checkpoint, not a saved page or
upload session. The in-memory catalog and manifest materialization also need a
scale test before setting any production RPO or RTO.

Public API references: [SPE file management](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/build/manage-files),
[national cloud endpoints](https://learn.microsoft.com/en-us/graph/deployments),
[delta](https://learn.microsoft.com/en-us/graph/api/driveitem-delta?view=graph-rest-1.0),
[upload sessions](https://learn.microsoft.com/en-us/graph/api/driveitem-createuploadsession?view=graph-rest-1.0).
