#requires -Version 7.5
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path (Split-Path $PSScriptRoot)
$fixture = [IO.Directory]::CreateTempSubdirectory('spe-privacy-test-')
$repo = Join-Path $fixture.FullName 'repo'
$previousDenylist = $env:SPE_PRIVACY_DENYLIST_FILE

function Assert-Hook([bool] $ShouldPass, [string] $Category, [string] $HiddenValue) {
    $PSNativeCommandUseErrorActionPreference = $false
    $result = & git --no-pager -c core.fsmonitor=false -C $repo hook run pre-commit 2>&1 | Out-String
    $exitCode = $LASTEXITCODE
    if ($ShouldPass -ne ($exitCode -eq 0) -or $result -notlike "*$Category*") {
        throw "Unexpected privacy hook result for the $Category case."
    }
    if ($HiddenValue -and $result.Contains($HiddenValue, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Privacy hook output exposed a matched value.'
    }
}

try {
    [void] [IO.Directory]::CreateDirectory((Join-Path $repo '.githooks'))
    [void] [IO.Directory]::CreateDirectory((Join-Path $repo 'scripts'))
    $hook = Join-Path $repo '.githooks' 'pre-commit'
    Copy-Item -LiteralPath (Join-Path $root '.githooks' 'pre-commit') -Destination $hook
    Copy-Item -LiteralPath (Join-Path $root 'scripts' 'Test-StagedPrivacy.ps1') -Destination (Join-Path $repo 'scripts')
    if (-not $IsWindows) { & chmod +x -- $hook }
    & git --no-pager -C $repo init --quiet '--template='
    & git --no-pager -C $repo config --local core.hooksPath .githooks
    $env:SPE_PRIVACY_DENYLIST_FILE = $null

    $path = Join-Path $repo 'sample notes.md'
    $safe = 'Public IDs: Microsoft Graph 00000003-0000-0000-c000-000000000000 and Storage Blob Data Reader 2a2b9908-6ea1-4ae2-8e65-a410df84e7d1.'
    $token = 'gh' + 'p_' + ('x' * 36)
    [IO.File]::WriteAllText($path, $safe)
    & git --no-pager -C $repo add -- 'sample notes.md'
    [IO.File]::WriteAllText($path, $token)
    Assert-Hook $true 'Privacy check passed'

    & git --no-pager -C $repo add -- 'sample notes.md'
    [IO.File]::WriteAllText($path, $safe)
    Assert-Hook $false 'credential or signed URL' $token

    $nonPublicId = [guid]::NewGuid().ToString()
    [IO.File]::WriteAllText($path, $nonPublicId)
    & git --no-pager -C $repo add -- 'sample notes.md'
    Assert-Hook $false 'non-public UUID' $nonPublicId

    $marker = 'Fictional Customer Marker'
    $env:SPE_PRIVACY_DENYLIST_FILE = Join-Path $fixture.FullName 'denylist.txt'
    [IO.File]::WriteAllText($env:SPE_PRIVACY_DENYLIST_FILE, $marker)
    [IO.File]::WriteAllText($path, $marker.ToLowerInvariant())
    & git --no-pager -C $repo add -- 'sample notes.md'
    Assert-Hook $false 'private denylist match' $marker

    [IO.File]::WriteAllText($path, $safe)
    [IO.File]::WriteAllText((Join-Path $repo 'reference.docx'), '')
    & git --no-pager -C $repo add -- 'sample notes.md' 'reference.docx'
    Assert-Hook $false 'private file type or path' 'reference.docx'
    & git --no-pager -C $repo rm --cached --quiet -- 'reference.docx'

    [IO.File]::WriteAllBytes((Join-Path $repo 'binary.dat'), [byte[]] @(0, 1, 2))
    & git --no-pager -C $repo add -- 'binary.dat'
    Assert-Hook $false 'binary file'
    & git --no-pager -C $repo rm --cached --quiet -- 'binary.dat'
    Assert-Hook $true 'Privacy check passed'

    [IO.File]::WriteAllText((Join-Path $repo 'worker.cer'), $safe)
    & git --no-pager -C $repo add -- 'worker.cer'
    Assert-Hook $false 'private file type or path'
    & git --no-pager -C $repo rm --cached --quiet -- 'worker.cer'

    $env:SPE_PRIVACY_DENYLIST_FILE = Join-Path $fixture.FullName 'missing.txt'
    Assert-Hook $false 'configured private denylist could not be read'
    'Privacy hook tests passed.'
} finally {
    $env:SPE_PRIVACY_DENYLIST_FILE = $previousDenylist
    Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
}
