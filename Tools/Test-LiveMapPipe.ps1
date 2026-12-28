param(
    [string]$EditorData='E:\unity\6000.3.24f1\Editor\Data',
    [string]$Python=(Get-Command py.exe -ErrorAction Stop).Source,
    [string]$GpsRoot
)
$ErrorActionPreference='Stop'
$root=(Get-Item (Join-Path $PSScriptRoot '..')).FullName
$output=Join-Path $root 'Logs\LiveMapChecks'
[void][IO.Directory]::CreateDirectory($output)
$framework=Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5'
$json=(Get-ChildItem "$root\Library\PackageCache\com.unity.nuget.newtonsoft-json*\Runtime\Newtonsoft.Json.dll"|Select-Object -First 1).FullName
Copy-Item -LiteralPath $json -Destination $output -Force
$runtime=Join-Path $root 'Assets\Office0\Runtime'
$exe=Join-Path $output 'PipeCheck.exe'
& "$EditorData\NetCoreRuntime\dotnet.exe" "$EditorData\DotNetSdkRoslyn\csc.dll" /nologo /target:exe /optimize+ /nostdlib /define:UNITY_EDITOR_WIN "/out:$exe" "/r:$framework\mscorlib.dll" "/r:$framework\System.dll" "/r:$framework\System.Core.dll" "/r:$framework\Facades\netstandard.dll" "/r:$json" "$runtime\LiveMapPipe.cs" "$runtime\LiveMapPacket.cs" "$PSScriptRoot\LivePreview\LiveMapPipeChecks.cs"
if ($LASTEXITCODE) {throw 'Compile failed'}
if (!$GpsRoot) {
    $GpsRoot=Join-Path $output 'synthetic'
    [void][IO.Directory]::CreateDirectory((Join-Path $GpsRoot 'studio'))
    Copy-Item -LiteralPath "$PSScriptRoot\LivePreview\fake_map_stream.py" -Destination "$GpsRoot\studio\vr_replay.py" -Force
} else {
    $GpsRoot=(Get-Item -LiteralPath $GpsRoot).FullName
    if (!(Test-Path -LiteralPath "$GpsRoot\studio\vr_replay.py")) {throw 'Missing GPS-SLAM VR script'}
    $m=Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
    if ($m.CommitLimit-$m.CommittedBytes -lt 8GB -or $m.AvailableMBytes -lt 6144){throw 'Not enough memory headroom to start CUDA'}
}
& "$EditorData\MonoBleedingEdge\bin\mono.exe" $exe $Python $GpsRoot
if ($LASTEXITCODE) {throw 'Live pipe test failed'}
