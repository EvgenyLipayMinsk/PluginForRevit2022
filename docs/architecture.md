# Карта кода AerBIM Manager

Обновляй этот файл при добавлении модуля или смене связей. Здесь только навигация; правила разработки в `CLAUDE.md`.

## Дерево модулей

```
App.cs                 запуск плагина, лента, запуск журнала ID и MCP
CmdGuarded.cs          обёртки Guard* для команд: профиль маркировки, проверка параметров проекта
Cmd*.cs                команды ленты; часть окон и логики лежит прямо в них
Core/                  логика: *Operations.cs по темам (виды, листы, элементы, помещения, MCP)
  CableJournal/        кабельный журнал (namespace ARBM.CableJournalExporter)
    Commands/          команды выгрузки КЖ: АПС, СОТС, СОУЭ
    Systems/Aps|Security|Souye/  сбор, разбор, проверка и сборка записей по системам
    Services/          расчёт трасс, Excel, шаблоны, лог выполнения
    Models, Filters, Monitoring/  модели данных, фильтр «Комментарии», отмена
  Clashes/             отчёты Navisworks, статусы, Excel, скриншоты, журнал замены ID лотков
Mcp/                   WebSocket-сервер и выполнение MCP-команд внутри Revit
McpServer/             Node.js: stdio-сервер MCP (index.js), схемы инструментов (tools.json)
UI/                    окна WPF, значки ленты, оформление
Resourses/             ФОП и шаблон журнала
Installer/             манифест .addin, WiX, сборка MSI
Tests/                 smoke-тесты вне Revit
Archive/               старый код
.codex/, .agents/      профили агентов и навыки AerBIM (процесс: WORKFLOW.md)
```

## Ключевые файлы Core

| Файл | Назначение |
|---|---|
| `CableJournal/Services/RouteLengthCalculator*.cs` | граф трасс и длины кабеля (основной файл около 4000 строк) |
| `CableWalk.cs` | порядок устройств по ходу кабеля, межэтажные переходы |
| `DeviceCategories.cs` | общие категории устройств АПС, СОТС, СОУЭ и приборов |
| `DeviceMarkingOperations.cs` | маркировка устройств и линий |
| `DeviceLineOperations.cs` | размеченные линии: состав, вставка, удаление, сохранённый порядок |
| `LineConnectionOrder.cs`, `ApsAddressBlock.cs`, `PlanConnectionOrder.cs` | порядок подключения, блоки адресов, черновой обход по плану |
| `SouyeLineIdentity.cs` | идентификация линий СОУЭ |
| `MarkingSettings*.cs` | настройки маркировки и запасов, профиль проекта |
| `CableJournalOperations.cs`, `JournalReviewOperations.cs` | КЖ для MCP: выгрузка, объяснение длины, сверка с моделью |
| `CableDiagnosticsOperations.cs`, `JournalLevelCheck.cs`, `ProjectCheckOperations.cs` | диагностика трасс, линий, уровней и проекта |
| `PluginParameterCheck.cs`, `SharedParameterOperations.cs` | параметры плагина и ФОП |
| `RevitCompat.cs`, `RevitIds.cs`, `RevitText.cs`, `ViewSession.cs` | совместимость версий, ElementId, запись параметров, работа с видом |
| `PluginLog.cs` | общий лог плагина |
| `DeviceCategories.cs`, `LineGrouping.cs`, `CommentsKey.cs`, `ElementLevels.cs` | единые правила: категории устройств систем, разбор «прибор.линия», сравнение «Комментариев», уровень элемента для графа (порядок источников в шапке `ElementLevels`) |
| `ModelEditAccess.cs` | доступ к элементам в совместной работе перед транзакцией |
| `SouyeRouteJointDiagnostics.cs` | диагностика стыков трасс СОУЭ |
| `DiagnosticFiles.cs` | запись диагностических файлов с защитой от перезаписи |
| `LineAssignmentOperations.cs`, `ZkpsOperations.cs`, `NestedCommentOperations.cs` | отнесение устройств к линиям, ЗКПС, комментарии вложенных семейств |

Аудит и идеи для доработок: `docs/audit-2026-12-06.md`, `docs/ideas-2026-12-06.md`.

## Точки входа: лента (`App.cs`)

| Панель | Команда | Файл |
|---|---|---|
| Параметры | `GuardAddSharedParameters`, `GuardRemoveParameters`, `GuardWorksetComments` | `CmdAddSharedParameters.cs`, `CmdRemoveParameters.cs`, `CmdWorksetComments.cs` |
| Кабельный журнал | `GuardJournalAps`, `GuardJournalSecurityAll`, `GuardJournalSecurityByParam`, `GuardJournalSouye` | `Core/CableJournal/Commands/` |
| Маркировка | `GuardMarkDevices`, `GuardLineManager`, добавить и удалить устройство, настройки | `CmdMarkDevices.cs`, `CmdLineManager.cs`, `CmdDeviceLine.cs`, `CmdMarkingSettings.cs` |
| Размещение | `GuardPlaceDetectors` | `CmdPlaceDetectors.cs` |
| Коллизии | `CmdClashNavigator` | `CmdClashes.cs`, `UI/ClashNavigatorWindow.cs` |
| Поддержка | инструкции, сохранить лог | `CmdInstructions.cs`, `CmdSaveLog.cs` |
| MCP | `CmdMcpToggle`, `CmdMcpReset` | `CmdMcp.cs` |

## Главные цепочки вызовов

Все `Guard*`: `GuardedCommand<T>` → `MarkingSettings.ModelScope` (и проверка параметров) → команда `T`.

- КЖ АПС: `ExportApsCableJournalCommand` → `CommentsFilter` → `ApsElementParser` / `ApsDataCollector` → `RouteLengthCalculator` → `ApsCableRecordBuilder` → `JournalFormExporter` → `ExcelExporter`.
- КЖ СОТС: `ExportCableJournalCommand` / `...ByParamCommand` → `SecurityElementParser` → `SecurityDataCollector` → `SecurityCableRecordBuilder` (трассы) → `JournalFormExporter`.
- КЖ СОУЭ: `ExportSouyeCableJournalCommand` → `SouyeElementParser` → `SouyeDataCollector` → `SouyeDataValidator` → `LoggedRouteLengthCalculator` → `SouyeCableRecordBuilder` → `JournalFormExporter`.
- Маркировка: `CmdMarkDevices` → `UI/ManualMarkingWindow` (или `MarkDevicesWindow`) → `DeviceMarkingOperations` → `CableWalk` / `RouteLengthCalculator`, `LineConnectionOrder`.
- Диспетчер линий: `CmdLineManager` → `DeviceLineOperations`; порядок подключения: `UI/LineConnectionWindow` → `SaveConnectionOrder`; там же `ExportApsConnectionJournalCommand`.
- Извещатели: `CmdPlaceDetectors` → `DetectorPlacementOperations`.
- Коллизии: `ClashNavigatorWindow` → `Core/Clashes` (`NavisReport`, `ClashRevit`, `ClashStatusStore`, `ClashExcel`).

## Точка входа: MCP

```
ИИ-клиент ─stdio→ McpServer/index.js ─WebSocket localhost:8965→ Mcp/McpSocketService
→ McpHost → McpEventQueue (ExternalEvent) → McpCommandExecutor → Core/*Operations
```

- Новый инструмент: `Register(...)` в `Mcp/McpCommandExecutor.cs` и схема в `McpServer/tools.json`.
- Аргументы разбирает `Mcp/McpArgs.cs`; порт задан в `McpHost.Port` и `AERBIM_MCP_PORT` (`.mcp.json`).
- КЖ и диагностика идут через `CableJournalOperations`, `JournalReviewOperations`, `CableDiagnosticsOperations`.
- Подробнее: `McpServer/README.md`, `McpServer/DIAGNOSTICS.md`.

## Тесты и сборка

| Проверка | Запуск | Что нужно |
|---|---|---|
| Excel, граф трасс, шахты | `Tests\CableJournalForms\run-smoke.ps1` | собранный `Release R2022` |
| Коллизии: скриншоты, сравнение | `Tests\ClashScreenshots\run-smoke.ps1` | собранный `Release R2022` |
| MCP-диагностика | `Tests\McpDiagnostics\run-smoke.ps1` | сборка и установленный Revit 2022 |
| Схемы MCP | `node Tests\McpDiagnostics\schema-smoke.mjs <полный путь к репозиторию>` | `npm install` в `McpServer` |

`GraphSmoke` вырезает куски `RouteLengthCalculator.cs` и `CableWalk.cs` регулярными выражениями: после переименований там проверь скрипт.

Сборка: конфигурации `Release R2021` … `Release R2024`; MSI через `Installer\build-installer.ps1`.
