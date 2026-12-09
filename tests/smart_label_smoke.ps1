#Requires -Version 7.6
param([ValidateSet('Debug','Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = Join-Path $root "artifacts\app\$Configuration"
$modelFolder = Join-Path $output 'Models\SlimSAM'
if (!(Test-Path -LiteralPath (Join-Path $modelFolder 'vision_encoder_quantized.onnx'))) {
    throw 'Build with the SlimSAM ONNX files in build\SlimSAM before running this test.'
}
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    throw 'Run with pwsh -Sta -File tests\smart_label_smoke.ps1.'
}

$oldBase = [AppContext]::GetData('APP_CONTEXT_BASE_DIRECTORY')
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$output)
$oldContext = [Threading.SynchronizationContext]::Current
$model = $null
try {
    $desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    foreach ($dll in @('WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll')) {
        $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
    }
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $output 'Microsoft.ML.OnnxRuntime.dll'))
    $assembly = [Reflection.Assembly]::LoadFrom((Join-Path $output 'DataEnhance.dll'))
    $app = [Activator]::CreateInstance($assembly.GetType('DataEnhance.App'))
    $app.InitializeComponent()
    [Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new())

    $run = Join-Path $PSScriptRoot ('run_smart_label_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
    $images = Join-Path $run 'images'
    $null = New-Item -ItemType Directory -Path $images
    $file = Join-Path $images '目标.png'
    Add-Type -AssemblyName System.Drawing
    $bitmap = [Drawing.Bitmap]::new(480,320)
    try {
        $drawing = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $drawing.Clear([Drawing.Color]::DarkSlateGray)
            $drawing.FillRectangle([Drawing.Brushes]::Orange,110,72,190,130)
        } finally { $drawing.Dispose() }
        $bitmap.Save($file,[Drawing.Imaging.ImageFormat]::Png)
    } finally { $bitmap.Dispose() }

    $window = [Activator]::CreateInstance($assembly.GetType('DataEnhance.MainWindow'))
    $editor = $window.FindName('_annotationEditor')
    $canvas = $editor.FindName('Surface')
    $view = [Windows.Controls.Border]::new()
    $content = $window.Content
    $size = [Windows.Size]::new(1250,770)
    $window.Content = $null
    $view.Child = $content
    $view.Measure($size)
    $view.Arrange([Windows.Rect]::new($size))
    $view.UpdateLayout()

    $instance = [Reflection.BindingFlags]'Instance,NonPublic'
    $static = [Reflection.BindingFlags]'Static,NonPublic'
    $optionsType = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
    $datasetType = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset')
    $task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),'Det')
    $tool = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTool'),'Smart')
    $ctor = $optionsType.GetConstructors() | Where-Object { $_.GetParameters().Count -eq 7 }
    $options = $ctor.Invoke([object[]]@($images.PSObject.BaseObject,'','',$task,$true,$false,$false))
    $dataset = $datasetType.GetMethod('Open',$static).Invoke($null,[object[]]@($options.PSObject.BaseObject))
    $editorType = $editor.GetType()
    $editorType.GetField('_dataset',$instance).SetValue($editor,$dataset)
    $editor.FindName('ImageList').ItemsSource = $datasetType.GetProperty('Images',$instance).GetValue($dataset)
    $image = $editorType.GetMethod('ReadImage',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,[int]0))
    $editorType.GetMethod('SetImage',$instance).Invoke($editor,[object[]]@([int]0,$image.PSObject.BaseObject))
    $modelType = $assembly.GetType('DataEnhance.Annotations.SlimSamModel')
    $model = $modelType.GetConstructors($instance)[0].Invoke([object[]]@($modelFolder.PSObject.BaseObject))
    $smart = $editorType.GetField('_smart',$instance).GetValue($editor)
    $smart.GetType().GetMethod('SetModel',$instance).Invoke($smart,[object[]]@($model.PSObject.BaseObject))
    $editorType.GetMethod('SetTool',$instance).Invoke($editor,[object[]]@($tool,$false))
    $view.UpdateLayout()

    # 使用画布的鼠标位置处理入口，避免测试依赖桌面鼠标是否停留在某个窗口上。
    $scale = [Math]::Min(($canvas.ActualWidth - 28)/480,($canvas.ActualHeight - 28)/320)
    $position = [Windows.Point]::new(($canvas.ActualWidth-480*$scale)/2+200*$scale,
                                    ($canvas.ActualHeight-320*$scale)/2+130*$scale)
    $canvas.GetType().GetMethod('UpdatePointer',$instance).Invoke($canvas,[object[]]@($position))
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $notice = $editor.FindName('Notice')
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(100)
    $timer.Add_Tick({
        if ($notice.Text -like '已生成候选轮廓*' -or $notice.Text -like '预标注失败*' -or [DateTime]::UtcNow -ge $deadline) {
            $timer.Stop()
            $frame.Continue = $false
        }
    })
    $timer.Start()
    [Windows.Threading.Dispatcher]::PushFrame($frame)
    if ($notice.Text -notlike '已生成候选轮廓*') { throw $notice.Text }
    $objects = $editor.FindName('ShapeList')
    $label = Join-Path $run 'labels\目标.txt'
    if ($objects.Items.Count -ne 0 -or (Test-Path -LiteralPath $label)) { throw 'Hover modified labels.' }
    $editorType.GetMethod('AcceptSmartLabel',$instance).Invoke($editor,[object[]]@([Windows.Point]::new(200,130),[double]5))
    if ($objects.Items.Count -ne 1 -or !$editorType.GetMethod('SaveCurrent',$instance).Invoke($editor,$null)) {
        throw 'Accepted proposal did not save.'
    }
    $row = (Get-Content -LiteralPath $label).Split()
    if ([Math]::Abs([double]$row[1] - 205/480.0) -gt .02 -or [Math]::Abs([double]$row[4] - 130/320.0) -gt .03) {
        throw "Unexpected model geometry: $row"
    }
    $lines = & (Join-Path $output 'VisionWorker.exe') op preview task Det image $file label $label preview (Join-Path $run 'preview.png')
    if ($LASTEXITCODE -ne 0 -or 'OBJECTS 1' -notin $lines) { throw "Saved label did not read back: $lines" }
    Write-Host "SMART LABEL CHECKS PASSED: $run"
} finally {
    if ($model) { $model.Dispose() }
    [Threading.SynchronizationContext]::SetSynchronizationContext($oldContext)
    [AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$oldBase)
}
