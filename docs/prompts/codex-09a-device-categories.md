# Codex 09a. Категории устройств систем в одном месте

Часть пункта 9 аудита. Порядок под-промтов: **09a категории → 09b «прибор.линия» → 09c Trim «Комментариев» → 09d уровень/этаж**. 09a и 09b независимы и дают безопасный рефакторинг. 09c и 09d меняют поведение и затрагивают `RouteLengthCalculator.cs`, поэтому их запускают после пункта 1.

## Цель

Списки категорий Revit для устройств АПС, СОТС и СОУЭ и для приборов повторяются примерно в десяти местах. Если добавить категорию в одном месте и забыть в другом, маркировка, диспетчер линий, проверки и КЖ начнут видеть разные множества устройств. Нужен один источник: статический класс с наборами категорий по системам. Все перечисленные места должны ссылаться на него. Поведение не меняется: это чистый рефакторинг.

## Подготовка

Прочитай `CLAUDE.md`, `AGENTS.md`, `WORKFLOW.md`, `docs/architecture.md`. Если есть `docs/handoff.md`, начни с него. Ветка `fix/critical-issues` с незакоммиченными правками, чужое не откатывай. Строки указаны на 2026-12-06, сверь их через `rg -n "OST_(DataDevices|FireAlarmDevices|NurseCallDevices|ElectricalEquipment)"`.

## Где сейчас (перепроверено)

Устройства линий всех систем {Data, FireAlarm, NurseCall}:
- `Core/DeviceLineOperations.cs:669`, `AllDevices`;
- `Core/MarkingSettings.cs:441` (`ForDocument`) и `:483`;
- `CmdDeviceLine.cs:19–22`, `LineDeviceFilter.Categories`;
- `CmdMarkDevices.cs:271–272`.

По системам: АПС = {Data, FireAlarm}, СОТС = {Data}, СОУЭ = {NurseCall}:
- `CmdMarkDevices.cs:345–347`, `CategoryFilter` по системе;
- `CmdGuarded.cs:148–160`, `MarkingBindings`, прибор = `OST_ElectricalEquipment`;
- `Core/LineAssignmentOperations.cs:62`, `Core/JournalLevelCheck.cs:38`, `Core/ZkpsOperations.cs:51`: АПС;
- `Core/CableJournal/Systems/Aps/ApsDataCollector.cs:147,168`, `Security/SecurityDataCollector.cs:123,319`, `Souye/SouyeDataCollector.cs:91`.

Прибор = `OST_ElectricalEquipment`: `DeviceMarkingOperations.cs:325,500`, `SouyeLineIdentity.cs:66,104`, `LineConnectionOrder.cs:400`, `LineAssignmentOperations.cs:48`, сборщики КЖ.

Особый случай: «прочие слаботочные» в `MarkingSettings.cs:455–460` (`OtherCategoryFamilies`). Это список того, что маркировка **не** берёт. Перенеси его в тот же класс под отдельным именем.

Не устройства, не трогать: `CommentsFilter.cs:105–111` (фильтр КЖ, включает приборы и трассы), `ClashOperations.cs:32`, `AnnotationOperations.cs:15,265`, `PluginParameterCheck.cs:43–48` (привязки параметров), `DetectorPlacementOperations`/`DetectorCheckOperations` (только извещатели).

## Требуемое поведение

1. Новый `Core/DeviceCategories.cs` (добавить в csproj), например:
   - `Aps`, `Security`, `Souye`: `IReadOnlyList<BuiltInCategory>`;
   - `LineDevices`: объединение трёх списков в текущем порядке;
   - `Controller = OST_ElectricalEquipment`;
   - `UnmarkedLowCurrent`;
   - `For(string system)`: `aps|security|souye`, для другого значения `ArgumentException`;
   - `IsLineDevice(Element)`.

   Сравнение категорий через `RevitIds.IdOf(category.Id)`, без `.IntegerValue`.
2. Перевести все места из списков «устройства линий», «по системам» и «прибор» на этот класс. Порядок категорий в фильтрах сохранить там, где он влияет на порядок обхода.
3. В КЖ-сборщиках заменить только литералы категорий. Логику сбора не менять.
4. Обнови `docs/architecture.md`: строка о `DeviceCategories.cs` в таблице Core.

## Ограничения CLAUDE.md

- `ElementId` только через `RevitIds`. Код, зависящий от версии, только в `RevitCompat`. Новый `.cs` добавить в csproj.
- Это рефакторинг: если обнаружишь несовпадающие списки, которые выглядят как ошибка, **не исправляй молча**. Перечисли их в отчёте как вопрос.

## Что НЕ трогать

- `RouteLengthCalculator.cs` (пункт 1) и `CableWalk.cs`.
- Категории трасс (`OST_MechanicalEquipment`) и аннотаций.
- Любое поведение маркировки, КЖ и проверок.

## Критерии приёмки

- `rg -n "OST_DataDevices|OST_FireAlarmDevices|OST_NurseCallDevices" -g '!Archive/**' -g '!Tests/**'` находит литералы только в `DeviceCategories.cs` и в местах из списка «не трогать».
- Сборка без новых предупреждений.
- Smoke-тесты проходят как до изменений.

## Проверки

- Сборка под версию Revit, которую назовёт пользователь. Затем `Tests\CableJournalForms\run-smoke.ps1` и `Tests\McpDiagnostics\run-smoke.ps1`.
- Ручная регрессия в Revit: маркировка АПС, СОТС и СОУЭ по одной линии, «Добавить в линию», КЖ АПС. Результат должен совпасть с результатом до изменений (сравнить MCP `list_marked_lines` и число строк КЖ).

## Порядок работы и запреты

- Перед тестовой сборкой спроси версию Revit. Перед приёмкой собери `Release R2021…R2024`.
- Коммит, push и MSI только по прямой команде. При нехватке лимита запиши `docs/handoff.md`.

## Формат отчёта

Список заменённых мест. Найденные расхождения (как вопросы). Какие конфигурации реально собраны. Какие тесты запущены и их итог. Ручная регрессия. Что не запускалось — так и написать, ничего не утверждать без запуска.
