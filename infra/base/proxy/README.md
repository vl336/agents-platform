# Прокси-шлюз `sing-box` (`proxy-system`)

`sing-box` обеспечивает единый управляемый выход подов агентов в интернет без прямого доступа с IP ноды кластера.

- **Внутренний адрес сервиса:** `sing-box.proxy-system.svc.cluster.local:10801`
- **Конфигурация `sing-box`:** монтируется только для чтения в `/etc/sing-box/config.json` из Kubernetes Secret `sing-box-config` (ключ `config.json`), который загружается локально скриптом `scripts/bootstrap-secrets.ps1` на основе шаблона [`sing-box.config.example.json`](../../../sing-box.config.example.json).
- **Конфигурация прокси для `ControlPlane`:** хранится в локальном файле `proxy.config.json` (вне Git, шаблон [`proxy.config.example.json`](../../../proxy.config.example.json)), загружается тем же `scripts/bootstrap-secrets.ps1` в Secret `control-plane-proxy-config` и монтируется в `control-plane` по пути `/etc/control-plane/proxy/proxy.json` (`PROXY_CONFIG_PATH`).
- **Принцип fail-closed (без `direct`):** в конфиге не объявляется `direct` outbound, а последним правилом `route.rules` всегда стоит `{ "action": "reject" }`. Это защищает от неявного fallback на `outbounds[0]` и от утечки трафика напрямую с IP ноды при недоступности outbound.
- **Важно про формат JSON:** [`sing-box.config.example.json`](../../../sing-box.config.example.json), `sing-box.config.json`, [`proxy.config.example.json`](../../../proxy.config.example.json) и `proxy.config.json` должны оставаться строгим RFC 8259 JSON (без комментариев `//`), так как `scripts/bootstrap-secrets.ps1` валидирует их через `ConvertFrom-Json` в PowerShell 5.1.
- **Логи и K8s-пробы:** в боевом конфиге рекомендуется `"log": { "level": "warn" }`, чтобы частые TCP-пробы `readinessProbe`/`livenessProbe` не зашумляли логи записями `inbound connection`.

## Контракт синхронизации порта

Платформа использует **один** прокси-порт (`10801/TCP` по умолчанию). При смене порта его нужно синхронно обновить в четырёх точках:

1. **`sing-box.config.json` (вне Git)** — `inbounds[0].listen_port`.
2. **`proxy.config.json` (вне Git)** — `Proxy.Port` (а также `Proxy.ExpectedExitIp` / `Proxy.ExpectedExitCidr`, используемые `EgressGuard` в `PodRunner`).
3. **`infra/base/proxy/deployment.yaml` и `service.yaml`** — `containerPort`, `port`, `targetPort`.
4. **`infra/base/network-policies/agent-sandboxes-base.yaml`** — порт в egress-правиле к `sing-box`.

## Применение изменений конфига в кластере

Ни `sing-box`, ни `ControlPlane` не перечитывают Kubernetes Secrets автоматически без перезапуска. После изменения локальных `sing-box.config.json` или `proxy.config.json` выполните:

```powershell
.\scripts\bootstrap-secrets.ps1 -KubeContext agents-platform
kubectl --context agents-platform rollout restart deployment/sing-box -n proxy-system
kubectl --context agents-platform rollout restart deployment/control-plane -n platform-control
kubectl --context agents-platform rollout status deployment/sing-box -n proxy-system
kubectl --context agents-platform rollout status deployment/control-plane -n platform-control
```
