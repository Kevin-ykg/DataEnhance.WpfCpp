param(
    [ValidateSet('Debug','Release')][string]$Configuration='Release',
    [string]$OpenCvRoot,
    [string]$HalconRoot=$env:HALCONROOT,
    [string]$OpenCvVersion,
    [string]$OpenCvToolset,
    [switch]$NoPublish,
    [switch]$NoNativeSymbols,
    [string]$ModelSource
)
$ErrorActionPreference='Stop'
$root=$PSScriptRoot
$local=Join-Path $root 'build.local.props'
# 首次构建或显式调整 OpenCV 时复用配置脚本。已有自定义 MSBuild 配置在原生项目中校验。
if ($OpenCvRoot -or $OpenCvVersion -or $OpenCvToolset -or !(Test-Path -LiteralPath $local)) {
    $sdkOptions = @{ Configuration = $Configuration }
    foreach ($name in 'OpenCvRoot','OpenCvVersion','OpenCvToolset','HalconRoot') {
        if ($PSBoundParameters.ContainsKey($name)) { $sdkOptions[$name] = $PSBoundParameters[$name] }
    }
    & (Join-Path $root 'setup-opencv.ps1') @sdkOptions
}
if ($ModelSource) {
    & (Join-Path $root 'setup-models.ps1') -SourceModels $ModelSource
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
