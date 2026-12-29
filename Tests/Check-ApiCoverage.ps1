# Pass the path to agent-wechat/packages/native-client-rust/crates.
param([Parameter(Mandatory=$true)][string]$Crates)
$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath (Join-Path $Crates 'wechat-protocol\src\account_scoped.rs') -Raw -Encoding UTF8
$doc = Join-Path (Split-Path -Parent $PSScriptRoot) 'docs\API-coverage.md'
$rows = @(Get-Content -LiteralPath $doc -Encoding UTF8 | Where-Object { $_ -match '^\| [^|]+ \| [^|]+ \| .+ \| .+ \|$' })
$declarations = @([regex]::Matches($source,'scoped!\(\s*(?:(?:///[^\n]*\n)\s*)+([a-z_0-9]+)\(') | ForEach-Object { $_.Groups[1].Value })
$listed = @(foreach ($row in $rows) {
    [regex]::Matches($row.Split('|')[3],'\x60([a-z_0-9]+)\x60') | ForEach-Object { $_.Groups[1].Value }
})
if ($declarations.Count -ne ([regex]::Matches($source,'scoped!\(')).Count) { throw 'Review new macro syntax' }
$diff = Compare-Object -ReferenceObject $declarations -DifferenceObject $listed -CaseSensitive
if ($declarations.Count -ne 116 -or $diff -or ($listed | Group-Object | Where-Object Count -gt 1)) {
    $diff | Format-Table
    throw 'Review missing, duplicate or new account methods'
}
$states = @{}
foreach ($row in $rows) {
    $parts = $row.Split('|')
    $count = [regex]::Matches($parts[3], '\x60([a-z_0-9]+)\x60').Count
    if ($count -eq 0) { continue }
    $state = $parts[1].Trim()
    $states[$state] += $count
}
$intro = (Get-Content -LiteralPath $doc -Encoding UTF8 | Select-Object -First 3) -join ' '
foreach ($state in $states.Keys) {
    $n = $states[$state]
    if ($intro -notmatch ("(?<![0-9])" + $n + "\s+\u4e2a\s*" + [regex]::Escape($state))) {
        throw "Summary count mismatch for $state ($n)"
    }
    Write-Output "$state $n"
}
Write-Output "Matched $($listed.Count) unique scoped operations. Check implementation status manually."
