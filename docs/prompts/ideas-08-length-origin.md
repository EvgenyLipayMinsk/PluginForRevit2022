# Codex ideas-08. Происхождение длины кабеля: правило и применённые запасы

## Цель

Длина в журнале должна быть объяснима: каким правилом получена и какие запасы к ней применены. Решение пользователя — **минимально**, без общего типа `Derived<T>` из new (`D:\Visual Studio\new\src\AerBIM.Acs.Core\Domain\Derived.cs:39–59` — только как идея «значение + правило + источник»).

## Что есть (перепроверено 2026-12-06)

- `Core/CableJournal/Models/CableRecord.cs`: `Length` (строка), `RawLengthMeters`, `InstallationLengths`, `RouteTrace`, `IsFallbackForLength`, `RouteStatus`.
- `explain_souye_pair_length` (`Core/CableJournalOperations.cs:337–415`) уже отдаёт `rawLengthM`, `correctionFactor`, `afterCoefficientM`, `roundedLengthM`, `lineReserveM`, `finalLengthM`, `fallbackKind` (`direct`/`bridge`).
- `explain_cable_length` = `JournalReviewOperations.Explain` (`Core/JournalReviewOperations.cs:27–61`, регистрация `Mcp/McpCommandExecutor.cs:24`). Уже отдаёт `rawLengthM`, `correctionFactor`, `afterCoefficientM`, `roundingM`, `beforeLineReserveM`, `lineReserveM`, `finalLengthM`, `fallback`. Нет только правила, а имена расходятся с СОУЭ (`roundedLengthM` против `roundingM`/`beforeLineReserveM`).

## Требуемое поведение

1. В `CableRecord` добавить `LengthRule` (enum или строка: `Route` — по трассе, `Bridge` — трасса с перемычкой/fallback, `Direct` — по прямой, `Manual` если есть) и `CorrectionFactor` (double). Заполнять во всех трёх сборщиках (АПС, СОТС, СОУЭ) в одном месте рядом с вызовом `Rounding.CableLengthM` (после ideas-01).
2. Оба `explain_*` отдают `rule` и одинаковый набор: `rawLengthM`, `correctionFactor`, `afterCoefficientM`, `roundedLengthM` (= `beforeLineReserveM`), `lineReserveM`, `finalLengthM`. Существующие поля (`roundingM`, `beforeLineReserveM`, `fallbackKind`) **не удалять** — только добавить недостающие. `roundingM` считать от `Rounding` (ideas-01), а не вычитанием, если это проще и даёт то же. Обновить `tools.json` и `McpServer/DIAGNOSTICS.md` (там описан формат).
3. В Excel ничего не добавлять (решение по столбцам — отдельно).

## Что НЕ трогать

Алгоритм поиска трассы (`RouteLengthCalculator.cs`). Формат `Length`.

## Приёмка

- Для одной линии АПС, СОТС и СОУЭ на тестовой модели `explain_*` возвращает `rule` и цепочку `raw → ×k → округление → +запас = final`, и `final` совпадает со значением в журнале.
- `schema-smoke.mjs` проходит; smoke КЖ проходит.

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
