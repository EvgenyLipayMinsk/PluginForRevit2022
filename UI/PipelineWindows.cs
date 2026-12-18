using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using PluginForRevit2022.Core;
using PluginForRevit2022.Core.Piping;
using Binding = System.Windows.Data.Binding;
using ComboBox = System.Windows.Controls.ComboBox;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;
using CheckBox = System.Windows.Controls.CheckBox;
using Visibility = System.Windows.Visibility;
using Control = System.Windows.Controls.Control;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;

namespace PluginForRevit2022.UI
{
    /// <summary>Подписи полей настроек соединения: текст, подсказка, раздел.</summary>
    internal static class PipeSettingFields
    {
        internal sealed class Field
        {
            public string Name, Label, Tip, Section;
            public bool Basic;
        }

        internal const string Basic = "Основные", Pipes = "Соединение труб", Sprinklers = "Оросители", Write = "Запись";

        internal static readonly List<Field> All = new List<Field>
        {
            F(nameof(PipeConnectionSettings.PipeType), "Тип трубы для новых элементов", "Один тип для вставок, опусков и веток. По умолчанию — тип с «(врезка)» в имени. Фитинги Revit подбирает по маршрутизации типа.", Basic, true),
            F(nameof(PipeConnectionSettings.ShowPreview), "Показывать предпросмотр перед записью", "Выключено — расчёт и запись сразу, итог в сообщении. По умолчанию включено.", Basic, true),
            F(nameof(PipeConnectionSettings.MatchParameter), "Совпадение параметра (система)", "Система труб определяется значением этого параметра. Значения у обеих сторон непустые и равны — одна система, даже если типы систем Revit разные. Непустые и разные — разные системы, не соединяются, даже если тип одинаковый. Пусто у одной из сторон или «Не сравнивать» — по типу системы и сокращению. Признак системы пожаротушения обязателен всегда. Ороситель подключается к трубе с тем же значением; несовпадение показывается строкой без галочки. Регистр и латиница/кириллица не различаются. По умолчанию «Комментарии».", Basic, true),
            F(nameof(PipeConnectionSettings.Worksets), "Рабочие наборы", "Ограничивает, какие трубы и оросители соединяются: элементы других наборов не участвуют, в том числе выделенные. Ничего не отмечено — все. Коллизии проверяются со всеми элементами модели.", Basic, true),
            F(nameof(PipeConnectionSettings.SprinklerSearchMm), "Радиус поиска труб у оросителя, мм", "По умолчанию 1500.", Basic, true),
            F(nameof(PipeConnectionSettings.MaxConnections), "Наибольшее число соединений за раз", "По умолчанию 100.", Basic, true),
            F(nameof(PipeConnectionSettings.MaxElements), "Наибольшее число элементов без выделения", "Защита от запуска на весь план. По умолчанию 500.", Basic, true),
            F(nameof(PipeConnectionSettings.TimeLimitSec), "Предел времени расчёта, с", "Чтобы Revit не зависал. По умолчанию 30.", Basic, true),

            F(nameof(PipeConnectionSettings.PipeGapMm), "Зазор соосных труб и встречных патрубков, мм", "Торец в торец или торец в бок. Встречные соосные патрубки деталей ищутся до большего из этого значения и «Наибольшей высоты стояка». По умолчанию 300.", Pipes),
            F(nameof(PipeConnectionSettings.CornerMaxMm), "Несоединённый угол, мм", "По умолчанию 1000.", Pipes),
            F(nameof(PipeConnectionSettings.LevelToleranceMm), "Допуск по отметке, мм", "По умолчанию 10.", Pipes),
            F(nameof(PipeConnectionSettings.JogMaxMm), "Параллельный сдвиг, мм", "По умолчанию 300.", Pipes),
            F(nameof(PipeConnectionSettings.StubMaxMm), "Короткий патрубок с заглушкой, мм", "По умолчанию 300.", Pipes),
            F(nameof(PipeConnectionSettings.HeightMaxMm), "Наибольшая высота стояка, мм", "Перепад между веткой и магистралью. По умолчанию 1500.", Pipes),
            F(nameof(PipeConnectionSettings.SearchMm), "Радиус поиска для диагностики, мм", "По умолчанию 1500.", Pipes),

            F(nameof(PipeConnectionSettings.ConnectMode), "Режим подключения по умолчанию", "auto — как решит плагин; own_tap — каждому оросителю своя врезка в магистраль; row — только общие ветки рядов.", Sprinklers),
            F(nameof(PipeConnectionSettings.CommentRules), "Правила по «Комментариям»", "Режим для оросителей с указанным комментарием. Остальные — режим по умолчанию.", Sprinklers),
            F(nameof(PipeConnectionSettings.ConfirmBranches), "Строить новые ветки от магистрали", "Если рядом нет подходящей ветки. Предпросмотр служит подтверждением расстановки. По умолчанию включено.", Sprinklers),
            F(nameof(PipeConnectionSettings.MainMinDnMm), "Магистраль — трубы с Ду больше, мм", "По умолчанию 80.", Sprinklers),
            F(nameof(PipeConnectionSettings.BranchDnMm), "Ду новой ветки без таблицы Ду, мм", "Если в проекте задана таблица Ду отводов, Ду берётся из неё. По умолчанию 25.", Sprinklers),
            F(nameof(PipeConnectionSettings.OwnTapMaxMm), "Своя врезка, если магистраль ближе, мм", "0 — выключено. По умолчанию 600.", Sprinklers),
            F(nameof(PipeConnectionSettings.AlignToleranceMm), "Отклонение оросителя от оси трубы, мм", "По умолчанию 50.", Sprinklers),
            F(nameof(PipeConnectionSettings.OffsetMaxMm), "Вынос оросителя от ветки, мм", "По умолчанию 600.", Sprinklers),
            F(nameof(PipeConnectionSettings.ShiftMaxMm), "Сдвиг ветки к оросителю, мм", "По умолчанию 150.", Sprinklers),
            F(nameof(PipeConnectionSettings.CapTailMm), "Хвост ветки под заглушку, мм", "По умолчанию 100.", Sprinklers),
            F(nameof(PipeConnectionSettings.TapMode), "Направление врезки ряда", "perpendicular — перпендикулярно магистрали; along_row — по направлению ряда.", Sprinklers),
            F(nameof(PipeConnectionSettings.SlantMaxDeg), "Косая врезка без отвода до, °", "По умолчанию 15.", Sprinklers),
            F(nameof(PipeConnectionSettings.BranchLegMinMm), "Прямой участок до поворота, мм", "По умолчанию 200.", Sprinklers),
            F(nameof(PipeConnectionSettings.BranchRiseMinMm), "Зазор над оросителем «вниз», мм", "Наименьшее расстояние от коннектора оросителя, чтобы вести ветку на отметке магистрали. По умолчанию 60.", Sprinklers),
            F(nameof(PipeConnectionSettings.UprightDropMm), "Ветка под оросителем «вверх», мм", "По умолчанию 150.", Sprinklers),
            F(nameof(PipeConnectionSettings.RowToleranceMm), "Допуск оси ряда, мм", "По умолчанию 50.", Sprinklers),
            F(nameof(PipeConnectionSettings.RowGapMaxMm), "Наибольший шаг в ряду, мм", "По умолчанию 4000.", Sprinklers),
            F(nameof(PipeConnectionSettings.RowHeightMaxMm), "Разброс высот ряда, мм", "По умолчанию 1500.", Sprinklers),

            F(nameof(PipeConnectionSettings.AvoidClashes), "Обходить коллизии", "Выбирать вариант без пересечений с моделью и связями (с учётом изоляции).", Write),
            F(nameof(PipeConnectionSettings.Highlight), "Подсвечивать коллизии красным", "После записи места с коллизиями подсвечиваются на активном виде.", Write),
        };

        private static Field F(string name, string label, string tip, string section, bool basic = false) =>
            new Field { Name = name, Label = label, Tip = tip, Section = section, Basic = basic };

        internal static Field Of(string name) => All.FirstOrDefault(x => x.Name == name);
    }

    /// <summary>Пункт списка «Совпадение параметра»: подпись и сохраняемое значение (пусто — «Не сравнивать»).</summary>
    internal sealed class ParameterChoice
    {
        public string Display { get; set; }
        public string Value { get; set; }
    }

    /// <summary>
    /// Поле «Рабочие наборы»: кнопка с текстом («Все» или имена через запятую) и выпадающий список с галочками.
    /// Закрывается кликом вне списка, Esc и уходом фокуса; открывается Enter, пробелом или Alt+Вниз.
    /// Сохранённое имя, которого нет среди доступных, показывается отмеченным с пометкой и сохраняется чистым именем.
    /// </summary>
    internal sealed class WorksetPicker : Button
    {
        private const string MissingNote = " (закрыт или не найден)";
        private readonly Popup _popup;
        private readonly StackPanel _list = new StackPanel();
        private readonly TextBlock _text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        private List<string> _available;
        private List<string> _selected = new List<string>();
        private DateTime _closedAt = DateTime.MinValue;

        /// <summary>null — файл без рабочих наборов: поле неактивно, сохранённое значение не теряется.</summary>
        internal string BaseTip { get; set; }

        internal WorksetPicker()
        {
            // Неявный стиль кнопок окна к производному классу сам не применяется.
            SetResourceReference(StyleProperty, typeof(Button));
            HorizontalContentAlignment = HorizontalAlignment.Left;
            ToolTipService.SetShowOnDisabled(this, true);
            Content = _text;
            var border = new Border { Child = new ScrollViewer { Content = _list, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                BorderThickness = new Thickness(1), Padding = new Thickness(6) };
            border.SetResourceReference(Border.BackgroundProperty, SystemColors.WindowBrushKey);
            border.SetResourceReference(Border.BorderBrushProperty, SystemColors.ActiveBorderBrushKey);
            border.PreviewKeyDown += (s, e) =>
            {
                if (e.Key != System.Windows.Input.Key.Escape) return;
                e.Handled = true;
                _popup.IsOpen = false;
                Focus();
            };
            border.LostKeyboardFocus += (s, e) =>
            {
                if (!(e.NewFocus is DependencyObject target) || !IsInside(target, border)) _popup.IsOpen = false;
            };
            _popup = new Popup { PlacementTarget = this, Placement = PlacementMode.Bottom, StaysOpen = false, Child = border };
            _popup.Closed += (s, e) => _closedAt = DateTime.UtcNow;
            _popup.Opened += (s, e) => (_list.Children.OfType<CheckBox>().FirstOrDefault())?.Focus();
            Click += (s, e) =>
            {
                // Клик по кнопке закрывает открытый список сам (StaysOpen=false); повторно его открывать не нужно.
                if ((DateTime.UtcNow - _closedAt).TotalMilliseconds < 250) return;
                if (_available != null) _popup.IsOpen = true;
            };
            KeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Down && (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Alt) != 0 && _available != null)
                {
                    _popup.IsOpen = true;
                    e.Handled = true;
                }
            };
            SizeChanged += (s, e) => border.MinWidth = ActualWidth;
        }

        private static bool IsInside(DependencyObject node, DependencyObject root)
        {
            for (; node != null; node = System.Windows.Media.VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node))
                if (ReferenceEquals(node, root)) return true;
            return false;
        }

        /// <summary>Доступные наборы (null — в модели нет рабочих наборов).</summary>
        internal void SetAvailable(List<string> available)
        {
            _available = available;
            IsEnabled = available != null;
            Rebuild();
        }

        internal void SetSelected(IEnumerable<string> names)
        {
            _selected = (names ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Rebuild();
        }

        /// <summary>Отмеченные имена (чистые, без пометки). Без рабочих наборов — сохранённое значение как есть.</summary>
        internal List<string> Selected => new List<string>(_selected);

        private void Rebuild()
        {
            _list.Children.Clear();
            if (_available != null)
            {
                var missing = _selected.Where(x => !_available.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList();
                foreach (string name in _available.Concat(missing))
                {
                    bool isMissing = missing.Contains(name);
                    var box = new CheckBox
                    {
                        Content = isMissing ? name + MissingNote : name, Tag = name, Margin = new Thickness(0, 2, 0, 2),
                        IsChecked = _selected.Contains(name, StringComparer.OrdinalIgnoreCase),
                    };
                    box.Click += (s, e) => Collect();
                    _list.Children.Add(box);
                }
            }
            UpdateText();
        }

        private void Collect()
        {
            _selected = _list.Children.OfType<CheckBox>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
            UpdateText();
        }

        private void UpdateText()
        {
            string full = string.Join(", ", _selected);
            _text.Text = _selected.Count == 0 ? "Все" : full;
            ToolTip = (_available == null ? "В модели нет рабочих наборов" : BaseTip) +
                (_selected.Count == 0 ? "" : "\n\nОтмечено: " + full);
        }
    }

    /// <summary>Окно «Настройки соединения»: основные поля сверху, расширенные свёрнуты.</summary>
    internal sealed class PipeConnectionSettingsWindow : Window
    {
        private readonly Document _doc;
        private readonly PipeConnectionSettings _initial;
        private readonly PipeConnectionSettings _defaults = new PipeConnectionSettings();
        private readonly Dictionary<string, Func<object>> _readers = new Dictionary<string, Func<object>>();
        private readonly Dictionary<string, Control> _editors = new Dictionary<string, Control>();
        private readonly ObservableCollection<SprinklerModeRule> _rules;
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

        internal PipeConnectionSettings Result { get; private set; }

        internal PipeConnectionSettingsWindow(Document doc, PipeConnectionSettings settings, IntPtr owner, string focusField = null, string note = null)
        {
            _doc = doc;
            _initial = settings;
            AerBimAppearance.Apply(this);
            Title = "Настройки соединения труб";
            Width = 640;
            Height = 680;
            MinWidth = 520;
            MinHeight = 400;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            new WindowInteropHelper(this).Owner = owner;
            _rules = new ObservableCollection<SprinklerModeRule>((settings.CommentRules ?? new List<SprinklerModeRule>())
                .Select(r => new SprinklerModeRule { Comment = r.Comment, Mode = r.Mode }));

            var root = new DockPanel { Margin = new Thickness(12) };
            var buttons = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(buttons, Dock.Bottom);
            var reset = new Button { Content = "Сбросить по умолчанию" };
            reset.Click += (s, e) => Fill(new PipeConnectionSettings { PipeType = _readers[nameof(PipeConnectionSettings.PipeType)]() as string });
            buttons.Children.Add(reset);
            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = new Button { Content = "Отмена", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
            var save = new Button { Content = "Сохранить в проект", IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
            AerBimAppearance.Primary(this, save);
            save.Click += (s, e) => Save();
            right.Children.Add(cancel);
            right.Children.Add(save);
            buttons.Children.Add(right);
            root.Children.Add(buttons);
            DockPanel.SetDock(_status, Dock.Bottom);
            root.Children.Add(_status);

            var body = new StackPanel();
            if (!string.IsNullOrEmpty(note))
                body.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
                    Foreground = (System.Windows.Media.Brush)FindResource("AerBim.SectionForeground") });
            body.Children.Add(Section(PipeSettingFields.Basic, PipeSettingFields.All.Where(f => f.Basic)));
            var advanced = new StackPanel();
            foreach (string section in new[] { PipeSettingFields.Pipes, PipeSettingFields.Sprinklers, PipeSettingFields.Write })
                advanced.Children.Add(Section(section, PipeSettingFields.All.Where(f => !f.Basic && f.Section == section)));
            var focus = PipeSettingFields.Of(focusField);
            var expander = new Expander { Header = "Расширенные", Content = advanced, IsExpanded = focus != null && !focus.Basic, Margin = new Thickness(0, 8, 0, 0) };
            body.Children.Add(expander);
            root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Content = root;
            Fill(settings);
            Loaded += (s, e) =>
            {
                if (focus != null && _editors.TryGetValue(focus.Name, out Control editor))
                {
                    editor.BringIntoView();
                    editor.Focus();
                    _status.Text = "Проверьте поле «" + focus.Label + "».";
                }
            };
        }

        private UIElement Section(string title, IEnumerable<PipeSettingFields.Field> fields)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            var header = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 4) };
            header.SetResourceReference(TextBlock.ForegroundProperty, "AerBim.SectionForeground");
            panel.Children.Add(header);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
            int row = 0;
            foreach (var field in fields)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Control editor = Editor(field);
                if (editor is WorksetPicker picker) picker.BaseTip = field.Tip;
                else editor.ToolTip = field.Tip;
                editor.Margin = new Thickness(0, 2, 0, 2);
                _editors[field.Name] = editor;
                if (field.Name == nameof(PipeConnectionSettings.CommentRules))
                {
                    var label = new TextBlock { Text = field.Label, ToolTip = field.Tip, Margin = new Thickness(0, 6, 0, 2) };
                    Grid.SetRow(label, row);
                    Grid.SetColumnSpan(label, 2);
                    grid.Children.Add(label);
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    row++;
                    Grid.SetRow(editor, row);
                    Grid.SetColumnSpan(editor, 2);
                    grid.Children.Add(editor);
                }
                else
                {
                    Label caption = AerBimAppearance.Label(field.Label, editor);
                    caption.ToolTip = field.Tip;
                    caption.Margin = new Thickness(0, 2, 8, 2);
                    Grid.SetRow(caption, row);
                    Grid.SetRow(editor, row);
                    Grid.SetColumn(editor, 1);
                    grid.Children.Add(caption);
                    grid.Children.Add(editor);
                }
                row++;
            }
            panel.Children.Add(grid);
            return panel;
        }

        private static PropertyInfo Property(string name) => typeof(PipeConnectionSettings).GetProperty(name);

        private Control Editor(PipeSettingFields.Field field)
        {
            PropertyInfo property = Property(field.Name);
            if (field.Name == nameof(PipeConnectionSettings.PipeType))
            {
                var box = new ComboBox
                {
                    ItemsSource = new FilteredElementCollector(_doc).OfClass(typeof(PipeType)).Cast<PipeType>()
                        .Select(t => t.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                };
                _readers[field.Name] = () => box.SelectedItem as string;
                return box;
            }
            if (field.Name == nameof(PipeConnectionSettings.MatchParameter))
            {
                var choices = new ObservableCollection<ParameterChoice> { new ParameterChoice { Display = "Не сравнивать", Value = "" } };
                foreach (string name in PipeConnectionSettingsStore.MatchParameterNames(_doc, _initial?.MatchParameter))
                    choices.Add(new ParameterChoice { Display = name, Value = name });
                var box = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(ParameterChoice.Display), IsEditable = false };
                _readers[field.Name] = () => (box.SelectedItem as ParameterChoice)?.Value ?? "";
                return box;
            }
            if (field.Name == nameof(PipeConnectionSettings.Worksets))
            {
                var picker = new WorksetPicker();
                picker.SetAvailable(PipeConnectionSettingsStore.WorksetNames(_doc));
                _readers[field.Name] = () => picker.Selected;
                return picker;
            }
            if (field.Name == nameof(PipeConnectionSettings.ConnectMode) || field.Name == nameof(PipeConnectionSettings.TapMode))
            {
                var box = new ComboBox
                {
                    ItemsSource = field.Name == nameof(PipeConnectionSettings.TapMode)
                        ? new[] { "perpendicular", "along_row" } : new[] { "auto", "own_tap", "row" },
                };
                _readers[field.Name] = () => box.SelectedItem as string;
                return box;
            }
            if (field.Name == nameof(PipeConnectionSettings.CommentRules))
            {
                var grid = new DataGrid
                {
                    ItemsSource = _rules, AutoGenerateColumns = false, CanUserAddRows = true, CanUserDeleteRows = true,
                    MinHeight = 90, MaxHeight = 180, HeadersVisibility = DataGridHeadersVisibility.Column,
                };
                grid.Columns.Add(new DataGridTextColumn { Header = "Комментарий", Binding = new Binding(nameof(SprinklerModeRule.Comment)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
                grid.Columns.Add(new DataGridComboBoxColumn
                {
                    Header = "Режим", SelectedItemBinding = new Binding(nameof(SprinklerModeRule.Mode)),
                    ItemsSource = new[] { "auto", "own_tap", "row" }, Width = new DataGridLength(120),
                });
                _readers[field.Name] = () => _rules.Where(r => !string.IsNullOrWhiteSpace(r.Comment))
                    .Select(r => new SprinklerModeRule { Comment = r.Comment.Trim(), Mode = string.IsNullOrWhiteSpace(r.Mode) ? "auto" : r.Mode }).ToList();
                return grid;
            }
            if (property.PropertyType == typeof(bool))
            {
                var box = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
                _readers[field.Name] = () => box.IsChecked == true;
                return box;
            }
            var text = new TextBox();
            _readers[field.Name] = () =>
            {
                string raw = text.Text.Trim();
                if (property.PropertyType == typeof(string)) return raw;
                if (property.PropertyType == typeof(int))
                {
                    if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.CurrentCulture, out int i)) throw new ArgumentException($"«{field.Label}»: нужно целое число.");
                    return i;
                }
                if (!double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    throw new ArgumentException($"«{field.Label}»: нужно число.");
                return d;
            };
            return text;
        }

        private void Fill(PipeConnectionSettings settings)
        {
            foreach (var field in PipeSettingFields.All)
            {
                object value = Property(field.Name).GetValue(settings);
                object fallback = Property(field.Name).GetValue(_defaults);
                Control editor = _editors[field.Name];
                switch (editor)
                {
                    case ComboBox box when box.ItemsSource is ObservableCollection<ParameterChoice> choices:
                        // Пустое значение — «Не сравнивать»; сохранённое имя, которого нет в списке, добавляется.
                        string wanted = (value as string ?? "").Trim();
                        ParameterChoice choice = choices.FirstOrDefault(c => string.Equals(c.Value, wanted, StringComparison.OrdinalIgnoreCase));
                        if (choice == null) choices.Add(choice = new ParameterChoice { Display = wanted, Value = wanted });
                        box.SelectedItem = choice;
                        break;
                    case ComboBox box: box.SelectedItem = value; break;
                    case WorksetPicker picker: picker.SetSelected((value as List<string>) ?? new List<string>()); break;
                    case CheckBox check: check.IsChecked = (bool)value; break;
                    case TextBox text: text.Text = Convert.ToString(value, CultureInfo.CurrentCulture); break;
                    case DataGrid _:
                        _rules.Clear();
                        foreach (var r in (List<SprinklerModeRule>)value ?? new List<SprinklerModeRule>()) _rules.Add(new SprinklerModeRule { Comment = r.Comment, Mode = r.Mode });
                        break;
                }
                bool changed = field.Name != nameof(PipeConnectionSettings.CommentRules) && field.Name != nameof(PipeConnectionSettings.PipeType) &&
                    field.Name != nameof(PipeConnectionSettings.Worksets) && !Equals(value ?? "", fallback ?? "");
                editor.FontWeight = changed ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }

        private PipeConnectionSettings Read()
        {
            var settings = new PipeConnectionSettings();
            foreach (var field in PipeSettingFields.All) Property(field.Name).SetValue(settings, _readers[field.Name]());
            return settings;
        }

        private void Save()
        {
            try
            {
                PipeConnectionSettings settings = Read();
                if (string.IsNullOrWhiteSpace(settings.PipeType)) throw new ArgumentException("Выберите «Тип трубы для новых элементов».");
                settings.Validate();
                PipeConnectionSettingsStore.Write(_doc, settings);
                PluginLog.Info("pipe-settings.saved", settings.PipeType);
                Result = settings;
                DialogResult = true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is Autodesk.Revit.Exceptions.ApplicationException)
            {
                PluginLog.Warn("pipe-settings.save", ex.Message);
                _status.Text = ex.Message;
            }
        }
    }

    /// <summary>Строка предпросмотра: действие плана, увеличение Ду или пропуск с причиной.</summary>
    internal sealed class PipePreviewRow : INotifyPropertyChanged
    {
        private bool _include = true;
        public string Group { get; set; }
        public string Text { get; set; }
        public string Elements { get; set; }
        public string Note { get; set; }
        public bool CanToggle { get; set; }
        public bool Include { get => _include; set { _include = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Include))); } }
        public int ActionIndex = -1;
        public string Key;
        public long[] Ids = Array.Empty<long>();
        public string Hint;
        public string SettingField;
        public int Order;
        public event PropertyChangedEventHandler PropertyChanged;
    }

    internal enum PreviewChoice { Cancel, Write, Recalculate }

    /// <summary>Предпросмотр плана соединения: итог, список с причинами, снятие отдельных действий, переход к настройкам.</summary>
    internal sealed class PipeConnectionPreviewWindow : Window
    {
        private readonly UIDocument _ui;
        private readonly List<PipePreviewRow> _rows;
        private readonly TextBlock _hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly Button _fix = new Button { Content = "Изменить настройку", Visibility = Visibility.Collapsed, Margin = new Thickness(8, 0, 0, 0) };
        private PipePreviewRow _selected;

        internal PreviewChoice Choice { get; private set; } = PreviewChoice.Cancel;
        internal string PipeType { get; private set; }
        internal string SettingToEdit { get; private set; }
        /// <summary>Ключи всех действий, показанных в предпросмотре (по ним запись отбирает действия свежего плана).</summary>
        internal HashSet<string> Shown => new HashSet<string>(_rows.Where(r => r.ActionIndex >= 0).Select(r => r.Key));
        internal HashSet<string> Excluded => new HashSet<string>(_rows.Where(r => r.ActionIndex >= 0 && !r.Include).Select(r => r.Key));

        internal PipeConnectionPreviewWindow(UIDocument ui, string title, Dictionary<string, object> result, bool sprinklers,
            string pipeType, IEnumerable<string> notes, IntPtr owner, string writeLabel = "Записать")
        {
            _ui = ui;
            PipeType = pipeType;
            AerBimAppearance.Apply(this);
            Title = title;
            Width = 900;
            Height = 620;
            MinWidth = 640;
            MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            new WindowInteropHelper(this).Owner = owner;
            _rows = PipePreviewRows.Build(result, sprinklers);

            var root = new DockPanel { Margin = new Thickness(12) };
            var top = new StackPanel();
            DockPanel.SetDock(top, Dock.Top);
            int skipped = _rows.Count(r => r.Group.StartsWith("Пропущено", StringComparison.Ordinal));
            int clashes = _rows.Count(r => r.Order == 1);
            var total = new TextBlock { FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
            top.Children.Add(total);
            if (result.TryGetValue("timedOut", out object timed) && timed is bool t && t)
                top.Children.Add(new TextBlock { Text = "Расчёт неполный: истёк предел времени. Выделите участок меньше или увеличьте предел в настройках.", TextWrapping = TextWrapping.Wrap });

            var typeRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var types = new ComboBox
            {
                ItemsSource = new FilteredElementCollector(ui.Document).OfClass(typeof(Autodesk.Revit.DB.Plumbing.PipeType))
                    .Select(x => x.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                SelectedItem = pipeType, MinWidth = 380,
                ToolTip = "Тип для всех новых труб. Смена пересчитывает план.",
            };
            types.SelectionChanged += (s, e) =>
            {
                if (types.SelectedItem is string name && name != PipeType)
                {
                    PipeType = name;
                    Choice = PreviewChoice.Recalculate;
                    DialogResult = false;
                }
            };
            var typeLabel = AerBimAppearance.Label("Тип трубы:", types, wrap: false);
            typeLabel.Margin = new Thickness(0, 0, 8, 0);
            typeRow.Children.Add(typeLabel);
            typeRow.Children.Add(types);
            top.Children.Add(typeRow);

            var warnings = (result.TryGetValue("warnings", out object w) ? (w as IEnumerable)?.Cast<object>().Select(x => x?.ToString()) : null)
                ?? Enumerable.Empty<string>();
            var notesAll = (notes ?? Enumerable.Empty<string>()).Concat(warnings.Where(x => x != null && !x.StartsWith("Не загружены связи", StringComparison.Ordinal) &&
                !x.StartsWith("Не классифицированы связи", StringComparison.Ordinal))).Distinct().ToList();
            if (notesAll.Count > 0)
                top.Children.Add(new Expander
                {
                    Header = $"Предупреждения ({notesAll.Count})",
                    Content = new ListBox { ItemsSource = notesAll, MaxHeight = 110 },
                    IsExpanded = notes?.Any() == true,
                    Margin = new Thickness(0, 0, 0, 6),
                });
            root.Children.Add(top);

            var buttons = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(buttons, Dock.Bottom);
            var settings = new Button { Content = "Настройки…" };
            settings.Click += (s, e) => { SettingToEdit = ""; Choice = PreviewChoice.Recalculate; DialogResult = false; };
            buttons.Children.Add(settings);
            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = new Button { Content = "Отмена", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
            var write = new Button { Content = writeLabel, IsDefault = true, Margin = new Thickness(8, 0, 0, 0), };
            // Итог считается по галочкам: неподтверждённые строки в число соединений не входят.
            void Recount()
            {
                int included = _rows.Count(r => r.ActionIndex >= 0 && r.Include);
                int notChecked = _rows.Count(r => r.ActionIndex >= 0 && !r.Include);
                total.Text = $"Будет соединено {included}" + (notChecked > 0 ? $", не отмечено {notChecked}" : "") + $", пропущено {skipped}, коллизий {clashes}";
                write.IsEnabled = included > 0;
            }
            foreach (PipePreviewRow row in _rows.Where(r => r.ActionIndex >= 0)) row.PropertyChanged += (s, e) => Recount();
            Recount();
            AerBimAppearance.Primary(this, write);
            write.Click += (s, e) => { Choice = PreviewChoice.Write; DialogResult = true; };
            right.Children.Add(cancel);
            right.Children.Add(write);
            buttons.Children.Add(right);
            root.Children.Add(buttons);

            var details = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(details, Dock.Bottom);
            DockPanel.SetDock(_fix, Dock.Right);
            _fix.VerticalAlignment = VerticalAlignment.Top;
            _fix.Click += (s, e) => { SettingToEdit = _selected?.SettingField; Choice = PreviewChoice.Recalculate; DialogResult = false; };
            details.Children.Add(_fix);
            details.Children.Add(_hint);
            root.Children.Add(details);

            var view = new ListCollectionView(_rows);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PipePreviewRow.Group)));
            var grid = new DataGrid
            {
                ItemsSource = view, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
                SelectionMode = DataGridSelectionMode.Single, HeadersVisibility = DataGridHeadersVisibility.Column,
            };
            // Галочка переключается одним щелчком; пропуски и изменения Ду не снимаются.
            var check = new FrameworkElementFactory(typeof(CheckBox));
            check.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding(nameof(PipePreviewRow.Include)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            check.SetBinding(IsEnabledProperty, new Binding(nameof(PipePreviewRow.CanToggle)));
            check.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            grid.Columns.Add(new DataGridTemplateColumn { Header = "", Width = 32, CellTemplate = new DataTemplate { VisualTree = check } });
            grid.Columns.Add(new DataGridTextColumn { Header = "Действие или причина", Binding = new Binding(nameof(PipePreviewRow.Text)), IsReadOnly = true, Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            grid.Columns.Add(new DataGridTextColumn { Header = "Элементы", Binding = new Binding(nameof(PipePreviewRow.Elements)), IsReadOnly = true, Width = new DataGridLength(1.3, DataGridLengthUnitType.Star) });
            grid.Columns.Add(new DataGridTextColumn { Header = "Примечание", Binding = new Binding(nameof(PipePreviewRow.Note)), IsReadOnly = true, Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
            grid.GroupStyle.Add(new GroupStyle { HeaderTemplate = GroupHeader() });
            grid.SelectionChanged += (s, e) => Show(grid.SelectedItem as PipePreviewRow);
            root.Children.Add(grid);
            Content = root;
            _hint.Text = "Выберите строку, чтобы увидеть элементы в модели. Снимите галочку, чтобы не записывать соединение.";
        }

        private static DataTemplate GroupHeader()
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding("Name"));
            text.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            text.SetValue(MarginProperty, new Thickness(4, 8, 0, 2));
            text.SetResourceReference(TextBlock.ForegroundProperty, "AerBim.SectionForeground");
            return new DataTemplate { VisualTree = text };
        }

        private void Show(PipePreviewRow row)
        {
            _selected = row;
            if (row == null) return;
            _hint.Text = string.IsNullOrEmpty(row.Hint) ? row.Text : row.Hint;
            _fix.Visibility = string.IsNullOrEmpty(row.SettingField) ? Visibility.Collapsed : Visibility.Visible;
            var ids = row.Ids.Select(RevitIds.ToElementId).Where(id => _ui.Document.GetElement(id) != null).ToList();
            if (ids.Count == 0) return;
            try
            {
                _ui.Selection.SetElementIds(ids);
                _ui.ShowElements(ids);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                PluginLog.Warn("pipe-preview.show", ex.Message);
            }
        }
    }

    /// <summary>Перевод результата плана в строки предпросмотра с понятными причинами и подсказками.</summary>
    internal static class PipePreviewRows
    {
        private static readonly Dictionary<string, string> Actions = new Dictionary<string, string>
        {
            ["coaxial_join"] = "Соосное соединение труб",
            ["tee"] = "Подключение торца в бок трубы",
            ["elbow_corner"] = "Угол: отвод",
            ["jog"] = "Параллельный сдвиг",
            ["fitting_gap"] = "Вставка между патрубками",
            ["stub_extend"] = "Продление патрубка",
            ["side_branch"] = "Подключение к ветке сбоку",
            ["riser_to_main"] = "Стояк к магистрали",
            ["end_connect"] = "Конец трубы в ороситель",
            ["drop"] = "Опуск к оросителю",
            ["main_branch"] = "Своя ветка от магистрали",
            ["main_row"] = "Ветка ряда оросителей",
            ["side_run"] = "Вынос от существующей ветки",
        };

        private static readonly Dictionary<string, (string Text, string Hint, string Field)> Reasons = new Dictionary<string, (string, string, string)>
        {
            ["limit"] = ("Достигнут предел числа соединений", "Выделите участок меньше или увеличьте «Наибольшее число соединений».", nameof(PipeConnectionSettings.MaxConnections)),
            ["time_limit"] = ("Не хватило времени расчёта", "Выделите участок меньше или увеличьте «Предел времени расчёта».", nameof(PipeConnectionSettings.TimeLimitSec)),
            ["no_candidate"] = ("Не найдено, к чему подключить", "Проверьте расстояние до трубы или выделите трубу-цель вместе с элементом.", null),
            ["not_in_selection"] = ("Вторая сторона соединения не выделена", "Добавьте в выделение второй элемент и запустите снова.", null),
            ["needs_confirmation"] = ("Нужна новая ветка от магистрали", "Включите «Строить новые ветки от магистрали».", nameof(PipeConnectionSettings.ConfirmBranches)),
            ["needs_system"] = ("У оросителя нет системы, рядом несколько систем", "Заполните параметр совпадения оросителя (по нему выбирается система) или назначьте систему оросителю.", nameof(PipeConnectionSettings.MatchParameter)),
            ["rule_mismatch"] = ("Нет трубы с тем же значением параметра", "Проверьте значение параметра оросителя и трубы или параметр совпадения.", nameof(PipeConnectionSettings.MatchParameter)),
            ["other_system"] = ("Рядом только трубы другой системы", "Разные системы не соединяются. Проверьте параметр совпадения и тип системы.", nameof(PipeConnectionSettings.MatchParameter)),
            ["system_conflict"] = ("Ветка уже питается от магистрали с другим типом системы", "Тип системы ветки не меняется: она подключена к большей трубе или сеть слишком велика. Исправьте тип системы вручную.", null),
            ["system_change"] = ("Не удалось сменить тип системы", "Revit не принял смену типа системы у соединяемой ветки. Соединение не записано, модель не изменена.", null),
            ["no_routing_fitting"] = ("В маршрутизации типа трубы нет нужной детали", "Добавьте врезку или отвод в настройки маршрутизации типа или выберите другой тип трубы.", nameof(PipeConnectionSettings.PipeType)),
            ["size_not_in_segment"] = ("Нужного Ду нет в сегменте типа трубы", "Выберите другой тип трубы или дополните сегмент.", nameof(PipeConnectionSettings.PipeType)),
            ["no_vertical_room"] = ("Нет места для стояка между веткой и магистралью", "Магистраль слишком близко по высоте. Проверьте отметку или зазор над оросителем.", nameof(PipeConnectionSettings.BranchRiseMinMm)),
            ["needs_wall_confirmation"] = ("Трасса пересекает несущую стену", "Проверьте трассу. Пересечение стены разрешается только явно (MCP allowWallCrossing).", null),
            ["ambiguous"] = ("Несколько равноценных вариантов", "Выделите трубу-цель вместе с элементом.", null),
            ["offset_too_far"] = ("Вынос оросителя больше допустимого", "Увеличьте «Вынос оросителя от ветки».", nameof(PipeConnectionSettings.OffsetMaxMm)),
            ["no_room"] = ("Не хватает места для детали", "Проверьте расстояние между элементами.", null),
            ["resize_failed"] = ("Не удалось увеличить Ду ветки", "Ороситель подключён без увеличения Ду. Проверьте ветку вручную.", null),
            ["not_in_sizing_table"] = ("Нет строки в таблице Ду отводов", "Дополните таблицу Ду проекта.", null),
            ["pipe_type_by_table"] = ("Таблица Ду требует другой тип трубы", "Выберите тип из таблицы Ду.", nameof(PipeConnectionSettings.PipeType)),
            ["branch_not_smaller"] = ("Ду ветки не меньше Ду магистрали", "Проверьте границу Ду магистрали.", nameof(PipeConnectionSettings.MainMinDnMm)),
            ["height_limit"] = ("Слишком большой перепад высот", "Увеличьте «Наибольшую высоту стояка».", nameof(PipeConnectionSettings.HeightMaxMm)),
            ["planned_connection_clash"] = ("Пересекается с другим новым соединением", "Запустите для этого места отдельно после записи остальных.", null),
            ["edit_access"] = ("Элемент занят другим пользователем", "Освободите элемент или синхронизируйтесь.", null),
            ["revit_error"] = ("Revit отклонил построение", "Посмотрите элемент в модели.", null),
            ["stale_plan"] = ("Модель изменилась после расчёта", "Запустите расчёт снова.", null),
        };

        internal static string Ids(IEnumerable<long> ids)
        {
            var list = ids.Where(x => x > 0).Distinct().ToList();
            return list.Count <= 4 ? string.Join(", ", list) : string.Join(", ", list.Take(4)) + $" и ещё {list.Count - 4}";
        }

        private static long Long(object value) => value == null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);

        private static IEnumerable<Dictionary<string, object>> Items(Dictionary<string, object> result, string key) =>
            result.TryGetValue(key, out object raw) && raw is IEnumerable list ? list.OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>();

        /// <summary>Результат содержит анонимные объекты; сериализация приводит всё к словарям и спискам.</summary>
        internal static Dictionary<string, object> Plain(Dictionary<string, object> result)
        {
            var serializer = PipeConnectionSettingsStore.Serializer();
            return serializer.Deserialize<Dictionary<string, object>>(serializer.Serialize(result));
        }

        internal static List<PipePreviewRow> Build(Dictionary<string, object> raw, bool sprinklers)
        {
            Dictionary<string, object> result = Plain(raw);
            var rows = new List<PipePreviewRow>();
            int index = 0;
            foreach (var a in Items(result, "planned"))
            {
                string type = a["type"] as string ?? "";
                var ids = new List<long> { Long(a["elementId"]), Long(a["targetId"]) };
                var memberIds = a.TryGetValue("members", out object m) && m is IEnumerable members ? members.Cast<object>().Select(Long).ToList() : new List<long>();
                ids.AddRange(memberIds);
                bool clash = a.ContainsKey("clashes");
                string mismatch = a.TryGetValue("ruleMismatch", out object rm) && rm is bool rmb && rmb && a.TryGetValue("ruleMismatchText", out object rmt)
                    ? rmt as string : null;
                bool outside = a.TryGetValue("outsideSelection", out object os) && os is bool osb && osb;
                string systemNote = a.TryGetValue("systemChange", out object scObj) && scObj is Dictionary<string, object> sc
                    ? $"Тип системы: {sc["from"]} → {sc["to"]}, элементов {sc["count"]}" +
                      (sc.TryGetValue("outsideSelection", out object so) && so is bool sob && sob ? ", часть не выделена" : "") + ". "
                    : "";
                string dn = a.TryGetValue("dnMm", out object d) ? $"Ду{Convert.ToDouble(d, CultureInfo.InvariantCulture):0}" : "";
                string comment = a.TryGetValue("comments", out object cm) && cm is string s && s.Length > 0 ? $"«{s}»" : "без комментария";
                rows.Add(new PipePreviewRow
                {
                    Group = (mismatch != null ? "Нужно подтвердить: " : "Будет создано: ") + (Actions.TryGetValue(type, out string label) ? label : type),
                    Text = (Actions.TryGetValue(type, out label) ? label : type) + " " + dn,
                    Elements = Ids(ids),
                    Note = systemNote + (clash ? "Коллизия: обхода нет, будет подсвечено красным. " : "") +
                        (outside ? $"Будет изменена магистраль {a["targetId"]}, она не выделена. " : "") +
                        (mismatch != null ? mismatch + ". " : "") + comment,
                    CanToggle = true, Include = mismatch == null, ActionIndex = index++, Key = PipeConnectionOperations.ActionKey(type, Long(a["elementId"]), Long(a["targetId"]), memberIds), Ids = ids.Where(x => x > 0).Distinct().ToArray(),
                    Hint = mismatch != null ? "Подходящей трубы с тем же значением параметра нет. Ближайшая труба отличается: " + mismatch + ". Поставьте галочку, если подключение верное."
                        : outside ? "Тройник врезается в магистраль, которой нет в выделении: она будет изменена. Снимите галочку, если этого не нужно."
                        : clash ? "Для этого соединения вариант без коллизий не найден. Снимите галочку, если его не нужно записывать." : null,
                    Order = clash ? 1 : 0,
                });
            }
            foreach (var r in Items(result, "resizes"))
            {
                var pipes = r.TryGetValue("pipes", out object p) && p is IEnumerable list ? list.OfType<Dictionary<string, object>>().ToList() : new List<Dictionary<string, object>>();
                var ids = pipes.Select(x => Long(x["id"])).ToList();
                bool outside = r.TryGetValue("outsideSelection", out object o) && o is bool b && b;
                rows.Add(new PipePreviewRow
                {
                    Group = "Будет изменено: Ду ветки по таблице",
                    Text = $"Увеличение Ду до {Convert.ToDouble(r["dnMm"], CultureInfo.InvariantCulture):0}",
                    Elements = Ids(ids), Ids = ids.ToArray(), CanToggle = false, Include = true,
                    Note = outside ? "Трубы ветки вне выделения" : "",
                    Hint = "Ду существующей ветки увеличивается по таблице Ду проекта вместе с подключением.",
                });
            }
            foreach (var group in Items(result, "skipped"))
            {
                string reason = group["reason"] as string ?? "";
                Reasons.TryGetValue(reason, out var info);
                string field = info.Field;
                if (reason == "no_candidate") field = sprinklers ? nameof(PipeConnectionSettings.SprinklerSearchMm) : nameof(PipeConnectionSettings.PipeGapMm);
                foreach (var item in group.TryGetValue("items", out object it) && it is IEnumerable items ? items.OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>())
                {
                    var ids = item.TryGetValue("ids", out object rawIds) && rawIds is IEnumerable list ? list.Cast<object>().Select(Long).ToList() : new List<long>();
                    string message = item.TryGetValue("message", out object msg) ? msg as string : null;
                    if (item.TryGetValue("systems", out object sys) && sys is IEnumerable systems)
                        message += " Системы рядом: " + string.Join(", ", systems.Cast<object>()) + ".";
                    rows.Add(new PipePreviewRow
                    {
                        Group = "Пропущено: " + (info.Text ?? reason),
                        Text = info.Text ?? reason,
                        Elements = Ids(ids), Ids = ids.Where(x => x > 0).Distinct().ToArray(),
                        Note = message, CanToggle = false, Include = false,
                        Hint = (info.Hint ?? "") + (string.IsNullOrEmpty(message) ? "" : " " + message),
                        SettingField = field, Order = 2,
                    });
                }
            }
            return rows.OrderBy(r => r.Order).ThenBy(r => r.Group, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>Окно «Проверить и перестроить»: коллизии выделенного соединения.</summary>
    internal sealed class PipeClashCheckWindow : Window
    {
        internal bool Rebuild { get; private set; }

        internal PipeClashCheckWindow(UIDocument ui, RebuildCheck check, IntPtr owner)
        {
            AerBimAppearance.Apply(this);
            Title = "Проверить и перестроить";
            Width = 760;
            Height = 480;
            MinWidth = 520;
            MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            new WindowInteropHelper(this).Owner = owner;
            var root = new DockPanel { Margin = new Thickness(12) };
            var top = new StackPanel();
            DockPanel.SetDock(top, Dock.Top);
            top.Children.Add(new TextBlock
            {
                Text = check.Clashes.Count == 0 ? "Коллизий не найдено" : $"Коллизий: {check.Clashes.Count}",
                FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6),
            });
            top.Children.Add(new TextBlock
            {
                Text = $"Соединение: {PipePreviewRows.Ids(check.Connection)} ({check.Connection.Count} эл.). Подключено к: " +
                    PipePreviewRows.Ids(check.Sprinklers.Concat(check.Ends)) + ".\n«Перестроить» удалит соединение и построит его заново в обход коллизий. " +
                    "Перед записью будет предпросмотр; если обход не найдётся, соединение останется как было.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6),
            });
            if (check.TimedOut)
                top.Children.Add(new TextBlock { Text = "Проверка неполная: истёк предел времени.", TextWrapping = TextWrapping.Wrap });
            foreach (string warning in check.Warnings.Where(x => !x.StartsWith("Не загружены связи", StringComparison.Ordinal) &&
                !x.StartsWith("Не классифицированы связи", StringComparison.Ordinal)).Distinct())
                top.Children.Add(new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap });
            root.Children.Add(top);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(buttons, Dock.Bottom);
            var close = new Button { Content = "Закрыть", IsCancel = true };
            var rebuild = new Button { Content = "Перестроить…", Margin = new Thickness(8, 0, 0, 0), IsEnabled = check.Connection.Count > 0 && check.Sprinklers.Count + check.Ends.Count > 0 };
            AerBimAppearance.Primary(this, rebuild);
            rebuild.Click += (s, e) => { Rebuild = true; DialogResult = true; };
            buttons.Children.Add(close);
            buttons.Children.Add(rebuild);
            root.Children.Add(buttons);

            var rows = check.Clashes.Select(x => new
            {
                Source = x.Source,
                Obstacle = x.Hit.ElementId,
                Link = x.Hit.LinkName ?? "в модели",
                Kind = x.Hit.ClashClass,
                Depth = x.Hit.DepthMm.HasValue ? x.Hit.DepthMm.Value.ToString("0.#", CultureInfo.CurrentCulture) : "",
            }).ToList();
            var grid = new DataGrid { ItemsSource = rows, AutoGenerateColumns = false, IsReadOnly = true, SelectionMode = DataGridSelectionMode.Single };
            grid.Columns.Add(new DataGridTextColumn { Header = "Элемент соединения", Binding = new Binding("Source") });
            grid.Columns.Add(new DataGridTextColumn { Header = "Пересекается с", Binding = new Binding("Obstacle") });
            grid.Columns.Add(new DataGridTextColumn { Header = "Связь", Binding = new Binding("Link"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            grid.Columns.Add(new DataGridTextColumn { Header = "Класс", Binding = new Binding("Kind") });
            grid.Columns.Add(new DataGridTextColumn { Header = "Глубина, мм", Binding = new Binding("Depth") });
            grid.SelectionChanged += (s, e) =>
            {
                int i = grid.SelectedIndex;
                if (i < 0) return;
                var id = RevitIds.ToElementId(check.Clashes[i].Source);
                if (ui.Document.GetElement(id) == null) return;
                try
                {
                    ui.Selection.SetElementIds(new[] { id });
                    ui.ShowElements(new[] { id });
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex) { PluginLog.Warn("pipe-check.show", ex.Message); }
            };
            root.Children.Add(grid);
            Content = root;
        }
    }
}
