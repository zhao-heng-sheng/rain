# Build script for the native RainEffect app (no SDK required).
# Uses the C# compiler that ships with Windows (.NET Framework 4.x).
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path $csc)) {
    throw 'C# compiler (csc.exe) not found in the .NET Framework directory.'
}

New-Item -ItemType Directory -Force $dist | Out-Null

$sources = @(Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName })
if ($sources.Count -eq 0) { throw 'No source files found under src\ .' }

# The executable name is Chinese; spelling it out as code points keeps this script pure ASCII
# so PowerShell cannot mangle it into the system ANSI code page.
$exeName = (-join @([char]0x7EC6, [char]0x96E8, [char]0x7279, [char]0x6548)) + '.exe'
$exePath = Join-Path $dist $exeName
$iconPath = Join-Path $root 'app.ico'
$manifestPath = Join-Path $root 'app.manifest'

$cscArgs = @(
    '/nologo',
    '/target:winexe',
    '/unsafe',
    '/optimize+',
    '/platform:x64',
    ('/out:' + $exePath),
    ('/win32icon:' + $iconPath),
    ('/win32manifest:' + $manifestPath),
    ('/resource:' + $iconPath + ',app.ico'),
    '/r:System.dll',
    '/r:System.Drawing.dll'
)
$sharpDx = @('SharpDX.dll', 'SharpDX.Mathematics.dll', 'SharpDX.DXGI.dll', 'SharpDX.Direct2D1.dll', 'SharpDX.Direct3D11.dll', 'SharpDX.DirectComposition.dll')
foreach ($dll in $sharpDx) {
    $dllPath = Join-Path $root ('lib\' + $dll)
    if (-not (Test-Path $dllPath)) { throw ('Missing GPU dependency: ' + $dllPath) }
    $cscArgs += ('/r:' + $dllPath)
}
$cscArgs += $sources

& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }

foreach ($dll in $sharpDx) {
    Copy-Item (Join-Path $root ('lib\' + $dll)) (Join-Path $dist $dll) -Force
}

Write-Host ''
Write-Host ('Built: ' + $exePath)
Get-ChildItem $dist | Format-Table Name, Length, LastWriteTime -AutoSize