# ADR-002: Протокол взаимодействия `Control Plane ↔ Pod Runner`

## Контекст и цель

В [ADR-001](ADR-001-platform-architecture.md) зафиксировано, что внутри каждого временного пода в `agent-sandboxes` работает `PodRunner`, который держит живой двусторонний канал с `ControlPlane` в `platform-control`.

Цель этого документа — убрать неопределённость в деталях протокола на этапе реализации (`T2.x` и `T3.x`):
- зафиксировать транспорт, лимиты сообщений и модель аутентификации пода;
- описать полный набор команд и событий в обе стороны с полями;
- определить конечный автомат состояний одного запуска (**Run**);
- задать механизм идемпотентности/дедупликации событий и подтверждения команд при переподключении;
- зафиксировать таймауты heartbeat, реконнекта и признания пода «зависшим» (**zombie**).

---

## Принятое решение

### 1. Транспорт и лимиты

- **Протокол:** ASP.NET Core **SignalR** поверх внутреннего кластерного HTTP/WebSocket.
- **Эндпоинт:** `/hubs/runner` (константа `ProtocolConstants.RunnerHubPath`).
- **Сериализация:** JSON (`System.Text.Json`), единая настройка через `ProtocolJson.Configure(JsonSerializerOptions)` — `camelCase`, `PropertyNameCaseInsensitive = true` и строковые значения enum (`JsonStringEnumConverter`).
- **Лимиты размера сообщений:**
  - На хабе устанавливается `MaximumReceiveMessageSize = ProtocolConstants.MaxMessageSizeBytes` (**256 КиБ**) вместо дефолтных 32 КиБ.
  - `RunLogEvent.Text` чанкируется раннером по `ProtocolConstants.MaxLogChunkBytes` (**16 КиБ**), чтобы стектрейсы и `git diff` не обрывали WebSocket.
- **Маршрутизация:** соединение идёт напрямую на внутренний сервис `ControlPlane` в `platform-control` в обход `sing-box` (адрес `ControlPlane` и `.cluster.local` обязаны присутствовать в `NO_PROXY`, см. `T2.2`).
- **Версионирование:** `ProtocolConstants.ProtocolVersion = "1.0"`. При несовпадении мажорной версии `ControlPlane` отвечает на `PodReadyEvent` отказом `EventAck { Accepted = false, RejectCode = ProtocolVersionMismatch }`, после чего `PodRunner` немедленно завершается без реконнекта.

---

### 2. Аутентификация пода и инварианты безопасности

Каждый запуск задачи (**Run**) получает уникальный короткоживущий **Runner Token**, привязанный строго к одному `RunId`.

- **Формат:** компактный подписанный токен (JWT HS256 или HMAC-подписанный payload) со следующим набором клеймов:
  - `sub` — `run_id` (`Guid`);
  - `tid` — `task_id` (`Guid`);
  - `pod` — ожидаемое имя пода (`pod_name`);
  - `jti` — уникальный идентификатор токена (`Guid`, nonce для отзыва, ротации и аудита);
  - `iat` — время выпуска (Unix timestamp, UTC);
  - `exp` — время истечения (Unix timestamp, UTC).
- **Передача в под:** через переменную окружения `RUNNER_AUTH_TOKEN` (константа `ProtocolConstants.TokenEnvironmentVariable`).
- **Передача в SignalR:** в заголовке `Authorization: Bearer <token>` (приоритетный способ для .NET-клиента SignalR, чтобы токен не попадал в URL и access-логи).
- **Обязательная серверная сверка клеймов (CRITICAL invariant):**
  - `ControlPlane` **всегда** маршрутизирует состояние по клеймам аутентифицированного пользователя (`Context.User`: `sub`, `pod`), а **не** доверяет телу сообщения.
  - На каждом вызове хаба проверяется: `token.sub == payload.RunId` (для всех `IRunnerEvent`, `CommandAck` и `HeartbeatMessage`), а для `PodReadyEvent` дополнительно `token.pod == evt.PodName`.
  - При любом несовпадении вызов немедленно отклоняется (`EventRejectCode.Unauthorized`), инцидент пишется в аудит-лог, а токен может быть отозван.
- **Один активный коннект на `RunId`:**
  - Одновременно для одного `RunId` допускается только одно активное SignalR-соединение. При повторном валидном подключении от того же `pod` предыдущее соединение принудительно закрывается.
- **TTL, ротация и отзыв:**
  - Начальный **TTL = 15 минут** (`DefaultTokenTtlSeconds = 900`).
  - Когда до `exp` остаётся меньше **5 минут** (`TokenRotationThresholdSeconds = 300`) и `Run` активен, `ControlPlane` возвращает новый токен в `HeartbeatAck.RefreshedToken`. Старый `jti` остаётся валидным на время grace-окна **60 секунд** (`PreviousTokenGraceSeconds = 60`), чтобы пережить обрыв сети до получения ack.
  - При переходе запуска в терминальное состояние `ControlPlane` закрывает `RunId`, но оставляет **60-секундное grace-окно** (`TerminalRetryGraceSeconds = 60`) только для идемпотентных повторов уже принятых `EventId`. По истечении окна (или при удалении пода) любые подключения отклоняются (`401`/`403`).
  - Если `PodRunner` получает `401`/`403` **после** отправки `RunCompletedEvent`, он трактует запуск как завершённый и останавливает попытки реконнекта.
- **Гигиена секретов и `AuthCodeCommand.Code`:**
  - Значение `AuthCodeCommand.Code` **запрещено** логировать и сохранять в открытом виде в БД/логах на стороне `ControlPlane` и `PodRunner`.
  - `PodRunner` читает `RUNNER_AUTH_TOKEN` при старте и хранит его только в памяти процесса. При запуске дочернего процесса харнесса (`agy`, `git`, `gh` и др.) передаётся **явный allowlist** переменных окружения — `RUNNER_AUTH_TOKEN` **никогда** не попадает в окружение дочерних процессов (проверяется тестами в `T2.1`).
  - *Известное ограничение:* если в контейнере (`T2.4`) `PodRunner` и дочерний процесс харнесса работают под одним UID и в одном PID namespace, теоретически остаётся доступ к `/proc/<ppid>/environ`. В качестве будущего усиления предусмотрен запуск харнесса под отдельным UID или чтение токена из Secret-файла с немедленным удалением после старта.

---

### 3. Контракты команд и событий (`src/Shared/Protocol`)

#### 3.1. Общая структура событий (`Runner → ControlPlane`)

Каждое бизнес-событие реализует `IRunnerEvent`:

| Поле | Тип | Описание |
|---|---|---|
| `EventId` | `Guid` | Уникальный ID события, генерируется раннером один раз при создании. |
| `RunId` | `Guid` | Идентификатор запуска задачи (сверяется с `token.sub`). |
| `Sequence` | `long` | Строго монотонный номер события в рамках `RunId` (начинается с `1`). |
| `Timestamp` | `DateTimeOffset` | Время формирования события на стороне раннера (UTC). |

На каждое событие `ControlPlane` возвращает `EventAck`:

| Поле | Тип | Описание |
|---|---|---|
| `EventId` | `Guid` | Подтверждаемый `EventId`. |
| `Sequence` | `long` | Подтверждаемый `Sequence`. |
| `Accepted` | `bool` | Принято ли событие. |
| `Duplicate` | `bool` | `true`, если событие с таким `EventId` уже было обработано ранее (идемпотентный повтор). |
| `LastCommittedSequence` | `long` | Максимальный непрерывно зафиксированный `Sequence` для данного `RunId`. |
| `RejectCode` | `EventRejectCode?` | Код отказа при `Accepted = false` (`Unauthorized`, `ProtocolVersionMismatch`, `SequenceGap`, `SequenceConflict`, `RunAlreadyTerminal`, `PayloadTooLarge`, `InvalidTransition`). |
| `ErrorMessage` | `string?` | Человекочитаемое пояснение причины отказа. |

#### 3.2. Команды `ControlPlane → PodRunner` (`IRunnerClient`)

| Метод / DTO | Поля | Назначение |
|---|---|---|
| `StartTaskAsync` / `StartTaskCommand` | `CommandId` (`Guid`), `RunId` (`Guid`), `TaskId` (`Guid`), `RepositoryUrl` (`string`), `BranchName` (`string`), `Prompt` (`string`), `HarnessType` (`HarnessType`), `ProxyProfile` (`string`), `IssuedAt` (`DateTimeOffset`), `ExpectedExitIp` (`string?`), `ExpectedExitCidr` (`string?`), `Options` (`IReadOnlyDictionary<string, string>?`) | Передача задания и параметров запуска после `PodReady`. |
| `ReceiveUserMessageAsync` / `UserMessageCommand` | `CommandId` (`Guid`), `RunId` (`Guid`), `MessageId` (`Guid`), `Content` (`string`), `SentAt` (`DateTimeOffset`) | Доставка нового сообщения пользователя в работающий чат на лету. |
| `ReceiveUserInputResponseAsync` / `UserInputResponseCommand` | `CommandId` (`Guid`), `RunId` (`Guid`), `RequestId` (`Guid`), `Answer` (`string`), `RespondedAt` (`DateTimeOffset`) | Ответ пользователя на запрос `UserInputRequiredEvent`. |
| `ReceiveAuthCodeAsync` / `AuthCodeCommand` | `CommandId` (`Guid`), `RunId` (`Guid`), `RequestId` (`Guid`), `Code` (`string`), `SubmittedAt` (`DateTimeOffset`) | Передача кода интерактивной авторизации после `AuthRequiredEvent` (не логируется!). |
| `CancelTaskAsync` / `CancelTaskCommand` | `CommandId` (`Guid`), `RunId` (`Guid`), `Reason` (`string`), `RequestedAt` (`DateTimeOffset`) | Команда корректного прерывания задачи и завершения пода. |

**Контракт Egress Guard (`T2.2`):**
- Если оба поля `ExpectedExitIp` и `ExpectedExitCidr` равны `null`, `PodRunner` работает в режиме **fail-closed** и отказывается запускать харнесс (`RunOutcome.ProxyCheckFailed`), если только явно не включён dev/mock-флаг в `Options`.
- Адрес прокси (`host:port`) для `ProxyProfile`, а также основной/резервный URL IP-чекера передаются в под через переменные окружения/конфигурацию пода (см. `T2.2`).

**Подтверждение команд (`CommandAck`):**
- После приёма и дедупликации каждой команды `PodRunner` вызывает `IControlPlaneHub.AckCommandAsync(CommandAck)`.
- `CommandAck`: `CommandId` (`Guid`), `RunId` (`Guid`), `Accepted` (`bool`), `Duplicate` (`bool`), `ErrorMessage` (`string?`).

#### 3.3. События `PodRunner → ControlPlane` (`IControlPlaneHub`)

| Метод / DTO | Дополнительные поля (кроме `IRunnerEvent`) | Назначение |
|---|---|---|
| `ReportPodReadyAsync` / `PodReadyEvent` | `PodName` (`string`), `RunnerVersion` (`string`), `ProtocolVersion` (`string`) | Сигнал, что процесс `PodRunner` стартовал и готов принять `StartTaskCommand`. |
| `ReportStatusChangedAsync` / `RunStatusChangedEvent` | `Status` (`RunStatus`), `PreviousStatus` (`RunStatus?`), `Message` (`string?`) | Явный переход между **нетерминальными** состояниями конечного автомата. |
| `ReportLogAsync` / `RunLogEvent` | `Level` (`RunLogLevel`), `Source` (`RunLogSource`), `Text` (`string`) | Потоковый технический вывод логов (`Runner`, `EgressGuard`, `Git`, `Harness`), чанкуется по 16 КиБ. |
| `ReportAgentMessageAsync` / `AgentMessageEvent` | `MessageId` (`Guid`), `Content` (`string`), `IsFinal` (`bool`) | Структурированное сообщение ответа агента в чат (отдельно от технических логов). |
| `RequestAuthAsync` / `AuthRequiredEvent` | `RequestId` (`Guid`), `AuthUrl` (`string`), `Instructions` (`string?`), `ExpiresAt` (`DateTimeOffset?`) | Запрос интерактивной авторизации со ссылкой для пользователя. |
| `RequestUserInputAsync` / `UserInputRequiredEvent` | `RequestId` (`Guid`), `Question` (`string`), `Options` (`IReadOnlyList<string>?`) | Запрос уточнения / ответа от пользователя. |
| `ReportCompletedAsync` / `RunCompletedEvent` | `Outcome` (`RunOutcome`), `Summary` (`string?`), `ErrorCode` (`string?`), `ErrorMessage` (`string?`) | Единственный способ перевести запуск в терминальное состояние. |
| `AckCommandAsync` / `CommandAck` | см. §3.2 | Подтверждение приёма команды от `ControlPlane`. |
| `HeartbeatAsync` / `HeartbeatMessage` | `RunId` (`Guid`), `Status` (`RunStatus`), `LastSequence` (`long`), `Timestamp` (`DateTimeOffset`) | Периодический сигнал живости пода (не расходует `Sequence`). Возвращает `HeartbeatAck` (`ServerTime`, `CancelRequested`, `LastCommittedSequence`, `RefreshedToken?`). |

---

### 4. Конечный автомат состояний запуска (`RunStatus`)

Финальный переход в терминальное состояние (`Completed`, `Failed`, `Cancelled`, `TimedOut`) инициируется **только** через `ReportCompletedAsync` (вызов `ReportStatusChangedAsync` с терминальным статусом отклоняется с `EventRejectCode.InvalidTransition`).

Маппинг `RunOutcome → RunStatus` (метод `RunOutcome.ToRunStatus()`):
- `Completed → Completed`
- `Failed → Failed`
- `ProxyCheckFailed → Failed`
- `Cancelled → Cancelled`
- `TimedOut → TimedOut`

```mermaid
stateDiagram-v2
    [*] --> Starting
    Starting --> VerifyingProxy: PodReady + StartTask
    Starting --> Failed: RunCompleted (Failed)
    Starting --> Cancelled: RunCompleted (Cancelled)
    Starting --> TimedOut: Нет PodReady / heartbeat

    VerifyingProxy --> PreparingWorkspace: Egress Guard OK
    VerifyingProxy --> Failed: RunCompleted (ProxyCheckFailed / Failed)
    VerifyingProxy --> Cancelling: CancelTask
    VerifyingProxy --> TimedOut: Zombie / таймаут

    PreparingWorkspace --> Running: Repo готов
    PreparingWorkspace --> Failed: RunCompleted (Failed)
    PreparingWorkspace --> Cancelling: CancelTask
    PreparingWorkspace --> TimedOut: Zombie / таймаут

    Running --> WaitingForAuth: AuthRequired
    Running --> WaitingForInput: UserInputRequired
    Running --> Cancelling: CancelTask
    Running --> Completed: RunCompleted (Completed)
    Running --> Failed: RunCompleted (Failed)
    Running --> TimedOut: Zombie / таймаут

    WaitingForAuth --> Running: AuthCode получен
    WaitingForAuth --> WaitingForAuth: Повторный AuthRequired (новый код/ссылка)
    WaitingForAuth --> Cancelling: CancelTask
    WaitingForAuth --> Failed: RunCompleted (Failed)
    WaitingForAuth --> TimedOut: Таймаут ожидания

    WaitingForInput --> Running: UserInputResponse получен
    WaitingForInput --> Cancelling: CancelTask
    WaitingForInput --> Failed: RunCompleted (Failed)
    WaitingForInput --> TimedOut: Таймаут ожидания

    Cancelling --> Cancelled: RunCompleted (Cancelled)
    Cancelling --> Failed: RunCompleted (Failed)
    Cancelling --> TimedOut: Не завершился в grace period

    Completed --> [*]
    Failed --> [*]
    Cancelled --> [*]
    TimedOut --> [*]
```

После перехода в терминальное состояние новые события отклоняются с `EventRejectCode.RunAlreadyTerminal` (кроме идемпотентных повторов уже принятых `EventId` в течение `TerminalRetryGraceSeconds`).

---

### 5. Дедупликация, порядок `Sequence` и гарантированная доставка при реконнекте

1. **События `PodRunner → ControlPlane`:**
   - Каждое событие получает уникальный `EventId` (`Guid`) и монотонный `Sequence` (`1, 2, 3, ...`) перед постановкой в исходящий буфер.
   - При переполнении ограниченного буфера `RunLogEvent` **отбрасываются/схлопываются до присвоения `Sequence`** (с последующим единым лог-маркером об усечении), чтобы никогда не создавать постоянную дыру в последовательности.
   - Неподтверждённые события удерживаются в памяти до получения `EventAck` и при реконнекте переотправляются строго по возрастанию `Sequence`.
   - `ControlPlane` хранит `LastCommittedSequence` и индекс `(RunId, EventId)` / `(RunId, Sequence)`:
     - если `EventId` уже был принят → возвращается `EventAck { Accepted = true, Duplicate = true, LastCommittedSequence }` без повторной обработки;
     - если `Sequence <= LastCommittedSequence`, но `EventId` **новый** → возвращается `EventAck { Accepted = false, RejectCode = SequenceConflict }`;
     - если `Sequence > LastCommittedSequence + 1` → возвращается `EventAck { Accepted = false, RejectCode = SequenceGap, LastCommittedSequence }`, и раннер переотправляет события начиная с `LastCommittedSequence + 1`.
   - Дополнительно `HeartbeatAck.LastCommittedSequence` позволяет раннеру обнаружить потерю `EventAck` уже на ближайшем heartbeat.

2. **Команды `ControlPlane → PodRunner`:**
   - `ControlPlane` хранит очередь неподтверждённых команд для каждого активного `RunId`.
   - При переподключении пода `ControlPlane` повторно отправляет все неподтверждённые команды в порядке их создания.
   - `PodRunner` хранит множество обработанных `CommandId` на время жизни пода: повторная команда игнорируется без повторного действия, но на неё всё равно отправляется `AckCommandAsync { Accepted = true, Duplicate = true }`.

---

### 6. Таймауты heartbeat, реконнекта и признания пода «зависшим» (zombie)

| Параметр | Константа (`ProtocolConstants`) | Значение | Описание |
|---|---|---|---|
| Интервал heartbeat | `HeartbeatIntervalSeconds` | `15 с` | Как часто `PodRunner` вызывает `HeartbeatAsync`. |
| SignalR keep-alive (сервер) | `ServerKeepAliveIntervalSeconds` | `15 с` | Встроенный keep-alive хаба SignalR. |
| SignalR client timeout (сервер) | `ServerClientTimeoutSeconds` | `45 с` | Разрыв соединения без пакетов от клиента (3× keep-alive). |
| Таймаут старта пода | `PodStartupTimeoutSeconds` | `120 с` | Сколько `ControlPlane` ждёт `PodReadyEvent` после создания пода. |
| Таймаут прокси-проверки | `ProxyCheckTimeoutSeconds` | `30 с` | Жёсткий лимит на Egress Guard перед стартом харнесса. |
| Порог zombie-пода | `ZombieTimeoutSeconds` | `90 с` | Отсутствие любых событий и heartbeat от активного пода → `RunStatus.TimedOut` и удаление пода через K8s API. |
| Бэкофф реконнекта | `ReconnectDelaysSeconds` | `0, 2, 5, 10, 15, 30 с` | Начальное расписание; в `T2.1` используется кастомная `IRetryPolicy`, которая после `30 с` продолжает попытки каждые `30 с` (до отмены, завершения или `401`/`403`). |
| Grace period отмены | `CancelGracePeriodSeconds` | `30 с` | Сколько `ControlPlane` ждёт завершения после `CancelTaskAsync`, прежде чем принудительно удалить под. |
| TTL токена раннера | `DefaultTokenTtlSeconds` | `900 с` (15 мин) | Начальный срок жизни `RUNNER_AUTH_TOKEN`. |
| Порог ротации токена | `TokenRotationThresholdSeconds` | `300 с` (5 мин) | Остаток TTL, при котором `HeartbeatAck` выдаёт `RefreshedToken`. |
| Grace старого токена | `PreviousTokenGraceSeconds` | `60 с` | Окно валидности предыдущего `jti` после ротации. |
| Grace терминального ретрая | `TerminalRetryGraceSeconds` | `60 с` | Окно идемпотентного повтора уже принятых `EventId` после завершения. |
| Макс. размер сообщения | `MaxMessageSizeBytes` | `256 КиБ` | Лимит `MaximumReceiveMessageSize` на хабе SignalR. |
| Размер чанка лога | `MaxLogChunkBytes` | `16 КиБ` | Максимальный размер одного `RunLogEvent.Text`. |
| Ожидание ввода / auth | (отдельная настройка задачи) | по умолчанию `30 мин` | В состояниях `WaitingForAuth` / `WaitingForInput` раннер **продолжает** слать heartbeat, поэтому zombie-таймаут (`90 с`) не срабатывает, пока под жив. |

---

## Последствия

- `src/Shared/Protocol` становится единым источником истины для контрактов, констант и JSON-настроек `ControlPlane` и `PodRunner` без тяжёлых внешних зависимостей.
- Обязательная проверка `token.sub`/`token.pod` и гигиена `AuthCodeCommand.Code` закрывают ключевые векторы подмены и утечки секретов.
- `EventAck.RejectCode` + `CommandAck` + строгая обработка `SequenceGap`/`SequenceConflict` гарантируют предсказуемое восстановление при обрывах связи без потери команд и без бесконечных блокировок.
- Структурированный `AgentMessageEvent` отделяет ответы агента в чате от технических логов `RunLogEvent`.
