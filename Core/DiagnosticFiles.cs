using System;
using System.IO;

namespace PluginForRevit2022.Core
{
    internal static class DiagnosticFiles
    {
        public static string Target(string path, string extension, bool overwrite) =>
            ExportTarget(path, "savePath", overwrite, extension);

        internal static string ExportTarget(string path, string argument, bool overwrite, params string[] extensions)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException($"Укажите {argument}.");
            path = Path.GetFullPath(path);
            if (Array.FindIndex(extensions, extension => string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)) < 0)
                throw new ArgumentException("Для результата нужен файл " + string.Join(" или ", extensions) + ".");
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new DirectoryNotFoundException("Папка результата не найдена.");
            if (!overwrite && File.Exists(path)) throw new IOException("Файл уже существует: " + path + ". Выберите другое имя или overwrite=true.");
            return path;
        }

        internal static void WriteAtomic(string path, byte[] bytes, bool overwrite)
        {
            string temporary = TemporarySibling(path);
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                Publish(temporary, path, overwrite);
            }
            finally
            {
                DeleteTemporary(temporary);
            }
        }

        internal static string TemporarySibling(string path) => Path.Combine(
            Path.GetDirectoryName(path), $".aerbim-{Guid.NewGuid():N}{Path.GetExtension(path)}");

        internal static void Publish(string temporary, string target, bool overwrite)
        {
            if (overwrite && File.Exists(target)) File.Replace(temporary, target, null);
            else File.Move(temporary, target);
        }

        internal static void DeleteTemporary(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                PluginLog.Warn("file.cleanup", $"Временный файл «{path}» не удалён: {ex.Message}");
            }
        }

        public static void Write(string path, byte[] bytes, bool overwrite)
        {
            using (var file = new FileStream(path, overwrite ? FileMode.OpenOrCreate : FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.SetLength(0);
                file.Write(bytes, 0, bytes.Length);
            }
        }
    }
}
