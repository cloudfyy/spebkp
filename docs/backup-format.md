# Backup and Archive Format

This document describes the persistent format used by SPE backup and restore.
It covers Azure Blob Storage objects, checkpoint catalog records, manifests,
content addressing, optional reports, operation logs, and the protected
worker restore journal.

The format is an implementation contract, not a guarantee that an old executable
can restore every future schema version. Readers should reject unsupported
schema numbers and verify all SHA-256 references before consuming records.

## Containers and scope

The application uses two separate Azure Blob containers:

| Container | Setting | Purpose |
|---|---|---|
| State container | `SPE_STATE_CONTAINER` | Checkpoint catalogs and restore audits |
| Archive container | `SPE_ARCHIVE_CONTAINER` | Create-only manifests, content, reports, and monthly seals |

The two container names must be different. The optional `SPE_LOG_CONTAINER`
is separate from both.

A source container is identified by its SPE container ID. Within an archive,
the source scope is:

```text
SHA256(SPE container ID, UTF-8) -> lowercase 64-character hexadecimal
```

Catalogs, manifests, seals, and reports are scoped to the source. Content
objects are shared across all sources in the same archive container.
Checkpoint and report IDs are 32 lowercase hexadecimal characters.

## Blob key layout

### State container

```text
heads/{scope}.json
restore-audit/{scope}/{run-id}-started.json
restore-audit/{scope}/{run-id}-completed.json
restore-audit/{scope}/version-{run-id}-started.json
restore-audit/{scope}/version-{run-id}-completed.json
restore-audit/{scope}/access-{run-id}-started.json
restore-audit/{scope}/access-{run-id}-completed.json
```

`heads/{scope}.json` is the catalog for unsealed checkpoints. The first write
is create-only; subsequent writes require the previous blob ETag. A checkpoint
becomes selectable only after its content, manifest, and optional reports have
been written or reused and the head write succeeds. Objects left behind by a
failed or concurrent write are not themselves restore points.

Restore audit keys are in the state container because they describe operations
performed against a target. They are not part of the backup snapshot.

### Archive container

```text
manifests/{scope}/{checkpoint-id}.jsonl
content/{first two SHA-256 hex characters}/{full SHA-256 hex}
monthly/{scope}/{YYYY-MM}.json
access/{scope}/{report-id}.json
container-properties/{scope}/{report-id}.json
file-metadata/{scope}/{report-id}.json
file-versions/{scope}/{report-id}.json
```

Content objects use create-only writes. If the same SHA-256 and size is already
present, the existing object is verified and reused. The first two hash
characters group objects by hash prefix.

## Catalog and checkpoint records

The current head is a UTF-8 JSON object. This synthetic example references the
two-entry manifest below:

```json
{
  "schema": 1,
  "cursor": "<opaque Graph delta cursor>",
  "points": [
    {
      "id": "11111111111141118111111111111111",
      "capturedAt": "2025-01-15T09:30:00+00:00",
      "rootId": "root-id",
      "full": true,
      "items": 2,
      "manifestHash": "2f97ca9bedf0094574f38a0c89dd2b71f89b52c359bef880b4c0ba52dc5eaabd",
      "accessHash": null,
      "accessId": null,
      "containerPropertiesHash": null,
      "containerPropertiesId": null,
      "fileMetadataHash": null,
      "fileMetadataId": null,
      "fileVersionsHash": null,
      "fileVersionsId": null
    }
  ]
}
```

`cursor` is the opaque Graph delta cursor for the next incremental backup.
`points` is ordered by commit. The first checkpoint, a `--full` backup, and
recovery from an expired cursor start a new full baseline. Otherwise, the
manifest records only changes from the previous checkpoint unless `--daily`
is set. A daily checkpoint stores a complete manifest while reusing unchanged
file content.

`capturedAt` is a UTC `DateTimeOffset`. `items` is the number of live entries
at that checkpoint, excluding the root. `rootId` is the drive's root item ID.
`manifestHash` is the SHA-256 of the exact JSONL manifest bytes.

Optional report fields occur in pairs: both values must be non-null for a
report to be referenced. The ID gives the last segment of the report key
before `.json`; the hash is the SHA-256 of the exact report JSON bytes. A
regular backup uses its checkpoint ID for reports it captures. A monthly
seal keeps those original report IDs rather than substituting its own ID.

## Manifests

A checkpoint manifest is JSON Lines (JSONL), with one UTF-8 JSON object per
line. In this example the file contains five ASCII bytes (`hello`, with no
trailing newline):

```jsonl
{"id":"folder-id","kind":"Folder","parentId":"root-id","name":"Documents","size":0,"eTag":null,"cTag":null,"modified":null,"sha256":null}
{"id":"item-id","kind":"File","parentId":"folder-id","name":"hello.txt","size":5,"eTag":null,"cTag":null,"modified":"2025-01-15T09:00:00+00:00","sha256":"2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"}
```

The writer sorts entries by item ID (ordinal order) and ends every record with
an LF byte (`\n`), including the last one. A manifest with no entries is empty.

Each entry has these fields:

| Field | Meaning |
|---|---|
| `id` | SPE item ID |
| `kind` | `File`, `Folder`, or `Deleted` |
| `parentId` | Parent item ID; `null` for a deletion |
| `name` | Item name; `null` for a deletion |
| `size` | File byte size; folders and deletions use `0` |
| `eTag` | Optional SPE item ETag |
| `cTag` | Optional SPE content tag |
| `modified` | Optional ISO 8601 modification timestamp with an offset |
| `sha256` | Lowercase SHA-256 for a live file; `null` for folders and deletions |

The snapshot root is never stored as a manifest entry. The parent tree must
resolve to the checkpoint `rootId` without cycles or ambiguous sibling names
(compared case-insensitively after Unicode normalization).

For a full manifest, every live entry is written. For a delta manifest, entries
represent changes from the previous state:

- A live `File` or `Folder` entry means add or replace that item.
- A `Deleted` entry removes only its own `id` during replay. The backup writer
  emits a separate deletion for each item that disappeared, including
  descendants of deleted folders. A child moved out of a deleted folder
  remains in the snapshot.
- Delta replay starts at the latest full point at or before the selected point.

Manifest replay requires unique IDs within each manifest. It rejects deletions
in full manifests and deletions of unknown IDs in deltas. The live entry count
after each manifest must equal that checkpoint's `items`.

The `eTag` and `cTag` fields are used to reuse unchanged file content during
later backups. Reuse is not proof that bytes are retained; the SHA-256 object
must still exist in the archive.

## Content objects

Each content blob holds the original current or historical file bytes. The
backup tool does not wrap, compress, or encrypt them at the application layer.
Original names and parent relationships are stored in manifests, not content
blob keys.

Verification requires:

- Blob byte length equals the manifest or version record size.
- Blob SHA-256 equals the referenced lowercase SHA-256 value.

Objects with the same hash share a key, even across checkpoints and sources.
Verification rejects records that reference the same hash with different sizes.

## Monthly archive

A monthly record is:

```json
{
  "schema": 1,
  "point": { "...": "full checkpoint record" },
  "sourceCheckpoint": "32-lowercase-hexadecimal-characters"
}
```

Monthly keys are `monthly/{scope}/{YYYY-MM}.json`, using the checkpoint capture
time in UTC. Sealing verifies the source snapshot, then writes a new full
manifest with a new `point.id` and `manifestHash`. `sourceCheckpoint` is the
original checkpoint ID. Sealing the same month from the same source checkpoint
again returns the existing seal; attempting to seal it from a different
checkpoint fails.

The monthly record does not require the live catalog or the original manifest
chain. It still depends on its full manifest, the shared content objects, and
any optional reports it references. See [retention and immutability](configuration.md#retention-and-immutability)
before removing archive objects.

## Optional reports

### Container access

Path:

```text
access/{scope}/{report-id}.json
```

This private report contains a Graph `container` object and a `permissions`
array. It may contain principal IDs or other personal data.

The checkpoint references the report with `accessHash` and `accessId`.
Consumers must verify the source container ID and report hash.

### Container properties

Path:

```text
container-properties/{scope}/{report-id}.json
```

The report contains the source container ID, container type ID, display name,
description, status, settings, and custom-property dictionary. The source
container ID must match the scope.

### File metadata

Path:

```text
file-metadata/{scope}/{report-id}.json
```

The report contains:

- `containerId`: source container ID
- `columns`: Graph column definitions keyed by API-facing column name
- `files`: file records keyed by item ID, each with `createdAt`, `modifiedAt`,
  `createdBy`, `modifiedBy`, `fields`, and `lookupIds`

It must cover exactly the live files in the selected checkpoint. It may contain
personal data and business values and must be protected like file content.

### File versions

Path:

```text
file-versions/{scope}/{report-id}.json
```

The report contains `containerId` and a `files` object keyed by live SPE file
ID. Each file has `currentVersionId` (which may be `null`), `currentSha256`,
and `previousVersions` in Graph's newest-to-oldest order. Each previous version
has `id`, `size`, `modifiedAt`, `modifiedBy`, and `sha256`.

Historical bytes use the same `content/` namespace as current files. The
report's source and file coverage must match the selected snapshot, and
`currentSha256` must match the manifest's `sha256` for that file.

## Restore state

Applied restore operations write protected worker-local journals under:

```text
<dataDiskDirectory>/scratch/restore-jobs/<run-id>/
  run.lock
  plan.json
  step-0.json
  step-1.json
  ...
```

`run.lock` prevents concurrent use of the journal. `plan.json` contains
`schema`, `request`, and `steps`. The schema is `1` for a content restore
and `2` for a historical version restore. To resume, the request must match
the original checkpoint, manifest hash, target container, root, path,
destination prefix, conflict policy, and historical-version binding if any.

Per-step files contain parent information, any written target item, verification
state, and upload-session resume state. A resume is only possible from the
same protected data disk and exact original settings. Losing the journal prevents
resuming the run.

Applied content, historical version, and container-access restores write
start and completion audits under `restore-audit/{scope}/`. Content completion
audits include the verified source-to-target item ID pairs used by file
metadata restore. These audits are separate from operation logs.

## Operation logs

The optional log container stores structured operation records:

```text
runs/YYYY/MM/DD/<run-id>.json
```

The date is UTC. These records have `Schema: 1` and identify the command,
run ID, mode, timestamps, exit code, error category, and Azure HTTP status.
They are diagnostic logs, not backups and not restore checkpoints. Do not use
`runs/` to enumerate archive content.

Each operation also may write a local JSON log under the configured log
directory. Local and remote records use the same operation run ID.

## Integrity and compatibility rules

Catalog and monthly records have `schema: 1`; manifests and reports have no
separate schema field. A reader must hash the original blob bytes, not parsed
and reserialized JSON. The `verify` command checks the selected manifest
chain, the live and historical content it covers, and the hashes of any
referenced reports. See [manual backup and restore](configuration.md#manual-backup-and-restore)
for commands.

Treat the catalog (including the cursor), file names, content, reports, and
restore journals as private. Do not include them in Git or shared logs. Azure
Storage and disk encryption are deployment concerns, not part of the format.
