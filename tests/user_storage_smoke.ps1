param([string]$AppDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release'))
$ErrorActionPreference = 'Stop'
$bin = (Resolve-Path -LiteralPath $AppDirectory).Path
$run = Join-Path $PSScriptRoot ('run_user_storage_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
$legacy = Join-Path $run 'old-install'
$user = Join-Path $run 'user'
$null = New-Item -ItemType Directory -Path "$legacy/logs","$legacy/Inference","$user/logs"
$env:DATAENHANCE_USER_DIR = $user
$env:DATAENHANCE_YOLO_PYTHON = $null
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$legacy)
Set-Content -LiteralPath "$legacy/logs/old.log" -Value '旧日志'
Set-Content -LiteralPath "$legacy/logs/shared.log" -Value '旧版本副本'
Set-Content -LiteralPath "$user/logs/shared.log" -Value '新版本已有日志'
Set-Content -LiteralPath "$legacy/logs/active.cancel" -Value 'cancel'
$first = Join-Path $PSHOME 'pwsh.exe'
$next = Join-Path $env:SystemRoot 'System32/cmd.exe'
Set-Content -LiteralPath "$legacy/Inference/python-path.txt" -Value $first
$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'DataEnhance.dll'))
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$storage = $assembly.GetType('DataEnhance.UserStorage')
$storage.GetMethod('EnsureLogs',$flags).Invoke($null,$null)
if ((Get-Content -LiteralPath "$user/logs/old.log") -ne '旧日志' -or
    (Get-Content -LiteralPath "$user/logs/shared.log") -ne '新版本已有日志' -or
    (Test-Path -LiteralPath "$user/logs/active.cancel")) {
    throw 'Legacy log migration should copy old logs without replacing current logs or copying runtime markers.'
}
$trained = $assembly.GetType('DataEnhance.Annotations.TrainedModel')
$configured = $trained.GetMethod('ConfiguredPython',$flags)
if ($configured.Invoke($null,$null) -ne $first -or (Get-Content -LiteralPath "$user/config/python-path.txt") -ne $first) {
    throw 'Legacy Python setting was not migrated.'
}
$trained.GetMethod('StorePython',$flags).Invoke($null,[object[]]@($next.PSObject.BaseObject))
if ($configured.Invoke($null,$null) -ne $next -or (Get-Content -LiteralPath "$legacy/Inference/python-path.txt") -ne $first) {
    throw 'Settings must be written to the user directory.'
}
$env:DATAENHANCE_YOLO_PYTHON = $first
if ($configured.Invoke($null,$null) -ne $first) { throw 'Explicit Python environment setting lost precedence.' }
$yolo = $storage.GetMethod('EnsureYoloConfig',$flags).Invoke($null,$null)
if ($yolo -ne [IO.Path]::GetFullPath((Join-Path $user 'config/yolo')) -or !(Test-Path -LiteralPath $yolo)) { throw 'Invalid YOLO configuration root.' }
Write-Host "USER STORAGE CHECKS PASSED: $run"
