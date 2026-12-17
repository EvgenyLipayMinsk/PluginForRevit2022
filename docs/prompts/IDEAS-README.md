# Промты для Codex: идеи из соседних проектов, пункты 1–8

Источник: `docs/ideas-2026-12-06.md` (таблица «Что взять»). Образцы — `D:\Visual Studio\new` (AerBIM.Acs). Код new делается в партнёрстве с Sigur: берём подходы, реализацию пишем свою. Решения приняты с пользователем 2026-12-06 (16 вопросов).

## Индекс

| Файл | Пункт | Суть | Объём |
|---|---|---|---|
| `ideas-01-rounding.md` | 1 | `Core/Rounding.cs`: длина вверх до метра с допуском 1 мкм, сечение СОУЭ вверх до 0,01 с допуском | низкий |
| `ideas-02-dependency-resolver.md` | 2 | `AssemblyResolve` из папки плагина, первая строка `OnStartup` | низкий |
| `ideas-03-repository-rules.md` | 3 | `Tests\RepositoryRules\run-smoke.ps1`: правила CLAUDE.md без сборки | низкий–средний |
| `ideas-04-transaction-addendum.md` | 4 | Дополнение к `codex-04` аудита: `using` + откат в `Dispose` + лог | низкий |
| `ideas-05-command-log.md` | 5 | Отмена = `command.cancel`/`Cancelled`, исходы команды в логе | средний |
| `ideas-06-mark-comparer.md` | 6 | `Core/NaturalOrder.cs` вместо локального `NaturalComparer` и культурных сортировок | низкий |
| `ideas-07-settings-status.md` | 7 | Статус профиля (нет/ок/повреждён/новее), список умолчаний, запрет записи «новее» | средний |
| `ideas-08-length-origin.md` | 8 | `LengthRule` + `CorrectionFactor` в `CableRecord`, единый формат `explain_*` | низкий–средний |

## Когда и в каком порядке

Серия аудита завершена (коммит f313242 в `fix/critical-issues`, отчёт `docs/report-2026-12-06.md`, ревью `docs/review-2026-12-06.md`). Промты сверены с кодом после аудита 2026-12-06 вечером. Запускать в той же рабочей копии, последовательно, одним исполнителем:

**04 (вместе с codex-04, если тот ещё не сделан) → 01 → 06 → 02 → 05 → 07 → 08 → 03.**

- 04 первым: доработка готового `Core/RevitTransactions.cs` (тип ошибки `RevitTransactionException` + `using`-обёртка).
- 01 раньше 08 (08 заполняет поля рядом с `Rounding`).
- 05 после 04 (ловит исключение «не зафиксировано» из `RevitTransactions`).
- 03 последним: правила R5/R6 проверяют результат 04 и 01.

## Карта пересечений

| Пункт | Основные файлы | Пересекается с |
|---|---|---|
| 01 | новый `Core/Rounding.cs`, `Aps/Security/SouyeCableRecordBuilder.cs`, `SouyeCableSpec.cs`, `CableJournalOperations.cs` (explain), smoke КЖ | аудит 1, 5, 09c (те же сборщики); 08 |
| 02 | новый `Core/DependencyResolver.cs`, `App.cs` (`OnStartup`) | нет |
| 03 | новая `Tests\RepositoryRules\`, `CLAUDE.md`, `architecture.md`; правки нарушений по всему Core | всё (последним) |
| 04 | `Core/RevitTransactions.cs` и его вызовы | аудит 04, 8; 05 |
| 05 | `CmdGuarded.cs`, `App.cs` (список команд), `Cmd*.cs` (catch отмены) | аудит 8 (`SessionWindows` в `CmdGuarded`); 02 (`App.cs`, другой участок) |
| 06 | новый `Core/NaturalOrder.cs`, `RenameOperations.cs`, `JournalFormExporter.cs:64`, `MarkingSettings.cs:446,465`, окна линий | аудит 5 (`JournalFormExporter`), 6/7/09a (`MarkingSettings`) |
| 07 | `MarkingSettings.cs`, `MarkingSettings.Project.cs`, `CmdMarkingSettings.cs`, `McpCommandExecutor.cs`, `tools.json` | аудит 6, 7, 09a; 06 |
| 08 | `CableRecord.cs`, сборщики КЖ, `JournalReviewOperations.cs`/`CableJournalOperations.cs`, `tools.json` | 01; аудит 1 |

## Принятые решения (пользователь, 2026-12-06)

1. Пункт 4 не отдельной задачей, а дополнением к codex-04 аудита.
2. Серия запускается после аудита, последовательно, в той же рабочей копии.
3. Порядок — как выше.
4. Длина: вверх до метра с допуском 1 мкм везде; формат строки `F2` не менять.
5. Сечение СОУЭ: вверх до 0,01 с допуском.
6. Один естественный компаратор: числа как числа, без учёта регистра, независим от культуры, полный порядок.
7. `DependencyResolver` ставить сразу; проверка — выгрузка КЖ в Excel в Revit 2024.
8. Отмена → `command.cancel` и `Cancelled`; имя документа в логе оставить.
9. Статус профиля и список подменённых полей — в окне настроек и в логе.
10. Происхождение длины — минимально, без `Derived<T>`.
11. Тесты-правила — smoke без сборки и без xUnit; нарушения исправлять в серии, крупные — в `exceptions.txt` с причиной.
12. Формат — как в аудите: файл на пункт, сводный `IDEAS-ALL.md`, этот README.
13. Тестовая сборка — Revit 2021; пункт 2 дополнительно в 2024; перед приёмкой все четыре.
14. Профиль «новее плагина»: читать с предупреждением, сохранять запрещено.
15. Повреждённый проектный профиль: остановка команды остаётся, текст ошибки подробнее.
16. Промт аудита не правится; `ideas-04` — дополнение.

## Общее для всех промтов

Перед тестовой сборкой — `Release R2021`, перед приёмкой — `Release R2021…R2024`. Коммит, push и MSI только по прямой команде. В отчёте — только реально запущенные сборки и тесты.
