<# Exercises cleanup with a fake WPR; never starts an ETW recording. #>
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'capture-gpu-timeline.ps1') -ValidateOnly
[xml]$profileXml = Get-Content -LiteralPath $profile -Raw
if ($profileXml.WindowsPerformanceRecorder.Profiles.EventProvider.Where({$_.Id -eq 'DxgKrnl'}).NonPagedMemory -ne 'true') {
    throw 'GPU kernel provider must use nonpaged memory.'
}
$testRoot = Join-Path (Split-Path $PSScriptRoot -Parent) ('build\gpu-timeline-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
function Start-Sleep { param($Seconds) }
function wpr.exe {
    $script:calls.Add(@($args))
    $global:LASTEXITCODE = 0
    if ($args[0] -eq '-start' -and $script:scenario -eq 'start-fails') { $global:LASTEXITCODE = 1 }
    if ($args[0] -eq '-stop') {
        if ($script:scenario -eq 'save-fails') { $global:LASTEXITCODE = 1 }
        elseif ($script:scenario -ne 'missing-output') { [IO.File]::WriteAllText($args[1], 'test trace') }
    }
}
function tracerpt.exe {
    $global:LASTEXITCODE = 0
    if ($script:scenario -eq 'decode-fails') { $global:LASTEXITCODE = 1; return }
    $reportPath = $args[[Array]::IndexOf($args, '-report') + 1]
    $eventCount = if ($script:scenario -eq 'no-gpu-events') { 0 } else { 123 }
    $lostCount = if ($script:scenario -eq 'lost-events') { 1 } else { 0 }
    @"
<Report><Table name="collection"><Item><Data name="lostEvents">$lostCount</Data></Item></Table>
<Table name="events"><Item><Data name="payloadGuid">{802ec45a-1e99-4b83-9920-87c98277ba9d}</Data><Data name="count">$eventCount</Data></Item></Table></Report>
"@ | Set-Content -LiteralPath $reportPath -Encoding UTF8
}
try {
    foreach ($scenario in @('success', 'start-fails', 'save-fails', 'missing-output', 'existing-output', 'decode-fails', 'no-gpu-events', 'lost-events')) {
        $calls = New-Object 'System.Collections.Generic.List[object]'
        $directory = Join-Path $testRoot $scenario
        New-Item -ItemType Directory -Path $directory | Out-Null
        if ($scenario -eq 'existing-output') { Set-Content -LiteralPath (Join-Path $directory 'gpu.etl') -Value 'keep me' }
        $failed = $false
        try { Save-GpuTimeline -Directory $directory -Profile $profile } catch { $failed = $true }
        if ($failed -ne ($scenario -ne 'success')) { throw "Wrong result: $scenario" }
        $expected = switch ($scenario) {
            'success' { '-start,-stop' }
            'start-fails' { '-start' }
            'save-fails' { '-start,-stop,-cancel' }
            'missing-output' { '-start,-stop' }
            'existing-output' { '' }
            default { '-start,-stop' }
        }
        if (($calls | ForEach-Object { $_[0] }) -join ',' -ne $expected) { throw "Wrong cleanup: $scenario" }
        $sessionNames = @($calls | ForEach-Object {
            if ($_[$_.Count - 2] -ne '-instancename' -or $_[-1] -notmatch '^BannerlordVR-GPU-[a-f0-9]{32}$') {
                throw "Unscoped WPR call: $scenario"
            }
            $_[-1]
        } | Select-Object -Unique)
        if ($calls.Count -gt 0 -and $sessionNames.Count -ne 1) { throw "Session changed: $scenario" }
        if ($calls.Count -gt 0) {
            $metadata = Get-Content -LiteralPath (Join-Path $directory 'capture.json') -Raw | ConvertFrom-Json
            $savedExpected = $scenario -in @('success', 'decode-fails', 'no-gpu-events', 'lost-events')
            if ($metadata.saved -ne $savedExpected -or $metadata.session -ne $sessionNames[0] -or
                $metadata.gpu_events_validated -ne ($scenario -eq 'success')) {
                throw "Incorrect capture result metadata: $scenario"
            }
            $recovery = Get-Content -LiteralPath (Join-Path $directory 'STOP-CAPTURE.cmd')
            if ($recovery[1] -ne ('wpr.exe -cancel -instancename ' + $sessionNames[0])) {
                throw "Unscoped recovery command: $scenario"
            }
        }
        if ($scenario -eq 'existing-output' -and (Get-Content -LiteralPath (Join-Path $directory 'gpu.etl') -Raw).Trim() -ne 'keep me') {
            throw 'Existing trace was overwritten.'
        }
        Write-Host "PASS: $scenario"
    }
} finally {
    Remove-Item Function:\wpr.exe
    Remove-Item Function:\Start-Sleep
    Remove-Item Function:\tracerpt.exe
}
