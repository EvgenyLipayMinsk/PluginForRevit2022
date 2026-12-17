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


---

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


---

# Codex ideas-01. Единое округление длин и сечений с допуском

## Цель

Голый `Math.Ceiling` поверх `double` даёт лишний метр: `50 * 1.3 = 65.00000000000001` → 66 м вместо 65. Так же ведёт себя 1,1 и другие запасы. Нужна одна точка округления для длин кабеля и сечений, с допуском на двоичную погрешность, и перевод на неё всех сборщиков журнала.

## Образец

`D:\Visual Studio\new\src\AerBIM.Acs.Core\Domain\Rounding.cs:37–68`: сначала `Math.Round(x, 6, AwayFromZero)` (срез хвоста ~1 мкм), потом `Math.Ceiling`; проверка NaN/∞/минуса; `−0` → `+0`.

## Где сейчас (перепроверено 2026-12-06)

- `Core/CableJournal/Systems/Aps/ApsCableRecordBuilder.cs:190, 232, 274` — `Math.Ceiling(lengthMeters)`.
- `Core/CableJournal/Systems/Security/SecurityCableRecordBuilder.cs:205, 228, 252` — `Math.Ceiling(... * correctionFactor)`.
- `Core/CableJournal/Systems/Souye/SouyeCableRecordBuilder.cs:509, 534, 539` — `Math.Ceiling(raw * _correctionFactor)`.
- `Core/CableJournal/Systems/Souye/SouyeCableSpec.cs:147` — сечение `Math.Ceiling(x * 100) / 100`.
- Проверь `rg -n "Math\.(Ceiling|Round)" -g '!Archive/**'`: в КЖ, `CableJournalOperations`, `JournalReviewOperations`, окнах могут быть ещё места с длинами. Геометрические `Floor/Ceiling` в `DeviceMarkingOperations.cs` (разбиение на ряды и отрезки) — не длины журнала, их не трогать, но см. ideas-03 (исключения).

## Решения пользователя

1. Длина: вверх до целого метра с допуском 1 мкм — одинаково в АПС, СОТС, СОУЭ. Коэффициент запаса умножается до округления.
2. Сечение СОУЭ: остаётся округление **вверх** до 0,01 (запас), но с тем же приёмом допуска: ровно 1,1 не превращается в 1,11.
3. Формат строки `Length` (`ToString("F2")`) не менять: после аудита 5 Excel получает длину числом через разбор этой строки (`CableRecord.TryGetLength`), формат — часть контракта.

## Требуемое поведение

1. Новый `Core/Rounding.cs` (`internal static class Rounding`): `CableLengthM(double meters)` и `CrossSectionUp(double mm2)`. Невалидный вход (NaN, ∞, < 0) → `ArgumentOutOfRangeException` с русским текстом. Имена можно выбрать иначе, но два метода и одна точка.
2. Все места из списка и найденные `rg` длины КЖ перевести на `Rounding`. Поведение вне погрешности не меняется (55,0001 → 56).
3. `explain_cable_length` / `explain_souye_pair_length`: `roundedLengthM` считать тем же методом.
4. Добавить `Core/Rounding.cs` в csproj и в таблицу `docs/architecture.md`.

## Тесты

В `Tests\CableJournalForms\FormSmoke.cs` (или отдельный маленький smoke в том же `run-smoke.ps1`) проверки: `50*1.1→55`, `50*1.3→65`, `55.0001→56`, `0→0`, `-0→+0`, NaN → исключение; сечение `1.1→1.1`, `0.076→0.08`, `0.005→0.01`, `0.0700000001→0.07`.

## Что НЕ трогать

- `RouteLengthCalculator.cs` (граф): длины в футах там не округляются, и это правильно.
- Формат вывода и столбцы Excel.

## Приёмка

- `rg -n "Math\.Ceiling" Core/CableJournal` ничего не находит, кроме `Core/Rounding.cs` (если файл положен в `Core/`, то и там пусто).
- Smoke-тесты проходят. Журнал АПС на тестовой модели: длины, раньше дававшие «лишний метр» на круглых значениях, теперь совпадают с ручным расчётом.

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


---

# Codex ideas-06. Единый естественный порядок марок, линий и листов

## Цель

«…2» должно идти раньше «…10», результат не должен зависеть от культуры Windows и от порядка входа. Сейчас есть локальный `NaturalComparer` в `Core/RenameOperations.cs:381–403` (`long.Parse`, `CurrentCultureIgnoreCase`, нет полного порядка: «АР-01» и «АР-1» равны) и сортировки `StringComparer.CurrentCultureIgnoreCase`/`Ordinal` в других местах.

## Образец

`D:\Visual Studio\new\src\AerBIM.Acs.Core\Domain\MarkComparer.cs:41–91`: группы цифр сравниваются как числа без перевода в `long` (по длине без ведущих нулей, затем по цифрам), только ASCII `0–9`, пустые/`null` — в конце, при равенстве — `CompareOrdinal`, чтобы порядок был полным.

## Решение пользователя

Один компаратор; числа — как числа; **без учёта регистра** (для букв — `char.ToUpperInvariant`, без культуры); при полном равенстве — ordinal по исходным строкам.

## Требуемое поведение

1. Новый `Core/NaturalOrder.cs`: `internal sealed class NaturalOrder : IComparer<string>`, `NaturalOrder.Instance`. Без `Regex` и `long.Parse`.
2. Заменить `RenameOperations.NaturalComparer` (удалить класс), места `:266, :271–272`.
3. Найди через `rg` сортировки **человекочитаемых обозначений**: марки устройств, ключи/имена линий («прибор.линия»), номера и имена листов и видов, имена стоек/контроллеров в КЖ (`JournalFormExporter.cs:82` `ControllerName`), списки в окнах диспетчера линий и маркировки, MCP-выдача списков линий (`list_marked_lines`). Переведи на `NaturalOrder.Instance`.
4. **Не** менять сортировки служебных ключей: `UniqueId` (`DeviceLineOperations.cs:392`, это детерминированный выбор), GUID, пути файлов, словари. Имена семейств (`MarkingSettings.cs:522, 537`) — перевести (это тоже список для человека).
5. Если сортировка влияет на порядок строк журнала или нумерацию — перечисли в отчёте, что меняется в выходе.

## Тесты

Smoke (в `Tests\CableJournalForms\FormSmoke.cs` или отдельный): `ТД8.1.1.2 < ТД8.1.1.10`, `АР-2 < АР-10`, `ар-2` и `АР-2` рядом, `АР-01` и `АР-1` не равны и порядок стабилен, `""`/`null` в конце, число из 30 цифр без исключения, результат одинаков при `CultureInfo.CurrentCulture = tr-TR`.

## Приёмка

- Класс `NaturalComparer` исчез, `rg -n "CurrentCultureIgnoreCase" Core` в сортировках обозначений пуст (перечисли оставшиеся и почему).
- Smoke проходит.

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


---

# Codex ideas-02. Загрузка зависимостей из папки плагина (AssemblyResolve)

## Цель

Revit не читает `.config` надстройки, поэтому `bindingRedirect` для нас не работает. Мы поставляем `System.Memory` 4.5.5 (сборка 4.0.1.2), `System.Runtime.CompilerServices.Unsafe` 4.5.3, `System.Buffers`, `System.Numerics.Vectors`, `Microsoft.IO.RecyclableMemoryStream`, `EPPlus` 8, а Revit 2024 держит у себя более старые `System.Memory`/`Unsafe`. Возможен `FileNotFoundException`/`FileLoadException` при выгрузке Excel. Ставим защиту превентивно (решение пользователя).

## Образец

`D:\Visual Studio\new\src\AerBIM.Acs.App\Infrastructure\DependencyResolver.cs:40–104`, порядок вызова — `AcsApplication.cs:44–64`. Суть: подписка на `AppDomain.CurrentDomain.AssemblyResolve`; если запрошенное имя `<Name>.dll` лежит в папке нашей сборки — вернуть уже загруженную копию из этой папки или `Assembly.LoadFrom`; чужие сборки не трогать; ресурсы (`*.resources`) не обрабатывать.

## Требуемое поведение

1. Новый `Core/DependencyResolver.cs` (`internal static class`), идемпотентный `Register()`. Без внешних зависимостей, кроме `System`/`System.IO`/`System.Reflection`.
2. `App.OnStartup`: **первой строкой** `DependencyResolver.Register();`, остальное тело вынести в отдельный метод (например `StartUp(application)`), чтобы JIT не тянул типы EPPlus и др. до регистрации. Метод пометить `[MethodImpl(MethodImplOptions.NoInlining)]`.
3. Каждая подмена пишется в `PluginLog.Info("dependency.resolved", "<имя> <версия загружена> (запрошена <версия>)")` без полного пути. Ошибка внутри обработчика не должна ронять Revit: залогировать и вернуть `null`.
4. Проверь, что все DLL из `packages` реально копируются в `bin\<Configuration>\` и в MSI (`Installer\*.wxs`/скрипт). Если какой-то не попадает в MSI — перечисли в отчёте, MSI не собирай.
5. csproj и `docs/architecture.md`.

## Что НЕ трогать

- Версии NuGet-пакетов. `packages.config`.
- MCP-сервер Node.js.

## Приёмка и проверки

- Сборка `Release R2021` (тест) и `Release R2024` (обязательно для этого пункта).
- Ручной сценарий для пользователя: Revit 2024, выгрузка КЖ АПС в Excel, затем `CmdSaveLog` — в логе нет `command.crash` с `FileLoadException`; записи `dependency.resolved` перечислить в отчёте (их может и не быть — это нормально).
- `Tests\CableJournalForms\run-smoke.ps1` проходит.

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


---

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
   - `RevitTransactionException` из `Core/RevitTransactions.cs` (вводится в ideas-04) → Warn `command.notcommitted`, `Cancelled`;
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


---

# Codex ideas-07. Статус чтения профиля маркировки и список подменённых полей

## Цель

Пользователь должен видеть, что именно прочитано из профиля, а что подменено умолчанием, и не должен затирать профиль, сохранённый более новой версией плагина.

## Что есть (перепроверено 2026-12-06)

- Локальный профиль: `Core/MarkingSettings.cs:321–342` `Parse` (после аудита 6/7 файл вырос; сверь, что `Merge`/`Select`/`Export` из аудита не теряют новое поле `SchemaVersion`). Нет `Families` → исключение «Файл профиля не прочитан»; `LastMarking`, `Journal`, `LevelFloors`, `WorksetComments` при `null` молча заменяются пустыми/умолчаниями. Поля внутри `JournalSettings` (`ApsPercent`=30, `SecurityPercent`=30, `SouyePercent`=40, `LineReserveM`, `FloorParameter`, …) при отсутствии в JSON тоже молча берут умолчания `JavaScriptSerializer`.
- Проектный профиль: `Core/MarkingSettings.Project.cs:68–87` `ReadProject` (Extensible Storage, поле `Settings` JSON + `Revision`). Повреждённый → `InvalidOperationException`, два профиля → исключение с ID.
- Версии схемы JSON нет.

## Образец

`D:\Visual Studio\new\src\AerBIM.Acs.Revit\Storage\ProjectSettingsStorage.cs:39–62` (статус чтения: нет / ок / повреждён / новее) и `StorageGuard.cs:37–49` (список замен).

## Решения пользователя

1. Статус: `Missing`, `Ok`, `Corrupt`, `Newer` + список подменённых полей (`Journal.SouyePercent → 40` и т.п.).
2. Показывать в окне «Настройки маркировки» (`CmdMarkingSettings.cs`) и писать в `PluginLog` (`settings.read`, уровень Warn при заменах/Newer/Corrupt).
3. `Newer` (схема в файле больше, чем знает плагин): **читать с предупреждением и запрещать сохранение** из этой версии — понятное сообщение «Профиль сохранён более новой версией AerBIM Manager (схема N). Обновите плагин, чтобы менять его».
4. `Corrupt` проектного профиля — **остановка команды остаётся**, текст ошибки дополняется статусом и перечнем отсутствующих/битых полей.

## Требуемое поведение

1. Поле `SchemaVersion` в `MarkingAccount` (int). Константа текущей версии в `MarkingSettings` (например 2; отсутствует в файле → считается 1). При записи всегда пишется текущая.
2. Тип результата чтения (например `SettingsReadReport { Status, SchemaVersion, List<string> Defaults }`) для локального и проектного профиля. Список замен строится сравнением ключей исходного JSON (`JavaScriptSerializer().DeserializeObject` → словарь) с ожидаемыми свойствами `MarkingAccount` и `JournalSettings`; вложенные — через точку.
3. `ReadProject`/`Parse` возвращают отчёт рядом с профилем; публичное API, которым пользуются команды и MCP, сохранить (добавить, не ломать).
4. Сохранение (`WriteFile`, `SaveProject`, `PublishProject`, MCP `set_marking_settings dryRun=false`) при `Newer` → исключение с текстом из п.3. MCP `get_marking_settings` возвращает `settingsStatus` и `defaults`; схему обновить в `tools.json`, прогнать `schema-smoke.mjs`.
5. Окно настроек: строка состояния «Профиль: проект, редакция N · подставлены умолчания: …» (до 5 полей, далее «и ещё K»), при `Newer` — кнопки сохранения недоступны с подсказкой.

## Что НЕ трогать

Формат хранения в Extensible Storage (GUID схемы, поля `Settings`/`Revision`). Логику `ModelScope`. Решения аудита 6/7 по `MarkingSettings.cs` (выполнены раньше) — не откатывать.

## Приёмка

- Профиль без `Journal.SouyePercent` → окно и лог показывают замену на 40.
- Профиль с `SchemaVersion: 99` → читается, предупреждение, сохранение запрещено и в окне, и через MCP.
- Битый JSON проектного профиля → команда останавливается, текст содержит статус и поле.
- `node Tests\McpDiagnostics\schema-smoke.mjs "<путь>"` проходит.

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


---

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


---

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
