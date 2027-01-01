# Each run is a separate launch. The app requests elevation for the reader.
[CmdletBinding()]
param(
    [ValidatePattern('^[a-zA-Z]$')][string]$Drive = 'C',
    [string]$AppDirectory = (Join-Path $PSScriptRoot 'dist')
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath (Join-Path $AppDirectory 'DiscScope.exe')).Path
$reader = (Resolve-Path -LiteralPath (Join-Path $AppDirectory 'DiscScope.Mft.exe')).Path
$folder = Join-Path $PSScriptRoot ('bin\full-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$null = New-Item -ItemType Directory -Path $folder
Write-Output "Recording results in $folder"
Get-FileHash -LiteralPath $exe,$reader | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $folder 'build.csv')
$times = @()
$window = $null
foreach ($i in 1..5) {
    $log = Join-Path $folder "trial$i.log"
    $arguments = '--measure trial{0}.log {1}:\' -f $i,$Drive
    if ($i -eq 5) { $arguments += ' --verify' }
    Write-Output "Starting run $i of 5"
    $p = Start-Process -FilePath $exe -WorkingDirectory $folder -ArgumentList $arguments -WindowStyle Maximized -PassThru
    if (-not $p.WaitForExit(420000)) { throw "Trial $i timed out. No further trials started." }
    $lines = Get-Content -LiteralPath $log
    if ($p.ExitCode -ne 0 -or $lines[-1] -ne 'PASS' -or
        -not ($lines -match '^MFT=True reused=0 ') -or -not ($lines -match '^Index saved ')) {
        throw "Trial $i did not finish a fresh scan and save. See $log"
    }
    $frame = ($lines -match '^files=') -replace '^.* view=', ''
    if ($window -and $window -ne $frame[0]) { throw "Window size changed on trial $i" }
    $window = $frame[0]
    $wall = ($lines -match '^wall=')[0]
    if ($wall -notmatch ' interactive=([0-9]+[.,][0-9]+)$') { throw "Missing interactive time for trial $i" }
    $times += [double]::Parse($Matches[1].Replace(',','.'),[cultureinfo]::InvariantCulture)
    Write-Output $wall
}
$median = ($times | Sort-Object)[2]
$mean = ($times | Measure-Object -Average).Average
$summary = "First {0:F3}s, median {1:F3}s, mean {2:F4}s" -f $times[0],$median,$mean
$summary | Set-Content -LiteralPath (Join-Path $folder 'summary.txt')
Write-Output $summary
