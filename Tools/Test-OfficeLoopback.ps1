param(
    [string]$EditorData='E:\unity\6000.3.24f1\Editor\Data',
    [string]$Python=(Get-Command py.exe -ErrorAction Stop).Source,
    [string]$RgbdDir=$env:ROOMXR_OFFICE_RGBD,
    [switch]$GpsSlam,
    [string]$GpsRoot=$env:GPS_SLAM_ROOT
)
$ErrorActionPreference='Stop'
$root=(Get-Item (Join-Path $PSScriptRoot '..')).FullName
$output=Join-Path $root 'Logs\OfficeLoopback'
[void][IO.Directory]::CreateDirectory($output)
$framework=Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5'
$src=Join-Path $root 'Assets\Office0\Runtime\Stream'
$exe=Join-Path $output 'OfficeLoopback.exe'
$memory=Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
if ($memory.CommitLimit-$memory.CommittedBytes -lt 6GB -or $memory.AvailableMBytes -lt 4096) {Write-Warning 'Low memory headroom. Continuing in warning-only mode.'}
if ($GpsSlam -and ($memory.CommitLimit-$memory.CommittedBytes -lt 10GB -or $memory.AvailableMBytes -lt 6144)) {Write-Warning 'Low GPS-SLAM headroom. Continuing in warning-only mode.'}
& "$EditorData\NetCoreRuntime\dotnet.exe" "$EditorData\DotNetSdkRoslyn\csc.dll" /nologo /target:exe /optimize+ /nostdlib /define:UNITY_EDITOR_WIN "/out:$exe" "/r:$framework\mscorlib.dll" "/r:$framework\System.dll" "/r:$framework\System.Core.dll" "/r:$framework\Facades\netstandard.dll" "$src\GaussianProtocol.cs" "$src\GaussianReceiver.cs" "$src\StreamUploadPlan.cs" "$src\LocalMapper.cs" "$src\MapperProgress.cs" "$src\LocalMapServer.cs" "$PSScriptRoot\GaussianStream\tests\csharp\OfficeLoopback.cs"
if ($LASTEXITCODE) {throw 'Office loopback compilation failed'}
Push-Location $root
try {
    if (!$RgbdDir) { $RgbdDir = [IO.File]::ReadAllText((Join-Path $root 'UserSettings/Office0Rgbd.txt')).Trim() }
    $options = @($Python, $RgbdDir)
    if ($GpsSlam) {
        if (!$GpsRoot) { $GpsRoot = [IO.File]::ReadAllText((Join-Path $root 'UserSettings/GpsSlamRoot.txt')).Trim() }
        if (!(Test-Path -LiteralPath $GpsRoot -PathType Container)) {throw 'Missing GPS-SLAM root'}
        $options += $GpsRoot
    }
    & "$EditorData\MonoBleedingEdge\bin\mono.exe" $exe @options
    if ($LASTEXITCODE) {throw 'Office loopback failed'}
} finally { Pop-Location }
