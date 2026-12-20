# Deployment configuration and operations

For the certificate-based setup and verification sequence across the PC
and Worker VM, see the [backup walkthrough](backup-setup-guide.md).

Use the [README deployment commands](../README.md#deploy) after preparing
the settings below. The templates do not create or modify SPE containers,
Microsoft Entra app registrations, Graph permissions, or secrets.

## Azure parameters

[main.bicep](../infra/main.bicep) deploys to an existing resource group. The
deployer needs permission to create resources and perform
`Microsoft.Authorization/roleDefinitions/write` on the target resource group
and `Microsoft.Authorization/roleAssignments/write` for Blob and Key Vault.
`Contributor` alone cannot perform either operation;
`Role Based Access Control Administrator` alone cannot create custom roles.
Use an approved deployment identity with both actions at the required
scope, for example a resource-group Owner. These are Azure RBAC permissions
for the deployer, not Graph permissions for the Worker apps. Verify regional
availability and estimate charges for the VM, managed disks, Azure Bastion
Standard and Azure Firewall Standard.

Copy [main.example.bicepparam](../infra/main.example.bicepparam) to
`infra/main.local.bicepparam`, which is ignored by Git. Set `cloud` to `china`
for `AzureChinaCloud` or `global` for `AzureCloud`. The CLI context, target
subscription, and SPE tenant must match. [Select the existing Automation account](#select-the-existing-automation-account)
and [prepare the Worker SSH public key](#generate-the-worker-ssh-public-key) in
the deployment shell before running `what-if`.
Review `what-if` and apply incrementally. Do not use complete mode or update
unrelated existing resources with the same deterministic names.

| Parameter | Default or requirement |
|---|---|
| `cloud` | `china` (default) or `global`; must match the ARM cloud of the subscription |
| `location` | Resource group location; choose a region that supports the required resources and SKUs |
| `vnetAddressPrefix` | Required non-overlapping private IPv4 CIDR of `/24` or larger; four `/26` subnets cover the worker, private endpoints, Bastion, and Firewall |
| `enforcePrivateEndpointNsg` | `true` by default in both clouds. Set `false` only for an approved compatibility exception in an isolated VNet. |
| `bastionClientCidr` | Approved public client IP/CIDR for HTTPS to Bastion; replace the documentation-only address |
| `workerSshPublicKey` | Public SSH key only; the example reads `SPE_WORKER_SSH_PUBLIC_KEY` |
| `workerAdminUsername` | `speadmin` |
| `workerVmSize` | `Standard_D2s_v5`; confirm regional availability |
| `workerScratchSizeGiB` | Data disk (LUN 0), `32` to `32767` GiB; default `128`. Size for the largest temporary file plus retained local logs |
| `workerExtraHttpsFqdns` | Optional approved HTTPS destinations, such as a package mirror |
| `automationAccountId` | Required full ARM resource ID of an existing Automation account in the target resource group and region; the example reads `SPE_AUTOMATION_ACCOUNT_ID` |
| `automationPrivateLink` | `true` in Global and `false` in China by default. The existing account's public network access must be disabled when `true`, and enabled when `false`. Enable Private Link in China only after independently validating service and region support |
| `automationPowerShellVersion` | `7.6` by default; confirm availability, especially in China. Use `7.4` where supported. `7.2` is retired and not recommended for new deployments |
| `archiveRetentionDays` | Required archive immutability period in days, measured from each blob's creation |
| `configureArchivePolicy` | `true` by default; set `false` for incremental redeployment once the existing policy is locked |
| `storageSku` | `Standard_LRS` by default; used when `enableBlobRaGrs` is `false`. Review residency and recovery requirements before selecting ZRS/GRS/GZRS |
| `enableBlobRaGrs` | `false` by default; `true` selects `Standard_RAGRS` and creates a secondary read-only Blob private endpoint |
| `logAnalyticsWorkspaceId` | Optional approved workspace ARM ID for Blob, Key Vault and Automation job status logs; job streams are not exported |
| `tags` | Optional non-sensitive resource tags |

`workerScratchSizeGiB = 512`, for example, sets a 512 GiB data disk and does
not change the OS disk. Azure cannot shrink an existing disk in place.
Pause jobs and follow the [Azure disk expansion procedure](https://learn.microsoft.com/azure/virtual-machines/linux/expand-disks)
before increasing an existing disk. Grow the Ubuntu partition and filesystem
as applicable; do not reformat the disk holding scratch files and logs.

### Select the existing Automation account

Use an approved Automation account in the same subscription, resource group,
and region as the foundation. The template deploys the SPE Runbooks, Hybrid
Worker group and related resources, but does not create or update the account
itself. Use a dedicated account or verify that the existing `spe-*` resources
are managed by this deployment before reuse.

Copy the account's full resource ID (`/subscriptions/<subscription-id>/resourceGroups/<resource-group>/providers/Microsoft.Automation/automationAccounts/<account-name>`).
Set `SPE_AUTOMATION_ACCOUNT_ID` in the deployment shell. If reusing a local
parameter file from an earlier version, add the following line:

```bicep
param automationAccountId = readEnvironmentVariable('SPE_AUTOMATION_ACCOUNT_ID')
```

In the correct Azure CLI cloud and subscription, check the account settings
before deployment:

```powershell
$env:SPE_AUTOMATION_ACCOUNT_ID = Read-Host 'Paste the existing Automation account resource ID'
az resource show --ids $env:SPE_AUTOMATION_ACCOUNT_ID --api-version 2023-11-01 `
    --query '{region:location,state:properties.state,identity:identity.type,localAuthDisabled:properties.disableLocalAuth,publicNetworkAccess:properties.publicNetworkAccess}' `
    --output json
```

Make sure local authentication is disabled, both managed identity types are
off, and public network access matches the `automationPrivateLink` mode. If
the settings do not match, have the account owner correct them or select
another approved account. Keep the actual resource ID out of the repository.

### Troubleshoot foundation deployment

- **Bastion subnet NSG.** Keep client HTTPS limited to the approved, routable
  public egress IP/CIDR. The `192.0.2.10/32` example is not routable. The
  Bastion subnet uses the [required platform rules](https://docs.azure.cn/en-us/bastion/bastion-nsg),
  including outbound `22` and `3389` to the `VirtualNetwork` service tag.
  The Worker still has no public IP and allows inbound SSH only from the
  Bastion subnet. Do not remove the NSG or open SSH to the internet.
- **Private endpoint subnet.** If Azure returns
  `PrivateEndpointCannotBeCreatedInSubnetThatHasNetworkPoliciesEnabled`,
  review the [private endpoint network policy requirements](https://docs.azure.cn/en-us/private-link/disable-private-endpoint-network-policy).
  With network security approval, add `param enforcePrivateEndpointNsg = false`
  to the local parameters for the isolated Worker VNet, then rerun `what-if`.
  This bypasses the subnet NSG for **all private endpoints in that subnet**,
  even though the NSG remains attached. Do not use this exception in a
  shared or peered VNet. Blob and Key Vault still require private connectivity
  and authentication; their public network access remains disabled.
- **Existing Automation account.** If `spe-automation` reports a missing
  account or a configuration mismatch, verify the full ID, deployment
  resource group and region, and [required account settings](#select-the-existing-automation-account).
  The deployer needs read access to the account and write access to its
  Runbooks and Hybrid Worker resources.

An incremental deployment can leave successful resources in place after
another resource fails. Review deployment operations and rerun `what-if`
with the same parameters after resolving the errors. Do not switch to
complete mode or recreate the resource group to retry.

### Generate the Worker SSH public key

On the administrator workstation, open PowerShell with the
[OpenSSH Client](https://learn.microsoft.com/en-us/azure/virtual-machines/linux/ssh-from-windows)
installed. Generate a dedicated RSA key pair outside the repository. Use a
passphrase when prompted; `-m PEM` makes the private key compatible with
the [Bastion portal's SSH key login](https://learn.microsoft.com/en-us/azure/bastion/bastion-connect-vm-ssh-linux).

```powershell
$sshDirectory = Join-Path $HOME '.ssh'
New-Item -ItemType Directory -Path $sshDirectory -Force -ErrorAction Stop | Out-Null
$privateKeyPath = Join-Path $sshDirectory 'spe-worker-rsa'
$publicKeyPath = "$privateKeyPath.pub"
if ((Test-Path -LiteralPath $privateKeyPath) -or (Test-Path -LiteralPath $publicKeyPath)) {
    throw 'The SSH key path already exists. Reuse an approved key pair or choose a new name.'
}
ssh-keygen -t rsa -b 4096 -m PEM -C 'spe-worker' -f $privateKeyPath
if ($LASTEXITCODE -ne 0) { throw 'Worker SSH key generation failed.' }
```

In the same PowerShell session used for deployment, load **only the `.pub`
file**. If reusing an approved RSA key pair, skip generation and set
`$publicKeyPath` to the existing public key file.

```powershell
$publicKey = ([string](Get-Content -Raw -LiteralPath $publicKeyPath -ErrorAction Stop)).Trim()
if ($publicKey -cnotmatch '^ssh-rsa [^\r\n]+$') { throw 'Expected a single-line OpenSSH RSA public key.' }
$env:SPE_WORKER_SSH_PUBLIC_KEY = $publicKey
```

The [parameter example](../infra/main.example.bicepparam) reads this
environment variable into `workerSshPublicKey`. Set it again in any new
deployment shell. Keep `spe-worker-rsa` (no `.pub`) protected on the
administrator workstation for Bastion login. Never pass it to Bicep, copy
it to the Worker, or commit it to Git.

## Identity and network

The deployment uses one Ubuntu 22.04 LTS VM as an Azure Automation V2 Hybrid
Runbook Worker. The VM has no public IP, SSH is available only through Bastion,
and Azure Firewall limits outbound HTTPS. Blob Storage and both Key Vaults use
private endpoints. In Global, Automation also uses Private Link by default.
In China, the worker defaults to authenticated HTTPS through the firewall to
reach Automation. Use normal service origins; private DNS handles routing.

Use separate Entra applications for backup and restore. See
[SPE application setup](#configure-the-backup-and-restore-apps) for the
Graph application role, container-type grants and credential setup.

The backup identity can read and conditionally write state and archive
blobs. The restore identity can read the archive, and read state and write
its restore audit records. Each identity can read only its assigned vault.
Both identities are attached to the same VM and available to processes on
that host; they are not isolated from each other there. Limit VM access and
Runbook authoring to trusted operators. Do not enable a managed identity on
the Automation account, which would take precedence over the VM identities
for Hybrid Worker jobs. Keep local Automation authentication and webhooks
disabled.

Never commit tenant configuration, credentials, the reference document,
worker files, logs, manifests, or backups. Do not enable tracing of HTTP
bodies, authorization headers, or signed URLs.

## Configure the backup and restore apps

The [initialization script](../scripts/Initialize-SpeApplication.ps1) runs
one phase for one application at a time. Without `-Apply`, it previews only
and does not contact Azure. Run the commands from the repository root in
PowerShell 7.5+ with Azure CLI installed. Use the same Azure CLI cloud and
tenant for Entra and Key Vault operations. Do not copy app IDs, tenant
settings or credentials into Git.

Both apps need the Microsoft Graph **application** role
`FileStorageContainer.Selected` with consuming-tenant admin consent.
Container-type grants are separate and use no delegated permissions.
Enable only the options used for the corresponding role:

| Operation | Backup app | Restore app |
|---|---|---|
| Current file content and historical versions | `readContent` | `readContent`, `writeContent` |
| Container properties (`-IncludeContainerProperties`) | Additional `read` | Additional `read`, `write` |
| File metadata (`-IncludeFileMetadata`) | Additional `read` for column definitions | Additional `read` for column definitions; file writes use `writeContent` |
| Access audit or comparison (`-IncludeAccess`) | Additional `enumeratePermissions` to capture grants | Additional `enumeratePermissions` to compare grants |

These are container-type permissions, not Azure RBAC. Do not grant the
backup app `writeContent`, or give either app `full` or membership-write
permissions for these operations. Target provisioning and container grant
recovery each use a separate app.

1. **Preview and register the two single-tenant apps.** Enter the tenant ID
   where the SPE containers are used. Select `china` for Azure China or
   `global` for Azure Global. Preview both registrations before signing in:

   ```powershell
   $cloud = 'china' # Use 'global' for Azure Global.
   $tenantId = [guid](Read-Host 'Enter the SPE consuming tenant ID')
   $appSetup = @{ Cloud = $cloud; TenantId = $tenantId }

   .\scripts\Initialize-SpeApplication.ps1 @appSetup -Role Backup -AppName 'SPE Backup'
   .\scripts\Initialize-SpeApplication.ps1 @appSetup -Role Restore -AppName 'SPE Restore'
   ```

   Both previews should show `Phase = Register`, `Applied = False`, and
   `GraphApplicationPermission = FileStorageContainer.Selected`. In the
   same PowerShell session, sign in with an operator authorized to register
   applications and create their service principals, then apply:

   ```powershell
   $ErrorActionPreference = 'Stop'
   $PSNativeCommandUseErrorActionPreference = $true
   $azureCloud = if ($cloud -eq 'china') { 'AzureChinaCloud' } else { 'AzureCloud' }
   az cloud set --name $azureCloud
   az login --tenant "$tenantId" --output none

   $backup = .\scripts\Initialize-SpeApplication.ps1 @appSetup -Role Backup -AppName 'SPE Backup' -Apply
   $restore = .\scripts\Initialize-SpeApplication.ps1 @appSetup -Role Restore -AppName 'SPE Restore' -Apply
   ```

   On success, both results have `Applied = True`. Keep
   `$backup.SPE_BACKUP_CLIENT_ID` and `$restore.SPE_RESTORE_CLIENT_ID` privately.
   These are Application (client) IDs, not object IDs. Registration requests
   the Graph role but does not grant consent, change SPE authorization, or
   create credentials. If an app name already exists or registration is
   interrupted, inspect the app and its service principal in Entra before
   retrying instead of creating duplicates.

   The script [looks up Microsoft Graph by its public app ID](https://learn.microsoft.com/en-us/cli/azure/ad/app/permission#az-ad-app-permission-add)
   in the active cloud and tenant. If this check fails before registration,
   verify the role from the same Azure CLI session:

   ```powershell
   az ad sp show --id 00000003-0000-0000-c000-000000000000 `
       --query "appRoles[?value=='FileStorageContainer.Selected'].{Role:value,Enabled:isEnabled,MemberTypes:allowedMemberTypes}" `
       --output json
   ```

   Expect one enabled role with `Application` in `MemberTypes`. If the
   lookup is denied, check the operator's directory read access. If the role
   is missing or disabled, confirm availability with the consuming-tenant
   administrator; do not substitute a broader Graph permission.

   After registration, you can proceed to the [Azure foundation deployment](../README.md#azure-foundation)
   without waiting for the remaining app setup. Complete consent and SPE
   grants and configure each app's credential before running backup or restore.

2. **Grant administrator consent separately.** In the consuming tenant,
   open **Entra ID > App registrations > the app > API permissions** for
   each app. Confirm that the only request is the Microsoft Graph
   **application** permission `FileStorageContainer.Selected`. An
   administrator authorized to consent to Microsoft Graph application
   roles can select **Grant admin consent** in the portal or run:

   ```powershell
   az ad app permission admin-consent --id $backup.SPE_BACKUP_CLIENT_ID
   az ad app permission admin-consent --id $restore.SPE_RESTORE_CLIENT_ID
   ```

3. **Authorize both apps on the existing SPE container type.** The
   [owning app](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/build/register-application-permissions)
   must already be authorized for `FileStorageContainerTypeReg.Selected` in
   the consuming tenant. Set `$typeRegistrationId` and `$ownerAppId` for the
   existing registration. Preview without `-Apply` and add only the flags
   required by the table above. For apply, read the owning app password
   privately as a `SecureString`; do not grant the backup or restore app
   registration-management permissions.

   ```powershell
   $grantSetup = @{
       ContainerTypeRegistrationId = $typeRegistrationId
       OwningApplicationId = $ownerAppId
   }
   $ownerSecret = Read-Host 'Owning app password' -AsSecureString
   .\scripts\Initialize-SpeApplication.ps1 @appSetup @grantSetup -Role Backup `
       -ApplicationId $backup.SPE_BACKUP_CLIENT_ID -OwningAppSecret $ownerSecret -Apply
   .\scripts\Initialize-SpeApplication.ps1 @appSetup @grantSetup -Role Restore `
       -ApplicationId $restore.SPE_RESTORE_CLIENT_ID -OwningAppSecret $ownerSecret -Apply
   $ownerSecret.Dispose()
   ```

   The script reads all existing grants and uses an ETag-conditional
   registration update. It preserves unrelated grants and refuses to replace
   a different grant for the requested app. Review an ETag conflict or
   unconfirmed update before retrying. Grants can take up to an hour to
   propagate.

4. **Configure one credential per app.** For certificate authentication,
   [generate the certificate directly on the Worker](#authenticate-with-a-worker-certificate)
   and skip the commands below for that app. To use a client secret instead,
   set `$backupVault` and `$restoreVault` to the cloud- and role-matching
   private Vault origins from the deployment outputs. Run from a host that
   can reach the private vaults, with permission to add an Entra credential
   and set the corresponding Key Vault secret.

   ```powershell
   $backup = .\scripts\Initialize-SpeApplication.ps1 @appSetup -Role Backup `
       -ApplicationId $backup.SPE_BACKUP_CLIENT_ID -VaultUrl $backupVault -Apply
   $restore = .\scripts\Initialize-SpeApplication.ps1 @appSetup -Role Restore `
       -ApplicationId $restore.SPE_RESTORE_CLIENT_ID -VaultUrl $restoreVault -Apply
   ```

   The script stores each password under a new secret name and returns the
   `SPE_*_CLIENT_ID` and `SPE_*_SECRET_NAME`, never the password. The default
   lifetime is 90 days. If storage is not confirmed, inspect the named Entra
   credential and the target vault before retrying; the new credential may
   still exist. Put only the returned IDs and secret names in the private
   worker configuration. The Worker managed identities only need to read
   their corresponding vaults.

Validate the requested grants and perform a low-risk backup and restore in
an authorized test container in the selected cloud before enabling schedules.

### Authenticate with a Worker certificate

After the Hybrid Worker extension has created `hweautomation`, stage
[New-SpeWorkerCertificate.sh](../scripts/New-SpeWorkerCertificate.sh) on the
Ubuntu VM over the approved Bastion SSH connection. With OpenSSL installed,
run it on the Worker once per app that will use a certificate:

```bash
sudo bash ./New-SpeWorkerCertificate.sh backup
sudo bash ./New-SpeWorkerCertificate.sh restore
```

The script generates a separate self-signed RSA certificate for each run
(3072-bit key, SHA-256 signature, 90 days by default). An optional second
argument sets the validity to 1 to 365 days, subject to your Entra policy.
The passwordless PEM bundle (certificate and private key) stays in a new
directory under `/etc/spe-backup/certificates`, owned by `root` and
readable by the `hweautomation` group. It is not a trusted root certificate:
do not import it into the OS trust store or upload it to Azure Automation.

The script also prints the path to the public-only DER `.cer`, its expiry,
and SHA-256 fingerprint. To retrieve only that certificate, copy it to your
Worker login user's home directory, then download it over the approved SSH
connection:

```bash
read -r -p 'Public .cer path printed by the script: ' public_cer
sudo openssl x509 -inform DER -in "$public_cer" -outform DER > "$HOME/$(basename -- "$public_cer")"
```

Give the SPE administrator **only the `.cer`**, and verify the fingerprint
over an approved channel. An administrator with permission to modify the app
registration uploads it in the SPE tenant under **Entra ID > App registrations
> the matching backup or restore app > Certificates & secrets > Certificates**.
Uploading a certificate does not grant Graph consent or SPE container-type
permissions.

In the corresponding `environment` in the private Worker configuration, keep
`SPE_TENANT_ID` and the role's `SPE_*_CLIENT_ID`. Set
`SPE_BACKUP_CERTIFICATE_PATH` or `SPE_RESTORE_CERTIFICATE_PATH` to the PEM path
printed on the Worker, and remove that role's `SPE_*_SECRET_NAME`. The Worker
does not need Key Vault to authenticate to SPE in this mode. Azure Blob
access still uses the VM managed identity. Do not copy the PEM off the VM,
place it in the publish directory, or commit either certificate file.

Set the optional matching `SPE_*_CERTIFICATE_THUMBPRINT` to the 40-digit
hexadecimal SHA-1 thumbprint of the registered `.cer` to detect a wrong PEM
file before requesting a Graph token. This is the Entra thumbprint, not the
SHA-256 fingerprint shown by the generation script. Keep the thumbprint with
the PEM path in private configuration; update both when rotating the credential.

Deploy the updated CLI and Worker scripts together. The Blob probe does not
verify certificate authentication; run a backup or restore preview against an
authorized test container using the matching app. To rotate, rerun the script,
upload the new `.cer` alongside the old credential, switch the PEM path,
and verify a test job before removing the old credential and PEM.

### List live SPE container files

The [shell inventory script](../scripts/List-SpeContainerFiles.sh) reads a
live SPE container recursively through Microsoft Graph using the backup
app's existing certificate. It only uses read requests, does not contact
Blob Storage, and uses a temporary Azure CLI profile rather than the
operator's login. The Worker needs Azure CLI and PowerShell 7.5 or later.
The existing Graph consent and SPE container-type grants still apply.

Stage the script on the Worker and install it where `hweautomation` can
read it. Run it with the Worker configuration:

```bash
sudo install -o root -g root -m 0755 ./List-SpeContainerFiles.sh /opt/spe-backup/
sudo -u hweautomation bash /opt/spe-backup/List-SpeContainerFiles.sh /etc/spe-backup/worker.json
```

With one configured backup container, the script selects it by default.
Otherwise, pass the source container ID as the second argument. Output is
one JSON object per file: relative path, name, size in bytes, created and
modified times, MIME type, and version tags where Graph returns them.
This is a live inventory, not a snapshot or a report of custom columns.
Keep output private and outside Git; treat output as incomplete if the
script exits with an error.

## Runtime environment

Store runtime settings outside Git. For the Hybrid Worker, start with the
`workers[].environment` ARM outputs, using the corresponding environment for
each role. The CLI uses only Blob credentials for `list`, `verify`, and `seal`.

| Variable | Runtime value |
|---|---|
| `SPE_CLOUD` | `china` (default) or `global`; match the Azure deployment and SPE tenant |
| `SPE_BLOB_URL` | HTTPS Blob service origin ending in `.blob.core.chinacloudapi.cn` (China) or `.blob.core.windows.net` (Global) |
| `SPE_STATE_CONTAINER` / `SPE_ARCHIVE_CONTAINER` | Distinct private Blob containers; the deployment creates `spe-state` and `spe-archive` |
| `SPE_LOG_CONTAINER` | Separate private Blob container for optional cloud logs (`spe-logs` in Bicep) |
| `SPE_LOG_DIR` | Existing absolute log directory outside Git; direct CLI runs default to `SpeBackup/logs` under the user's local application data |
| `SPE_MI_CLIENT_ID` | User-assigned managed identity client ID; omit for system-assigned identity |
| `SPE_TENANT_ID` | Entra tenant ID for the Graph app |
| `SPE_VAULT_URL` | Required for a Key Vault secret; HTTPS origin ending in `.vault.azure.cn` (China) or `.vault.azure.net` (Global) |
| `SPE_BACKUP_CLIENT_ID` / `SPE_RESTORE_CLIENT_ID` | Backup and restore application IDs, respectively |
| `SPE_BACKUP_CERTIFICATE_PATH` / `SPE_RESTORE_CERTIFICATE_PATH` | Absolute Worker path to the corresponding PEM bundle with private key; mutually exclusive with that role's secret name |
| `SPE_BACKUP_CERTIFICATE_THUMBPRINT` / `SPE_RESTORE_CERTIFICATE_THUMBPRINT` | Optional SHA-1 thumbprint of the corresponding registered public certificate; requires that role's certificate path |
| `SPE_BACKUP_SECRET_NAME` / `SPE_RESTORE_SECRET_NAME` | Key Vault secret **name** when that role uses a client secret instead |
| `SPE_PROVISION_CLIENT_ID` / `SPE_PROVISION_SECRET_NAME` | Separate provisioning application ID and its Key Vault secret **name**, only for applied `create-target` |
| `SPE_ACCESS_CLIENT_ID` / `SPE_ACCESS_SECRET_NAME` | Separate application ID and private Key Vault secret **name** for `restore-container-access` |
| `SPE_SCRATCH_DIR` | Existing absolute path to worker-only encrypted scratch storage, outside Git |
| `SPE_TRANSFER_CONCURRENCY` | Maximum files transferred concurrently (`1` to `8`, default `1`); can be set for each role in the worker's `environment` object |
| `SPE_TRANSFER_MAX_BYTES` | Optional maximum sum of active file sizes in bytes, capped at the scratch volume capacity; defaults to that capacity |

Set the optional top-level `dataDiskDirectory` in `worker.local.json` to the
mounted data disk path. For example, add `"dataDiskDirectory": "/mnt/spe-data"`
alongside the existing `backup` and `restore` keys. Omit it to keep
`/var/lib/spe-backup`. Use an absolute Linux mount path, not a symbolic link.
The installer can mount the formatted LUN 0 volume at an empty directory
and persist it by UUID in `/etc/fstab`. Runbooks still fail if the disk is
not mounted. The worker uses `scratch` and `logs` under that mount for
transfers and local logs; the job lock is in the same `scratch` directory.

## Install the worker

1. Confirm the Linux V2 worker is connected in `hybridAutomation.groupName`.
   PowerShell 7.6 and 7.4 jobs require extension version `1.1.23` or later.
2. Connect through Bastion. Use the Portal SSH client or open a native tunnel
   using `bastionName` and `vmId` from the `hybridAutomation` deployment output.
   Sign in as `workerAdminUsername` (default `speadmin`) with the private
   key matching the [deployed public key](#generate-the-worker-ssh-public-key).
   Transfer files over the tunnel with an approved SSH/SCP client and verify
   the host key.

   ```powershell
   az network bastion tunnel --name $bastionName --resource-group $resourceGroup --target-resource-id $vmId --resource-port 22 --port 50022
   ```
3. [Install the Worker prerequisites](#install-the-worker-prerequisites) from
   an approved mirror or verified offline packages. For the default Runbook
   runtime, the offline installer sets `powershell_7_6_path="/usr/bin/pwsh"` in
   `/etc/environment`.
   For another Runbook runtime, install its PowerShell version side by side
   and set `powershell_7_4_path` or `powershell_7_2_path` to its binary. The
   local script still uses `/usr/bin/pwsh` (7.5 or later). Restart the VM
   after changing the runtime path. Preserve `flock`, the VM Agent's platform
   connectivity, and the extension's OS dependencies. Approve only required
   package and extension HTTPS destinations.
4. Identify the data disk at LUN 0 (typically `/dev/disk/azure/scsi1/lun0`).
   Initialize it separately **only if confirmed empty and new**; the
   installer never formats a disk. It mounts one existing ext4 or XFS
   filesystem on LUN 0 (whole disk or one partition) at `dataDiskDirectory`
   and adds a UUID-based `nofail` mount for future boots. It refuses to hide
   existing files or replace conflicting `/etc/fstab` entries. Other
   already-mounted data disks are kept as configured by the operator. Transfer the
   [published Linux x64 executable and its dependencies](../README.md#build) and the
   [installer](../scripts/Install-SpeHybridWorker.sh),
   [shell mount helper](../scripts/Mount-SpeWorkerDataDisk.sh),
   [data disk resolver](../scripts/Get-SpeWorkerDataDirectory.ps1),
   [worker script](../scripts/Invoke-SpeHybridWorker.ps1), and
   [backup script](../scripts/Invoke-SpeBackup.ps1) to the same staging
   directory on the VM. Name the published subdirectory `spe-backup`.
5. In that directory, create `worker.local.json` outside Git. Set
   `backup.environment` and `restore.environment` from the corresponding
   `workers[].environment` outputs, including `SPE_LOG_CONTAINER`. Add
   `SPE_TENANT_ID`, the role's `SPE_*_CLIENT_ID`, and either its
   `SPE_*_CERTIFICATE_PATH` or `SPE_*_SECRET_NAME`.
   Set `backup.containers` to an array of existing source SPE IDs. Optionally
   set `backup.captureAccess` for the access audit,
   `backup.captureContainerProperties` for restorable container properties,
   `backup.captureFileMetadata` for per-file metadata, or
   `backup.captureFileVersions` for retained versions. These switches are
   independent, are boolean, and default to `false`. Include secret names, not values.
6. With no jobs running, run the installer as shown in the
   [README](../README.md#deploy). It restricts access to
   `/etc/spe-backup/worker.json` and the scratch and log directories. When
   upgrading an existing worker, update both roles with `SPE_LOG_CONTAINER`
   and reinstall the CLI and worker scripts, then republish the Runbooks.
   The installer sets execute permissions on `/opt/spe-backup/app/SpeBackup`.
   A payload containing only DLLs is no longer accepted.
   To switch mount paths, pause and drain jobs first. Keep or migrate the
   existing scratch and log directories before resuming the schedules.

### Install the Worker prerequisites

For the default PowerShell 7.6 Runbook runtime, use the
[offline Ubuntu x64 installer](../infra/scripts/Install-SpeWorkerPrerequisites.sh)
on the existing Worker. It installs .NET 10 Runtime (not the SDK) and
PowerShell 7.6 without requesting internet access on the VM. It verifies
both runtimes and does not replace incompatible existing installations.

On an approved download machine, obtain the Linux x64 archives from the
[.NET 10 Runtime releases](https://dotnet.microsoft.com/download/dotnet/10.0)
and [PowerShell releases](https://github.com/PowerShell/PowerShell/releases).
Verify each archive against its publisher's checksum. Put the verified
archives in one bundle directory as `dotnet-runtime-linux-x64.tar.gz` and
`powershell-linux-x64.tar.gz`. Generate `SHA512SUMS` for the two renamed files
with `sha512sum dotnet-runtime-linux-x64.tar.gz powershell-linux-x64.tar.gz > SHA512SUMS`
or the equivalent SHA-512 hashes from `Get-FileHash` (one `hash  filename`
entry per line). Transfer the bundle and installer over the approved Bastion
tunnel, not through a public storage endpoint.

```bash
sudo bash ./Install-SpeWorkerPrerequisites.sh ./worker-prerequisites
dotnet --list-runtimes
/usr/bin/pwsh --version
```

Look for `Microsoft.NETCore.App 10.0.x` and `PowerShell 7.6.x`. If a runtime
cannot start, use approved packages for any missing Ubuntu native libraries;
do not open the Worker firewall broadly. If the installer added the
Runbook runtime path, restart the VM in an approved maintenance window
before running a job. Installing prerequisites does not install the backup
CLI or overwrite its configuration.

## Publish runbooks and schedules

The foundation creates unpopulated Runbooks. The
[publisher](../scripts/Publish-SpeRunbooks.ps1) submits the
[PowerShell launcher](../infra/runbooks/hybrid-launcher.ps1) through ARM using
`hybridAutomation.accountId`, not a public staging URL.

Start `spe-backup-hourly` on Hybrid Worker group `spe-linux` with `Mode=probe`.
This checks the installation and Blob read path without touching SPE. If
cloud logging is enabled, verify the run log in the private logs container
using an authorized reader. Run a backup with `Mode` empty against an approved
test container, then start `spe-backup-hourly` with `Mode=verify` to validate
the latest checkpoint of each configured source without starting another
backup. Verification reads the archived bytes and does not contact SPE.
Wait for these checks before deploying schedules. Use distinct UTC start
times at least five minutes in the future, and set the monthly start on the
first day of a month.

Hourly backs up incrementally. Daily builds and verifies a full manifest.
Monthly seals the last committed checkpoint from the **previous** UTC month.
Jobs use `runOn: spe-linux` rather than the cloud sandbox. Overlapping jobs
fail with a lock error; stagger schedules and investigate overlap before
retrying. Pause schedules in Automation for maintenance. Omitting the
schedule template on redeployment does not disable existing schedules.

If earlier Python Runbooks were deployed, pause their schedules and drain
jobs before changing languages. If Azure refuses to update the type, unlink
the schedules and remove the old Runbook definitions in the approved
maintenance window. Then deploy, publish and re-link. The publisher does
not delete or replace non-PowerShell Runbooks.

## Create a recovery target

The CLI can provision an empty SPE container explicitly, independently of
backup and restore. The container type must already be registered in the
consuming tenant. Use a separate confidential application with Microsoft
Graph `FileStorageContainer.Selected` application consent, container type
`Create` permission, and the applicable activation permission. Keep its
credential in Key Vault. Grant secret read access only to the provisioning
operator's managed identity; do not make the provisioning secret available
to scheduled backup or restore workers. The restore application still
needs read and write content permissions on the target container type.

Run on an authorized Azure host that can reach the private vault. For
`--apply`, set `SPE_CLOUD`, `SPE_TENANT_ID`, `SPE_VAULT_URL`,
`SPE_PROVISION_CLIENT_ID`, and `SPE_PROVISION_SECRET_NAME`; set
`SPE_MI_CLIENT_ID` if using a user-assigned managed identity.
No Blob or scratch settings are needed. Set `$app` and `$containerTypeId`
at runtime:

```powershell
# Preview local inputs without contacting Azure or Microsoft Graph.
& $app create-target --name 'Recovery demo' --container-type-id $containerTypeId

# After reviewing the input, provision and activate one empty target.
$created = & $app create-target --name 'Recovery demo' --container-type-id $containerTypeId --apply
if ($LASTEXITCODE -ne 0) { throw 'Target creation was not confirmed. Check the tenant before retrying.' }
$target = ($created | ConvertFrom-Json).targetContainerId
```

Save `$target` privately and use it with `restore --target-container`. The
command does not restore content, settings, permissions, or sharing links.
Creation is not idempotent and is not retried automatically. If Graph
rejects creation with HTTP 429, the CLI reports the retry delay if provided.
If activation fails, use the already-created ID shown on stderr and have an authorized
operator [activate it](https://learn.microsoft.com/graph/api/filestoragecontainer-activate);
do not rerun creation blindly. An inactive container can be removed by
SharePoint after 24 hours. If the create response is lost, check the tenant
before retrying. Keep the name and returned target ID out of shared logs
and Git.

## Back up and restore container properties

Use `--capture-container-properties` to capture the container name,
description, status, settings, and the custom property dictionary. This is
independent of `--capture-access`: the capture does not enumerate permissions.
For scheduled backups set `backup.captureContainerProperties` to `true` in
the Worker configuration. The backup app needs container-type `read` in
addition to `readContent`. The new record is SHA-256 verified and stored
privately under `spe-archive/container-properties/`, with a reference from
the checkpoint and its monthly seal. Checkpoints created without capture
cannot be used for container property restore.

Run the following on an authorized host with the private storage and vault
configuration for the restore app. It needs container-type `read` and, for
`--apply`, `write`, in addition to Graph `FileStorageContainer.Selected`.
This command requires an existing **active** container of the same type.
Use [target provisioning](#create-a-recovery-target) first if needed. Set
`$app`, `$source`, `$checkpoint`, and `$target` privately at runtime:

```powershell
& $app backup --container $source --capture-container-properties

# Read-only preview; review the planned fields and custom property count.
& $app restore-container-properties --container $source --checkpoint $checkpoint --target-container $target

# Apply the supported changes and verify them by reading the target back.
& $app restore-container-properties --container $source --checkpoint $checkpoint --target-container $target --apply
```

Use the checkpoint ID returned by `backup`, or `--month` for a sealed
checkpoint with captured properties. Keep the target quiescent between
preview and apply. The plan reports field names and counts, not custom
property names or values. The supported updates are name, a saved description,
OCR, enabling versioning, increasing a known major-version limit, and
adding or updating literal custom property values and searchability. The tool
does not disable versioning, lower the version limit, alter pattern tokens
that control redirects, or delete target-only custom properties. It does not
change the source status, apply labels, grant permissions, or restore files.

Graph can apply the main and custom property updates separately. If an
update fails or cannot be verified, inspect the target and preview again
before retrying. Verify the [custom property list](https://learn.microsoft.com/graph/api/filestoragecontainer-list-customproperty?view=graph-rest-1.0)
and [update](https://learn.microsoft.com/graph/api/filestoragecontainer-update-customproperty?view=graph-rest-1.0)
APIs in the selected tenant before relying on them, especially in Azure China.
Permission and API errors are not treated as empty property sets. Keep these
records out of Git and shared logs.

## Inspect archived container access

Back up container-scoped grants with `--capture-access` or
`backup.captureAccess: true` for scheduled backups. The private report under
`spe-archive/access/` can contain principal IDs and other personal data.
Keep the raw report in protected storage, not in Git or shared logs.

```powershell
& $app backup --container $source --capture-access
& $app inspect-container-access --container $source --checkpoint $checkpoint
```

Inspection also accepts the existing `--month` and `--at` selectors. It
needs only Blob access, validates the report checksum and source container,
and does not contact SPE or change permissions. A checkpoint without an
access report cannot be inspected. The JSON result counts records by role,
including `principalOwner` separately from `owner`; it counts unknown or
multiple-role records as unclassified. `entraUserIdRecords` counts records
with a validly formatted `grantedToV2.user.id`, not identities verified in
the target tenant. No principal details are printed. This is not a forecast
of effective access or a grant restore.

### Compare mapped users with target container access

An authorized operator can compare a checkpoint's container-scoped grants
with the current grants on an existing target. Create a private JSON file
outside Git using the resolved `checkpoint` from inspection and explicit
source and target Entra user object IDs:

```json
{
  "checkpoint": "<resolved-checkpoint-id>",
  "sourceContainer": "<source-container-id>",
  "targetContainer": "<target-container-id>",
  "users": [
    { "sourceObjectId": "<source-user-object-id>", "targetObjectId": "<target-user-object-id>" }
  ]
}
```

Set `$mapFile` to its absolute path on protected storage. The restore app
needs the SPE `EnumeratePermissions` container-type permission on the target.

```powershell
& $app compare-container-access --container $source --checkpoint $checkpoint --target-container $target --identity-map $mapFile
```

The command is read-only and reports role comparisons by one-based map row,
not by principal ID. It does not infer a mapping, compare group membership,
or treat `principalOwner` as `owner`. `NotListedInTarget` means no direct
target record for that mapped ID was returned; it does not prove that the
user exists in the destination directory or has no effective access. Review
unmapped, unsupported, or conflicting entries separately. There is no
`--apply` mode.

For rows missing a direct target grant, optionally check the mapped object
IDs against the consuming Entra directory:

```powershell
& $app compare-container-access --container $source --checkpoint $checkpoint --target-container $target `
    --identity-map $mapFile --verify-target-identities
```

Sign in to Azure CLI as an operator allowed to read users' account status and
type in the selected cloud and `SPE_TENANT_ID`. This check uses the operator
login, not the backup or restore application credential; do not grant those
apps directory-wide access. Each checked row gets a `targetIdentity` state
such as `ActiveMember`, `Disabled`, `Guest` or `NotFound`. A missing match or
failed lookup does not become an approved grant. The tool does not print
object IDs or UPNs, invite users, or modify memberships.

### Restore approved container grants

Use the [application initialization script](../scripts/Initialize-SpeApplication.ps1)
with `-Role Access` to configure a separate app. Like the backup and restore
apps, it needs Graph application `FileStorageContainer.Selected` with admin
consent. Its container-type permissions are `read`, `enumeratePermissions`,
and `addPermissions`, not content, role-update, or role-delete permissions.
Set `SPE_ACCESS_CLIENT_ID` and `SPE_ACCESS_SECRET_NAME` for an authorized host
with access to the private vault, existing backup storage and restore audit
storage. Do not give the scheduled Worker access to the membership-write
credential. Use an operator Azure CLI login for directory checks in the
selected cloud and `SPE_TENANT_ID`.

Use an explicit approval map outside Git. Start with the comparison map,
set `targetTenantId` to the consuming tenant ID, and keep only approved
user pairs. Each `users` entry must include `approvedRole`: `Reader`,
`Writer`, `Manager`, or `Owner`. It must equal that user's unambiguous
direct grant in the archived report. `principalOwner`, groups, inherited
permissions, guests, and disabled accounts are not added. The target must
be active and the same container type recorded in the backup.

```powershell
$grant = @('restore-container-access', '--container', $source, '--checkpoint', $checkpoint,
    '--target-container', $target, '--identity-map', $approvedMapFile)
$preview = & $app @grant | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw 'Grant preview failed.' }
$preview

# After reviewing each row against the private approval map:
& $app @grant --apply --confirm-plan $preview.approvalDigest
```

By default the command previews only. Apply recomputes the plan and rejects
a different digest. It rechecks active target users by Entra object ID
before adding their current UPNs through Graph, uses the fail-on-conflict
behavior, verifies the returned principals and roles, and reads back the
container grants. Existing matching direct roles are left unchanged.
Graph's documented UPN write is not atomic with the directory lookup.
Keep UPN assignments and target grants unchanged during the operation.
The CLI reports one-based mapping rows, not UPNs or object IDs.

Grants apply to the entire container. Use an isolated test container to
verify the behavior in the selected cloud before production use. Adds
are not transactional across users; on failure, inspect the target and
preview again instead of rerunning a stale plan. The CLI records separate
grant recovery start and completion audits in protected state storage.

## Back up and restore file metadata

Set `--capture-file-metadata` for manual backups or
`backup.captureFileMetadata: true` for scheduled backups (`-CaptureFileMetadata`
when calling the schedule script directly). Each opted-in checkpoint reads
the Graph column definitions and per-file metadata for **all live files**,
including files whose bytes were unchanged. It captures creation and
modification times and identities when available, declared column values,
and returned lookup IDs. A failed read or changed content version stops the
backup before it advances the catalog. These reads add Graph traffic;
measure the backup duration before enabling capture on an hourly schedule.

The private JSON report is stored under
`spe-archive/file-metadata/<scope>/<checkpoint>.json`. `list` reports
`hasFileMetadata`; `verify` checks the report's SHA-256 and file coverage.
Monthly sealing retains the report reference. Checkpoints made without
capture have no file metadata report, even if an earlier checkpoint had one.
Reports can contain personal data and business values; protect them like
file content and keep them out of Git and shared logs.

Use the configured backup and restore apps with application
`FileStorageContainer.Selected` and the required SPE container-type
permissions to read columns and file contents and, for apply, update
file fields. Create the required target columns first. Run the commands
on an authorized host with private archive and state access:

```powershell
& $app backup --container $source --capture-file-metadata

# After content restore succeeds, use its runId and the exact point it restored.
& $app restore-file-metadata --container $source --checkpoint $checkpoint --target-container $target --restore-run $runId

# Apply only after reviewing the preview.
& $app restore-file-metadata --container $source --checkpoint $checkpoint --target-container $target --restore-run $runId --apply
```

For content restored from a monthly seal, use the same `--month` selector
for this command. `--restore-run` is the completed **content restore** run ID,
not the log event ID. The command only considers target item IDs recorded
as verified in that run; it does not match by name or touch skipped files.
It checks the target bytes against the checkpoint's SHA-256 before changing
fields, sends a conditional update using the list item's ETag, and verifies
the applied values by reading the target back. Preview and apply report
counts, not field names or values.

The command updates compatible writable plain text, Boolean, number and
single-choice columns with the same API-facing name. It does not create
columns, clear fields from null or missing values, alter target-only fields,
or replay the original authors and system times. Hidden, append-only,
read-only, and unsupported values (including lookup, people, and other
complex fields) remain audit-only. Do not expect ACLs, versions or labels
to be restored by this command.

Use a quiescent target. Applies are not transactional across files; if
interrupted, inspect the target and preview again. Before relying on it,
test [SPE metadata reads and writes](https://learn.microsoft.com/en-us/sharepoint/dev/embedded/build/container-metadata)
with your app in the selected cloud, including that the SPE fields endpoint
returns HTTP 412 for a stale `If-Match` ETag. Offline tests mock this behavior;
they do not certify live Graph compatibility in Azure China or Global.

## Back up retained file versions

Historical versions are off by default. To include them, run:

```powershell
& $app backup --container $source --capture-file-versions
& $app verify --container $source --checkpoint $checkpoint
```

For scheduled backups, set `backup.captureFileVersions` to `true`
(`-CaptureFileVersions` when calling the schedule script directly). The
backup app uses the existing SPE content read permission. Each opted-in
checkpoint queries every live file, including unchanged files, and copies
the historical version bytes Graph still exposes. Current file bytes stay
in the existing manifest and are not downloaded through the versions API.

The private report under `spe-archive/file-versions/` stores source version
IDs, sizes, available timestamps and authors, and content SHA-256 references.
It preserves Graph's newest-to-oldest order for previous versions and does
not store temporary download URLs. `list` reports `hasFileVersions`; `verify`
validates the report and the referenced bytes. Its unique object and byte
totals include both current and historical content. A monthly seal retains
the captured history even without the live catalog.

All retained historical bytes are read on each opted-in run; identical bytes
reuse archive objects. The existing per-run transfer concurrency and scratch
limits apply, and ranged downloads can resume where Graph supplies them.
Test the added traffic and time before enabling this on a schedule. If a
nonempty Graph version list cannot be matched to the current version, or a
listed version cannot be copied, the checkpoint is not published. Test
the selected cloud and backup app against a disposable SPE container before
relying on version capture.

This feature archives historical versions; it does not replay a SharePoint
version chain in a recovery container. Regular `restore` still restores
only the checkpoint's current file content.

## Recover one historical file version

Use the committed checkpoint or monthly seal that captured the file
history. List versions for the exact file path in that checkpoint:

```powershell
& $app list-file-versions --container $source --checkpoint $checkpoint --path 'Demo/Note.txt'
```

The listing reads only Blob Storage. It reports the current version ID when
available, and each archived historical version's ID, size, and timestamp
without printing author identities. For the current bytes, use regular
`restore`. To recover a previous version, set `$versionId` to one of the
listed historical IDs and `$target` to an existing authorized container:

```powershell
$versionRestore = @('restore-file-version', '--container', $source, '--checkpoint', $checkpoint,
    '--path', 'Demo/Note.txt', '--version-id', $versionId, '--target-container', $target, '--into', 'Historical')

& $app @versionRestore            # Preview
& $app @versionRestore --apply    # Create Historical/Demo/Note.txt
```

This manual command requires a destination prefix and refuses to overwrite an
existing item. It validates archived bytes before upload and hashes the new
target file to verify the result. It restores only those bytes into a separate
file, not the original authors, timestamps, permissions, or version chain.

To resume an interrupted write on the same worker disk, repeat the same
checkpoint (or `--month`), file path, version ID, target, and prefix, adding
`--apply --resume $runId`. Historical restores have separate completion
records and cannot be used with `restore-file-metadata`.

## Manual backup and restore

Set `$app` to the published `SpeBackup` executable (`SpeBackup.exe` on
Windows) and define `$source`, `$target`, and `$checkpoint` at runtime.

```powershell
& $app --help             # List the commands
& $app backup --help      # Show descriptions and required options for backup
& $app help restore       # Same as restore --help
& $app --version          # Show the executable build version
```

Help and version output require no cloud configuration or credentials.

```powershell
& $app backup --container $source
& $app backup --container $source --daily
& $app list --container $source
& $app verify --container $source --checkpoint latest
& $app seal --container $source --checkpoint latest
```

Use the checkpoint ID returned by `backup` or `list`. `--at` selects the last
committed point at or before a UTC time. `--month` selects an already sealed
UTC month in `YYYY-MM` format. Manual `seal` closes the UTC month of its
selected checkpoint; choose the final checkpoint to retain for that month.
The [backup schedule script](../scripts/Invoke-SpeBackup.ps1) also supports
direct use. Its `Monthly` mode seals the current run's checkpoint unless
`-SealPreviousUtcMonth` is supplied. `-CaptureAccess` saves container settings
and grants as a private audit object; it never replays grants.

```powershell
# Preview without writing to SPE.
& $app restore --container $source --checkpoint $checkpoint --target-container $target --path 'Demo' --into 'Recovery'

# Execute only after reviewing the preview.
& $app restore --container $source --checkpoint $checkpoint --target-container $target --path 'Demo' --into 'Recovery' --apply

# Resume an interrupted applied restore on the same worker disk.
& $app restore --container $source --checkpoint $checkpoint --target-container $target --path 'Demo' --into 'Recovery' --apply --resume $runId
```

`--path` is relative to the SPE root, uses `/`, and includes the selected item's
ancestors. Omit it to restore all content. `--into` adds a destination folder
prefix. The default conflict policy, `skip`, does not certify existing
skipped files. `rename` writes a new name. `overwrite` updates an existing
item conditionally; `version` also requires target versioning. For a large
in-place update, the ETag is checked when opening the upload session, so keep
the target quiescent for the duration. Restore never deletes destination
items. With `--apply`, a failure may leave earlier writes in place. Use the
restore run ID and checkpoint reported on stderr to resume, not the Serilog
event ID. Resume with the same resolved checkpoint, target, `--path`,
`--into`, and conflict policy. If `latest` advanced, select the original
checkpoint ID; continue using `--month` for a monthly archive.

For Automation, install `/etc/spe-backup/restore.json` as root with the same
group read permissions as `worker.json`. Include `source`, `target`, and
exactly one of `checkpoint`, `month`, or `at`. Optional fields are `path`,
`into`, and `conflict`. To resume, add `resumeRunId` and start with
`Mode=apply`; remove it before previewing a new job. Keep only the active
request on the worker. Start
`spe-restore` on `spe-linux` with `Mode` empty to preview, then with exactly
`apply` to proceed after review. Restore is never scheduled.

## Resumable downloads

Backup downloads from SPE and restore downloads from archive Blob Storage use
sequential 8 MiB ranges for files larger than 8 MiB. Rerun the same backup
or restore against the same source and data disk to continue from the last
confirmed range if the source version still matches. If Graph does not offer
ranges, the CLI reports the fallback and uses a complete-file download.

The worker keeps partial bytes and progress markers in `scratch/downloads`
under `dataDiskDirectory`. They can contain source data. Keep that directory
worker-only, encrypted, and outside Git. Successful transfers remove their
partial bytes and markers. Failed runs can retain partial files; allow disk
space for them and clean up abandoned transfers only while workers are idle.
Changing the mount without moving the scratch files starts new downloads.

## Resume an applied restore

The worker journals the planned names, target IDs and per-file progress under
`scratch/restore-jobs/<runId>` on the data disk. It stops if the original
request does not match or a previously written target cannot be verified.
Unchanged, verified files are not uploaded again. For a write with an unknown
outcome, the tool checks the original planned destination and verifies its
SHA-256 before accepting it as complete. Keep the target quiescent; do not
start a new restore job to retry interrupted writes.

An unexpired Graph upload session resumes at the server-reported offset.
If it expires before sending any final chunk, the tool can start a new
session after checking the destination. If a final write may have happened
and cannot be verified, it stops for operator review rather than risking a
duplicate file or version. Restore still verifies the full archive file
before upload, and starts in preview mode without `--apply`.

The journal may contain source metadata and short-lived, preauthenticated
session URLs. Keep it worker-only, encrypted at rest, and outside Git,
logs, and shared storage. Verified files no longer need their session URLs.
After auditing a finished or abandoned run, clean up its journal only while
jobs are idle. Losing the local journal prevents resuming that restore run.

## Parallel transfers

The concurrency limit is per CLI invocation, which processes one container
at a time. Backup publishes the catalog only after all transfers succeed.
Restore prepares parent folders before transferring files. Each file's ranges
remain sequential, and two restores of the same archive object within a job
do not use its scratch file simultaneously.

For example, set `SPE_TRANSFER_CONCURRENCY=3` and
`SPE_TRANSFER_MAX_BYTES=10737418240` for at most three active files totaling
at most 10 GiB. Increase the byte budget to fit the largest file; the tool
rejects an oversized file. The budget limits this run's active file sizes,
not existing partial downloads, logs, or another process's disk usage.
Monitor actual free space. Start with low concurrency and increase it only
after measuring the worker and tenant.

## Throttling and transient failures

For Microsoft Graph and SharePoint transfers, an explicit `429 Too Many
Requests` triggers at most four retries. The CLI honors `Retry-After`
(seconds or an HTTP date) and otherwise uses exponential backoff with
jitter. Parallel requests on the same drive client share the throttling
wait. A suggested delay over five minutes or repeated throttling beyond
the retry limit stops the operation with a redacted error. `create-target`
remains operator-controlled and never replays the creation request.

Reads and ranges sent to the same upload session can also retry transient
connections and HTTP 502, 503 or 504. Other writes are retried only when
explicitly rejected with 429; a connection error or 5xx can mean a write
already happened. Use the existing restore run to reconcile interrupted
writes instead of starting another restore. A failed backup does not
advance its committed checkpoint. Azure Blob Storage and Key Vault use
the bounded retry policies of their Azure SDKs.

## Generate SPE test data

`SpeSeed` is a separate executable. It uses the same
[SPE class library](../src/SpeBackup.Core/) as the backup and restore tool
for authentication, Graph paging and retry handling, upload sessions, and
conditional item metadata updates. Generating data does not create containers
or columns, overwrite or delete existing items, or write backups.

Publish it separately from the backup application:

```powershell
dotnet restore .\SpeBackup.slnx --locked-mode
dotnet publish .\src\SpeSeed\SpeSeed.csproj -c Release -r linux-x64 --self-contained false `
    --no-restore -o .\artifacts\spe-seed
```

Transfer the whole publish directory, including `SpeBackup.Core.dll`.

Run on an authorized .NET 10 host. For the Worker, stage the published
directory separately so it does not replace the backup application. Use
an application authorized to write to a **test SPE container only**.
The tool reads the existing `SPE_RESTORE_*` credential settings, not
`SPE_BACKUP_*`. Certificate authentication works with
`SPE_CLOUD`, `SPE_TENANT_ID`, `SPE_RESTORE_CLIENT_ID`, and
`SPE_RESTORE_CERTIFICATE_PATH`, plus the optional registered
`SPE_RESTORE_CERTIFICATE_THUMBPRINT`. Use the required SPE container-type
permissions to read the column definitions, upload content, and update
item fields. Keep the PEM on the Worker and use the Worker account to read it.

Supply one or more **existing writable plain text columns** by internal
name (use test columns that accept at least 64 characters). The tool
checks them before creating folders or files. If the columns do not exist,
prepare them with [create missing test columns](#create-missing-test-columns).

### Use a private Seed configuration

Save a file such as `seed.local.json` outside Git and restrict its access
to the account running Seed. Like the backup Worker configuration, it
groups connection settings in a role's `environment` object. Seed reads
only `seed`, so it can also be added alongside `backup` and `restore` in
a private Worker JSON. Replace the sample values with your test settings.

```json
{
  "seed": {
    "environment": {
      "SPE_CLOUD": "china",
      "SPE_TENANT_ID": "<test-tenant-guid>",
      "SPE_RESTORE_CLIENT_ID": "<test-application-guid>",
      "SPE_RESTORE_CERTIFICATE_PATH": "/etc/spe-seed/test-certificate.pem",
      "SPE_SCRATCH_DIR": "/var/lib/spe-seed/scratch"
    },
    "targetContainer": "b!fixture",
    "columns": ["FixtureTag", "FixtureLabel"],
    "manifest": "/var/lib/spe-seed/scratch/seed-fixture.local.jsonl",
    "retry": { "maxRetries": 4, "initialDelayMs": 500, "maxDelaySeconds": 300 }
  }
}
```

Use an existing protected scratch directory and choose a new manifest
path for each upload. For Key Vault authentication, set `SPE_VAULT_URL`,
`SPE_MI_CLIENT_ID` if using a user-assigned identity, and
`SPE_RESTORE_SECRET_NAME` instead of the certificate settings. Store
references only, not client secrets or certificate contents.

```bash
config="$HOME/.config/spe-seed/seed.local.json"
./SpeSeed --config "$config"          # Offline preview
./SpeSeed --config "$config" --apply  # Upload only after reviewing the preview
```

`--target-container`, `--column`, and `--manifest` override their file
values. When using `--config`, `seed.environment` is used as a whole; it
does not inherit missing settings from the process or other Worker roles.
The configuration cannot enable `--apply`.

The optional `seed.retry` object applies to Seed's Graph and SharePoint
transfer requests, not to Backup or Restore. Omitted settings use the
defaults above:

- `maxRetries`: additional attempts per request, from 0 to 10. Set 0 to
  disable retries.
- `initialDelayMs`: initial exponential backoff in milliseconds before
  jitter, from 100 to 60000, no greater than the configured maximum delay.
- `maxDelaySeconds`: maximum backoff or accepted server retry delay, from
  1 to 300. Seed honors `Retry-After` within this limit and stops if the
  server asks for a longer wait.

Seed reports scheduled retries on standard error. It retries throttled
requests (HTTP 429) and retries safe reads or upload ranges on transport
errors or HTTP 502/503/504. It does not blindly replay a creation or
update whose outcome is unknown, or restart an entire upload run. If a
run fails, keep its private cleanup manifest and inspect the target.

Without `--config`, set the same environment variables on the Worker and
pass the job inputs on the command line:

```bash
read -r -p 'Authorized test SPE container ID: ' target
manifest="$SPE_SCRATCH_DIR/seed-test.local.jsonl"

# Offline preview; does not create a manifest or contact Azure.
./SpeSeed --target-container "$target" --column FixtureTag --column FixtureLabel \
  --manifest "$manifest"

# After reviewing the target and size limits, generate and upload.
./SpeSeed --target-container "$target" --column FixtureTag --column FixtureLabel \
  --manifest "$manifest" --apply
```

Each apply starts in a new `spe-seed-<runId>` folder with 12 randomly named
subfolders, including nested folders. Every folder and file receives a
test tag in each selected column. The 200 generated binary files include
180 files of 32–256 KiB, 15 of 1–8 MiB, 4 of 32–128 MiB, and exactly one
1 GiB file. Total content is less than 2 GiB. Only one file is generated
on the local disk at a time; large files use the existing chunked upload
path. Run before starting backup jobs on the test container.

Upload apply prints progress to standard error: completed folders and
files, current file generation or upload, and bytes acknowledged for
large uploads. A folder or file counts as complete after its tags have
been verified. The final JSON result remains on standard output.

If Graph rejects creation of an upload session, Seed prints the Graph
error codes, redacted message (or why details are unavailable), and
request ID when available on standard error. It also writes a private
diagnostic beside the cleanup manifest (for example,
`seed-fixture.local.upload-error.json` for `seed-fixture.local.jsonl`).
The file includes the HTTP status and file size. Seed does not dump the
raw Graph response. Keep the diagnostic outside Git and review it and
the terminal output for sensitive service details before sharing. The
error remains visible even if the diagnostic file cannot be saved.

If an older build reports `400 invalidRequest` on the first large file,
update the full Seed publish directory, including `SpeBackup.Core.dll`.
Graph can reject an upload-session request when `name` comes before the
`@microsoft.graph.conflictBehavior` annotation.

Keep the private JSONL manifest outside Git and choose a new path for
each apply. The `created` records list the container-relative paths and
the Graph item IDs of both folders and files. `intent` records retain
attempted paths and file content hashes; a `tagged` record means the
metadata was read back successfully. If a run fails, keep the manifest:
an `intent` without `created` is not proof that no object was created.

### Create missing test columns

The `create-columns` command reads `seed.targetContainer` and
`seed.columns` from the private configuration. It does not need a scratch
directory or manifest and never creates files or folders.

```bash
# Offline preview of the requested column names and schema.
./SpeSeed create-columns --config "$config"

# After confirming the authorized test container, create missing columns.
./SpeSeed create-columns --config "$config" --apply
```

Apply uses the configured `SPE_RESTORE_*` credentials. The application
needs `FileStorageContainer.Selected` and the container-type permissions
to read and create column definitions. The command creates only missing
columns as optional single-line text (255 characters) with no default
value. Existing compatible columns are reported and left unchanged. If
an existing name has different casing or an incompatible definition,
the command stops before making changes.

An apply run reads back the new definitions, then reports `created` and
`existing`. A service failure can leave columns created by earlier
requests; review the reported error and rerun to create only those still
missing. This does not fill metadata on existing files. Once the columns
are ready, run the separate upload command.

### Clean up uploaded test files

After the upload has finished or stopped, use the same test container ID
and its existing manifest. Cleanup does not modify the manifest or remove
folders, even when they become empty.

```bash
# With a configuration file, use the same file and manifest path as the upload.
./SpeSeed cleanup --config "$config"
./SpeSeed cleanup --config "$config" --apply

# Offline preview; shows confirmed file paths and unconfirmed attempts.
./SpeSeed cleanup --target-container "$target" --manifest "$manifest"

# After reviewing the preview, move matching test files to the SPE recycle bin.
./SpeSeed cleanup --target-container "$target" --manifest "$manifest" --apply
```

Apply uses the same `SPE_RESTORE_*` credentials. The test application must
have permission to read and delete files in that container. Cleanup only
acts on file records with both `intent` and `created` entries. It checks
the current path, item ID, and size, streams the file to verify its saved
SHA-256 without writing it to scratch, and uses `If-Match` to guard the
delete. It never permanently deletes anything. Apply reports the current
file check, completed checks, cumulative recycled count, and each
outcome on standard error. The final JSON report stays on standard
output, and the offline preview does not emit progress.

The report distinguishes recycled files, files not found, and files that
failed verification. A rerun skips files that are no longer at their
recorded paths. Intent-only files and files that fail verification are
left untouched; apply returns a nonzero exit code if any remain. Inspect
those paths in the test container rather than deleting by name alone.

## Run logs

Each parsed command writes a local Serilog file named
`YYYY-MM-DD-<runId>.json` (UTC). When cloud logs are configured, it first saves
the local file, then uploads the same record under `runs/YYYY/MM/DD/` in
`spe-logs`. The record includes the operation, status, timestamps, and failure
category when applicable, not console output, SPE IDs, paths, or credentials.
Preview writes logs but not SPE content.

Both worker identities can create log blobs but cannot read, overwrite,
or delete them. Authorized operators need separate Blob Data Reader access.
The CLI warns on stderr if either destination fails, attempts the other, and
keeps the command's result and exit code. Stdout remains machine-readable
JSON. Local files are not automatically re-uploaded or pruned. Monitor disk
space and apply an approved retention policy. These records are separate
from restore audits and optional Log Analytics diagnostic settings.

## Retention and immutability

Storage public access and shared-key authorization are disabled. The account
has versioning and 30-day Blob/container soft delete. State holds cursors,
catalogs and restore audit records; archive holds manifests, SHA-256 objects,
access reports, container properties, file metadata and historical version
reports, and monthly records. Treat both as sensitive.

The archive's time-based immutability policy is created **unlocked**. Verify
retention and privileged operations in a test deployment before an authorized
operator [locks the policy](https://learn.microsoft.com/azure/storage/blobs/immutable-policy-configure-container-scope).
Locking cannot be undone. After locking, redeploy incrementally with
`configureArchivePolicy = false`. The state and log containers are not covered
by the archive policy.

The CLI only creates archive objects. `seal` verifies content and publishes a
monthly record; it does not lock or change Azure policy. Protect shared
content for as long as any retained manifest references it, including content
written before the monthly seal. Do not configure age-only deletion on the
content prefix. The CLI does not delete backup objects or prune the catalog.
Review references in a controlled retention process before removing
unreferenced objects from incomplete runs.

### Read-access geo-redundancy

`enableBlobRaGrs = true` replicates state, archive, and run logs to the
Azure-paired secondary region. Confirm regional SKU availability, residency,
and replication costs. The secondary endpoint is read-only and uses the
cloud's private Blob DNS zone. The CLI uses the primary endpoint and does not
automatically fail over. For an existing account, review
[redundancy conversion restrictions](https://learn.microsoft.com/azure/storage/common/redundancy-migration).
Disabling the flag on incremental redeployment does not delete a previously
deployed secondary private endpoint; remove it separately if no longer needed.

References: [China Hybrid Worker](https://docs.azure.cn/en-us/automation/extension-based-hybrid-runbook-worker-install),
[Automation Private Link](https://learn.microsoft.com/azure/automation/how-to/private-link-security),
[Bastion tunneling](https://docs.azure.cn/en-us/bastion/native-client), and
[China private DNS mappings](https://docs.azure.cn/en-us/private-link/private-endpoint-dns).
