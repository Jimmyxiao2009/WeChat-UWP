# Activate the registered developer package with a diagnostic argument only.
param([switch]$Chat, [switch]$Moments, [switch]$Stickers, [switch]$Background)
$ErrorActionPreference = 'Stop'
if ($Moments -and !$Chat) {throw 'Use -Chat -Moments to explicitly read the timeline and one eligible post'}
if ($Stickers -and !$Chat) {throw 'Use -Chat -Stickers to explicitly check sticker lists and sample media'}
if ($Background -and !$Chat) {throw 'Use -Chat -Background for a read-only sync with an in-memory background checkpoint'}
$package = Get-AppxPackage -Name 'WeChat.Dev'
if (!$package -or $package.Publisher -ne 'CN=WeChatDev') { throw 'Missing WeChat.Dev developer package' }
$family = $package.PackageFamilyName
$file = if ($Chat) { 'TempState\chat-check.txt' } else { 'LocalState\network-check.txt' }
if ($Chat -and !$package.IsDevelopmentMode) { throw 'Chat diagnostics require a registered development package' }
$report = Join-Path $env:LOCALAPPDATA "Packages\$family\$file"
if (-not ('WeChatAppLauncher' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
[ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IApplicationActivationManager
{
    [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId,
        [MarshalAs(UnmanagedType.LPWStr)] string args, uint options, out uint processId);
}
public static class WeChatAppLauncher
{
    public static uint Check(string appId, bool chat, bool moments, bool stickers, bool background)
    {
        var cls = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"));
        var manager = (IApplicationActivationManager)Activator.CreateInstance(cls);
        uint processId;
        string command = chat ? (moments ? "check-chat-moments" : "check-chat") : "check-network";
        if (stickers) command += "-stickers";
        if (background) command += "-background";
        Marshal.ThrowExceptionForHR(manager.ActivateApplication(appId, command, 0, out processId));
        return processId;
    }
}
'@
}
$start = [DateTime]::UtcNow
$appProcess = [WeChatAppLauncher]::Check("$family!App", $Chat.IsPresent, $Moments.IsPresent, $Stickers.IsPresent, $Background.IsPresent)
Write-Output "Network check in $family (PID $appProcess)"
do {
    Start-Sleep -Milliseconds 250
    if ((Test-Path -LiteralPath $report) -and (Get-Item -LiteralPath $report).LastWriteTimeUtc -ge $start) {
        $lines = @(Get-Content -LiteralPath $report -Encoding UTF8)
        if ($Chat -and $lines[-1] -eq "complete") {
            $lines
            if ($lines -notcontains "sync=ok") { throw "Chat synchronization unconfirmed" }
            if ($Moments -and ($lines -notcontains "moment-timeline=ok" -or $lines -notcontains "moment-detail=ok")) {
                throw "Moments timeline or detail unconfirmed"
            }
            if ($Background -and $lines -notcontains "background-read=ok") { throw "Background read unconfirmed" }
            if ($Stickers -and ($lines -notcontains "saved-list=ok" -or $lines -notcontains "pack-list=ok" -or
                $lines -notcontains "pack-store=ok")) { throw "Sticker lists unconfirmed" }
            return
        }
        if (!$Chat -and $lines.Count -ge 3) {
            $lines
            if ($lines -match ' ERROR ') { throw 'Network check failed' }
            return
        }
    }
} while ([DateTime]::UtcNow -lt $start.AddSeconds(210))
throw 'No fresh report from the developer package'
