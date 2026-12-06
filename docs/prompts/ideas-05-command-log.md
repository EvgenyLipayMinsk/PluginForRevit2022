# Codex ideas-05. Команда ленты: отмена — не ошибка, исход команды в логе

## Цель

Сейчас `GuardedCommand<T>.Execute` (`CmdGuarded.cs:15–43`) пишет `command.start`, `command.end | <Result>` и при любом исключении `command.crash` + `throw`. Отмена пользователем (Esc при выборе, `OperationCanceledException`) попадает в лог как падение, а Revit показывает окно ошибки. Нужна чёткая граница: успех / отмена / не выполнено / сбой.

## Образец

`D:\Visual Studio\new\src\AerBIM.Acs.App\Commands\AcsCommandBase.cs:81–135` и `Core\Logging\LogOperation.cs`: «завершена (N мс)» пишется только при `Succeeded`; `Autodesk.Revit.Exceptions.OperationCanceledException` и `System.OperationCanceledException` ловятся **до** общего `catch` и дают `Cancelled` с записью уровня Info; транзакция, не зафиксированная Revit, — Warn и `Cancelled` (Revit уже показал своё сообщение). Анонимизацию документа (`DocumentKey`) **не** переносить: решение пользователя — имя документа в логе остаётся.

## Требуемое поведение

1. `GuardedCommand<T>.Execute`:
   - `Succeeded` → `command.end | Succeeded | N мс` (как сейчас);
   - `Cancelled` (вернула команда или поймана отмена Revit/.NET, включая `CancellationMonitor` КЖ, если он бросает своё исключение — проверь) → `PluginLog.Info("command.cancel", "<имя> | N мс")`, вернуть `Result.Cancelled`, **без** `throw`;
   - `Failed` → `PluginLog.Warn("command.failed", "<имя> | <message>")`;
   - исключение «Revit не применил изменения» из `Core/RevitTransactions.cs` (после аудита 04) → Warn `command.notcommitted`, `Cancelled`;
   - остальные исключения → как сейчас: `command.crash` с исключением и `throw` (Revit показывает окно). Поведение для пользователя не менять.
2. Найди команды, которые **не** идут через `GuardedCommand` (по `App.cs`: `CmdClashNavigator`, `CmdInstructions`, `CmdSaveLog`, `CmdMcpToggle`, `CmdMcpReset` и др.) и решите одно из двух: обернуть в тот же механизм (лёгкий базовый класс без `MarkingSettings.ModelScope`, если он им не нужен) или оставить с обоснованием в отчёте. Цель — у каждой кнопки ленты в логе есть start и один из исходов.
3. Внутри команд найди `catch (Autodesk.Revit.Exceptions.OperationCanceledException)` / `catch (OperationCanceledException)`, которые сейчас возвращают `Succeeded` или пишут ошибку, — приведи к `Cancelled`, если это не меняет UX (перечисли в отчёте).
4. `docs/architecture.md`: одна строка про исходы команды, если меняется цепочка `Guard*`.

## Что НЕ трогать

Формат строк `PluginLog` и имя файла лога. MCP-команды (у них свой путь через `McpCommandExecutor`).

## Приёмка

- Ручной сценарий Revit 2021: «Добавить устройство в линию» → Esc при выборе → нет окна ошибки Revit, в логе `command.start` и `command.cancel`.
- Любая команда, завершившаяся успешно, даёт `command.end | Succeeded`.

## Подготовка

Прочитай `CLAUDE.md`, `AGENTS.md`, `WORKFLOW.md`, `docs/architecture.md`. Если есть `docs/handoff.md`, начни с него. Работа идёт в той же рабочей копии после серии аудита (`docs/prompts/CODEX-ALL.md`): чужие незакоммиченные правки не откатывай. Номера строк указаны на 2026-12-06, перед правкой сверь их через `rg`.

Источник идеи — `D:\Visual Studio\new` (плагин AerBIM.Acs). Это код партнёрского проекта: бери подход, пиши свою реализацию в стиле нашего репозитория, дословно не копируй. Многоязычную XML-документацию, ссылки на ТР/TASK и `Log`/`L` из new не переносить.

## Общие ограничения (CLAUDE.md)

- `ElementId` только через `RevitIds`. Код, зависящий от версии, только в `Core/RevitCompat.cs`. Параметры писать через `RevitText.TrySet`, «Комментарии» не затирать пустым.
- Любое изменение модели в Transaction со статусом, без вложенных транзакций. MCP: `dryRun=true` по умолчанию; новый инструмент — `McpCommandExecutor.cs` + `tools.json`.
- Исключения не глотать: причина в `PluginLog` или в сообщении. Решение общее, без подгонки под тестовую модель.
- Новый `.cs` добавить в `PluginForRevit2022.csproj`. При новом модуле обновить `docs/architecture.md`.

## Порядок работы и запреты

- Тестовая сборка: `Release R2021` (решение пользователя). Перед приёмкой собрать `Release R2021…R2024`.
- Коммит, push и MSI только по прямой команде пользователя. При нехватке лимита записать `docs/handoff.md` (сделано / осталось).

## Формат отчёта

Список изменённых мест (файл:строка). Какие конфигурации реально собраны. Какие smoke-тесты запущены и итог. Какие сценарии проверены в Revit. Что не запускалось — так и написать, ничего не утверждать без запуска.
