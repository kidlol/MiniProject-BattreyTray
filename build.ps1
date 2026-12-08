# Build BatteryTray.exe with the C# compiler that ships with Windows (.NET Framework 4.x) - nothing to install.
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

# Regenerate assets\app.ico from tools\MakeIcon.cs when missing (or with: .\build.ps1 -Icon)
if ($args -contains '-Icon' -or -not (Test-Path "$root\assets\app.ico")) {
    $tmp = Join-Path $env:TEMP 'BatteryTray-MakeIcon.exe'
    & $csc /nologo /out:$tmp /r:System.Drawing.dll "$root\tools\MakeIcon.cs"
    & $tmp "$root\assets"; Remove-Item $tmp
}

& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    /out:"$root\BatteryTray.exe" /win32icon:"$root\assets\app.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:Microsoft.VisualBasic.dll `
    "$root\src\*.cs"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "OK -> $root\BatteryTray.exe"
