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

function Read-Choice($prompt) {
    Write-Host $prompt -NoNewline
    [Console]::ReadLine()
}

function Show-Submission($solution) {
    Write-Host ("`n{0} · {1} · версия {2}" -f $solution.name, $solution.author, $solution.version)
    Write-Host $solution.description
    foreach ($field in ([ordered]@{
        'Домены' = 'includeDomains'; 'Исключённые домены' = 'excludeDomains'
        'Сети' = 'includeNetworks'; 'Исключённые сети' = 'excludeNetworks'
        'Стратегии' = 'compatibleStrategies'
    }).GetEnumerator()) {
        $values = $solution.($field.Value)
        if ($values.Count) { Write-Host ("{0}: {1}" -f $field.Key, ($values -join ', ')) }
    }
    if ($solution.compatibilityNotes) { Write-Host $solution.compatibilityNotes }
}

$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
try { $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
$url = "http://127.0.0.1:$port"
$data = Join-Path ([IO.Path]::GetTempPath()) ('Zapretiks-demo-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($data)
$authorKey = New-DemoKey
$moderatorKey = New-DemoKey
$headers = @{ Authorization = "Bearer $moderatorKey" }
$service = Start-DemoProcess 'dotnet' @($serverDll) @{
    ASPNETCORE_URLS = $url; Catalog__DataDirectory = (Join-Path $data 'server')
    Catalog__ModeratorToken = $moderatorKey; Catalog__Authors__0__Name = 'Автор демонстрации'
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
        Write-Host 'В окне «Zapretiks — Автор» создайте решение и отправьте на проверку.'
        $client.Dispose()
        $client = Start-DemoProcess $clientExe @('--catalog-demo') @{
            ZAPRETIKS_CATALOG_URL = $url; ZAPRETIKS_DATA_DIRECTORY = (Join-Path $data 'reader')
        } $false
        Write-Host 'В окне «Zapretiks — Читатель» обновите каталог после одобрения заявки.'
        $client.Dispose()
    }

    while ($true) {
        $queue = Invoke-RestMethod "$url/api/moderation/submissions" -Headers $headers -NoProxy
        Write-Host "`nОчередь модератора ($($queue.Count))"
        for ($n = 0; $n -lt $queue.Count; $n++) {
            Write-Host ("[{0}] {1} · {2}" -f ($n + 1), $queue[$n].solution.name, $queue[$n].solution.author)
        }
        $choice = Read-Choice 'Номер заявки, Enter — обновить, q — завершить показ: '
        if ($null -eq $choice -or $choice -eq 'q') { break }
        if ($choice -eq '') { continue }
        $number = 0
        if (![int]::TryParse($choice, [ref]$number) -or $number -lt 1 -or $number -gt $queue.Count) {
            Write-Host 'Выберите номер из списка.'
            continue
        }
        $selected = $queue[$number - 1]
        $id = ([guid]$selected.id).ToString()
        Show-Submission $selected.solution
        if ($selected.solution.coverImage) {
            if ((Read-Choice 'Открыть обложку? y — открыть, Enter — пропустить: ') -eq 'y') {
                $bytes = [Convert]::FromBase64String($selected.solution.coverImage)
                $extension = if ($bytes[0] -eq 0x89) { 'png' } else { 'jpg' }
                $cover = Join-Path $data "$id.$extension"
                [IO.File]::WriteAllBytes($cover, $bytes)
                Start-Process -FilePath $cover
            }
        }
        $action = Read-Choice '1 — одобрить, 2 — отклонить, Enter — вернуться: '
        if ($action -notin '1', '2') { continue }
        $route = if ($action -eq '1') { 'approve' } else { 'reject' }
        $request = @{}
        if ($route -eq 'reject') {
            $reason = Read-Choice 'Что автору исправить? Enter — отклонить без пояснения: '
            if ($null -eq $reason) { break }
            if ($reason.Length -gt 500) {
                Write-Host 'Пояснение может занимать до 500 символов. Заявка осталась в очереди.'
                continue
            }
            if ($reason.Trim()) {
                $request.ContentType = 'application/json; charset=utf-8'
                $request.Body = @{ reason = $reason.Trim() } | ConvertTo-Json -Compress
            }
        }
        try {
            $null = Invoke-RestMethod "$url/api/moderation/submissions/$id/$route" -Method Post -Headers $headers -NoProxy @request
            Write-Host 'Решение модератора сохранено.'
        } catch { Write-Warning "Не удалось сохранить решение модератора. $($_.Exception.Message)" }
    }
} finally {
    if (!$service.HasExited) { $service.Kill(); $service.WaitForExit() }
    $service.Dispose()
    Write-Host 'Локальный сервер остановлен.'
}
