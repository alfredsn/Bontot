# Builds Bontot with the C# compiler that ships with Windows (.NET Framework 4.8).
$ErrorActionPreference = 'Stop'
$fw  = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $fw 'WPF'
$winmd = Join-Path $env:WINDIR 'System32\WinMetadata'
$root = $PSScriptRoot
New-Item -ItemType Directory -Force (Join-Path $root 'bin') | Out-Null
$refs = @(
  "$wpf\PresentationFramework.dll", "$wpf\PresentationCore.dll", "$wpf\WindowsBase.dll",
  "$fw\System.Xaml.dll", "$fw\System.dll", "$fw\System.Core.dll",
  # Windows Runtime (media island: now playing): metadata that ships with Windows 10 and 11, no SDK needed
  "$fw\System.Runtime.dll", "$fw\System.Runtime.InteropServices.WindowsRuntime.dll", "$winmd\Windows.Foundation.winmd", "$winmd\Windows.Media.winmd", "$winmd\Windows.Storage.winmd",
  # quick settings: Wi-Fi/Bluetooth radios, the connection name, display brightness (WMI)
  "$winmd\Windows.Devices.winmd", "$winmd\Windows.Networking.winmd", "$fw\System.Management.dll",
  # screen recorder: Windows.Graphics.Capture (and the capture-permission types it mentions)
  "$winmd\Windows.Graphics.winmd", "$winmd\Windows.Security.winmd"
) | ForEach-Object { "/r:$_" }
# app icon (Explorer, Start, Alt+Tab, the dock); regenerate with tools\make-icon.ps1
$icon = Join-Path $root 'assets\Bontot.ico'
if (Test-Path $icon) { $refs += "/win32icon:$icon" }
$src = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName }
# /unsafe: the recorder hands video frames to Direct3D and Media Foundation by pointer (RecInterop, RecVideo)
& "$fw\csc.exe" /nologo /target:winexe /unsafe /platform:anycpu /codepage:65001 /optimize+ /warn:4 `
  "/out:$root\bin\Bontot.exe" @refs @src
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
Write-Host "OK -> $root\bin\Bontot.exe"
