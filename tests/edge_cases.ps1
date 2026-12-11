param([string]$AppDirectory)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot ('edge_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
New-Item -ItemType Directory -Path $run | Out-Null
if (!$AppDirectory) { $AppDirectory = Join-Path $root 'release' }
$AppDirectory = (Resolve-Path -LiteralPath $AppDirectory).Path
$worker="$AppDirectory\VisionWorker.exe";$halcon="$AppDirectory\HalconWorker.exe"
Add-Type -AssemblyName System.Drawing
function Assert($c,$m){if(!$c){throw "ASSERT: $m"}}
function Run([string]$exe,[string[]]$a,[bool]$success=$true){$v=& $exe @a 2>&1;$code=$LASTEXITCODE;Add-Content "$run\results.txt" -Value ("$exe $($a -join ' ') [exit $code]"+[Environment]::NewLine+($v -join [Environment]::NewLine)) -Encoding utf8;if(($code-eq0)-ne$success){throw ($v -join ' ')}}
$img="$run\img.png";$label="$run\img.txt"
$b=[Drawing.Bitmap]::new(100,80);$b.Save($img,[Drawing.Imaging.ImageFormat]::Png);$b.Dispose()
Set-Content $label '2 0.2 0.125 0.8 0.125 0.8 0.875 0.65 0.875 0.65 0.3125 0.35 0.3125 0.35 0.875 0.2 0.875' -Encoding utf8
$oi="$run\ti";$ol="$run\tl";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
Run $worker @('task','Seg','op','tile','image',$img,'label',$label,'outImages',$oi,'outLabels',$ol,'width','100','height','40','strideX','100','strideY','40','minArea','1')
Assert ((Get-Content "$ol\img_x0_y40.txt").Count -eq 2) 'concave U crop splits into two objects'
# Black padding keeps normalized coordinates relative to padded dimensions.
$oi="$run\padimg";$ol="$run\padlbl";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
Set-Content $label '2 0.4 0.4375 0.4 0.375' -Encoding utf8
Run $worker @('task','Det','op','tile','image',$img,'label',$label,'outImages',$oi,'outLabels',$ol,'width','128','height','100','strideX','128','strideY','100','minArea','1')
$im=[Drawing.Image]::FromFile("$oi\img_x0_y0.png");try{Assert ($im.Width-eq128 -and $im.Height-eq100) 'padding'}finally{$im.Dispose()}
Assert ((Get-Content "$ol\img_x0_y0.txt") -eq '2 0.31250000 0.35000000 0.31250000 0.30000000') 'padding normalization'
# Import with valid -> broken -> valid; the final sample must still be present.
$ii="$run\batchimages";$il="$run\batchlabels";New-Item -ItemType Directory -Path $ii,$il|Out-Null
Copy-Item $img "$ii\a.png";Copy-Item $img "$ii\c.JPG";Set-Content "$ii\b.jpg" 'damaged'
foreach($n in @('a','b','c')){Copy-Item $label "$il\$n.txt"}
Set-Content "$run\classes.json" '{"class_ids":[2],"class_names":["样本"]}' -Encoding utf8
Run $halcon @('task','Det','op','import','images',$ii,'labels',$il,'classes',"$run\classes.json",'output',"$run\batch.hdict")
Run $halcon @('task','Det','op','export','hdict',"$run\batch.hdict",'output',"$run\export")
Assert ((Get-ChildItem "$run\export\labels" -File).Count -eq 2) 'HALCON continues after corrupt image'
Assert (Test-Path "$run\export\labels\c.txt") 'third image survived'
Set-Content "$run\unordered.txt" '2 0.2 0.25 0.6 0.625 0.6 0.25 0.2 0.625' -Encoding utf8
Run $worker @('task','Obb','op','preview','image',$img,'label',"$run\unordered.txt",'preview',"$run\unordered.png")
Assert (Test-Path "$run\unordered.png") 'unordered OBB vertices accepted'
$si="$run\smallstride_images";$sl="$run\smallstride_labels";New-Item -ItemType Directory -Path $si,$sl|Out-Null
Run $worker @('task','Det','op','tile','image',$img,'label',$label,'outImages',$si,'outLabels',$sl,'width','40','height','40','minArea','1')
Assert ((Get-ChildItem $si -File -Filter '*.png').Count -eq 6) 'omitted stride defaults to no more than tile size'
Run $worker @('task','Det','op','preview','image',$img,'label',$label,'preview',"$run\invalid_flag.png",'missingEmpty','oops') $false
$oi="$run\overlap_images";$ol="$run\overlap_labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
Run $worker @('task','Det','op','tile','image',$img,'label',$label,'outImages',$oi,'outLabels',$ol,'width','40','height','40','overlapX','10','overlapY','10','minArea','1')
Assert ((Test-Path "$ol\img_x30_y0.txt") -or (Test-Path "$ol\img_x30_y0_empty.txt")) 'overlap 10 means stride 30'
Run $worker @('task','Det','op','tile','image',$img,'label',$label,'outImages',$oi,'outLabels',$ol,'width','40','height','40','overlapX','40') $false
# Explicit chunk contains valid, corrupted, valid. Same process must complete the latter.
$oi="$run\chunk_images";$ol="$run\chunk_labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
$manifest="$run\chunk.batch";$rows=@("0`t$ii\a.png`t$il\a.txt`t$oi`t$ol","1`t$ii\b.jpg`t$il\b.txt`t$oi`t$ol","2`t$ii\c.JPG`t$il\c.txt`t$oi`t$ol")
[IO.File]::WriteAllLines($manifest,$rows,[Text.UTF8Encoding]::new($false))
$out=& $worker task Det op tile manifest $manifest width 100 height 80 overlapX 0 overlapY 0 minArea 1 2>&1
Assert ($LASTEXITCODE-eq0) 'batch worker normal error isolation'
Assert (($out -join "`n") -match 'FILE_RESULT 1 ERROR' -and ($out -join "`n") -match 'FILE_RESULT 2 OK') 'per-file result protocol'
Assert (Test-Path "$ol\c_x0_y0.txt") 'chunk continued'
Run $halcon @('task','Det','op','import','images',$ii,'labels',$il,'classes',"$run\classes.json",'output',"$run\fast.hdict",'fastSize','1')
Run $halcon @('task','Det','op','export','hdict',"$run\fast.hdict",'output',"$run\fast_export")
Assert ((Get-ChildItem "$run\fast_export\labels" -File).Count-eq2) 'fast dimensions still rejects invalid header'
# A previous interrupted run's temporary files must not be overwritten or deleted.
$oi="$run\safe_images";$ol="$run\safe_labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
Set-Content "$oi\img_x0_y0.partial.png" 'previous image' -Encoding utf8
Set-Content "$ol\img_x0_y0.txt.partial" 'previous label' -Encoding utf8
Run $worker @('task','Det','op','tile','image',$img,'label',$label,'outImages',$oi,'outLabels',$ol,'width','100','height','80','minArea','1')
Assert ((Get-Content "$oi\img_x0_y0.partial.png") -eq 'previous image') 'existing image temporary file preserved'
Assert ((Get-Content "$ol\img_x0_y0.txt.partial") -eq 'previous label') 'existing label temporary file preserved'
$hash=(Get-FileHash "$oi\img_x0_y0.png").Hash
Run $worker @('task','Det','op','tile','image',$img,'label',$label,'outImages',$oi,'outLabels',$ol,'width','100','height','80','minArea','1') $false
Assert ((Get-FileHash "$oi\img_x0_y0.png").Hash -eq $hash) 'existing committed image preserved'
# 图像、标签或来源任一项冲突时，只回收本次文件，保留原来的内容。
foreach ($collision in 'image','label','origin') {
    $imagesOut = Join-Path $run "collision_$($collision)_images"
    $labelsOut = Join-Path $run "collision_$($collision)_labels"
    $null = New-Item -ItemType Directory -Path $imagesOut,$labelsOut
    $existing = switch ($collision) {
        'image' { Join-Path $imagesOut 'img_x0_y0.png' }
        'label' { Join-Path $labelsOut 'img_x0_y0.txt' }
        'origin' { Join-Path $imagesOut 'img_x0_y0.png.origin.tsv' }
    }
    Set-Content -LiteralPath $existing 'previous item' -Encoding utf8
    Run $worker @('task','Det','op','tile','image',$img,'label',$label,'outImages',$imagesOut,
        'outLabels',$labelsOut,'width','100','height','80','minArea','1') $false
    $left = @(Get-ChildItem -LiteralPath $imagesOut,$labelsOut -File)
    Assert ($left.Count -eq 1 -and $left[0].FullName -eq $existing -and
        (Get-Content -LiteralPath $existing) -eq 'previous item') "transaction rollback on $collision collision"
}
$deep = Join-Path (Join-Path $run ('工业' * 46)) ('视觉' * 46)
$imagesOut = Join-Path $deep 'images'
$labelsOut = Join-Path $deep 'labels'
$null = New-Item -ItemType Directory -Path $imagesOut,$labelsOut
Run $worker @('task','Det','op','tile','image',$img,'label',$label,'outImages',$imagesOut,
    'outLabels',$labelsOut,'width','100','height','80','minArea','1')
Assert ((Test-Path -LiteralPath (Join-Path $imagesOut 'img_x0_y0.png.origin.tsv')) -and
    (Test-Path -LiteralPath (Join-Path $labelsOut 'img_x0_y0.txt'))) 'long Unicode output path with provenance'
# Extreme overlap must be rejected before allocating position arrays or writing files.
$large="$run\large.png";$b=[Drawing.Bitmap]::new(1100,1100)
try{$b.Save($large,[Drawing.Imaging.ImageFormat]::Png)}finally{$b.Dispose()}
$oi="$run\limit_images";$ol="$run\limit_labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
Run $worker @('task','Det','op','tile','image',$large,'label',$label,'outImages',$oi,'outLabels',$ol,'width','2','height','2','strideX','1','strideY','1','minArea','1') $false
Assert ((Get-ChildItem $oi,$ol -File).Count -eq 0) 'excessive tile count produces no files'
Write-Host "EDGE CHECKS PASSED: $run"
