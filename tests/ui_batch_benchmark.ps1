param([string]$FixtureRoot)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(!$FixtureRoot){$FixtureRoot=(Get-ChildItem $PSScriptRoot -Directory -Filter 'bench_small_*'|Sort-Object Name -Descending|Select-Object -First 1).FullName}
if(!(Test-Path "$FixtureRoot\images") -or !(Test-Path "$FixtureRoot\labels")){throw 'Run batch_benchmark.ps1 first or specify a valid fixture'}
$count=(Get-ChildItem "$FixtureRoot\images" -File).Count
$run=Join-Path $PSScriptRoot ('ui_batch_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$oi="$run\images";$ol="$run\labels";New-Item -ItemType Directory -Path $oi,$ol|Out-Null
Add-Type -AssemblyName UIAutomationClient;Add-Type -AssemblyName UIAutomationTypes
$p=Start-Process -FilePath "$root\release\DataEnhance.exe" -WorkingDirectory "$root\release" -WindowStyle Hidden -PassThru
try{
    Start-Sleep -Seconds 2;$p.Refresh();if($p.HasExited -or $p.MainWindowHandle-eq0){throw 'App did not start'}
    $w=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    function Find([string]$name,$kind){
        $a=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
        $b=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$kind)
        $e=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new($a,$b))
        if(!$e){throw "UI not found: $name"};return $e
    }
    function Select-Tab($name){(Find $name ([Windows.Automation.ControlType]::TabItem)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select();Start-Sleep -Milliseconds 200}
    function Field($name,$value){(Find $name ([Windows.Automation.ControlType]::Edit)).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)}
    Select-Tab 'YOLO 转 HALCON'
    $classBox=Find '类别信息文件' ([Windows.Automation.ControlType]::Edit)
    if($classBox.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value-ne''){throw 'Placeholder must not be actual input'}
    $hint=Find 'class_info.json  示例：{"class_ids":[0,1],"class_names":["A","B"]}' ([Windows.Automation.ControlType]::Text)
    if($hint.Current.IsOffscreen){throw 'Class format placeholder not visible'}
    Select-Tab '图像裁切'
    Field '原始图像目录' "$FixtureRoot\images";Field '原始标签目录' "$FixtureRoot\labels";Field '输出图像目录' $oi;Field '输出标签目录' $ol
    Field '裁切宽度 (px)' '256';Field '裁切高度 (px)' '256';Field '水平重叠 (px)' '0';Field '垂直重叠 (px)' '0';Field '并行图像数 (1-4)' '2';Field '最小面积 (px²)' '1'
    $start=Find '开始裁切' ([Windows.Automation.ControlType]::Button)
    $before=Get-Date
    $timer=[Diagnostics.Stopwatch]::StartNew()
    $start.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $deadline=[DateTime]::Now.AddSeconds(90)
    $summary=''
    do{
      Start-Sleep -Milliseconds 200
      $last=Get-ChildItem "$root\release\logs" -Filter '*_Det_tile.log'|Where-Object LastWriteTime -ge $before|Sort-Object LastWriteTime -Descending|Select-Object -First 1
      if($last){$summary=(Get-Content -LiteralPath $last.FullName -Tail 2 -Encoding utf8 -ErrorAction SilentlyContinue)-join "`n"}
    }while($summary-notmatch"结束：成功 $count，失败 0" -and [DateTime]::Now-lt$deadline)
    $timer.Stop()
    if($summary-notmatch"结束：成功 $count，失败 0"){throw "Batch did not complete: $summary"}
    if((Get-ChildItem $oi -File).Count-ne$count -or (Get-ChildItem $ol -File).Count-ne$count){throw 'Output count mismatch'}
    if($start.Current.IsEnabled){throw 'Completed button is not disabled'}
    $report="UI benchmark, $count images, 2 lanes, $([Math]::Round($timer.Elapsed.TotalSeconds,2)) s; class watermark visible, output counts verified."
    Set-Content "$run\results.txt" ($report+"`n"+$summary) -Encoding utf8
    Write-Host $report;Write-Host $summary
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();$null=$p.WaitForExit(2500);if(!$p.HasExited){Stop-Process -Id $p.Id}}
}
