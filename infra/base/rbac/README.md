# RBAC для `ControlPlane` (`T3.2`)

Минимально необходимые права для оркестрации подов, PVC и временных секретов запуска **строго внутри namespace `agent-sandboxes`**.

- `ServiceAccount` `control-plane` в `platform-control`.
- `Role` `control-plane-sandbox-manager` в `agent-sandboxes`:
  - `pods`: `get`, `list`, `create`, `delete`
  - `persistentvolumeclaims`: `get`, `list`, `create`, `delete`
  - `secrets`: `create`, `delete` (без `get`/`list`/`watch`, чтобы исключить чтение чужих секретов)
- `RoleBinding` `control-plane-sandbox-manager` в `agent-sandboxes`.

Нет доступа к `platform-control`, `proxy-system`, `kube-system`, `default`, `pods/exec` и кластерным ресурсам.

## Применение и проверка в Minikube

```powershell
kubectl --context agents-platform apply -k infra/base/rbac

# Разрешено в agent-sandboxes:
kubectl --context agents-platform auth can-i --as=system:serviceaccount:platform-control:control-plane create pods -n agent-sandboxes
kubectl --context agents-platform auth can-i --as=system:serviceaccount:platform-control:control-plane create pvc -n agent-sandboxes
kubectl --context agents-platform auth can-i --as=system:serviceaccount:platform-control:control-plane create secrets -n agent-sandboxes
kubectl --context agents-platform auth can-i --as=system:serviceaccount:platform-control:control-plane delete secrets -n agent-sandboxes

# Запрещено:
kubectl --context agents-platform auth can-i --as=system:serviceaccount:platform-control:control-plane get secrets -n agent-sandboxes
kubectl --context agents-platform auth can-i --as=system:serviceaccount:platform-control:control-plane create pods -n platform-control
kubectl --context agents-platform auth can-i --as=system:serviceaccount:platform-control:control-plane get secrets -n platform-control
kubectl --context agents-platform auth can-i --as=system:serviceaccount:platform-control:control-plane get secrets -n proxy-system
kubectl --context agents-platform auth can-i --as=system:serviceaccount:platform-control:control-plane create pods --subresource=exec -n agent-sandboxes
```
