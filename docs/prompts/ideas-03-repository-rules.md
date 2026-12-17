# Codex ideas-03. Тесты-правила репозитория без Revit и без сборки

Выполняется **последним** в серии: правила проверяют уже исправленный код (01, 04 и аудит).

## Цель

Правила из `CLAUDE.md` сейчас держатся только на внимательности. Нужен быстрый smoke, который читает исходники и падает со списком нарушений «файл:строка — правило».

## Образец

`D:\Visual Studio\new\tests\AerBIM.Acs.Core.Tests\Architecture\RepositoryRulesTests.cs:81–105` (обход файлов, сбор нарушений), `:361–427` (`IntegerValue_OnlyInElementIdBridge`, `Rounding_OnlyInRounding`, `MathRound_WithExplicitMidpoint`). У нас xUnit нет — **не заводить**.

## Требуемое поведение

1. Новая папка `Tests\RepositoryRules\`: `run-smoke.ps1` + `README.md` (коротко: что проверяет, как добавить исключение). Реализация на PowerShell или на C# через `csc`, как `Tests\CableJournalForms\run-smoke.ps1`, — но **без** собранного плагина и без Revit.
2. Область: все `*.cs` репозитория, кроме `Archive/**`, `obj/**`, `bin/**`, `packages/**`, `Tests/**`.
3. Правила:
   - R1 `ElementId`: нет `.IntegerValue`, `ElementId`-овского `.Value` (`Id.Value`, `ElementId…​.Value`), `new ElementId(` с числом — кроме `Core/RevitIds.cs` и `Core/RevitCompat.cs`. **Известные нарушения после аудита:** 7 мест `IntegerValue` в `RouteLengthCalculator.cs` (~575–710, функции уровней, под `#if REVIT2021 || REVIT2022 || REVIT2023`) — перевести на `RevitIds.IdOf`, `#if` убрать; поведение не менять, прогнать `Tests\CableJournalForms\run-smoke.ps1` (GraphSmoke вырезает куски RLC регулярками — проверь скрипт). Подбери регулярки так, чтобы `Nullable.Value`/`KeyValuePair.Value` не давали ложных срабатываний; ложные — в исключения.
   - R2 `#if`/`#elif` с `REVIT`/версией — только в `Core/RevitCompat.cs` и `Core/RevitIds.cs`.
   - R3 каждый `*.cs` из области есть в `<Compile Include>` `PluginForRevit2022.csproj`, и каждый `Compile Include` существует на диске.
   - R4 множество имён MCP-инструментов в `Mcp/McpCommandExecutor.cs` (`Register(...)`) совпадает с `McpServer/tools.json` (`name`), разница печатается в обе стороны.
   - R5 нет `.Commit();` / `.Assimilate();` без проверки статуса вне `Core/RevitTransactions.cs`. **Известные нарушения:** `RouteLengthCalculator.cs` ~2641, ~2982, ~4181 — отладочные `VisualizeGap`, `VisualizeGraph`, `VisualizeGraphWithCircles` и `TestVisualizeFullGraph`. Аудит подтвердил, что это мёртвый код (не вызывается). Удалить эти четыре метода (проверь `rg` по всему репозиторию, включая `Tests/`), а не вносить в исключения.
   - R6 нет `Math.Ceiling`/`Math.Round` в `Core/CableJournal/**` и в `*Journal*`/`*Cable*` вне `Core/Rounding.cs` (после ideas-01). `Math.Round` где угодно — только с явным `MidpointRounding`.
   - R7 нет пустого `catch { }` / `catch (Exception) { }` без записи в лог или `throw` (учти комментарии внутри как «пусто», если нет кода). Существующие обоснованные места (`PluginLog.Write`, `PluginLog.Cleanup`) — в исключения.
   - R8 (только предупреждение, код возврата не меняет): повтор правил, вынесенных аудитом в одно место — разбор «прибор.линия» вне `Core/LineGrouping.cs`, сравнение «Комментариев» (`Trim`/`ToUpper` рядом с `Комментари`) вне `Core/CommentsKey.cs`, списки категорий устройств систем вне `Core/DeviceCategories.cs`, `ProjectElevation`/`Level.Elevation` для «этажа устройства» вне `Core/ElementLevels.cs` и RLC. Печатать как «проверь вручную».
4. Исключения: `Tests\RepositoryRules\exceptions.txt`, строка `правило | путь | причина`. Без причины строка — ошибка. Не использовать исключения, чтобы спрятать настоящие нарушения: нарушения, найденные при первом прогоне, **исправить в этой задаче**; в исключения — только ложные срабатывания и крупные переделки (каждую перечислить в отчёте с оценкой объёма).
5. Код возврата 0 / 1, вывод на русском, итог «нарушений: N». Время работы — секунды.
6. Добавить строку в таблицу «Тесты и сборка» `docs/architecture.md` и в раздел «Сборка и проверки» `CLAUDE.md` (одна строка, CLAUDE.md держать минимальным).

## Приёмка

- `powershell -File Tests\RepositoryRules\run-smoke.ps1` → 0 нарушений на текущем коде.
- Намеренная порча (временно добавить `x.IntegerValue` в любой Core-файл) → скрипт падает с этим файлом и строкой; порчу откатить.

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
