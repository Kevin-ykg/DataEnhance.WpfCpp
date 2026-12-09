#Requires -Version 7.6
param([ValidateSet('Debug','Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = Join-Path $root "artifacts\app\$Configuration"
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    throw 'Run with pwsh -Sta -File tests\annotation_export_smoke.ps1.'
}

function Assert($condition, [string]$message) { if (!$condition) { throw "ASSERT: $message" } }
function OpenDataset([string]$source, [string]$taskName, [bool]$degrees = $false) {
    $task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'), $taskName)
    $options = $annotationOptions.GetConstructors()[0].Invoke([object[]]@($source,'','',$task,$true,$degrees,$false))
    $datasetType.GetMethod('Open',$static).Invoke($null,[object[]]@($options.PSObject.BaseObject))
}
function ExportDataset($dataset, [string]$formatName, [bool]$copyImages, [bool]$currentOnly = $false, $current = $null) {
    $format = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.ExportFormat'), $formatName)
    $options = $exportOptions.GetConstructors()[0].Invoke([object[]]@($format,$destination.PSObject.BaseObject,$currentOnly,$copyImages))
    $exporter.GetMethod('Export',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,$current,$options.PSObject.BaseObject))
}

$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in @('WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll')) {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $output 'DataEnhance.dll'))
$app = [Activator]::CreateInstance($assembly.GetType('DataEnhance.App'))
$app.InitializeComponent()
$static = [Reflection.BindingFlags]'Static,NonPublic'
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$datasetType = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset')
$annotationOptions = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions')
$exportOptions = $assembly.GetType('DataEnhance.Annotations.ExportOptions')
$exporter = $assembly.GetType('DataEnhance.Annotations.AnnotationExporter')

$run = Join-Path $PSScriptRoot ('run_annotation_export_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$destination = Join-Path $run 'exports'
$det = Join-Path $run '检测'
$seg = Join-Path $run '分割'
$obb = Join-Path $run '旋转框'
$null = New-Item -ItemType Directory -Path $destination, "$det\images\train", "$det\labels\train",
    "$seg\images", "$seg\labels", "$obb\images", "$obb\labels"
Add-Type -AssemblyName System.Drawing
$bitmap = [Drawing.Bitmap]::new(100,80)
try {
    foreach ($file in @("$det\images\train\01-背景.png", "$det\images\train\02-目标.png",
                       "$det\images\train\03-未标注.png", "$seg\images\目标.png", "$obb\images\目标.png")) {
        $bitmap.Save($file,[Drawing.Imaging.ImageFormat]::Png)
    }
} finally { $bitmap.Dispose() }
Set-Content -LiteralPath "$det\labels\train\02-目标.txt" -Value '3 0.5 0.5 0.5 0.5'
Set-Content -LiteralPath "$det\class_info.json" -Value '{"class_ids":[3],"class_names":["划痕"]}'
Set-Content -LiteralPath "$seg\labels\目标.txt" -Value '1 0.1 0.1 0.8 0.1 0.3 0.7'
Set-Content -LiteralPath "$obb\labels\目标.txt" -Value '2 0.5 0.5 0.3 0.2 30'

$dataset = OpenDataset "$det\images" 'Det'
$main = [Activator]::CreateInstance($assembly.GetType('DataEnhance.MainWindow'))
$editor = $main.FindName('_annotationEditor')
$editorType = $editor.GetType()
$editorType.GetField('_dataset',$instance).SetValue($editor,$dataset)
$editor.FindName('ImageList').ItemsSource = $datasetType.GetProperty('Images',$instance).GetValue($dataset)
$image = $editorType.GetMethod('ReadImage',$static).Invoke($null,[object[]]@($dataset.PSObject.BaseObject,[int]0))
$editorType.GetMethod('SetImage',$instance).Invoke($editor,[object[]]@([int]0,$image.PSObject.BaseObject))
$editor.FindName('AutoSave').IsChecked = $true
$negative = "$det\labels\train\01-背景.txt"
Assert (!(Test-Path -LiteralPath $negative)) 'background has not been edited or saved'
$main.FindName('_tabs').SelectedIndex = 1
Assert ((Get-Item -LiteralPath $negative).Length -eq 0) 'leaving the annotation tab saves an untouched negative'

$yolo = ExportDataset $dataset 'Yolo' $false
Assert ($yolo.Images -eq 2 -and $yolo.Objects -eq 1) 'YOLO includes saved negatives and skips untouched images'
Assert ((Get-Item -LiteralPath "$($yolo.Directory)\labels\train\01-背景.txt").Length -eq 0) 'YOLO negative is a zero-byte label'

$coco = ExportDataset $dataset 'Coco' $true
$cocoJson = Get-Content -LiteralPath "$($coco.Directory)\annotations.json" -Raw | ConvertFrom-Json
Assert ($cocoJson.images.Count -eq 2 -and $cocoJson.categories[0].id -eq 4 -and $cocoJson.categories[0].name -eq '划痕') 'COCO image count and category mapping'
Assert (($cocoJson.annotations[0].bbox -join ',') -eq '25,20,50,40' -and $cocoJson.annotations[0].area -eq 2000) 'pixel bounding box and area'
Assert (Test-Path -LiteralPath (Join-Path $coco.Directory $cocoJson.images[0].file_name)) 'COCO image path matches copied file'

$voc = ExportDataset $dataset 'Voc' $false
[xml]$vocLabel = Get-Content -LiteralPath "$($voc.Directory)\Annotations\train\02-目标.xml" -Raw
[xml]$vocNegative = Get-Content -LiteralPath "$($voc.Directory)\Annotations\train\01-背景.xml" -Raw
Assert ($vocLabel.annotation.object.bndbox.xmin -eq 26 -and $vocLabel.annotation.object.bndbox.xmax -eq 75) 'VOC box uses inclusive one-based coordinates'
Assert ($vocNegative.annotation.object -eq $null) 'VOC negative has no objects'

$labelMe = ExportDataset $dataset 'LabelMe' $false
$labelFile = Get-Item -LiteralPath "$($labelMe.Directory)\labels\train\02-目标.json"
$labelJson = Get-Content -LiteralPath $labelFile.FullName -Raw | ConvertFrom-Json
Assert ($labelJson.shapes[0].shape_type -eq 'rectangle' -and ($labelJson.shapes[0].points[1] -join ',') -eq '75,60') 'LabelMe rectangle geometry'
Assert ([IO.Path]::GetFullPath([IO.Path]::Combine($labelFile.DirectoryName,$labelJson.imagePath)) -eq "$det\images\train\02-目标.png") 'LabelMe can locate the original image'

$segCoco = ExportDataset (OpenDataset "$seg\images" 'Seg') 'Coco' $false
$segment = (Get-Content -LiteralPath "$($segCoco.Directory)\annotations.json" -Raw | ConvertFrom-Json).annotations[0]
Assert (($segment.segmentation[0] -join ',') -eq '10,8,80,8,30,56' -and [Math]::Abs($segment.area - 1680) -lt 0.01) 'COCO preserves polygon vertices and area'

$obbDataset = OpenDataset "$obb\images" 'Obb' $true
$dota = ExportDataset $obbDataset 'Dota' $false
$line = (Get-Content -LiteralPath "$($dota.Directory)\labels\目标.txt").Split(' ')
Assert ($line.Count -eq 10 -and $line[8] -eq 'class_2' -and $line[9] -eq 0) 'DOTA emits four pixel vertices, class and difficulty'
$obbYolo = ExportDataset $obbDataset 'Yolo' $false
Assert ((Get-Content -LiteralPath "$($obbYolo.Directory)\labels\目标.txt").Split(' ').Count -eq 9) 'YOLO converts legacy angles to four normalized points'
Assert ((Get-Content -LiteralPath "$obb\labels\目标.txt") -eq '2 0.5 0.5 0.3 0.2 30') 'export does not write back to source labels'

$points = [Windows.Point[]]@([Windows.Point]::new(15,20),[Windows.Point]::new(30,20),
    [Windows.Point]::new(30,35),[Windows.Point]::new(15,35))
$editorType.GetMethod('UpdateGeometry',$instance).Invoke($editor,[object[]]@([int]-1,$points))
$shapes = $editorType.GetField('_shapes',$instance).GetValue($editor)
$sourceImage = $datasetType.GetProperty('Images',$instance).GetValue($dataset)[0]
$frameType = $assembly.GetType('DataEnhance.Annotations.ExportFrame')
$current = $frameType.GetConstructors()[0].Invoke([object[]]@($sourceImage.PSObject.BaseObject,
    [Windows.Size]::new(100,80),[int]3,$shapes.PSObject.BaseObject))
$currentCoco = ExportDataset $dataset 'Coco' $false $true $current.PSObject.BaseObject
Assert ($currentCoco.Images -eq 1 -and $currentCoco.Objects -eq 1) 'current-only export uses the edited object snapshot'
Assert ((Get-Item -LiteralPath $negative).Length -eq 0) 'current-only export leaves the saved background record intact'

Write-Host "ANNOTATION EXPORT CHECKS PASSED: $run"
