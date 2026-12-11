$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot ('ui_background_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$env:DATAENHANCE_USER_DIR=Join-Path $run 'user'
$images="$run\images";$labels="$run\labels";$oi="$run\out_images";$ol="$run\out_labels"
New-Item -ItemType Directory -Path $images,$labels,$oi,$ol | Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$b=[Drawing.Bitmap]::new(1800,1400)
try{$b.Save("$images\a.png",[Drawing.Imaging.ImageFormat]::Png)}finally{$b.Dispose()}
foreach($n in 'b_empty_middle','c','d_empty','e_EMPTY'){
    Copy-Item "$images\a.png" "$images\$n.png"
}
foreach($n in 'a','b_empty_middle','c'){Set-Content "$labels\$n.txt" '0 0.5 0.5 0.3 0.3' -Encoding utf8}
# Negative samples are preserved byte-for-byte.
Set-Content "$labels\d_empty.txt" '' -Encoding utf8
Set-Content "$labels\e_EMPTY.txt" '' -Encoding utf8
$p=Start-Process "$root\release\DataEnhance.exe" -WorkingDirectory "$root\release" -WindowStyle Hidden -PassThru
try{
    Start-Sleep -Seconds 2;$p.Refresh()
    if($p.HasExited -or !$p.MainWindowHandle){throw 'WPF did not start'}
    $w=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    function Find([string]$name,$type){
        $n=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
        $t=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$type)
        $e=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new($n,$t))
        if(!$e){throw "Control not found: $name"};return $e
    }
    function FindSkipCheck {
        $c=$w.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::CheckBox)) | Where-Object {$_.Current.Name -match '保留.*empty.*不增强'} | Select-Object -First 1
        if(!$c){throw 'Retain-empty checkbox not found'}
        return $c
    }
    function SetField([string]$name,[string]$value){(Find $name ([Windows.Automation.ControlType]::Edit)).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)}
    function SelectTab([string]$name){(Find $name ([Windows.Automation.ControlType]::TabItem)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select();Start-Sleep -Milliseconds 100}
    function Button([string]$name){Find $name ([Windows.Automation.ControlType]::Button)}
    function InvokeButton([string]$name){(Button $name).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()}
    function Assert($condition,$message){if(!$condition){throw $message}}
    function WaitUntil([scriptblock]$condition,[int]$seconds=40){$deadline=[DateTime]::Now.AddSeconds($seconds);do{if(& $condition){return};Start-Sleep -Milliseconds 100}while([DateTime]::Now -lt $deadline);throw 'Timed out waiting for operation'}
    function HasText([string]$fragment){$w.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.Current.Name -like "*$fragment*"} | Select-Object -First 1}
    function ExpandAdvanced {
        $control=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'高级参数'))
        $control.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    }
    SelectTab '标注可视化'
    SetField '图像目录' $images;SetField '标签目录' $labels
    SelectTab '数据增强'
    ExpandAdvanced
    SetField '原始图像目录' $images;SetField '原始标签目录' $labels;SetField '输出图像目录' $oi;SetField '输出标签目录' $ol
    SetField '每张图像增强倍数' '100';SetField '并行图像数 (1-16)' '1'
    $check=FindSkipCheck
    $toggle=$check.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    Assert ($toggle.Current.ToggleState -eq [Windows.Automation.ToggleState]::On) 'default must retain negative samples'
    InvokeButton '开始数据增强'
    WaitUntil {(Button '停止任务').Current.IsEnabled}
    Assert (!(Find '每张图像增强倍数' ([Windows.Automation.ControlType]::Edit)).Current.IsEnabled) 'active parameters not locked'
    SelectTab '图像裁切'
    Assert (!(Button '开始裁切').Current.IsEnabled) 'second batch must be disabled'
    Assert ((Find '原始图像目录' ([Windows.Automation.ControlType]::Edit)).Current.IsEnabled) 'inactive page inputs locked'
    SelectTab '标注可视化'
    Assert ((Button '加载数据').Current.IsEnabled) 'preview disabled while augment runs'
    InvokeButton '加载数据'
    WaitUntil {HasText '对象：1'}
    Assert ((Button '停止任务').Current.IsEnabled) 'augmentation stopped prematurely'
    InvokeButton '下一张 (D) ▶'
    WaitUntil {HasText 'b_empty_middle.png'}
    WaitUntil {!(Button '停止任务').Current.IsEnabled} 120
    $oi=(Get-ChildItem $oi -Directory -Filter 'run_*').FullName
    $ol=(Get-ChildItem $ol -Directory -Filter 'run_*').FullName
    Assert ((Get-ChildItem $oi -File -Filter '*.png').Count -eq 302) 'wrong image output count'
    Assert ((Get-ChildItem $oi -File -Filter '*.origin.tsv').Count -eq 302) 'wrong origin record count'
    Assert ((Get-ChildItem $ol -File).Count -eq 302) 'wrong label output count'
    Assert (!(Get-ChildItem $oi -File | Where-Object {$_.Name -match '^[de]_empty_aug'})) 'suffix images were augmented'
    Assert ((Get-ChildItem $oi -Filter 'b_empty_middle_aug*.png').Count -eq 100) 'middle occurrence was incorrectly skipped'
    $log=Get-ChildItem "$env:DATAENHANCE_USER_DIR\logs" -Filter '*_Det_augment.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    Assert ((Get-Content $log.FullName -Raw -Encoding utf8) -match 'retained original _empty image') 'retention missing from log'
    foreach($n in 'd_empty','e_EMPTY'){
        Assert ((Get-FileHash "$images\$n.png").Hash -eq (Get-FileHash "$oi\$n.png").Hash) 'original image bytes changed'
        Assert ((Get-FileHash "$labels\$n.txt").Hash -eq (Get-FileHash "$ol\$n.txt").Hash) 'original label bytes changed'
    }
    SelectTab '数据增强'
    Assert ((Find '每张图像增强倍数' ([Windows.Automation.ControlType]::Edit)).Current.IsEnabled) 'parameters not restored'
    # All-skipped input is a normal no-op and remains restartable.
    $emptyImages="$run\only_empty_images";$emptyLabels="$run\only_empty_labels";$emptyOi="$run\only_empty_out_images";$emptyOl="$run\only_empty_out_labels"
    New-Item -ItemType Directory -Path $emptyImages,$emptyLabels,$emptyOi,$emptyOl|Out-Null
    Copy-Item "$images\d_empty.png" "$emptyImages\d_empty.png"
    SetField '原始图像目录' $emptyImages;SetField '原始标签目录' $emptyLabels;SetField '输出图像目录' $emptyOi;SetField '输出标签目录' $emptyOl
    (FindSkipCheck).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    InvokeButton '开始数据增强'
    WaitUntil {HasText '全部 1 张图像已跳过'}
    Assert ((Button '开始数据增强').Current.IsEnabled) 'all-skipped run cannot retry'
    Assert ((Get-ChildItem $emptyOi,$emptyOl -File).Count -eq 0) 'all-skipped run wrote output'
    # Checked again: copy the same suffix unchanged, without augmentation.
    Set-Content "$emptyLabels\d_empty.txt" '' -Encoding utf8
    $check=FindSkipCheck
    $check.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    SetField '每张图像增强倍数' '5'
    InvokeButton '开始数据增强'
    WaitUntil {(Get-ChildItem $emptyOi -File -Recurse -Filter '*.png').Count -eq 1}
    Assert ((Get-ChildItem $emptyOi -File -Recurse -Filter 'd_empty.png').Count -eq 1) 'original name not preserved'
    WaitUntil {!(Button '停止任务').Current.IsEnabled}
    # Tile with high output count: preview and cancellation remain available.
    $tileImages="$run\tile_input_images";$tileLabels="$run\tile_input_labels";$ti="$run\tile_out_images";$tl="$run\tile_out_labels"
    New-Item -ItemType Directory -Path $tileImages,$tileLabels,$ti,$tl|Out-Null
    foreach($n in 'a','b','c'){
        Copy-Item "$images\a.png" "$tileImages\$n.png"
        Copy-Item "$labels\a.txt" "$tileLabels\$n.txt"
    }
    SelectTab '图像裁切'
    ExpandAdvanced
    SetField '原始图像目录' $tileImages;SetField '原始标签目录' $tileLabels;SetField '输出图像目录' $ti;SetField '输出标签目录' $tl
    SetField '裁切宽度 (px)' '32';SetField '裁切高度 (px)' '32'
    SetField '水平重叠 (px)' '0';SetField '垂直重叠 (px)' '0';SetField '并行图像数 (1-4)' '1'
    InvokeButton '开始裁切'
    WaitUntil {(Button '停止任务').Current.IsEnabled}
    Assert (!(Find '裁切宽度 (px)' ([Windows.Automation.ControlType]::Edit)).Current.IsEnabled) 'tile inputs not locked'
    SelectTab '标注可视化'
    InvokeButton '加载数据'
    WaitUntil {HasText '对象：1'}
    Assert ((Button '停止任务').Current.IsEnabled) 'tile stopped prematurely'
    InvokeButton '停止任务'
    WaitUntil {HasText '已停止'}
    SelectTab '图像裁切'
    Assert ((Find '裁切宽度 (px)' ([Windows.Automation.ControlType]::Edit)).Current.IsEnabled) 'tile inputs not restored'
    $imageRun = Get-ChildItem -LiteralPath $ti -Directory -Filter 'run_*' | Select-Object -First 1
    $labelRun = Get-ChildItem -LiteralPath $tl -Directory -Filter 'run_*' | Select-Object -First 1
    if($imageRun -and $labelRun){
        $published = @(Get-ChildItem -LiteralPath $imageRun.FullName -File -Filter '*.png')
        $labels = @(Get-ChildItem -LiteralPath $labelRun.FullName -File -Filter '*.txt')
        Assert ($published.Count -eq $labels.Count) 'cancellation left unmatched image or label files'
        foreach($file in $published){
            Assert ((Test-Path -LiteralPath ($file.FullName+'.origin.tsv')) -and
                (Test-Path -LiteralPath (Join-Path $labelRun.FullName ($file.BaseName+'.txt')))) 'published crop lost its label or origin during cancellation'
        }
    }
    Write-Host "BACKGROUND AUGMENT / TILE / PREVIEW / SKIP EMPTY PASS: $run"
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();$null=$p.WaitForExit(2500);if(!$p.HasExited){Stop-Process -Id $p.Id}}
}
