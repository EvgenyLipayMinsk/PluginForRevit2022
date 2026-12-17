# Codex ideas-04. Дополнение к codex-04 аудита: транзакция через using с автоматическим откатом

## Связь с аудитом

`codex-04` аудита выполнен (коммит f313242): `Core/RevitTransactions.cs` — статический класс с `Start(...)`, `CommitOrThrow(...)`, `AssimilateOrThrow(...)`, `Finish(transaction, dryRun, failures)`; ошибки — обычный `InvalidOperationException` («Revit не начал транзакцию / не применил изменения: статус X»). Это дополнение дорабатывает существующий файл, **не ломая его API и места вызова**.

## Образец

`D:\Visual Studio\new\src\AerBIM.Acs.Revit\Transactions\AcsTransaction.cs:100–184`: конструктор стартует транзакцию и при статусе ≠ Started освобождает её и бросает исключение; `Commit()` бросает при статусе ≠ Committed; `Dispose()` откатывает **только если** `GetStatus() == Started` (после неудачного Commit транзакция уже завершена, повторный RollBack бросил бы поверх исходной ошибки), затем `Dispose` транзакции.

## Требуемое поведение

0. Отдельный тип ошибки: `RevitTransactionException : InvalidOperationException` со свойством `Status` (наследование сохраняет все существующие `catch (InvalidOperationException)`). `RequireStarted`/`RequireCommitted` бросают его, тексты не меняются. Нужен ideas-05 (команда отличает «Revit не применил» от сбоя).
1. В `Core/RevitTransactions.cs` — `IDisposable`-обёртка поверх существующих `Start`/`CommitOrThrow` (например `ModelTransaction`): `using (var t = ModelTransaction.Start(doc, "Имя")) { …; t.Commit(); }`. Не дошли до `Commit` (исключение, return, отмена) — откат в `Dispose`.
2. Лог: `PluginLog.Info("transaction.commit", имя)`; откат по исключению — `PluginLog.Info("transaction.rollback", имя)`; неудачный Start/Commit — исключение с текстом «Revit не применил изменения: статус X», запись в лог делает тот, кто ловит (не дублировать).
3. Переведи на эту обёртку места, где сейчас ручной `try { Start … Commit } catch { RollBack }`, если перевод не меняет поведение. Логику маркировки «всё или ничего» (`DeviceMarkingOperations.cs` ~387–419) — только без изменения поведения.
4. Помощники `Finish(…, dryRun, failures)` из codex-04 остаются: dryRun → откат, failures → откат + исключение.

## Что НЕ трогать

`RouteLengthCalculator.cs`. `IFailuresPreprocessor` не добавлять.

## Приёмка

- Существующие вызовы `RevitTransactions.*` компилируются без изменений; `rg -n "\.Commit\(\);"` по-прежнему находит только `RouteLengthCalculator.cs`.
- Исключение внутри `using` до `Commit` оставляет модель без изменений и без «висящей» транзакции (следующая команда стартует нормально); в логе `transaction.rollback`.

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
