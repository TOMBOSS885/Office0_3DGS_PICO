param([int]$BuildNumber=1,[switch]$DualInput,[string]$Scene,[string]$ProductName,[string]$PackageId,[string]$UnityEditor="E:\unity\6000.3.24f1\Editor\Unity.exe")
$ErrorActionPreference='Stop'
$root=(Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$stage=Join-Path $root 'Builds\AndroidWorkspace'
$out=Join-Path $root 'Builds\Android'
$log=Join-Path $root "Logs\Android-$BuildNumber.log"
if($Scene){
    if($Scene -notmatch '^Assets/Scenes/[a-zA-Z0-9_-]+\.unity$' -or !(Test-Path -LiteralPath (Join-Path $root $Scene))){throw 'Expected an existing scene in Assets/Scenes'}
    if($ProductName -notmatch '^[a-zA-Z0-9 _-]+$' -or $PackageId -notmatch '^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$'){throw 'Supply a product name and Android package ID'}
    $log=Join-Path $root "Logs\Android-$ProductName-$BuildNumber.log"
}
$env:ROOM_SCENE=$Scene
$env:ROOM_PRODUCT=$ProductName
$env:ROOM_PACKAGE=$PackageId
if(-not (Test-Path -LiteralPath $UnityEditor -PathType Leaf)){throw 'Missing Unity Editor'}
if(Test-Path -LiteralPath (Join-Path $stage 'Temp\UnityLockfile')){throw 'The build workspace is open in another Unity process'}
foreach($folder in $stage,$out,(Join-Path $root 'Logs')){[void](New-Item -Path $folder -ItemType Directory -Force)}
foreach($name in 'Assets','Packages','ProjectSettings'){
    $from=Join-Path $root $name
    $to=Join-Path $stage $name
    & robocopy.exe $from $to /E /R:2 /W:1 /NFL /NDL /NJH /NJS /NP /XJ
    if($LASTEXITCODE -ge 8){throw "Copy failed for $name"}
}
$baseName=if($Scene){$ProductName.Replace(' ','')}else{'GaussianRoom'}
$env:ROOM_APK_OUTPUT=Join-Path $out "$baseName-$BuildNumber.apk"
$env:ROOM_BUILD_NUMBER=[string]$BuildNumber
$env:ROOM_DUAL_INPUT=if($DualInput){'1'}else{'0'}
$proc=Start-Process -FilePath $UnityEditor -ArgumentList @('-batchmode','-quit','-projectPath',("`""+$stage+"`""),'-buildTarget','Android','-executeMethod','RoomAndroidBuild.BuildLocalTest','-logFile',("`""+$log+"`"")) -WindowStyle Hidden -PassThru
Write-Output "Unity $($proc.Id) writing $log"
$proc.WaitForExit()
if($proc.ExitCode -ne 0){throw "Unity build failed with $($proc.ExitCode). See $log"}
Get-Item -LiteralPath $env:ROOM_APK_OUTPUT | Select-Object FullName,Length,LastWriteTime
