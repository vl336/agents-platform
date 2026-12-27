# Сетевые политики (`CiliumNetworkPolicy`)

Политики реализуют строгий **default-deny** на ingress и egress для всех подов в `agent-sandboxes` (включая запрет общения Pod↔Pod внутри неймспейса).

## Состав

- [`agent-sandboxes-base.yaml`](agent-sandboxes-base.yaml) — базовая политика для всех подов в `agent-sandboxes`:
  - `ingress: []` — запрет любого входящего трафика;
  - `egress`: разрешены только:
    1. DNS через `kube-dns` (`kube-system`, порт `53` UDP/TCP) с L7-правилом только для внутрикластерных доменов (`**.svc.cluster.local`). Прямой запрос на `8.8.8.8:53` и резолв внешних доменов блокируются — внешний DNS резолвит `sing-box`.
    2. Сервис `ControlPlane` (`platform-control`, `app.kubernetes.io/name: control-plane`, TCP `8080`).
- [`agent-sandboxes-proxy-default.yaml`](agent-sandboxes-proxy-default.yaml) — политика для профиля прокси `default`:
  - разрешает подам с меткой `proxy-profile: default` доступ к `sing-box` (`proxy-system`, `app.kubernetes.io/name: sing-box`) строго на порт `10801/TCP`.

## Добавление нового профиля прокси

При добавлении нового профиля (например, `eu` на порту `10802`) создайте файл `agent-sandboxes-proxy-<name>.yaml` с `endpointSelector.matchLabels.proxy-profile: <name>` и портом профиля, добавьте его в [`kustomization.yaml`](kustomization.yaml) и синхронизируйте с `sing-box.config.json`, `infra/base/proxy/` и реестром профилей в `ControlPlane` (см. [`infra/base/proxy/README.md`](../proxy/README.md)).

## Важные нюансы Cilium

- **Не используйте `ingress: [{}]`** — в `CiliumNetworkPolicy` пустое правило внутри массива разрешает весь трафик. Для default-deny используйте `ingress: []` (пустой список).
- Все проверки DNS в `rules.dns` требуют работы L7 DNS-прокси Cilium; паттерн `**.svc.cluster.local` нужен с учётом стандартного `ndots:5` в Kubernetes, когда клиенты вроде `curl` сначала опрашивают имя с search-суффиксами (`<svc>.<ns>.svc.cluster.local.<pod-ns>.svc.cluster.local`). При этом доступ к внешним доменам и к самому IP API-сервера (`kubernetes.default.svc`) остаётся заблокированным.
