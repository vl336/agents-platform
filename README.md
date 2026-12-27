# agents-platform

Self-hosted платформа для автономной работы AI-агентов. Архитектура описана в [ADR-001](docs/adr/ADR-001-platform-architecture.md).

## Локальный запуск через Aspire

Требования:
- .NET SDK 10.0
- Docker (запущенный демон)

Запуск всей локальной инфраструктуры (PostgreSQL + `ControlPlane` + Aspire Dashboard):

```bash
dotnet run --project src/AppHost
```

После запуска откроется Aspire Dashboard со статусом ресурсов, логами, трейсами и метриками.
Health checks `ControlPlane`:
- `/health` — общая проверка готовности (включая PostgreSQL)
- `/alive` — проверка живости процесса

## Сборка

```bash
dotnet build AgentsPlatform.sln
```
