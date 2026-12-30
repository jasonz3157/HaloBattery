#Requires -Version 7.2
# Exercise the exact just-built program using its isolated demo and authenticated
# QA commands. No input injection, physical devices or installation.
param([Parameter(Mandatory)][string]$Publish)
$ErrorActionPreference = 'Stop'
$nonce = 'card_' + [guid]::NewGuid().ToString('N')
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $Publish 'HaloBattery.exe'))
$start.UseShellExecute = $false
$start.WorkingDirectory = $Publish
$start.Environment['HALOBATTERY_SHELL_QA_TOKEN'] = $nonce
$start.Arguments = '--demo-tray --run-for 60'
$app = [Diagnostics.Process]::Start($start)
$pipeName = "HaloBattery.ShellQa.$($app.Id).$nonce"

function Invoke-CardCommand([string]$Command, [hashtable]$Parameters = @{}) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, 'InOut', 'Asynchronous')
    try {
        $pipe.Connect(10000)
        $writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false), 4096, $true)
        $reader = [IO.StreamReader]::new($pipe)
        $writer.WriteLine(((@{ nonce = $nonce; command = $Command } + $Parameters) | ConvertTo-Json -Compress))
        $writer.Flush()
        $line = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
        $reply = $line | ConvertFrom-Json -Depth 64
        if (!$reply.ok) { throw "Battery card command $Command failed. $($reply.error)" }
        return $reply.result
    } finally { $pipe.Dispose() }
}

try {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $state = Invoke-CardCommand snapshot
        $mouse = $state.Snapshot.deviceDetails.'demo:mouse'
        if ($mouse.anchor) { break }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt 8)
    if (!$mouse.anchor) { throw 'Missing demo mouse tray anchor' }
    if (!$mouse.day.lastFull -or !$mouse.day.remaining -or !$mouse.day.forecastEndLevel) {
        throw 'Missing charge time or forecast in the live card model'
    }
    $opened = Invoke-CardCommand day
    if (!$opened.Day.Visible -or !$opened.Day.Forecast) { throw 'Battery card did not open with a forecast' }
    $times = foreach ($i in 1..6) {
        $key = if ($i % 2) { 'demo:headset' } else { 'demo:mouse' }
        $show = Invoke-CardCommand day @{ key = $key }
        if ($show.Day.DeviceKey -ne $key) { throw "Failed to switch to $key" }
        $show.DayRequestFirstFrameMs
    }
    $null = Invoke-CardCommand native-info-hover @{ inside = $true }
    Start-Sleep -Milliseconds 700
    $hover = (Invoke-CardCommand snapshot).Day
    if ($hover.InfoOpacity -lt .99) { throw 'Info did not appear on hover' }
    $null = Invoke-CardCommand native-info-hover @{ inside = $false }
    Start-Sleep -Milliseconds 500
    $idle = (Invoke-CardCommand snapshot).Day
    if ($idle.InfoAnimationActive -or $idle.InfoOpacity -gt .01) { throw 'Info did not return to idle' }
    $null = Invoke-CardCommand dismiss-day
    Start-Sleep -Milliseconds 500
    if ((Invoke-CardCommand snapshot).Day.Visible) { throw 'Battery card did not close' }
    $again = Invoke-CardCommand day
    if (!$again.Day.Visible -or !$again.Day.Forecast) { throw 'Battery card did not reopen' }
    Write-Host "Battery card $($mouse.day.remaining), $($mouse.day.lastFull)"
    Write-Host "Card timing ms - first $($opened.DayRequestFirstFrameMs), 6 switches max $(($times | Measure-Object -Maximum).Maximum), reopen $($again.DayRequestFirstFrameMs), max hover frame interval $($hover.InfoAnimationCadence.MaxMs), idle verified"
} finally {
    if (!$app.HasExited) { $null = Invoke-CardCommand quit }
    if (!$app.WaitForExit(10000) -or $app.ExitCode) { throw 'Tray demo did not quit cleanly' }
    $app.Dispose()
}
