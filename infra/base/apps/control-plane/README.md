# `ControlPlane` (`platform-control`)

Манифесты сервиса оркестрации и SignalR-хаба `ControlPlane` (`T3.4`).

- **Namespace:** `platform-control`
- **Service:** `control-plane.platform-control.svc.cluster.local` (`ClusterIP`):
  - Порт **`8080/TCP`** (`http`) — SignalR-хаб `/hubs/runner` и probes `/health`, `/alive` (доступен из `agent-sandboxes` по `agent-sandboxes-base.yaml`; запросы к `/api/*` на порту `8080` отклоняются с `403 Forbidden`).
  - Порт **`8081/TCP`** (`api`) — операторский HTTP API `/api/*` (заблокирован для `agent-sandboxes` политикой Cilium, используется через `kubectl port-forward`).
- **ServiceAccount:** `control-plane` (RBAC права строго в `agent-sandboxes`)
- **Миграции:** `initContainer` `migrate` (`--migrate-only`, под `pg_advisory_lock`)
- **Конфигурация прокси:** монтируется из Kubernetes Secret `control-plane-proxy-config` (ключ `proxy.json` → `/etc/control-plane/proxy/proxy.json`, переменная `PROXY_CONFIG_PATH`). Загружается через `scripts/bootstrap-secrets.ps1` из локального `proxy.config.json` (шаблон `proxy.config.example.json`).
- **Безопасность:** `Pod Security: restricted` (`UID/GID 10002`, `readOnlyRootFilesystem: true`, `emptyDir` для `/tmp`, `strategy: Recreate`).

## Сборка, загрузка и деплой в Minikube

```powershell
docker build -f src/ControlPlane/Dockerfile -t agents-platform/control-plane:local .
minikube -p agents-platform image load agents-platform/control-plane:local
kubectl --context agents-platform apply -k infra/base/apps/control-plane
kubectl --context agents-platform -n platform-control rollout status deployment/control-plane --timeout=120s
```

## Доступ к операторскому HTTP API (только через port-forward на порт 8081)

```powershell
kubectl --context agents-platform -n platform-control port-forward svc/control-plane 8081:8081
```
