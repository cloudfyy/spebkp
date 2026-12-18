#!/usr/bin/env bash
set +x
set -euo pipefail
umask 077

fail() { echo "$*" >&2; exit 1; }

if [[ $# -lt 1 || $# -gt 2 ]]; then
    echo "Usage (as the Hybrid Worker user): List-SpeContainerFiles.sh <worker-config-json> [container-id]" >&2
    exit 2
fi

command -v az >/dev/null || fail "Install Azure CLI before listing SPE files."
command -v pwsh >/dev/null || fail "Install PowerShell 7.5+ to read the Worker configuration and Graph responses."

settings=$(SPE_LIST_CONFIG=$1 SPE_LIST_CONTAINER=${2-} pwsh -NoLogo -NoProfile -NonInteractive -Command '
    $ErrorActionPreference = "Stop"
    $config = Get-Content -Raw -LiteralPath $env:SPE_LIST_CONFIG | ConvertFrom-Json -AsHashtable
    $backup = $config.backup
    $settings = $backup.environment
    if ($settings -isnot [Collections.IDictionary] -or $settings.Contains("SPE_BACKUP_SECRET_NAME")) {
        throw "The Worker backup role must use a certificate, not a Key Vault secret."
    }

    $container = $env:SPE_LIST_CONTAINER
    if ([string]::IsNullOrEmpty($container)) {
        if (@($backup.containers).Count -ne 1) { throw "Specify the source SPE container ID explicitly." }
        $container = $backup.containers[0]
    }
    $thumbprint = if ($settings.Contains("SPE_BACKUP_CERTIFICATE_THUMBPRINT")) {
        $settings.SPE_BACKUP_CERTIFICATE_THUMBPRINT
    } else { "-" }
    foreach ($value in @($settings.SPE_CLOUD, $settings.SPE_TENANT_ID, $settings.SPE_BACKUP_CLIENT_ID,
        $settings.SPE_BACKUP_CERTIFICATE_PATH, $container, $thumbprint)) {
        if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value) -or $value -match "[\x00-\x1f\x7f]") {
            throw "A required SPE inventory setting is missing or invalid."
        }
        $value.Trim()
    }
') || fail "Could not read the backup certificate configuration."
mapfile -t values <<< "$settings"
[[ ${#values[@]} -eq 6 ]] || fail "Unexpected Worker backup configuration."

case "${values[0]}" in
    china) cloud=AzureChinaCloud; graph=https://microsoftgraph.chinacloudapi.cn ;;
    global) cloud=AzureCloud; graph=https://graph.microsoft.com ;;
    *) fail "SPE_CLOUD must be china or global." ;;
esac
tenant=${values[1]}
app=${values[2]}
pem=${values[3]}
container=${values[4]}
thumbprint=${values[5]}
guid='^[[:xdigit:]]{8}(-[[:xdigit:]]{4}){3}-[[:xdigit:]]{12}$'
[[ $tenant =~ $guid && $app =~ $guid ]] || fail "The SPE tenant and backup application IDs must be GUIDs."
[[ $container =~ ^b\![a-zA-Z0-9_-]+$ ]] || fail "Expected a valid source SPE container ID."
[[ $pem == /*.pem && -f $pem && -r $pem && $(realpath -e -- "$pem") == "$pem" ]] ||
    fail "Run as the Hybrid Worker user with read access to the installed, non-symlinked PEM."
if [[ $thumbprint != - ]]; then
    expected=$(printf '%s' "$thumbprint" | tr -d '[:space:]:')
    [[ $expected =~ ^[[:xdigit:]]{40}$ ]] || fail "The configured backup certificate thumbprint must be SHA-1."
    fingerprint=$(openssl x509 -in "$pem" -noout -fingerprint -sha1) || fail "Could not read the public certificate in the Worker PEM."
    actual=$(printf '%s' "${fingerprint#*=}" | tr -d ':')
    [[ ${actual^^} == "${expected^^}" ]] || fail "The Worker PEM does not match the configured backup certificate thumbprint."
fi

profile=$(realpath -e -- "$(mktemp -d /tmp/spe-inventory-az.XXXXXXXX)")
trap 'rm -rf -- "$profile"' EXIT
export AZURE_CONFIG_DIR=$profile AZURE_CORE_COLLECT_TELEMETRY=no
az cloud set --name "$cloud" --only-show-errors --output none
az login --service-principal --tenant "$tenant" --username "$app" --certificate "$pem" \
    --skip-subscription-discovery --only-show-errors --output none

drive="$graph/v1.0/drives/${container/\!/%21}"
fields='id,name,size,createdDateTime,lastModifiedDateTime,eTag,cTag,file,folder,package'
urls=("$drive/root/children?\$select=$fields")
paths=('')
declare -A visited=()
count=0
for ((index = 0; index < ${#urls[@]}; index++)); do
    url=${urls[index]}
    while [[ -n $url ]]; do
        [[ $url == "$graph/v1.0/drives/"* ]] || fail "Graph returned a continuation outside the configured cloud."
        [[ -z ${visited[$url]+seen} ]] || fail "Graph repeated a folder page. The inventory is incomplete."
        visited["$url"]=1
        page=$(az rest --method get --url "$url" --resource "$graph/" --only-show-errors --output json) ||
            fail "Graph failed to list SPE files. The inventory is incomplete."
        rows=$(printf '%s' "$page" | SPE_LIST_PARENT=${paths[index]} pwsh -NoLogo -NoProfile -NonInteractive -Command '
            $ErrorActionPreference = "Stop"
            $page = [Console]::In.ReadToEnd() | ConvertFrom-Json -AsHashtable -DateKind String
            if ($page.value -isnot [array]) { throw "Graph did not return a drive item collection." }
            if ($page.Contains("@odata.nextLink")) {
                $next = $page["@odata.nextLink"]
                if ($next -isnot [string] -or !$next -or $next -match "[\x00-\x20\x7f]") {
                    throw "Graph returned an invalid continuation link."
                }
                "next`t$next"
            }
            foreach ($item in $page.value) {
                if ($item.name -isnot [string] -or [string]::IsNullOrWhiteSpace($item.name) -or
                    $item.name -match "[\x00-\x1f\x7f/\\]") { throw "Graph returned an invalid drive item name." }
                $path = if ($env:SPE_LIST_PARENT) { "$($env:SPE_LIST_PARENT)/$($item.name)" } else { $item.name }
                if ($null -ne $item.folder -or $null -ne $item.package) {
                    if ($item.id -isnot [string] -or !$item.id) { throw "Graph returned an invalid folder ID." }
                    "folder`t$([uri]::EscapeDataString($item.id))`t$path"
                } elseif ($null -ne $item.file) {
                    $record = [ordered]@{
                        path = $path; name = $item.name; size = $item.size
                        createdAt = $item.createdDateTime; modifiedAt = $item.lastModifiedDateTime
                        mimeType = $item.file.mimeType; eTag = $item.eTag; cTag = $item.cTag
                    } | ConvertTo-Json -Compress
                    "file`t$record"
                }
            }
        ') || fail "Could not parse a Graph page. The inventory is incomplete."
        url=
        while IFS=$'\t' read -r kind value parent; do
            case "$kind" in
                next) url=$value ;;
                folder) urls+=("$drive/items/$value/children?\$select=$fields"); paths+=("$parent") ;;
                file) printf '%s\n' "$value"; ((++count)) ;;
                '') ;;
                *) fail "Unexpected Graph page record. The inventory is incomplete." ;;
            esac
        done <<< "$rows"
    done
done
printf 'Listed %s live SPE file(s).\n' "$count" >&2
