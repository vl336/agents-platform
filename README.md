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
- Docker Desktop (WSL2 backend) **или** Hyper-V (один из целевых драйверов Minikube)
- `minikube`
- `kubectl` (с поддержкой Kustomize)
- `cilium` CLI

### 1. Запуск Minikube без встроенного CNI

Используем `--network-plugin=cni --cni=false` вместо встроенного `--cni=cilium`, чтобы гарантированно установить нужную версию Cilium с рабочей фильтрацией `CiliumNetworkPolicy`.

Для **Docker Desktop + WSL2** (рекомендуется):

```powershell
minikube start --driver=docker --network-plugin=cni --cni=false --cpus=4 --memory=6144
```

Для **Hyper-V**:

```powershell
minikube start --driver=hyperv --network-plugin=cni --cni=false --cpus=4 --memory=6144
```

### 2. Установка Cilium (зафиксированная версия)

```powershell
cilium install --version 1.20.6
cilium status --wait
```

### 3. Применение базовых манифестов (3 неймспейса)

```powershell
kubectl apply -k infra/clusters/minikube
kubectl get namespaces -l app.kubernetes.io/part-of=agents-platform
```

Ожидаемые неймспейсы: `platform-control`, `proxy-system`, `agent-sandboxes`.

Проверить рендер Kustomize локально (без подключения к кластеру):

```powershell
kubectl kustomize infra/clusters/minikube
```

### 4. Проверка, что `CiliumNetworkPolicy` реально работает

Временный smoke-test (после проверки удалить тестовые поды и политику):

```powershell
kubectl run cnp-server -n agent-sandboxes --image=busybox:1.36 --port=8080 --command -- httpd -f -p 8080
kubectl run cnp-client -n agent-sandboxes --image=busybox:1.36 --command -- sleep 3600
kubectl wait -n agent-sandboxes --for=condition=Ready pod/cnp-server pod/cnp-client --timeout=60s

$serverIp = kubectl get pod cnp-server -n agent-sandboxes -o jsonpath='{.status.podIP}'

# До политики запрос проходит
kubectl exec -n agent-sandboxes cnp-client -- wget -qO- --timeout=3 "http://${serverIp}:8080" 2>&1

# Применяем запрещающую ingress-политику на cnp-server
@"
apiVersion: cilium.io/v2
kind: CiliumNetworkPolicy
metadata:
  name: deny-cnp-server-test
  namespace: agent-sandboxes
spec:
  endpointSelector:
    matchLabels:
      run: cnp-server
  ingress:
    - fromEntities: []
"@ | kubectl apply -f -

# После политики запрос должен завершиться по таймауту (заблокирован Cilium)
kubectl exec -n agent-sandboxes cnp-client -- wget -qO- --timeout=3 "http://${serverIp}:8080" 2>&1

# Очистка
kubectl delete cnp deny-cnp-server-test -n agent-sandboxes
kubectl delete pod cnp-server cnp-client -n agent-sandboxes
```
