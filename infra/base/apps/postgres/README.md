# PostgreSQL (`platform-control`)

Манифесты базы данных `ControlPlane` (`T3.1`).

- **Namespace:** `platform-control`
- **Service:** `postgres.platform-control.svc.cluster.local:5432` (`ClusterIP`)
- **Secret:** `platform-control-secrets` (ключи `POSTGRES_USER`, `POSTGRES_PASSWORD`, `POSTGRES_DB`, создаётся через `scripts/bootstrap-secrets.ps1`)
- **Хранилище:** `volumeClaimTemplates` (`data`, `5Gi`, `PGDATA=/var/lib/postgresql/data/pgdata`)
- **Безопасность:** `Pod Security: restricted` (`runAsNonRoot: true`, `UID/GID 70`, `readOnlyRootFilesystem: true`, `emptyDir` для `/var/run/postgresql` и `/tmp`, `automountServiceAccountToken: false`).

## Применение и проверка в Minikube

```powershell
kubectl --context agents-platform apply -k infra/base/apps/postgres
kubectl --context agents-platform -n platform-control rollout status statefulset/postgres --timeout=120s
kubectl --context agents-platform -n platform-control exec statefulset/postgres -- sh -c 'pg_isready -h 127.0.0.1 -p 5432 -U "$POSTGRES_USER" -d "$POSTGRES_DB"'
```
