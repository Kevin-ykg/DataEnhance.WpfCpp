#Requires -Version 7.6
param(
    [Parameter(Mandatory)][string]$YoloModel,
    [string]$AppDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release')
)
$ErrorActionPreference = 'Stop'
$output = (Resolve-Path -LiteralPath $AppDirectory).Path
$modelPath = (Resolve-Path -LiteralPath $YoloModel).Path
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$output)
[Threading.SynchronizationContext]::SetSynchronizationContext($null)
$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
$null = [Runtime.InteropServices.NativeLibrary]::Load((Join-Path $output 'onnxruntime.dll'))
$null = [Reflection.Assembly]::LoadFrom((Join-Path $output 'Microsoft.ML.OnnxRuntime.dll'))
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $output 'DataEnhance.dll'))
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Threading;
public sealed class ModelLoadProgress : IProgress<string> {
    private readonly CancellationTokenSource source;
    private readonly string match;
    public List<string> Stages { get; } = new List<string>();
    public ModelLoadProgress(CancellationTokenSource source, string match) {
        this.source = source;
        this.match = match;
    }
    public void Report(string stage) {
        Stages.Add(stage);
        if (stage == match) source.Cancel();
    }
}
'@

function Assert-Canceled([scriptblock]$operation,[string]$name){
    try { & $operation }
    catch {
        if ($_.Exception.GetBaseException() -is [OperationCanceledException]) { return }
        throw
    }
    throw "$name did not cancel."
}

$stopped = [Threading.CancellationTokenSource]::new()
try {
    $samType = $assembly.GetType('DataEnhance.Annotations.PointPromptModel')
    $ctor = $samType.GetConstructors([Reflection.BindingFlags]'Instance,NonPublic') | Where-Object { $_.GetParameters().Count -eq 3 }
    $folder = Join-Path $output 'Models/SAM2.1-Tiny'
    $progress = [ModelLoadProgress]::new($stopped,'加载点提示掩码解码器')
    Assert-Canceled { $ctor.Invoke([object[]]@($folder.PSObject.BaseObject,$progress.PSObject.BaseObject,$stopped.Token)) } 'SAM'
    if (($progress.Stages -join '|') -ne '加载点提示图像编码器|加载点提示掩码解码器') { throw 'Unexpected SAM stages.' }
    $sam = $ctor.Invoke([object[]]@($folder.PSObject.BaseObject,$null,[Threading.CancellationToken]::None))
    $sam.Dispose()
} finally { $stopped.Dispose() }

$stopped = [Threading.CancellationTokenSource]::new()
try {
    $flags = [Reflection.BindingFlags]'Static,NonPublic'
    $trained = $assembly.GetType('DataEnhance.Annotations.TrainedModel')
    $task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),'Det')
    $python = $trained.GetMethod('ConfiguredPython',$flags).Invoke($null,$null)
    if (!$python) { throw 'No configured YOLO Python.' }
    $open = $trained.GetMethod('OpenCancelable',$flags)
    $progress = [ModelLoadProgress]::new($stopped,'导入推理依赖')
    $pending = $open.Invoke($null,[object[]]@($python.PSObject.BaseObject,$modelPath.PSObject.BaseObject,$task,$progress.PSObject.BaseObject,$stopped.Token))
    Assert-Canceled { $pending.GetAwaiter().GetResult() } 'YOLO'
    if (($progress.Stages -join '|') -ne '启动 Python 推理进程|导入推理依赖') { throw 'Unexpected YOLO stages.' }
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        $workers = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$PID" |
            Where-Object { $_.CommandLine -like '*yolo_worker.py*' })
        if ($workers.Count -eq 0) { break }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($workers.Count -gt 0) { throw 'Canceled YOLO worker is still running.' }
    $result = $open.Invoke($null,[object[]]@($python.PSObject.BaseObject,$modelPath.PSObject.BaseObject,$task,$null,[Threading.CancellationToken]::None))
    $model = $result.GetAwaiter().GetResult()
    $model.Dispose()
} finally { $stopped.Dispose() }
Write-Host 'SAM and YOLO model load stages, cancellation, and reload passed.'
