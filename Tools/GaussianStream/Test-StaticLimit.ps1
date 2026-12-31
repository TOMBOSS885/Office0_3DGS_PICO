param([string]$EditorData = 'E:\unity\6000.3.24f1\Editor\Data')
$ErrorActionPreference = 'Stop'
$runtime = Join-Path $PSScriptRoot '..\..\Assets\Office0\Runtime'
$framework = Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5'
$exe = Join-Path ([IO.Path]::GetTempPath()) ('StaticLimit-' + [Guid]::NewGuid().ToString('N') + '.exe')
try {
    & "$EditorData\NetCoreRuntime\dotnet.exe" "$EditorData\DotNetSdkRoslyn\csc.dll" /nologo /target:exe /parallel- /warnaserror+ /optimize+ /nostdlib /define:UNITY_EDITOR_WIN `
        "/out:$exe" "/r:$framework\mscorlib.dll" "/r:$framework\System.dll" "/r:$framework\System.Core.dll" `
        "$runtime\StaticGaussianSource.cs" "$runtime\GaussianCloud.cs" "$runtime\GaussianPly.cs" `
        "$PSScriptRoot\tests\csharp\StaticLimitTests.cs"
    if ($LASTEXITCODE) { throw 'Static limit test compilation failed' }
    & "$EditorData\MonoBleedingEdge\bin\mono.exe" $exe
    if ($LASTEXITCODE) { throw 'Static limit tests failed' }
} finally {
    if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe }
}
