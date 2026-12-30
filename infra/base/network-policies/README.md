# Сетевая изоляция песочницы (`CiliumNetworkPolicy`)

Политика в этой директории реализует модель **default-deny** для всех подов в неймспейсе `agent-sandboxes` (как на входящий, так и на исходящий трафик, включая запрет общения Pod↔Pod внутри `agent-sandboxes`).

## Базовая политика (`agent-sandboxes-base.yaml`)

Применяется ко всем подам в `agent-sandboxes` (`endpointSelector: {}`) и разрешает строго:

1. **Внутрикластерный DNS** к `kube-dns` в `kube-system` (`53/UDP` и `53/TCP`) с L7-правилами `matchPattern: "**.svc.cluster.local"` и `matchPattern: "**.svc.cluster.local.cluster.local"` (второй паттерн покрывает побочный search-запрос `musl`/`glibc` при `ndots:5`, не открывая внешние домены).
   - Резолв `sing-box.proxy-system.svc.cluster.local` (и короткого `sing-box.proxy-system.svc` через `search`-домены) и `control-plane.platform-control.svc.cluster.local` работает.
   - Прямой DNS к `8.8.8.8:53` и резолв внешних доменов (`ifconfig.me`, `example.com`) через `kube-dns` блокируются — внешний DNS резолвит `sing-box`.
2. **Внутренний сервис `ControlPlane`** в `platform-control` (поды с меткой `app.kubernetes.io/name: control-plane`, порт `8080/TCP`, контракт `ADR-002` / `T3.4`).
   - Все остальные поды в `platform-control` (включая PostgreSQL), `kubernetes.default.svc`, `169.254.169.254`, интернет напрямую и соседние поды в `agent-sandboxes` заблокированы.
3. **Единый прокси-шлюз `sing-box`** в `proxy-system` (поды с меткой `app.kubernetes.io/name: sing-box`, порт `10801/TCP`).
   - Порт должен быть синхронизирован с `sing-box.config.json`, `proxy.config.json` и `infra/base/proxy/*`.
