# Activate the registered developer package with a diagnostic argument only.
$ErrorActionPreference = 'Stop'
$package = Get-AppxPackage -Name 'WeChat.Dev'
if (!$package -or $package.Publisher -ne 'CN=WeChatDev') { throw 'Missing WeChat.Dev developer package' }
$family = $package.PackageFamilyName
$report = Join-Path $env:LOCALAPPDATA "Packages\$family\LocalState\network-check.txt"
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
    public static uint Check(string appId)
    {
        var cls = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"));
        var manager = (IApplicationActivationManager)Activator.CreateInstance(cls);
        uint processId;
        Marshal.ThrowExceptionForHR(manager.ActivateApplication(appId, "check-network", 0, out processId));
        return processId;
    }
}
'@
}
$start = [DateTime]::UtcNow
$appProcess = [WeChatAppLauncher]::Check("$family!App")
Write-Output "Network check in $family (PID $appProcess)"
do {
    Start-Sleep -Milliseconds 250
    if ((Test-Path -LiteralPath $report) -and (Get-Item -LiteralPath $report).LastWriteTimeUtc -ge $start) {
        $lines = @(Get-Content -LiteralPath $report -Encoding UTF8)
        if ($lines.Count -ge 3) {
            $lines
            if ($lines -match ' ERROR ') { throw 'Network check failed' }
            return
        }
    }
} while ([DateTime]::UtcNow -lt $start.AddSeconds(25))
throw 'No fresh report from the developer package'
