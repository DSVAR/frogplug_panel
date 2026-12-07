param(
    [string]$Client = 'C:\Users\Dava\AppData\Local\Temp\frogplug-hysteria.exe',
    [int]$ListenPort = 31091,
    [string]$NodeName = 'ND'
)

$ErrorActionPreference = 'Stop'

# Проверка Hysteria2 реальным Windows-клиентом без сохранения учётных данных.
$query = @'
docker exec docker-panel-1 sqlite3 -readonly -json /data/frogplug.db "select n.Name,n.Domain,n.HysteriaPort,n.HysteriaEnabled,u.Id as UserId,u.VlessUuid from Nodes n cross join ClientUsers u where n.Name = '$NODE' and n.IsEnabled=1 and n.HysteriaEnabled=1 and u.IsEnabled=1 and u.AllowHysteria=1 order by u.Id limit 1;"
'@.Replace('$NODE', $NodeName.Replace("'", "''"))
$encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($query))
$raw = & ssh -i C:\Users\Dava\.ssh\codex_frogplug_migration -o BatchMode=yes -o ConnectTimeout=15 root@78.17.98.73 "echo $encoded | base64 -d | bash"
if ($LASTEXITCODE -ne 0 -or -not $raw) { throw 'Не удалось получить параметры Hysteria с панели.' }
$connection = @($raw | ConvertFrom-Json)[0]
if (-not $connection) { throw "Нет доступной Hysteria-ноды $NodeName или пользователя с этим протоколом." }

$configPath = Join-Path ([IO.Path]::GetTempPath()) "frogplug-hysteria-$([guid]::NewGuid().ToString('N')).yaml"
$logPath = [IO.Path]::GetTempFileName()
$process = $null
try {
    $yaml = @"
server: $($connection.Domain):$($connection.HysteriaPort)
auth: '$($connection.UserId):$($connection.VlessUuid)'
tls:
  sni: $($connection.Domain)
socks5:
  listen: 127.0.0.1:$ListenPort
"@
    [IO.File]::WriteAllText($configPath, $yaml, [Text.UTF8Encoding]::new($false))
    $process = Start-Process -FilePath $Client -ArgumentList @('client', '-c', $configPath) -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $logPath -RedirectStandardError "$logPath.err"
    Start-Sleep -Seconds 4
    $result = & curl.exe -fsS --max-time 15 --proxy "socks5h://127.0.0.1:$ListenPort" https://api.ipify.org
    if ($LASTEXITCODE -ne 0 -or -not $result) {
        $diagnostic = (Get-Content -LiteralPath $logPath,"$logPath.err" -Raw -ErrorAction SilentlyContinue) -join "`n"
        throw "Hysteria не передаёт данные. $diagnostic"
    }
    "node=$($connection.Name) exit=$result result=ok"
}
finally {
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force }
    Remove-Item -LiteralPath $configPath,$logPath,"$logPath.err" -Force -ErrorAction SilentlyContinue
}
