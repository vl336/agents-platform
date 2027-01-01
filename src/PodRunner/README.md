# `PodRunner` Base Sandbox Image

Базовый контейнерный образ песочницы для подов агентов (`T2.4`). Используется напрямую для прогонов с `MockAgentHarness` и как базовый слой для производных образов конкретных харнессов (`Dockerfile.agy` и др.).

## Контракт образа

- **Runtime:** `.NET 10` (`mcr.microsoft.com/dotnet/runtime:10.0-noble`), `git`, `gh`, `ca-certificates`.
- **Пользователь:** непривилегированный `agent` с фиксированными `UID=10001`, `GID=10001` (`USER 10001:10001` для совместимости с Kubernetes `runAsNonRoot: true` и `securityContext.fsGroup: 10001`).
- **Бинарник:** `/app/PodRunner.dll` (read-only для пользователя `agent`, владелец `root:root`).
- **Рабочая директория (PVC mount):** `/workspace` (`WORKSPACE_DIR=/workspace`, права `0775`, настроено `git config --system safe.directory /workspace` для PVC с `fsGroup`).
- **Безопасность:** `DOTNET_EnableDiagnostics=0` (без IPC-сокета в `/tmp`).
- **Для Kubernetes (`readOnlyRootFilesystem: true`):** монтируйте `emptyDir` на `/tmp`, а per-task PVC — с `subPath: workspace` на `/workspace` и `subPath: home` на `/home/agent` (для сохранения состояния харнесса, OAuth-сессии и кэша между перезапусками пода).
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

---

## Производный образ с харнессом `agy` (`Dockerfile.agy`, `T4.1`)

- **Базовый слой:** `ARG BASE_IMAGE=agents-platform/pod-runner-base:local` (glibc-based Ubuntu Noble, `.NET 10`, `git`, `gh`, `ca-certificates`, `UID/GID 10001`).
- **Установка `agy`:** воспроизводимая загрузка зафиксированного релиза (`ARG AGY_VERSION=1.6.4`, `AGY_BUILD_ID`, `AGY_SHA512_AMD64`/`AGY_SHA512_ARM64` из официальных release manifests для `linux_amd64` / `linux_arm64`) напрямую из `https://storage.googleapis.com/antigravity-public/antigravity-cli/...` с проверкой `sha512sum -c` (без запуска удалённого bash-скрипта от `root`) и установкой в `/usr/local/bin/agy` (`0:0`, `0755`). Временный `curl` удаляется после установки.
- **Системные зависимости `agy`:** glibc-based Linux (`amd64`/`arm64`, Alpine/musl не поддерживается) и `ca-certificates` (инструменты рабочего процесса `git` и `gh` наследуются из `pod-runner-base`).
- **Отключение автообновлений:** задано `ENV AGY_CLI_DISABLE_AUTO_UPDATE=true` для совместимости с `readOnlyRootFilesystem: true` и ограниченным `emptyDir` `/home/agent`.

### Сборка, проверка и загрузка в Minikube

```powershell
docker build -f src/PodRunner/Dockerfile -t agents-platform/pod-runner-base:local .
docker build -f src/PodRunner/Dockerfile.agy -t agents-platform/pod-runner-agy:local .
docker run --rm --read-only --tmpfs /tmp --tmpfs /home/agent:uid=10001,gid=10001 --entrypoint sh agents-platform/pod-runner-agy:local -c "id && agy --version"
minikube -p agents-platform image load agents-platform/pod-runner-agy:local
```
