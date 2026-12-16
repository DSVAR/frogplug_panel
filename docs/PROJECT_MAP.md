# Карта проекта FrogPlug

Дополнение 15.12.2026: `scripts/cascade-pool.py` распределяет TCP-соединения
между четырьмя независимыми restricted SSH carrier на ноду. MAIN использует
loopback 32343/32443 и source-specific `CascadeMuxConcurrency=1` через
SettingsService → NodeSyncService → NodeSpec → XrayConfigBuilder.
Значение по умолчанию 8 для остальных каскадов сохранено. Результаты замеров,
службы, резервные копии и откат описаны в начале `docs/HAPP.md`.

Дополнение 13.12.2026: `scripts/cascade-latency.py` устраняет задержку SSH-carrier
из-за отключённого TCP_NODELAY на Exit. Используется строго принудительная команда
ожидания вместо SSH `-N`; ограничения forwarding сохранены. Проверки и откат —
в разделе «Снижение задержки SSH-каскада» документа `docs/HAPP.md`.

Дополнение 12.12.2026: межсерверный каскад поддерживает source-specific loopback
endpoints (`SettingsService.GetCascadeEndpoints`, `NodeSpec.CascadeAddress/Port`).
Они не меняют публичные подписки. Рекомендуемая стратегия — `leastLoad` с порогом
потерь HTTPS-проб; доступность RPC агента не исключает выход из маршрутизации.
Схема carrier, проверки и откат описаны в начале `docs/HAPP.md`.

Документ описывает текущее устройство репозитория FrogPlug: панель, агент, общий слой, туннель управления, мониторинг, генерацию конфигураций Xray/Hysteria2/MTProto/OpenFlux/HAProxy/Caddy, развёртывание и тесты. Он предназначен для навигации по коду и первичной диагностики. Секреты, токены, приватные ключи, cookies и содержимое рабочих конфигов здесь намеренно не приводятся.

Карта отражает состояние кода на 15.11.2026 и не является API-контрактом. При изменении портов, порядка применения, путей служб или форматов конфигураций её нужно обновлять вместе с кодом.

## 1. Общая архитектура

FrogPlug состоит из двух исполняемых приложений и одной общей библиотеки:

| Компонент | Назначение | Ключевые технологии |
|---|---|---|
| `FrogPlug.Server` | Панель управления, API подписок, приём туннелей агентов, БД, фоновые worker'ы | ASP.NET Core, Blazor Server, EF Core SQLite |
| `FrogPlug.Agent` | Локальная служба ноды: применяет конфигурации и отдаёт статус | ASP.NET Core Minimal API, `systemd`/`supervisor` |
| `FrogPlug.Core` | Общие DTO, контракты туннеля, генераторы конфигураций и ссылок | .NET 10, BouncyCastle, QRCoder |

Два контура нужно различать:

- **Контур управления** — исходящий WebSocket-туннель агента к панели. По нему идут команды применения, статус и статистика. Его потеря лишает панель управления нодой, но сама по себе не обязана останавливать клиентский VPN-трафик.
- **Контур данных** — клиентский трафик через HAProxy, Xray, Caddy, Hysteria2, `mtg` и MTProxy. Он работает независимо от туннеля, пока живы соответствующие процессы и конфигурации.

Схема управления:

```text
Браузер администратора
  └─ HTTPS → Caddy панели → FrogPlug.Server :5280
                              ├─ SQLite + Data Protection keys
                              ├─ Blazor UI / REST endpoints
                              ├─ SyncWorker → NodeSyncService
                              ├─ NodeMonitorWorker → NodeMonitor
                              └─ /agent/tunnel ← wss ← FrogPlug.Agent на ноде
                                                   └─ локальный HTTP API 127.0.0.1:9080
                                                      └─ systemd или supervisor
```

## 2. Панель (`FrogPlug.Server`)

### 2.1. Запуск и конфигурация

Точка входа — `src/FrogPlug.Server/Program.cs`.

1. Проверяются `PanelPath` и `SubscriptionPath`: оба должны начинаться с `/`, не быть корнем и не пересекаться как префиксы.
2. Определяется `DataDirectory`; по умолчанию это `appdata` рядом с content root.
3. Строка подключения берётся из `ConnectionStrings:Default`, иначе создаётся SQLite `<DataDirectory>/frogplug.db`.
4. Ключи ASP.NET Data Protection сохраняются в `<DataDirectory>/keys`.
5. CLI-команды `reset-admin`, `setup-link` и `add-local-node` обрабатываются до запуска веб-сервера.
6. Регистрируются Razor Components, EF Core, cookie-аутентификация, rate limiter, HTTP-клиенты, туннель, синхронизация, мониторинг и сервисы домена.
7. При старте применяются миграции, создаются правила маршрутизации по умолчанию и, если администратора ещё нет, токен первичной настройки.
8. Подключаются middleware forwarded headers, секретных путей, безопасности, аутентификации, WebSocket и маршруты приложения.

Основные параметры окружения и конфигурации:

| Параметр | Назначение |
|---|---|
| `PanelPath` | Секретный префикс панели; вне его панельные маршруты возвращают 404 |
| `SubscriptionPath` | Необязательный секретный префикс подписок и связанной статики |
| `DataDirectory` | Каталог SQLite и ключей Data Protection |
| `PublicBaseUrl` | Внешний адрес панели для ссылок настройки и подписок |
| `ConnectionStrings__Default` | Переопределение строки подключения SQLite |
| `TrustedProxyNetworks` | Сети доверенных прокси для `X-Forwarded-*` |
| `Agent:ArtifactsPath` | Каталог бинарников агента для `/agent/download/{rid}` |
| `XrayCore:BundledPath` | Каталог встроенных архивов Xray |
| `XrayDefaultVersion` | Версия Xray по умолчанию |

### 2.2. Доступ и публичные маршруты

- Панель закрыта cookie-аутентификацией; fallback policy требует аутентифицированного пользователя.
- Cookie имеет `HttpOnly`, `SameSite=Strict`, путь секретного префикса панели и срок 12 часов со скользящим продлением.
- `/health` — публичная проверка процесса панели, возвращает `{"status":"ok"}`.
- `/agent/tunnel` — WebSocket-туннель агента; авторизация выполняется по Bearer-токену ноды.
- `/agent/download/{rid}`, `/agent/xray/{version}/{rid}`, `/agent/xray/default`, `/agent/install.sh` — выдача установщика, агента и ядер Xray.
- `/sub/{token}` — подписка Happ либо JSON подписки OpenFlux при наличии заголовка `X-OpenFlux-Transports` или `OpenFlux` в User-Agent.
- `/u/{token}` — персональная страница пользователя.
- `/admin/backup` — выгрузка резервной копии БД для администратора.
- Публичные маршруты используют rate limiter `public`: 30 запросов в минуту на удалённый IP.

Публичные исключения до завершения первичной настройки: `/setup`, `/login`, `/health`, `/sub`, `/u`, `/agent`, `/_` и запросы с расширением файла. Остальные адреса перенаправляются на `/setup`, пока в БД нет ни одного администратора.

### 2.3. Данные и сервисы

`src/FrogPlug.Server/Data/AppDbContext.cs` содержит `Admins`, `AuditLogs`, `Settings`, `ClientUsers`, `Nodes`, `RoutingRules`, `OpenFluxChannels`, `NodeTrafficDaily`, `UserTrafficDaily` и `TrafficHourly`. Уникальные индексы защищают имена, VLESS UUID, токены подписок и суточные агрегаты.

Ключевые доменные сервисы:

- `NodeService` — CRUD нод, ключи Reality, shortId, токены агента, секрет и порты MTProto, постановка синхронизации.
- `ClientUserService` — CRUD пользователей, срок действия, лимит трафика, протокольные разрешения, аудит.
- `RoutingService` — правила маршрутизации и значения по умолчанию.
- `SubscriptionService` — ссылки Happ/OpenFlux и проверка активности пользователя.
- `OpenFluxService` — каналы белых списков, транспорты, ротация ключа и применение.
- `SettingsService` — параметры панели, Telegram-уведомлений, OpenFlux, mtg и подписок.
- `AdminAuthService`, `PendingLoginTokenService`, `Totp` — вход, 2FA и защита от повторного использования кода.
- `DatabaseBackupService` — ручная и автоматическая резервная копия SQLite.
- `AuditService` — запись действий администратора.

Пользователь считается активным, если он включён, срок не истёк и суммарный трафик меньше лимита. Неактивный пользователь получает заглушку подписки, а протокольные ссылки для него не выдаются.

### 2.4. Фоновые процессы

- `SyncWorker` выполняет полную синхронизацию при старте, затем ждёт запрос до 30 минут. После запроса выдерживается пауза 5 секунд, чтобы объединить серию правок, и запускается `NodeSyncService.SyncAll`.
- `NodeMonitorWorker` раз в 60 секунд создаёт scope и вызывает `NodeMonitor.CollectOnce`.
- Ошибки обоих циклов логируются и не останавливают процесс; синхронизация и мониторинг продолжаются на следующей итерации.

### 2.5. CLI

| Команда | Назначение |
|---|---|
| `FrogPlug.Server reset-admin` | Сброс администратора панели |
| `FrogPlug.Server setup-link` | Печать ссылки первичной настройки, если администратора ещё нет |
| `FrogPlug.Server add-local-node --name ... --domain ... --address ...` | Создание локальной ноды и печать её токена |

CLI-команды применяют миграции и работают с той же SQLite, что и сервер.

## 3. Агент (`FrogPlug.Agent`)

### 3.1. Запуск и режимы служб

Точка входа — `src/FrogPlug.Agent/Program.cs`. Конфигурация читается из `/etc/frogplug-agent/agent.json`; путь можно переопределить переменной `FROGPLUG_AGENT_CONFIG`. Параметры `PanelUrl`, `Token`, `Listen`, пути к бинарникам и конфигам описаны в `AgentOptions.cs`.

Агент выбирает реализацию `IServiceController` по `ServiceMode`:

- `systemd` — команды `systemctl` (`SystemdServiceController`);
- `docker` — команды `supervisorctl` внутри node-контейнера (`SupervisorServiceController`).

Локальный Kestrel всегда слушает loopback (`127.0.0.1:9080` по умолчанию). Все маршруты, кроме `/health`, защищены `BearerAuthMiddleware`; сравнение токена выполняется с фиксированным временем.

Зарегистрированные менеджеры: `XrayManager`, `XrayUpdater`, `GeoUpdater`, `CaddyManager`, `HaproxyManager`, `SiteManager`, `OpenFluxManager`, `MtgManager`, `TgWebManager`, `HysteriaManager`, `SniScanner` и `SystemInfo`.

### 3.2. Локальные маршруты

| Маршрут | Назначение |
|---|---|
| `GET /status` | Версия агента, hostname, uptime, load, память, диск, статус Xray/mtg/OpenFlux, CPU и память |
| `POST /xray/config` | Проверка geo-файлов и применение конфигурации Xray |
| `GET /xray/stats?reset=` | Статистика Xray по пользователям, опционально со сбросом |
| `POST /xray/update` | Скачивание и установка выбранной версии Xray |
| `POST /geo/update` | Обновление `geoip.dat` и `geosite.dat` |
| `POST /caddy/apply` | Генерация, проверка и применение Caddyfile |
| `POST /haproxy/apply` | Генерация, проверка и применение HAProxy |
| `POST /site/apply` | Генерация сайта-заглушки |
| `POST /openflux/apply`, `POST /openflux/remove` | Управление каналами OpenFlux |
| `POST /mtproto/apply` | Управление `mtg` |
| `POST /tgweb/apply` | Управление `tproxy-server` и MTProxy |
| `POST /hysteria/apply` | Управление Hysteria2 |
| `POST /mask/scan` | Подбор FakeTLS-домена для маскировки |

Агент исполняет до четырёх запросов одновременно; изменения служб не выполняются параллельно с неограниченной нагрузкой на процессор.

### 3.3. Обновление Xray и geo

- `XrayUpdater` скачивает архив Xray, проверяет SHA-256, распаковывает бинарник, сохраняет предыдущую версию как `.old`, проверяет запуск и откатывается при ошибке.
- `GeoUpdater` скачивает `geoip.dat` и `geosite.dat` с проверкой контрольной суммы; при обычном применении Xray отсутствующие файлы докачиваются, полное обновление перезапускает Xray.
- Если geo-файлы подготовить не удалось, `/xray/config` возвращает ошибку и не применяет новый конфиг.

### 3.4. Управление службами и откат

Менеджеры конфигураций используют общий принцип:

1. Сравнить желаемое содержимое с текущим с учётом нормализации переводов строк.
2. Записать временный файл.
3. Проверить его профильной командой (`xray run -test`, `caddy validate`, `haproxy -c`, YAML/TOML-парсинг там, где он есть).
4. Сохранить текущий файл как `.bak`.
5. Заменить рабочий файл и перезапустить или перезагрузить службу.
6. При неудачном перезапуске вернуть `.bak` и повторить reload/restart.

Такой откат защищает от синтаксически корректного, но не запускающегося конфига. Исключение — изменения, которые не удалось проверить средствами инструмента; они всё равно возвращаются как ошибка применения.

## 4. Core

`src/FrogPlug.Core` не содержит инфраструктуры и используется обоими приложениями.

| Файл | Роль |
|---|---|
| `TunnelContracts.cs` | `TunnelRequest`, `TunnelResponse`, `TunnelHello`, лимит сообщения 8 МБ |
| `AgentContracts.cs` | DTO статуса, запросов Xray/Caddy/HAProxy/OpenFlux/MTProto/TgWeb/Hysteria, парсеры статистики |
| `XrayModels.cs` | `NodeSpec`, `UserSpec`, `RuleSpec` |
| `XrayConfigBuilder.cs` | Генерация Xray JSON, каскады, fallback, маршрутизация |
| `HysteriaConfigBuilder.cs`, `HysteriaLinks.cs` | YAML Hysteria2 и ссылки `hysteria2://` |
| `MtgConfigBuilder.cs`, `MtProxyConfigBuilder.cs`, `MtprotoSecret.cs`, `MtprotoLinks.cs` | MTProto, FakeTLS, Telegram Web и ссылки |
| `HaproxyConfigBuilder.cs` | TCP-маршрутизация по SNI |
| `CaddyfileBuilder.cs` | TLS-сайт, панель, подписки, XHTTP, TgWeb и заглушка |
| `NodePorts.cs` | Единый реестр внутренних и внешних портов |
| `VlessLinks.cs`, `TgWebLinks.cs`, `NodeRemarks.cs` | Генерация клиентских ссылок и подписей |
| `RealityKeys.cs`, `SecureTokens.cs`, `PasswordGenerator.cs`, `Totp.cs` | Криптографические и вспомогательные примитивы |
| `XrayClientDiff.cs` | Определение безопасного delta-изменения клиентов |
| `StubSiteTemplates.cs`, `SniCandidateRules.cs` | Сайт-заглушка и правила выбора SNI |

## 5. Туннель Server ↔ Agent

### 5.1. Установление соединения

Агент подключается к `ws(s)://<PanelUrl>/agent/tunnel` и передаёт `Authorization: Bearer <AgentToken>`. URI собирается из `PanelUrl`: `https` превращается в `wss`, `http` — в `ws`, завершающий `/` отбрасывается, query очищается.

На панели `AgentTunnelEndpoints`:

1. Проверяет, что запрос является WebSocket-запросом.
2. Читает Bearer-токен и сравнивает SHA-256 полученного и сохранённого токена через `CryptographicOperations.FixedTimeEquals`.
3. Находит ноду по токену; неизвестный токен даёт 401.
4. Принимает WebSocket.
5. Ставит `SyncQueue.RequestAll()`, чтобы после перезапуска агента повторно применить конфигурации.
6. Регистрирует сокет в `AgentTunnelRegistry`.

Агент сразу отправляет `TunnelHello` с версией и архитектурой. Панель сообщение приветствия не использует для протокола, но оно помогает диагностике.

### 5.2. Формат сообщений и корреляция

```text
TunnelRequest  { Id, Method, Path, BodyJson }
TunnelResponse { Id, Status, BodyJson, Error }
```

- `Id` — уникальный ключ корреляции; ответы могут приходить не по порядку.
- `Method` и `Path` адресуют локальный HTTP API агента.
- `TunnelSerializer` использует web-настройки JSON и ограничивает одно сообщение 8 МБ.
- Панель отправляет `PING`; агент отвечает `204 No Content`.

### 5.3. Надёжность

- Переподключение агента: экспоненциальная задержка от 1 до 60 секунд с jitter до 20 %.
- Панель проверяет `LastFrameAt` каждые 20 секунд; если кадров нет более 60 секунд, соединение закрывается.
- При разрыве все ожидающие запросы завершаются ошибкой «Соединение с нодой закрыто».
- При повторной регистрации той же ноды предыдущее соединение закрывается, а его ожидающие запросы получают ошибку.
- Таймауты `AgentClient`: `/status` — 30 секунд, `/xray/update` — 5 минут, остальные операции — 3 минуты.

Туннель не переносит клиентский VPN-трафик. Поэтому «нода не подключена» в панели не доказывает, что Reality или Hysteria2 недоступны клиентам; и наоборот, панель может показывать ноду онлайн, когда конкретная служба уже упала.

## 6. Синхронизация конфигураций

### 6.1. Постановка задач

`SyncQueue` — канал ёмкостью 1 с режимом `DropWrite`. Несколько запросов, пришедших до обработки, склеиваются в один. `SyncWorker`:

1. Синхронизирует все ноды при старте.
2. Ждёт запрос до 30 минут.
3. После запроса ждёт 5 секунд debounce и опустошает очередь.
4. Вызывает `NodeSyncService.SyncAll`.

### 6.2. Порядок применения для одной ноды

`NodeSyncService.SyncNode` пропускает выключенные ноды и применяет компоненты в таком порядке:

1. HAProxy.
2. Caddy и сайт-заглушка — только для `MaskMode.OwnDomain`.
3. OpenFlux-каналы.
4. MTProto (`mtg`).
5. Hysteria2.
6. Telegram Web (`tproxy-server` и MTProxy).
7. Xray — последним.

Порядок снижает риск ситуации, когда Xray уже слушает порт, а фронтенд ещё не готов. Xray применяется последним, потому что его перезапуск заметнее всего для клиентов.

Проверки перед применением:

- `MaskMode.ForeignSite` требует непустой `RealitySni`.
- `MaskMode.OwnDomain` требует `Domain`.
- MTProto с включённым маршрутом требует `MtprotoSecret`.
- TgWeb включается только при `OwnDomain`, непустых домене и секрете.

Успех обновляет `LastAppliedAt` и очищает `LastApplyError`. Ошибка сохраняется в `LastApplyError`; при изменении текста ошибки отправляется Telegram-уведомление. Ошибка одного компонента прерывает оставшуюся часть применения этой ноды, но не останавливает цикл для других нод.

### 6.3. Где применяются конфигурации

| Компонент | systemd-нода | Docker-нода |
|---|---|---|
| Xray | `/usr/local/etc/xray/config.json`, служба `xray` | `/etc/xray/config.json`, supervisor `xray` |
| Caddy | `/etc/caddy/Caddyfile`, служба `caddy` | `/etc/caddy/Caddyfile`, supervisor `caddy` |
| HAProxy | `/etc/haproxy/haproxy.cfg`, служба `haproxy` | тот же путь, supervisor `haproxy` |
| mtg | `/etc/mtg.toml`, служба `mtg` | тот же путь, supervisor `mtg` |
| Hysteria2 | `/etc/hysteria/config.yaml`, служба `hysteria` | тот же путь, supervisor `hysteria` |
| Telegram Web | `/etc/tproxy-server/*`, `/etc/mtproxy/*` | те же пути, supervisor `tgweb`/`mtproxy` |
| OpenFlux | установщик и drop-in службы | `/etc/openflux-node`, `/etc/supervisor/conf.d` |
| Сайт | `/var/lib/frogplug/site` | `/var/lib/frogplug/site` в контейнере |

## 7. Мониторинг и учёт трафика

`NodeMonitorWorker` раз в 60 секунд вызывает `NodeMonitor.CollectOnce` для включённых нод.

Для каждой ноды:

- `GET /status` даёт состояние агента и компонентов; при успехе обновляются `IsOnline`, `LastSeenAt`, `XrayVersion`, `CpuPercent`, `MemoryUsedPercent`.
- `GET /xray/stats?reset=true` возвращает счётчики `user>>>u<ID>>>traffic>>>uplink|downlink`; параметр `reset=true` сбрасывает счётчики Xray после чтения.
- Трафик раскладывается по `NodeTrafficDaily`, `UserTrafficDaily` и `TrafficHourly`; записи `TrafficHourly` старше 7 дней удаляются.
- Учитываются только ключи вида `u<число>`, которым соответствует существующий пользователь. Служебные пользователи `node...` игнорируются.

Состояние и уведомления:

- Первый же неудачный опрос выставляет `IsOnline = false` и увеличивает `ConsecutiveFailures`.
- Уведомление «нода недоступна» отправляется только после трёх последовательных неудач и только один раз до восстановления.
- Успешный ответ сбрасывает `ConsecutiveFailures`, снимает `OfflineNotified` и отправляет уведомление о восстановлении.
- Уведомления об истёкших сроках и исчерпанных лимитах формируются не раньше 10:00 локального времени панели.
- `LastApplyError` не сбрасывается мониторингом; его меняет только синхронизация.

Различайте:

- `IsOnline` — результат последнего опроса панелью;
- `LastSeenAt` — время последнего успешного ответа агента;
- `ConsecutiveFailures` — число неудачных опросов подряд;
- `LastAppliedAt` — время последнего успешного применения конфигурации;
- `LastApplyError` — последняя ошибка применения, которая может сохраняться и после восстановления сети.

## 8. Сетевая схема ноды

```text
Клиент / интернет
  │ TCP :443
  ▼
HAProxy ── SNI == MtprotoRouteHost ──► 127.0.0.1:2443 (mtg, PROXY v2)
  │
  └─ иначе ──► 127.0.0.1:4431 (Xray Reality, PROXY v2)
                  │
                  ├─ fallback ──► 127.0.0.1:10443 (Xray XHTTP)
                  └─ OwnDomain ─► 127.0.0.1:8443 (Caddy, PROXY v2)
                                   ├─ PanelPath* → panel upstream
                                   ├─ SubscriptionPath* → panel upstream
                                   ├─ XHTTP path* → h2c://127.0.0.1:10443
                                   ├─ TgWeb → 127.0.0.1:8080
                                   └─ сайт-заглушка → /var/lib/frogplug/site

Hysteria2 ── UDP :443, отдельно от HAProxy
Telegram Web MTProxy ── 127.0.0.1:2398, stats 127.0.0.1:2399
Xray API / SOCKS ── 127.0.0.1:10085 / 127.0.0.1:10808
Агент ── 127.0.0.1:9080
```

Порты заданы в `src/FrogPlug.Core/NodePorts.cs`:

| Константа | Порт | Назначение |
|---|---:|---|
| `Public` | 443/TCP | Внешний вход HAProxy и порт каскадного outbound |
| `Reality` | 4431 | Xray Reality inbound на loopback |
| `Xhttp` | 10443 | Xray XHTTP inbound на loopback |
| `Mtproto` | 2443 | `mtg` на loopback |
| `CaddyTls` | 8443 | Caddy TLS на loopback, принимает PROXY protocol |
| `Hysteria` | 443/UDP | Hysteria2, не через HAProxy |
| `TelegramWebMtproxy` | 2398 | MTProxy для Telegram Web |
| `TelegramWebMtproxyStats` | 2399 | Stats-порт MTProxy |
| `Api` | 10085 | API Xray и статистика |
| `Socks` | 10808 | SOCKS Xray для OpenFlux upstream |

Внешний firewall должен открывать только необходимые порты (обычно `80/tcp`, `443/tcp`, `443/udp` и SSH). Для публичного VLESS/TLS-профиля OwnDomain дополнительно необходим `16905/tcp` (`NodePorts.VlessTls`); это не внутренний backend. Внутренние порты Xray, Caddy, HAProxy backend, `mtg`, MTProxy и агента не должны публиковаться наружу.

## 9. Конфигурации протоколов

### 9.1. Xray: Reality и XHTTP

Генератор — `src/FrogPlug.Core/XrayConfigBuilder.cs`; применение — `src/FrogPlug.Agent/Services/XrayManager.cs`.

Inbound'ы:

- `vless-reality` слушает `127.0.0.1:4431`, использует VLESS, `xtls-rprx-vision`, `security=reality` и `acceptProxyProtocol=true`.
- `OwnDomain`: destination Reality — `127.0.0.1:8443`, где TLS завершает Caddy; `xver=1`.
- `ForeignSite`: destination — `<RealitySni>:443`, `xver=0`.
- `vless-xhttp` на `127.0.0.1:10443` создаётся только для `Entry`-ноды при `XhttpEnabled` и доступности домена/ForeignSite.
- Reality inbound получает fallback на порт XHTTP; сам XHTTP использует `network=xhttp`, `security=none`, путь и режим из `XhttpPath`/`XhttpMode`.
- `socks-local` на `127.0.0.1:10808` служит upstream для OpenFlux.
- `api` и `StatsService`/`HandlerService` работают на `127.0.0.1:10085`.

Пользователи:

- Reality-клиенты получают `flow=xtls-rprx-vision` и email `u<ID>`.
- XHTTP-клиенты получают UUID и email `u<ID>`.
- В конфиг входят только активные пользователи с `AllowReality`/`AllowXhttp`; для `WhitelistEntry` учитывается также `AllowWhitelist`.
- Служебные клиенты каскадов имеют email `node<ID>` и UUID `CascadeUuid` другой ноды.

Маршрутизация:

- `api` направляется в API.
- `geoip:private` блокируется.
- Включённые block-правила направляются в `blackhole`.
- Трафик каскадных пользователей `node<ID>` направляется в `direct`, чтобы избежать рекурсии.
- Остальные правила разрешаются в `direct`, `block` или `node-<ID>` по `role:<Role>` / `node:<ID>`.
- Для `WhitelistEntry` трафик пользовательских inbound'ов направляется на выход белых списков.

Каскады:

- Outbound `node-<ID>` — VLESS/Reality к `<Address>:443` удалённой ноды.
- Используются `RealityPublicKey`, `RealityShortId`, `RealityFingerprint` и `RealityServerName` удалённой ноды.
- Каскад создаётся, если правило указывает на ноду или `WhitelistEntry` имеет `WhitelistExitNodeId`.

Применение:

- При небольших изменениях только клиентов `XrayManager` сначала пробует `xray api adu/rmu`, не перезапуская ядро.
- Для остальных изменений генерируется `.new.json`, проверяется `xray run -test -c`, сохраняется `.bak`, затем файл заменяется и Xray перезапускается.
- При неудачном перезапуске `.bak` возвращается и Xray перезапускается ещё раз.
- Логи Xray имеют `loglevel=warning` и `access=none`.

### 9.2. Hysteria2

Генератор — `src/FrogPlug.Core/HysteriaConfigBuilder.cs`; применение — `src/FrogPlug.Agent/Services/HysteriaManager.cs`.

- UDP-порт по умолчанию `443`; он не проходит через HAProxy.
- Для домена ищется сертификат Caddy в `/var/lib/frogplug/.local/share/caddy/certificates`; без домена создаётся self-signed сертификат в `/etc/hysteria`.
- Аутентификация — `userpass`: имя пользователя равно `ClientUser.Id`, пароль — `VlessUuid`.
- В конфиг попадают только активные пользователи с `AllowHysteria`.
- При `HysteriaObfsEnabled` включается `obfs: salamander`; иначе используется `masquerade` с файловым сайтом `/var/lib/frogplug/site`.
- Пароль obfs выводится из `CascadeUuid` ноды, поэтому отдельное поле в БД не требуется.
- SHA-256 отпечаток сертификата сохраняется в `Node.HysteriaPinSha256` и передаётся клиенту как `pinSHA256`.
- Конфиг — `/etc/hysteria/config.yaml`; unit — `/etc/systemd/system/hysteria.service` в systemd-режиме.

Если конфиг не изменился, но служба не запущена, менеджер поднимает её. Это важно после перезапуска контейнера, когда файл сохранился, а процесс — нет.

### 9.3. MTProto (`mtg`)

Генераторы — `src/FrogPlug.Core/MtgConfigBuilder.cs`, `MtprotoSecret.cs`, `MtprotoLinks.cs`; применение — `src/FrogPlug.Agent/Services/MtgManager.cs`.

- `mtg` слушает `127.0.0.1:2443` и использует FakeTLS/domain-fronting на `127.0.0.1:8443`.
- HAProxy направляет на `mtg` только соединения с SNI, равным `Node.MtprotoRouteHost`.
- `MtprotoRouteHost` — отдельный поддомен; если он пуст или совпадает с основным доменом, маршрут MTProto не включается.
- Секрет формата `ee...` содержит случайную часть и закодированный домен; при смене поддомена `NodeService` пересоздаёт секрет.
- Конфиг — `/etc/mtg.toml` с правами `0600`, unit — `mtg.service` в systemd-режиме.
- Версия `mtg` и SHA-256 задаются в настройках панели. В systemd-режиме `MtgManager` скачивает архив, проверяет SHA-256 и устанавливает бинарник; в Docker бинарник уже в образе.
- Ссылки для пользователя строятся как `tg://proxy` и `https://t.me/proxy` на внешний `:443`.

### 9.4. Telegram Web (`tproxy-server` + MTProxy)

Генераторы — `MtProxyConfigBuilder.cs`, `TgWebLinks.cs`; применение — `TgWebManager`.

- `tproxy-server` слушает `127.0.0.1:8080`, admin — `127.0.0.1:8081`.
- MTProxy слушает `127.0.0.1:2398`, stats — `127.0.0.1:2399`.
- Caddy проксирует TgWeb на `127.0.0.1:8080`.
- Компонент доступен только в режиме `OwnDomain` при непустых `Domain` и `MtprotoSecret`.
- Конфиги: `/etc/tproxy-server/config.json`, `/etc/tproxy-server/profiles.json`, `/etc/mtproxy/start.sh`; в systemd создаются unit'ы `tgweb.service` и `mtproxy.service`, в Docker — supervisor-программы.
- Ссылка имеет вид `https://t.me/webproxy?...` и работает только в клиентах Telegram с поддержкой WEB-прокси (экспериментальные сборки Telegram Desktop); обычные мобильные приложения Telegram её не используют.

### 9.5. OpenFlux

Сервис панели — `OpenFluxService.cs`; менеджер агента — `OpenFluxManager.cs`.

- Канал хранится в `OpenFluxChannel` и привязан к ноде.
- Ключ канала — случайные 32 hex-символа; предусмотрена ротация ключа.
- Поддерживаются транспорты `vyandex`, `yandex`, `mailru`, `telemost`, `boards`, `avito`, `cupsonline` и `oneme` (MAX).
- `UseXrayUpstream` добавляет upstream `127.0.0.1:10808`, то есть трафик OpenFlux идёт через SOCKS Xray.
- В systemd-режиме скачивается `node-install.sh` по закреплённому ref, проверяется SHA-256, временный конфиг применяется установщиком; при необходимости создаётся systemd drop-in.
- В Docker-режиме пишутся `/etc/openflux-node/<channel>/node.conf`, `encryption-key`, cookies и supervisor-конфиг, затем выполняется `supervisorctl update`.
- Секреты `key` и `cookies` вычищаются из вывода ошибок; `OpenFluxChannel.LastApplyError` хранит последнюю ошибку канала.

### 9.6. HAProxy

Генератор — `HaproxyConfigBuilder.cs`; применение — `HaproxyManager.cs`.

- TCP frontend слушает `:443`, `inspect-delay 5s`, ожидает SSL hello.
- При наличии `MtprotoRouteHost` добавляется правило `req.ssl_sni -i <host>`.
- Backend Reality — `127.0.0.1:4431`, backend MTProto — `127.0.0.1:2443`.
- Оба backend используют `send-proxy-v2`; Caddy принимает PROXY protocol только от loopback.
- Таймауты: connect 5 секунд, client/server/tunnel 1 час, client-fin 30 секунд.
- Конфиг — `/etc/haproxy/haproxy.cfg`; проверка `haproxy -c -f`, backup `.bak`, reload через `USR2` (`systemctl reload` или `supervisorctl signal USR2`).

### 9.7. Caddy

Генератор — `CaddyfileBuilder.cs`; применение — `CaddyManager.cs`.

- `default_sni` возвращает сертификат домена сканерам без SNI.
- Listener wrapper принимает PROXY protocol только с `127.0.0.1/32`; включены HTTP/1.1 и HTTP/2, HTTP/3 отключён, Alt-Svc не выдаётся.
- Основной TLS-блок `https://<domain>:8443` слушает loopback.
- Секретные пути панели и подписок проксируются на `PanelUpstream`.
- Путь XHTTP проксируется на `h2c://127.0.0.1:10443`.
- При TgWeb остальные запросы идут на `127.0.0.1:8080`; иначе отдаётся сайт-заглушка.
- Дополнительный блок для MTProto-host отдаёт заглушку и не конфликтует с основным доменом.
- Конфиг — `/etc/caddy/Caddyfile`; проверка `caddy validate`, backup `.bak`, reload через `caddy reload` в Docker или `systemctl reload` в systemd.

### 9.8. Сайт-заглушка

`StubSiteTemplates.cs` и `SiteManager.cs` генерируют статический сайт в `/var/lib/frogplug/site`. Шаблоны содержат безопасный контент и записи, зависящие от текущей даты. Если файлы изменились и `tgweb` активен, процесс перезапускается, потому что `tproxy-server` читает сайт при старте.

## 10. Подписки и клиентские ссылки

- `/sub/{token}` для обычного клиента возвращает base64-подписку с VLESS Reality, VLESS XHTTP и Hysteria2.
- `/sub/{token}` для OpenFlux-клиента возвращает JSON с профилями каналов, статусом (`active`, `expired`, `revoked`), сроком, интервалом обновления и поддержкой.
- `/u/{token}` показывает персональные ссылки, QR-коды, Telegram/MTProto и каналы OpenFlux.
- Неактивный пользователь получает заглушку подписки; рабочие ссылки ему не выдаются.
- Протокольные разрешения: `AllowReality`, `AllowXhttp`, `AllowWhitelist`, `AllowMtproto`, `AllowTgWeb`, `AllowHysteria`.

## 11. Развёртывание

### 11.1. Артефакты и версии

- `Directory.Packages.props` централизует версии NuGet-пакетов.
- `deploy/docker/versions.env` фиксирует версии Caddy, mtg, OpenFlux, Hysteria2, Xray, tproxy-server и MTProxy, а также SHA-256 для загружаемых бинарников.
- `deploy/xray-core.json` задаёт версию Xray по умолчанию и имена архивов для `linux-x64` и `linux-arm64`.
- `scripts/build-images.sh` публикует Server и Agent, загружает Xray, собирает `frogplug/panel` и `frogplug/node`, сохраняет `artifacts/images-<version>.tar` и `artifacts/installer-<version>.tar.gz`.
- `scripts/fetch-xray.sh` и `scripts/publish-*.sh` готовят отдельные артефакты; PowerShell-варианты предназначены для Windows.

### 11.2. Локальный запуск

```bash
dotnet run --project src/FrogPlug.Server
```

После запуска откройте `/setup`, создайте администратора и работайте с панелью. Данные по умолчанию пишутся в `appdata`; тестовая локальная БД и учётные данные для разработки описаны в `docs/DEV.md` и не предназначены для production.

### 11.3. Панель с локальной нодой

```bash
sudo bash deploy/install.sh --with-panel --domain example.com --images /root/images-<version>.tar
```

`deploy/install.sh`:

- проверяет Debian/Ubuntu и права root;
- устанавливает Docker при необходимости и настраивает UFW;
- создаёт `/opt/frogplug-docker` и сохраняет `.env` с правами `0600`;
- генерирует секретные `PANEL_PATH` и `SUBSCRIPTION_PATH`, если их ещё нет;
- поднимает панель на `127.0.0.1:5280` и локальную ноду в host network;
- при первом запуске создаёт локальную ноду через `add-local-node` и печатает ссылку первичной настройки;
- при повторном запуске сохраняет токен, секретные пути и рабочие конфиги.

### 11.4. Отдельная нода

Вариант systemd:

```bash
sudo bash deploy/agent-install.sh --panel-url https://panel.example.com/<secret> --token <token>
```

Скрипт устанавливает агент, Xray, Caddy, HAProxy и UFW, создаёт `/etc/frogplug-agent/agent.json` с правами `0600`, unit'ы `frogplug-agent` и `xray`, скачивает Xray с проверкой SHA-256 и настраивает базовые параметры сети.

Вариант Docker:

```bash
sudo bash deploy/install.sh --panel-url https://panel.example.com/<secret> --token <token> --images /root/images-<version>.tar
```

Node-контейнер использует `network_mode: host`, монтирует каталоги конфигураций и данных и управляет службами через supervisor. Это позволяет HAProxy, Caddy и Hysteria2 занимать порты хоста напрямую.

### 11.5. Панель без Docker

```bash
sudo bash deploy/panel-install.sh --domain example.com --archive /path/panel.tar.gz --email admin@example.com
```

Скрипт устанавливает панель как `frogplug.service`, Caddy и таймер backup. Панель слушает `127.0.0.1:5280`, Caddy публикует её наружу.

### 11.6. Docker Compose

- `deploy/docker/compose.panel.yml` — контейнер панели, порт `127.0.0.1:5280:5280`, volume `panel-data:/data`, healthcheck.
- `deploy/docker/compose.node.yml` — node-контейнер с `network_mode: host`, volume'ами конфигураций и данных, healthcheck агента.
- `deploy/docker/compose.build.yml` — сборка обоих образов с аргументами версий и контрольных сумм.
- `deploy/docker/panel/Dockerfile` — self-contained publish панели и bundled Xray.
- `deploy/docker/node/Dockerfile` — сборка node-образа с HAProxy, Caddy, Xray, `mtg`, OpenFlux, Hysteria2, `tproxy-server` и MTProxy; для последних двух выполняется сборка из закреплённых commit'ов.
- `deploy/docker/node/supervisord.conf` — процессы `haproxy`, `caddy`, `xray`, `mtg`, `tgweb`, `mtproxy`, `hysteria`, `frogplug-agent`; `mtg`, `tgweb`, `mtproxy` и `hysteria` имеют `autostart=false`, чтобы запускаться только при явном включении протокола.

### 11.7. Резервное копирование

- `deploy/backup.sh` делает SQLite backup через `sqlite3 .backup` в `<DataDirectory>/backups` и хранит 14 последних файлов.
- `deploy/frogplug-backup.timer` запускает backup ежедневно в 03:15; `deploy/frogplug-backup.service` — oneshot-юнит.
- Администратор может скачать копию через `GET /admin/backup`.

## 12. Таблица ключевых файлов

| Файл | Роль |
|---|---|
| `src/FrogPlug.Server/Program.cs` | Композиция панели, миграции, middleware, маршруты и фоновые службы |
| `src/FrogPlug.Server/Endpoints/AgentTunnelEndpoints.cs` | `/agent/tunnel`, проверка Bearer-токена ноды |
| `src/FrogPlug.Server/Services/AgentTunnelRegistry.cs` | Реестр туннелей, корреляция запросов, PING и замена соединения |
| `src/FrogPlug.Server/Services/AgentClient.cs` | Типизированные вызовы агента и таймауты операций |
| `src/FrogPlug.Server/Services/SyncQueue.cs` | Очередь синхронизации ёмкостью 1 |
| `src/FrogPlug.Server/Services/SyncWorker.cs` | Стартовая, периодическая и debounce-синхронизация |
| `src/FrogPlug.Server/Services/NodeSyncService.cs` | Порядок применения компонентов и учёт ошибок |
| `src/FrogPlug.Server/Services/NodeMonitor.cs` | Опрос нод, агрегация трафика, offline-уведомления |
| `src/FrogPlug.Server/Services/NodeMonitorWorker.cs` | Цикл мониторинга раз в 60 секунд |
| `src/FrogPlug.Server/Services/NodeService.cs` | CRUD нод, ключи, токены, MTProto-секреты, постановка sync |
| `src/FrogPlug.Server/Services/SubscriptionService.cs` | Подписки Happ/OpenFlux и выбор протоколов |
| `src/FrogPlug.Server/Services/OpenFluxService.cs` | Каналы OpenFlux, транспорты и применение |
| `src/FrogPlug.Server/Services/XrayCoreStore.cs` | Кэш bundled Xray и версия по умолчанию |
| `src/FrogPlug.Server/Endpoints/AgentDownloadEndpoints.cs` | Выдача агента, Xray и install.sh |
| `src/FrogPlug.Server/Data/AppDbContext.cs` | Модель SQLite и индексы |
| `src/FrogPlug.Server/Data/Entities/Node.cs` | Модель ноды и параметры протоколов |
| `src/FrogPlug.Server/Data/Entities/ClientUser.cs` | Пользователь, лимиты и протокольные разрешения |
| `src/FrogPlug.Server/Cli/AddLocalNodeCommand.cs` | Создание локальной ноды из установщика |
| `src/FrogPlug.Agent/Program.cs` | Композиция агента и локальные маршруты |
| `src/FrogPlug.Agent/AgentOptions.cs` | Параметры агента и пути к службам |
| `src/FrogPlug.Agent/TunnelClient.cs` | Исходящий WebSocket, reconnect/backoff, исполнение команд |
| `src/FrogPlug.Agent/BearerAuthMiddleware.cs` | Защита локального API агента |
| `src/FrogPlug.Agent/Services/XrayManager.cs` | Валидация, атомарная замена конфига и delta users |
| `src/FrogPlug.Agent/Services/XrayUpdater.cs` | Обновление и откат Xray |
| `src/FrogPlug.Agent/Services/GeoUpdater.cs` | Загрузка и проверка geo-файлов |
| `src/FrogPlug.Agent/Services/HaproxyManager.cs` | Валидация, замена и reload HAProxy |
| `src/FrogPlug.Agent/Services/CaddyManager.cs` | Валидация, замена и reload Caddy |
| `src/FrogPlug.Agent/Services/HysteriaManager.cs` | Сертификаты, конфиг и служба Hysteria2 |
| `src/FrogPlug.Agent/Services/MtgManager.cs` | Установка, конфиг и запуск mtg |
| `src/FrogPlug.Agent/Services/TgWebManager.cs` | tproxy-server и MTProxy |
| `src/FrogPlug.Agent/Services/OpenFluxManager.cs` | Установка и применение каналов OpenFlux |
| `src/FrogPlug.Agent/Services/SiteManager.cs` | Генерация сайта-заглушки |
| `src/FrogPlug.Agent/Services/SystemdServiceController.cs` | Управление службами через `systemctl` |
| `src/FrogPlug.Agent/Services/SupervisorServiceController.cs` | Управление службами через `supervisorctl` |
| `src/FrogPlug.Core/TunnelContracts.cs` | Формат сообщений туннеля и лимит 8 МБ |
| `src/FrogPlug.Core/AgentContracts.cs` | DTO статуса и команд агента |
| `src/FrogPlug.Core/XrayConfigBuilder.cs` | Генерация конфигурации Xray |
| `src/FrogPlug.Core/HysteriaConfigBuilder.cs` | Генерация конфигурации Hysteria2 |
| `src/FrogPlug.Core/MtgConfigBuilder.cs` | Генерация конфигурации mtg |
| `src/FrogPlug.Core/HaproxyConfigBuilder.cs` | Генерация HAProxy |
| `src/FrogPlug.Core/CaddyfileBuilder.cs` | Генерация Caddyfile |
| `src/FrogPlug.Core/NodePorts.cs` | Единый реестр портов |
| `deploy/install.sh` | Docker-установка панели и/или ноды |
| `deploy/agent-install.sh` | Systemd-установка отдельной ноды |
| `deploy/panel-install.sh` | Systemd-установка панели |
| `deploy/docker/compose.panel.yml` | Compose панели |
| `deploy/docker/compose.node.yml` | Compose ноды |
| `deploy/docker/node/supervisord.conf` | Процессы node-контейнера |
| `deploy/docker/versions.env` | Версии и контрольные суммы компонентов |
| `deploy/backup.sh` | SQLite backup и ротация |
| `scripts/build-images.sh` | Сборка образов и installer-архива |
| `scripts/check-quality.sh` | Кодировка, длина строк, сборка и тесты |

## 13. Тесты

### 13.1. Состав

- `tests/FrogPlug.Tests` — 58 C#-файлов: генераторы конфигураций, сервисы панели, безопасность, подписки, страницы, туннель и мониторинг.
- `tests/FrogPlug.Agent.Tests` — 11 C#-файлов: Xray, HAProxy, Hysteria, mtg, OpenFlux, SNI, сайт и общие правила агента.
- `tests/FrogPlug.Tests/Golden/*.json` — эталонные конфигурации маршрутизации.
- `tests/FrogPlug.Tests/TunnelEndToEndTests.cs` — сквозной путь агент → WebSocket → панель → `AgentClient`.
- `tests/FrogPlug.Tests/AgentTunnelRegistryTests.cs` — корреляция, таймауты и замена соединения.
- `tests/FrogPlug.Tests/NodeMonitorTests.cs` — трафик, суточные агрегаты и устойчивость к ошибкам одной ноды.
- `tests/FrogPlug.Tests/NodeSyncServiceTests.cs` — состав пользователей, порядок применения и ошибки.
- `tests/FrogPlug.Agent.Tests/*ManagerTests.cs` — проверка и откат конфигураций, установка и запуск служб.

### 13.2. Команды

```bash
dotnet test FrogPlug.sln
bash scripts/check-quality.sh 250
```

`check-quality.sh` проверяет UTF-8 и отсутствие mojibake, строки длиннее 160 символов, несколько операторов в одной строке, сборку без уязвимых пакетов NU190x и минимальное число тестов.

Тесты конфигураций проверяют не только успешный путь, но и откат на `.bak`, повторное применение без изменений, парсинг статистики и корректность ссылок. При изменении документации запуск тестов не обязателен, но полезен для сверки карты с фактическими контрактами.

<!-- CONTINUE -->
