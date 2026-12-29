# Run after building both Release platforms. Only the public certificate is exported.
param([Parameter(Mandatory=$true)][string]$Thumbprint)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Security
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$Thumbprint"
if ($cert.Subject -ne 'CN=WeChatDev' -or !$cert.HasPrivateKey -or $cert.NotAfter -le (Get-Date)) {
    throw 'Invalid test signing certificate'
}
$tool = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10\bin\10.0.15063.0\x64\signtool.exe'
$version = ([xml](Get-Content "$root\WeChat\Package.appxmanifest" -Raw)).Package.Identity.Version
foreach ($arch in 'ARM','x86') {
    $name = "WeChat-for-UWP-$version-$arch"
    $source = "$root\WeChat\AppPackages\WeChat_${version}_${arch}_Test"
    $dir = Join-Path $dist $arch
    $deps = Join-Path $dir Dependencies
    New-Item -ItemType Directory -Path $deps -Force | Out-Null
    $app = Join-Path $dir "$name.appx"
    $original = Get-Item -Path "$source\WeChat_*.appx"
    Copy-Item -LiteralPath $original.FullName -Destination $app
    & $tool sign /fd SHA256 /s My /sha1 $Thumbprint $app
    if ($LASTEXITCODE) { throw 'Signing failed' }
    $archive = [IO.Compression.ZipFile]::OpenRead($app)
    try {
        $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
        $manifest = ([xml]$reader.ReadToEnd()).Package
        $reader.Close()
        if ($manifest.Identity.Name -ne 'WeChat.Dev' -or $manifest.Identity.Publisher -ne $cert.Subject -or
            $manifest.Identity.ProcessorArchitecture -ne $arch -or $manifest.Identity.Version -ne $version -or
            $manifest.Dependencies.TargetDeviceFamily.MinVersion -ne '10.0.10240.0') { throw 'Wrong package manifest' }
        if ($manifest.Capabilities.DeviceCapability.Name -notcontains 'microphone') { throw 'Missing audio recording capability' }
        if ($manifest.Properties.DisplayName -ne 'WeChat for UWP' -or
            $manifest.Applications.Application.VisualElements.DisplayName -ne 'WeChat for UWP') { throw 'Wrong app display name' }
        $task = @($manifest.Applications.Application.Extensions.Extension | Where-Object Category -eq 'windows.backgroundTasks')
        if ($task.Count -ne 1 -or $task[0].EntryPoint -ne 'WeChat.Tasks.SyncTask' -or
            $task[0].BackgroundTasks.Task.Type -notcontains 'timer' -or
            $task[0].BackgroundTasks.Task.Type -notcontains 'systemEvent' -or
            $task[0].BackgroundTasks.Task.Type -contains 'general' -or
            $manifest.Extensions.Extension.InProcessServer.ActivatableClass.ActivatableClassId -notcontains 'WeChat.Tasks.SyncTask') {
            throw 'Missing release sync task or test trigger present'
        }
        foreach ($path in 'Assets/Square71x71Logo.png','Assets/Wide310x150Logo.png','Assets/Square310x310Logo.png','WeChatSilk.dll','ThirdParty/Silk-MIT.txt','ThirdParty/Silk-SDK.txt') {
            $part = $archive.GetEntry($path)
            if (!$part -or $part.Length -le 0) { throw "Missing app component $path" }
        }
        $silk = $archive.GetEntry('WeChatSilk.dll')
        $binary = [IO.MemoryStream]::new()
        $silk.Open().CopyTo($binary)
        $bytes = $binary.ToArray()
        $pe = [BitConverter]::ToInt32($bytes,60)
        $machine = [BitConverter]::ToUInt16($bytes,$pe+4)
        $expected = if ($arch -eq 'arm') { 0x1c4 } else { 0x14c }
        if ($machine -ne $expected) { throw 'Wrong SILK architecture' }
        $sourceDll = Join-Path $root "Native\obj\$arch\WeChatSilk.dll"
        $binary.Position = 0
        if ((Get-FileHash -InputStream $binary).Hash -ne (Get-FileHash -LiteralPath $sourceDll).Hash) {
            throw 'Packaged codec is stale'
        }
        $binary.Dispose()
        if ($archive.Entries.FullName -match '(?i)(^|/)(session|history|stickers|updates)\.bin|TaskProbe|UiChecks|\.cs$|sync\.lock|\.pfx$|\.key$|\.p12$|\.pdb$') {
            throw 'Unexpected private or debugging file'
        }
        $entry = $archive.GetEntry('AppxSignature.p7x')
        $buffer = [IO.MemoryStream]::new()
        $entry.Open().CopyTo($buffer)
        $cms = [Security.Cryptography.Pkcs.SignedCms]::new()
        $cms.Decode($buffer.ToArray()[4..($buffer.Length-1)])
        $cms.CheckSignature($true)
        if ($cms.SignerInfos.Count -ne 1 -or $cms.SignerInfos[0].Certificate.Thumbprint -ne $Thumbprint) {
            throw 'Unexpected signer'
        }
        Write-Output "$arch signature and manifest checked"
    }
    finally { $archive.Dispose() }
    $cer = Join-Path $dir 'WeChatDev.cer'
    [IO.File]::WriteAllBytes($cer, $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    $runtime = @(Get-ChildItem "$source\Dependencies\$arch" -Filter Microsoft*.appx -File)
    if ($runtime.Count -ne 3) { throw 'Unexpected dependency count' }
    foreach ($file in $runtime) { Copy-Item -LiteralPath $file.FullName -Destination $deps }
    Copy-Item "$root\INSTALL.md" $dir
    $zip = Join-Path $dist "$name.zip"
    $files = @(Get-ChildItem -LiteralPath $deps -Recurse -File -Force)
    if ($files.Count -ne 3 -or @($files | Where-Object { $_.Name -notin $runtime.Name }).Count) {
        throw 'Unexpected files in dependency folder'
    }
    Compress-Archive -LiteralPath $app,$cer,$deps,"$dir\INSTALL.md" -DestinationPath $zip -Force
    Get-FileHash $zip -Algorithm SHA256 | Format-List Hash,Path
}
$hashes = foreach ($arch in 'ARM','x86') {
    $base = "WeChat-for-UWP-$version-$arch"
    foreach ($asset in "$dist\$base.zip","$dist\$arch\$base.appx") {
        (Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + (Split-Path -Leaf $asset)
    }
}
Set-Content -LiteralPath "$dist\SHA256SUMS.txt" -Value $hashes -Encoding ASCII
