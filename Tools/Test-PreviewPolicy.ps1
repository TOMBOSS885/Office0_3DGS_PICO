param([string]$EditorData='E:\unity\6000.3.24f1\Editor\Data',[string]$Ply)
$ErrorActionPreference='Stop'
$root=(Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$out=Join-Path $root 'Logs\PreviewPolicyChecks'
[void](New-Item -ItemType Directory -Force $out)
$math=Join-Path $root 'Library\ScriptAssemblies\Unity.Mathematics.dll'
if(!(Test-Path -LiteralPath $math)){throw 'Missing the compiled Unity.Mathematics library for this project.'}
Copy-Item -LiteralPath $math -Destination $out -Force
$exe=Join-Path $out 'PreviewPolicyChecks.exe'
$framework=Join-Path $EditorData 'MonoBleedingEdge\lib\mono\4.5'
$compiler=Join-Path $EditorData 'DotNetSdkRoslyn\csc.dll'
& (Join-Path $EditorData 'NetCoreRuntime\dotnet.exe') $compiler /nologo /target:exe /optimize+ /nostdlib /define:UNITY_EDITOR_WIN "/out:$exe" "/r:$framework\mscorlib.dll" "/r:$framework\Facades\netstandard.dll" "/r:$math" (Join-Path $root 'Assets\Office0\Runtime\PreviewPolicy.cs') (Join-Path $PSScriptRoot 'LivePreview\PreviewPolicyChecks.cs')
if($LASTEXITCODE -ne 0){throw 'Preview policy compilation failed.'}
$cloudArgs=@()
if($Ply){$cloudArgs+= (Resolve-Path -LiteralPath $Ply).Path}
& (Join-Path $EditorData 'MonoBleedingEdge\bin\mono.exe') $exe @cloudArgs
if($LASTEXITCODE -ne 0){throw 'Preview policy check failed.'}
