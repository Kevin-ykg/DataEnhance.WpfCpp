param([int]$Repeats=3)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$old=Split-Path $root -Parent
$run=Join-Path $PSScriptRoot ('bench_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
New-Item -ItemType Directory -Path "$run\images","$run\labels"|Out-Null
$py=(Get-Command python).Source
$img="$run\images\bench.jpg";$label="$run\labels\bench.txt"
# Generate an industrial-sized repeatable RGB test image and 100 boxes.
& $py -B -c "import cv2,numpy as np,sys; rng=np.random.default_rng(42); im=rng.integers(0,256,(3072,4096,3),dtype=np.uint8);cv2.imencode('.jpg',im,[cv2.IMWRITE_JPEG_QUALITY,95])[1].tofile(sys.argv[1]); f=open(sys.argv[2],'w',encoding='utf-8'); f.writelines('0 %.6f %.6f %.6f %.6f\n'%(x,y,.035,.035) for x,y in rng.uniform(.1,.9,(100,2)));f.close()" $img $label
if($LASTEXITCODE-ne0){throw 'Synthetic data generation failed'}
function Bench([string]$exe,[string[]]$args2,[string]$tag,[string]$outputDir){
    $si=[Diagnostics.ProcessStartInfo]::new($exe);$si.UseShellExecute=$false;$si.CreateNoWindow=$true;$si.RedirectStandardOutput=$true;$si.RedirectStandardError=$true
    foreach($a in $args2){$si.ArgumentList.Add($a)}
    $p=[Diagnostics.Process]::new();$p.StartInfo=$si;$sw=[Diagnostics.Stopwatch]::StartNew();$null=$p.Start()
    $stdout=$p.StandardOutput.ReadToEndAsync();$stderr=$p.StandardError.ReadToEndAsync()
    $peak=0L;$priv=0L
    while(!$p.HasExited){try{$p.Refresh();$peak=[Math]::Max($peak,$p.WorkingSet64);$priv=[Math]::Max($priv,$p.PrivateMemorySize64)}catch{};Start-Sleep -Milliseconds 10}
    $sw.Stop();$p.WaitForExit()
    if($p.ExitCode-ne0){throw "$tag failed: $($stderr.Result)"}
    $p.Dispose()
    [pscustomobject]@{Implementation=$tag;WallMs=$sw.ElapsedMilliseconds;PeakWorkingSetMiB=[Math]::Round($peak/1MB,1);PeakPrivateMiB=[Math]::Round($priv/1MB,1);Outputs=(Get-ChildItem -File $outputDir).Count}
}
$results=@()
for($i=1;$i-le$Repeats;$i++){
    foreach($kind in @('Python','Cpp')){
        $base="$run\${kind}_$i";$oi="$base\images";$ol="$base\labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
        if($kind-eq'Python'){
            $results+=Bench $py @('-B',"$old\TileYoloDet.py",'--images_dir',"$run\images",'--labels_dir',"$run\labels",'--out_images_dir',$oi,'--out_labels_dir',$ol,'--tile_w','640','--tile_h','640','--stride_w','600','--stride_h','600','--min_area','100') $kind $oi
        }else{
            $results+=Bench "$root\release\VisionWorker.exe" @('task','Det','op','tile','image',$img,'label',$label,'outImages',$oi,'outLabels',$ol,'width','640','height','640','strideX','600','strideY','600','minArea','100') $kind $oi
        }
    }
}
$results | Export-Csv "$run\benchmark.csv" -NoTypeInformation -Encoding utf8
$results | Format-Table -AutoSize
Write-Host "Benchmark files: $run"
