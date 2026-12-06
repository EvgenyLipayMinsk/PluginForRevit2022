# Codex 04. Общая обёртка транзакции: проверять Start/Commit и честно сообщать результат

## Цель

Несколько операций не проверяют статус транзакции или не показывают ошибки и сообщают «записано», хотя Revit откатил изменения. Нужна одна общая обёртка для `Transaction`, `SubTransaction` и `TransactionGroup`, которая проверяет `Start` и `Commit`/`Assimilate` и бросает понятное исключение. На неё нужно перевести перечисленные места, а отчёты (MCP-результат и окна ленты) должны соответствовать тому, что реально применено.

## Подготовка

Прочитай `CLAUDE.md`, `AGENTS.md`, `WORKFLOW.md`, `docs/architecture.md`. Если есть `docs/handoff.md`, начни с него. Ветка `fix/critical-issues` с незакоммиченными правками, чужое не откатывай. Строки указаны на 2026-12-06, перед правкой сверь их.

## Что уже есть

Есть четыре похожих помощника: `Core/OpsCommon.cs:35` (`Finish`), `Core/DeviceLineOperations.cs:650` (`Finish` с failures), `Core/ViewGraphicsOperations.cs:747` (`Commit`), `Core/DimensionOperations.cs:801` (`Finish` с created). Все проверяют `Commit() != Committed`. Новая обёртка должна их заменить или стать для них общей основой.

## Найденные места (перепроверено)

- **V8.** `CmdWorksetComments.cs:80–102`, `WorksetCommentOperations.Apply`. При `failures.Count > 0` выполняется `RollBack`, но возвращается `written` как будто записано. Окно `:254–258` не смотрит `result.failures` и пишет «Записано по наборам: N».
- **V9.** `Core/ZkpsOperations.cs:196–206`: `else transaction.Commit();` без проверки статуса, `ModelEditAccess` не вызывается. Итоговое сообщение `:224–226` говорит «Записано ARBM_ЗКПС» даже после отката Revit. Для совместной работы используй `ModelEditAccess.Require(doc, ids)` (`Core/ModelEditAccess.cs:36`) до `Start`, как в `DeviceLineOperations.cs:423`.
- **S6.** Непроверенный `Commit()`:
  - `Core/ElementEditOperations.cs:165`: копирование на виды внутри группы. При ошибке Commit вид должен попасть в `results` с `error`.
  - `Core/DimensionOperations.cs:741` (`setup`) и `:775` (`cleanup`).
  - `Core/SelectionOperations.cs:61` и `:87`: временное скрытие или изоляция.
  - `Core/Clashes/ClashRevit.cs:174`, `:548`, `:608`: вид коллизии.
  - `CmdPlaceDetectors.cs:57`: рабочая плоскость.
  - `CmdMarkDevices.cs:218–228`: подсветка `paintStep`. Здесь ещё и `catch (Exception)` без лога. Ошибка должна уйти в `PluginLog` (поведение «выделение без подсветки» сохранить).
  - `SubTransaction.Commit()` без проверки: `Core/CleanupOperations.cs:194`, `Core/DimensionOperations.cs:632`, `Core/ModelCheckOperations.cs:118`, `Core/SheetOperations.cs:275`.
- **S7.** `Core/ProjectInfoOperations.cs:199–210`, `manage_links`. Результат `RevitLinkType.Reload()` игнорируется, статус всегда `done`. Нужно читать `LinkLoadResult.LoadResult`: успех только для `LinkLoadResultType.LinkLoaded`, иначе `failed: <тип>`. Сверь члены `LinkLoadResult` во всех версиях 2021–2024.
- Находку про `RouteLengthCalculator.cs` (`VisualizeGap`, `VisualizeGraph`, `VisualizeGraphWithCircles`) подтверждаю, но это мёртвый отладочный код: первые два метода не вызываются, третий вызывает только неиспользуемый `TestVisualizeFullGraph`. Файл сейчас правит исполнитель пункта 1 (строки смещаются), **не трогать**. Отметь в отчёте.

## Требуемое поведение

1. Новый файл `Core/RevitTransactions.cs`, добавить в csproj. Например: `Start(Transaction)`, `CommitOrThrow(Transaction)`, `CommitOrThrow(SubTransaction)`, `AssimilateOrThrow(TransactionGroup)` и `Finish(Transaction, bool dryRun, ICollection<string> failures)` с понятными русскими текстами («Revit не применил изменения: статус X»). Если `Start` вернул не `Started`, это тоже ошибка. Состав API можно выбрать иначе, но он должен быть единым.
2. Переведи на обёртку все места из списка и четыре существующих помощника. Поведение помощников должно сохраниться: dryRun → RollBack, failures → RollBack + исключение.
3. `WorksetCommentOperations.Apply`: при откате `written = 0` и `failures` в результате. Окно при `failures.Count > 0` показывает предупреждение со списком (до 15 строк) и не пишет «Записано». `NestedCommentOperations.Sync` вызывается после записи по наборам только при успехе.
4. ZKPS: при откате `changed = cleared = 0`, сообщение «ЗКПС не записаны: …». Занятые элементы перечисляются, как в `DeviceLineOperations`.
5. Не открывай вложенную `Transaction`: перед заменой проверь вызываемые функции.

## Ограничения CLAUDE.md

- `ElementId` только через `RevitIds`. Код, зависящий от версии, только в `Core/RevitCompat.cs`. Параметры писать через `RevitText.TrySet`. «Комментарии» не затирать пустым.
- MCP: `dryRun=true` по умолчанию. Если меняется схема, обнови `tools.json`.
- Исключения не глотать. Решение общее, а не точечное.

## Что НЕ трогать

- `RouteLengthCalculator.cs` и всё, что относится к пункту 1.
- Логику маркировки «всё или ничего» в `DeviceMarkingOperations.cs:387–419`: она уже проверяет статусы. Её можно перевести на обёртку только без изменения поведения.
- `IFailuresPreprocessor` не добавлять. Это отдельный вопрос, см. раздел «Предположения» в аудите.

## Критерии приёмки

- `rg -n "\.Commit\(\);" -g '!Archive/**' -g '!Tests/**'` находит только `RouteLengthCalculator.cs`.
- Комментарии по наборам: если хотя бы один элемент не записался (например, параметр только для чтения), окно не говорит «Записано», а Ctrl+Z не нужен.
- `assign_zkps dryRun=false` при занятом другим пользователем элементе сообщает о блокировке и ничего не пишет.
- `manage_links action=reload` для недоступного файла связи возвращает `failed`.

## Проверки

- Сборка под версию Revit, которую назовёт пользователь, затем `Tests\McpDiagnostics\run-smoke.ps1` и `Tests\ClashScreenshots\run-smoke.ps1` (затронут `ClashRevit` через общий код).
- Если меняется `tools.json`: `node Tests\McpDiagnostics\schema-smoke.mjs "<полный путь>"`.
- Ручные сценарии в Revit для каждого критерия.

## Порядок работы и запреты

- Перед тестовой сборкой спроси версию Revit. Перед приёмкой собери `Release R2021…R2024`.
- Коммит, push и MSI только по прямой команде. При нехватке лимита запиши `docs/handoff.md`.

## Формат отчёта

Список заменённых мест (файл:строка до и после). API обёртки. Какие конфигурации реально собраны. Какие smoke-тесты запущены и их итог. Какие сценарии проверены в Revit. Что не запускалось — так и написать, ничего не утверждать без запуска.
