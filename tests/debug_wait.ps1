# Verify the debug worker waits for a debugger only when explicitly requested.
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$run=Join-Path $PSScriptRoot 'debug_'
New-Item -ItemType Directory -Path $run -Force|Out-Null
$marker=Join-Path $run ([Guid]::NewGuid().ToString()+'.cancel')
$si=[Diagnostics.ProcessStartInfo]::new("$root\artifacts\native\Debug\VisionWorker.exe")
$si.UseShellExecute=$false;$si.CreateNoWindow=$true;$si.RedirectStandardOutput=$true;$si.RedirectStandardError=$true
$si.Environment['DATAENHANCE_WAIT_FOR_NATIVE_DEBUGGER']='1'
foreach($a in @('op','preview','task','Det','cancel',$marker)){$si.ArgumentList.Add($a)}
$p=[Diagnostics.Process]::Start($si)
try{
    $read=$p.StandardOutput.ReadLineAsync()
    if(!$read.Wait(5000)){throw 'Debug worker did not report attach wait'}
    if($read.Result-notmatch'^DEBUG waiting for native debugger; PID '){throw "Unexpected debug event: $($read.Result)"}
    Set-Content $marker 'cancel'
    if(!$p.WaitForExit(5000)){throw 'Debug worker failed to honor cancellation'}
    if($p.ExitCode-eq0){throw 'Expected cancelled worker exit status'}
    Write-Host "DEBUG WAIT AND CANCELLATION PASS"
}finally{
    if(!$p.HasExited){$p.Kill()}
    $p.Dispose()
    if(Test-Path $marker){Remove-Item -LiteralPath $marker}
}
