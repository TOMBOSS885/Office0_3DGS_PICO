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

# Work entirely in memory. Never initialize or reposition a real console in these checks.
foreach ($desktop in @($true,$false)) {
    foreach ($live in @($true,$false)) {
        $panel=New-RoomView $desktop
        $panel.Panel=$true
        $source=if ($live) { '实时地图 · Office0 RGB-D' } else { '静态 PLY' }
        $target=if ($desktop) { '电脑预览' } else { 'PICO 串流' }
        Add-RoomMessage $panel "[模式] $source   /   $target" Gray '10:00:00'
        Add-RoomMessage $panel '[高斯] 总数 327,508 / 上限 1,000,000   可见 126,000' Green '10:00:01'
        if ($live) {
            Add-RoomMessage $panel '[地图状态] 已应用 12  ·  已绘制 11  ·  合并 1  ·  53.2 MiB' Green '10:00:02'
            Add-RoomMessage $panel '[地图发送] 扩图 v12' Green '10:00:02'
            Add-RoomMessage $panel '[地图接收] v12   共 300,000 点' Green '10:00:02'
            Add-RoomMessage $panel '[绘制] v11 就绪至绘制 22 ms' Green '10:00:02'
            Add-RoomMessage $panel '[原始画面] 帧 8   640 x 480' Green '10:00:02'
        } else {
            Add-RoomMessage $panel '[静态模型] 测试模型.ply   SH 2 阶' Green '10:00:02'
        }
        if ($desktop) { Add-RoomMessage $panel '[电脑渲染] 56 FPS' Green '10:00:03' }
        else {
            Add-RoomMessage $panel '[XR] 双目' Green '10:00:03'
            Add-RoomMessage $panel '[跟踪] 手柄' Green '10:00:03'
            Add-RoomMessage $panel '[手势] 双手跟踪' Green '10:00:03'
            Assert-RoomMonitor ($panel.Values['手势'].Value -eq '双手跟踪') 'hand tracking state'
            Add-RoomMessage $panel '[实验记录] 记录中  观测 12' Green '10:00:03'
            Assert-RoomMonitor ($panel.Values['实验记录'].Value -match '观测 12') 'experiment status'
            Add-RoomMessage $panel '[输入焦点] Game 接收输入' Green '10:00:03'
            Add-RoomMessage $panel '[主机渲染] 87 FPS' White '10:00:03'
        }
        $lines=@(Get-RoomRows $panel 76 24)
        $screen=$lines.Text -join '|'
        Assert-RoomMonitor ($lines[0].Text.Contains($source) -and $lines[0].Text.Contains($target)) 'mode header'
        Assert-RoomMonitor ($panel.Events.Count -eq 0 -and $screen -match '高斯.+126,000.+最近事件') 'status only'
        Assert-RoomMonitor (($screen -match '地图状态.+地图发送.+地图接收.+绘制.+原始画面') -eq $live) 'live fields'
        Assert-RoomMonitor (($screen -match '电脑渲染') -eq $desktop -and ($screen -match '主机渲染.+XR.+输入焦点.+跟踪') -ne $desktop) 'render target'
        if (!$live) { Assert-RoomMonitor ($screen -match '测试模型' -and $screen -notmatch '地图|原始画面|等待|视频|TCP') 'static, no invented source' }
        $narrow=@(Get-RoomRows $panel 50 17)
        Assert-RoomMonitor (($narrow.Text -join '|') -match '327,508.+1,000,000.+126,000') 'narrow, visible count retained'
        if (!$desktop) {
            Add-RoomMessage $panel '[手势] 双手清除' Cyan '10:00:04'
            Assert-RoomMonitor ($panel.Events.Count -eq 1 -and $panel.Values['手势'].Value -eq '双手跟踪') 'gesture event keeps hand status'
        }
    }
}
Write-Output 'PASS static/live x desktop/headset, Chinese mode, optional sources and narrow counts'

$panel=New-RoomView $false
$panel.Panel=$true
foreach ($tag in @('试播','相机输入','异常','恢复','汇总')) {
    Add-RoomMessage $panel "[$tag] 记录" Gray '10:02:03'
}
Assert-RoomMonitor ($panel.Events.Count -eq 5 -and !$panel.Values.Count -and $panel.Events.ToArray()[2].Color -eq 'Yellow') 'event tags and warning color'
Add-RoomMessage $panel '[地图] 暂停' Cyan '10:02:04'
Add-RoomMessage $panel '[选中] Eyes' Cyan '10:02:05'
1..60 | ForEach-Object { Add-RoomMessage $panel "[地图状态] 已应用 $_" Green '10:02:06' }
Assert-RoomMonitor ($panel.Events.Count -eq 5 -and $panel.Events.Peek().Text -eq '[异常] 记录' -and $panel.Values.Count -eq 1) 'bounded events survive high-rate updates'
$screen=(Get-RoomRows $panel 76 25).Text -join '|'
Assert-RoomMonitor ($screen -match '已应用 60.+最近事件.+异常.+恢复.+汇总.+暂停.+10:02:05.+Eyes') 'event order and source time'
Add-RoomMessage $panel '[地图接收] 连接中断' Yellow '10:02:07'
1..6 | ForEach-Object { Add-RoomMessage $panel "[地图接收] 第 $_ 次重连" Yellow '10:02:08' }
Add-RoomMessage $panel '[地图接收] 已恢复' Green '10:02:09'
Assert-RoomMonitor (($panel.Events.ToArray().Text -join '|') -match 'Eyes.+连接中断.+已恢复' -and $panel.Values['地图接收'].Color -eq 'Green') 'warning transition and recovery'
Add-RoomMessage $panel '[头显视频] 收到双路视频统计' Green '10:02:10'
Add-RoomMessage $panel "[头显双路] $($s.Sample)" Green '10:02:10'
Assert-RoomMonitor (((Get-RoomRows $panel 76 24).Text -join '|') -match '90 FPS.+88 FPS') 'both fresh views'
Add-RoomMessage $panel '[头显视频] 头显休眠' Yellow '10:02:11'
$screen=(Get-RoomRows $panel 76 24).Text -join '|'
Assert-RoomMonitor ($screen -match '头显休眠' -and $screen -notmatch '90 FPS|88 FPS') 'no stale eye rates'
Add-RoomMessage $panel '[汇总] 接收 167   应用 154   绘制 154   合并 13   替换 0   1555.55 MiB' Gray '10:02:12'
Add-RoomMessage $panel '[结束] 运行结束' Cyan '10:02:13'
$screen=(Get-RoomRows $panel 54 17).Text -join '|'
Assert-RoomMonitor ($screen -match '汇总.+接收167 应用154 绘制154 合并13 替换0.+运行结束') 'compact final counts'
Write-Output 'PASS latest map, bounded timed events, warning/recovery, pause and stale video removal'

& {
    # Fake the console boundary, leaving throttling, layout and change detection intact.
    function Get-RoomConsoleSize { @{ Width=76; Height=17 } }
    function Write-RoomRow([int]$Y,$Row,[int]$Width) { $Row.Text }
    function Restore-RoomConsole($View) { $View.Panel=$false }
    function Write-Host($Object,$ForegroundColor) { "$ForegroundColor $Object" }
    $paint=New-RoomView $true
    $paint.Panel=$true
    Add-RoomMessage $paint '[绘制] v1' Green '10:00:01'
    $initial=@(Show-RoomView $paint 0)
    Assert-RoomMonitor ($initial.Count -gt 3 -and @(Write-RoomRows $paint 76 17).Count -eq 0) 'no idle redraw'
    2..40 | ForEach-Object { Add-RoomMessage $paint "[绘制] v$_" Green '10:00:02' }
    Assert-RoomMonitor (@(Show-RoomView $paint 499).Count -eq 0) 'throttle updates for 500 ms'
    $changed=@(Show-RoomView $paint 500)
    Assert-RoomMonitor ($changed.Count -eq 1 -and $changed[0] -match 'v40$') 'one changed row per burst'
    Add-RoomMessage $paint '[结束] 运行结束' Cyan '10:00:03'
    Assert-RoomMonitor ((Show-RoomView $paint 501 -Force) -match '运行结束') 'forced final draw'
    Assert-RoomMonitor (@(Write-RoomRows $paint 50 12).Count -gt 1) 'resize invalidates layout'
    function Get-RoomConsoleSize { @{ Width=30; Height=8 } }
    $fallback=@(Show-RoomView $paint 1100)
    Assert-RoomMonitor (!$paint.Panel -and ($fallback -join '|') -match '运行结束.+v40') 'retain last data on console fallback'
    $paint.Panel=$true
    foreach ($name in $paint.Order) { Add-RoomMessage $paint "[$name] 中文 123" Green '10:00:03' }
    Add-RoomMessage $paint ("[主机] 暂停"+[char]27+"[2J"+"长中文"*30) Yellow '10:00:04'
    $short=@(Get-RoomRows $paint 42 10)
    Assert-RoomMonitor ($short.Count -le 10 -and ($short.Text -join '|') -match '!主机.+暂停.+\.\.\..+最近事件.+另') 'short screen warns first'
    foreach ($row in $short) {
        Assert-RoomMonitor (($row.Text -replace '[^\x00-\x7f]','  ').Length -lt 42 -and $row.Text -notmatch '[\x00-\x1f]') 'no wrap/control codes'
    }
    $pair=[char]::ConvertFromUtf32(0x1F4F7)
    Assert-RoomMonitor ((Limit-RoomText ("中"+$pair+"文"*5) 7) -eq ("中"+$pair+"...")) 'intact surrogate pair'
}
Write-Output 'PASS dirty-row drawing, resize, warning priority, clipping and safe Unicode'

& {
    function Write-Host($Object,$ForegroundColor) { "$ForegroundColor $Object" }
    $view=New-RoomView $true
    $writer=[IO.StringWriter]::new()
    try {
        Show-RoomView $view 0
        $shown=@(foreach ($i in 1..60) {
            Write-RoomLine "[绘制] v$i" Green '10:01:02'
            Show-RoomView $view ($i*10)
        })
        Assert-RoomMonitor (!$shown.Count -and $view.Pending.Count -eq 1) 'fallback quiet between samples'
        $eventLine=Write-RoomLine '[选中] Eyes' Cyan '10:01:03'
        $final=@(Show-RoomView $view 700 -Force)
        Assert-RoomMonitor ($eventLine -match '^Cyan .+Eyes' -and $final.Count -eq 1 -and $final[0] -match '^Green .+v60$') 'immediate event and forced latest status'
        Assert-RoomMonitor ([regex]::Matches($writer.ToString(),'\[绘制\]').Count -eq 60) 'all samples reach merged log'
    } finally { $writer.Dispose() }
}
Write-Output 'PASS throttled colored fallback, immediate events and unsampled file log'

if ($AdbPath) {
    $job=Start-RoomProbe $AdbPath
    try {
        do { Start-Sleep -Milliseconds 80; $s=Read-RoomProbe $job 0 } until ($s)
        Write-Output ("USB live probe  {0}  /  {1}" -f $s.Usb,$s.Video)
    } finally { Stop-RoomProbe $job }
}
$testDir=[IO.Path]::GetTempPath()
$testPath=Join-Path $testDir ("test room {0}.host" -f [Guid]::NewGuid().ToString('N'))
$joinPath=[IO.Path]::ChangeExtension($testPath,'log')
[IO.File]::WriteAllText($testPath,"10:01:02.321 OK [XR] 测试双目"+[Environment]::NewLine)
$worker=[PowerShell]::Create()
try {
    [void]$worker.AddCommand($scriptFile).AddParameter('EditorId',$PID).AddParameter('SessionLog',$testPath).AddParameter('Adb',($testPath+'.missing'))
    $pending=$worker.BeginInvoke()
    $timer=[Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $joinPath) -and !$pending.IsCompleted -and $timer.ElapsedMilliseconds -lt 5000) { Start-Sleep -Milliseconds 100 }
    $append=@('10:01:02.321 INFO [模式] 实时地图 · Office0 RGB-D  /  头显',
              '10:01:03.321 OK [地图状态] 已应用 12','10:01:04.321 OK [地图状态] 已应用 13',
              '10:01:05.321 EVENT [选中] Eyes','10:01:05.400 INFO [汇总] 绘制 13','10:01:06.321 END 运行结束')
    [IO.File]::AppendAllLines($testPath,[string[]]$append)
    Assert-RoomMonitor ($pending.AsyncWaitHandle.WaitOne(9000)) 'exiting after END'
    [void]$worker.EndInvoke($pending)
    if ($worker.HadErrors) { throw $worker.Streams.Error[0] }
    $text=[IO.File]::ReadAllText($joinPath)
    Assert-RoomMonitor ($text.Contains('测试双目') -and $text.Contains('Eyes') -and $text.Contains('运行结束')) 'follow and shutdown'
    Assert-RoomMonitor ($text -match '(?s)缺少 Unity Android SDK.+已应用 12.+已应用 13.+汇总.+\[结束\] 运行结束') 'missing ADB and complete final flush'
    Write-Output 'PASS UTF-8 session, live append, missing ADB fallback and automatic exit'
} finally {
    $worker.Stop()
    $worker.Dispose()
    [IO.File]::Delete($testPath)
    [IO.File]::Delete($joinPath)
}
