# `PodRunner` Base Sandbox Image

Базовый контейнерный образ песочницы для подов агентов (`T2.4`). Используется напрямую для прогонов с `MockAgentHarness` и как базовый слой для производных образов конкретных харнессов (`Dockerfile.agy` и др.).

## Контракт образа

- **Runtime:** `.NET 10` (`mcr.microsoft.com/dotnet/runtime:10.0-noble`), `git`, `gh`, `ca-certificates`.
- **Пользователь:** непривилегированный `agent` с фиксированными `UID=10001`, `GID=10001` (`USER 10001:10001` для совместимости с Kubernetes `runAsNonRoot: true` и `securityContext.fsGroup: 10001`).
- **Бинарник:** `/app/PodRunner.dll` (read-only для пользователя `agent`, владелец `root:root`).
- **Рабочая директория (PVC mount):** `/workspace` (`WORKSPACE_DIR=/workspace`, права `0775`, настроено `git config --system safe.directory /workspace` для PVC с `fsGroup`).
- **Безопасность:** `DOTNET_EnableDiagnostics=0` (без IPC-сокета в `/tmp`).
- **Для Kubernetes (`readOnlyRootFilesystem: true`):** монтируйте `emptyDir` на `/tmp` и `/home/agent` (для конфигов/кэша `git`/`gh`/харнесса), а PVC — на `/workspace`.
- **Для производных образов (`Dockerfile.agy` и др.):** перед установкой системных пакетов переключитесь на `USER 0`, а в конце обязательно верните `USER 10001:10001`.

## Сборка и загрузка в Minikube

Из корня репозитория:

```powershell
docker build -f src/PodRunner/Dockerfile -t agents-platform/pod-runner-base:local .
minikube -p agents-platform image load agents-platform/pod-runner-base:local
```

## Быстрая проверка локально

```powershell
docker run --rm --read-only --entrypoint sh agents-platform/pod-runner-base:local -c "id && git --version && gh --version && dotnet --list-runtimes"
```
