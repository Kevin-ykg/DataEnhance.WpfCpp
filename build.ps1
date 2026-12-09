param(
    [ValidateSet('Debug','Release')][string]$Configuration='Release',
    [string]$OpenCvRoot=$env:OPENCV_ROOT,
    [string]$HalconRoot=$env:HALCONROOT,
    [string]$OpenCvVersion='4120',
    [string]$OpenCvToolset='vc16',
    [switch]$NoPublish,
    [switch]$NoNativeSymbols
)
$ErrorActionPreference='Stop'
$root=$PSScriptRoot
$local=Join-Path $root 'build.local.props'
# 未显式传入 SDK 路径时，沿用本机 build.local.props。
if($OpenCvRoot -or !(Test-Path $local)){
    if(!$OpenCvRoot){throw 'Copy build.local.props.example to build.local.props or specify -OpenCvRoot.'}
    if(!(Test-Path "$OpenCvRoot\include\opencv2\opencv.hpp")){throw "Invalid OpenCV SDK: $OpenCvRoot"}
    $esc=[Security.SecurityElement]
    @"
<Project><PropertyGroup>
  <OpenCvRoot>$($esc::Escape($OpenCvRoot))</OpenCvRoot>
  <OpenCvVersion>$($esc::Escape($OpenCvVersion))</OpenCvVersion>
  <OpenCvToolset>$($esc::Escape($OpenCvToolset))</OpenCvToolset>
  <HalconRoot>$($esc::Escape($HalconRoot))</HalconRoot>
</PropertyGroup></Project>
"@ | Set-Content -Encoding utf8 $local
}
# 使用 Visual Studio 的 MSBuild 编译解决方案中的 C++ 项目。
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if(!(Test-Path $vswhere)){throw 'Visual Studio / C++ build tools not found.'}
$msbuild=& $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'MSBuild\Current\Bin\MSBuild.exe' | Select-Object -First 1
if(!$msbuild){throw 'Install the C++ desktop development and .NET desktop development workloads.'}
$env:DOTNET_CLI_HOME=Join-Path $root '.dotnet'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true'
$env:MSBuildEnableWorkloadResolver='false'
if($NoNativeSymbols){Write-Warning "Native PDB generation disabled for runtime diagnostics only."}
$symbols=if($NoNativeSymbols){"false"}else{"true"}
$halconOption=@()
if($PSBoundParameters.ContainsKey('HalconRoot')){
    $halconOption+= "/p:HalconRoot=$HalconRoot"
}
& $msbuild "$root\DataEnhance.sln" /restore /m:1 /v:minimal "/p:Configuration=$Configuration" /p:Platform=x64 /p:RestoreIgnoreFailedSources=true "/p:NativeDebugSymbols=$symbols" @halconOption
if($LASTEXITCODE-ne0){throw "Solution build failed: $Configuration"}
if($Configuration-eq'Release' -and !$NoPublish){
    & dotnet publish "$root\app\DataEnhance.csproj" -c Release -p:Platform=x64 --no-build --no-restore --no-self-contained -o "$root\release"
    if($LASTEXITCODE-ne0){throw 'Publish failed'}
    Write-Host "Launch: $root\release\DataEnhance.exe"
}else{
    Write-Host "Launch: $root\artifacts\app\$Configuration\DataEnhance.exe"
}
