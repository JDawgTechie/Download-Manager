[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $root 'Download Manager.slnx'
$vswhere = Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$msbuild = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' |
    Select-Object -First 1
if (!$msbuild) { throw 'MSBuild is required to build Download Manager.' }

$arguments = @(
    $solution, '/restore', '/t:Build', '/p:Configuration=Release', '/p:Platform=Any CPU'
    '/p:UseSharedCompilation=false', '/m:1', '/nr:false', '/nologo', '/v:minimal'
)
& $msbuild @arguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$executable = Join-Path $root 'Download Manager/bin/Release/Download Manager.exe'
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($executable))
$format = [Reflection.PortableExecutableKinds]::NotAPortableExecutableImage
$machine = [Reflection.ImageFileMachine]::I386
$assembly.ManifestModule.GetPEKind([ref]$format, [ref]$machine)
if ($machine -ne [Reflection.ImageFileMachine]::AMD64 -or
    ($format -band [Reflection.PortableExecutableKinds]::PE32Plus) -eq 0) {
    throw 'Download Manager Release must be a Windows x64 executable.'
}

$resources = $assembly.GetManifestResourceNames()
$references = $assembly.GetReferencedAssemblies()
if (($resources -like 'DownloadManager.PluginEngine.*') -or
    ($resources -like '*.jar') -or
    ($references.Name -match '^IKVM(?:\.|$)') -or
    $null -ne $assembly.GetType('DownloadManager.PluginEngineBridge') -or
    $null -ne $assembly.GetType('DownloadManager.PluginEngineBundle')) {
    throw 'The Release contains a Java engine resource, reference, or launcher.'
}
