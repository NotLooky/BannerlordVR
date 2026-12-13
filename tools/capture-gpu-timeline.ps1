<# Run as administrator after loading the tavern. No game/config files are written. #>
[CmdletBinding()]
param([switch]$ValidateOnly)
$ErrorActionPreference = 'Stop'
$profile = Join-Path $PSScriptRoot 'gpu-timeline.wprp'

function Assert-GpuTraceReport([string]$Path) {
    [xml]$report = Get-Content -LiteralPath $Path -Raw
    $lost = $report.SelectSingleNode("//Table[@name='collection']/Item/Data[@name='lostEvents']")
    if ($null -eq $lost -or [long]$lost.InnerText -ne 0) { throw 'Trace has missing or nonzero lost-event counts.' }
    $gpuEvents = 0L
    foreach ($item in $report.SelectNodes("//Table[@name='events']/Item")) {
        $provider = $item.SelectSingleNode("Data[@name='payloadGuid']")
        if ($provider -and $provider.InnerText -ieq '{802ec45a-1e99-4b83-9920-87c98277ba9d}') {
            $gpuEvents += [long]$item.SelectSingleNode("Data[@name='count']").InnerText
        }
    }
    if ($gpuEvents -eq 0) { throw 'Trace saved, but GPU kernel events are missing. Keep the files for diagnosis.' }
    Write-Host "Validated $gpuEvents GPU kernel events, zero reported event loss."
}

function Save-GpuTimeline([string]$Directory, [string]$Profile) {
    $session = 'BannerlordVR-GPU-' + [Guid]::NewGuid().ToString('N')
    $etl = Join-Path $Directory 'gpu.etl'
    if (Test-Path -LiteralPath $etl) { throw "Refusing to overwrite $etl" }
    $started = $false
    $metadata = [ordered]@{ session = $session; start_utc = $null; end_utc = $null; saved = $false; gpu_events_validated = $false }
    $metadata | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Directory 'capture.json') -Encoding UTF8
    # Keep recovery possible even if the recording console is forcibly closed.
    @('@echo off', "wpr.exe -cancel -instancename $session", 'pause') |
        Set-Content -LiteralPath (Join-Path $Directory 'STOP-CAPTURE.cmd') -Encoding ASCII
    try {
        & wpr.exe -start ($Profile + '!GpuTimeline') -instancename $session |
            Tee-Object -FilePath (Join-Path $Directory 'wpr-start.txt') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "WPR start failed: $LASTEXITCODE" }
        $started = $true
        $metadata.start_utc = [DateTime]::UtcNow.ToString('o')
        Write-Host 'Recording for 15 seconds. Hold the NPC view steady.'
        Start-Sleep -Seconds 15
        $metadata.end_utc = [DateTime]::UtcNow.ToString('o')
        & wpr.exe -stop $etl 'BannerlordVR stationary NPC view' -skipPdbGen -instancename $session |
            Tee-Object -FilePath (Join-Path $Directory 'wpr-stop.txt') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "WPR save failed: $LASTEXITCODE" }
        $started = $false
        if (-not (Test-Path -LiteralPath $etl) -or (Get-Item -LiteralPath $etl).Length -eq 0) {
            throw 'WPR returned success but no nonempty GPU trace was saved.'
        }
        $metadata.saved = $true
        Write-Host 'Recording stopped. Checking GPU events; this may take about 30 seconds.'
        $report = Join-Path $Directory 'trace-report.xml'
        & tracerpt.exe $etl -o NUL -summary (Join-Path $Directory 'trace-summary.txt') -report $report -y | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Trace decoding failed: $LASTEXITCODE" }
        Assert-GpuTraceReport -Path $report
        $metadata.gpu_events_validated = $true
    } finally {
        if ($started) {
            & wpr.exe -cancel -instancename $session | Out-Host
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "Cleanup failed. Run as administrator: wpr -cancel -instancename $session"
            }
        }
        $metadata | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Directory 'capture.json') -Encoding UTF8
    }
}

& wpr.exe -profiledetails ($profile + '!GpuTimeline') | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Windows rejected the GPU recording profile.' }
if ($ValidateOnly) { return }

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Windows requires elevation for this GPU trace. Right-click CAPTURE-GPU-TIMELINE.cmd and choose Run as administrator.'
}
$game = @(Get-Process | Where-Object { $_.ProcessName -match 'Bannerlord|TaleWorlds\.MountAndBlade' })
if ($game.Count -eq 0) { throw 'Launch Bannerlord and load the tavern before starting this capture.' }

$directory = Join-Path (Split-Path $PSScriptRoot -Parent) ('build\gpu-timeline-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
New-Item -ItemType Directory -Path $directory -ErrorAction Stop | Out-Null
$game | Select-Object ProcessName,Id | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'game.json') -Encoding UTF8
Copy-Item -LiteralPath $profile -Destination (Join-Path $directory 'profile.wprp')
Write-Host "Output: $directory"
Write-Host 'Capture begins in 45 seconds. Put the headset on and look toward the tavern NPCs.'
Start-Sleep -Seconds 45
Save-GpuTimeline -Directory $directory -Profile $profile
Write-Host "Capture finished: $directory\gpu.etl"
