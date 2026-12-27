param([string]$Log=(Join-Path $env:LOCALAPPDATA 'Unity\Editor\Editor.log'),[int]$Last=10)
$ErrorActionPreference='Stop'
if($Last -lt 1){throw 'Use -Last with a positive number of three-second intervals.'}
$valid=$false
$fast='initial'
$rows=foreach($line in Get-Content -LiteralPath $Log -Encoding UTF8){
    if($line -match 'LIVE_TEST fast=(\w+)'){$fast=$Matches[1]}
    if($line -match 'LIVE_XR fps=([\d.]+) stereo=True twoEyeViews=True passes=[1-9]\d* size=[1-9]\d*x[1-9]\d* headTracked=True .*visible=(\d+)'){
        $fps=$Matches[1];$visible=$Matches[2];$valid=$true
    }elseif($line.Contains('LIVE_XR ')){$valid=$false}
    if($line -match 'LIVE_TIMING ([0-9:.]+)'){$stamp=$Matches[1]}
    if($valid -and $line -match 'LIVE_RENDER gate=(\d+) p50=([\d.]+) p95=([\d.]+) p99=([\d.]+) ms late=(\d+)/(\d+) turning=(\d+)'){
        [pscustomobject]@{
            HostTime=$stamp; FPS=$fps; Visible=$visible; Fast=$fast; Pace=$Matches[1];
            P50ms=$Matches[2]; P95ms=$Matches[3]; P99ms=$Matches[4];
            Over21ms=[int]$Matches[5]; Frames=[int]$Matches[6]; Turning=[int]$Matches[7]
        }
        $valid=$false
    }
}
if(!$rows){throw 'No tracked stereo render samples yet. Check the Unity and PDC logs.'}
$rows | Select-Object -Last $Last
