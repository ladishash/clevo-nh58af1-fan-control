# Builds ClevoFanControl.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
# The PawnIO modules (RyzenSMU, AMDFamily17; LGPL-2.1, from namazso/PawnIO.Modules 0.2.12) are embedded.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$mods = Join-Path $root 'vendor\pawnio-modules-0.2.12'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /optimize+ /platform:x64 /target:winexe `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.ServiceProcess.dll /r:System.Web.Extensions.dll `
    "/resource:$mods\RyzenSMU.bin,ClevoFanControl.RyzenSMU.bin" `
    "/resource:$mods\AMDFamily17.bin,ClevoFanControl.AMDFamily17.bin" `
    /out:"$root\ClevoFanControl.exe" "$root\src\*.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
"Built $root\ClevoFanControl.exe"
