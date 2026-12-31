param([string]$EditorData='E:\unity\6000.3.24f1\Editor\Data')
$ErrorActionPreference='Stop'
$root=(Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$out=Join-Path $root 'Logs\HandGestureChecks'
[void](New-Item -ItemType Directory -Force $out)
$compiler=Join-Path $EditorData 'DotNetSdkRoslyn\csc.dll'
$dotnet=Join-Path $EditorData 'NetCoreRuntime\dotnet.exe'
$mono=Join-Path $EditorData 'MonoBleedingEdge\bin\mono.exe'
$framework=Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5'
$exe=Join-Path $out 'HandGesturePolicyChecks.exe'
try {
    & $dotnet $compiler /nologo /target:exe /optimize+ /nostdlib /define:UNITY_EDITOR_WIN `
        "/out:$exe" "/r:$framework\mscorlib.dll" "/r:$framework\System.dll" `
        (Join-Path $root 'Assets\Office0\Runtime\HandGesturePolicy.cs') `
        (Join-Path $root 'Tools\LivePreview\HandGesturePolicyChecks.cs')
    if ($LASTEXITCODE) { throw 'Hand gesture policy compilation failed.' }
    & $mono $exe
    if ($LASTEXITCODE) { throw 'Hand gesture policy checks failed.' }
} finally {
    if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe -Force }
}
