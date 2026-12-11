#Requires -Version 7.6
param(
    [Parameter(Mandatory)][string]$DetOnnx,
    [Parameter(Mandatory)][string]$SegOnnx,
    [Parameter(Mandatory)][string]$ObbOnnx,
    [Parameter(Mandatory)][string]$Image,
    [string]$DetEngine,
    [string]$Python,
    [string]$AppDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release')
)
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta.' }
$bin = (Resolve-Path -LiteralPath $AppDirectory).Path
$picture = Get-Item -LiteralPath $Image
$run = Join-Path $PSScriptRoot ('run_trained_model_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff') + "_$PID")
$env:DATAENHANCE_USER_DIR = Join-Path $run 'user'
if ($Python) { $env:DATAENHANCE_YOLO_PYTHON = (Resolve-Path -LiteralPath $Python).Path }
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$bin)
$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'DataEnhance.dll'))
$app = [Activator]::CreateInstance($assembly.GetType('DataEnhance.App'))
$app.InitializeComponent()
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$static = [Reflection.BindingFlags]'Static,NonPublic'
$trained = $assembly.GetType('DataEnhance.Annotations.TrainedModel')
$taskType = $assembly.GetType('DataEnhance.Annotations.AnnotationTask')
$tool = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTool'),'Model')
$options = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions').GetConstructors()[0]
$sourceType = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset')
$pythonPath = $trained.GetMethod('ConfiguredPython',$static).Invoke($null,$null)
if (!$pythonPath) { throw 'Specify -Python with an interpreter that has the required YOLO dependencies.' }
$models = @(
    @{ File=$DetOnnx; Task='Det'; Format='ONNX'; Confidence='0.25' },
    @{ File=$SegOnnx; Task='Seg'; Format='ONNX'; Confidence='0.25' },
    @{ File=$ObbOnnx; Task='Obb'; Format='ONNX'; Confidence='0.07' }
)
if ($DetEngine) { $models += @{ File=$DetEngine; Task='Det'; Format='TensorRT'; Confidence='0.25' } }
$window = [Activator]::CreateInstance($assembly.GetType('DataEnhance.MainWindow'))
$editor = $window.FindName('_annotationEditor')
$editorType = $editor.GetType()
$notice = $editor.FindName('Notice')
$shapeList = $editor.FindName('ShapeList')

function AwaitPrediction($pending) {
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(40)
    $end = [DateTime]::UtcNow.AddSeconds(40)
    $timer.Add_Tick({ if ($pending.IsCompleted -or [DateTime]::UtcNow -ge $end) { $frame.Continue = $false } })
    try { $timer.Start(); [Windows.Threading.Dispatcher]::PushFrame($frame) }
    finally { $timer.Stop() }
    if (!$pending.IsCompleted) { throw 'Timed out waiting for a model prediction.' }
    $null = $pending.GetAwaiter().GetResult()
}

foreach ($case in $models) {
    $folder = Join-Path $run "$($case.Task)-$($case.Format)"
    $images = Join-Path $folder 'images'
    $null = New-Item -ItemType Directory -Path $images
    $file = Join-Path $images ("推理样图" + $picture.Extension)
    $label = Join-Path $folder 'labels/推理样图.txt'
    Copy-Item -LiteralPath $picture.FullName -Destination $file
    $task = [Enum]::Parse($taskType,$case.Task)
    $modelPath = (Resolve-Path -LiteralPath $case.File).Path
    [Threading.SynchronizationContext]::SetSynchronizationContext($null)
    $model = $trained.GetMethod('Open',$static).Invoke($null,[object[]]@(
        $pythonPath.PSObject.BaseObject,$modelPath.PSObject.BaseObject,$task)).GetAwaiter().GetResult()
    try {
        [Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new())
        $arguments = $options.Invoke([object[]]@($images.PSObject.BaseObject,'','',$task,$true,$false,$false))
        $dataset = $sourceType.GetMethod('Open',$static).Invoke($null,[object[]]@($arguments.PSObject.BaseObject))
        $editorType.GetField('_dataset',$instance).SetValue($editor,$dataset)
        $editor.FindName('ImageList').ItemsSource = $sourceType.GetProperty('Images',$instance).GetValue($dataset)
        $loaded = $editorType.GetMethod('ReadImage',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,[int]0))
        $editorType.GetMethod('SetImage',$instance).Invoke($editor,[object[]]@([int]0,$loaded.PSObject.BaseObject))
        $editorType.GetField('_trainedModel',$instance).SetValue($editor,$model)
        $editorType.GetMethod('SetTool',$instance).Invoke($editor,[object[]]@($tool,$false))
        $editor.FindName('PredictionConfidence').Text = $case.Confidence
        AwaitPrediction ($editorType.GetMethod('RunModelPrediction',$instance).Invoke($editor,$null))
        $candidates = $editor.FindName('CandidateList')
        $initial = $candidates.Items.Count
        if (!$initial -or $shapeList.Items.Count -ne 0 -or (Test-Path -LiteralPath $label)) {
            throw "$($case.Task) $($case.Format) $($notice.Text)"
        }
        $editorType.GetMethod('AcceptModelCandidate',$instance).Invoke($editor,[object[]]@([int]0))
        if ($shapeList.Items.Count -ne 1) { throw 'Single candidate acceptance failed.' }
        $editorType.GetMethod('Undo',$instance).Invoke($editor,$null)
        if ($shapeList.Items.Count -ne 0 -or $candidates.Items.Count -ne $initial) { throw 'Undo did not restore candidates.' }
        $editorType.GetMethod('Redo',$instance).Invoke($editor,$null)
        $editor.FindName('PredictAll').RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
        $accepted = $shapeList.Items.Count
        if ($accepted -lt 1 -or !$editorType.GetMethod('SaveCurrent',$instance).Invoke($editor,$null)) {
            throw "Model review did not save: $($notice.Text)"
        }
        $actual = & (Join-Path $bin 'VisionWorker.exe') op preview task $case.Task image $file label $label preview "$folder/preview.png"
        if ($LASTEXITCODE -ne 0 -or "OBJECTS $accepted" -notin $actual) { throw "Native preview did not read back the model labels: $actual" }
        Write-Host "$($case.Task) $($case.Format): $initial candidates, $accepted saved and read back."
    } finally {
        $editorType.GetField('_trainedModel',$instance).SetValue($editor,$null)
        $model.Dispose()
    }
}
Write-Host "TRAINED MODEL CHECKS PASSED: $run"
