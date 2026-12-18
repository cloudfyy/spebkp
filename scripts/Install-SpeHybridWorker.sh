#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 2 || $EUID -ne 0 ]]; then
    echo "Usage (as root): Install-SpeHybridWorker.sh <published-app-directory> <worker-config-json>" >&2
    exit 2
fi

worker_user=hweautomation
source_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
worker_group=$(id -gn "$worker_user")
publish=$1
config=$2

test -r "$publish/SpeBackup" &&
    test -r "$publish/SpeBackup.dll" &&
    test -r "$publish/SpeBackup.runtimeconfig.json" &&
    test -r "$config" || { echo "Provide the Linux x64 SpeBackup executable, its publish directory, and worker configuration." >&2; exit 1; }
test -x /usr/bin/pwsh && command -v dotnet >/dev/null ||
    { echo "Install PowerShell 7.5+ at /usr/bin/pwsh and the .NET 10 runtime first." >&2; exit 1; }
for helper in Get-SpeWorkerDataDirectory.ps1 Mount-SpeWorkerDataDisk.sh Invoke-SpeBackup.ps1 Invoke-SpeHybridWorker.ps1; do
    test -r "$source_dir/$helper" || { echo "Stage $helper next to the Worker installer." >&2; exit 1; }
done
data_dir=$(/usr/bin/pwsh -NoLogo -NoProfile -NonInteractive \
    -File "$source_dir/Get-SpeWorkerDataDirectory.ps1" -ConfigurationPath "$config" -AllowUnmounted)
if ! /usr/bin/flock -n /run/spe-worker-disk.lock bash "$source_dir/Mount-SpeWorkerDataDisk.sh" "$data_dir"; then
    echo "Worker data disk setup failed. Check the mount helper, disk state, and any concurrent installation." >&2
    exit 1
fi

install -d -o root -g root -m 0755 /opt/spe-backup /opt/spe-backup/app
install -d -o root -g "$worker_group" -m 0750 /etc/spe-backup
install -d -o "$worker_user" -g "$worker_group" -m 0700 "$data_dir/scratch" "$data_dir/logs"
install -o root -g "$worker_group" -m 0640 -- "$config" /etc/spe-backup/worker.json
install -o root -g root -m 0644 -- "$source_dir/Get-SpeWorkerDataDirectory.ps1" \
    "$source_dir/Invoke-SpeBackup.ps1" "$source_dir/Invoke-SpeHybridWorker.ps1" /opt/spe-backup/
if [[ -f "$source_dir/List-SpeContainerFiles.sh" ]]; then
    install -o root -g root -m 0755 -- "$source_dir/List-SpeContainerFiles.sh" /opt/spe-backup/
fi
cp -r --no-preserve=mode,ownership -- "$publish/." /opt/spe-backup/app/
chmod -R u=rwX,go=rX /opt/spe-backup/app
chmod 0755 /opt/spe-backup/app/SpeBackup
/opt/spe-backup/app/SpeBackup --help >/dev/null
echo "Installed the CLI and worker scripts. Run the Automation probe before linking schedules."
