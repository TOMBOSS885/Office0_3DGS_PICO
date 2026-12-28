param(
    [string]$EditorData='E:\unity\6000.3.24f1\Editor\Data',
    [string]$Python=(Get-Command py.exe -ErrorAction Stop).Source,
    [string]$GpsRoot,
    [string]$ProtocolRoot
)
$ErrorActionPreference='Stop'
if ($GpsRoot -and $ProtocolRoot) { throw 'Choose CPU protocol test or CUDA integration, never both.' }
$root=(Get-Item (Join-Path $PSScriptRoot '..')).FullName
$output=Join-Path $root 'Logs\LiveMapChecks'
[void][IO.Directory]::CreateDirectory($output)
$framework=Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5'
$json=(Get-ChildItem "$root\Library\PackageCache\com.unity.nuget.newtonsoft-json*\Runtime\Newtonsoft.Json.dll"|Select-Object -First 1).FullName
Copy-Item -LiteralPath $json -Destination $output -Force
$runtime=Join-Path $root 'Assets\Office0\Runtime'
$exe=Join-Path $output 'PipeCheck.exe'
& "$EditorData\NetCoreRuntime\dotnet.exe" "$EditorData\DotNetSdkRoslyn\csc.dll" /nologo /target:exe /optimize+ /nostdlib /define:UNITY_EDITOR_WIN "/out:$exe" "/r:$framework\mscorlib.dll" "/r:$framework\System.dll" "/r:$framework\System.Core.dll" "/r:$framework\Facades\netstandard.dll" "/r:$json" "$runtime\LiveMapPipe.cs" "$runtime\LiveMapPacket.cs" "$runtime\LiveMapFlow.cs" "$PSScriptRoot\LivePreview\LiveMapPipeChecks.cs"
if ($LASTEXITCODE) {throw 'Compile failed'}
if ($ProtocolRoot) {
    # Import the real Python wire implementation, with a CPU-only producer.
    # Do not execute the trainer entry point or modify the GPS-SLAM checkout.
    $src=(Get-Item -LiteralPath (Join-Path $ProtocolRoot 'studio/vr_replay.py')).DirectoryName
    $GpsRoot=Join-Path $output ('cpu-wire-'+[Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory((Join-Path $GpsRoot 'studio'))
    Copy-Item -LiteralPath "$PSScriptRoot\LivePreview\cpu_vr_peer.py" -Destination "$GpsRoot\studio\vr_replay.py" -Force
    [IO.File]::WriteAllText("$GpsRoot\source.txt",$src)
} elseif (!$GpsRoot) {
    $GpsRoot=Join-Path $output 'synthetic'
    [void][IO.Directory]::CreateDirectory((Join-Path $GpsRoot 'studio'))
    Copy-Item -LiteralPath "$PSScriptRoot\LivePreview\fake_map_stream.py" -Destination "$GpsRoot\studio\vr_replay.py" -Force
} else {
    $GpsRoot=(Get-Item -LiteralPath $GpsRoot).FullName
    if (!(Test-Path -LiteralPath "$GpsRoot\studio\vr_replay.py")) {throw 'Missing GPS-SLAM VR script'}
    $m=Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
    if ($m.CommitLimit-$m.CommittedBytes -lt 10GB -or $m.AvailableMBytes -lt 6144){throw 'Not enough memory headroom to start CUDA'}
    $gpu = & nvidia-smi --query-gpu=memory.free --format=csv,noheader,nounits -i 0
    if ($LASTEXITCODE -ne 0 -or [int]$gpu -lt 4096){throw 'Need at least 4096 MiB free on GPU 0 for a standalone CUDA test'}
}
& "$EditorData\MonoBleedingEdge\bin\mono.exe" $exe $Python $GpsRoot
if ($LASTEXITCODE) {throw 'Live pipe test failed'}
if ($ProtocolRoot) {
    $trace=Get-Content -LiteralPath "$GpsRoot\transport.json" -Raw -Encoding utf8 | ConvertFrom-Json
    if ($trace.id -ne 'cpu-wire' -or $trace.summary.uniquePackets -ne 3 -or !$trace.summary.finalWritten -or
        $trace.summary.issues -or $trace.summary.incomplete -or $trace.summary.upstreamSkipped -or
        ($trace.published -join ',') -ne '13,25,100' -or ($trace.controls.command -join ',') -ne 'pause,resume' -or
        !$trace.controls[0].confirmed -or $trace.controls[1].confirmed -or $trace.controls[1].state -ne 'done' -or
        $trace.controls[1].bytes -ne 0 -or $trace.packets[-1].seq -le $trace.controls[1].seq -or
        $trace.packets[-1].mapped -ne 100 -or $trace.summary.bytes -ne 573440) {
        throw 'Python transport did not reconcile with the receiver'
    }
    Write-Output "PASS Python transport and C# Mono receiver agree on 3 maps, 2 controls, $($trace.summary.bytes) bytes and the final frame"
}
