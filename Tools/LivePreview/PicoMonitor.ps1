# Windows PowerShell 5.1. Opened by Unity, without taking input from the Game view.
# The terminal only consumes the dedicated stream log and a read-only USB probe.
[CmdletBinding()]
param(
    [string]$SessionLog,
    [string]$Adb,
    [int]$EditorId,
    [switch]$MapOnly,
    [switch]$LibraryOnly
)
$ErrorActionPreference = 'Stop'

function Get-RoomDeviceStatus([string]$OutputText, [string]$ErrorText, [long]$FirstSecond) {
    if ($OutputText -notmatch '(?m)^ROOMXR=(\d+)\s*$') {
        $reason = switch -Regex ($ErrorText) {
            'unauthorized' { '未授权，请在头显确认 USB 调试'; break }
            'more than one|multiple devices' { '多台设备，请只保留目标 USB 头显'; break }
            'offline' { '设备离线，请检查 USB 数据线'; break }
            'no device|no emulator|not found' { '未发现 USB 头显'; break }
            'timeout' { 'ADB 检测超时，稍后重试'; break }
            default { 'USB 状态未知，请检查 ADB 和 PDC' }
        }
        return @{ Start=0; Usb=$reason; Video='未确认，USB 检测不可用'; Fresh=$false; Sample='' }
    }
    $now = [long]$Matches[1]
    if ($FirstSecond -le 0 -or $now -lt $FirstSecond) { $FirstSecond = $now }
    $awake = $OutputText -match 'mWakefulness=Awake\b'
    $sleep = $OutputText -match 'mWakefulness=(Asleep|Dozing)\b'
    $power = if ($awake) { '已唤醒' } elseif ($sleep) { '休眠，请唤醒头显' } else { '唤醒状态未知' }
    $state = @{ Start=$FirstSecond; Usb="已连接  $power"; Video='等待新的双路统计'; Fresh=$false; Sample='' }
    if ($sleep) { $state.Video='头显休眠'; return $state }
    # Epoch and date are both read on the headset. Do not compare PC and device clocks.
    $row = [regex]::Match($OutputText,'(?m)^[ \t]*(\d+)\.\d+[^\r\n]*\bPSS\s*:[^\r\n]*video_stream_stats[^\r\n]*')
    if (!$row.Success) { return $state }
    $stamp = [long]$row.Groups[1].Value
    if ($stamp -le $FirstSecond -or $now - $stamp -gt 3 -or $stamp -gt $now+1) { return $state }
    $streams = [regex]::Matches($row.Value,'video_stream_stats\s*\{[^}]*?\bframe_rate:\s*(\d+)[^}]*?\bwidth:\s*(\d+)\s+height:\s*(\d+)')
    if ($streams.Count -ne 2) { $state.Video='双路统计不完整'; return $state }
    $views = foreach ($s in $streams) {
        $fps=[int]$s.Groups[1].Value
        $w=[int]$s.Groups[2].Value
        $h=[int]$s.Groups[3].Value
        if ($fps -lt 1 -or $w -lt 1 -or $h -lt 1) { $state.Video='至少一路暂无有效视频帧'; return $state }
        "$fps FPS ($w x $h)"
    }
    $state.Fresh=$true
    $state.Video='收到双路视频统计'
    $state.Sample=$views -join '  /  '
    return $state
}

function Start-RoomProbe([string]$Path) {
    $request = New-Object System.Diagnostics.Process
    $request.StartInfo.FileName=$Path
    # Fixed command. Only the last recent PSS statistics row and power state leave the HMD.
    $request.StartInfo.Arguments='-d shell "a=$(date +%s); echo ROOMXR=$a; dumpsys power | grep mWakefulness=; logcat -b main -d -T $((a-5)).000 -v epoch -s PSS:I | grep video_stream_stats | tail -n 1"'
    $request.StartInfo.UseShellExecute=$false
    $request.StartInfo.CreateNoWindow=$true
    $request.StartInfo.RedirectStandardOutput=$true
    $request.StartInfo.RedirectStandardError=$true
    try {
        [void]$request.Start()
        return @{ Process=$request; Stdout=$request.StandardOutput.ReadToEndAsync()
                  Stderr=$request.StandardError.ReadToEndAsync(); Watch=[Diagnostics.Stopwatch]::StartNew() }
    } catch { $request.Dispose(); throw }
}
function Stop-RoomProbe($Job) {
    if (!$Job) { return }
    try { if (!$Job.Process.HasExited) { $Job.Process.Kill() } } catch {}
    $Job.Process.Dispose()
}
function Read-RoomProbe($Job,[long]$FirstSecond) {
    if ($Job.Process.HasExited -and $Job.Stdout.IsCompleted -and $Job.Stderr.IsCompleted) {
        return Get-RoomDeviceStatus $Job.Stdout.Result $Job.Stderr.Result $FirstSecond
    }
    if ($Job.Watch.ElapsedMilliseconds -gt 2400) { return Get-RoomDeviceStatus '' 'timeout' 0 }
}
function Write-RoomLine([string]$Message,[string]$Color='Gray') {
    $line='['+[DateTime]::Now.ToString('HH:mm:ss')+'] '+$Message
    Write-Host $line -ForegroundColor $Color
    if ($writer) { $writer.WriteLine($line) }
}
function Show-RoomChange([string]$Name,[string]$Value,[bool]$Healthy) {
    if ($previous[$Name] -eq $Value) { return }
    $previous[$Name]=$Value
    $color=if ($Healthy) { 'Green' } else { 'Yellow' }
    Write-RoomLine "[$Name] $Value" $color
}
function Test-RoomService([string]$Name) {
    $items=[Diagnostics.Process]::GetProcessesByName($Name)
    foreach ($item in $items) { $item.Dispose() }
    return $items.Length -gt 0
}

if ($LibraryOnly) { return }
if (!$SessionLog -or $EditorId -le 0 -or !(Test-Path -LiteralPath $SessionLog -PathType Leaf)) {
    throw 'Open the monitor from the Unity 3DGS menu.'
}
$utf8=New-Object Text.UTF8Encoding($false)
$session=[IO.Path]::GetFileNameWithoutExtension($SessionLog)
$destination=[IO.Path]::ChangeExtension($SessionLog,'log')
$writer=$null
$reader=$null
$probe=$null
$previous=@{}
$clock=[Diagnostics.Stopwatch]::StartNew()
$first=0
$next=0
$refresh=0
$lastData=0
$videoSample=''
$done=$false
$endReason='Unity 已退出'
try {
    try {
        [Console]::OutputEncoding=$utf8
        $Host.UI.RawUI.WindowTitle="PICO  |  3DGS Live  |  $session"
    } catch {}
    $parent=[Diagnostics.Process]::GetProcessById($EditorId)
    $reader=[IO.StreamReader]::new([IO.File]::Open($SessionLog,'Open','Read','ReadWrite, Delete'),$utf8)
    try {
        $writer=[IO.StreamWriter]::new($destination,$true,$utf8)
        $writer.AutoFlush=$true
    } catch { Write-Host '无法写入合并日志，Unity 会继续保留本机记录。' -ForegroundColor Yellow }
    if ($MapOnly) { Write-RoomLine '===  3DGS  地图发送与接收  ===' Cyan }
    else { Write-RoomLine '===  PICO 4 Pro   /   3DGS  串流检查  ===' Cyan }
    Write-RoomLine "日志  $destination" DarkGray
    Write-RoomLine '绿 = 正常   黄 = 等待或需检查   青 = 事件   |   关闭本窗口不会停止 Unity' Cyan
    $hasAdb=$Adb -and (Test-Path -LiteralPath $Adb -PathType Leaf)
    if (!$MapOnly -and !$hasAdb) { Show-RoomChange 'USB' '缺少 Unity Android SDK 的 adb.exe，头显视频统计不可用' $false }
    while (!$done -and !$parent.HasExited) {
        $now=$clock.ElapsedMilliseconds
        while ($null -ne ($line=$reader.ReadLine())) {
            $lastData=$now
            if ($line -notmatch '^\S+ (OK|WAIT|EVENT|PERF|INFO|END) (.*)$') { continue }
            $kind=$Matches[1]
            $body=$Matches[2]
            if ($kind -eq 'END') { $done=$true; $endReason=$body; break }
            $color=switch ($kind) {
                'OK'    { 'Green' }
                'WAIT'  { 'Yellow' }
                'EVENT' { 'Cyan' }
                'PERF'  { 'White' }
                default { 'Gray' }
            }
            Write-RoomLine $body $color
        }
        if ($done) { break }
        if ($now-$lastData -gt 12000) {
            Show-RoomChange '主机' '尚未收到新的 Unity 状态，可能在加载、暂停或等待 XR' $false
        } elseif ($previous.ContainsKey('主机')) { Show-RoomChange '主机' 'Unity 状态更新中' $true }
        if (!$MapOnly -and $now -ge $next -and !$probe) {
            $next=$now+2500
            $pdc=Test-RoomService 'PICO Developer Center'
            $pss=(Test-RoomService 'PICO Streaming Service') -or (Test-RoomService 'ps_server')
            $pdcText=if ($pdc) { 'PDC 运行中' } else { '未检测到 PDC' }
            $pssText=if ($pss) { '串流服务运行中' } else { '未检测到串流服务' }
            Show-RoomChange '电脑进程' "$pdcText  /  $pssText" ($pdc -and $pss)
            if ($hasAdb) {
                try { $probe=Start-RoomProbe $Adb }
                catch {
                    Show-RoomChange 'USB' 'ADB 检测启动失败' $false
                    Show-RoomChange '头显视频' '未确认' $false
                    $first=0
                    $videoSample=''
                }
            }
        }
        if ($probe) {
            try { $link=Read-RoomProbe $probe $first }
            catch { $link=Get-RoomDeviceStatus '' 'error' 0 }
            if ($link) {
                Stop-RoomProbe $probe
                $probe=$null
                $first=$link.Start
                Show-RoomChange 'USB' $link.Usb ($link.Usb -eq '已连接  已唤醒')
                Show-RoomChange '头显视频' $link.Video $link.Fresh
                if (!$link.Fresh) { $videoSample=''; $refresh=0 }
                else { $videoSample=$link.Sample }
                if ($videoSample -and $now -ge $refresh) {
                    Write-RoomLine "[头显双路] $videoSample" Green
                    $refresh=$now+5000
                }
            }
        }
        Start-Sleep -Milliseconds 180
    }
    Write-RoomLine "[结束] $endReason" Cyan
} finally {
    Stop-RoomProbe $probe
    if ($reader) { $reader.Dispose() }
    if ($writer) { $writer.Dispose() }
    if ($parent) { $parent.Dispose() }
}
Start-Sleep -Seconds 4
