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

Validate the templates and prepare a local parameter file. Set
`$publicKeyPath` to your public SSH key and review the
[Azure parameters](docs/configuration.md#azure-parameters) before deploying.

```powershell
az bicep build --file .\infra\main.bicep --stdout | Out-Null
az bicep build --file .\infra\schedules.bicep --stdout | Out-Null
if (-not (Test-Path -LiteralPath .\infra\main.local.bicepparam)) {
    Copy-Item .\infra\main.example.bicepparam .\infra\main.local.bicepparam
}
$env:SPE_WORKER_SSH_PUBLIC_KEY = (Get-Content -Raw -LiteralPath $publicKeyPath).Trim()
```

Set `$subscriptionId` and `$resourceGroup` to the approved targets. For
Global, change `$cloud` and `cloud` in the local parameter file to `global`.

```powershell
$cloud = 'china'
$azureCloud = if ($cloud -eq 'china') { 'AzureChinaCloud' } else { 'AzureCloud' }
az cloud set --name $azureCloud
az login
az account set --subscription $subscriptionId
az deployment group what-if --resource-group $resourceGroup --parameters .\infra\main.local.bicepparam
```

After reviewing `what-if`, deploy incrementally:

```powershell
$outputs = az deployment group create --resource-group $resourceGroup --mode Incremental --parameters .\infra\main.local.bicepparam --query properties.outputs --output json |
    ConvertFrom-Json
$hybrid = $outputs.hybridAutomation.value
```

Configure the [backup and restore applications](docs/configuration.md#configure-the-backup-and-restore-apps),
then connect through Bastion and follow the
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

[Development guide](docs/development.md) · [Detailed configuration](docs/configuration.md)
