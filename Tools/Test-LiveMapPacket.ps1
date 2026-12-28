# Windows PowerShell, synthetic checks by default. For a matching final snapshot:
# .\Tools\Test-LiveMapPacket.ps1 -Packet .\last.bin -Count 12345 -Ply .\point_cloud.ply
param(
    [string]$EditorData = 'E:\unity\6000.3.24f1\Editor\Data',
    [string]$Packet,
    [ValidateRange(1,3000000)][int]$Count,
    [string]$Ply
)
$ErrorActionPreference = 'Stop'
$parameters = @()
if ($PSBoundParameters.ContainsKey('Packet') -or $PSBoundParameters.ContainsKey('Count') -or $PSBoundParameters.ContainsKey('Ply')) {
    if (!$Packet -or !$Count) { throw 'Supply -Packet <raw LIVE_MAP file> -Count <points> [-Ply <matching binary SH2 PLY>].' }
    $parameters += (Get-Item -LiteralPath $Packet).FullName
    $parameters += [string]$Count
    if ($PSBoundParameters.ContainsKey('Ply')) {
        if (!$Ply) { throw 'Expected a PLY path.' }
        $parameters += (Get-Item -LiteralPath $Ply).FullName
    }
}

$framework = Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5'
$compiler = Join-Path $EditorData 'DotNetSdkRoslyn\csc.dll'
$dotnet = Join-Path $EditorData 'NetCoreRuntime\dotnet.exe'
$mono = Join-Path $EditorData 'MonoBleedingEdge\bin\mono.exe'
$source = Join-Path $PSScriptRoot '..\Assets\Office0\Runtime\LiveMapPacket.cs'
$checks = Join-Path $PSScriptRoot 'LivePreview\LiveMapPacketChecks.cs'
$exe = Join-Path ([IO.Path]::GetTempPath()) ('LiveMapPacketChecks-' + [Guid]::NewGuid().ToString('N') + '.exe')
try {
    & $dotnet $compiler /nologo /noconfig /target:exe /langversion:9.0 /optimize+ /nostdlib /warnaserror+ /define:UNITY_EDITOR_WIN "/out:$exe" "/r:$framework\mscorlib.dll" "/r:$framework\System.dll" "/r:$framework\System.Core.dll" $source $checks
    if ($LASTEXITCODE -ne 0) { throw 'LiveMapPacket checks did not compile.' }
    & $mono $exe @parameters
    if ($LASTEXITCODE -ne 0) { throw 'LiveMapPacket checks failed.' }
}
finally {
    if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe -Force }
}
