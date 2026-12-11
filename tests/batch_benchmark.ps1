param([int]$Count=1000,[string]$BaselineWorker="",[string]$BaselineHalcon="")
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(!$BaselineWorker){$BaselineWorker="$root\build\perf-baseline\VisionWorker.exe"}
if(!$BaselineHalcon){$BaselineHalcon="$root\build\perf-baseline\HalconWorker.exe"}
$worker="$root\release\VisionWorker.exe";$halcon="$root\release\HalconWorker.exe"
if(!(Test-Path $BaselineWorker)){throw 'Supply the original worker using -BaselineWorker'}
$run=Join-Path $PSScriptRoot ('bench_small_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$imgs="$run\images";$lbls="$run\labels";New-Item -ItemType Directory -Path $imgs,$lbls|Out-Null
Add-Type -AssemblyName System.Drawing
# Structured 256x256 JPEG, representative of small crops; no user dataset is touched.
$bitmap=[Drawing.Bitmap]::new(256,256)
$g=[Drawing.Graphics]::FromImage($bitmap)
$g.Clear([Drawing.Color]::SlateGray)
for($i=0;$i-lt256;$i+=8){$g.DrawLine([Drawing.Pens]::LightGray,0,$i,255,255-$i)}
$g.FillRectangle([Drawing.Brushes]::OrangeRed,96,96,64,64);$g.Dispose()
$bitmap.Save("$run\sample.jpg",[Drawing.Imaging.ImageFormat]::Jpeg);$bitmap.Dispose()
for($i=0;$i-lt$Count;$i++){ $stem='{0:D5}'-f$i;Copy-Item "$run\sample.jpg" "$imgs\$stem.jpg";Set-Content "$lbls\$stem.txt" '0 0.5 0.5 0.25 0.25' -Encoding utf8 }
Set-Content "$run\class_info.json" '{"class_ids":[0],"class_names":["defect"]}' -Encoding utf8
$files=Get-ChildItem $imgs -File|Sort-Object Name
function Invoke-Worker([string]$exe,[string[]]$argv){
    $out=& $exe @argv 2>&1
    if($LASTEXITCODE-ne0){throw "$exe failed: $out"}
    return $out
}
$results=@()
foreach($op in 'tile','augment'){
  $base=@('task','Det','op',$op,'minArea','1')
  if($op-eq'tile'){$base+=@('width','256','height','256','strideX','256','strideY','256')}
  else{$base+=@('count','1','rotate','0','perspective','0','shift','0','flip','0','brightness','1','brightnessRate','1','contrast','0','noise','0','cutout','0')}
  foreach($mode in 'old','new'){
    $oi="$run\${op}_${mode}_images";$ol="$run\${op}_${mode}_labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
    $sw=[Diagnostics.Stopwatch]::StartNew()
    if($mode-eq'old'){
      foreach($f in $files){Invoke-Worker $BaselineWorker ($base+@('image',$f.FullName,'label',"$lbls\$($f.BaseName).txt",'outImages',$oi,'outLabels',$ol))|Out-Null}
    }else{
      for($i=0;$i-lt$files.Count;$i+=64){
        $manifest="$run\manifest.batch";$rows=@()
        for($j=$i;$j-lt[Math]::Min($i+64,$files.Count);$j++){$f=$files[$j];$rows+= "$j`t$($f.FullName)`t$lbls\$($f.BaseName).txt`t$oi`t$ol"}
        [IO.File]::WriteAllLines($manifest,$rows,[Text.UTF8Encoding]::new($false))
        $out=Invoke-Worker $worker ($base+@('manifest',$manifest))
        if(($out|Where-Object {$_ -match '^FILE_RESULT .* OK '}).Count-ne$rows.Count){throw 'Missing successful manifest results'}
      }
    }
    $sw.Stop()
    $n=(Get-ChildItem $oi -File | Where-Object Extension -ne '.tsv').Count
    if($n-ne$Count -or (Get-ChildItem $ol -File).Count-ne$Count){throw "Output count mismatch: $mode $op"}
    $result=[pscustomobject]@{Operation=$op;Version=$mode;Images=$Count;Seconds=[Math]::Round($sw.Elapsed.TotalSeconds,3);Outputs=$n}
    $results+=$result;Write-Host ($result|ConvertTo-Json -Compress)
  }
  # Check all output labels match byte-for-byte, and representative encoded image bytes.
  foreach($label in Get-ChildItem "$run\${op}_old_labels" -File){
    if((Get-FileHash $label.FullName).Hash-ne(Get-FileHash "$run\${op}_new_labels\$($label.Name)").Hash){throw "Annotation differs: $($label.Name)"}
  }
  foreach($image in Get-ChildItem "$run\${op}_old_images" -File | Where-Object Extension -ne '.tsv' | Select-Object -First 10){
    if((Get-FileHash $image.FullName).Hash-ne(Get-FileHash "$run\${op}_new_images\$($image.Name)").Hash){throw "Image differs: $($image.Name)"}
  }
}
if(Test-Path $BaselineHalcon){
  foreach($mode in 'old','new'){
    $exe=if($mode-eq'old'){$BaselineHalcon}else{$halcon}
    $dest="$run\${mode}.hdict"
    $argv=@('task','Det','op','import','images',$imgs,'labels',$lbls,'classes',"$run\class_info.json",'output',$dest)
    if($mode-eq'new'){$argv+=@('fastSize','1')}
    $sw=[Diagnostics.Stopwatch]::StartNew();Invoke-Worker $exe $argv|Out-Null;$sw.Stop()
    $result=[pscustomobject]@{Operation='import';Version=$mode;Images=$Count;Seconds=[Math]::Round($sw.Elapsed.TotalSeconds,3);Outputs=$Count}
    $results+=$result;Write-Host ($result|ConvertTo-Json -Compress)
    $outdir="$run\export_$mode"
    $sw=[Diagnostics.Stopwatch]::StartNew();Invoke-Worker $exe @('task','Det','op','export','hdict',$dest,'output',$outdir)|Out-Null;$sw.Stop()
    $n=(Get-ChildItem "$outdir\images" -File).Count
    if($n-ne$Count){throw 'Conversion output count mismatch'}
    $result=[pscustomobject]@{Operation='export';Version=$mode;Images=$Count;Seconds=[Math]::Round($sw.Elapsed.TotalSeconds,3);Outputs=$n}
    $results+=$result;Write-Host ($result|ConvertTo-Json -Compress)
  }
  foreach($label in Get-ChildItem "$run\export_old\labels" -File){
    if((Get-FileHash $label.FullName).Hash-ne(Get-FileHash "$run\export_new\labels\$($label.Name)").Hash){throw 'Conversion label differs'}
  }
  if((Get-FileHash "$run\sample.jpg").Hash-ne(Get-FileHash "$run\export_new\images\00000.jpg").Hash){throw 'JPEG copy did not preserve bytes'}
}
$results|Export-Csv "$run\benchmark.csv" -NoTypeInformation -Encoding utf8
Write-Host "BENCHMARK PASS: $run"
