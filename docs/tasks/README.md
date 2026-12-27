# Задачи и дорожная карта: `agents-platform`

Разбивка реализации MVP агентской платформы на этапы и конкретные задачи с критериями готовности (**DoD**). Архитектурный контекст описан в [ADR-001](../adr/ADR-001-platform-architecture.md).

## Этапы

| Этап | Файл | Статус | Суть |
|---|---|---|---|
| **0. Проектирование и база** | [00-design-and-foundation.md](00-design-and-foundation.md) | В процессе | ADR-001, каркас `.NET` + Aspire + EF/UoW (готово), спецификация протокола `Control Plane ↔ Pod Runner`. |
| **1. Minikube и управляемая сеть** | [01-minikube-and-network.md](01-minikube-and-network.md) | Не начат | Кластер Minikube с Cilium, 3 неймспейса, секреты вне Git, шлюз `sing-box` с профилями и файрвол. |
| **2. `PodRunner` и образ песочницы** | [02-pod-runner-mvp.md](02-pod-runner-mvp.md) | Не начат | Двусторонний канал с Control Plane, Egress Guard, абстракция харнесса с заглушкой и Docker-образ пода. |
| **3. `ControlPlane` + K8s (сквозной MVP)** | [03-control-plane-mvp.md](03-control-plane-mvp.md) | Не начат | Очередь в Postgres, RBAC и управление Pod/PVC через K8s API, маршрутизация чата, сквозной e2e в Minikube. |
| **4. Боевой харнесс `agy`** | [04-harness-agy.md](04-harness-agy.md) | Не начат | Установка `agy` в образ, интерактивный вход по ссылке и коду, запуск реальных задач в Minikube. |
| **5. Внешние интеграции** | [05-integrations.md](05-integrations.md) | Не начат | GitHub (вебхуки, триггеры, ответы + стандартные тулы/MCP) и Google Docs/Drive. |
| **6. Vagrant (`k3s`) и GitOps (`FluxCD`)** | [06-vagrant-and-gitops.md](06-vagrant-and-gitops.md) | Не начат | Перенос тех же базовых манифестов на Vagrant `k3s` + Cilium, автодеплой через FluxCD. |

## Как пользоваться списком

- Каждая задача имеет уникальный ID (`T0.x` … `T6.x`), цель, состав работ, зависимости и проверяемый **DoD**.
- Задачи внутри этапа выполняются последовательно, если не указано обратное.
- Идеи на будущее (доставка кастомных MCP/скиллов, второй харнесс вроде Codex, C# DSL для воркфлоу и промптов, gVisor, продовый оверлей) сознательно не перегружают MVP и добавляются отдельными задачами после Этапа 6.
