using ARBM.CableJournalExporter.Models;
using OfficeOpenXml;
using OfficeOpenXml.Style;
using System;
using System.Collections.Generic;
using System.IO;

namespace ARBM.CableJournalExporter.Services
{
    public class ExcelExporter
    {
        private readonly string[] _cols = { "A", "B", "C", "D", "E", "F", "G", "H", "I", "J" };

        public void ExportCableRecords(
            string templatePath,
            string savePath,
            List<CableRecord> records, bool open = true, bool overwrite = true)
        {
            ExcelPackage.License.SetNonCommercialPersonal("ARBM");

            if (string.Equals(Path.GetFullPath(templatePath), Path.GetFullPath(savePath), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Выберите для результата другой файл: перезаписывать шаблон нельзя.");

            using (var buffer = new MemoryStream())
            {
                using (var template = File.OpenRead(templatePath)) template.CopyTo(buffer);
                buffer.Position = 0;
                using (var package = new ExcelPackage(buffer))
                {
                    var ws = package.Workbook.Worksheets[0];

                    // 2. Читаем эталонные стили строки 4 (включая A и B)
                    var row2Styles = ReadRowStyles(ws, 4);

                    // 3. Читаем эталонные нижние границы строки 244
                    var bottomBorderStyles = ReadBottomBorderStyles(ws, 244);

                    // 4. Заполняем строки начиная с 3-й
                    int row = 3;
                    int recordNumber = 1; // Счётчик для автонумерации

                    foreach (var rec in records)
                    {
                        // Копируем стиль строки 4 в новую строку (включая A и B)
                        CopyRowStyle(ws, row, row2Styles);

                        // Записываем данные с автонумерацией и формулой
                        WriteRecord(ws, row, rec, recordNumber);

                        row++;
                        recordNumber++;
                    }

                    // 5. Применяем нижнюю границу строки 244 к последней строке данных
                    ApplyBottomBorderFromTemplate(ws, row - 1, bottomBorderStyles);

                    JournalFormExporter.WriteResult(savePath, package.GetAsByteArray(), overwrite);
                }
            }

            if (open) JournalFormExporter.OpenResult(savePath);
        }

        // --------------------------------------------------------------------
        // Чтение стилей строки (включая границы)
        // --------------------------------------------------------------------
        private Dictionary<string, int> ReadRowStyles(ExcelWorksheet ws, int row)
        {
            var result = new Dictionary<string, int>();

            foreach (var col in _cols)
            {
                result[col] = ws.Cells[$"{col}{row}"].StyleID;
            }

            return result;
        }

        // --------------------------------------------------------------------
        // Чтение нижних границ строки 244
        // --------------------------------------------------------------------
        private Dictionary<string, ExcelBorderStyle> ReadBottomBorderStyles(ExcelWorksheet ws, int row)
        {
            var result = new Dictionary<string, ExcelBorderStyle>();

            foreach (var col in _cols)
            {
                var cell = ws.Cells[$"{col}{row}"];
                result[col] = cell.Style.Border.Bottom.Style;
            }

            return result;
        }

        // --------------------------------------------------------------------
        // Копирование стиля строки в новую строку
        // --------------------------------------------------------------------
        private void CopyRowStyle(ExcelWorksheet ws, int targetRow, Dictionary<string, int> styleMap)
        {
            foreach (var col in _cols)
            {
                ws.Cells[$"{col}{targetRow}"].StyleID = styleMap[col];
            }
        }

        // --------------------------------------------------------------------
        // Запись данных CableRecord с автонумерацией и формулой
        // --------------------------------------------------------------------
        private void WriteRecord(ExcelWorksheet ws, int row, CableRecord rec, int recordNumber)
        {
            // Колонка A: Автонумерация (№ пп)
            ws.Cells[$"A{row}"].Value = recordNumber;

            // Колонка B: Формула =СЦЕПИТЬ(D{row};"-";F{row})
            ws.Cells[$"B{row}"].Formula = $"CONCATENATE(D{row},\"-\",F{row})";

            // Запись основных данных
            ws.Cells[$"{rec.ColumnMap.StartLevelColumn}{row}"].Value = rec.StartLevel;
            ws.Cells[$"{rec.ColumnMap.StartPointColumn}{row}"].Value = rec.StartPoint;
            ws.Cells[$"{rec.ColumnMap.EndLevelColumn}{row}"].Value = rec.EndLevel;
            ws.Cells[$"{rec.ColumnMap.EndPointColumn}{row}"].Value = rec.EndPoint;
            ws.Cells[$"{rec.ColumnMap.CableTypeColumn}{row}"].Value = rec.CableType;
            ws.Cells[$"{rec.ColumnMap.CableCategoryColumn}{row}"].Value = rec.CableCategory;
            ws.Cells[$"{rec.ColumnMap.PurposeColumn}{row}"].Value = rec.Purpose;
            var length = ws.Cells[$"{rec.ColumnMap.LengthColumn}{row}"];
            if (rec.RouteStatus == CableRouteStatus.Unconfirmed)
            {
                length.Formula = string.Empty;
                length.Value = null;
                string text = JournalRecordText.DescribeFailure(rec.RouteFailure);
                if (length.Comment == null) length.AddComment(text, "AerBIM");
                else length.Comment.Text = text;
                Highlight(length);
            }
            else if (JournalRecordText.TryGetLength(rec.Length, out double metres)) length.Value = metres;
            else length.Value = rec.Length;

            // 🔥 Подсветка fallback-длин
            if (rec.IsFallbackForLength)
            {
                Highlight(length);
            }
        }

        private static void Highlight(ExcelRange cell)
        {
            cell.Style.Fill.PatternType = ExcelFillStyle.Solid;
            cell.Style.Fill.BackgroundColor.SetColor(System.Drawing.Color.Yellow);
        }

        // --------------------------------------------------------------------
        // Применение нижней границы строки 244 к последней строке данных
        // --------------------------------------------------------------------
        private void ApplyBottomBorderFromTemplate(
            ExcelWorksheet ws,
            int lastRow,
            Dictionary<string, ExcelBorderStyle> bottomBorderStyles)
        {
            foreach (var kvp in bottomBorderStyles)
            {
                string col = kvp.Key;
                var style = kvp.Value;

                ws.Cells[$"{col}{lastRow}"].Style.Border.Bottom.Style = style;
            }
        }
    }
}
