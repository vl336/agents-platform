# `ControlPlane` (`platform-control`)

Манифесты сервиса оркестрации и SignalR-хаба `ControlPlane` (`T3.4`).

- **Namespace:** `platform-control`
- **Service:** `control-plane.platform-control.svc.cluster.local:8080` (`ClusterIP`, внутренний доступ + `kubectl port-forward`)
- **Метка пода:** `app.kubernetes.io/name: control-plane`, порт `8080/TCP` (синхронизировано с `infra/base/network-policies/agent-sandboxes-base.yaml`)
- **ServiceAccount:** `control-plane` (RBAC права строго в `agent-sandboxes`)
- **Миграции:** `initContainer` `migrate` (`--migrate-only`, под `pg_advisory_lock`)
- **Безопасность:** `Pod Security: restricted` (`UID/GID 10002`, `readOnlyRootFilesystem: true`, `emptyDir` для `/tmp`).

## Сборка, загрузка и деплой в Minikube

```powershell
docker build -f src/ControlPlane/Dockerfile -t agents-platform/control-plane:local .
minikube -p agents-platform image load agents-platform/control-plane:local
kubectl --context agents-platform apply -k infra/base/apps/control-plane
kubectl --context agents-platform -n platform-control rollout status deployment/control-plane --timeout=120s
```

## Доступ к тестовому HTTP API (только через port-forward)

```powershell
kubectl --context agents-platform -n platform-control port-forward svc/control-plane 8080:8080
```
