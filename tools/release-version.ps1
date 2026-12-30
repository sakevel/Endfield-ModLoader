param([switch]$Installer)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Get-Content -Raw -LiteralPath (Join-Path $root 'CMakeLists.txt')
if ($project -notmatch '(?m)^project\(ZML VERSION (\d+\.\d+\.\d+) ') { throw 'Missing ZML project version' }
$version = $Matches[1]
$files = @('ZMLModLoader.exe','ZMLRuntime.dll')
if ($Installer) { $files += 'ZMLNativeLaunch.dll','ZMLLauncherOptions.dll' }
foreach ($name in $files) {
    $file = Get-Item -LiteralPath (Join-Path $root "build/package/Release/$name")
    if ($file.VersionInfo.ProductVersion -cne $version) {
        throw "Stale $name (expected $version). Run tools/build.ps1 before packaging."
    }
}
return $version
