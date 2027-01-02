param([string]$EditorData='E:\unity\6000.3.24f1\Editor\Data')
$ErrorActionPreference='Stop'
$checks=Join-Path $PSScriptRoot 'LivePreview'
$policy=Join-Path $PSScriptRoot '..\Assets\Office0\Runtime\RoomTurnPolicy.cs'
$tunneling=Join-Path $PSScriptRoot '..\Assets\Office0\Runtime\TunnelingPolicy.cs'
$dotnet=Join-Path $EditorData 'NetCoreRuntime\dotnet.exe'
$compiler=Join-Path $EditorData 'DotNetSdkRoslyn\csc.dll'
$mono=Join-Path $EditorData 'MonoBleedingEdge\bin\mono.exe'
$core=Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5\mscorlib.dll'
$exe=Join-Path $checks ("RoomTurnChecks.{0:N}.exe" -f [Guid]::NewGuid())
try {
    & $dotnet $compiler /nologo /target:exe /optimize+ /nostdlib /warnaserror+ "/r:$core" "/out:$exe" $policy $tunneling (Join-Path $checks 'RoomTurnChecks.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Room turn checks failed to compile.' }
    & $mono $exe
    if ($LASTEXITCODE -ne 0) { throw 'Room turn checks failed.' }
} finally {
    if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe -Force }
}
