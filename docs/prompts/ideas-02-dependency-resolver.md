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
