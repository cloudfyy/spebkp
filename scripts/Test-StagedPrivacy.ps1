#requires -Version 7.5
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$maxBytes = 4MB

function Read-GitBytes([string[]] $GitArguments) {
    $start = [Diagnostics.ProcessStartInfo]::new('git')
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in @('--no-pager', '-c', 'core.fsmonitor=false') + $GitArguments) {
        $start.ArgumentList.Add($arg)
    }

    $process = [Diagnostics.Process]::Start($start)
    $buffer = [IO.MemoryStream]::new()
    try {
        $errors = $process.StandardError.ReadToEndAsync()
        $process.StandardOutput.BaseStream.CopyTo($buffer)
        $process.WaitForExit()
        [void] $errors.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) {
            throw "Privacy check could not read the Git index (exit $($process.ExitCode))."
        }
        return ,($buffer.ToArray())
    } finally {
        $buffer.Dispose()
        $process.Dispose()
    }
}

$privateTerms = @()
if ($null -ne $env:SPE_PRIVACY_DENYLIST_FILE) {
    $repo = $utf8.GetString((Read-GitBytes @('rev-parse', '--show-toplevel'))).TrimEnd("`r", "`n")
    $denylist = $env:SPE_PRIVACY_DENYLIST_FILE
    if (-not [IO.Path]::IsPathFullyQualified($denylist)) {
        throw 'SPE_PRIVACY_DENYLIST_FILE must identify an absolute path outside this repository.'
    }
    $relative = [IO.Path]::GetRelativePath($repo, $denylist)
    if (-not [IO.Path]::IsPathFullyQualified($relative) -and $relative -ne '..' -and
        -not $relative.StartsWith("..$([IO.Path]::DirectorySeparatorChar)", [StringComparison]::Ordinal)) {
        throw 'Keep the private denylist outside the repository.'
    }
    try {
        $privateTerms = @([IO.File]::ReadAllLines($denylist, $utf8) | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    } catch [IO.IOException], [UnauthorizedAccessException], [Text.DecoderFallbackException] {
        throw 'The configured private denylist could not be read as UTF-8.'
    }
}

$credentialPattern = '(?i)-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----|\b(?:AccountKey|SharedAccessKey|SharedAccessSignature|DefaultEndpointsProtocol)\s*=|[?&](?:sig|client_secret|access_token)=|\b(?:github_pat_|gh[pousr]_|xox[baprs]-|sk-proj-)[a-z0-9_-]{16,}|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+|\b(?:AKIA|ASIA)[A-Z0-9]{16}\b'
$literalCredentialPattern = '(?i)\b(?:client[_-]?secret|access[_-]?token|password|account[_-]?key)\b["'']?\s*[:=]\s*["''][a-z0-9._~+\/=-]{18,}["'']'
$blockedPath = '(?i)(?:^|/)\.env(?:\.|$)|\.local(?:\.|$)|^(?:\.azure|artifacts|backup|scratch)/|\.(?:docx?|xlsx?|pdf|csv|pfx|p12|cer|pem|key|zip|jsonl|log)$'
$publicIds = @(
    '4633458b-17de-408a-b874-0445c86b69e6'
    '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1'
    '00000003-0000-0000-c000-000000000000' # Microsoft Graph app ID: https://learn.microsoft.com/graph/permissions-reference
)

function Find-PrivacyIssues([string] $Text) {
    if ($Text -match $credentialPattern -or $Text -match $literalCredentialPattern) { 'credential or signed URL' }
    if ($Text -match '(?i)\b[A-Z]:[\\/]+(?:Users|Documents and Settings)[\\/]+') { 'personal filesystem path' }
    if ($Text -match '\bb![a-zA-Z0-9_-]{20,}') { 'SPE container identifier' }
    foreach ($hit in [regex]::Matches($Text, '(?i)\b[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}\b')) {
        if ($hit.Value -notin $publicIds) { 'non-public UUID'; break }
    }
    foreach ($hit in [regex]::Matches($Text, '(?i)\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b')) {
        if ($hit.Value -notmatch '@(?:[a-z0-9-]+\.)*(?:example\.(?:invalid|com|net|org)|users\.noreply\.github\.com)$') {
            'email address'
            break
        }
    }
    foreach ($hit in [regex]::Matches($Text, '(?i)\b[a-z0-9-]+\.(?:sharepoint\.(?:cn|com)|vault(?:core)?\.azure\.(?:cn|net)|blob\.core\.(?:chinacloudapi\.cn|windows\.net))\b')) {
        if (-not $hit.Value.StartsWith('privatelink.', [StringComparison]::OrdinalIgnoreCase)) { 'tenant service hostname'; break }
    }
    foreach ($term in $privateTerms) {
        if ($Text.Contains($term, [StringComparison]::OrdinalIgnoreCase)) { 'private denylist match'; break }
    }
}

$names = $utf8.GetString((Read-GitBytes @('diff', '--cached', '--name-only', '--no-renames', '--diff-filter=AMT', '-z', '--')))
$staged = $names.Split([char] 0, [StringSplitOptions]::RemoveEmptyEntries)
$blocked = 0
$categories = [Collections.Generic.HashSet[string]]::new()
foreach ($path in $staged) {
    $issues = @(Find-PrivacyIssues $path)
    if ($path -match $blockedPath -or ($path -like '*.bicepparam' -and $path -cne 'infra/main.example.bicepparam') -or
        ($path -like '*.json' -and $path -cne 'global.json' -and [IO.Path]::GetFileName($path) -cne 'packages.lock.json')) {
        $issues += 'private file type or path'
    } else {
        $size = [long] $utf8.GetString((Read-GitBytes @('cat-file', '-s', ":$path"))).Trim()
        if ($size -gt $maxBytes) {
            $issues += 'file exceeds the 4 MiB scan limit'
        } else {
            try {
                $text = $utf8.GetString((Read-GitBytes @('cat-file', 'blob', ":$path")))
                if ($text.Contains([char] 0)) { $issues += 'binary file' }
                else { $issues += @(Find-PrivacyIssues $text) }
            } catch [Text.DecoderFallbackException] {
                $issues += 'file is not UTF-8 text'
            }
        }
    }
    if ($issues.Count) {
        $blocked++
        foreach ($issue in $issues) { [void] $categories.Add($issue) }
    }
}

if ($blocked) {
    $summary = ($categories | Sort-Object) -join ', '
    [Console]::Error.WriteLine("Commit blocked: $blocked staged file(s) need privacy review ($summary). Inspect the index privately, correct the changes, and stage them again.")
    exit 1
}
Write-Output "Privacy check passed for $($staged.Count) staged file(s)."
