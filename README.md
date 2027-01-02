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

## Локальный Kubernetes (Minikube + Cilium)

### Требования
- Docker Desktop (WSL2 backend, запущен) **или** Hyper-V (для `--driver=hyperv` запускайте PowerShell от имени администратора)
- `minikube`
- `kubectl` (с поддержкой Kustomize)
- `cilium` CLI (на Windows можно поставить через `winget install --id Cilium.CiliumCLI`, `scoop install cilium` или скачать с GitHub Releases)

### 1. Запуск Minikube без встроенного CNI

Используем `--network-plugin=cni --cni=false` вместо встроенного `--cni=cilium`, чтобы гарантированно установить нужную версию Cilium с рабочей фильтрацией `CiliumNetworkPolicy`.

Для **Docker Desktop + WSL2** (рекомендуется; указываем `--container-runtime=docker`, так как с дефолтным `containerd` в Minikube 1.39+ `--cni=false` завершается с ошибкой `MK_USAGE`):

```powershell
minikube start --profile agents-platform --driver=docker --container-runtime=docker --network-plugin=cni --cni=false --cpus=4 --memory=6144
```

Для **Hyper-V**:

```powershell
minikube start --profile agents-platform --driver=hyperv --container-runtime=docker --network-plugin=cni --cni=false --cpus=4 --memory=6144
```

### 2. Установка Cilium (зафиксированная версия)

```powershell
cilium install --version 1.20.6
cilium status --wait
```

### 3. Применение базовых манифестов (неймспейсы, `sing-box` и `CiliumNetworkPolicy`)

```powershell
kubectl --context agents-platform apply -k infra/clusters/minikube
kubectl --context agents-platform get namespaces -l app.kubernetes.io/part-of=agents-platform
```

Ожидаемые неймспейсы: `platform-control`, `proxy-system`, `agent-sandboxes`.

> Под `sing-box` в `proxy-system` монтирует Secret `sing-box-config` и перейдёт в `Running` после выполнения шага 5 (загрузки секретов).

Проверить рендер Kustomize локально (без подключения к кластеру):

```powershell
kubectl kustomize infra/clusters/minikube
```

### 4. Проверка, что `CiliumNetworkPolicy` реально работает

Временный smoke-test в неймспейсе `default`, где ещё не действуют политики `agent-sandboxes` (после проверки удалить тестовые поды и политику):

```powershell
kubectl --context agents-platform run cnp-server -n default --image=busybox:1.36 --port=8080 --command -- sh -c "echo ok > index.html && exec httpd -f -p 8080"
kubectl --context agents-platform run cnp-client -n default --image=busybox:1.36 --command -- sleep 3600
kubectl --context agents-platform wait -n default --for=condition=Ready pod/cnp-server pod/cnp-client --timeout=60s

$serverIp = kubectl --context agents-platform get pod cnp-server -n default -o jsonpath='{.status.podIP}'
if (-not $serverIp) { throw "Failed to get cnp-server pod IP" }

# До политики запрос проходит (выводит "ok", exit code 0)
kubectl --context agents-platform exec -n default cnp-client -- wget -qO- --timeout=3 "http://${serverIp}:8080" 2>&1
"Before policy exit code: $LASTEXITCODE"

# Применяем запрещающую ingress-политику на cnp-server (default-deny в Cilium)
@"
apiVersion: cilium.io/v2
kind: CiliumNetworkPolicy
metadata:
  name: deny-cnp-server-test
  namespace: default
spec:
  endpointSelector:
    matchLabels:
      run: cnp-server
  enableDefaultDeny:
    ingress: true
  ingress:
    - {}
"@ | kubectl --context agents-platform apply -f -

# Даём Cilium время применить eBPF-правила
Start-Sleep -Seconds 2

# После политики запрос должен завершиться по таймауту (exit code != 0)
kubectl --context agents-platform exec -n default cnp-client -- wget -qO- --timeout=3 "http://${serverIp}:8080" 2>&1
"After policy exit code: $LASTEXITCODE"

# Очистка
kubectl --context agents-platform delete cnp deny-cnp-server-test -n default --ignore-not-found
kubectl --context agents-platform delete pod cnp-server cnp-client -n default --ignore-not-found
```

### 5. Загрузка секретов в кластер (вне Git)

Требуется **PowerShell 5.1 или 7+**. Реальные секреты никогда не коммитятся в репозиторий (заблокированы в `.gitignore`: `.env`, `sing-box.config.json`, `proxy.config.json`, `*.secret.*`).

1. Скопируйте шаблоны и заполните реальные значения (для `RUNNER_TOKEN_SIGNING_KEY` используйте случайный ключ ≥ 32 байт):
   ```powershell
   Copy-Item .env.example .env
   Copy-Item sing-box.config.example.json sing-box.config.json
   Copy-Item proxy.config.example.json proxy.config.json

   # Генерация ключа подписи токенов (пример для PowerShell 5.1 / 7+)
   $bytes = New-Object byte[] 32
   $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
   $rng.GetBytes($bytes)
   $rng.Dispose()
   [Convert]::ToBase64String($bytes)
   ```
   В `sing-box.config.json` используйте схему `sing-box 1.12+` (IP-адрес в `proxy-out.server` или отдельный bootstrap DNS, чтобы избежать DNS-цикла при старте). В `proxy.config.json` укажите порт (совпадающий с `sing-box.config.json`, `infra/base/proxy/*` и `infra/base/network-policies/agent-sandboxes-base.yaml` — по умолчанию `10801`) и ожидаемый внешний IP/CIDR (`ExpectedExitIp` / `ExpectedExitCidr`) для `EgressGuard`.
2. Загрузите (или обновите) Kubernetes Secrets идемпотентным скриптом (явно укажите контекст, чтобы не задеть другой кластер):
   ```powershell
   .\scripts\bootstrap-secrets.ps1 -KubeContext agents-platform
   ```
   Скрипт использует server-side apply (без дублирования секретов в `last-applied-configuration`) и создаёт/обновляет:
   - `platform-control-secrets` в `platform-control` (ключи из `.env`);
   - `control-plane-proxy-config` в `platform-control` (ключ `proxy.json` из `proxy.config.json`);
   - `sing-box-config` в `proxy-system` (ключ `config.json` из `sing-box.config.json`).

   Повторный запуск безопасен и обновляет значения существующих секретов. Значения секретов в консоль не выводятся. Безопасная проверка без вывода значений:
   ```powershell
   kubectl --context agents-platform get secret platform-control-secrets -n platform-control
   kubectl --context agents-platform get secret control-plane-proxy-config -n platform-control
   kubectl --context agents-platform get secret sing-box-config -n proxy-system
   ```

### 6. Проверка прокси-шлюза `sing-box` в `proxy-system`

После загрузки или обновления секретов `sing-box-config` / `control-plane-proxy-config` (шаг 5) перезапустите `Deployment`, чтобы поды сразу подхватили конфиги:

```powershell
kubectl --context agents-platform rollout restart deployment/sing-box -n proxy-system
kubectl --context agents-platform rollout status deployment/sing-box -n proxy-system --timeout=60s
kubectl --context agents-platform get pods,svc -n proxy-system -l app.kubernetes.io/name=sing-box

# После деплоя ControlPlane (или при обновлении proxy.config.json) перезапустите control-plane:
kubectl --context agents-platform rollout restart deployment/control-plane -n platform-control
kubectl --context agents-platform rollout status deployment/control-plane -n platform-control --timeout=60s
```

Проверка выхода в интернет через единый прокси (`:10801`, внешний IP должен совпасть с IP настроенного прокси, а не IP ноды):

```powershell
kubectl --context agents-platform run proxy-check -n agent-sandboxes --rm -i --restart=Never --image=curlimages/curl:8.12.1 -- curl -fsS --max-time 10 -x http://sing-box.proxy-system.svc.cluster.local:10801 https://ifconfig.me
```

Конфигурация `sing-box`, пример цепочек (`detour`) и контракт синхронизации порта с `proxy.config.json` и `CiliumNetworkPolicy` описаны в [`infra/base/proxy/README.md`](infra/base/proxy/README.md).

### 7. Проверка сетевой изоляции песочницы (`agent-sandboxes`)

Базовая политика `CiliumNetworkPolicy` из [`infra/base/network-policies/`](infra/base/network-policies/README.md) применяется вместе с `kubectl --context agents-platform apply -k infra/clusters/minikube`. Проверить применённые политики:

```powershell
kubectl --context agents-platform get cnp -n agent-sandboxes
```

Ожидаемая политика:
- `agent-sandboxes-base` — default-deny ingress/egress для всех подов в `agent-sandboxes`; разрешены только внутрикластерный DNS (`*.svc.cluster.local` через `kube-dns`), `ControlPlane` (`app.kubernetes.io/name: control-plane`, порт `8080/TCP`) в `platform-control` и единый прокси `sing-box` (`app.kubernetes.io/name: sing-box`, порт `10801/TCP`) в `proxy-system`.

Быстрая smoke-проверка из тестового пода в `agent-sandboxes` (прямой интернет, `169.254.169.254`, прямой DNS `8.8.8.8:53` и внешний DNS через `kube-dns` должны блокироваться, а резолв `sing-box.proxy-system.svc.cluster.local` — работать):

```powershell
kubectl --context agents-platform run net-test -n agent-sandboxes --image=curlimages/curl:8.12.1 --command -- sleep 3600
kubectl --context agents-platform run dns-test -n agent-sandboxes --image=busybox:1.36 --command -- sleep 3600
kubectl --context agents-platform wait -n agent-sandboxes --for=condition=Ready pod/net-test pod/dns-test --timeout=60s

# Прямой выход в интернет и metadata -> должны быть заблокированы (exit code != 0)
kubectl --context agents-platform exec -n agent-sandboxes net-test -- curl -fsS --max-time 3 https://ifconfig.me
kubectl --context agents-platform exec -n agent-sandboxes net-test -- curl -fsS --max-time 3 http://169.254.169.254/latest/meta-data/

# Прямой DNS (8.8.8.8) и внешний домен -> блокируются (exit != 0); sing-box -> работает (exit 0)
kubectl --context agents-platform exec -n agent-sandboxes dns-test -- sh -c 'nslookup -timeout=2 example.com 8.8.8.8 >/dev/null 2>&1; echo direct_dns=$?'
kubectl --context agents-platform exec -n agent-sandboxes dns-test -- sh -c 'nslookup -timeout=2 example.com >/dev/null 2>&1; echo external_dns=$?'
kubectl --context agents-platform exec -n agent-sandboxes dns-test -- sh -c 'nslookup -timeout=2 sing-box.proxy-system.svc.cluster.local >/dev/null 2>&1; echo internal_dns=$?'

# Очистка
kubectl --context agents-platform delete pod net-test dns-test -n agent-sandboxes --ignore-not-found
```

## Проброс GitHub-токена в песочницу (`GH_TOKEN`)

Для клонирования приватных репозиториев и работы `gh` CLI внутри пода `ControlPlane` может передавать один общий токен через per-run Kubernetes `Secret` как `GH_TOKEN`:

- Задайте переменную окружения или ключ конфигурации `GITHUB_SANDBOX_TOKEN` (в Kubernetes пробрасывается из секрета `platform-control-secrets`, ключ `GITHUB_SANDBOX_TOKEN`, опционально).
- Если значение задано, токен передаётся как `GH_TOKEN` во все песочницы независимо от `RepositoryUrl` — используйте токен с минимально необходимыми правами.
- Если значение не задано или пустое, `GH_TOKEN` в песочницу не пробрасывается.

Токен не записывается в `.git/config` на PVC — `PodRunner` пробрасывает `GH_TOKEN` в окружение harness (`agy`), чтобы агент сам клонировал репозиторий и работал с GitHub через `gh`.
