# Publish exactly the two packaged architectures and their SHA-256 file.
param(
    [Parameter(Mandatory=$true)][ValidatePattern('^v[0-9]+\.[0-9]+\.[0-9]+(-preview\.[0-9]+)?$')][string]$Tag,
    [Parameter(Mandatory=$true)][string]$Title
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$repo = 'Jimmyxiao2009/WeChat-UWP'
Push-Location $root
try {
    $status = git status --porcelain
    if ($LASTEXITCODE -ne 0 -or $status) { throw 'Commit release sources before publishing' }
    $head = git rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Missing commit' }
    $remote = gh api "repos/$repo/commits/main" --jq .sha
    if ($LASTEXITCODE -ne 0 -or $remote -ne $head) { throw 'Push the release commit to main first' }
    $version = ([xml](Get-Content 'WeChat\Package.appxmanifest' -Raw)).Package.Identity.Version
    $files = @("WeChat-UWP-$version-ARM.zip", "WeChat-UWP-$version-x86.zip", 'SHA256SUMS.txt')
    $hashes = @{}
    $paths = foreach ($name in $files) {
        $path = Join-Path "$root\dist" $name
        $hashes[$name] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        $path
    }
    $lines = @(Get-Content -LiteralPath $paths[2])
    if ($lines.Count -ne 2) { throw 'Unexpected checksum file' }
    foreach ($name in $files[0..1]) {
        if (($hashes[$name] + '  ' + $name) -notin $lines) { throw "Checksum mismatch for $name" }
    }
    $flags = @('--draft')
    if ($Tag -like '*-preview.*') { $flags += '--prerelease' }
    gh release create $Tag --repo $repo --target $head --title $Title --notes-file RELEASE.md @flags @paths
    if ($LASTEXITCODE -ne 0) { throw 'Release draft creation failed' }
    $draft = gh release view $Tag --repo $repo --json assets,isDraft,targetCommitish | ConvertFrom-Json
    if (!$draft.isDraft -or $draft.targetCommitish -ne $head -or $draft.assets.Count -ne 3) {
        throw 'Unexpected draft or assets'
    }
    foreach ($name in $files) {
        $asset = @($draft.assets | Where-Object { $_.name -eq $name })
        if ($asset.Count -ne 1 -or $asset[0].digest -ne ('sha256:' + $hashes[$name])) {
            throw "Digest mismatch for $name. Draft left unpublished."
        }
    }
    gh release edit $Tag --repo $repo --draft=false
    if ($LASTEXITCODE -ne 0) { throw 'Unable to publish verified draft' }
    gh release view $Tag --repo $repo --json url,isDraft,isPrerelease,tagName
    if ($LASTEXITCODE -ne 0) { throw 'Cannot verify published release' }
}
finally { Pop-Location }
