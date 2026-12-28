# GitOps через FluxCD и финальный e2e-прогон (T6.2)

`agents-platform` переводится на декларативную доставку манифестов из Git через **FluxCD v2** (`source-controller` + `kustomize-controller`).

---

## 1. Подключение FluxCD на кластере (`vagrant-k3s` или `minikube`)

Предварительно убедитесь, что:
1. Кластер поднят (`vagrant up`, затем `$env:KUBECONFIG = (Resolve-Path .vagrant\kubeconfig).Path` для контекста `vagrant-k3s`, либо Minikube `agents-platform`).
2. Базовые неймспейсы созданы (`kubectl --context vagrant-k3s apply -k infra/base/namespaces`), иначе `bootstrap-secrets.ps1` завершится с ошибкой.
3. Образы загружены (`.\scripts\load-images-k3s.ps1 -Build -IncludePostgres`).
4. Секреты созданы (`.\scripts\bootstrap-secrets.ps1 -KubeContext vagrant-k3s`).

Запуск FluxCD и подключение синка `infra/clusters/vagrant-k3s/`:

```powershell
# Публичный репозиторий (HTTPS):
.\scripts\bootstrap-flux.ps1 -KubeContext vagrant-k3s -ClusterOverlay vagrant-k3s

# Приватный репозиторий (HTTPS PAT через файл или $env:FLUX_GIT_TOKEN — никогда не в аргументах CLI):
.\scripts\bootstrap-flux.ps1 -KubeContext vagrant-k3s -ClusterOverlay vagrant-k3s -GitTokenFile "C:\path\to\github-pat.txt"

# Приватный репозиторий (SSH deploy key + known_hosts):
.\scripts\bootstrap-flux.ps1 -KubeContext vagrant-k3s -ClusterOverlay vagrant-k3s -DeployKeyPath "C:\path\to\deploy_key" -KnownHostsPath "C:\path\to\known_hosts"
```

> При передаче `-GitTokenFile` / `$env:FLUX_GIT_TOKEN` или `-DeployKeyPath` скрипт автоматически создаёт `Secret/flux-git-auth` (через временный файл, очищаемый в `finally`) и патчит `GitRepository/agents-platform` (`spec.secretRef.name=flux-git-auth` и `ssh://...` URL для SSH). Для постоянного хранения в Git раскомментируйте `secretRef` в `infra/clusters/<overlay>/flux-system/gitrepository.yaml`.

---

## 2. Проверка автоматического синка при изменении манифеста в `infra/`

1. Внесите изменение в любой манифест в `infra/` (например, аннотацию или переменную в `infra/clusters/vagrant-k3s/patches/control-plane-env.yaml`) и запушьте в `master`.
2. Через `<= 2 мин` FluxCD подхватит новый коммит и применит изменения без ручного `kubectl apply`:
   ```powershell
   kubectl --context vagrant-k3s -n flux-system get gitrepositories,kustomizations
   ```

---

## 3. Финальный e2e-прогон

```powershell
.\scripts\verify-e2e.ps1 -KubeContext vagrant-k3s -VerifyFlux -HarnessType mock
```

Скрипт проверяет:
- готовность нод, `sing-box`, `postgres`, `control-plane`;
- наличие `CiliumNetworkPolicy` в `agent-sandboxes`;
- статус `Ready=True` у `GitRepository/agents-platform` и `Kustomization/agents-platform`;
- сквозной цикл: **Run 1 → PVC + Pod 1 → cleanup Pod 1 (PVC остаётся) → повторное сообщение → Pod 2 на том же PVC**.
