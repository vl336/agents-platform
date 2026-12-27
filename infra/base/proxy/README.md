# Прокси-шлюз `sing-box` (`proxy-system`)

`sing-box` обеспечивает единый управляемый выход подов агентов в интернет без прямого доступа с IP ноды кластера.

- **Внутренний адрес сервиса:** `sing-box.proxy-system.svc.cluster.local`
- **Конфигурация:** монтируется только для чтения в `/etc/sing-box/config.json` из Kubernetes Secret `sing-box-config` (ключ `config.json`), который загружается локально скриптом `scripts/bootstrap-secrets.ps1` на основе шаблона [`sing-box.config.example.json`](../../../sing-box.config.example.json).
- **Принцип fail-closed (без `direct`):** в конфиге не объявляется `direct` outbound, а последним правилом `route.rules` всегда стоит `{ "action": "reject" }`. Это защищает от двух сценариев: во-первых, любой трафик без совпавшего правила отклоняется вместо неявного fallback на `outbounds[0]` (поведение `sing-box` при отсутствии `route.final`); во-вторых, при недоступном или невалидном outbound профиля трафик завершается ошибкой и не уходит напрямую с IP ноды.
- **Важно про формат JSON:** [`sing-box.config.example.json`](../../../sing-box.config.example.json) и локальный `sing-box.config.json` должны оставаться строгим RFC 8259 JSON (без комментариев `//`), так как `scripts/bootstrap-secrets.ps1` валидирует их через `ConvertFrom-Json` в PowerShell 5.1.
- **Логи и K8s-пробы:** в боевом конфиге рекомендуется `"log": { "level": "warn" }`, чтобы частые TCP-пробы `readinessProbe`/`livenessProbe` не зашумляли логи записями `inbound connection`.

## Схема добавления профилей прокси

Каждый профиль прокси представлен отдельным входным портом `mixed` (HTTP + SOCKS5) на `sing-box` и жёстко маршрутизируется в свой outbound (или цепочку outbound'ов через `detour`).

### Правила именования и выделения портов

| Параметр | Конвенция | Пример (`default`) | Пример (`eu`) |
| --- | --- | --- | --- |
| Имя профиля (`ControlPlane` `Name`) | lowercase `kebab-case` | `default` | `eu` |
| Порт (`listen_port`, `containerPort`, `Service.port`, `ProxyPort`) | `10801`–`10899` (по порядку) | `10801` | `10802` |
| Тег `inbound` в `sing-box.config.json` | `profile-<name>` | `profile-default` | `profile-eu` |
| Тег `outbound` в `sing-box.config.json` | `proxy-<name>` | `proxy-default` | `proxy-eu` |
| Имя порта в K8s (`Deployment`/`Service`) | `<= 15` символов (лимит RFC 6335) | `profile-default` | `profile-eu` (для длинных имён — `p-<short>` или `proxy-10802`) |
| Метка пода агента (`T1.4` / `T3.2`) | `proxy-profile: <name>` | `proxy-profile: default` | `proxy-profile: eu` |

### Пример `sing-box.config.json` с двумя профилями и цепочкой (`detour`)

```json
{
  "log": {
    "level": "info",
    "timestamp": true
  },
  "dns": {
    "servers": [
      {
        "tag": "remote-dns-default",
        "type": "https",
        "server": "1.1.1.1",
        "detour": "proxy-default"
      },
      {
        "tag": "remote-dns-eu",
        "type": "https",
        "server": "1.1.1.1",
        "detour": "proxy-eu"
      }
    ],
    "rules": [
      {
        "inbound": ["profile-eu"],
        "server": "remote-dns-eu"
      }
    ],
    "final": "remote-dns-default"
  },
  "inbounds": [
    {
      "type": "mixed",
      "tag": "profile-default",
      "listen": "0.0.0.0",
      "listen_port": 10801
    },
    {
      "type": "mixed",
      "tag": "profile-eu",
      "listen": "0.0.0.0",
      "listen_port": 10802
    }
  ],
  "outbounds": [
    {
      "type": "socks",
      "tag": "proxy-default",
      "server": "203.0.113.10",
      "server_port": 1080,
      "version": "5",
      "username": "<user-1>",
      "password": "<pass-1>"
    },
    {
      "type": "socks",
      "tag": "proxy-eu",
      "server": "198.51.100.20",
      "server_port": 1080,
      "version": "5",
      "username": "<user-2>",
      "password": "<pass-2>",
      "detour": "proxy-default"
    }
  ],
  "route": {
    "rules": [
      {
        "inbound": ["profile-default"],
        "outbound": "proxy-default"
      },
      {
        "inbound": ["profile-eu"],
        "outbound": "proxy-eu"
      },
      {
        "action": "reject"
      }
    ]
  }
}
```

> **Нюансы `sing-box 1.12+`:**
> - Для каждого независимого профиля заводите отдельный DNS-сервер со своим `detour` и правило в `dns.rules`, чтобы локальный DNS-резолв не утекал через чужой outbound.
> - В `outbounds[].server` предпочтительно указывать IP-адрес. Если используется доменное имя, в `sing-box 1.12+` потребуется явный bootstrap `domain_resolver` (или `route.default_domain_resolver`), не завязанный на тот же `outbound` через `detour` (иначе возникнет DNS-цикл).

## Контракт синхронизации с `ControlPlane` (`T3.1`) и `CiliumNetworkPolicy` (`T1.4`)

При добавлении или изменении профиля прокси порт должен быть синхронно обновлён в пяти точках:

1. **`sing-box.config.json` (вне Git)** — добавить `inbound` (`listen_port`), `outbound` и правило в `route.rules` **выше** `{ "action": "reject" }`.
2. **`infra/base/proxy/deployment.yaml`** — открыть соответствующий `containerPort` в контейнере `sing-box`.
3. **`infra/base/proxy/service.yaml`** — открыть соответствующий `port` / `targetPort` в сервисе `sing-box`.
4. **`infra/base/network-policies/` (`T1.4`)** — добавить правило `CiliumNetworkPolicy`, сопоставляющее метку пода `proxy-profile: <name>` с портом этого профиля в `proxy-system`.
5. **Реестр профилей в БД `ControlPlane` (`T3.1`)** — добавить/обновить запись профиля:
   - `Name` = `<name>` (совпадает со значением метки `proxy-profile`);
   - `ProxyPort` = `<port>` (совпадает с `listen_port` и `Service.port`);
   - `ExpectedExitIp` = ожидаемый внешний IP outbound'а (используется Egress Guard в `PodRunner` перед стартом агента).

## Применение изменений конфига в кластере

`sing-box` не перечитывает `config.json` автоматически при обновлении Kubernetes Secret. После изменения локального `sing-box.config.json` выполните:

```powershell
.\scripts\bootstrap-secrets.ps1 -KubeContext agents-platform
kubectl --context agents-platform rollout restart deployment/sing-box -n proxy-system
kubectl --context agents-platform rollout status deployment/sing-box -n proxy-system
```
