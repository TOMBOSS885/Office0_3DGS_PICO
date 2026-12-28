# No headset, XR start or new window is required for these checks.
param([string]$AdbPath)
$ErrorActionPreference='Stop'
$scriptFile=Join-Path $PSScriptRoot 'LivePreview\PicoMonitor.ps1'
. $scriptFile -LibraryOnly
function Assert-RoomMonitor([bool]$Pass,[string]$Label) {
    if (!$Pass) { throw "PICO monitor failed: $Label" }
}
$sample='ROOMXR=1200' + [Environment]::NewLine + 'mWakefulness=Awake' + [Environment]::NewLine +
    '     1199.327 202 303 I PSS     : stats { video_stream_stats { bitrate_kbps: 30442 frame_rate: 90 width: 1920 height: 1920 } video_stream_stats { frame_rate: 88 width: 1920 height: 1920 } }'
$s=Get-RoomDeviceStatus $sample '' 1191
Assert-RoomMonitor ($s.Fresh -and $s.Sample -match '90 FPS.+88 FPS') 'two live streams'
Assert-RoomMonitor (!(Get-RoomDeviceStatus $sample '' 0).Fresh) 'ignore old Play at startup'
Assert-RoomMonitor (!(Get-RoomDeviceStatus ($sample.Replace('1199','1193')) '' 1191).Fresh) 'stale'
Assert-RoomMonitor (!(Get-RoomDeviceStatus ($sample.Replace('Awake','Asleep')) '' 1191).Fresh) 'sleep'
Assert-RoomMonitor (!(Get-RoomDeviceStatus ($sample.Replace('88 width','0 width')) '' 1191).Fresh) 'no frames'
Assert-RoomMonitor (!(Get-RoomDeviceStatus ($sample.Replace('frame_rate: 88','missing')) '' 1191).Fresh) 'missing second view'
Assert-RoomMonitor ((Get-RoomDeviceStatus '' 'device unauthorized' 0).Usb.Contains('未授权')) 'auth'
Assert-RoomMonitor ((Get-RoomDeviceStatus '' 'more than one device' 0).Usb.Contains('多台')) 'two devices'
Assert-RoomMonitor ((Get-RoomDeviceStatus '' 'no devices found' 0).Start -eq 0) 'disconnect resets session cutoff'
Write-Output 'PASS PSS freshness, sleep, two streams, missing frames, missing USB, authorization and reconnect boundary'
if ($AdbPath) {
    $job=Start-RoomProbe $AdbPath
    try {
        do { Start-Sleep -Milliseconds 80; $s=Read-RoomProbe $job 0 } until ($s)
        Write-Output ("USB live probe  {0}  /  {1}" -f $s.Usb,$s.Video)
    } finally { Stop-RoomProbe $job }
}
$testDir=Join-Path $PSScriptRoot '..\Logs\MonitorChecks'
[void][IO.Directory]::CreateDirectory($testDir)
$testPath=Join-Path $testDir ("test room {0}.host" -f [Guid]::NewGuid().ToString('N'))
$joinPath=[IO.Path]::ChangeExtension($testPath,'log')
[IO.File]::WriteAllText($testPath,"10:01:02.321 OK [XR] 测试双目"+[Environment]::NewLine)
$worker=[PowerShell]::Create()
try {
    [void]$worker.AddCommand($scriptFile).AddParameter('EditorId',$PID).AddParameter('SessionLog',$testPath).AddParameter('Adb','missing')
    $pending=$worker.BeginInvoke()
    $timer=[Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $joinPath) -and !$pending.IsCompleted -and $timer.ElapsedMilliseconds -lt 5000) { Start-Sleep -Milliseconds 100 }
    [IO.File]::AppendAllText($testPath,"10:01:05.321 EVENT [选中] Eyes"+[Environment]::NewLine+"10:01:06.321 END 运行结束"+[Environment]::NewLine)
    Assert-RoomMonitor ($pending.AsyncWaitHandle.WaitOne(9000)) 'exiting after END'
    [void]$worker.EndInvoke($pending)
    if ($worker.HadErrors) { throw $worker.Streams.Error[0] }
    $text=[IO.File]::ReadAllText($joinPath)
    Assert-RoomMonitor ($text.Contains('测试双目') -and $text.Contains('Eyes') -and $text.Contains('运行结束')) 'follow and shutdown'
    Write-Output 'PASS UTF-8 session, live append, missing ADB fallback and automatic exit'
} finally {
    $worker.Stop()
    $worker.Dispose()
}
