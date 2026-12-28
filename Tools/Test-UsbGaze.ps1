param([string]$EditorData='E:\unity\6000.3.24f1\Editor\Data',[switch]$Device)
$ErrorActionPreference='Stop'
$out=Join-Path $PSScriptRoot '..\Logs\UsbGazeChecks'
[void](New-Item -ItemType Directory -Force $out)
$exe=Join-Path $out 'UsbGazeChecks.exe'
$framework=Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5'
$compiler=Join-Path $EditorData 'DotNetSdkRoslyn\csc.dll'
& (Join-Path $EditorData 'NetCoreRuntime\dotnet.exe') $compiler /nologo /target:exe /optimize+ /nostdlib /define:UNITY_EDITOR_WIN /define:ROOMXR_TESTS "/out:$exe" "/r:$framework\mscorlib.dll" "/r:$framework\System.dll" "/r:$framework\System.Core.dll" (Join-Path $PSScriptRoot '..\Assets\Office0\Runtime\UsbGazeClient.cs') (Join-Path $PSScriptRoot 'LivePreview\UsbGazeChecks.cs')
if($LASTEXITCODE){throw 'USB gaze compilation failed.'}
$parameters=@()
if($Device){$parameters+=Join-Path $EditorData 'PlaybackEngines\AndroidPlayer\SDK\platform-tools\adb.exe'}
& (Join-Path $EditorData 'MonoBleedingEdge\bin\mono.exe') $exe @parameters
if($LASTEXITCODE){throw 'No fresh USB gaze or test failed.'}
