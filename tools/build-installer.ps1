param([switch]$SkipFrameworkBuild, [switch]$SkipTests, [switch]$TestOnly)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(-not $SkipFrameworkBuild){ & (Join-Path $PSScriptRoot 'build.ps1') }
if(-not(Test-Path (Join-Path $root 'build/package/Release/ZMLLauncherOptions.dll'))){ & (Join-Path $PSScriptRoot 'build-launcher-options.ps1') }
$version=& (Join-Path $PSScriptRoot 'release-version.ps1') -Installer
$versionSource=Join-Path $root 'build/ZmlVersion.cs'
$client=Join-Path $root 'build/zml-client.js'
$compiler=Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if(-not(Test-Path -LiteralPath $compiler)){throw '.NET Framework 4.x C# compiler is required'}
$build=Join-Path $root 'build/installer'; New-Item -ItemType Directory -Force $build | Out-Null
$source=Join-Path $root 'installer'
$refs=@('/r:System.dll','/r:System.Core.dll','/r:System.Web.Extensions.dll','/r:System.Windows.Forms.dll','/r:System.Drawing.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll')
$ui=@((Join-Path $source 'Discovery.cs'),(Join-Path $source 'SetupUi.cs'),(Join-Path $source 'LauncherProcesses.cs'))
$common=@($versionSource,(Join-Path $source 'Shared.cs'),(Join-Path $source 'Catalog.cs'),(Join-Path $source 'NativeLaunch.cs'))
$engine=@((Join-Path $source 'InstallEngine.cs'),(Join-Path $source 'OfficialUpdate.cs'))
$integration=@((Join-Path $source 'Bridge.cs'),(Join-Path $source 'OfficialLaunch.cs'))
$icons="/win32icon:$(Join-Path $root 'assets/zml.ico')"
$web=@("/resource:$client,ZML.zml-client.js","/resource:$(Join-Path $source 'web/zml-client.css'),ZML.zml-client.css")
$bridge=Join-Path $build 'ZMLLauncherBridge.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /warnaserror+ @refs $icons "/out:$bridge" "/win32manifest:$(Join-Path $source 'bridge.manifest')" @common @engine @integration @web
if($LASTEXITCODE -ne 0){throw 'Bridge compilation failed'}
$uninstaller=Join-Path $build 'ZMLUninstall.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /warnaserror+ @refs $icons "/out:$uninstaller" "/win32manifest:$(Join-Path $source 'installer.manifest')" $versionSource (Join-Path $source 'Shared.cs') @engine (Join-Path $source 'Uninstall.cs')
if($LASTEXITCODE -ne 0){throw 'Uninstaller compilation failed'}
$scratch=Join-Path $build ('payload-'+[guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $scratch | Out-Null
$package=Join-Path $root 'build/package/Release'
foreach($file in @('ZMLModLoader.exe','ZMLRuntime.dll','ZMLNativeLaunch.dll','ZMLLauncherOptions.dll','README.md','MinHook-LICENSE.txt','Qt-LICENSE.txt','loader.ini.example','lua/zml.lua','docs/MOD_API.md','docs/RUNTIME_TOGGLE.md')){
    $dest=Join-Path $scratch $file; New-Item -ItemType Directory -Force (Split-Path $dest -Parent) | Out-Null
    Copy-Item -LiteralPath (Join-Path $package $file) -Destination $dest
}
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination (Join-Path $scratch 'README.md')
Copy-Item -LiteralPath $bridge -Destination $scratch
Copy-Item -LiteralPath $uninstaller -Destination $scratch
Copy-Item -LiteralPath (Join-Path $root 'docs/INSTALLER.md') -Destination $scratch
New-Item -ItemType Directory (Join-Path $scratch 'web') | Out-Null
Copy-Item -LiteralPath $client,(Join-Path $source 'web/zml-client.css') -Destination (Join-Path $scratch 'web')
$zip=Join-Path $build 'payload.zip'; if(Test-Path -LiteralPath $zip){Remove-Item -LiteralPath $zip}
Compress-Archive -Path (Join-Path $scratch '*') -DestinationPath $zip
$setup=Join-Path $build 'ZMLSetup.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /warnaserror+ @refs $icons "/out:$setup" "/win32manifest:$(Join-Path $source 'installer.manifest')" "/resource:$zip,ZML.Payload.zip" @common @ui @engine (Join-Path $source 'Installer.cs')
if($LASTEXITCODE -ne 0){throw 'Installer compilation failed'}
foreach($file in @($setup,$bridge,$uninstaller)){
    if((Get-Item -LiteralPath $file).VersionInfo.ProductVersion -cne $version){throw "Version mismatch in $file"}
}
if(-not $SkipTests){
    $tests=Join-Path $build 'InstallerTests.exe'
    & $compiler /nologo /target:winexe /platform:x64 /optimize+ /warnaserror+ @refs $icons "/out:$build/FixtureBridge.exe" /main:ZmlSetup.FixtureBridge @common @engine @integration @web (Join-Path $root 'tests/fixture_bridge.cs')
    if($LASTEXITCODE -ne 0){throw 'Hidden CLI fixture compilation failed'}
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /warnaserror+ @refs $icons "/out:$tests" /main:ZmlSetup.InstallerTests @common @ui @engine @integration @web (Join-Path $source 'Installer.cs') (Join-Path $source 'Uninstall.cs') (Join-Path $root 'tests/installer_tests.cs') (Join-Path $root 'tests/official_tests.cs')
    if($LASTEXITCODE -ne 0){throw 'Installer test compilation failed'}
    & $tests $zip (Join-Path $root 'build/tests/Release/InjectionFixture.exe')
    if($LASTEXITCODE -ne 0){throw 'Installer tests failed'}
}
$resolved=(Resolve-Path -LiteralPath $scratch).Path
if(-not $resolved.StartsWith((Resolve-Path -LiteralPath $build).Path+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Staging boundary failed'}
Remove-Item -LiteralPath $resolved -Recurse -Force
if($TestOnly) {return}
$dist=Join-Path $root 'dist';New-Item -ItemType Directory -Force $dist | Out-Null
$release=Join-Path $dist ("ZMLSetup-$version-"+(Get-Date -Format 'yyyyMMdd-HHmmss')+'-win-x64.exe')
Copy-Item -LiteralPath $setup -Destination $release
$sha=[Security.Cryptography.SHA256]::Create()
try {$hash=[BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($release))).Replace('-','')}finally{$sha.Dispose()}
$hash+'  '+(Split-Path $release -Leaf) | Set-Content -Encoding ascii ($release+'.sha256')
Write-Output $release
Write-Output $hash
