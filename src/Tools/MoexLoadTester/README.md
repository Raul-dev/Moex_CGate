# MoexLoadTester — WPF-публикатор сообщений CGate

Утилита читает сообщения из `mq.MessageQueue` базы `CGate` и публикует их в RabbitMQ
в том же формате, что и `MQ.exe SendMsg`:

- AMQP `Type` = `MessageKey` (для ордеров — `crs.OrdersLog`);
- тело = `MessageBody` без преобразований (JSON-массив ордеров);
- `DeliveryMode = Persistent`, `MessageId` генерируется заново, `ContentType = text/plain`;
- по умолчанию публикация идёт **напрямую в очередь** (default exchange), чтобы не
  дублировать сообщения во все очереди, привязанные к `amq.fanout`;
- если указать Exchange, утилита привяжет очередь к нему (для `amq.fanout` ключ
  игнорируется, для direct используется `MessageKey`).

По умолчанию используется очередь `Cgate_FORTS_TRADE_REPL`, которую слушает воркер
`FullRabbit` в `mq.webservice`; для изолированных прогонов укажите другую очередь
(например `Cgate_FORTS_TRADE_REPL_TEST`) и отдельного consumer'а.

## Запуск

```powershell
dotnet build .\src\Tools\MoexLoadTester\MoexLoadTester.sln -c Release
.\src\Tools\MoexLoadTester\MoexLoadTester.Wpf\bin\Release\net10.0-windows\MoexLoadTester.Wpf.exe
```

`src/start.ps1` собирает и запускает утилиту автоматически (отключить: `.\start.ps1 -NoLoadTester`).

## Поля

| Группа | Поле | Назначение |
|---|---|---|
| CGate | Сервер / порт / база / пользователь / пароль | подключение к SQL Server |
| CGate | Windows-аутентификация | вместо SQL-логина |
| CGate | Лимит сообщений | 0 = все; по умолчанию 50 000 (≈360 МБ в памяти) |
| RabbitMQ | Хост / порт / VirtualHost / пользователь / пароль | брокер |
| RabbitMQ | Exchange / Очередь | пусто (direct-to-queue) / `Cgate_FORTS_TRADE_REPL` |
| Нагрузка | Сообщений в секунду | целевой темп |
| Нагрузка | Длительность, сек | 0 = до кнопки «Стоп» |
| Нагрузка | Публикаторов | число каналов (IModel) |

Кнопки: «Проверить связь» (SQL + RabbitMQ + очередь), «Открыть RabbitMQ» (Management UI
в браузере; логин/пароль копируются в буфер обмена), «Старт», «Стоп», «Dry-run»
(чтение из БД без публикации), «Пример сообщения» (первое тело из `mq.MessageQueue`).

## Метрики

Sent — передано в канал, Acked — подтверждено брокером (`publisher confirms`),
Nack/Failed, средний и текущий темп, p50/p95 подтверждения, объём. При остановке
утилита ждёт подтверждения до 2 секунд; при высоком темпе часть хвоста может остаться
без подтверждения — это нормально для нагрузочного инструмента.
