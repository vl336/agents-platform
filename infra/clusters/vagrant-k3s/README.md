# Оверлей `vagrant-k3s` (T6.1)

Развёртывание `agents-platform` на локальном кластере **`k3s` + Cilium** в Vagrant поверх общих манифестов `infra/base/` **без единой правки в `infra/base/`**.

---

## 1. Поднятие кластера Vagrant (`k3s` + Cilium)

Требования на хосте: `vagrant`, провайдер (`virtualbox`, `libvirt` или `hyperv`), `docker`, `kubectl`.

```powershell
vagrant up
```

Скрипт `infra/vagrant/provision-k3s-cilium.sh`:
1. Ставит `k3s` (`v1.31.4+k3s1`) с `--flannel-backend=none --disable-network-policy --disable=traefik`.
2. Ставит Cilium CLI (с проверкой SHA-256) и разворачивает Cilium CNI (`ipam.mode=kubernetes`, `bpf.masquerade=true`).
3. Ждёт `cilium status --wait` и `Ready` всех нод.
4. Экспортирует kubeconfig с контекстом `vagrant-k3s` в `.vagrant/kubeconfig` (исключён из Git).

Подключение с хоста:

```powershell
$env:KUBECONFIG = (Resolve-Path .vagrant\kubeconfig).Path
kubectl --context vagrant-k3s get nodes -o wide
vagrant ssh -c "sudo cilium status --wait"
```

---

## 2. Доставка Docker-образов в `k3s`

### Вариант A (рекомендуется для локального стенда): `k3s ctr images import`

```powershell
.\scripts\load-images-k3s.ps1 -Build -IncludePostgres
```

Скрипт собирает `pod-runner-base:local`, `pod-runner-agy:local`, `control-plane:local` и импортирует их напрямую в `containerd` ноды `k3s`.

### Вариант B: локальный Docker Registry / GHCR

При использовании GHCR или локального registry задайте `images:` в оверлее `infra/clusters/vagrant-k3s/kustomization.yaml` (и при необходимости `imagePullSecrets` + `Sandbox__ImagePullPolicy=Always`).

---

## 3. Секреты и применение оверлея `vagrant-k3s`

```powershell
# 1. Сначала создаём неймспейсы (или применяем секреты после создания неймспейсов)
kubectl --context vagrant-k3s apply -k infra/base/namespaces

# 2. Прогоняем bootstrap секретов из локальных .env и sing-box.config.json (вне Git)
.\scripts\bootstrap-secrets.ps1 -KubeContext vagrant-k3s

# 3. Применяем весь оверлей vagrant-k3s поверх infra/base/
kubectl --context vagrant-k3s apply -k infra/clusters/vagrant-k3s

# 4. Проверяем готовность подов
kubectl --context vagrant-k3s -n proxy-system rollout status deployment/sing-box --timeout=120s
kubectl --context vagrant-k3s -n platform-control rollout status statefulset/postgres --timeout=120s
kubectl --context vagrant-k3s -n platform-control rollout status deployment/control-plane --timeout=120s
```

---

## 4. Проверка сетевой изоляции Cilium + `sing-box`

```powershell
# Поды в agent-sandboxes должны:
# 1) НЕ иметь прямого доступа к postgres:5432 и control-plane:8081 (заблокировано CiliumNetworkPolicy)
# 2) Иметь доступ к control-plane:8080 (/hubs/runner) и sing-box:10801 (proxy-system)
kubectl --context vagrant-k3s -n agent-sandboxes get cnp
```
