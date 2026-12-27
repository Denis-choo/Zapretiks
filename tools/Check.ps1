# Run from Windows PowerShell or PowerShell 7. Full output is kept locally.
$ErrorActionPreference = 'Stop'
[void](Get-Command dotnet -ErrorAction Stop)
$root = Split-Path -Parent $PSScriptRoot
$log = Join-Path $root 'artifacts\check.log'

function Invoke-ZapretiksCheck {
    param([string] $Step, [string[]] $Arguments)
    # PowerShell 5.1 can turn native stderr into terminating errors before the exit code is available.
    $ErrorActionPreference = 'Continue'
    $output = & dotnet @Arguments 2>&1
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    $output | Out-File -LiteralPath $log -Append -Encoding utf8
    if ($code -ne 0) {
        $output | Select-Object -Last 14 | ForEach-Object { Write-Host $_ }
        throw "$Step failed ($code). See $log"
    }
    $hits = @($output | Where-Object { $_ -match '^PASS ' }).Count
    if ($Step -eq 'Build') {
        Write-Host 'Build OK'
        $output | Where-Object { $_ -match '\b[A-Z]{2,6}[0-9]{4,5}\s*:' } | Select-Object -Unique -First 5
    } elseif ($hits -eq 0) {
        throw "No test results for $Step. See $log"
    } else {
        Write-Host "$Step OK ($hits)"
    }
}

Push-Location -LiteralPath $root
try {
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $log))
    "Zapretiks $(Get-Date -Format s)" | Out-File -LiteralPath $log -Encoding utf8
    Invoke-ZapretiksCheck 'Build' @('build', 'Zapretiks.slnx', '-c', 'Release', '--nologo', '-v', 'minimal')
    Invoke-ZapretiksCheck 'Tests' @('Zapretiks.Tests/bin/Release/net10.0/Zapretiks.Tests.dll')
    Invoke-ZapretiksCheck 'Catalog and desktop' @(
        'tests/CommunityCatalog.Smoke/bin/Release/net10.0-windows/CommunityCatalog.Smoke.dll',
        'Zapretiks.CatalogServer/bin/Release/net10.0/Zapretiks.CatalogServer.dll'
    )
} finally {
    Pop-Location
}
