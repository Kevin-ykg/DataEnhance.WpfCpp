param([string]$SplitFixture)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot ('layout_'+(Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
New-Item -ItemType Directory -Path $run|Out-Null
$env:DATAENHANCE_USER_DIR=Join-Path $run 'user'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
$p=Start-Process -FilePath "$root\release\DataEnhance.exe" -WorkingDirectory "$root\release" -WindowStyle Hidden -PassThru
function Assert($c,$m){if(!$c){throw "ASSERT: $m"}}
try{
    $deadline=[DateTime]::UtcNow.AddSeconds(10)
    $state=$null
    do{
        Start-Sleep -Milliseconds 200
        $p.Refresh()
        if($p.HasExited){break}
        if($p.MainWindowHandle-ne0 -and $p.MainWindowTitle -like 'YOLO 数据处理工具集*'){
            $w=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
            $null=$w.TryGetCurrentPattern([Windows.Automation.WindowPattern]::Pattern,[ref]$state)
        }
    }until($state -or [DateTime]::UtcNow-ge$deadline)
    Assert ($null-ne$state) 'WPF window automation startup'
    $screen=[Windows.Forms.Screen]::FromHandle($p.MainWindowHandle).WorkingArea
    $bounds=$w.Current.BoundingRectangle
    # A maximized HWND can include a few pixels of invisible resize frame.
    Assert ($bounds.Left-ge$screen.Left-16 -and $bounds.Top-ge$screen.Top-16 -and $bounds.Right-le$screen.Right+16 -and $bounds.Bottom-le$screen.Bottom+16) 'window fits working area'
    function Find([string]$name,$kind,$scope=$w){
        $n=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name)
        $t=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$kind)
        $e=$scope.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new($n,$t))
        if($null-eq$e){throw "UI element not found: $name"};return $e
    }
    $state.SetWindowVisualState([Windows.Automation.WindowVisualState]::Normal)
    Start-Sleep -Milliseconds 400
    $transform=$w.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
    $width=[Math]::Min(800,$screen.Width-32);$height=[Math]::Min(600,$screen.Height-32)
    $transform.Resize($width,$height)
    $transform.Move($screen.Left+8,$screen.Top+8)
    Start-Sleep -Milliseconds 500
    $bounds=$w.Current.BoundingRectangle
    function Select-Tab([string]$name){
        $tab=Find $name ([Windows.Automation.ControlType]::TabItem)
        $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 120
        return $tab
    }
    function Read-Task($combo){
        $combo.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()[0].Current.Name
    }
    function Select-Task($combo,[string]$name){
        $expand=$combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $expand.Expand()
        try{
            (Find $name ([Windows.Automation.ControlType]::ListItem) $combo).
                GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        }finally{
            if($expand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded){$expand.Collapse()}
        }
    }
    $comboType=[Windows.Automation.ControlType]::ComboBox
    $tile=Select-Tab '图像裁切'
    $combo=Find '任务类型' $comboType
    Assert ($combo.Current.BoundingRectangle.Top -ge $tile.Current.BoundingRectangle.Bottom) 'task selector is inside the crop page'
    Select-Task $combo 'Obb · 旋转框'
    Assert (!(Find 'OBB 角度单位' $comboType).Current.IsOffscreen) 'OBB options follow the page task'
    $null=Select-Tab '数据增强'
    $combo=Find '任务类型' $comboType
    Assert ((Read-Task $combo) -eq 'Det · 目标检测') 'augmentation has its own default task'
    Select-Task $combo 'Seg · 实例分割'
    $null=Select-Tab '图像裁切'
    Assert ((Read-Task (Find '任务类型' $comboType)) -eq 'Obb · 旋转框') 'crop task survives navigation independently'
    $null=Select-Tab '标注可视化'
    Assert ((Read-Task (Find '任务类型' $comboType)) -eq 'Det · 目标检测') 'visualization has its own default task'
    if($SplitFixture){
        $null=Select-Tab '划分数据集'
        function Invoke-Button($scope,[string]$name){
            (Find $name ([Windows.Automation.ControlType]::Button) $scope).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
        function Set-Field($scope,[string]$name,[string]$value){
            $edit=Wait-Element $scope $name ([Windows.Automation.ControlType]::Edit)
            $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
        }
        function Wait-Element($scope,[string]$name,$kind){
            $until=[DateTime]::UtcNow.AddSeconds(15)
            do{
                try{return Find $name $kind $scope}catch{Start-Sleep -Milliseconds 100}
            }while([DateTime]::UtcNow-lt$until)
            throw "UI element did not appear: $name"
        }
        Assert (!(Find '带入当前标注数据' ([Windows.Automation.ControlType]::Button)).Current.IsEnabled) 'split starts without an annotation dataset'
        Invoke-Button $w '添加来源…'
        $sources=Wait-Element $w '添加划分来源' ([Windows.Automation.ControlType]::Window)
        $sourceImages=(Resolve-Path -LiteralPath "$SplitFixture\images").Path
        Set-Field $sources '图像目录或文件' $sourceImages
        Invoke-Button $sources '打开'
        Set-Field $w '输出位置' $run
        Set-Field $w '训练集比例' '60'
        Set-Field $w '随机种子' '19'
        Invoke-Button $w '划分并导出'
        $until=[DateTime]::UtcNow.AddSeconds(20)
        do{
            $dataset=Get-ChildItem -LiteralPath $run -Directory -Filter 'YOLO_split_*' | Select-Object -First 1
            if($dataset){break}
            Start-Sleep -Milliseconds 100
        }while([DateTime]::UtcNow-lt$until)
        Assert ($dataset -and (Test-Path -LiteralPath "$($dataset.FullName)\data.yaml")) 'desktop split published data.yaml'
        $summary=Get-Content -LiteralPath "$($dataset.FullName)\split-summary.json" | ConvertFrom-Json
        Assert ($summary.seed-eq19 -and $summary.trainFraction-eq0.6) 'desktop options reached the split service'
        $null=Select-Tab '图像标注'
        Invoke-Button $w '打开数据…'
        $open=Wait-Element $w '打开标注数据' ([Windows.Automation.ControlType]::Window)
        $oneImage=(Get-ChildItem -LiteralPath $sourceImages -File |
            Where-Object Extension -in '.jpg','.jpeg','.png','.bmp','.tif','.tiff' | Select-Object -First 1).FullName
        Set-Field $open '图像目录或文件' $oneImage
        Invoke-Button $open '打开'
        $null=Select-Tab '划分数据集'
        $carry=Find '带入当前标注数据' ([Windows.Automation.ControlType]::Button)
        $until=[DateTime]::UtcNow.AddSeconds(15)
        while(!$carry.Current.IsEnabled -and [DateTime]::UtcNow -lt $until){Start-Sleep -Milliseconds 100}
        Assert $carry.Current.IsEnabled 'current annotation can be brought into the split page'
        Invoke-Button $w '带入当前标注数据'
        $list=Find '划分来源' ([Windows.Automation.ControlType]::List)
        $null=Wait-Element $list "Det · $oneImage" ([Windows.Automation.ControlType]::ListItem)
        Write-Host 'DESKTOP TRAINING SPLIT PASSED'
    }
    $names=@('图像标注','HALCON 转 YOLO','YOLO 转 HALCON','图像裁切','数据增强','标注可视化','划分数据集')
    $tabCondition=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
        [Windows.Automation.ControlType]::TabItem)
    $actual=@($w.FindAll([Windows.Automation.TreeScope]::Descendants,$tabCondition) |
        ForEach-Object { $_.Current.Name } | Where-Object { $_ -in $names })
    Assert (($actual -join '|') -eq ($names -join '|')) 'dataset split immediately follows visualization'
    $actions=@{
        '图像标注'='打开数据…'
        'HALCON 转 YOLO'='开始转换'
        'YOLO 转 HALCON'='开始转换'
        '图像裁切'='开始裁切'
        '数据增强'='开始数据增强'
        '标注可视化'='加载数据'
        '划分数据集'='划分并导出'
    }
    foreach($name in $names){
       $null=Select-Tab $name
       $action=$actions[$name]
       $button=Find $action ([Windows.Automation.ControlType]::Button)
       $bb=$button.Current.BoundingRectangle
       Assert (!$button.Current.IsOffscreen -and $bb.Left-ge$bounds.Left -and $bb.Right-le$bounds.Right -and $bb.Top-ge$bounds.Top -and $bb.Bottom-le$bounds.Bottom) "fixed action visible: $name / $action"
       if($name -eq '图像标注'){
           $oldSplit=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'划分训练集…')
           Assert ($null -eq $w.FindFirst([Windows.Automation.TreeScope]::Descendants,$oldSplit)) 'annotation toolbar no longer includes the split action'
           $canvas=Find '标注画布' ([Windows.Automation.ControlType]::Custom)
           $cb=$canvas.Current.BoundingRectangle
           Assert ($cb.Height -gt 160) "annotation workspace fits resized window: window=$bounds, canvas=$cb"
       }
    }
    # The embedded executable icon can be extracted; its 16–256px source is in Assets.
    Add-Type -AssemblyName System.Drawing
    $icon=[Drawing.Icon]::ExtractAssociatedIcon("$root\release\DataEnhance.exe")
    Assert ($null-ne$icon) 'executable icon'
    $icon.Dispose()
    $report="Window work area: $screen; resized bounds: $bounds; $($names.Count) tabs accessible; fixed actions visible; exe icon extracted."
    Set-Content "$run\results.txt" $report -Encoding utf8
    Write-Host "LAYOUT CHECKS PASSED: $report"
}finally{
    if(!$p.HasExited){$null=$p.CloseMainWindow();$null=$p.WaitForExit(2000);if(!$p.HasExited){Stop-Process -Id $p.Id}}
}
