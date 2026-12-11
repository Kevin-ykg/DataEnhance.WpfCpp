param(
    [int]$Count=240,
    [int]$AugmentCount=5,
    [int[]]$NewWorkers=@(2,4,8,12,16),
    [int[]]$BaselineWorkers=@(2,4),
    [string]$BaselineWorker
)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(!$BaselineWorker){$BaselineWorker="$root\build\perf-baseline-v2\VisionWorker.exe"}
$newWorker="$root\release\VisionWorker.exe"
if(!(Test-Path $newWorker)){throw 'Build release first'}
$run=Join-Path $PSScriptRoot ('bench_aug_parallel_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$imgs="$run\images";$lbls="$run\labels";New-Item -ItemType Directory -Path $imgs,$lbls|Out-Null
Add-Type -AssemblyName System.Drawing
# 640x640 structured, moderately textured sample, real JPEG encode/warp/label work.
$bitmap=[Drawing.Bitmap]::new(640,640)
$g=[Drawing.Graphics]::FromImage($bitmap)
$g.Clear([Drawing.Color]::SlateGray)
for($i=0;$i-lt640;$i+=5){$g.DrawLine([Drawing.Pens]::LightGray,0,$i,639,639-$i)}
for($i=0;$i-lt10;$i++){ $g.FillRectangle([Drawing.Brushes]::DimGray,30+56*$i,30+40*$i,60,78)}
$g.FillRectangle([Drawing.Brushes]::OrangeRed,240,240,160,160)
$g.Dispose();$bitmap.Save("$run\sample.jpg",[Drawing.Imaging.ImageFormat]::Jpeg);$bitmap.Dispose()
for($i=0;$i-lt$Count;$i++){
    $stem='{0:D5}'-f$i
    Copy-Item "$run\sample.jpg" "$imgs\$stem.jpg"
    Set-Content "$lbls\$stem.txt" "0 0.5 0.5 0.25 0.25" -Encoding utf8
}
$files=Get-ChildItem $imgs -File|Sort-Object Name
function Run-Sample([string]$exe,[string]$version,[int]$workers,[int]$maxChunk){
    $output="$run\${version}_$workers"
    $oi="$output\images";$ol="$output\labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
    $sw=[Diagnostics.Stopwatch]::StartNew()
    $chunk=[Math]::Max(1,[Math]::Min($maxChunk,[Math]::Ceiling($Count/[double]$workers)))
    $queue=[Collections.Generic.Queue[string]]::new()
    for($i=0;$i-lt$Count;$i+=$chunk){
        $manifest="$output\batch_$i.batch"
        $rows=[Collections.Generic.List[string]]::new()
        for($j=$i;$j-lt[Math]::Min($i+$chunk,$Count);$j++){
            $f=$files[$j]
            $rows.Add("$j`t$($f.FullName)`t$lbls\$($f.BaseName).txt`t$oi`t$ol")
        }
        [IO.File]::WriteAllLines($manifest,$rows,[Text.UTF8Encoding]::new($false))
        $queue.Enqueue($manifest)
    }
    $running=[Collections.Generic.List[object]]::new()
    $countOk=0;$made=0;$peakBytes=0L
    try{
        while($queue.Count -gt 0 -or $running.Count -gt 0){
            while($queue.Count-gt0 -and $running.Count-lt$workers){
                $manifest=$queue.Dequeue()
                $si=[Diagnostics.ProcessStartInfo]::new($exe);$si.UseShellExecute=$false;$si.CreateNoWindow=$true
                $si.RedirectStandardOutput=$true;$si.RedirectStandardError=$true
                $si.StandardOutputEncoding=[Text.Encoding]::UTF8;$si.StandardErrorEncoding=[Text.Encoding]::UTF8
                $si.Environment['OPENCV_LOG_LEVEL']='WARN'
                foreach($backend in 'ONETBB','TBB','OPENMP'){$si.Environment["OPENCV_PARALLEL_PRIORITY_$backend"]='0'}
                # Same operation settings as the WPF defaults, including random combinations.
                foreach($arg in @('op','augment','task','Det','count',"$AugmentCount",'minArea','10','seed','42','manifest',$manifest)){
                    $si.ArgumentList.Add($arg)
                }
                $proc=[Diagnostics.Process]::Start($si)
                $running.Add([pscustomobject]@{Process=$proc;Out=$proc.StandardOutput.ReadToEndAsync();Err=$proc.StandardError.ReadToEndAsync()})
            }
            $memory=0L
            for($i=$running.Count-1;$i-ge0;$i--){
                $entry=$running[$i];$proc=$entry.Process
                if($proc.HasExited){
                    $proc.WaitForExit();$stdout=$entry.Out.GetAwaiter().GetResult();$stderr=$entry.Err.GetAwaiter().GetResult()
                    if($proc.ExitCode-ne0 -or $stdout-match'(?m)^FILE_RESULT \d+ (ERROR|CANCEL)'){throw "$version $workers worker failed: $stdout $stderr"}
                    $matches=[regex]::Matches($stdout,'(?m)^FILE_RESULT \d+ OK (\d+)')
                    $countOk+=$matches.Count
                    foreach($m in $matches){$made+=[int]$m.Groups[1].Value}
                    $proc.Dispose();$running.RemoveAt($i)
                }else{
                    try{$proc.Refresh();$memory+=$proc.WorkingSet64}catch{}
                }
            }
            $peakBytes=[Math]::Max($peakBytes,$memory)
            if($running.Count-gt0){Start-Sleep -Milliseconds 10}
        }
    }finally{
        foreach($entry in $running){try{if(!$entry.Process.HasExited){$entry.Process.Kill()}}finally{$entry.Process.Dispose()}}
    }
    $sw.Stop()
    $expected=$Count*$AugmentCount
    if($countOk-ne$Count -or $made-ne$expected -or (Get-ChildItem $oi -File | Where-Object Extension -ne '.tsv').Count-ne$expected -or (Get-ChildItem $ol -File).Count-ne$expected){throw 'Output count mismatch'}
    $result=[pscustomobject]@{Version=$version;Workers=$workers;SourceImages=$Count;Outputs=$made;Seconds=[Math]::Round($sw.Elapsed.TotalSeconds,3);ImagesPerSecond=[Math]::Round($made/$sw.Elapsed.TotalSeconds,1);SampledWorkerWorkingSetMiB=[Math]::Round($peakBytes/1MB,1)}
    Write-Host ($result|ConvertTo-Json -Compress)
    return $result
}
$results=@()
if(Test-Path $BaselineWorker){
    foreach($workers in $BaselineWorkers){$results+=Run-Sample $BaselineWorker 'baseline' $workers 64}
}
foreach($workers in $NewWorkers){$results+=Run-Sample $newWorker 'new' $workers 32}
# Parallelism and scratch-buffer reuse must not change generated samples or labels.
$reference=if(Test-Path "$run\baseline_2"){ "$run\baseline_2" }else{"$run\new_$($NewWorkers[0])"}
$referenceLabels=Get-ChildItem "$reference\labels" -File|Sort-Object Name
$refHashes=@{};foreach($f in $referenceLabels){$refHashes[$f.Name]=(Get-FileHash $f.FullName).Hash}
$referenceImages=Get-ChildItem "$reference\images" -File | Where-Object Extension -ne '.tsv' | Sort-Object Name | Select-Object -First 30
$imageHashes=@{};foreach($f in $referenceImages){$imageHashes[$f.Name]=(Get-FileHash $f.FullName).Hash}
foreach($result in $results){
    $directory="$run\$($result.Version)_$($result.Workers)"
    if($directory-eq$reference){continue}
    foreach($f in Get-ChildItem "$directory\labels" -File){
        if(!$refHashes.ContainsKey($f.Name)-or (Get-FileHash $f.FullName).Hash-ne$refHashes[$f.Name]){throw "Annotation differs: $directory $($f.Name)"}
    }
    foreach($name in $imageHashes.Keys){if((Get-FileHash "$directory\images\$name").Hash-ne$imageHashes[$name]){throw "Image differs: $directory $name"}}
}
$results|Export-Csv "$run\benchmark.csv" -NoTypeInformation -Encoding utf8
Write-Host "AUGMENT PARALLEL BENCHMARK PASS: $run; all labels and 30 JPEG samples match."
