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
# The UI only keeps one sample per known field. The merged file gets every line.
function New-RoomView([bool]$Desktop) {
    $target=if ($Desktop) { '电脑' } else { '头显' }
    return @{
        Target=$target; Panel=$false; NextPaint=0; Dirty=$true; LastRows=@()
        Values=@{}; Pending=@{}; Events=[Collections.Generic.Queue[object]]::new()
        Order=@('模式','静态模型','模型','高斯','地图','地图状态','地图发送','地图接收','绘制','原始画面',
                '电脑渲染','主机渲染','内存','实验记录','XR','输入焦点','跟踪','手势','USB 眼动','头显视频','头显双路',
                '3DGS','USB','电脑进程','交互','表面索引','发送接口','右摇杆','眼动数据','细节','主机')
    }
}

function Add-RoomMessage($View,[string]$Message,[string]$Color,[string]$Time) {
    $Message=$Message -replace '[\x00-\x1f\x7f-\x9f]', ' '
    if ($Message.StartsWith('[异常]')) { $Color='Yellow' }
    if ($Message.StartsWith('[汇总]') -and $Color -eq 'Gray') { $Color='Cyan' }
    $row=@{ Text=$Message; Color=$Color; Time=$Time }
    if ($Message -match '^\[([^\]]+)\]\s*(.*)$' -and $View.Order -contains $Matches[1] -and $Color -ne 'Cyan') {
        $name=$Matches[1]
        $row.Value=$Matches[2]
        $old=$View.Values[$name]
        if ($old -and $old.Text -ceq $Message -and $old.Color -eq $Color) { return }
        # A stale/sleeping probe supersedes both previously sampled eye rates.
        if ($name -eq '头显视频') {
            $View.Values.Remove('头显双路')
            $View.Pending.Remove('头显双路')
        }
        $View.Values[$name]=$row
        $View.Dirty=$true
        # A changing counter in a warning must not crowd selections out of the list.
        $wasWarning=$old -and $old.Color -eq 'Yellow'
        if (($Color -eq 'Yellow') -eq $wasWarning) {
            if (!$View.Panel) { $View.Pending[$name]=$row }
            return
        }
        $View.Pending.Remove($name)
    }
    if ($View.Events.Count -ge 5) { [void]$View.Events.Dequeue() }
    $View.Events.Enqueue($row)
    $View.Dirty=$true
    if (!$View.Panel) { Write-Host "[$Time] $Message" -ForegroundColor $Color }
}

function Write-RoomLine([string]$Message,[string]$Color='Gray',[string]$Time='',[switch]$Intro) {
    $stamp=[DateTime]::Now.ToString('HH:mm:ss')
    if ($writer) { $writer.WriteLine("[$stamp] $Message") }
    if ($Intro) {
        if (!$view.Panel) { Write-Host "[$stamp] $Message" -ForegroundColor $Color }
        return
    }
    if (!$Time) { $Time=$stamp }
    Add-RoomMessage $view $Message $Color $Time
}

# Windows PowerShell 5.1 can report one cell for Chinese in a UTF-8 console.
# Be conservative about wide glyphs. Never split a surrogate pair or emit controls.
function Limit-RoomText([string]$Text,[int]$Columns) {
    if (($Text -replace '[^\x00-\x7f]', '  ').Length -le $Columns) { return $Text }
    $i=0
    $left=$Columns-3
    while ($i -lt $Text.Length) {
        $size=if ([int]$Text[$i] -gt 127) { 2 } else { 1 }
        if ($left -lt $size) { break }
        $left-=$size
        if ([char]::IsSurrogatePair($Text,$i)) { $i++ }
        $i++
    }
    return $Text.Substring(0,$i).TrimEnd()+'...'
}

function Get-RoomRows($View,[int]$Width,[int]$Height) {
    $fields=$View.Values
    $mode=if ($fields['模式']) { $fields['模式'].Value } else { $View.Target }
    $rows=[Collections.Generic.List[object]]::new()
    $rows.Add(@{ Text=" 3DGS  |  $mode"; Color='Cyan' })
    # Reserve the event block even under load. Prefer active warnings on a short screen.
    $count=[Math]::Min(5,[Math]::Max(3,[int][Math]::Floor($Height/5)))
    $space=$Height-$count-3
    $keys=@(foreach ($key in $View.Order) {
        if ($key -eq '模式' -or !$fields[$key]) { continue }
        if ($key -eq '头显视频' -and $fields['头显双路']) { continue }
        $key
    })
    $hidden=[Math]::Max(0,$keys.Count-$space)
    if ($hidden) {
        $warnings=@($keys.Where({ $fields[$_].Color -eq 'Yellow' }))
        $others=@($keys.Where({ $fields[$_].Color -ne 'Yellow' }))
        $keep=($warnings+$others)[0..($space-1)]
        $keys=$keys.Where({ $keep -contains $_ })
    }
    foreach ($key in $keys) {
        $item=$fields[$key]
        $mark=if ($item.Color -eq 'Yellow') { '!' } else { ' ' }
        $cells=($key -replace '[^\x00-\x7f]','  ').Length
        $value=$item.Value
        $label=" $mark "+$key+(' '*(10-$cells))
        if ($Width -lt 64) {
            $label=$mark+$key+(' '*(9-$cells))
            $value=$value -replace ' +',' ' -replace ' / ','/'
            if ($key -eq '高斯' -or $key -eq '地图状态') {
                $value=$value -replace ' · ',' ' -replace '(总数|上限|可见|已应用|已绘制|合并) (?=\d)','$1'
            }
        }
        $rows.Add(@{ Text=$label+$value; Color=$item.Color })
    }
    $more=if ($hidden) { "   另 $hidden 项见日志" } else { '' }
    $bar=" 最近事件$more  "
    $rule=[Math]::Max(0,$Width-2-($bar -replace '[^\x00-\x7f]','  ').Length)
    $rows.Add(@{ Text=$bar+('-' * $rule); Color='Cyan' })
    $events=$View.Events.ToArray()
    for ($i=[Math]::Max(0,$events.Length-$count); $i -lt $events.Length; $i++) {
        $item=$events[$i]
        $text=" $($item.Time)  $($item.Text)"
        if ($item.Text.StartsWith('[汇总]')) {
            # Keep all five counts ahead of the optional transfer size on small consoles.
            $text=$text -replace ' +',' '
            if ($Width -lt 72) {
                $text=$text -replace '(接收|应用|绘制|合并|替换) (?=\d)','$1' -replace ' [\d,.]+ MiB$',''
            }
        }
        $rows.Add(@{ Text=$text; Color=$item.Color })
    }
    while ($rows.Count -lt $keys.Count+2+$count) { $rows.Add(@{ Text=''; Color='Gray' }) }
    $hint=if ($Width -ge 60) { '关闭窗口不影响 Unity' } else { '可单独关闭' }
    $rows.Add(@{ Text=" $hint   |   $($View.Footer)"; Color='Gray' })
    foreach ($row in $rows) {
        # Leave the last cell free to avoid wrapping or scrolling on the bottom row.
        $row.Text=Limit-RoomText $row.Text ($Width-1)
        $row
    }
}

# Only position the dedicated, still-hidden conhost. Unity owns showing it.
function Initialize-RoomConsole($View,[bool]$Desktop) {
    if ($Host.Name -ne 'ConsoleHost' -or [Console]::IsOutputRedirected) { return }
    try {
        if (!('RoomMonitorWindow' -as [type])) {
            Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RoomMonitorWindow {
    [DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
'@
        }
        $window=[RoomMonitorWindow]::GetConsoleWindow()
        if ($window -eq [IntPtr]::Zero -or [RoomMonitorWindow]::IsWindowVisible($window)) { return }
        $width=[Math]::Min(76,[Math]::Max(54,[int]([Console]::LargestWindowWidth*0.46)))
        $height=if ($Desktop) { 17 } else { 24 }
        $width=[Math]::Min($width,[Math]::Min([Console]::LargestWindowWidth,[Console]::BufferWidth))
        $height=[Math]::Min($height,[Math]::Min([Console]::LargestWindowHeight,[Console]::BufferHeight))
        [Console]::SetWindowSize($width,$height)
        # SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE. Never show, raise or refocus.
        [void][RoomMonitorWindow]::SetWindowPos($window,[IntPtr]::Zero,12,12,0,0,0x15)
    } catch { } # Sizing is optional. Still use the available console if possible.
    try {
        if ([Console]::WindowWidth -lt 42 -or [Console]::WindowHeight -lt 10) { return }
        $View.Cursor=[Console]::CursorVisible
        $View.Ink=[Console]::ForegroundColor
        [Console]::CursorVisible=$false
        $View.Panel=$true
    } catch {}
}

function Restore-RoomConsole($View) {
    if (!$View.Panel) { return }
    try {
        [Console]::CursorVisible=$View.Cursor
        [Console]::ForegroundColor=$View.Ink
    } catch {}
    $View.Panel=$false
}

function Write-RoomRows($View,[int]$Width,[int]$Height) {
    $resize=$Width -ne $View.Width -or $Height -ne $View.Height
    if (!$resize -and !$View.Dirty) { return }
    $rows=@(Get-RoomRows $View $Width $Height)
    $limit=if ($resize -and $View.LastRows.Count) { $Height } else { [Math]::Max($View.LastRows.Count,$rows.Count) }
    for ($i=0; $i -lt $limit; $i++) {
        $row=if ($i -lt $rows.Count) { $rows[$i] } else { @{ Text=''; Color='Gray' } }
        if (!$resize -and $i -lt $View.LastRows.Count) {
            $old=$View.LastRows[$i]
            if ($old.Text -ceq $row.Text -and $old.Color -eq $row.Color) { continue }
        }
        Write-RoomRow $i $row $Width
    }
    $View.Width=$Width
    $View.Height=$Height
    $View.LastRows=$rows
    $View.Dirty=$false
}

function Write-RoomRow([int]$Y,$Row,[int]$Width) {
    [Console]::SetCursorPosition(0,$Y)
    [Console]::ForegroundColor=$Row.Color
    [Console]::Write($Row.Text)
    # Use the console's actual advance for the tail, even with mixed fonts.
    $rest=$Width-1-[Console]::CursorLeft
    if ($rest -gt 0) { [Console]::Write(' ' * $rest) }
}

function Get-RoomConsoleSize {
    return @{ Width=[Console]::WindowWidth; Height=[Console]::WindowHeight }
}

function Show-RoomView($View,[long]$Now,[switch]$Force) {
    if (!$Force -and $Now -lt $View.NextPaint) { return }
    if ($View.Panel) {
        try {
            $size=Get-RoomConsoleSize
            if ($size.Width -lt 42 -or $size.Height -lt 10) { throw 'Small console' }
            Write-RoomRows $View $size.Width $size.Height
            $View.NextPaint=$Now+500
            return
        } catch {
            Restore-RoomConsole $View
            Write-Host ''
            $View.Pending=$View.Values.Clone()
            foreach ($eventRow in $View.Events) {
                Write-Host "[$($eventRow.Time)] $($eventRow.Text)" -ForegroundColor $eventRow.Color
            }
        }
    }
    # In line mode print events immediately and sample only the latest status per field.
    foreach ($key in $View.Order) {
        $item=$View.Pending[$key]
        if ($item) { Write-Host "[$($item.Time)] $($item.Text)" -ForegroundColor $item.Color }
    }
    $View.Pending.Clear()
    $View.NextPaint=$Now+2500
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
$view=New-RoomView $MapOnly.IsPresent
$view.Footer=[IO.Path]::GetFileName($destination)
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
$endTime=''
try {
    $parent=[Diagnostics.Process]::GetProcessById($EditorId)
    if ($Host.Name -eq 'ConsoleHost') {
        try { [Console]::OutputEncoding=$utf8 } catch {}
        Initialize-RoomConsole $view $MapOnly.IsPresent
        try { $Host.UI.RawUI.WindowTitle="PICO  |  3DGS Live  |  $session" } catch {}
    }
    $reader=[IO.StreamReader]::new([IO.File]::Open($SessionLog,'Open','Read','ReadWrite, Delete'),$utf8)
    try {
        $writer=[IO.StreamWriter]::new($destination,$true,$utf8)
        $writer.AutoFlush=$true
    } catch {
        $view.Footer='合并日志不可写，保留 Unity 原始记录'
        Write-RoomLine '[日志] 无法写入合并日志，Unity 会继续保留本机记录。' Yellow
    }
    if ($MapOnly) { Write-RoomLine '===  3DGS  电脑预览  ===' Cyan -Intro }
    else { Write-RoomLine '===  PICO 4 Pro   /   3DGS  串流检查  ===' Cyan -Intro }
    Write-RoomLine "日志  $destination" DarkGray -Intro
    Write-RoomLine '绿 = 正常   黄 = 等待或需检查   青 = 事件   |   关闭本窗口不会停止 Unity' Cyan -Intro
    $hasAdb=!$MapOnly -and $Adb -and (Test-Path -LiteralPath $Adb -PathType Leaf)
    if (!$MapOnly -and !$hasAdb) { Show-RoomChange 'USB' '缺少 Unity Android SDK 的 adb.exe，头显视频统计不可用' $false }
    while (!$done -and !$parent.HasExited) {
        $now=$clock.ElapsedMilliseconds
        while ($null -ne ($line=$reader.ReadLine())) {
            $lastData=$now
            if ($line -notmatch '^(?<stamp>\S+) (OK|WAIT|EVENT|PERF|INFO|END) (.*)$') { continue }
            $kind=$Matches[1]
            $body=$Matches[2]
            $time=$Matches.stamp.Split('.')[0]
            if ($kind -eq 'END') { $done=$true; $endReason=$body; $endTime=$time; break }
            $color=switch ($kind) {
                'OK'    { 'Green' }
                'WAIT'  { 'Yellow' }
                'EVENT' { 'Cyan' }
                'PERF'  { 'White' }
                default { 'Gray' }
            }
            Write-RoomLine $body $color $time
        }
        if ($done) { break }
        if ($now-$lastData -gt 12000) {
            Show-RoomChange '主机' '尚未收到新的 Unity 状态，可能正在加载或暂停' $false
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
        Show-RoomView $view $clock.ElapsedMilliseconds
        Start-Sleep -Milliseconds 180
    }
    if (!$view.Panel) { Show-RoomView $view $clock.ElapsedMilliseconds -Force }
    Write-RoomLine "[结束] $endReason" Cyan $endTime
    if ($view.Panel) { Show-RoomView $view $clock.ElapsedMilliseconds -Force }
} finally {
    Restore-RoomConsole $view
    Stop-RoomProbe $probe
    if ($reader) { $reader.Dispose() }
    if ($writer) { $writer.Dispose() }
    if ($parent) { $parent.Dispose() }
}
Start-Sleep -Seconds 4
