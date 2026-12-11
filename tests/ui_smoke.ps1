$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot ('ui_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$env:DATAENHANCE_USER_DIR=Join-Path $run 'user'
$images="$run\images";$labels="$run\labels";$oi="$run\out_images";$ol="$run\out_labels"
New-Item -ItemType Directory -Path $images,$labels,$oi,$ol|Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$b=[Drawing.Bitmap]::new(80,80);$b.Save("$images\a.png",[Drawing.Imaging.ImageFormat]::Png);$b.Dispose()
Copy-Item "$images\a.png" "$images\c.png"
foreach($n in 'b','d'){Set-Content "$images\$n.jpg" 'invalid'}
foreach($n in 'a','b','c','d'){Set-Content "$labels\$n.txt" '0 0.5 0.5 0.5 0.5' -Encoding utf8}
$p=Start-Process -FilePath "$root\release\DataEnhance.exe" -WorkingDirectory "$root\release" -WindowStyle Hidden -PassThru
try{
    Start-Sleep -Seconds 2;$p.Refresh();if($p.HasExited -or $p.MainWindowHandle-eq0){throw 'WPF did not start'}
    $w=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    function Find([string]$name,$kind,$scope=$w){
        $n=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
        $t=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$kind)
        $cond=[Windows.Automation.AndCondition]::new($n,$t)
        $e=$scope.FindFirst([Windows.Automation.TreeScope]::Descendants,$cond)
        if($null-eq$e){throw "UI element not found: $name"};return $e
    }
    foreach($name in @('HALCON 转 YOLO','YOLO 转 HALCON','图像裁切','数据增强','标注可视化')){Find $name ([Windows.Automation.ControlType]::TabItem)|Out-Null}
    $tab=Find '图像裁切' ([Windows.Automation.ControlType]::TabItem)
    $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 500
    function SetField([string]$name,[string]$value){
        $e=Find $name ([Windows.Automation.ControlType]::Edit)
        $e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
    }
    SetField '原始图像目录' $images; SetField '原始标签目录' $labels; SetField '输出图像目录' $oi; SetField '输出标签目录' $ol
    function InvokeButton($name,$scope=$w){
        (Find $name ([Windows.Automation.ControlType]::Button) $scope).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    function WaitFor([scriptblock]$ready,[string]$description){
        $end=[DateTime]::Now.AddSeconds(25)
        do{if(& $ready){return};Start-Sleep -Milliseconds 120}while([DateTime]::Now -lt $end)
        throw "Timed out: $description"
    }
    function ResultDialog{
        $condition=[Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'批处理结果'),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$p.Id))
        [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Children,$condition) ??
            $w.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
    }
    # The second label is Seg, while the selected task is Det. The whole batch must stop
    # before the first valid image is written, and the user can retry after correction.
    Set-Content "$labels\c.txt" '0 0.1 0.1 0.8 0.1 0.5 0.8' -Encoding utf8
    $start=Find '开始裁切' ([Windows.Automation.ControlType]::Button)
    $start.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $deadline=[DateTime]::Now.AddSeconds(15)
    $dialog=$null
    do {
        Start-Sleep -Milliseconds 200
        $cond=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'处理错误')
        $dialog=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,$cond)
        if(!$dialog){
            $dialog=[Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Children,
                [Windows.Automation.AndCondition]::new($cond,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$p.Id)))
        }
    } while(!$dialog -and [DateTime]::Now -lt $deadline)
    if(!$dialog){throw 'Task mismatch dialog did not appear'}
    $texts=$dialog.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
    $message=($texts | ForEach-Object {$_.Current.Name}) -join ' '
    if($message -notmatch '标注数据类型与本页选择的任务类型不一致' -or $message -notmatch 'Seg' -or $message -notmatch 'c.txt'){
        throw "Unexpected mismatch message: $message"
    }
    if((Get-ChildItem $oi,$ol -File).Count -ne 0){throw 'Mismatch generated output'}
    $button=$dialog.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Button))
    if($button){
        $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }else{
        # In a hidden test window the native message box button can appear as a Pane.
        Add-Type -Namespace TestUI -Name Native -MemberDefinition '[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr h, uint msg, System.IntPtr w, System.IntPtr l);'
        $button=$texts | Where-Object {$_.Current.Name -match '^(确定|确认|OK)$'} | Select-Object -First 1
        if(!$button -or ![TestUI.Native]::PostMessage([IntPtr]$button.Current.NativeWindowHandle,0xF5,[IntPtr]0,[IntPtr]0)){throw 'Could not dismiss mismatch dialog'}
    }
    Start-Sleep -Seconds 1
    if(!(Find '开始裁切' ([Windows.Automation.ControlType]::Button)).Current.IsEnabled){throw 'Mismatch must allow retry'}
    Set-Content "$labels\c.txt" '0 0.5 0.5 0.5 0.5' -Encoding utf8
    $start=Find '开始裁切' ([Windows.Automation.ControlType]::Button)
    $start.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $timeout=[DateTime]::Now.AddSeconds(30)
    do{Start-Sleep -Milliseconds 250;$files=Get-ChildItem -File -Recurse $ol}while($files.Count-lt2 -and [DateTime]::Now-lt$timeout)
    Start-Sleep -Seconds 1
    $first=(Get-ChildItem -Directory $ol -Filter 'run_*').FullName
    if(!(Test-Path "$first\a_x0_y0.txt") -or !(Test-Path "$first\c_x0_y0.txt")){throw 'Valid files did not complete'}
    if((Get-ChildItem -File $first).Count-ne2){throw 'Unexpected output count'}
    $log=Get-ChildItem "$env:DATAENHANCE_USER_DIR\logs" -Filter '*_Det_tile.log' | Sort-Object LastWriteTime -Descending|Select-Object -First 1
    $text=Get-Content $log.FullName -Raw -Encoding UTF8
    if($text-notmatch'失败：b' -or $text-notmatch'成功 2，失败 2'){throw "Batch summary mismatch: $text"}
    $originalHashes=(Get-ChildItem $first -File | Get-FileHash).Hash -join ','
    $repair=[Drawing.Bitmap]::new(80,80)
    try{$repair.Save("$images\b.jpg",[Drawing.Imaging.ImageFormat]::Jpeg)}finally{$repair.Dispose()}
    SetField '裁切宽度 (px)' '64'
    SetField '水平重叠 (px)' '0'
    InvokeButton '重试失败项'
    WaitFor {ResultDialog} 'retry picker'
    $retryDialog=ResultDialog
    $entry=$retryDialog.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::DataItem))
    if(!$entry){throw 'Failure list is empty'}
    $entry.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    InvokeButton '重试所选文件' $retryDialog
    WaitFor { (Get-ChildItem $ol -File -Recurse -Filter 'b_x0_y0.txt').Count -eq 1 } 'retry output'
    WaitFor {(Find '开始裁切' ([Windows.Automation.ControlType]::Button)).Current.IsEnabled} 'retry completion'
    $retry=(Get-ChildItem -Directory $ol -Filter 'retry_*').FullName
    if((Get-ChildItem $retry -File).Count -ne 1){throw 'Retry did not isolate the selected source or reuse original parameters'}
    if(!(Find '重试失败项' ([Windows.Automation.ControlType]::Button)).Current.IsEnabled){throw 'Unselected failure was lost'}
    if(((Get-ChildItem $first -File | Get-FileHash).Hash -join ',') -ne $originalHashes){throw 'Original outputs changed'}
    InvokeButton '开始裁切'
    WaitFor {(Get-ChildItem $ol -Directory -Filter 'run_*').Count -eq 2 -and
        (Find '开始裁切' ([Windows.Automation.ControlType]::Button)).Current.IsEnabled} 'second run'
    InvokeButton '试跑最多 3 张'
    WaitFor {ResultDialog} 'trial comparison'
    $trialDialog=ResultDialog
    $trial=(Get-ChildItem $oi -Directory -Filter 'trial_*').FullName
    if((Get-ChildItem $trial -Directory).Count -ne 3){throw 'Trial did not limit itself to three source images'}
    WaitFor { (Find '试跑输出' ([Windows.Automation.ControlType]::ComboBox) $trialDialog).Current.IsEnabled } 'trial outputs'
    $previewText = $trialDialog.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) |
        ForEach-Object { $_.Current.Name }
    if(!($previewText -match 'a\.png · 1 个对象') -or !($previewText -match 'a_x0_y0\.png · 1 个对象')){
        throw "Trial did not render both annotated images: $previewText"
    }
    InvokeButton '关闭' $trialDialog
    WaitFor { !(ResultDialog) } 'close the crop trial comparison'
    $augmentTab=Find '数据增强' ([Windows.Automation.ControlType]::TabItem)
    $augmentTab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    SetField '原始图像目录' $images; SetField '原始标签目录' $labels; SetField '输出图像目录' $oi; SetField '输出标签目录' $ol
    SetField '每张图像增强倍数' '2'
    InvokeButton '试跑最多 3 张'
    WaitFor {ResultDialog} 'augmentation trial comparison'
    $trialDialog=ResultDialog
    $trials=@(Get-ChildItem $oi -Directory -Filter 'trial_*')
    $augTrial=$trials | Where-Object FullName -ne $trial
    if($trials.Count -ne 2 -or (Get-ChildItem $augTrial.FullName -Directory).Count -ne 3 -or
       (Get-ChildItem $augTrial.FullName -File -Recurse | Where-Object Extension -in '.png','.jpg').Count -ne 6 -or
       (Get-ChildItem $augTrial.FullName -File -Recurse -Filter '*.origin.tsv').Count -ne 6){throw 'Augmentation trial outputs or origins were incorrect'}
    WaitFor { (Find '试跑输出' ([Windows.Automation.ControlType]::ComboBox) $trialDialog).Current.IsEnabled } 'augmentation trial outputs'
    InvokeButton '关闭' $trialDialog
    Set-Content "$run\results.txt" $text -Encoding utf8
    Write-Host "WPF UI / independent runs / selective retry / three-image comparison PASS: $run"
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();$null=$p.WaitForExit(2000);if(!$p.HasExited){Stop-Process -Id $p.Id}}
}
