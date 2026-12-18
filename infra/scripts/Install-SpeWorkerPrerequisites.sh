#!/usr/bin/env bash
set -euo pipefail
umask 022

fail() { echo "$*" >&2; exit 1; }

if [[ $# -ne 1 || $EUID -ne 0 ]]; then
    echo "Usage (as root on Ubuntu x64): Install-SpeWorkerPrerequisites.sh <verified-offline-bundle>" >&2
    exit 2
fi

. /etc/os-release
[[ ${ID:-} == ubuntu && $(uname -m) == x86_64 ]] || fail "The Worker prerequisite bundle requires Ubuntu x64."

bundle=$(realpath -e -- "$1") || fail "Provide an existing offline bundle directory."
manifest=$bundle/SHA512SUMS
dotnet_archive=dotnet-runtime-linux-x64.tar.gz
pwsh_archive=powershell-linux-x64.tar.gz
[[ -r $manifest ]] || fail "The offline bundle is missing SHA512SUMS."
for archive in "$dotnet_archive" "$pwsh_archive"; do
    checksum=$(awk -v name="$archive" '$2 == name { print $1 }' "$manifest")
    [[ $checksum =~ ^[[:xdigit:]]{128}$ ]] || fail "Expected one SHA-512 checksum for $archive."
    (cd -- "$bundle" && printf '%s  %s\n' "$checksum" "$archive" | sha512sum --check --status) ||
        fail "Offline bundle checksum verification failed for $archive."
done

dotnet_home=/usr/share/dotnet
dotnet_link=/usr/local/bin/dotnet
pwsh_home=/opt/microsoft/powershell/7
pwsh_link=/usr/bin/pwsh
environment_file=/etc/environment
runtime_entry='powershell_7_6_path="/usr/bin/pwsh"'

check_dotnet() {
    local runtimes
    runtimes=$("$1" --list-runtimes) && grep -Eq '^Microsoft\.NETCore\.App 10\.0\.[0-9]+ ' <<< "$runtimes"
}

check_pwsh() {
    local version
    version=$("$1" -NoLogo -NoProfile -NonInteractive -Command '$PSVersionTable.PSVersion.ToString()') &&
        [[ $version =~ ^7\.6\.[0-9]+$ ]]
}

if dotnet_command=$(command -v dotnet); then
    check_dotnet "$dotnet_command" || fail "An existing dotnet installation does not provide .NET 10. Upgrade it through its approved source."
else
    [[ ! -e $dotnet_home && ! -L $dotnet_home && ! -e $dotnet_link && ! -L $dotnet_link ]] ||
        fail "An existing .NET installation path needs review; it was not overwritten."
fi
if [[ -x $pwsh_link ]]; then
    check_pwsh "$pwsh_link" || fail "An existing PowerShell installation is not 7.6. Select the Worker runtime without replacing it."
else
    [[ ! -e $pwsh_home && ! -L $pwsh_home && ! -e $pwsh_link && ! -L $pwsh_link ]] ||
        fail "An existing PowerShell installation path needs review; it was not overwritten."
fi

[[ -f $environment_file && ! -L $environment_file ]] || fail "Expected a regular /etc/environment file."
configured_runtime=$(awk '/^[[:space:]]*powershell_7_6_path[[:space:]]*=/ { print }' "$environment_file")
case "$configured_runtime" in
    ''|"$runtime_entry"|powershell_7_6_path=/usr/bin/pwsh) ;;
    *) fail "An existing powershell_7_6_path setting needs review; it was not overwritten." ;;
esac

scratch=$(realpath -e -- "$(mktemp -d /tmp/spe-worker-prerequisites.XXXXXXXX)")
trap 'rm -rf -- "$scratch"' EXIT
if [[ -z $dotnet_command ]]; then
    mkdir -- "$scratch/dotnet"
    tar -xzf "$bundle/$dotnet_archive" --no-same-owner -C "$scratch/dotnet"
    check_dotnet "$scratch/dotnet/dotnet" || fail "The offline .NET runtime could not start or is not .NET 10. Check its Ubuntu dependencies."
fi
if [[ ! -x $pwsh_link ]]; then
    mkdir -- "$scratch/powershell"
    tar -xzf "$bundle/$pwsh_archive" --no-same-owner -C "$scratch/powershell"
    chmod 0755 -- "$scratch/powershell/pwsh"
    check_pwsh "$scratch/powershell/pwsh" || fail "The offline PowerShell runtime could not start or is not 7.6. Check its Ubuntu dependencies."
fi

if [[ -z $dotnet_command ]]; then
    mv -T -- "$scratch/dotnet" "$dotnet_home"
    ln -s -- "$dotnet_home/dotnet" "$dotnet_link"
    dotnet_command=$dotnet_link
fi
if [[ ! -x $pwsh_link ]]; then
    mkdir -p -- "${pwsh_home%/*}"
    mv -T -- "$scratch/powershell" "$pwsh_home"
    ln -s -- "$pwsh_home/pwsh" "$pwsh_link"
fi
check_dotnet "$dotnet_command" || fail "The installed .NET 10 runtime did not pass verification."
check_pwsh "$pwsh_link" || fail "The installed PowerShell 7.6 runtime did not pass verification."

if [[ -z $configured_runtime ]]; then
    printf '\n%s\n' "$runtime_entry" >> "$environment_file"
    echo "Added the PowerShell 7.6 Runbook path. Restart the Worker VM at an approved time before running jobs."
fi
echo "Verified .NET 10 Runtime and PowerShell 7.6. No Azure resource or firewall settings were changed."
