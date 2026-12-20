# SharePoint Embedded Backup and Restore

## Build

From the repository root with the .NET 10 SDK, publish the executable for the
Linux x64 Hybrid Worker:

```powershell
dotnet restore .\SpeBackup.slnx --locked-mode
dotnet publish .\src\SpeBackup\SpeBackup.csproj -c Release -r linux-x64 --self-contained false --no-restore -o .\artifacts\spe-backup
```

The output directory contains `SpeBackup` and its dependencies. Deploy the
whole directory; the worker runs `SpeBackup` directly and needs the .NET 10 runtime.

## Deploy

For an end-to-end certificate-based backup setup, see the
[Windows PC and Ubuntu Worker walkthrough](docs/backup-setup-guide.md).

### Azure foundation

You can deploy the foundation after registering the Entra apps, even if
admin consent, SPE container-type grants, or app credentials are still
pending. [main.bicep](infra/main.bicep) creates the Azure resources around an
[existing Automation account](docs/configuration.md#select-the-existing-automation-account),
whose full resource ID is required. The template does not take Entra app IDs
or credentials as parameters. If the foundation is already deployed as
intended, reuse its deployment outputs; creating an Entra app does not
require redeploying Azure resources.

Before deploying, [generate or load the Worker SSH public key](docs/configuration.md#generate-the-worker-ssh-public-key)
in your deployment PowerShell session. Then validate the templates and
prepare a local parameter file using the
[Azure parameters](docs/configuration.md#azure-parameters).
Replace the example Bastion client CIDR and confirm the worker VNet range
does not overlap existing networks.

```powershell
az bicep build --file .\infra\main.bicep --stdout | Out-Null
az bicep build --file .\infra\schedules.bicep --stdout | Out-Null
if (-not (Test-Path -LiteralPath .\infra\main.local.bicepparam)) {
    Copy-Item .\infra\main.example.bicepparam .\infra\main.local.bicepparam
}
```

Set `$tenantId`, `$subscriptionId`, and `$resourceGroup` to the Azure deployment
tenant, approved subscription, and existing resource group. Use the same
cloud as the SPE apps, but use the SPE consuming tenant for the Worker app
authentication when the tenants differ. For Global, change `$cloud` and
`cloud` in the local parameter file to `global`.

```powershell
$cloud = 'china'
$azureCloud = if ($cloud -eq 'china') { 'AzureChinaCloud' } else { 'AzureCloud' }
az cloud set --name $azureCloud
az login --tenant "$tenantId" --output none
az account set --subscription $subscriptionId
$env:SPE_AUTOMATION_ACCOUNT_ID = Read-Host 'Paste the existing Automation account resource ID'
az deployment group what-if --resource-group $resourceGroup --parameters .\infra\main.local.bicepparam
```

After confirming `what-if` shows only the intended changes and does not
create or update the Automation account itself, deploy incrementally:

```powershell
$outputs = az deployment group create --resource-group $resourceGroup --mode Incremental --parameters .\infra\main.local.bicepparam --query properties.outputs --output json |
    ConvertFrom-Json
$hybrid = $outputs.hybridAutomation.value
```

### Worker and schedules

Complete the [backup and restore app setup](docs/configuration.md#configure-the-backup-and-restore-apps):
admin consent, SPE container-type grants, and either
[Worker certificates](docs/configuration.md#authenticate-with-a-worker-certificate)
or credentials in the corresponding private Key Vaults. Use the matching `workers[].environment`
outputs to configure the Worker, then connect through Bastion and follow the
[Hybrid Worker installation steps](docs/configuration.md#install-the-worker).
On the VM, after preparing the disk and staging the published files:

```bash
sudo bash Install-SpeHybridWorker.sh ./spe-backup ./worker.local.json
```

Publish the Runbooks from the deployment shell:

```powershell
.\scripts\Publish-SpeRunbooks.ps1 -AutomationAccountId $hybrid.accountId -Cloud $cloud
```

After the [worker probe and test backup](docs/configuration.md#publish-runbooks-and-schedules)
succeed, set `$hourlyStartUtc`, `$dailyStartUtc`, and `$monthlyStartUtc` as
future UTC timestamps and preview the schedules:

```powershell
$scheduleParams = @(
    "automationAccountName=$($hybrid.accountName)",
    "hybridWorkerGroupName=$($hybrid.groupName)",
    "hourlyStartUtc=$hourlyStartUtc",
    "dailyStartUtc=$dailyStartUtc",
    "monthlyStartUtc=$monthlyStartUtc"
)
az deployment group what-if --resource-group $resourceGroup --template-file .\infra\schedules.bicep --parameters @scheduleParams
```

After reviewing the schedule preview:

```powershell
az deployment group create --resource-group $resourceGroup --mode Incremental --template-file .\infra\schedules.bicep --parameters @scheduleParams
```

[Development guide](docs/development.md) · [Detailed configuration](docs/configuration.md) ·
[Backup and archive format](docs/backup-format.md)

## Generate SPE test data

`SpeSeed` is a separate executable. Both tools use
[SpeBackup.Core](src/SpeBackup.Core/) for Graph authentication, file uploads,
and metadata handling. See
[generate SPE test data](docs/configuration.md#generate-spe-test-data) for
the 200-file plan and existing column requirements. Use a
[private Seed configuration](docs/configuration.md#use-a-private-seed-configuration)
and keep the manifest to
[clean up uploaded test files](docs/configuration.md#clean-up-uploaded-test-files).
