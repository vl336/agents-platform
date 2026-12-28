# Интеграция с GitHub (T5.1)

`ControlPlane` поддерживает запуск и возобновление задач напрямую из GitHub (Issues, Pull Requests, комментарии), публикацию ответов агента обратно в соответствующий Issue/PR и передачу токена минимальных привилегий (`GH_TOKEN`) внутрь песочницы.

---

## 1. Настройка секретов и конфигурации `ControlPlane`

Используйте **два отдельных токена** с минимальными привилегиями (все секреты хранятся вне Git, например в `infra/local/`):

1. **`GITHUB_WEBHOOK_SECRET`** — случайная строка (`openssl rand -hex 32`) для проверки подписи `X-Hub-Signature-256`. Без него endpoint `/api/webhooks/github` отвечает `503 Service Unavailable` (fail-closed).
2. **`GITHUB_API_TOKEN`** — токен для `ControlPlane` (публикация комментариев агента в Issues/PR: `Issues: Read & Write`, `Pull requests: Read & Write`). Никогда не передаётся в Pod.
3. **`Integrations:GitHub:RepositorySandboxTokens:<owner/repo>`** (или `GITHUB_SANDBOX_TOKEN` только для allowlisted-репозиториев) — отдельный **fine-grained PAT** (или GitHub App installation token), ограниченный **строго целевым репозиторием** (`Contents: Read & Write`, `Pull requests: Read & Write`, `Issues: Read & Write`). Передаётся в Pod через per-run Kubernetes `Secret` как `GH_TOKEN`, используется `gh` и `git` (через `!gh auth git-credential`, без записи токена в `.git/config` на PVC) и удаляется вместе с `Secret` сразу после завершения запуска.

Пример переменных окружения для `ControlPlane`:

```env
GITHUB_WEBHOOK_SECRET=<random-hex-secret>
GITHUB_API_TOKEN=<control-plane-comment-pat>
Integrations__GitHub__AllowedRepositories__0=vl336/agents-platform
Integrations__GitHub__TriggerMention=@agent
Integrations__GitHub__TriggerLabels__0=agent
Integrations__GitHub__TriggerLabels__1=ai-agent
Integrations__GitHub__DefaultProxyProfile=default
Integrations__GitHub__DefaultHarnessType=Agy
Integrations__GitHub__RepositorySandboxTokens__vl336/agents-platform=<repo-scoped-fine-grained-pat>
```

---

## 2. Доставка вебхуков в локальный Minikube (dev-туннель)

Endpoint вебхука размещён на порту Operator API (`8081`), который изолирован Cilium от `agent-sandboxes`.

### Шаг 1: Проброс порта `control-plane` из Minikube

```powershell
kubectl --context agents-platform -n platform-control port-forward svc/control-plane 8081:8081
```

### Шаг 2: Запуск dev-туннеля (выберите один из вариантов)

- **Вариант A — `smee.io` (рекомендуется для dev):**
  1. Откройте https://smee.io/new и скопируйте выданный URL (`https://smee.io/<channel-id>`).
  2. Запустите локальный форвардер:
     ```powershell
     npx smee-client --url https://smee.io/<channel-id> --target http://127.0.0.1:8081/api/webhooks/github
     ```
- **Вариант B — `cloudflared` (Cloudflare Quick Tunnel):**
  ```powershell
  cloudflared tunnel --url http://127.0.0.1:8081
  ```
  В настройках GitHub укажите `https://<random>.trycloudflare.com/api/webhooks/github`.
- **Вариант C — `ngrok`:**
  ```powershell
  ngrok http 8081
  ```
  В настройках GitHub укажите `https://<id>.ngrok-free.app/api/webhooks/github`.

### Шаг 3: Настройка Webhook в репозитории GitHub

`Settings → Webhooks → Add webhook`:
- **Payload URL:** URL из Шага 2 (с `/api/webhooks/github` для `cloudflared`/`ngrok`, или прямой `https://smee.io/<channel-id>` для `smee`).
- **Content type:** `application/json`.
- **Secret:** значение `GITHUB_WEBHOOK_SECRET`.
- **Events:** `Let me select individual events` → выберите:
  - `Issue comments`
  - `Issues`
  - `Pull requests`

---

## 3. Правила запуска и идемпотентность

- **Повторная доставка (`X-GitHub-Delivery`):** фиксируется атомарно в таблице `WebhookDeliveries` (PK `DeliveryId`). Дубликат возвращает `200 OK { "status": "duplicate" }` и не создаёт повторного запуска.
- **Защита от самотриггера:** комментарии от `Bot` и комментарии с маркером `<!-- agents-platform-bot -->` игнорируются.
- **Привязка Issue/PR ↔ задача:** 1-в-1 по `(ExternalProvider = "github", ExternalKey = "<owner>/<repo>#<number>")`. Первый триггер создаёт новую `AgentTask` (и PVC), последующие `@agent`-комментарии в том же Issue/PR доставляют сообщение в активный Pod или поднимают новый Pod на том же PVC.
