param([switch]$SkipHalcon,[ValidateSet("Debug","Release")][string]$Configuration="Release")
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$worker=Join-Path $root "artifacts\native\$Configuration\VisionWorker.exe"
$halcon=Join-Path $root "artifacts\native\$Configuration\HalconWorker.exe"
if(!(Test-Path $worker)){throw 'Run build.ps1 first'}
$run=Join-Path $PSScriptRoot ('run_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
New-Item -ItemType Directory -Path $run | Out-Null
function Exec-Worker([string]$exe,[string[]]$argv,[bool]$expect=$true){
    $timer=[Diagnostics.Stopwatch]::StartNew()
    $result=& $exe @argv 2>&1
    $code=$LASTEXITCODE;$timer.Stop()
    $log="$([IO.Path]::GetFileName($exe)) $($argv -join ' ') [exit=$code; $($timer.ElapsedMilliseconds) ms] `n$($result -join "`n")"
    Add-Content -Path "$run\results.txt" -Value $log -Encoding utf8
    if($expect -and $code -ne 0){throw "Expected success: $log"}
    if(!$expect -and $code -eq 0){throw "Expected failure: $log"}
    return $result
}
function Assert($condition,$msg){if(!$condition){throw "ASSERT: $msg"}}
Add-Type -AssemblyName System.Drawing
foreach($task in @('Det','Seg','Obb')){
    $base=Join-Path $run $task; $images="$base\images";$labels="$base\labels";$tiles="$base\tiles";$tl="$base\tile_labels";$aug="$base\aug";$al="$base\aug_labels"
    New-Item -ItemType Directory -Path $images,$labels,$tiles,$tl,$aug,$al | Out-Null
    $image="$images\测试图.png";$label="$labels\测试图.txt"
    $bmp=[Drawing.Bitmap]::new(100,80);$g=[Drawing.Graphics]::FromImage($bmp);$g.Clear([Drawing.Color]::DarkGray);$g.FillRectangle([Drawing.Brushes]::Orange,20,20,40,30);$g.Dispose();$bmp.Save($image,[Drawing.Imaging.ImageFormat]::Png);$bmp.Dispose()
    $row=switch($task){'Det'{'1 0.4 0.4375 0.4 0.375'} 'Seg'{'1 0.2 0.25 0.6 0.25 0.6 0.625 0.2 0.625'} 'Obb'{'1 0.2 0.25 0.6 0.25 0.6 0.625 0.2 0.625'}}
    Set-Content $label $row -Encoding utf8
    $common=@('task',$task,'image',$image,'label',$label)
    Exec-Worker $worker ($common+@('op','tile','outImages',$tiles,'outLabels',$tl,'width','64','height','64','strideX','50','strideY','50','minArea','1')) | Out-Null
    Assert ((Get-ChildItem $tiles -File -Filter '*.png').Count -eq 4) "$task four tiles"
    Assert ((Get-ChildItem $tiles -File -Filter '*.origin.tsv').Count -eq 4) "$task four tile origins"
    Assert ((Get-ChildItem $tl -File).Count -eq 4) "$task four labels"
    $first=Get-Content "$tl\测试图_x0_y0.txt"
    if($task -eq 'Det'){Assert ($first -match '^1 0\.62500000 0\.54687500 0\.62500000 0\.46875000$') 'DET normalized exact crop geometry'}
    foreach($f in Get-ChildItem $tiles -File -Filter '*.png'){$im=[Drawing.Image]::FromFile($f.FullName);try{Assert ($im.Width -eq 64 -and $im.Height -eq 64) 'tile size'}finally{$im.Dispose()}}
    Exec-Worker $worker ($common+@('op','preview','preview',"$base\preview.png")) | Out-Null
    Assert (Test-Path "$base\preview.png") 'preview'
    $ops=@('rotate','perspective','shift','flip','brightness','contrast','noise','cutout')
    foreach($op in $ops){$oi="$aug\$op";$ol="$al\$op";New-Item -ItemType Directory -Path $oi,$ol | Out-Null;$switches=@();foreach($k in $ops){$switches+=@($k, $(if($k-eq$op){'1'}else{'0'}),($k+'Rate'),'1')}
        Exec-Worker $worker ($common+@('op','augment','outImages',$oi,'outLabels',$ol,'count','1','minArea','1')+$switches) | Out-Null
        Assert ((Get-ChildItem $oi -File -Filter '*.png').Count -eq 1) "$task $op produced image"
        Assert ((Get-ChildItem $oi -File -Filter '*.origin.tsv').Count -eq 1) "$task $op produced origin"
        Assert ((Get-ChildItem $ol -File).Count -eq 1) "$task $op produced label"
    }
    # Invalid files fail locally; the next valid file can still be processed.
    Set-Content "$base\bad.jpg" 'not an image'
    Exec-Worker $worker @('task',$task,'image',"$base\bad.jpg",'label',$label,'op','preview','preview',"$base\bad_preview.png") $false | Out-Null
    Set-Content "$base\bad.txt" '1 bogus 0 0'
    Exec-Worker $worker @('task',$task,'image',$image,'label',"$base\bad.txt",'op','preview','preview',"$base\bad_preview.png") $false | Out-Null
    Exec-Worker $worker ($common+@('op','preview','preview',"$base\preview_after_error.png")) | Out-Null
    # Collision cannot overwrite existing outputs.
    Exec-Worker $worker ($common+@('op','tile','outImages',$tiles,'outLabels',$tl,'width','64','height','64','strideX','50','strideY','50','minArea','1')) $false | Out-Null
    # Cancellation before a tile is written.
    Set-Content "$base\cancel" '1'
    $ci="$base\cancel_images";$cl="$base\cancel_labels";New-Item -ItemType Directory -Path $ci,$cl | Out-Null
    Exec-Worker $worker ($common+@('op','tile','outImages',$ci,'outLabels',$cl,'cancel',"$base\cancel")) $false | Out-Null
    Assert ((Get-ChildItem $ci -File).Count -eq 0) 'cancellation'
    if($task-eq'Obb'){
        Set-Content "$base\angle.txt" '1 0.4 0.4375 0.4 0.375 30' -Encoding utf8
        Exec-Worker $worker @('task','Obb','image',$image,'label',"$base\angle.txt",'degrees','1','op','preview','preview',"$base\angle_preview.png") | Out-Null
        $oi="$base\angle_images";$ol="$base\angle_labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
        Exec-Worker $worker @('task','Obb','image',$image,'label',"$base\angle.txt",'degrees','1','angleOutput','1','op','tile','outImages',$oi,'outLabels',$ol,'width','100','height','80','strideX','100','strideY','80','minArea','1') | Out-Null
        Assert (((Get-Content (Get-ChildItem $ol -File).FullName).Trim() -split ' ').Count -eq 6) 'OBB angle format'
    }
    if(!$SkipHalcon -and (Test-Path $halcon)){
        $class="$base\class_info.json";Set-Content $class '{"class_ids":[1],"class_names":["缺陷"]}' -Encoding utf8
        $dest="$base\test.hdict";$ret="$base\roundtrip"
        Exec-Worker $halcon @('task',$task,'op','import','images',$images,'labels',$labels,'classes',$class,'output',$dest) | Out-Null
        Assert (Test-Path $dest) 'hdict generated'
        Exec-Worker $halcon @('task',$task,'op','export','hdict',$dest,'output',$ret) | Out-Null
        Assert (Test-Path "$ret\labels\测试图.txt") 'roundtrip label'
        Assert ((Get-Content "$ret\labels\测试图.txt").StartsWith('1 ')) 'roundtrip class id'
        # Wrong HALCON task must stop before any output, including Seg's rectangle1 fallback.
        foreach($wrong in @('Det','Seg','Obb') | Where-Object {$_ -ne $task}){
            $wrongOut="$base\wrong_$wrong"
            $result=Exec-Worker $halcon @('task',$wrong,'op','export','hdict',$dest,'output',$wrongOut) $false
            Assert (($result -join "`n") -match "TASK_MISMATCH $wrong $task ") 'explicit task mismatch'
            Assert (!(Test-Path $wrongOut)) 'mismatch prevents export output'
        }
    }
    Write-Host "$task PASS"
}
Write-Host "ALL CHECKS PASSED: $run"
