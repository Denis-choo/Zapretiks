#requires -Version 7.2
[CmdletBinding()]
param([switch] $NoClients)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$serverDll = Join-Path $root 'Zapretiks.CatalogServer/bin/Release/net10.0/Zapretiks.CatalogServer.dll'
$clientExe = Join-Path $root 'Zapretiks.App/bin/Release/net10.0-windows/Zapretiks.App.exe'
if (!(Test-Path -LiteralPath $serverDll) -or (!$NoClients -and !(Test-Path -LiteralPath $clientExe))) {
    throw 'Сначала соберите проект из корня репозитория командой dotnet build Zapretiks.slnx -c Release.'
}

function New-DemoKey {
    [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
}

function Start-DemoProcess($file, $arguments, $variables, [bool] $hidden) {
    $info = [System.Diagnostics.ProcessStartInfo]::new($file)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $hidden
    $info.WorkingDirectory = $root
    foreach ($key in @($info.Environment.Keys)) {
        if ($key -like 'Catalog__*' -or $key -like 'ZAPRETIKS_*') {
            [void]$info.Environment.Remove($key)
        }
    }
    foreach ($item in $arguments) { $info.ArgumentList.Add($item) }
    foreach ($item in $variables.GetEnumerator()) { $info.Environment[$item.Key] = $item.Value }
    [System.Diagnostics.Process]::Start($info)
}

$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
try { $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
$url = "http://127.0.0.1:$port"
$data = Join-Path ([IO.Path]::GetTempPath()) ('Zapretiks-demo-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($data)
$authorKey = New-DemoKey
$moderatorKey = New-DemoKey
$service = Start-DemoProcess 'dotnet' @($serverDll) @{
    ASPNETCORE_URLS = $url; Catalog__DataDirectory = (Join-Path $data 'server')
    Catalog__ReviewKeySubmissions = 'false'; Catalog__ModeratorToken = $moderatorKey; Catalog__Authors__0__Name = 'Автор демонстрации'
    Catalog__Authors__0__Token = $authorKey; Logging__LogLevel__Default = 'Warning'
} $true
try {
    $ready = $false
    for ($attempt = 0; $attempt -lt 50; $attempt++) {
        if ($service.HasExited) { throw 'Локальный процесс каталога завершился при запуске.' }
        try {
            $null = Invoke-RestMethod "$url/api/solutions" -NoProxy -TimeoutSec 1
            $ready = $true
            break
        } catch { Start-Sleep -Milliseconds 150 }
    }
    if (!$ready) { throw 'Локальный сервер не ответил при запуске.' }
    Write-Host "Сервер $url"
    Write-Host "Данные этой демонстрации сохранены в $data"
    if (!$NoClients) {
        $client = Start-DemoProcess $clientExe @('--catalog-demo') @{
            ZAPRETIKS_CATALOG_URL = $url; ZAPRETIKS_DATA_DIRECTORY = (Join-Path $data 'author')
            ZAPRETIKS_AUTHOR_TOKEN = $authorKey
        } $false
        Write-Host 'В окне «Zapretiks (автор)» создайте решение и нажмите «Опубликовать».'
        $client.Dispose()
        $client = Start-DemoProcess $clientExe @('--catalog-demo') @{
            ZAPRETIKS_CATALOG_URL = $url; ZAPRETIKS_DATA_DIRECTORY = (Join-Path $data 'reader')
        } $false
        Write-Host 'В окне «Zapretiks (читатель)» обновите каталог после публикации.'
        $client.Dispose()
    }

    [void](Read-Host 'Нажмите Enter, чтобы завершить показ')
} finally {
    if (!$service.HasExited) { $service.Kill(); $service.WaitForExit() }
    $service.Dispose()
    Write-Host 'Локальный сервер остановлен.'
}
