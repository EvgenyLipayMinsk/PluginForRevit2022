using System.Collections.Generic;
using System.Runtime.CompilerServices;
using PluginForRevit2022.Core;
using Autodesk.Revit.UI;
using PluginForRevit2022.UI;

namespace PluginForRevit2022
{
    internal class App : IExternalApplication
    {
        public Result OnShutdown(UIControlledApplication application)
        {
            Mcp.McpHost.Stop(); // освободить порт при закрытии Revit
            Core.PluginLog.Info("revit.shutdown");
            return Result.Succeeded;
        }

        public Result OnStartup(UIControlledApplication application)
        {
            DependencyResolver.Register();
            return StartUp(application);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private Result StartUp(UIControlledApplication application)
        {
            Core.PluginLog.Cleanup();
            Core.PluginLog.Info("revit.startup", $"{application.ControlledApplication.VersionName} {application.ControlledApplication.VersionBuild} | плагин " +
                System.Reflection.Assembly.GetExecutingAssembly().GetName().Version + " | " + System.Environment.MachineName);

            // Журнал замены ID лотков при соединении/разделении — для поиска коллизий Navisworks по старым ID
            Core.Clashes.ElementIdJournal.Start(application.ControlledApplication);

            // Лента в стиле Revit: линейные значки, главные команды — крупные, второстепенные — мелкие стопкой
            string tabName = "AerBIM Manager";
            application.CreateRibbonTab(tabName);
            TabLogo.Attach(application, tabName); // логотип перед названием вкладки
            string asm = System.Reflection.Assembly.GetExecutingAssembly().Location;

            PushButtonData Button(string id, string text, string command, string icon, string tip, string details = null)
            {
                var data = new PushButtonData(id, text, asm, "PluginForRevit2022." + command)
                {
                    LargeImage = RibbonIcons.Large(icon),
                    Image = RibbonIcons.Small(icon),
                    ToolTip = tip,
                };
                if (details != null) data.LongDescription = details;
                return data;
            }

            #region Параметры
            var parametersPanel = application.CreateRibbonPanel(tabName, "Параметры");
            parametersPanel.AddStackedItems(
                Button("Add Shared Parameters", "Параметры из ФОП", "GuardAddSharedParameters", "fop",
                    "Добавить общие параметры из ФОП в проект (с привязкой к категориям) или в открытое семейство.",
                    "Выберите параметры, категории, тип или экземпляр и группу. Сначала «Предпросмотр», затем «Добавить». То же доступно ИИ через MCP (add_shared_parameters)."),
                Button("Remove Parameters", "Удалить параметры", "GuardRemoveParameters", "removeParams",
                    "Удалить параметры проекта: выберите их в списке."),
                Button("Workset Comments", "Комментарии по наборам", "GuardWorksetComments", "worksetComments",
                    "Присвоить «Комментарии» элементам по рабочим наборам: каждому набору — своё значение (например АПС, АГПТ). Вложенные семейства получают комментарий родителя.",
                    "Пустое поле — набор не трогается. По умолчанию меняются только пустые комментарии; другой комментарий заменяется, если включить «Перезаписывать». Перед записью — предпросмотр."));
            #endregion

            #region Кабельный журнал
            var journalPanel = application.CreateRibbonPanel(tabName, "Кабельный журнал");
            // Одна кнопка с меню: наверху последняя использованная система
            var journal = (SplitButton)journalPanel.AddItem(new SplitButtonData("Кабельный журнал", "Кабельный\rжурнал"));
            foreach (var (id, text, command, tip) in new[]
            {
                ("КЖ АПС", "Журнал\rАПС", "GuardJournalAps", "Выберите элемент с нужными «Комментариями». КЖ учитывает режим маркировки каждого шлейфа АПС."),
                ("КЖ СОТС все", "Журнал СОТС\rвсе", "GuardJournalSecurityAll", "Кабельный журнал СОТС по всем контроллерам ARK.*."),
                ("КЖ СОТС по параметру", "Журнал СОТС\rпо «Комментариям»", "GuardJournalSecurityByParam", "Кабельный журнал СОТС по значению «Комментарии» выбранного элемента."),
                ("КЖ СОУЭ", "Журнал\rСОУЭ", "GuardJournalSouye", "Кабельный журнал СОУЭ по значению «Комментарии» выбранного элемента."),
            })
            {
                journal.AddPushButton(Button(id, text, command, "journal", tip,
                    "Длины считаются по трассам; участки, где трасс не хватило и длина взята по прямой, подсвечиваются жёлтым. " +
                    "Если элементы не попали в журнал, плагин перечислит их и причину."));
            }
            #endregion

            #region Маркировка
            var markingPanel = application.CreateRibbonPanel(tabName, "Маркировка");
            markingPanel.AddItem(Button("Создать маркировку", "Маркировка", "GuardMarkDevices", "marking",
                "Разметить новую линию или продолжить существующую.",
                "Заранее выделите размеченное устройство, чтобы открыть палитру своей линии. Если линия не определилась, откроется полная форма."));
            markingPanel.AddItem(Button("Диспетчер линий", "Диспетчер линий", "GuardLineManager", "lines",
                "Размеченные линии проекта: устройства, номера, пропуски, этажи. Выделить линию в модели или удалить её маркировку.",
                "Удаление снимает марку, адрес, номера линии и прибора и корпус. БЦО, этаж, «Комментарии» и ЗКПС сохраняются. Состав устройств виден в предпросмотре."));
            markingPanel.AddStackedItems(
                Button("Добавить устройство", "Добавить устройство", "GuardAddDeviceToLine", "addDevice",
                    "Вставить одно или несколько устройств в размеченную линию (клики по порядку, выбранные подсвечиваются синим, Esc — конец): после выбранного, в начало или в конец; следующие номера сдвигаются. Устройство должно иметь «Комментарии» линии."),
                Button("Удалить устройство", "Удалить устройство", "GuardRemoveDeviceFromLine", "removeDevice",
                    "Снять маркировку с устройств и закрыть пропуски в номерах; этаж и ЗКПС остаются."),
                Button("Настройки маркировки", "Настройки маркировки", "GuardMarkingSettings", "settings",
                    "Какое БЦО применять к семействам, какие семейства участвуют в линии и запасы кабеля."));
            #endregion

            #region Размещение оборудования
            var placementPanel = application.CreateRibbonPanel(tabName, "Размещение оборудования");
            placementPanel.AddItem(Button("Извещатели", "Извещатели", "GuardPlaceDetectors", "detector",
                "Разместить дымовые или тепловые извещатели в помещении кликом на плане (СП 484 с Изменением № 1)."));
            #endregion

            #region Трубопроводы
            var pipelinesPanel = application.CreateRibbonPanel(tabName, "Трубопроводы");
            pipelinesPanel.AddItem(Button("Соединить трубы", "Соединить трубы", "GuardConnectPipes", "pipeConnect",
                "Соединить выделенные трубы и детали: соосные стыки, тройники, углы, сдвиги, вставки между патрубками. Сначала предпросмотр.",
                "Выделите участок (или выберите рамкой после нажатия). Тип трубы берётся из настроек соединения, по умолчанию тип с «(врезка)». " +
                "В предпросмотре можно снять отдельные соединения, сменить тип трубы и открыть нужную настройку по причине пропуска. Коллизии обходятся, а неустранимые подсвечиваются красным."));
            pipelinesPanel.AddItem(Button("Подключить оросители", "Подключить оросители", "GuardConnectSprinklers", "sprinklerConnect",
                "Подключить выделенные оросители к трубам ПТ: опуск, своя врезка или ветка ряда. Сначала предпросмотр.",
                "Чтобы подключить к конкретной трубе, выделите её вместе с оросителями. Ороситель подключается только к трубе той же системы и с тем же значением «Комментариев» (настраивается). " +
                "Режим по комментариям (своя врезка или ряд) задаётся в настройках."));
            pipelinesPanel.AddStackedItems(
                Button("Проверить и перестроить", "Проверить и перестроить", "GuardCheckRebuild", "pipeCheck",
                    "Проверить выделенное соединение на коллизии (с изоляцией) и при необходимости перестроить его в обход. Отмена возвращает соединение как было."),
                Button("Настройки соединения", "Настройки соединения", "GuardConnectionSettings", "settings",
                    "Тип трубы, совпадение параметров, правила по «Комментариям» и допуски. Хранятся в проекте, общие для всех."));
            #endregion

            #region Коллизии
            var clashPanel = application.CreateRibbonPanel(tabName, "Коллизии");
            clashPanel.AddItem(Button("Коллизии Navisworks", "Navisworks", "CmdClashNavigator", "clash",
                "Отчёт о коллизиях Navisworks (HTML или XML): переход по коллизиям с показом в модели, статусы и выгрузка в Excel.",
                "Статусы: в работе, передано смежному разделу, фиктивная (с комментарием), исправлено. Они сохраняются рядом с отчётом, коллеги видят их при открытии того же отчёта. " +
                "В Excel исправленные коллизии уходят на отдельный лист."));
            #endregion

            #region Поддержка
            var supportPanel = application.CreateRibbonPanel(tabName, "Поддержка");
            var helpData = new PulldownButtonData("Инструкция КЖ", "Инструкция")
            {
                LargeImage = RibbonIcons.Large("help"),
                Image = RibbonIcons.Small("help"),
                ToolTip = "Что и в каком порядке сделать: кабельный журнал АПС, СОТС, СОУЭ и работа с коллизиями Navisworks.",
            };
            IList<RibbonItem> support = supportPanel.AddStackedItems(helpData,
                Button("Сохранить лог", "Сохранить лог", "CmdSaveLog", "log",
                    "Сохранить журнал действий плагина и сведения о компьютере в ZIP-архив для разработчика."));
            var help = (PulldownButton)support[0];
            foreach (var (id, text, command) in new[]
            {
                ("Инструкция АПС", "АПС", "CmdInstructionAps"),
                ("Инструкция СОТС", "СОТС", "CmdInstructionSecurity"),
                ("Инструкция СОУЭ", "СОУЭ", "CmdInstructionSouye"),
            })
            {
                help.AddPushButton(Button(id, text, command, "help", $"Инструкция: кабельный журнал {text}."));
            }
            help.AddPushButton(Button("Инструкция коллизии", "Коллизии Navisworks", "CmdInstructionClashes", "help", "Инструкция: окно коллизий Navisworks."));
            #endregion

            #region MCP: соединение с ИИ-клиентом
            var mcpPanel = application.CreateRibbonPanel(tabName, "MCP");
            var toggleData = new PushButtonData("MCP Toggle", "MCP выкл", asm, "PluginForRevit2022.CmdMcpToggle");
            IList<RibbonItem> mcp = mcpPanel.AddStackedItems(toggleData,
                Button("MCP Reset", "Сброс MCP", "CmdMcpReset", "reset",
                    "Разорвать текущее MCP-подключение и заново открыть порт " + Mcp.McpHost.Port + ".",
                    "Используйте, если ИИ-клиент не может подключиться или соединение зависло. Если MCP был выключен, кнопка его включит."));
            Mcp.McpHost.Initialize((PushButton)mcp[0]);
            #endregion

            return Result.Succeeded;
        }
    }
}
