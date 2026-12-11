param([string]$BaselineWorker,[string]$AppDirectory)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(!$BaselineWorker){$BaselineWorker="$root\build\perf-baseline-v2\VisionWorker.exe"}
if(!(Test-Path $BaselineWorker)){throw 'Provide previous worker executable'}
if (!$AppDirectory) { $AppDirectory = Join-Path $root 'release' }
$worker=Join-Path (Resolve-Path -LiteralPath $AppDirectory).Path 'VisionWorker.exe'
$run=Join-Path $PSScriptRoot ('run_augment_buffers_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
New-Item -ItemType Directory -Path $run|Out-Null
Add-Type -AssemblyName System.Drawing
$img="$run\样本.png"
$b=[Drawing.Bitmap]::new(256,256);$g=[Drawing.Graphics]::FromImage($b)
$g.Clear([Drawing.Color]::DarkGray);$g.FillRectangle([Drawing.Brushes]::Orange,80,80,96,96);$g.Dispose()
$b.Save($img,[Drawing.Imaging.ImageFormat]::Png);$b.Dispose()
foreach($task in 'Det','Seg','Obb'){
    $lbl="$run\$task.txt"
    $row=switch($task){'Det'{'1 0.5 0.5 0.375 0.375'}'Seg'{'1 0.3125 0.3125 0.6875 0.3125 0.6875 0.6875 0.3125 0.6875'}'Obb'{'1 0.3125 0.3125 0.6875 0.3125 0.6875 0.6875 0.3125 0.6875'}}
    Set-Content $lbl $row -Encoding utf8
    foreach($mode in 'old','new'){
        $exe=if($mode-eq'old'){$BaselineWorker}else{$worker}
        $oi="$run\${task}_${mode}_images";$ol="$run\${task}_${mode}_labels"
        New-Item -ItemType Directory -Path $oi,$ol|Out-Null
        $argv=@('op','augment','task',$task,'image',$img,'label',$lbl,'outImages',$oi,'outLabels',$ol,'count','5','minArea','1','seed','42')
        foreach($op in 'rotate','perspective','shift','flip','brightness','contrast','noise','cutout'){$argv+=@($op,'1',($op+'Rate'),'1')}
        $out=& $exe @argv 2>&1
        if($LASTEXITCODE-ne0){throw "$task $mode failed: $out"}
        if((Get-ChildItem $oi -File -Filter '*.png').Count-ne5-or(Get-ChildItem $ol -File).Count-ne5){throw "$task $mode output count"}
    }
    foreach($kind in 'images','labels'){
        foreach($f in Get-ChildItem "$run\${task}_old_$kind" -File | Where-Object Extension -ne '.tsv'){
            if((Get-FileHash $f.FullName).Hash-ne(Get-FileHash "$run\${task}_new_$kind\$($f.Name)").Hash){throw "Buffer reuse changed $task $kind $($f.Name)"}
        }
    }
    Write-Host "${task}: all eight transforms enabled, all five output image/label pairs byte-identical"
}
Write-Host "ALL-OPS BUFFER REGRESSION PASSED: $run"
