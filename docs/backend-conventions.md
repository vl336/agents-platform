# Конвенции бэкенд-разработки (`agents-platform`)

Компактный практический гайд по разработке C#-проектов в решении `AgentsPlatform.sln` (`.NET 10`, ASP.NET Core, EF Core + PostgreSQL, .NET Aspire, SignalR).

> Архитектурные решения зафиксированы в [ADR-001](adr/ADR-001-platform-architecture.md) и [ADR-002](adr/ADR-002-cp-runner-protocol.md). Этот документ описывает именно правила организации кода.

---

## 1. Структура кода (`ControlPlane`, `PodRunner`, `Shared`)

### Общие правила C#
- Target framework: `net10.0`, включены `<Nullable>enable</Nullable>` и `<ImplicitUsings>enable</ImplicitUsings>`.
- Используем **file-scoped namespaces** и **primary constructors** для DI-зависимостей и классов инфраструктуры (`sealed class ...(...)`).
- Реализации внутренних сервисов, репозиториев и Unit of Work для нового кода по умолчанию помечаем `internal sealed`, наружу выставляем интерфейсы (уже существующие `AgentTaskRepository` и `AgentTaskConfiguration` пока остаются `public class`, `UnitOfWorkFactory` — `public abstract class`).
- Во все новые публичные/интерфейсные асинхронные методы I/O и работы с БД прокидываем `CancellationToken cancellationToken = default` (в существующем `IUnitOfWorkFactory` используется имя `ct`).
- Контракты между сервисами (команды, события, константы и enum протокола `Control Plane ↔ Pod Runner`) живут **только** в `src/Shared/Protocol/`. Не дублируем DTO в `ControlPlane` и `PodRunner`.

### Структура `src/ControlPlane/`
```text
src/ControlPlane/
├── Data/
│   ├── Configurations/          # IEntityTypeConfiguration<T> (одна сущность = один файл)
│   ├── Entities/                # Доменные сущности EF Core и их enum-ы
│   ├── Migrations/              # Миграции EF Core (создаются командой dotnet ef)
│   ├── Repositories/            # I<Entity>Repository + <Entity>Repository
│   ├── UnitOfWork/              # IControlPlaneUnitOfWork, Factory и базовые контракты
│   ├── ControlPlaneDbContext.cs
│   └── ControlPlaneDataExtensions.cs
├── Extensions/                  # ServiceDefaultsExtensions (OTel, health checks, resilience)
├── Hubs/                        # SignalR-хабы (см. ADR-002)
├── Services/                    # Оркестрация задач, K8s-клиент, токены раннера, фоновые воркеры
├── Endpoints/                   # Minimal API эндпоинты (группируются по доменам)
├── Program.cs
├── appsettings.json
├── appsettings.Development.json
└── Dockerfile
```

- **Minimal API** вместо контроллеров для HTTP-эндпоинтов. Регистрируем через методы-расширения (`app.MapTaskEndpoints()` и т.п.), не раздувая `Program.cs`.
- **DI-регистрация** группируется в `Add*`-расширениях (`AddServiceDefaults()`, `AddControlPlaneDatabase()`).

### Структура `src/PodRunner/`
```text
src/PodRunner/
├── Client/                      # SignalR-клиент к Control Plane, реконнект, дедупликация
├── Harness/                     # Абстракция IAgentHarness + реализации (Stub, Agy и др.)
├── Security/                    # Egress Guard и фильтрация/проверка окружения
├── Services/                    # Жизненный цикл запуска, heartbeat, буферизация событий
├── Program.cs
└── Dockerfile
```

- `PodRunner` **не** ссылается на `ControlPlane` и не обращается к БД напрямую — только через `Shared` и протокол SignalR ([ADR-002](adr/ADR-002-cp-runner-protocol.md)).
- При запуске дочерних процессов (харнесс, shell-команды) передаём **явный allowlist** переменных окружения — не прокидываем `RUNNER_AUTH_TOKEN` и внутренние секреты раннера.
- Значение `AuthCodeCommand.Code` никогда не логируем и не сохраняем на диск.
- Потоковые логи (`RunLogEvent.Text`) режем на чанки не больше 16 КиБ (`ProtocolConstants.MaxLogChunkBytes`).

---

## 2. `UnitOfWork`, репозитории и транзакции

В проекте используются два способа работы с `IControlPlaneUnitOfWork`:

### 1. Scoped `IControlPlaneUnitOfWork` — для HTTP-запросов и обработчиков хаба
Инжектится через конструктор (время жизни `Scoped`, привязано к текущему запросу):
- Для **простого чтения** — напрямую через репозиторий (read-only запросы внутри репозиториев помечаем `.AsNoTracking()`, как в `AgentTaskRepository.GetByStatusAsync`).
- Для **одиночной записи** — изменяем сущности через репозиторий и один раз вызываем `await uow.SaveChangesAsync(ct)`.
- Для **атомарных операций** (несколько таблиц или read-modify-write) — используем `ExecuteInTransactionAsync`:
  ```csharp
  await uow.ExecuteInTransactionAsync(async () =>
  {
      var task = await uow.AgentTasks.GetByIdAsync(taskId, ct);
      // проверка инвариантов и обновление статуса
      return task;
  }, ct);
  ```
  `ExecuteInTransactionAsync` автоматически оборачивает работу в `CreateExecutionStrategy()`, открывает транзакцию, вызывает `SaveChangesAsync(ct)` и делает `CommitAsync` / `RollbackAsync`.
  - В `ControlPlaneDataExtensions.AddControlPlaneDatabase` по умолчанию `disableRetry: false` (включена retry-стратегия Npgsql), поэтому **нельзя** вызывать `BeginTransactionAsync` вручную вне `ExecuteInTransactionAsync` / `UnitOfWorkFactory`.
  - У `IControlPlaneUnitOfWork` есть только generic-перегрузка `Task<T> ExecuteInTransactionAsync<T>(...)` (без non-generic `Task`, в отличие от `IUnitOfWorkFactory`).
  - Вызывать `uow.SaveChangesAsync()` внутри `ExecuteInTransactionAsync` / `ExecuteAsync` не нужно, если только вам не требуется сгенерированное БД значение в середине транзакции.
  - Лямбда внутри `ExecuteInTransactionAsync` должна быть идемпотентной/безопасной к повтору. Важный нюанс текущей реализации: при retry в `ControlPlaneUnitOfWork` операция выполняется на том же `DbContext` без `ChangeTracker.Clear()`, а в `catch` обеих реализаций (`ControlPlaneUnitOfWork` и `UnitOfWorkFactory`) вызывается `RollbackAsync(ct)` с тем же токеном отмены — это стоит учесть (и при необходимости поправить отдельным фиксом перед активным использованием retry).

### 2. Singleton `IUnitOfWorkFactory<IControlPlaneUnitOfWork>` — для фоновых сервисов (`BackgroundService`)
Фоновые воркеры и обработчики очередей не имеют HTTP-скоупа — в них инжектим `IUnitOfWorkFactory<IControlPlaneUnitOfWork>` (зарегистрирована как `Singleton` поверх `IDbContextFactory<ControlPlaneDbContext>`):
```csharp
await uowFactory.ExecuteAsync(async uow =>
{
    var pending = await uow.AgentTasks.GetByStatusAsync(AgentTaskStatus.Pending, take: 10, ct);
    // атомарный захват задач
}, ct);
```
Каждый вызов создаёт изолированный `DbContext` и транзакцию, выполняет операцию в рамках execution strategy, сохраняет и коммитит изменения, затем освобождает контекст.

### Правила репозиториев
- **Никаких** `SaveChangesAsync` внутри методов репозитория — коммитом всегда управляет `UnitOfWork` или `UnitOfWorkFactory`.
- Методы, возвращающие сущности для дальнейшего изменения (`GetByIdAsync`), не используют `AsNoTracking()`. Методы для списков/ответов API — используют `AsNoTracking()` и детерминированную сортировку (например, `OrderByDescending(t => t.CreatedAt).ThenBy(t => t.Id)`).
- В методах с параметром `take` валидируем диапазон (`if (take < 1) throw new ArgumentOutOfRangeException(nameof(take));`).
- При добавлении новой сущности:
  1. Добавить класс в `Data/Entities/`.
  2. Добавить `IEntityTypeConfiguration<T>` в `Data/Configurations/` (явные `HasMaxLength`, `IsRequired`, индексы, `HasConversion<string>()` для enum-ов, `HasDefaultValueSql("now()")` для временных меток).
  3. Зарегистрировать `DbSet<T>` и `ApplyConfiguration(...)` в `ControlPlaneDbContext`.
  4. Добавить репозиторий в `Data/Repositories/` и свойство в `IControlPlaneUnitOfWork` / `ControlPlaneUnitOfWork`.

---

## 3. Миграции EF Core

- Все изменения схемы БД фиксируются через **миграции EF Core** в `src/ControlPlane/Data/Migrations/`. `EnsureCreated()` в продакшене и в `ControlPlane` не используется (кроме одноразовых изолированных тестов, если нужно).
- Имена миграций — в PascalCase по смыслу изменения, например: `InitialAgentTasks`, `AddTaskEventsTable`.
- Enum-ы храним в PostgreSQL как строки (`HasConversion<string>()` + `HasMaxLength(...)`), чтобы добавление или переупорядочивание значений в C# не ломало существующие данные.
- Перед созданием первой миграции нужно установить CLI-инструмент и design-time пакет (сейчас `Microsoft.EntityFrameworkCore.Design` в `ControlPlane.csproj` ещё не добавлен, а в `appsettings*.json` нет `ConnectionStrings` и нет `IDesignTimeDbContextFactory<ControlPlaneDbContext>`):
  ```powershell
  dotnet tool install --global dotnet-ef
  dotnet add src/ControlPlane/ControlPlane.csproj package Microsoft.EntityFrameworkCore.Design
  ```
  (в `.csproj` для `Microsoft.EntityFrameworkCore.Design` оставляем `PrivateAssets="all"`).
- Команды выполняем из корня репозитория (путь к проекту `ControlPlane`):
  ```powershell
  # Создать новую миграцию
  dotnet ef migrations add <MigrationName> --project src/ControlPlane --output-dir Data/Migrations

  # Применить миграции локально к базе (передаём connection string явно или через IDesignTimeDbContextFactory)
  dotnet ef database update --project src/ControlPlane --connection "Host=localhost;Database=agents_platform;Username=postgres;Password=..."

  # Удалить последнюю неприменённую миграцию
  dotnet ef migrations remove --project src/ControlPlane
  ```
- Если меняем модель — миграция идёт **в том же PR**, что и изменение сущности/конфигурации. Ручная правка уже влитых в `master` миграций запрещена; любые исправления делаются новой миграцией.
- В Kubernetes миграции применяются контролируемо (init-контейнер / отдельный Job перед обновлением `ControlPlane`), а не «кто первый стартовал из нескольких реплик».

---

## 4. Локальный режим (Aspire) vs Kubernetes

Код сервисов должен быть одинаковым и не содержать жёстко зашитых адресов/кредов — отличия задаются только конфигурацией и окружением.

| Аспект | Локально (`AppHost` / Aspire) | Кластер (Minikube / `k3s` / prod) |
|---|---|---|
| **Оркестрация** | `dotnet run --project src/AppHost` поднимает PostgreSQL (с data volume) и `ControlPlane` | Манифесты в `infra/base/` + оверлеи в `infra/clusters/<env>/` |
| **Строка подключения БД** | Передаётся Aspire через `WithReference(db)` по имени `"agents-platform"` | Переменная окружения `ConnectionStrings__agents-platform` из Kubernetes `Secret` |
| **Телеметрия (OTel)** | Aspire автоматически задаёт `OTEL_EXPORTER_OTLP_ENDPOINT`, логи/трейсы/метрики видны в дашборде | Задаётся `OTEL_EXPORTER_OTLP_ENDPOINT` в манифестах (при отсутствии экспортёр просто не подключается) |
| **Health checks** | `MapDefaultEndpoints()` сейчас мапит `/health` и `/alive` в `Development` | В K8s `readinessProbe` -> `/health`, `livenessProbe` -> `/alive` (перед деплоем эндпоинты должны быть доступны вне `Development`). Внешние зависимости (например, PostgreSQL) **не** помечаем тегом `"live"`, иначе `/alive` начнёт перезапускать под при проблемах с БД. |
| **Секреты** | `dotnet user-secrets` (в `AppHost.csproj` уже задан `<UserSecretsId>`, для `ControlPlane` нужно выполнить `dotnet user-secrets init`) или незакоммиченные env-переменные окружения/IDE. **Не** класть секреты в `launchSettings.json` — он отслеживается в Git. | Только Kubernetes `Secret` вне Git (никаких секретов в `appsettings.json` и манифестах) |
| **Discovery / сеть** | Aspire Service Discovery | K8s Service DNS + Cilium NetworkPolicy. В `ControlPlane/Program.cs` вызов `UseHttpsRedirection()` стоит включать только при наличии TLS, чтобы не ломать внутренний HTTP-трафик кластера (probes, SignalR `/hubs/runner`). |

Правило: при добавлении новой внешней зависимости (БД, брокер, внешнее API) сразу подключаем её через `IConfiguration` / `IOptions<T>` с валидацией при старте (`ValidateOnStart()`), и описываем в `src/AppHost/Program.cs` для локального запуска.

---

## 5. Тестирование (`UnitTests` и `IntegrationTests`)

Оба проекта используют **xUnit** (`net10.0`, `<Using Include="Xunit" />`).

### `src/UnitTests/`
- Тестируем чистую логику без сети, Docker, PostgreSQL и файловой системы (или с лёгкими in-memory/temp заглушками):
  - валидацию контрактов и переходов конечного автомата протокола (`ADR-002`);
  - дедупликацию событий, генерацию и проверку токенов раннера;
  - логику сервисов через подмену интерфейсов (`IControlPlaneUnitOfWork`, `IAgentHarness`, и т.п.).
- Тесты должны быть быстрыми (миллисекунды на тест) и детерминированными — без `Task.Delay` и зависимости от текущего времени (`TimeProvider` вместо `DateTimeOffset.UtcNow` в тестируемой логике).

### `src/IntegrationTests/`
- Тестируем взаимодействие с реальной инфраструктурой:
  - `ControlPlaneDbContext`, миграции, `AgentTaskRepository`, транзакции и retry-стратегию `UnitOfWorkFactory` поверх реального PostgreSQL;
  - HTTP-эндпоинты и SignalR-хаб `ControlPlane ↔ PodRunner` с `Stub`-харнессом;
  - сборку/старт приложения через Aspire Testing / Testcontainers (когда будут добавлены соответствующие пакеты).
- Каждый интеграционный тест должен быть изолированным: своя БД/транзакция или очистка данных после себя, без зависимости от порядка запуска.

### Общие правила именования и запуска
- Структура папок в тестовых проектах зеркалит структуру тестируемого проекта (например, `ControlPlane/Data/AgentTaskRepositoryTests.cs`, `Shared/Protocol/...`).
- Именование тестовых методов: `<Method>_<Scenario>_<ExpectedResult>` (или понятное предложение в стиле проекта).
- Внутри теста придерживаемся структуры **Arrange / Act / Assert**.
- Перед открытием PR проверяем:
  ```powershell
  dotnet build AgentsPlatform.sln
  dotnet test src/UnitTests/UnitTests.csproj
  dotnet test src/IntegrationTests/IntegrationTests.csproj
  ```
  (`IntegrationTests` обязателен, если изменения затрагивают БД, API, SignalR или конфигурацию Aspire).
