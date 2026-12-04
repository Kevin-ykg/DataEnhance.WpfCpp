$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot ('layout_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
New-Item -ItemType Directory -Path $run|Out-Null
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
$p=Start-Process -FilePath "$root\release\DataEnhance.exe" -WorkingDirectory "$root\release" -WindowStyle Hidden -PassThru
function Assert($c,$m){if(!$c){throw "ASSERT: $m"}}
try{
    Start-Sleep -Seconds 2
    $p.Refresh()
    Assert (!$p.HasExited -and $p.MainWindowHandle-ne0) 'WPF startup'
    $w=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    $screen=[Windows.Forms.Screen]::FromHandle($p.MainWindowHandle).WorkingArea
    $bounds=$w.Current.BoundingRectangle
    # A maximized HWND can include a few pixels of invisible resize frame.
    Assert ($bounds.Left-ge$screen.Left-16 -and $bounds.Top-ge$screen.Top-16 -and $bounds.Right-le$screen.Right+16 -and $bounds.Bottom-le$screen.Bottom+16) 'window fits working area'
    function Find([string]$name,$kind){
        $n=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
        $t=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$kind)
        $e=$w.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new($n,$t))
        if($null-eq$e){throw "UI element not found: $name"};return $e
    }
    $state=$w.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern)
    $state.SetWindowVisualState([Windows.Automation.WindowVisualState]::Normal)
    Start-Sleep -Milliseconds 400
    $transform=$w.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
    $width=[Math]::Min(800,$screen.Width-32);$height=[Math]::Min(600,$screen.Height-32)
    $transform.Resize($width,$height)
    $transform.Move($screen.Left+8,$screen.Top+8)
    Start-Sleep -Milliseconds 500
    $bounds=$w.Current.BoundingRectangle
    $names=@('HALCON 转 YOLO','YOLO 转 HALCON','图像裁切','数据增强','标注可视化')
    foreach($name in $names){
       $tab=Find $name ([Windows.Automation.ControlType]::TabItem)
       $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
       Start-Sleep -Milliseconds 120
       if($name -in @('图像裁切','数据增强')){
           $action=if($name -eq '图像裁切'){'开始裁切'}else{'开始数据增强'}
           $button=Find $action ([Windows.Automation.ControlType]::Button)
           $bb=$button.Current.BoundingRectangle
           Assert (!$button.Current.IsOffscreen -and $bb.Left-ge$bounds.Left -and $bb.Right-le$bounds.Right -and $bb.Top-ge$bounds.Top -and $bb.Bottom-le$bounds.Bottom) "fixed action visible: $action"
       }
    }
    # The embedded executable icon can be extracted; its 16–256px source is in Assets.
    Add-Type -AssemblyName System.Drawing
    $icon=[Drawing.Icon]::ExtractAssociatedIcon("$root\release\DataEnhance.exe")
    Assert ($null-ne$icon) 'executable icon'
    $icon.Dispose()
    $report="Window work area: $screen; resized bounds: $bounds; 5 tabs accessible; fixed actions visible; exe icon extracted."
    Set-Content "$run\results.txt" $report -Encoding utf8
    Write-Host "LAYOUT CHECKS PASSED: $report"
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();$null=$p.WaitForExit(2000);if(!$p.HasExited){Stop-Process -Id $p.Id}}
}
