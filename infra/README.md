# Azure deployment with Hybrid Runbook Worker

The resource-group-scoped Bicep entry point is [main.bicep](./main.bicep).
It deploys one Ubuntu 22.04 LTS VM as an extension-based Azure Automation
Hybrid Runbook Worker. The VM has no public IP. Azure Bastion is the only SSH
path, and Azure Firewall allows only approved outbound HTTPS domains.
Blob Storage and both Key Vaults use private endpoints. The storage account
has separate `spe-state`, `spe-archive`, and `spe-logs` containers. Automation's Private
Link defaults to on in Global; in China it defaults to off and the worker
connects over authenticated HTTPS through the firewall. No SPE container,
Entra app registration, Graph permission, or secret is created.

| Area | Modules |
|---|---|
| Network | [VNet and subnets](./modules/network.bicep), [NSGs](./modules/network-security.bicep), [Bastion](./modules/bastion.bicep), [Firewall](./modules/firewall.bicep), [egress route](./modules/firewall-route.bicep) |
| Storage | [Account](./modules/storage.bicep), [containers](./modules/blob-container.bicep), [immutability](./modules/blob-immutability.bicep), [Blob RBAC](./modules/blob-access.bicep) |
| Identity and secrets | [Managed identity](./modules/managed-identity.bicep), [Key Vault](./modules/key-vault.bicep), [vault RBAC](./modules/vault-access.bicep) |
| Private connectivity | [Private DNS](./modules/private-dns.bicep), [private endpoints](./modules/private-endpoint.bicep) |
| Worker | [Ubuntu VM](./modules/worker-vm.bicep), [Hybrid Worker group](./modules/hybrid-worker.bicep), [Linux extension](./modules/hybrid-worker-extension.bicep) |
| Automation | [Account](./modules/automation-account.bicep), [PowerShell runtime](./modules/automation-runtime.bicep), [runbooks](./modules/automation-runbooks.bicep), [schedules](./schedules.bicep) |
| Logging | [Optional diagnostics](./modules/diagnostics.bicep) |

| Parameter | Default / usage |
|---|---|
| `cloud` | `china` (default) or `global`; must match the ARM cloud of the target subscription |
| `location` | Resource group location; choose a region in that cloud where all resources and the selected SKU are supported |
| `vnetAddressPrefix` | Required non-overlapping private IPv4 CIDR of `/24` or larger; four `/26` subnets cover the worker, private endpoints, Bastion, and Firewall |
| `bastionClientCidr` | Approved public client IP/CIDR for HTTPS to Bastion; replace the documentation-only address |
| `workerSshPublicKey` | Public SSH key only. The example reads `SPE_WORKER_SSH_PUBLIC_KEY` from the process environment |
| `workerVmSize` | `Standard_D2s_v5`; confirm SKU availability in the selected region |
| `workerScratchSizeGiB` | Size of the Hybrid Worker data disk (LUN 0) in GiB, `32` to `32767`; default `128`. Allow room for the largest file in scratch and retained local logs |
| `workerExtraHttpsFqdns` | Optional additional approved worker HTTPS destinations, such as a package mirror |
| `automationPrivateLink` | Default `true` in Global and `false` in China. Enable in China only after independently validating service/region support |
| `automationPowerShellVersion` | `7.6` by default. Verify availability in the target Automation region, especially in Azure China. Select `7.4` if that is the supported runtime there. `7.2` is a retired compatibility option, not recommended for new deployments |
| `archiveRetentionDays` | Required archive immutability period in days, measured from each blob's creation |
| `configureArchivePolicy` | `true` by default. Set to `false` only for an incremental redeployment once the existing archive policy is locked |
| `storageSku` | `Standard_LRS` by default. Applies when `enableBlobRaGrs` is `false`; select ZRS/GRS/GZRS only after reviewing residency and recovery requirements |
| `enableBlobRaGrs` | `false` by default. When `true`, overrides `storageSku` with `Standard_RAGRS` and creates a private endpoint for read-only access to the secondary Blob service |
| `logAnalyticsWorkspaceId` | Optional approved workspace ARM ID for Blob, vault, and Automation job status logs; job streams are not exported |
| `tags` | Optional non-sensitive resource tags |

## 1. Validate and deploy infrastructure

Use the Azure CLI and Bicep in a dedicated resource group. The deployer needs
permission to create the resources, custom role definition, and role
assignments. Verify regional availability and estimate charges for the VM,
managed disks, Azure Bastion Standard and Azure Firewall Standard before
deployment. This repository does not run deployments automatically.

1. Build the template without logging in:

   ```powershell
   az bicep build --file .\infra\main.bicep --stdout | Out-Null
   az bicep build --file .\infra\schedules.bicep --stdout | Out-Null
   ```

2. Copy [main.example.bicepparam](./main.example.bicepparam) to a local,
   ignored `infra\main.local.bicepparam`, set the CIDRs and retention, and set
   `SPE_WORKER_SSH_PUBLIC_KEY` in your process environment to your public SSH
   key (RSA is supported across both clouds).
   For Global, set `cloud = 'global'`; also select `AzureCloud` in the CLI.
   China uses `AzureChinaCloud`. Sign in to the intended cloud and select an
   authorized subscription yourself. Set `$resourceGroup` to the prepared
   resource group's name. Preview the deployment:

   ```powershell
   az deployment group what-if --resource-group $resourceGroup --parameters .\infra\main.local.bicepparam
   ```

3. Only after reviewing what-if, apply in incremental mode:

   ```powershell
   az deployment group create --resource-group $resourceGroup --mode Incremental --parameters .\infra\main.local.bicepparam
   ```

   Do not use complete mode. Before applying to an existing group, check that
   the deterministic resource names will not update unrelated resources.

Set `workerScratchSizeGiB` in the local parameter file, for example `512` for
a 512 GiB data disk. It does not change the OS disk. For an existing worker,
Azure does not support shrinking the disk in place. Pause jobs and review
the [Azure disk expansion procedure](https://learn.microsoft.com/azure/virtual-machines/linux/expand-disks)
before increasing it. Azure disk capacity and the Ubuntu filesystem are
separate: grow the existing partition and filesystem as applicable, and do
not reformat the disk containing your scratch files and logs.

## 2. Install the tool on the Hybrid Worker

1. Check that the Linux V2 worker appears in the `hybridAutomation.groupName`
   group and is connected. PowerShell 7.6 and 7.4 jobs require Linux extension
   `1.1.23` or later. Do not enable a managed identity on the Automation account: its
   identity would replace the VM identities for Hybrid Worker jobs.
2. Connect with the Portal's Bastion SSH client or open a native tunnel using
   the deployment's `hybridAutomation.bastionName` and `vmId`. Transfer files
   over that tunnel with your approved SSH/SCP client and verify the host key:

   ```powershell
   az network bastion tunnel --name $bastionName --resource-group $resourceGroup --target-resource-id $vmId --resource-port 22 --port 50022
   ```

3. Use your approved mirror or transfer verified packages over Bastion to
   install .NET 10 Runtime and PowerShell 7.6 at `/usr/bin/pwsh`. For the
   default Runbook runtime, set `powershell_7_6_path="/usr/bin/pwsh"` in
   `/etc/environment`. If you selected another Runbook runtime, install its
   matching PowerShell side by side and point `powershell_7_4_path` or
   `powershell_7_2_path` to that binary; the local worker script still uses
   `/usr/bin/pwsh` (7.5 or later). Restart the VM after changing the runtime
   path. Keep `flock` and the Hybrid Worker extension's OS dependencies.
   The VM has no unrestricted package-download path. Preserve the Azure VM
   Agent's platform connectivity and allow only approved additional HTTPS FQDNs.
4. On the Ubuntu VM, identify the provisioned scratch disk at LUN 0 (typically
   `/dev/disk/azure/scsi1/lun0`). Initialize it only after confirming it is the
   new empty scratch disk. Mount the filesystem at `/var/lib/spe-backup`,
   persist the mount by UUID, and keep it worker-only. Build the portable
   publish directory on your build host, then copy it and the three worker
   scripts to the VM over Bastion:

   ```powershell
   dotnet publish .\src\SpeBackup\SpeBackup.csproj -c Release -p:UseAppHost=false -o .\artifacts\spe-backup
   ```

   Copy [Install-SpeHybridWorker.sh](../scripts/Install-SpeHybridWorker.sh),
   [Invoke-SpeHybridWorker.ps1](../scripts/Invoke-SpeHybridWorker.ps1), and
   [Invoke-SpeBackup.ps1](../scripts/Invoke-SpeBackup.ps1) into the same staged
   directory. From it, while no jobs are running:

   ```bash
   sudo bash Install-SpeHybridWorker.sh ./spe-backup ./worker.local.json
   ```

   Create `worker.local.json` outside Git. Set `backup.environment` and
   `restore.environment` to the corresponding `workers[].environment` ARM
   outputs, including `SPE_LOG_CONTAINER`. When upgrading an existing worker,
   add that value to both roles and reinstall the CLI and worker scripts.
   Add `SPE_TENANT_ID` and that role's `SPE_*_CLIENT_ID` and
   `SPE_*_SECRET_NAME` from the [CLI setup](../README.md#operator-setup).
   Set `backup.containers` to an array of existing source container IDs, and
   optionally `backup.captureAccess` to `true`. The installer copies the
   configuration to `/etc/spe-backup/worker.json` with restricted access.
   It contains secret **names**, not secret values.
5. From a private authorized client, populate each Key Vault with only its
   assigned existing SPE app secret. Normal service origins must still be
   configured; private DNS handles the routing. Each managed identity can read
   only its assigned vault and Blob scopes. **On this one VM both identities
   are available to host processes**. Limit VM administration and Automation
   job/runbook authoring to trusted operators; a job on this machine is not a
   separate security boundary. Do not enable local Automation authentication
   or add a public webhook.

The Serilog sink uploads each run event as a new block blob in `spe-logs`. It
does not check for existing blobs or create the container at runtime. Both
worker identities can create log blobs but cannot read, overwrite, or delete
them. Authorized operators need separate Blob Data Reader access to inspect
the logs. These are CLI run records, separate from restore audits and optional
Log Analytics diagnostic settings. The archive immutability policy does not
apply to the log container.

The installer creates `/var/lib/spe-backup/logs` on the worker's mounted data
disk with worker-only permissions. Each CLI command writes a local Serilog
file there before attempting Blob upload, so a failed upload leaves the local
copy available. Monitor disk space and apply your approved log retention
policy to that directory. The tool does not automatically retry uploads from
previous runs.

## 3. Publish and start the runbooks

The foundation creates unpopulated PowerShell Runbooks. From a trusted operator
shell with the Azure CLI signed into the selected cloud, publish the
[PowerShell launcher](./runbooks/hybrid-launcher.ps1) using the returned
`hybridAutomation.accountId`. The publisher sends the content to Azure
Resource Manager, not to a public staging URL.

```powershell
.\scripts\Publish-SpeRunbooks.ps1 -AutomationAccountId $accountId -Cloud china
```

In the portal, start `spe-backup-hourly` on Hybrid Worker group `spe-linux`
with the Runbook parameter `Mode` set to `probe`. This checks the worker install
and its Blob read path without touching SPE. Then run a backup with `Mode` empty
against a test container and inspect the checkpoint before enabling schedules.

If the earlier Python Runbooks were already deployed, pause their schedules
and drain running jobs before switching languages. If Azure refuses to update
their type in place, unlink the schedules and remove the old Runbook
definitions in the approved maintenance window, then deploy, publish, and
re-link. The publisher does not delete or replace non-PowerShell Runbooks.

Deploy [schedules.bicep](./schedules.bicep) **after** publication and the test
backup. Use distinct UTC start times at least five minutes in the future.
Set the monthly start on the first day of a month. Use what-if before applying:

```powershell
$scheduleParams = @(
    "automationAccountName=$automationAccountName",
    "hourlyStartUtc=$hourlyStartUtc",
    "dailyStartUtc=$dailyStartUtc",
    "monthlyStartUtc=$monthlyStartUtc"
)
az deployment group what-if --resource-group $resourceGroup --template-file .\infra\schedules.bicep --parameters @scheduleParams
az deployment group create --resource-group $resourceGroup --mode Incremental --template-file .\infra\schedules.bicep --parameters @scheduleParams
```

Scheduled jobs explicitly set `runOn: spe-linux`; none runs in the cloud
sandbox. Hourly backs up, daily creates and verifies a full manifest, and
monthly seals the last committed checkpoint from the **previous** UTC month.
If jobs overlap, the new job fails with a lock error instead of starting
concurrently. Stagger the schedules and investigate overlap before retrying.
Omitting the schedule template from later deployments does not disable
existing schedules; pause them in Automation for maintenance.

### Manual restore

On the VM, install `/etc/spe-backup/restore.json` as root with the same group
read permissions as `worker.json`. It must have `source`, `target`, and
exactly one of `checkpoint`, `month`, or `at`. Optional fields are `path`,
`into`, and `conflict`. Only keep the active restore request on the worker.
Start `spe-restore` on `spe-linux` with `Mode` empty to preview. After
reviewing the preview, start it again with `Mode` set to exactly `apply` to
write. No schedule ever links the restore runbook.

## Protect the archive

Storage public access and shared-key authorization are disabled. The account
has versioning and 30-day Blob/container soft delete. The archive's Azure
time-based immutability policy is created **unlocked**. Verify retention and
privileged operations in a test deployment before an authorized operator
[locks the policy](https://learn.microsoft.com/azure/storage/blobs/immutable-policy-configure-container-scope).
Locking cannot be undone. After locking, redeploy incrementally with
`configureArchivePolicy = false`; Azure does not allow updating a locked
policy through the create-or-update resource. The mutable state container is
not covered by this policy. Do not configure automatic deletion of deduplicated content based
only on age: new checkpoints can reference older blobs. See the [retention
requirements](../README.md#retention-and-immutability).

### Read-access geo-redundancy

Set `enableBlobRaGrs = true` in the local parameter file to replicate state,
archive, and run logs to the Azure-paired secondary region. Confirm regional SKU
availability, data residency, and replication costs before enabling it.
The secondary endpoint is read-only and reuses the cloud's private Blob DNS
zone; the backup tool still uses the primary endpoint and does not
automatically fail over. For an existing account, review
[redundancy conversion restrictions](https://learn.microsoft.com/azure/storage/common/redundancy-migration)
before switching SKUs. Turning the flag off in incremental mode does not delete
a previously deployed secondary private endpoint; remove it separately if no
longer needed.

References: [China Hybrid Worker](https://docs.azure.cn/en-us/automation/extension-based-hybrid-runbook-worker-install),
[Automation Private Link](https://learn.microsoft.com/azure/automation/how-to/private-link-security),
[Bastion tunneling](https://docs.azure.cn/en-us/bastion/native-client), and
[China private DNS mappings](https://docs.azure.cn/en-us/private-link/private-endpoint-dns).
