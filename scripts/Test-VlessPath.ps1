param([int]$Rounds = 1, [int]$PauseSeconds = 0, [string]$InterfaceName = 'vEthernet (we)',
    [string]$ConnectAddress = '', [int]$ConnectPort = 443,
    [ValidateSet('Reality','Xhttp')][string]$Transport = 'Reality',
    [string]$XhttpMode = '', [switch]$FromSubscription, [int]$ListenPort = 31081,
    [switch]$Direct,
    [string[]]$Urls = @('https://api.ipify.org','https://ya.ru/','https://www.youtube.com/','https://www.instagram.com/'),
    [switch]$SkipDns, [int]$NodeId = 1,
    [ValidateSet('debug','info','warning','error','none')][string]$LogLevel = 'warning')
$ErrorActionPreference = 'Stop'
# Тайм-аут отдельного запроса — результат диагностики, а не причина прервать весь прогон.
if (Get-Variable -Name PSNativeCommandUseErrorActionPreference -ErrorAction SilentlyContinue) {
    $PSNativeCommandUseErrorActionPreference = $false
}
# Проверка публичного VLESS-входа без изменения системного прокси.
$remote = @'
docker exec docker-panel-1 sqlite3 -readonly -json /data/frogplug.db "select n.Address ConnectAddress,n.Domain,coalesce(nullif(n.RealitySni,''),n.Domain) RealitySni,n.RealityPublicKey,n.RealityShortId,n.XhttpPath,n.XhttpMode,u.Id UserId,u.VlessUuid,u.SubscriptionToken from Nodes n cross join ClientUsers u where n.Id=$NODE_ID and u.IsEnabled=1 and (u.ExpiresAt is null or u.ExpiresAt > datetime('now')) and (u.TrafficLimitBytes is null or u.UsedUploadBytes + u.UsedDownloadBytes < u.TrafficLimitBytes) and u.AllowReality=1 and u.AllowXhttp=1 order by u.Id limit 1;"
'@
$remote = $remote.Replace('$NODE_ID', $NodeId)
$encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($remote))
$raw = & ssh -i C:\Users\Dava\.ssh\codex_frogplug_migration -o BatchMode=yes -o ConnectTimeout=15 root@78.17.98.73 "echo $encoded | base64 -d | bash"
if ($LASTEXITCODE -ne 0) { throw 'SSH failed' }
$node = @($raw | ConvertFrom-Json)[0]
if (-not $node) { throw 'No enabled user with Reality and XHTTP' }
if (-not $ConnectAddress) { $ConnectAddress = $node.ConnectAddress }
$sockopt = @{interface=$InterfaceName}
if ($Transport -eq 'Xhttp') {
    if (-not $node.XhttpPath) { throw 'Node has empty XHTTP path' }
    $effectiveMode = if ($XhttpMode) { $XhttpMode } else { $node.XhttpMode }
    if (-not $effectiveMode) { throw 'Node has empty XHTTP mode' }
    "transport=xhttp mode=$effectiveMode alpn=h2"
    $user = @{id=$node.VlessUuid;encryption='none'}
    $stream = @{
        network='xhttp';security='tls';sockopt=$sockopt
        tlsSettings=@{serverName=$node.Domain;fingerprint='chrome';alpn=@('h2')}
        xhttpSettings=@{path=$node.XhttpPath;mode=$effectiveMode}
    }
    if ($FromSubscription) {
        $subscriptionPath = (& ssh -i C:\Users\Dava\.ssh\codex_frogplug_migration -o BatchMode=yes -o ConnectTimeout=15 `
            root@78.17.98.73 "docker exec docker-panel-1 printenv SubscriptionPath").Trim().TrimEnd('/')
        if ($LASTEXITCODE -ne 0) { throw 'Subscription path lookup failed' }
        $subUrl = "https://$($node.Domain)$subscriptionPath/sub/$($node.SubscriptionToken)"
        try { $subText = (Invoke-WebRequest -Uri $subUrl -TimeoutSec 20).Content.Trim() }
        catch { throw 'Subscription download failed (URL hidden)' }
        $subPlain = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($subText))
        $uri = $subPlain -split "`n" | Where-Object { $_ -match '^vless://' } |
            ForEach-Object { [uri]$_.Trim() } |
            Where-Object { $_.Host -eq $node.Address -and
                ([System.Web.HttpUtility]::ParseQueryString($_.Query))['type'] -eq 'xhttp' } |
            Select-Object -First 1
        if (-not $uri) { throw 'No matching XHTTP subscription profile' }
        $q = [System.Web.HttpUtility]::ParseQueryString($uri.Query)
        if ($q['security'] -ne 'tls' -or -not $q['sni'] -or -not $q['path'] -or -not $q['mode']) {
            throw 'Subscription XHTTP TLS parameters are invalid'
        }
        if ($XhttpMode) { throw 'Mode override cannot be used with exact subscription test' }
        $user = @{id=$uri.UserInfo;encryption='none'}
        $stream.tlsSettings = @{serverName=$q['sni'];fingerprint=$q['fp'];alpn=@($q['alpn'].Split(','))}
        $stream.xhttpSettings = @{path=$q['path'];mode=$q['mode']}
        if ($uri.Port -gt 0) { $ConnectPort = $uri.Port }
        "source=subscription security=tls mode=$($q['mode'])"
    }
} else {
    $user = @{id=$node.VlessUuid;encryption='none';flow='xtls-rprx-vision'}
    $stream = @{
        network='tcp';security='reality';sockopt=$sockopt
        realitySettings=@{serverName=$node.RealitySni;password=$node.RealityPublicKey;shortId=$node.RealityShortId;fingerprint='chrome'}
    }
    if ($Direct) {
        $sourceBytes = ([guid]$node.VlessUuid).ToByteArray()
        $purposeBytes = [Text.Encoding]::UTF8.GetBytes('frogplug:vless:direct:v1')
        $inputBytes = [byte[]]::new($sourceBytes.Length + $purposeBytes.Length)
        [Array]::Copy($sourceBytes, 0, $inputBytes, 0, $sourceBytes.Length)
        [Array]::Copy($purposeBytes, 0, $inputBytes, $sourceBytes.Length, $purposeBytes.Length)
        $hash = [Security.Cryptography.SHA256]::Create().ComputeHash($inputBytes)
        # Guid byte layout stores the rendered UUID version nibble in byte 7.
        $hash[7] = ($hash[7] -band 0x0f) -bor 0x50
        $hash[8] = ($hash[8] -band 0x3f) -bor 0x80
        $directBytes = [byte[]]::new(16)
        [Array]::Copy($hash, $directBytes, 16)
        $user.id = ([guid]::new($directBytes)).ToString()
        'source=derived-credential route=direct-ru transport=reality'
    }
}
$config = @{
    log = @{ loglevel = $LogLevel }
    inbounds = @(@{ listen='127.0.0.1'; port=$ListenPort; protocol='socks'; settings=@{auth='noauth';udp=$true} })
    outbounds = @(@{
        protocol='vless'
        settings=@{vnext=@(@{address=$ConnectAddress;port=$ConnectPort;users=@($user)})}
        streamSettings=$stream
    })
}
if ($ConnectAddress -eq '127.0.0.1' -or -not $InterfaceName) {
    $config.outbounds[0].streamSettings.Remove('sockopt')
}
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = 'C:\Users\Dava\Downloads\nekobox\xray.exe'
$start.Arguments = 'run -format json -c stdin:'
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
if (Get-NetTCPConnection -LocalPort $ListenPort -State Listen -ErrorAction SilentlyContinue) {
    throw "Diagnostic port $ListenPort is already in use"
}
$process = [Diagnostics.Process]::Start($start)
$output = $process.StandardOutput.ReadToEndAsync()
$errors = $process.StandardError.ReadToEndAsync()
try {
    $process.StandardInput.Write(($config | ConvertTo-Json -Depth 15))
    $process.StandardInput.Close()
    $deadline = (Get-Date).AddSeconds(15)
    $ready = $false
    while ((Get-Date) -lt $deadline) {
        if ($process.HasExited) { throw ($output.Result + $errors.Result) }
        $probe = [Net.Sockets.TcpClient]::new()
        try { $probe.Connect('127.0.0.1',$ListenPort); $ready = $true; break }
        catch { Start-Sleep -Milliseconds 200 }
        finally { $probe.Dispose() }
    }
    if (-not $ready) { throw 'Xray SOCKS readiness timeout' }
    "diagnostic pid=$($process.Id) node=$NodeId user=$($node.UserId) interface=$InterfaceName"
    for ($round=1; $round -le $Rounds; $round++) {
        foreach ($url in $Urls) {
            $result = & curl.exe --socks5-hostname "127.0.0.1:$ListenPort" --connect-timeout 8 --max-time 15 -sS -o NUL -w '%{http_code} %{time_total}' $url
            "round=$round url=$url result=$result exit=$LASTEXITCODE"
        }
        if ($SkipDns) {
            if($PauseSeconds -gt 0 -and $round -lt $Rounds) { Start-Sleep -Seconds $PauseSeconds }
            continue
        }
        $tcp = [Net.Sockets.TcpClient]::new('127.0.0.1',$ListenPort)
        $udp = [Net.Sockets.UdpClient]::new()
        try {
            $stream=$tcp.GetStream(); $stream.ReadTimeout=5000
            $greeting = [byte[]](5,1,0)
            $stream.Write($greeting,0,$greeting.Length); $reply=[byte[]]::new(32)
            $null=$stream.Read($reply,0,2)
            $associate = [byte[]](5,3,0,1,0,0,0,0,0,0)
            $stream.Write($associate,0,$associate.Length)
            $count=$stream.Read($reply,0,32)
            if($count -lt 10 -or $reply[1] -ne 0) { throw 'SOCKS UDP associate failed' }
            $port=256*[int]$reply[8]+[int]$reply[9]
            $udp.Client.ReceiveTimeout=5000
            foreach($resolver in @('1.1.1.1','8.8.8.8')) {
                $packet=[Collections.Generic.List[byte]]::new()
                $packet.AddRange([byte[]](0,0,0,1))
                $packet.AddRange([Net.IPAddress]::Parse($resolver).GetAddressBytes())
                $packet.AddRange([byte[]](0,53,18,52,1,0,0,1,0,0,0,0,0,0))
                foreach($label in 'www.youtube.com'.Split('.')) {
                    $packet.Add([byte]$label.Length); $packet.AddRange([Text.Encoding]::ASCII.GetBytes($label))
                }
                $packet.AddRange([byte[]](0,0,1,0,1))
                $null=$udp.Send($packet.ToArray(),$packet.Count,'127.0.0.1',$port)
                $peer=[Net.IPEndPoint]::new([Net.IPAddress]::Any,0)
                try { $answer=$udp.Receive([ref]$peer); "round=$round dns=$resolver bytes=$($answer.Length)" }
                catch { "round=$round dns=$resolver timeout" }
            }
        } finally { $udp.Dispose(); $tcp.Dispose() }
        Get-NetTCPConnection -OwningProcess $process.Id -ErrorAction SilentlyContinue |
            Where-Object RemoteAddress -eq $ConnectAddress |
            Select-Object LocalAddress,RemoteAddress,RemotePort,State | Format-Table
        if($PauseSeconds -gt 0 -and $round -lt $Rounds) { Start-Sleep -Seconds $PauseSeconds }
    }
} finally {
    if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
    if ($LogLevel -in @('debug','info')) {
        $diagnosticOutput = $output.Result.Trim()
        $diagnosticErrors = $errors.Result.Trim()
        if ($diagnosticOutput) { "xray-diagnostic:`n$diagnosticOutput" }
        if ($diagnosticErrors) { "xray-diagnostic:`n$diagnosticErrors" }
    }
}
