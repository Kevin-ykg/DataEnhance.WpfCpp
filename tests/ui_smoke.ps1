$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot ('ui_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
$images="$run\images";$labels="$run\labels";$oi="$run\out_images";$ol="$run\out_labels"
New-Item -ItemType Directory -Path $images,$labels,$oi,$ol|Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$b=[Drawing.Bitmap]::new(80,80);$b.Save("$images\a.png",[Drawing.Imaging.ImageFormat]::Png);$b.Dispose()
Copy-Item "$images\a.png" "$images\c.png";Set-Content "$images\b.jpg" 'invalid'
foreach($n in 'a','b','c'){Set-Content "$labels\$n.txt" '0 0.5 0.5 0.5 0.5' -Encoding utf8}
$p=Start-Process -FilePath "$root\release\DataEnhance.exe" -WorkingDirectory "$root\release" -WindowStyle Hidden -PassThru
try{
    Start-Sleep -Seconds 2;$p.Refresh();if($p.HasExited -or $p.MainWindowHandle-eq0){throw 'WPF did not start'}
    $w=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    function Find([string]$name,$kind){
        $n=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
        $t=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$kind)
        $cond=[Windows.Automation.AndCondition]::new($n,$t)
        $e=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,$cond)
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
    SetField '并行图像数 (1-4)' '2'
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
    if($message -notmatch '标注数据类型与左上角选择的任务类型不一致' -or $message -notmatch 'Seg' -or $message -notmatch 'c.txt'){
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
    do{Start-Sleep -Milliseconds 250;$files=Get-ChildItem -File $ol}while($files.Count-lt2 -and [DateTime]::Now-lt$timeout)
    Start-Sleep -Seconds 1
    if(!(Test-Path "$ol\a_x0_y0.txt") -or !(Test-Path "$ol\c_x0_y0.txt")){throw 'Valid files did not complete'}
    if((Get-ChildItem -File $ol).Count-ne2){throw 'Unexpected output count'}
    $log=Get-ChildItem "$root\release\logs" -Filter '*_Det_tile.log' | Sort-Object LastWriteTime -Descending|Select-Object -First 1
    $text=Get-Content $log.FullName -Raw -Encoding UTF8
    if($text-notmatch'失败：b' -or $text-notmatch'成功 2，失败 1'){throw "Batch summary mismatch: $text"}
    $start=Find '开始裁切' ([Windows.Automation.ControlType]::Button)
if($start.Current.IsEnabled){throw 'Finished action must be disabled'}
SetField '水平重叠 (px)' '0'
if($start.Current.IsEnabled){throw 'Changing numeric parameters alone must not unlock action'}
$reloaded="$run\new_out_images";New-Item -ItemType Directory -Path $reloaded|Out-Null
SetField '输出图像目录' $reloaded
Start-Sleep -Milliseconds 250
$start=Find '开始裁切' ([Windows.Automation.ControlType]::Button)
if(!$start.Current.IsEnabled){throw 'Path change must unlock completed action'}
Set-Content "$run\results.txt" ($text+"`nCompleted action disabled; numeric edit did not unlock; path edit unlocked.") -Encoding utf8
    Write-Host "WPF UI / two parallel workers / fault recovery PASS: $run"
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();$null=$p.WaitForExit(2000);if(!$p.HasExited){Stop-Process -Id $p.Id}}
}
