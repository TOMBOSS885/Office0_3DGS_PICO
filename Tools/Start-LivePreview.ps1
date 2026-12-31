param(
    [string]$Scene='Assets/Scenes/Map.unity',
    [string]$Plugin=$env:PICO_LIVE_PREVIEW,
    [string]$UnityEditor='E:\unity\6000.3.24f1\Editor\Unity.exe',
    [ValidateRange(0,0.5)][double]$OpacityTarget=0.16,
    [ValidateSet(-1,45,60,72,90,120)][int]$TargetFps=-1,
    [ValidateSet(0,60,72,80,90,100,120)][int]$PaceHz=90,
    [ValidateSet(30,45,60,72,90,120)][int]$LodHz=60,
    [ValidateSet(1,2)][int]$QueueDepth=1,
    [switch]$MeasurePacing,
    [switch]$FixedLod,
    [switch]$SkipFixedCopies,
    [switch]$CheckMemoryOnly,
    [switch]$Mirror,
    [switch]$ConfigureOnly
)
$ErrorActionPreference='Stop'
function Assert-PreviewMemory {
    # Headroom for the editor, import workers, the large Map, and other apps.
    # FreePhysicalMemory alone missed a near-exhausted Windows commit limit.
    $os=Get-CimInstance -ClassName Win32_OperatingSystem -Property FreeVirtualMemory,FreePhysicalMemory
    $commitGiB=[double]$os.FreeVirtualMemory / 1MB
    $ramGiB=[double]$os.FreePhysicalMemory / 1MB
    Write-Output ('Preview preflight: {0:N1} GiB commit headroom, {1:N1} GiB available RAM.' -f $commitGiB,$ramGiB)
    if($commitGiB -lt 10 -or $ramGiB -lt 5){
        Write-Warning 'Low memory. Continuing in warning-only mode. Actual allocation failures may still stop Unity.'
    }
}
Assert-PreviewMemory
if($CheckMemoryOnly){return}
$root=(Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$nameTag=if($ConfigureOnly){'LivePreviewCheck'}else{'LivePreview'}
$stage=Join-Path $root "Builds\$nameTag"
$log=Join-Path $root "Logs\$nameTag.log"
if(!(Test-Path -LiteralPath $UnityEditor -PathType Leaf)){throw 'Specify -UnityEditor with the full path to Unity.exe.'}
if($Scene -notmatch '^Assets/Scenes/[\w-]+\.unity$' -or !(Test-Path -LiteralPath (Join-Path $root $Scene))){throw 'Expected a saved scene in Assets/Scenes.'}
if(!$Plugin -and (Test-Path -LiteralPath (Join-Path $root 'Packages\com.unity.pico.livepreview\package.json'))){
    $Plugin=Join-Path $root 'Packages\com.unity.pico.livepreview'
}
if(!$Plugin){
    $local=Join-Path $root 'UserSettings\LivePreviewPlugin.txt'
    if(Test-Path -LiteralPath $local){$Plugin=(Get-Content -LiteralPath $local -Encoding UTF8 -Raw).Trim()}
}
if(!$Plugin){throw 'Specify -Plugin with the path to your PICO Unity Live Preview Plugin folder.'}
$Plugin=(Resolve-Path -LiteralPath $Plugin).Path
$pkg=Get-Content -LiteralPath (Join-Path $Plugin 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if($pkg.name -ne 'com.unity.pico.livepreview'){throw 'Expected the PICO Unity Live Preview Plugin.'}
if(Test-Path -LiteralPath (Join-Path $stage 'Temp\UnityLockfile')){throw 'The LivePreview copy is already open. Use Play there, or close that copy before synchronizing again.'}
foreach($folder in $stage,(Join-Path $root 'Logs')){[void](New-Item -Path $folder -ItemType Directory -Force)}
foreach($name in 'Assets','Packages','ProjectSettings'){
    & robocopy.exe (Join-Path $root $name) (Join-Path $stage $name) /E /R:2 /W:1 /NFL /NDL /NJH /NJS /NP /XJ /XD com.unity.pico.livepreview
    if($LASTEXITCODE -ge 8){throw "Copy failed for $name"}
}
$manifest=Join-Path $stage 'Packages\manifest.json'
$settings=Get-Content -LiteralPath $manifest -Encoding UTF8 -Raw | ConvertFrom-Json
$settings.dependencies | Add-Member NoteProperty $pkg.name ('file:'+$Plugin.Replace('\','/')) -Force
[IO.File]::WriteAllText($manifest, ($settings | ConvertTo-Json -Depth 20), [Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LivePreview\RoomLivePreview.cs') -Destination (Join-Path $stage 'Assets\Editor\RoomLivePreview.cs') -Force
[IO.File]::WriteAllText((Join-Path $stage 'PreviewScene.txt'),$Scene)
[IO.File]::WriteAllText((Join-Path $stage 'PreviewOpacity.txt'),$OpacityTarget.ToString([Globalization.CultureInfo]::InvariantCulture))
[IO.File]::WriteAllText((Join-Path $stage 'PreviewTiming.txt'),"$TargetFps $QueueDepth $([int]$MeasurePacing.IsPresent) $([int]$Mirror.IsPresent) $PaceHz $LodHz")
$arguments=@('-projectPath',('"'+$stage+'"'),'-buildTarget','Win64','-force-d3d11','-logFile',('"'+$log+'"'),'-executeMethod','RoomLivePreview.Open')
if($ConfigureOnly){$arguments+=@('-batchmode','-quit')}
if($FixedLod){$arguments+='-fixedLod'}
if($SkipFixedCopies){$arguments+='-skipFixedCopies'}
$window=if($ConfigureOnly){'Hidden'}else{'Normal'}
Assert-PreviewMemory
$proc=Start-Process -FilePath $UnityEditor -ArgumentList $arguments -WindowStyle $window -PassThru
Write-Output "PICO Live Preview $($pkg.version) | Unity PID $($proc.Id) | $log"
if($ConfigureOnly){
    # Only the disposable batch process launched above can be stopped here.
    # Never terminate an interactive editor, a PDC session or another user's job.
    $minimum=[double]::PositiveInfinity
    while(!$proc.WaitForExit(350)){
        $os=Get-CimInstance -ClassName Win32_OperatingSystem -Property FreeVirtualMemory,FreePhysicalMemory
        $free=[double]$os.FreeVirtualMemory/1MB
        $minimum=[Math]::Min($minimum,$free)
        if($free -lt 5 -or $os.FreePhysicalMemory -lt (3*1MB)){
            Write-Warning 'Low memory sampled during diagnostic. Continuing in warning-only mode.'
        }
    }
    Write-Output ('Minimum sampled commit headroom: {0:N2} GiB.' -f $minimum)
    if($proc.ExitCode -ne 0){throw "Unity error $($proc.ExitCode). Check $log"}
}
