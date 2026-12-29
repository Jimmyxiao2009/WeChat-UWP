# Run in Windows PowerShell 5.1 on a developer-mode PC with the UWP runtimes installed.
param(
    [switch]$WaitForTimer,
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [string] $MSBuild = 'C:\BT2017\MSBuild\15.0\Bin\MSBuild.exe'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path $PSScriptRoot ('obj\uwp-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$project = Join-Path $work 'WeChat'
$identity = 'WeChat.LocalTests.' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$makeappx = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin\10.0.15063.0\x64\makeappx.exe'
New-Item -ItemType Directory -Path $project | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'ThirdParty') -Destination $work -Recurse
New-Item -ItemType Directory -Path "$work\Native" | Out-Null
Copy-Item -LiteralPath "$root\Native\bridge.c","$root\Native\Build.ps1" -Destination "$work\Native"
foreach ($component in 'Shared','Tasks') {
    New-Item -ItemType Directory -Path "$work\$component" | Out-Null
    Copy-Item -Path "$root\$component\*.cs","$root\$component\*.csproj" -Destination "$work\$component"
}
foreach ($file in 'Assets','Core','Features','Protocol','Properties','App.xaml','App.xaml.cs','MainPage.xaml','MainPage.xaml.cs','ServerConnection.cs','MediaPreview.cs','Package.appxmanifest','WeChat.csproj') {
    Copy-Item -LiteralPath (Join-Path $root "WeChat\$file") -Destination $project -Recurse
}
# Substitute only the transport inside this isolated background component.
Copy-Item -LiteralPath "$PSScriptRoot\TaskProbe.cs" -Destination "$project\Protocol"
$worker = Join-Path $project 'Protocol\BackgroundSync.cs'
$workCode = Get-Content -LiteralPath $worker -Raw -Encoding UTF8
if (!$workCode.Contains('await session.LoadState();') -or !$workCode.Contains('await Pull(session, token);')) {
    throw 'Background test hook unavailable'
}
$workCode = $workCode.Replace('await session.LoadState();','').Replace('await Pull(session, token);','await Pull(new TaskProbe(), token);')
Set-Content -LiteralPath $worker -Value $workCode -Encoding UTF8
# Exercise the real notification center silently in this dedicated package.
$shell = Join-Path $project 'Protocol\ShellAlerts.cs'
$code = Get-Content -LiteralPath $shell -Raw -Encoding UTF8
if (!$code.Contains('Tag = "messages"')) { throw 'Missing toast hook' }
Set-Content -LiteralPath $shell -Value ($code.Replace('Tag = "messages"', 'SuppressPopup = true, Tag = "messages"')) -Encoding UTF8
if ($WaitForTimer) {
    $entry = Join-Path $work 'Tasks\SyncTask.cs'
    $code = Get-Content -LiteralPath $entry -Raw -Encoding UTF8
    $code = $code.Replace('await BackgroundSync.Run(timeout.Token);', 'await BackgroundSync.Run(timeout.Token); if (taskInstance.Task.Name == BackgroundSync.Timer) await TaskProbe.ReportTimer();')
    Set-Content -LiteralPath $entry -Value $code -Encoding UTF8
}
Copy-Item -LiteralPath "$PSScriptRoot\BackgroundChecks.cs","$PSScriptRoot\OnlineStickerChecks.cs" -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Program.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'UiChecks.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'FeatureChecks.cs') -Destination $project
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ApiChecks.cs') -Destination $project
$manifest = Join-Path $project 'Package.appxmanifest'
$xml = (Get-Content -LiteralPath $manifest -Raw -Encoding UTF8).Replace('Name="WeChat.Dev"', ('Name="' + $identity + '"'))
$xml = $xml.Replace('<Task Type="timer" />', '<Task Type="timer" /><Task Type="general" />')
$xml = $xml.Replace('e2fa74d6-d762-4b06-a90f-c6638cf995a9', [guid]::NewGuid().ToString())
$xml = $xml.Replace('DisplayName="WeChat for UWP"', 'DisplayName="WeChat Local Tests"')
Set-Content -LiteralPath $manifest -Value $xml -Encoding UTF8
$csproj = Join-Path $project 'WeChat.csproj'
$xml = (Get-Content -LiteralPath $csproj -Raw -Encoding UTF8).Replace('<Compile Include="Features\*.cs" />',
    '<Compile Include="Features\*.cs" /><Compile Include="Program.cs" /><Compile Include="BackgroundChecks.cs" /><Compile Include="OnlineStickerChecks.cs" /><Compile Include="UiChecks.cs" /><Compile Include="FeatureChecks.cs" /><Compile Include="ApiChecks.cs" />')
Set-Content -LiteralPath $csproj -Value $xml -Encoding UTF8
# Make buttons invokable in the isolated test process. No desktop automation or
# external service is used. All preview and CDN requests go to in-memory fakes.
$navigation = Join-Path $project 'Features\Navigation.cs'
$buttons = Get-Content -LiteralPath $navigation -Raw -Encoding UTF8
if (!$buttons.Contains("new Button { Content = text,")) { throw 'Missing test button factory' }
Set-Content -LiteralPath $navigation -Value ($buttons.Replace("new Button { Content = text,", "new TestButton { Content = text,").Replace("private Button CommandButton(", "private TestButton CommandButton(")) -Encoding UTF8
# Launch the original App and page, then run the shared suite off the UI thread.
$code = Join-Path $project 'MainPage.xaml.cs'
$source = Get-Content -LiteralPath $code -Raw -Encoding UTF8
if (!$source.Contains("this(new MediaPreview(), new CdnHttp())")) { throw "Missing media factory" }
$source = $source.Replace("this(new MediaPreview(), new CdnHttp())", "this(new MediaPreview(new OfflineMedia()), global::Program.DemoCdn())")
$hook = @'
InitializeComponent();
            Loaded += async (sender, args) =>
            {
                string result;
                try {
                    result = await System.Threading.Tasks.Task.Run(() => global::Program.Run());
                    await CheckWorker();
                    await CheckAlerts();
                    await CheckRoomUI();
                }
                catch (System.Exception e) { result = "FAIL: " + e.ToString(); }
                var file = await Windows.Storage.ApplicationData.Current.LocalFolder.CreateFileAsync(
                    "result.txt", Windows.Storage.CreationCollisionOption.ReplaceExisting);
                await Windows.Storage.FileIO.WriteTextAsync(file, result);
                Windows.UI.Xaml.Application.Current.Exit();
            };
'@
if ($WaitForTimer) { $hook = $hook.Replace('await CheckRoomUI();', 'await CheckRoomUI(); await PrepareTimer();') }
if (-not $source.Contains('InitializeComponent();')) { throw 'MainPage test hook unavailable' }
Set-Content -LiteralPath $code -Value ($source.Replace('InitializeComponent();', $hook)) -Encoding UTF8
& $MSBuild $csproj /restore /t:Build /p:Platform=x86 /p:Configuration=$Configuration /nologo /v:minimal /clp:Summary
if ($LASTEXITCODE -ne 0) { throw 'Test build failed' }
$packages = @(Get-ChildItem -Path "$project\AppPackages\*\WeChat*.appx")
if ($packages.Count -ne 1) { throw 'Expected one test package' }
$layout = Join-Path $work 'layout'
& $makeappx unpack /p $packages[0].FullName /d $layout | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Test package unpack failed' }
$registration = Join-Path $layout 'AppxManifest.xml'
if (([xml](Get-Content -LiteralPath $registration -Raw -Encoding UTF8)).Package.Identity.Name -ne $identity) {
    throw 'Unexpected test package identity'
}
if (Get-AppxPackage -Name $identity) { throw 'Test package identity already in use' }
try {
    Add-AppxPackage -Register $registration
    $app = Get-AppxPackage -Name $identity
    if (!$app -or $app.InstallLocation -ne $layout) { throw 'Test registration failed' }
    $report = Join-Path $env:LOCALAPPDATA "Packages\$($app.PackageFamilyName)\LocalState\result.txt"
    Start-Process -FilePath 'explorer.exe' -ArgumentList "shell:AppsFolder\$($app.PackageFamilyName)!App" -WindowStyle Hidden
    $until = [DateTime]::UtcNow.AddSeconds(110)
    do {
        Start-Sleep -Milliseconds 300
        if ((Test-Path -LiteralPath $report) -and (Get-Item -LiteralPath $report).Length -gt 0) {
            $result = Get-Content -LiteralPath $report -Raw -Encoding UTF8
            if ($result) { break }
        }
    } while ([DateTime]::UtcNow -lt $until)
    if (!$result) { throw "No UWP result from $identity" }
    foreach ($name in 'inbox','room','translation','newpeople','composepost','input','multiline','wrapped','filter','filtered','profile','members','search','jump','cards','file','picture','photo','voice','me','notifications','fold','friend','remark','permissions','album','comment','timeline','saved','packs','packdetail','packstore','managesticker','stickers','sendsticker','historydetail','selectphotos','sortphotos','batcherror','cardpicker','sendcard','contactbubble') {
        $sample = Join-Path (Split-Path -Parent $report) "$name.png"
        if (Test-Path -LiteralPath $sample) { Copy-Item -LiteralPath $sample -Destination "$work\$name.png" }
    }
    $toast = Join-Path (Split-Path -Parent $report) 'toast.txt'
    if (Test-Path -LiteralPath $toast) { Write-Output (Get-Content -LiteralPath $toast -Encoding UTF8) }
    Write-Output "Synthetic previews: $work"
    $result | Set-Content -LiteralPath (Join-Path $PSScriptRoot "obj\Uwp-$Configuration.txt") -Encoding UTF8
    if ($result -notmatch '^PASS: \d+ checks$') { throw $result }
    Write-Output "UWP x86 $Configuration $result"
    if ($WaitForTimer) {
        $report = Join-Path (Split-Path -Parent $report) 'timer.txt'
        Write-Output ("Waiting for a real timer after app exit at " + [DateTime]::UtcNow.ToString('o'))
        $until = [DateTime]::UtcNow.AddMinutes(35)
        do {
            Start-Sleep -Seconds 5
            if ((Test-Path -LiteralPath $report) -and (Get-Item -LiteralPath $report).Length -gt 0) {
                $response = Get-Content -LiteralPath $report -Raw -Encoding UTF8
                if ($response) { break }
            }
        } while ([DateTime]::UtcNow -lt $until)
        if ($response -ne 'PASS') { throw "Timer incomplete: $response" }
        Write-Output ("Timer handoff PASS at " + [DateTime]::UtcNow.ToString('o'))
    }
}
finally {
    $test = Get-AppxPackage -Name $identity
    if ($test -and $test.InstallLocation -eq $layout) {
        Remove-AppxPackage -Package $test.PackageFullName
    }
}
