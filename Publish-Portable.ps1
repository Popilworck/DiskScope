param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version
)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $out = Join-Path $PSScriptRoot 'bin\portable'
    $zip = Join-Path $PSScriptRoot 'bin\DiscScope-win-x64.zip'
    dotnet publish DiscScope.csproj -c Release -r win-x64 --self-contained true "-p:Version=$Version" `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false -o $out
    if ($LASTEXITCODE) { throw 'Portable build failed' }

    $runtime = Split-Path (Get-Command dotnet.exe).Source
    $files = @(
        (Join-Path $out 'DiscScope.exe')
        (Join-Path $out 'DiscScope.Mft.exe')
        (Join-Path $runtime 'LICENSE.txt')
        (Join-Path $runtime 'ThirdPartyNotices.txt')
    )
    Compress-Archive -LiteralPath $files -DestinationPath $zip -Force

    # Exercise the extracted application and its sibling helper with temporary test data.
    $test = Join-Path $PSScriptRoot ("bin\release-test-" + [guid]::NewGuid().ToString('N'))
    Expand-Archive -LiteralPath $zip -DestinationPath $test
    $process = Start-Process -FilePath (Join-Path $test 'DiscScope.exe') -WorkingDirectory $test `
        -WindowStyle Hidden -ArgumentList '--test check.log' -Wait -PassThru
    $log = Get-Content -LiteralPath (Join-Path $test 'check.log')
    if ($process.ExitCode -ne 0 -or $log[-1] -ne 'PASS') {
        $log | Select-Object -Last 12
        throw 'Portable app checks failed'
    }
    Write-Output "Passed $(($log -match '^OK ').Count) application checks"
    # Keep the check log and previews, but avoid accumulating extracted runtimes.
    foreach ($file in $files) {
        Remove-Item -LiteralPath (Join-Path $test (Split-Path $file -Leaf))
    }
    Get-FileHash -LiteralPath $zip -Algorithm SHA256
}
finally { Pop-Location }
