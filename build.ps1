$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path -LiteralPath $framework)) {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
$references = Join-Path $programFilesX86 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
$metadataRoot = Join-Path $programFilesX86 'Windows Kits\10\UnionMetadata'
if (!(Test-Path -LiteralPath $references) -or !(Test-Path -LiteralPath $metadataRoot)) {
    throw 'Install the .NET Framework 4.8 Developer Pack and Windows 10 or 11 SDK to build from source.'
}
$metadata = Get-ChildItem -Directory -LiteralPath $metadataRoot |
    Where-Object { $_.Name -match '^10\.0\.\d+\.\d+$' -and [version]$_.Name -ge [version]'10.0.17763.0' } |
    Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName 'Windows.winmd' } |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$metadata) { throw 'Windows SDK 10.0.17763 or later is required.' }

$assemblies = @(
    'mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Net.Http',
    'System.Web.Extensions', 'System.Windows.Forms', 'System.Xaml',
    'WindowsBase', 'PresentationCore', 'PresentationFramework'
)
$compilerArgs = @('/nologo', '/noconfig', '/nostdlib+', '/langversion:5', '/target:winexe',
    '/platform:anycpu', '/optimize+', '/codepage:65001', "/win32manifest:$PSScriptRoot\app.manifest",
    "/win32icon:$PSScriptRoot\lyrics.ico", "/out:$PSScriptRoot\SpotifyLyrics.exe")
foreach ($assembly in $assemblies) {
    $compilerArgs += "/reference:$references\$assembly.dll"
}
$compilerArgs += "/reference:$framework\System.Runtime.dll", "/reference:$framework\System.Runtime.WindowsRuntime.dll", "/reference:$metadata"
foreach ($file in @('Program.cs','Playback.cs','Overlay.cs','Lyrics.cs')) {
    $compilerArgs += Join-Path $PSScriptRoot $file
}
& (Join-Path $framework 'csc.exe') @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "Compiler exited with code $LASTEXITCODE" }
Get-Item -LiteralPath "$PSScriptRoot\SpotifyLyrics.exe" | Select-Object FullName, Length
