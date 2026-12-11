#Requires -Version 7.6
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$FixtureRoot,
    [Parameter(Mandatory)][string]$OutputRoot,
    [switch]$CreateFixture,
    [ValidateRange(1,100000)][int]$Images = 2000,
    [ValidateRange(1,100000)][int]$ObjectsPerImage = 256
)
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -Sta.' }
$bin = (Resolve-Path -LiteralPath $AppDirectory).Path
$fixture = [IO.Path]::GetFullPath($FixtureRoot)
$destination = [IO.Path]::GetFullPath($OutputRoot)
if ($CreateFixture) {
    if (Test-Path -LiteralPath $fixture) { throw 'Choose a new fixture directory before generating inputs.' }
    $null = New-Item -ItemType Directory -Path "$fixture/images","$fixture/labels"
    Add-Type -AssemblyName System.Drawing
    $bitmap = [Drawing.Bitmap]::new(64,64)
    try {
        $bitmap.Save("$fixture/images/000000.jpg",[Drawing.Imaging.ImageFormat]::Jpeg)
    } finally { $bitmap.Dispose() }
    $encoding = [Text.UTF8Encoding]::new($false)
    $culture = [Globalization.CultureInfo]::InvariantCulture
    $lines = for ($index = 0; $index -lt $ObjectsPerImage; $index++) {
        $classId = $index % 4
        $x = (0.08 + ($index % 16) * 0.055).ToString('0.000',$culture)
        $y = (0.08 + ([math]::Floor($index / 16) % 16) * 0.055).ToString('0.000',$culture)
        "$classId $x $y 0.025 0.025"
    }
    $label = ($lines -join [char]10) + [char]10
    for ($index=0; $index -lt $Images; $index++) {
        $name = $index.ToString('D6',$culture)
        if ($index -gt 0) { [IO.File]::Copy("$fixture/images/000000.jpg","$fixture/images/$name.jpg") }
        [IO.File]::WriteAllText("$fixture/labels/$name.txt",$label,$encoding)
    }
    [IO.File]::WriteAllText("$fixture/class_info.json",'{"class_ids":[0,1,2,3],"class_names":["划痕","凹痕","斑点","缺口"]}',$encoding)
}
$inputImages = (Resolve-Path -LiteralPath "$fixture/images").Path
$null = New-Item -ItemType Directory -Path $destination -Force

$desktop = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet/shared/Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($dll in 'WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $desktop.FullName $dll))
}
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'DataEnhance.dll'))
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$task = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.AnnotationTask'),'Det')
$selection = $assembly.GetType('DataEnhance.Annotations.AnnotationOptions').GetConstructors()[0].Invoke(
    [object[]]@($inputImages.PSObject.BaseObject,'','',$task,$true,$false,$false))
$dataset = $assembly.GetType('DataEnhance.Annotations.AnnotationDataset').GetMethod('Open',$flags).Invoke(
    $null,[object[]]@($selection.PSObject.BaseObject))
$format = [Enum]::Parse($assembly.GetType('DataEnhance.Annotations.ExportFormat'),'Coco')
$options = $assembly.GetType('DataEnhance.Annotations.ExportOptions').GetConstructors()[0].Invoke(
    [object[]]@($format,$destination.PSObject.BaseObject,$false,$false))

$watch = [Diagnostics.Stopwatch]::StartNew()
$result = $assembly.GetType('DataEnhance.Annotations.AnnotationExporter').GetMethod('Export',$flags).Invoke(
    $null,[object[]]@($dataset.PSObject.BaseObject,$null,$options.PSObject.BaseObject))
$watch.Stop()
$json = Get-Item -LiteralPath (Join-Path $result.Directory 'annotations.json')
if ($result.Images -ne $Images -or $result.Objects -ne ($Images * [long]$ObjectsPerImage)) { throw 'Export count mismatch.' }
$process = [Diagnostics.Process]::GetCurrentProcess()
try {
    $process.Refresh()
    $row = [pscustomobject]@{
        Version=Split-Path $bin -Leaf; Images=$result.Images; Objects=$result.Objects
        Seconds=[math]::Round($watch.Elapsed.TotalSeconds,3)
        PeakWorkingSetMiB=[math]::Round($process.PeakWorkingSet64 / 1MB,1)
        JsonMiB=[math]::Round($json.Length / 1MB,1); Json=$json.FullName
    }
    $row | Export-Csv -LiteralPath (Join-Path $result.Directory 'benchmark.csv') -Encoding utf8
    $row | ConvertTo-Json -Compress
} finally { $process.Dispose() }
