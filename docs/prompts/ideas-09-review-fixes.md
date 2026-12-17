# Codex ideas-09. Две правки по ревью серии идей (2026-12-07)

Прочитай `CLAUDE.md`. Рабочая копия с незакоммиченной серией идей — чужое не откатывай.

## 1. DependencyResolver не срабатывает при неизвестном запрашивающем

`Core/DependencyResolver.cs`, `Resolve`: `if (!IsBundledName(...) || !IsPluginRequester(args.RequestingAssembly)) return null;`. В .NET Framework `ResolveEventArgs.RequestingAssembly` часто равен `null` (поздняя загрузка, рефлексия, загрузка из контекста LoadFrom). Тогда резолвер молча отказывается — ровно в случае, ради которого он добавлен (Revit 2024, `System.Memory`/`Unsafe`).

Сделай: при `RequestingAssembly == null` считать запрос допустимым (имя уже ограничено списком `IsBundledName`, файл ищется только в папке плагина, проверяется токен ключа). Если запрашивающий известен и он чужой (не наш и не из нашей папки) — оставить отказ, как сейчас. В лог `dependency.resolved` добавить `requester=<имя или null>`.

## 2. Ложное «подставлены умолчания: SchemaVersion → 1»

`Core/MarkingSettings.cs` (~395–410, построение `SettingsReadReport.Defaults`): у всех профилей, сохранённых до серии, нет поля `SchemaVersion`, поэтому каждый из них при чтении показывает в окне и пишет Warn «подставлены умолчания: SchemaVersion → 1». Это шум, а не замена настройки.

Сделай: `SchemaVersion` (и `Version`, если это служебный номер, — сверь) не включать в `Defaults`; отсутствие `SchemaVersion` = схема 1, это нормальное состояние. Warn в логе — только при реальных заменах, `Newer` или `Corrupt`.

## Проверки

- `Release R2021`, затем `Tests\RepositoryRules\run-smoke.ps1`, `Tests\McpDiagnostics\run-smoke.ps1`.
- Перед приёмкой `Release R2021…R2024`.
- Отчёт: изменённые места, что собрано и запущено. Коммит, push и MSI только по команде.
