# Интеграция с Google Docs / Drive (T5.2)

Интеграция с Google Workspace полностью **независима от аккаунта харнесса (`agy`)** и разделяет ответственность между `ControlPlane` и `PodRunner`:

- **`ControlPlane`** хранит долгоживущие OAuth2-креды (`ClientId`, `ClientSecret`, `RefreshToken`) в секретах кластера (вне Git), обновляет короткоживущий `access_token` и передаёт его в песочницу **только для задач, запросивших доступ к Google Docs**.
- **`PodRunner`** получает `GOOGLE_WORKSPACE_CONFIG` через per-run Kubernetes `Secret` (удаляемый сразу после завершения запуска), не имеет доступа к `ClientSecret` / `RefreshToken`, прокидывает `GOOGLE_WORKSPACE_ACCESS_TOKEN` и MCP-конфиг (`--settings`) в `agy` и предоставляет `GoogleDocsClient` (работающий через `sing-box`).

---

## 1. Настройка OAuth2-кредов Google (независимо от `agy`)

1. В Google Cloud Console создайте OAuth 2.0 Client ID (Desktop/Web) и включите **Google Docs API** и **Google Drive API**.
2. Получите `refresh_token` со скоупами:
   - `https://www.googleapis.com/auth/documents`
   - `https://www.googleapis.com/auth/drive.file`
3. Передайте секреты в `ControlPlane` (через K8s Secret в `infra/local/`, вне Git):

```env
GOOGLE_WORKSPACE_CLIENT_ID=<oauth-client-id>
GOOGLE_WORKSPACE_CLIENT_SECRET=<oauth-client-secret>
GOOGLE_WORKSPACE_REFRESH_TOKEN=<oauth-refresh-token>
Integrations__GoogleWorkspace__McpServerCommand=npx
Integrations__GoogleWorkspace__McpServerArgs__0=-y
Integrations__GoogleWorkspace__McpServerArgs__1=@modelcontextprotocol/server-gdrive
```

Проверка статуса без раскрытия секретов:
```bash
curl http://127.0.0.1:8081/api/integrations/google-workspace/status
```

---

## 2. Включение Google Docs для конкретной задачи

При создании задачи (`POST /api/tasks`) укажите одну из опций:

```json
{
  "title": "Update architecture spec in Google Docs",
  "prompt": "Read document and append summary",
  "repositoryUrl": "https://github.com/vl336/agents-platform.git",
  "branchName": "master",
  "harnessType": "agy",
  "options": {
    "google.docs.enabled": "true",
    "google.docs.documentId": "1BxiMVs0XRA5nFMdKvBdBZjgmUUqptlbs74OgvE2upms"
  }
}
```

Задачи **без** `google.docs.enabled=true` / `google.docs.documentId` не получают токен Google Workspace.
