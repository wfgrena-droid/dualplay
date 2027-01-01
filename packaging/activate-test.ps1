param(
    [Parameter(Mandatory)][string]$Arguments
)
$ErrorActionPreference = 'Stop'
$package = Get-AppxPackage -Name DualPlay.Desktop
if (!$package) { throw 'DualPlay MSIX is not installed.' }
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class DualPlayActivation {
    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")] sealed class Manager {}
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D")]
    interface IManager {
        uint ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string app,
            [MarshalAs(UnmanagedType.LPWStr)] string args, uint options, out uint pid);
    }
    public static uint Activate(string app, string args) {
        uint pid;
        var activation = (IManager)(object)new Manager();
        activation.ActivateApplication(app, args, 0, out pid);
        return pid;
    }
}
"@
[DualPlayActivation]::Activate(($package.PackageFamilyName + '!DualPlay'), $Arguments)
