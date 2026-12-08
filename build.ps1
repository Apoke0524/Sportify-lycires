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

$vcTools = $env:VCToolsInstallDir
if (!$vcTools) {
    $vswhere = Join-Path $programFilesX86 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) {
        $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($vs) {
            $vcVersion = (Get-Content -Raw -LiteralPath "$vs\VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt").Trim()
            $vcTools = "$vs\VC\Tools\MSVC\$vcVersion"
        }
    }
}
$nativeHost = if ([Environment]::Is64BitOperatingSystem) { 'Hostx64' } else { 'Hostx86' }
if (!$vcTools -or !(Test-Path -LiteralPath "$vcTools\bin\$nativeHost\x86\cl.exe")) {
    throw 'Install Visual Studio Build Tools with the Desktop development with C++ workload (MSVC x86/x64 tools).'
}
$sdk = Split-Path $metadataRoot -Parent
$sdkVersion = Split-Path (Split-Path $metadata -Parent) -Leaf
$includes = "$sdk\Include\$sdkVersion"
$libraries = "$sdk\Lib\$sdkVersion"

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
$compilerArgs += "/reference:$framework\System.Runtime.dll", "/reference:$framework\System.Runtime.WindowsRuntime.dll",
    "/reference:$framework\System.Runtime.InteropServices.WindowsRuntime.dll", "/reference:$metadata"
foreach ($file in @('Program.cs','Playback.cs','Overlay.cs','BackgroundSampler.cs','DragBackdrop.cs','Lyrics.cs','FollowSpotify.cs')) {
    $compilerArgs += Join-Path $PSScriptRoot $file
}

# Keep one portable download. The embedded x86 watcher also runs on x64 Windows.
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('SportifyBuild-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($scratch)
$watcher = Join-Path $scratch 'SpotifyWatcher.exe'
$object = Join-Path $scratch 'SpotifyWatcher.obj'
try {
    $nativeArgs = @('/nologo', '/TC', '/O1', '/MT', '/W3', '/utf-8', '/DUNICODE', '/D_UNICODE',
        "/I$vcTools\include", "/I$includes\shared", "/I$includes\um", "/I$includes\ucrt",
        "/Fo$object", "/Fe$watcher", "$PSScriptRoot\SpotifyWatcher.c", '/link', '/SUBSYSTEM:WINDOWS',
        "/LIBPATH:$vcTools\lib\x86", "/LIBPATH:$libraries\um\x86", "/LIBPATH:$libraries\ucrt\x86",
        'user32.lib', 'advapi32.lib', 'kernel32.lib', 'version.lib')
    & "$vcTools\bin\$nativeHost\x86\cl.exe" @nativeArgs
    if ($LASTEXITCODE -ne 0) { throw "Native compiler exited with code $LASTEXITCODE" }
    $compilerArgs += "/resource:$watcher,SpotifyWatcher.exe"
    & (Join-Path $framework 'csc.exe') @compilerArgs
    if ($LASTEXITCODE -ne 0) { throw "C# compiler exited with code $LASTEXITCODE" }
}
finally {
    foreach ($product in @($object, $watcher)) {
        if (Test-Path -LiteralPath $product) { Remove-Item -LiteralPath $product -Force }
    }
    [IO.Directory]::Delete($scratch)
}
Get-Item -LiteralPath "$PSScriptRoot\SpotifyLyrics.exe" | Select-Object FullName, Length
