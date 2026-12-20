# SPE 证书备份：配置到验证

这份手册以 **Azure 中国区、Windows 管理 PC、Ubuntu x64 Hybrid Worker** 为例。先用获准的测试 SPE 容器验证备份，再启用计划任务。本文配置备份角色，并提供可选的 Seed 测试数据步骤；还原应使用独立的应用、证书与 Worker 配置。

| 在哪里 | 做什么 |
|---|---|
| Windows PC | 准备或读取 Azure 部署输出、发布 Linux 程序、生成本地配置、通过 Bastion 上传、发布 Runbook |
| Worker VM | 安装运行时、生成证书、挂载数据盘、安装程序、运行探测和验证 |
| SPE 租户 / Azure 门户 | 上传公钥证书、完成 Graph 同意与 SPE 授权、启动 Hybrid Worker 作业 |

Azure 资源所在的**订阅租户**与 SPE 容器所在的**消费租户**可以不同，但应使用匹配的 Azure 云。前者用于 Azure CLI 部署和 Blob 权限，后者用于备份应用的 Graph 证书认证。所有实际 ID、连接信息、参数和证书都不要提交到 Git。

## 1. Windows PC：确认基础部署

本机需要 PowerShell 7.5+、Azure CLI、.NET 10 SDK 和 OpenSSH。以下 PowerShell 命令从仓库根目录执行。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
az cloud set --name AzureChinaCloud
$azureTenant = [guid](Read-Host 'Azure 部署租户 ID')
$subscription = [guid](Read-Host '备份资源所在订阅 ID')
$resourceGroup = Read-Host '备份资源组名称'
$deployment = Read-Host '基础部署名称'
az login --tenant "$azureTenant" --output none
az account set --subscription "$subscription"
```

**新环境**先按 [Azure 基础部署](../README.md#azure-foundation)准备 SSH 公钥、现有 Automation Account 和私有 `.bicepparam`。用实际获准的浏览器/代理公网出口 CIDR 替换 Bastion 示例地址，先审查 `what-if`，再做增量部署。部署时使用上面选定的部署名称。Blob 和 Key Vault 保持私有，不给 Worker 配公网 IP。

**已有环境**不用为了配置应用或证书重新部署。读取已成功的 ARM 部署输出，保留在当前 PowerShell 会话里：

```powershell
$outputs = az deployment group show --resource-group $resourceGroup --name $deployment `
    --query properties.outputs --output json | ConvertFrom-Json -AsHashtable
$hybrid = $outputs.hybridAutomation.value
```

## 2. Windows PC 和 VM：开启 Bastion 隧道并准备运行时

从刚才读取的 `$hybrid` 记录 `bastionName` 和 `vmId`。在**另一个本机 PowerShell 窗口**填入同一个资源组与这两个输出值，开启隧道并保持窗口打开：

```powershell
$resourceGroup = Read-Host 'Bastion 所在资源组'
$bastionName = Read-Host '部署输出的 Bastion 名称'
$vmId = Read-Host '部署输出的 Worker VM 完整资源 ID'
az network bastion tunnel --resource-group $resourceGroup --name $bastionName `
    --target-resource-id $vmId --resource-port 22 --port 50022
```

在 VM 的 Bastion SSH 终端建立私有暂存目录。登录账号是部署配置中的本地用户（默认 `speadmin`），使用对应 SSH 私钥：

```bash
mkdir -m 700 "$HOME/spe-worker-staging"
cd "$HOME/spe-worker-staging"
```

以下本机上传命令使用同一个暂存目录。如果 SSH 用户名或私钥路径不是默认值，替换 `$remote` 和 `$key`。首次连接核对 VM 的 SSH 主机指纹，不关闭校验。

```powershell
New-Item -ItemType Directory -Path .\artifacts -Force | Out-Null
$key = Join-Path $HOME '.ssh\spe-worker-rsa'
$remote = 'speadmin@127.0.0.1:~/spe-worker-staging/'
```

VM 需要 **.NET 10 Runtime**（不需要 SDK）和默认 Runbook 所用的 **PowerShell 7.6**。若已安装，可直接用 `dotnet --list-runtimes` 和 `/usr/bin/pwsh --version` 检查并跳过安装。

在出站受限的 VM 上，优先使用[离线依赖安装器](../infra/scripts/Install-SpeWorkerPrerequisites.sh)。在 PC 从 [微软 .NET 10 下载页](https://dotnet.microsoft.com/download/dotnet/10.0)和 [PowerShell Releases](https://github.com/PowerShell/PowerShell/releases)取得 Linux x64 归档，**先核对发布者校验和**。将已验证的两个归档放入 `artifacts\worker-prerequisites`，命名为 `dotnet-runtime-linux-x64.tar.gz` 和 `powershell-linux-x64.tar.gz`，再生成传输校验文件：

```powershell
$bundle = (Resolve-Path .\artifacts\worker-prerequisites).Path
$checksums = foreach ($name in 'dotnet-runtime-linux-x64.tar.gz', 'powershell-linux-x64.tar.gz') {
    $hash = (Get-FileHash -LiteralPath (Join-Path $bundle $name) -Algorithm SHA512).Hash
    "$($hash.ToLowerInvariant())  $name"
}
[IO.File]::WriteAllText((Join-Path $bundle 'SHA512SUMS'), ($checksums -join "`n") + "`n", [Text.Encoding]::ASCII)
scp -P 50022 -i $key -r $bundle .\infra\scripts\Install-SpeWorkerPrerequisites.sh `
    .\scripts\New-SpeWorkerCertificate.sh $remote
```

若运行时已安装，只需传证书生成脚本：

```powershell
scp -P 50022 -i $key .\scripts\New-SpeWorkerCertificate.sh $remote
```

首次安装运行时，回到 VM：

```bash
sudo bash ./Install-SpeWorkerPrerequisites.sh ./worker-prerequisites
dotnet --list-runtimes
/usr/bin/pwsh --version
```

确认显示 `Microsoft.NETCore.App 10.0.x` 和 `PowerShell 7.6.x`。安装器增加了 `powershell_7_6_path` 时，请在批准的维护窗口重启 VM，再运行 Azure Automation 作业；本地命令可先验证。Azure CLI 在 VM 上**不是备份运行依赖**，只在要手工查看 Blob 时安装。

## 3. VM 和 SPE 租户：生成并登记证书

按[应用配置步骤](configuration.md#configure-the-backup-and-restore-apps)准备备份应用：记录 **Application (client) ID** 与 SPE 消费租户 ID，由授权管理员同意 Graph 应用权限 `FileStorageContainer.Selected`，并给备份应用授予目标 SPE 容器类型所需的 `readContent` 等最小权限。使用证书时跳过为备份应用创建客户端密钥的步骤。

在 VM 的暂存目录生成证书并记下脚本输出的 PEM 绝对路径：

```bash
sudo bash ./New-SpeWorkerCertificate.sh backup
read -r -p '粘贴生成脚本输出的公开 .cer 路径: ' public_cer
sudo openssl x509 -inform DER -in "$public_cer" -outform DER > ./spe-backup.cer
```

**PEM 含私钥，只在 VM 上安装并由 Worker 读取。** 不要复制到 PC 或发布目录。在 PC 主窗口只下载公开的 `.cer` 到 Git 忽略的 `artifacts` 目录：

```powershell
$publicCer = '.\artifacts\spe-backup.cer'
if (Test-Path -LiteralPath $publicCer) { throw '公钥文件已存在，请选择另一个保存路径。' }
scp -P 50022 -i $key 'speadmin@127.0.0.1:~/spe-worker-staging/spe-backup.cer' $publicCer
certutil.exe -hashfile $publicCer SHA1
```

由 SPE 租户管理员将该 `.cer` 上传到**备份应用注册 → 证书和机密 → 证书**。核对 Entra 的 SHA-1 Thumbprint；它与生成脚本显示的 SHA-256 指纹不同。上传证书不会授予 Graph 同意或 SPE 容器权限。

## 4. Windows PC：生成私有配置、发布并上传

[配置生成脚本](../scripts/New-SpeBackupWorkerConfig.ps1)把部署输出中的备份托管身份、Blob 端点与容器名合并到证书配置，并从 `.cer` 计算指纹。它只生成备份配置，不读取 PEM、不会登录租户、不会覆盖现有文件。

```powershell
$speTenant = [guid](Read-Host 'SPE 消费租户 ID')
$backupApp = [guid](Read-Host '备份应用的 Application (client) ID')
$sourceContainer = Read-Host '获准测试的源 SPE 容器 ID'
$workerPem = Read-Host 'VM 上的 PEM 绝对路径'
.\scripts\New-SpeBackupWorkerConfig.ps1 -DeploymentOutputs $outputs -SpeTenantId $speTenant `
    -BackupApplicationId $backupApp -ContainerId $sourceContainer `
    -WorkerCertificatePath $workerPem -PublicCertificatePath $publicCer `
    -DataDiskDirectory '/var/lib/spe-backup' -OutputPath .\worker.local.json
```

已有 `worker.local.json` 时，核对并复用，或生成到新的 `.local.json`。**有还原配置的 Worker，请合并新的 `backup` 段，保留 `restore` 段**，再上传最终配置。证书模式不要同时配置该角色的 `SPE_*_SECRET_NAME`。

### 构建并发布 SpeBackup 和 SpeSeed

在 Windows PC 的仓库根目录，用已安装 .NET 10 SDK 的 PowerShell 7 执行。脚本按锁文件还原依赖，构建 Release，再分别发布供 Ubuntu x64 使用的程序。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

dotnet restore .\SpeBackup.slnx --locked-mode
dotnet build .\SpeBackup.slnx -c Release --no-restore -warnaserror

dotnet publish .\src\SpeBackup\SpeBackup.csproj -c Release -r linux-x64 --self-contained false `
    --no-restore -warnaserror -o .\artifacts\spe-backup
dotnet publish .\src\SpeSeed\SpeSeed.csproj -c Release -r linux-x64 --self-contained false `
    --no-restore -warnaserror -o .\artifacts\spe-seed
```

- `.\artifacts\spe-backup`：备份和还原工具 `SpeBackup`。
- `.\artifacts\spe-seed`：测试数据上传和清理工具 `SpeSeed`。

两个发布目录各自包含 `SpeBackup.Core.dll` 和其他依赖。部署时复制对应的整个目录，VM 需要 .NET 10 Runtime。备份 Worker 安装只使用备份包，Seed 按下方步骤单独上传。

### 上传备份 Worker 安装文件

```powershell
$files = @(
    '.\artifacts\spe-backup'
    '.\worker.local.json'
    '.\scripts\Install-SpeHybridWorker.sh'
    '.\scripts\Mount-SpeWorkerDataDisk.sh'
    '.\scripts\Get-SpeWorkerDataDirectory.ps1'
    '.\scripts\Invoke-SpeHybridWorker.ps1'
    '.\scripts\Invoke-SpeBackup.ps1'
    '.\scripts\List-SpeContainerFiles.sh'
)
scp -P 50022 -i $key -r @files $remote
```

只传上述文件，不上传整个仓库、私钥或连接记录。`worker.local.json` 放在私有暂存目录里，不能放进发布子目录。

### 单独上传 Seed 和私有配置（可选）

按 [Seed 配置格式](./configuration.md#use-a-private-seed-configuration) 在 Windows PC 的仓库外保存私有 `seed.local.json`。同一 SPE 租户下可参考 Worker 配置的 Azure 云、SPE 消费租户和数据盘路径，但不要把备份应用、备份证书或备份容器自动当作上传目标。

在文件的 `seed` 段补齐：

- `targetContainer`：获准写入的测试 SPE 容器 ID。
- `columns`：供 Seed 写入的纯文本列内部名称。可以填现有列，也可以用下方的 `create-columns` 命令创建缺失的测试列。
- `environment.SPE_RESTORE_CLIENT_ID` 和 `environment.SPE_RESTORE_CERTIFICATE_PATH`：已授权的测试应用 ID 和 VM 上可由 `hweautomation` 读取的 PEM 绝对路径。测试应用须有读取列定义、上传文件和更新字段的权限。
- `environment.SPE_SCRATCH_DIR` 和 `manifest`：挂载数据盘下的 `<dataDiskDirectory>/scratch/seed` 和该目录中尚不存在的 `.jsonl` 清单。每次上传使用新清单路径。
- `retry`（可选）：配置单个请求的重试次数和等待时间，例如 `"retry": {"maxRetries": 4, "initialDelayMs": 500, "maxDelaySeconds": 300}`。省略时使用示例中的默认值；设 `maxRetries` 为 0 可关闭重试。详见 [Seed 重试配置](./configuration.md#use-a-private-seed-configuration)。

在 Windows PC 复用同一个 Bastion 隧道、`$key` 和 `$remote`，分别上传完整发布目录和私有配置：

```powershell
$seedConfig = Join-Path $env:LOCALAPPDATA 'SpeSeed\seed.local.json'
if (!(Test-Path -LiteralPath $seedConfig -PathType Leaf)) {
    throw '未找到私有 Seed 配置，请检查本机保存路径。'
}
scp -P 50022 -i $key -r '.\artifacts\spe-seed' $seedConfig $remote
```

备份安装器不安装 Seed。Seed 包与私有配置在 VM 暂存目录中分开放置，不把配置或 PEM 放入发布目录，不传输私钥。

## 5. VM：确认暂存盘并安装 Worker

安装前确认 LUN 0 是专用数据盘。以下是只读检查：

```bash
disk=/dev/disk/azure/scsi1/lun0
[[ -b "$disk" ]] || disk=/dev/disk/azure/data/by-lun/0
lsblk -o NAME,TYPE,SIZE,FSTYPE,PTTYPE,MOUNTPOINTS "$disk"
sudo wipefs --no-act "$disk"
```

已有 ext4/XFS 文件系统时**不要再格式化**。只有管理员确认它是**新建、空白、无数据需要保留的专用 LUN 0** 后，才可单独执行 `sudo mkfs.ext4 -L spe-scratch "$disk"`。安装和 Runbook 脚本都不会自动格式化。

```bash
cd "$HOME/spe-worker-staging"
sudo bash ./Install-SpeHybridWorker.sh ./spe-backup ./worker.local.json
findmnt --mountpoint /var/lib/spe-backup
sudo ls -ld /var/lib/spe-backup/scratch /var/lib/spe-backup/logs
```

安装器会按配置挂载已有文件系统，以 UUID 保留开机挂载，然后创建 `hweautomation` 拥有、权限 `700` 的 `scratch` 和 `logs`。不用提前创建它们；未挂载的非空目标目录会被拒绝，避免掩盖原文件。不要为了修权限把整个挂载根改成可写。

### 在 VM 生成并上传 Seed 测试文件（可选）

备份 Worker 安装完成后，在 VM 上执行以下首次安装步骤。它先确认数据盘已挂载，再为 Seed 准备独立的程序目录、私有配置和暂存目录，不会修改备份配置。若 Seed 配置已存在，先核对现有配置，不要覆盖。

```bash
(
  set -euo pipefail
  staging="$HOME/spe-worker-staging"
  seed_group=$(id -gn hweautomation)
  data_dir=$(sudo -u hweautomation /usr/bin/pwsh -NoLogo -NoProfile -NonInteractive \
    -File /opt/spe-backup/Get-SpeWorkerDataDirectory.ps1 \
    -ConfigurationPath /etc/spe-backup/worker.json)
  if sudo test -e /etc/spe-seed/seed.local.json || sudo test -L /etc/spe-seed/seed.local.json; then
    echo 'Seed 配置已存在，未覆盖。' >&2
    exit 1
  fi

  chmod 600 "$staging/seed.local.json"
  sudo install -d -o root -g "$seed_group" -m 0750 /opt/spe-seed /opt/spe-seed/app /etc/spe-seed
  sudo cp -r --no-preserve=mode,ownership -- "$staging/spe-seed/." /opt/spe-seed/app/
  sudo chmod -R u=rwX,go=rX /opt/spe-seed/app
  sudo chmod 0755 /opt/spe-seed/app/SpeSeed
  sudo install -d -o hweautomation -g "$seed_group" -m 0700 "$data_dir/scratch/seed"
  sudo install -o root -g "$seed_group" -m 0640 -- "$staging/seed.local.json" /etc/spe-seed/seed.local.json
)
```

如果测试容器还没有配置中的列，先以 `hweautomation` 运行 `create-columns`。第一条仅离线预览；确认目标和列名后才执行第二条。测试应用须有读取和创建容器列的权限。它只补建缺失的可选单行文本列，不修改已有列或文档，也不上传文件。

```bash
sudo -u hweautomation /opt/spe-seed/app/SpeSeed create-columns --config /etc/spe-seed/seed.local.json
sudo -u hweautomation /opt/spe-seed/app/SpeSeed create-columns --config /etc/spe-seed/seed.local.json --apply
```

再离线预览上传，核对测试容器、列名和清单路径。预览不会连接 SPE，也不会创建清单：

```bash
sudo -u hweautomation /opt/spe-seed/app/SpeSeed --config /etc/spe-seed/seed.local.json
```

确认目标是获准的测试容器后，再显式加 `--apply`。程序会生成并上传 200 个测试文件，最大单文件 1 GiB，并为文件和目录写入选定列：

```bash
sudo -u hweautomation /opt/spe-seed/app/SpeSeed --config /etc/spe-seed/seed.local.json --apply
```

上传时会在标准错误显示目录和文件进度、大文件已确认的分块字节数，以及请求重试的原因和等待时间。文件的标签经读回确认后才计入完成数；最终结果仍以 JSON 输出到标准输出。重试不会重新启动整批上传；请求结果不确定时，保留私有清单并核对容器后再处理。

如果 Graph 拒绝创建分块上传会话，Seed 会在终端的标准错误显示 Graph 错误代码、脱敏错误说明（或无法获取详情的原因）和请求 ID（如有）。清单旁仍会生成私有 `*.upload-error.json`，记录 HTTP 状态、诊断详情和文件大小。不要把诊断文件提交到 Git；分享前先核对日志和终端输出。

上传完成后再执行备份验证。保留私有 JSONL 清单，后续可按[清理步骤](./configuration.md#clean-up-uploaded-test-files)回收本次上传的文件。再次生成时先换一个清单路径，不能覆盖旧清单。

## 6. 本地和远程验证

**先在 VM 上测试 Blob 连接。** 单独复制这条命令，确保最后是 `-Operation Probe`，不要粘上终端提示符：

```bash
sudo -u hweautomation /usr/bin/pwsh -NoLogo -NoProfile -NonInteractive \
  -File /opt/spe-backup/Invoke-SpeHybridWorker.ps1 -Operation Probe
```

首次结果 `{"checkpoints":[],"months":[]}` 正常。它只证明 Worker 能读 Blob，不验证 SPE 登录，也不启动备份。

### 在 VM 上手动备份（不经 Runbook）

Worker 安装完成、Blob 探测通过且备份应用的证书和 SPE 授权就绪后，在 VM 的 Bastion Bash 终端执行。脚本以 `hweautomation` 身份读取 `/etc/spe-backup/worker.json`，使用同一套备份认证，不需要另行 `az login`。先确认 `backup.containers` 只列出获准备份的容器：手动运行会备份其中的**所有容器**。

1. 在当前终端定义下面的函数。它确认数据盘已挂载，并使用与 Runbook 相同的作业锁，避免与正在运行的任务冲突。

   ```bash
   run_spe_worker() (
     set -euo pipefail
     data_dir=$(sudo -u hweautomation /usr/bin/pwsh -NoLogo -NoProfile -NonInteractive \
       -File /opt/spe-backup/Get-SpeWorkerDataDirectory.ps1 \
       -ConfigurationPath /etc/spe-backup/worker.json)
     sudo -u hweautomation /usr/bin/flock -n -E 75 "$data_dir/scratch/worker.lock" \
       /usr/bin/pwsh -NoLogo -NoProfile -NonInteractive \
       -File /opt/spe-backup/Invoke-SpeHybridWorker.ps1 \
       -ExpectedDataDiskDirectory "$data_dir" -Operation "$1"
   )
   ```

2. 立即运行一轮备份，不用等小时计划，也不会创建计划任务。首次备份建立全量基线，后续通常按 Delta 增量备份。成功时每个容器会输出一个 `checkpoint`。

   ```bash
   run_spe_worker Hourly
   ```

   若退出码是 `75`，表示其他 Worker 作业持有锁。等作业结束后再重试，不要删除锁文件。

3. 备份成功后，在同一个终端校验每个容器的最新检查点。查看输出中的 `checkpoint` 和 `verification`，确认校验的是刚才的备份。这一步读取 Blob 归档，不会重新备份或修改 SPE。

   ```bash
   run_spe_worker Verify
   ```

### 通过 Automation Runbook 验证

如需验证 Automation 调用链，在 PC 主窗口发布 Runbook，使用原部署输出的 Automation Account ID。如果设置 SPE 应用时切换了 Azure CLI 的租户，请先恢复步骤 1 的 Azure 部署租户登录：

```powershell
az account set --subscription "$subscription"
.\scripts\Publish-SpeRunbooks.ps1 -AutomationAccountId $hybrid.accountId -Cloud china
```

在 **Automation Account → Runbooks → `spe-backup-hourly` → 启动**，每次选择部署输出中的 **Hybrid Worker 组**（默认 `spe-linux`），不要选择 Azure 沙盒。依次进行：

| `Mode` | 验收点 |
|---|---|
| `probe` | 作业完成，能列出检查点。此步骤验证 Automation 到 Worker 的路径。 |
| 留空 | 先确认 `.cer`、Graph 同意和 SPE 容器类型授权；仅对获准的测试源运行，确认输出新检查点。首次成功备份为全量。 |
| `verify` | 使用同一个 Worker 验证每个配置源的最新检查点、清单和归档内容，检查作业输出中的 `checkpoint` 和 `verification`。不会再启动备份或写 SPE，但会读取归档文件字节并产生日志。 |

## 7. 查看备份与日志，最后启用计划

- **本地日志（VM）**：`sudo ls -lt /var/lib/spe-backup/logs/`。`Probe` 的记录是 `list`，不一定是最近的备份日志。
- **作业输出（Azure 门户）**：打开 Automation 作业的输出和错误页，查看新检查点、验证结果和日志上传警告。
- **远程日志（Blob）**：`spe-logs` 的 `runs/YYYY/MM/DD/` 按 **UTC** 划分。本地和远程记录用 `RunId` 对应。
- **备份数据（Blob）**：`spe-archive` 查 `manifests/`（清单）和 `content/`（正文）；不要用 `runs/` 查归档。正文按 SHA-256 命名，并按内容去重，原始文件名保存在清单里。

如果要在 VM 上用 `az` 查看 Blob，从[微软 Azure CLI 软件源](https://learn.microsoft.com/cli/azure/install-azure-cli-linux?pivots=apt)取得适合 Ubuntu 22.04 amd64 的包。先在 PC 通过签名的 APT 元数据验证包，再经 Bastion 上传。假设上传的包名为 `azure-cli-jammy-amd64.deb`，先在 VM 预览：

```bash
sudo apt-get --simulate --no-download install ./azure-cli-jammy-amd64.deb
```

仅当预览只安装 Azure CLI、不更换其他包时，才运行 `sudo dpkg --install ./azure-cli-jammy-amd64.deb` 和 `az version`。不要为装包打开整个公网。若 Worker 防火墙限制交互登录，**仅在获准时**用 `workerExtraHttpsFqdns` 加 `management.chinacloudapi.cn` 的 HTTPS 出站；这与开启 Blob 公网访问无关。

登录 Azure CLI 的 Entra 账号需要目标容器范围的 **Storage Blob Data Reader**。Linux 用户 `speadmin` 和只写日志的 Worker 托管身份不会因此有读权限。保持私有端点，使用 `--auth-mode login`，不要改用账户密钥：

```bash
az cloud set --name AzureChinaCloud
az login --use-device-code
read -r -p '输入已授权的存储账户名称: ' account
az storage blob list --account-name "$account" --container-name spe-archive \
  --prefix 'manifests/' --auth-mode login --query '[].name' --output tsv
```

需要对照实时 SPE 文件时，在 VM 使用已安装的 [实时文件清单脚本](../scripts/List-SpeContainerFiles.sh)。它通过备份证书递归读取源容器，不下载正文或修改源文件：

```bash
sudo -u hweautomation bash /opt/spe-backup/List-SpeContainerFiles.sh /etc/spe-backup/worker.json
```

完成 **探测成功 → 测试备份有新检查点 → 归档验证通过 → 日志可追踪** 后，再按 [README 的计划部署步骤](../README.md#worker-and-schedules)预览并启用小时、每日和每月任务。

### 本流程用到的脚本

| 位置 | 脚本 | 用途 |
|---|---|---|
| PC | [Initialize-SpeApplication.ps1](../scripts/Initialize-SpeApplication.ps1) | 按需预览、注册应用与配置 SPE 授权；证书流程跳过客户端密钥阶段 |
| PC | [New-SpeBackupWorkerConfig.ps1](../scripts/New-SpeBackupWorkerConfig.ps1) | 从部署输出和公钥证书生成备份配置，不覆盖旧文件 |
| PC | [Publish-SpeRunbooks.ps1](../scripts/Publish-SpeRunbooks.ps1) | 发布 Automation Runbook 入口 |
| VM | [Install-SpeWorkerPrerequisites.sh](../infra/scripts/Install-SpeWorkerPrerequisites.sh) | 校验并离线安装运行时 |
| VM | [New-SpeWorkerCertificate.sh](../scripts/New-SpeWorkerCertificate.sh) | 生成本地 PEM 和可分发的公开 `.cer` |
| VM | [Install-SpeHybridWorker.sh](../scripts/Install-SpeHybridWorker.sh)、[Mount-SpeWorkerDataDisk.sh](../scripts/Mount-SpeWorkerDataDisk.sh) | 安装 Worker 并持久挂载已格式化的数据盘 |
| VM | [Get-SpeWorkerDataDirectory.ps1](../scripts/Get-SpeWorkerDataDirectory.ps1)、[Invoke-SpeHybridWorker.ps1](../scripts/Invoke-SpeHybridWorker.ps1)、[Invoke-SpeBackup.ps1](../scripts/Invoke-SpeBackup.ps1) | 读取 JSON 配置、检查挂载，执行探测、备份或验证 |
| VM（可选） | [List-SpeContainerFiles.sh](../scripts/List-SpeContainerFiles.sh) | 列出实时 SPE 文件和属性 |
