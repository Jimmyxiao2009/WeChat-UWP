param([Parameter(Mandatory=$true)][ValidateSet('x86','ARM')] [string] $Platform,
      [string] $Toolchain='C:\BT2017\VC\Tools\MSVC\14.16.27023',
      [string] $Sdk='C:\Program Files (x86)\Windows Kits\10', [string] $Version='10.0.15063.0')
$ErrorActionPreference='Stop'
$arch=$Platform.ToLowerInvariant()
$bin=Join-Path $Toolchain "bin\Hostx64\$arch"
$src=Join-Path (Split-Path -Parent $PSScriptRoot) 'ThirdParty\Silk'
$build=Join-Path $PSScriptRoot "obj\$arch"
New-Item -ItemType Directory -Path $build -Force | Out-Null
$code = @((Get-ChildItem "$src\src" -Filter '*.c' -File).FullName) + "$PSScriptRoot\bridge.c"
$manifest = Get-Content "$src\SOURCE.json" -Raw | ConvertFrom-Json
foreach ($file in $manifest.files) {
    if ((Get-FileHash -LiteralPath (Join-Path $src $file.path)).Hash -ne $file.sha256) { throw "Check SILK SDK: $($file.path)" }
}
if ($code.Count -ne 111) { throw 'Unexpected SILK source list' }
Push-Location $build
try {
    $env:PATH="$bin;$Toolchain\bin\Hostx64\x64;$env:PATH"
    $env:INCLUDE="$Toolchain\include;$Sdk\Include\$Version\ucrt;$Sdk\Include\$Version\um;$Sdk\Include\$Version\shared"
    $env:LIB="$Toolchain\lib\$arch\store;$Toolchain\lib\$arch;$Sdk\Lib\$Version\ucrt\$arch;$Sdk\Lib\$Version\um\$arch"
    & "$bin\cl.exe" /nologo /c /O2 /GS /Gy /MD /W1 /MP2 /DWINAPI_FAMILY=WINAPI_FAMILY_APP /D_WIN32_WINNT=0x0A00 /D_CRT_SECURE_NO_WARNINGS "/I$src\interface" "/I$src\src" @code | Where-Object {$_ -notmatch '^[\w.]+\.c$'}
    if ($LASTEXITCODE) { throw 'Failed to compile SILK' }
    $objects = $code | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) + '.obj' }
    & "$bin\link.exe" /nologo /DLL /APPCONTAINER /NXCOMPAT /DYNAMICBASE /OPT:REF /OPT:ICF /OUT:WeChatSilk.dll /SUBSYSTEM:WINDOWS,10.00 @objects WindowsApp.lib
    if ($LASTEXITCODE) { throw 'Failed to link SILK' }
    & "$bin\dumpbin.exe" /exports WeChatSilk.dll | Select-String 'aw_silk'
} finally { Pop-Location }
