param([string]$EditorData = 'E:\unity\6000.3.24f1\Editor\Data', [switch]$Offline)
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$runtime = Join-Path $root 'Assets\Office0\Runtime\Stream'
$framework = Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5'
$mono = Join-Path $EditorData 'MonoBleedingEdge\bin\mono.exe'
$dotnet = Join-Path $EditorData 'NetCoreRuntime\dotnet.exe'
$compiler = Join-Path $EditorData 'DotNetSdkRoslyn\csc.dll'
# No project import, NuGet restore, Python process, GPU or persistent test output.
$exe = Join-Path ([IO.Path]::GetTempPath()) ('GSP1-' + [Guid]::NewGuid().ToString('N') + '.exe')
try {
    & $dotnet $compiler /nologo /target:exe /warnaserror+ /optimize+ /nostdlib /define:UNITY_EDITOR_WIN `
        "/out:$exe" "/r:$framework\mscorlib.dll" "/r:$framework\System.dll" "/r:$framework\System.Core.dll" `
        "/r:$framework\Facades\netstandard.dll" "$runtime\GaussianProtocol.cs" "$runtime\GaussianReceiver.cs" `
        "$runtime\RgbdCompletion.cs" "$PSScriptRoot\GaussianStream\tests\csharp\ReceiverTests.cs"
    if ($LASTEXITCODE) { throw 'GSP test compilation failed' }
    if ($Offline) { & $mono $exe --offline } else { & $mono $exe }
    if ($LASTEXITCODE) { throw 'GSP receiver tests failed' }
} finally {
    if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe }
}
