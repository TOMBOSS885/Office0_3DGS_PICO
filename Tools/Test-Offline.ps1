# No Unity process, GPU training, ADB, cameras or network listeners.
param(
    [string]$EditorData = $env:UNITY_EDITOR_DATA,
    [string]$Python = 'py.exe'
)
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
if (!$EditorData) {
    $version = ((Get-Content "$root/ProjectSettings/ProjectVersion.txt" -First 1) -split ' ')[1]
    $EditorData = @("E:/unity/$version/Editor/Data", "$env:ProgramFiles/Unity/Hub/Editor/$version/Editor/Data") |
        Where-Object { Test-Path -LiteralPath "$_/DotNetSdkRoslyn/csc.dll" } | Select-Object -First 1
}
if (!$EditorData -or !(Test-Path -LiteralPath "$EditorData/DotNetSdkRoslyn/csc.dll")) {
    throw 'Set -EditorData to the Unity Editor/Data directory.'
}
$runtime = "$root/Assets/Office0/Runtime"
$framework = "$EditorData/MonoBleedingEdge/lib/mono/4.5"
function Invoke-RoomOfflineCheck([string]$Name, [string[]]$Sources, [string[]]$CheckArgs = @()) {
    $exe = Join-Path ([IO.Path]::GetTempPath()) ("$Name-" + [Guid]::NewGuid().ToString('N') + '.exe')
    try {
        $refs = @("/r:$framework/mscorlib.dll","/r:$framework/System.dll","/r:$framework/System.Core.dll",
                  "/r:$framework/Facades/netstandard.dll")
        & "$EditorData/NetCoreRuntime/dotnet.exe" "$EditorData/DotNetSdkRoslyn/csc.dll" /nologo /target:exe /parallel- /warnaserror+ /optimize+ /nostdlib /define:UNITY_EDITOR_WIN "/out:$exe" @refs @Sources
        if ($LASTEXITCODE) { throw "$Name compilation failed" }
        & "$EditorData/MonoBleedingEdge/bin/mono.exe" $exe @CheckArgs
        if ($LASTEXITCODE) { throw "$Name failed" }
    } finally {
        if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe }
    }
}

if (Test-Path -LiteralPath $Python -PathType Leaf) { $Python = (Resolve-Path -LiteralPath $Python).Path }
$pythonOptions = @('-B', '-X', 'utf8')
if ([IO.Path]::GetFileNameWithoutExtension($Python) -eq 'py') { $pythonOptions = @('-3.12') + $pythonOptions }
$oldPath = $env:PYTHONPATH
$oldInput = $env:OFFICE0_INPUT
Push-Location "$PSScriptRoot/GaussianStream"
try {
    $cameraRuntime = "$root/UserSettings/CameraRuntime"
    $dataset = "$root/UserSettings/Office0Rgbd.txt"
    if (!$env:PYTHONPATH -and (Test-Path -LiteralPath $cameraRuntime)) { $env:PYTHONPATH = $cameraRuntime }
    if (!$env:OFFICE0_INPUT -and (Test-Path -LiteralPath $dataset)) {
        $path = [IO.File]::ReadAllText($dataset).Trim()
        if ($path -match '^[A-Za-z]:[\\/]' -and (Test-Path -LiteralPath "$path/camera/frame000049.jpg")) {
            $env:OFFICE0_INPUT = $path
        }
    }
    # Deliberate allowlist. Full discovery also runs loopback and slow-client tests.
    $suites = @(
        'tests.test_full_map', 'tests.test_gaussian_fusion', 'tests.test_realsense_source',
        'tests.test_gpsslam_mapper', 'tests.test_odometry',
        'tests.test_gaussian_stream.PackingTests', 'tests.test_gaussian_stream.StateTests',
        'tests.test_pipeline.PipelineTests.test_registered_mapper_uses_shared_source_and_state_without_opening_devices',
        'tests.test_pipeline.PipelineTests.test_invalid_fusion_metadata_never_advances_tracker_or_preview',
        'tests.test_pipeline.PipelineTests.test_bad_depth_and_failed_tracking_never_advance_the_map_source',
        'tests.test_pipeline.PipelineTests.test_service_stop_cancels_a_blocked_lightweight_source',
        'tests.test_pipeline.PipelineTests.test_finite_capture_releases_watcher_before_service_shutdown',
        'tests.test_pipeline.PipelineTests.test_cancel_at_initial_handshake_closes_socket',
        'tests.test_pipeline.PipelineTests.test_cancel_wakes_remote_read_without_link_failure_or_stale_pair',
        'tests.test_rgbd_preview.PreviewTests.test_complete_waits_for_display_but_eof_and_stop_cancel',
        'tests.test_rgbd_preview.PreviewTests.test_last_frame_arrives_after_map_complete',
        'tests.test_rgbd_preview.PreviewTests.test_finish_wakes_slow_decoder_without_dropping_the_last_pair',
        'tests.test_rgbd_stream.ProtocolTests.test_fragmentation_consecutive_pairs_and_partial_eof'
    )
    & $Python @pythonOptions -m unittest @suites
    if ($LASTEXITCODE) { throw 'Offline mapping checks failed' }
    & $Python @pythonOptions "$PSScriptRoot/LivePreview/test_interaction_receiver.py"
    if ($LASTEXITCODE) { throw 'Interaction protocol checks failed' }
} finally {
    $env:PYTHONPATH = $oldPath
    $env:OFFICE0_INPUT = $oldInput
    Pop-Location
}

Invoke-RoomOfflineCheck MapperChecks @(
    "$runtime/Stream/LocalMapper.cs", "$runtime/Stream/MapperProgress.cs", "$runtime/Stream/LocalMapServer.cs",
    "$root/Assets/Editor/MapMonitorLines.cs", "$PSScriptRoot/GaussianStream/tests/csharp/MapperChecks.cs"
)
Invoke-RoomOfflineCheck PreviewSwitchChecks @(
    "$runtime/Stream/RgbdPreview.cs", "$runtime/Stream/RgbdCompletion.cs",
    "$runtime/Stream/GaussianProtocol.cs", "$runtime/Stream/GaussianReceiver.cs",
    "$runtime/Stream/LocalMapServer.cs", "$runtime/Stream/LocalMapper.cs", "$runtime/Stream/MapperProgress.cs",
    "$PSScriptRoot/GaussianStream/tests/csharp/PreviewSwitchChecks.cs"
) @($Python)
Invoke-RoomOfflineCheck InteractionWriterChecks @(
    "$runtime/InteractionMirror.cs", "$runtime/InteractionWriter.cs", "$PSScriptRoot/LivePreview/InteractionWriterChecks.cs"
)
& "$PSScriptRoot/Test-GaussianStream.ps1" -EditorData $EditorData -Offline
& "$PSScriptRoot/GaussianStream/Test-StaticLimit.ps1" -EditorData $EditorData
& "$PSScriptRoot/Test-HandGesture.ps1" -EditorData $EditorData
& "$PSScriptRoot/Test-RoomTurn.ps1" -EditorData $EditorData
if (Test-Path -LiteralPath "$root/Library/ScriptAssemblies/Unity.Mathematics.dll") {
    & "$PSScriptRoot/Test-PreviewPolicy.ps1" -EditorData $EditorData
} else { Write-Warning 'LOD checks skipped: Unity.Mathematics.dll not yet generated.' }
Write-Output 'PASS offline checks. See above for optional skips.'
