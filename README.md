# Cadence

Cadence — доски задач для команды. Проект разделён на три приложения: REST API, фоновый Worker и отдельный Notifications-сервис с SignalR. RabbitMQ передаёт события между приложениями, PostgreSQL хранит доски, задания обработки и личные уведомления.

## Локальный запуск

Требуется Docker Desktop с Docker Compose.

1. Скопируйте пример переменных окружения:

```powershell
if (!(Test-Path .env)) { Copy-Item .env.example .env }
```

2. Запустите стек из корня репозитория:

```bash
docker compose up --build
```

Адреса:

- Сайт: http://localhost:5173
- REST API и Swagger: http://localhost:5000 и http://localhost:5000/swagger
- Prometheus: http://localhost:9090
- RabbitMQ Management: http://localhost:15672
- Notifications API напрямую: http://localhost:5001

На странице **Мои доски** и на доске есть кнопка уведомлений. Чтобы увидеть уведомление о назначении задачи, зарегистрируйте два аккаунта, добавьте второй аккаунт в доску и назначьте ему задачу. Уведомление сохранится в базе и появится без перезагрузки страницы. Приглашённый пользователь также получит уведомление о доске.

Для остановки нажмите `Ctrl+C` или выполните `docker compose down`. Данные PostgreSQL и RabbitMQ хранятся в volumes. Удаление данных: `docker compose down -v`.

## Архитектура и события

```text
Frontend ──REST/JWT──> Cadence.Api ──transactional outbox──> RabbitMQ
   │                                                        ├── cadence.worker.task-changed ──> Cadence.Worker ──> worker_jobs
   └──REST + SignalR──> Cadence.Notifications <─────────────└── cadence.notifications.* ─────> notifications
                                                                  │
                                                                  └── PostgreSQL + SignalR group user:{userId}
```

- **Cadence.Api** — JWT-аутентификация, CRUD досок и задач, существующий SignalR для совместной работы на доске. Изменения задач и приглашения записываются в `OutboxMessages` вместе с изменением данных. Фоновый отправитель публикует их в RabbitMQ после фиксации транзакции.
- **Cadence.Worker** — подписан на `TaskChangedEvent`. Записывает результат обработки в `worker_jobs`, использует уникальный `EventId`, lease на 30 секунд и ограниченные повторы.
- **Cadence.Notifications** — обрабатывает события назначения задачи и приглашения, сохраняет личные уведомления, обслуживает REST-операции чтения и отправляет `NotificationReceived` в персональную SignalR-группу. JWT проверяется теми же issuer, audience и ключом, что и в API.

RabbitMQ exchanges создаются MassTransit для типов `TaskChangedEvent` и `BoardMemberInvitedEvent`. Очереди потребителей:

| Очередь | Потребитель |
| --- | --- |
| `cadence.worker.task-changed` | обработка событий задач |
| `cadence.notifications.task-changed` | уведомления о назначении и изменении задач |
| `cadence.notifications.member-invited` | уведомления о приглашении в доску |

Потребители повторяют обработку с интервалами 5, 15 и 30 секунд. После исчерпания повторов MassTransit помещает сообщение в очередь ошибки соответствующего endpoint (`*_error`); пропущенные сообщения попадают в `*_skipped`. Повторная доставка безопасна по `EventId`. Outbox хранит непубликованные события и повторяет доставку, если RabbitMQ временно недоступен.

MassTransit закреплён на версии `8.5.11`: версия 9 и выше требует лицензию, поэтому для учебного репозитория выбрана открытая ветка v8 ([лицензирование MassTransit](https://masstransit.massient.com/configuration/license)).

## Данные и индексы

- `Tasks`: индекс `(BoardId, ColumnId, Position)` для отображения задач доски; `DueDate` для сроков; `AssigneeId` создаётся EF по внешнему ключу.
- `OutboxMessages`: `(PublishedAt, CreatedAt)` для выборки ожидающих публикации.
- `worker_jobs`: уникальный `EventId` для idempotency и `(Status, LeaseExpiresAt)` для контроля lease.
- `notifications`: уникальный `EventId` от повторной записи и `(UserId, CreatedAt)` для списка уведомлений конкретного пользователя.

Worker и Notifications используют отдельные `DbContext` и таблицы в той же PostgreSQL базе. Так проще запускать учебную систему локально; в production-системе сервисы следует изолировать по базам данных. Notifications и Worker создают свои таблицы идемпотентным `CREATE TABLE IF NOT EXISTS` при старте. Таблица API outbox добавлена миграцией EF Core.

## Конфигурация и логи

Все подключения и ключи передаются через переменные окружения Compose/Kubernetes. `.env` и `production.env` игнорируются Git. Для публичного запуска задайте уникальные значения `POSTGRES_PASSWORD`, `RABBITMQ_PASSWORD` и `JWT_KEY` (не менее 32 байт). В Kubernetes создайте Secret командой из раздела ниже.

Все три приложения пишут структурированные JSON-логи в stdout. HTTP-запрос получает `X-Correlation-ID` (его можно задать самостоятельно), а ASP.NET Core trace id и span id добавляются в scope логов. Идентификатор корреляции сохраняется в событии outbox и используется в логах Worker/Notifications. Каждый сервис отдаёт HTTP duration/request metrics и прикладные метрики на `/metrics`; локальный Prometheus настроен в `monitoring/prometheus.yml`. Для локальной проверки очередей используется RabbitMQ Management.

## Публичный запуск на VPS

Production-конфигурация запускает API, Worker, Notifications, RabbitMQ, PostgreSQL, Prometheus, frontend и Caddy. Снаружи открыты только HTTP/HTTPS через Caddy; RabbitMQ, Prometheus и PostgreSQL не публикуются наружу.

1. Направьте DNS `A` домена на VPS и разрешите TCP 80 и 443.
2. Скопируйте проект на сервер и подготовьте секреты:

```bash
cp production.env.example production.env
```

Задайте домен и длинные уникальные пароли в `production.env`, затем запустите:

```bash
docker compose --env-file production.env -f docker-compose.prod.yml up --build -d
```

Логи и статус:

```bash
docker compose --env-file production.env -f docker-compose.prod.yml ps
docker compose --env-file production.env -f docker-compose.prod.yml logs -f api worker notifications rabbitmq
```

## Minikube

Манифесты находятся в `k8s/`. Сначала создайте Kubernetes Secret с локальными значениями (не коммитьте YAML Secret):

```powershell
kubectl create secret generic cadence-secrets --from-literal=POSTGRES_USER=cadence --from-literal=POSTGRES_PASSWORD='replace-me' --from-literal=JWT_KEY='replace-with-at-least-32-bytes-of-random-data' --from-literal=RABBITMQ_USER=cadence --from-literal=RABBITMQ_PASSWORD='replace-me-too'
```

Соберите образы в среде Minikube и примените Kustomize:

```bash
minikube start
minikube image build -t cadence-api:local -f src/Cadence.Api/Dockerfile .
minikube image build -t cadence-worker:local -f src/Cadence.Worker/Dockerfile .
minikube image build -t cadence-notifications:local -f src/Cadence.Notifications/Dockerfile .
minikube image build -t cadence-frontend:local -f frontend/Dockerfile frontend
kubectl apply -k k8s
kubectl get pods
minikube service cadence-frontend --url
```

Откройте Prometheus из Minikube отдельной командой:

```bash
kubectl port-forward svc/prometheus 9090:9090
```

## Метрики

Доступны общие `http_request_duration_seconds`/счётчики запросов от prometheus-net и прикладные `cadence_tasks_*_total`, `cadence_worker_events_processed_total`, `cadence_worker_job_duration_seconds`, `cadence_tasks_pending_total` и `cadence_notifications_created_total`.

Frontend проксирует `/api` в API и `/notifications/*` в Notifications-сервис, поэтому JWT и SignalR работают с одного origin. Для обновления локальных образов удалите соответствующий pod после пересборки или перезапустите deployment.

## CI и тесты

GitHub Actions выполняет restore, build, существующие API-сценарии, frontend lint/build и сборку Docker-образов всех трёх приложений. Публикация образов и автоматический deploy пока не настроены.

Для локального запуска API-тестов поднимите PostgreSQL и задайте строку подключения:

```powershell
docker compose up -d postgres
$env:TEST_CONNECTION_STRING = "Host=localhost;Port=5432;Database=cadence;Username=cadence;Password=change-this-local-password"
dotnet test Cadence.sln
```

## Что уже покрывает требования и что осталось

Реализованы три приложения, Docker Compose, Minikube-манифесты, RabbitMQ/MassTransit, outbox, retry/error queue, JWT, личные REST/SignalR-уведомления, таблицы заданий с idempotency и lease, JSON stdout-логи, health endpoints, Prometheus `/metrics` и базовый CI.

До полного промышленного набора ещё нужны Serilog и ELK-конфигурация, OpenTelemetry exporter и пример трассы через очередь, измерение покрытия бизнес-логики, интеграционные тесты RabbitMQ/Notifications, периодические задания Worker, CI push/deploy и изоляция баз данных сервисов. Сейчас используются встроенный JSON logger .NET и Prometheus endpoint; трассировка до Jaeger и ELK-приёмник пока не подключены.
