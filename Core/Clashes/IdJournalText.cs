using System;
using System.IO;

namespace PluginForRevit2022.Core.Clashes
{
    internal static class IdJournalText
    {
        public static string[] CompleteLines(string text)
        {
            int end = text.LastIndexOf("\r\n", StringComparison.Ordinal);
            return end < 0 ? Array.Empty<string>() :
                text.Substring(0, end).Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        }

        public static void Append(string path, byte[] bytes)
        {
            using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                // Remove a partial tail left by an interrupted write before appending the next complete batch.
                long end = stream.Length;
                while (end >= 2)
                {
                    stream.Position = end - 2;
                    if (stream.ReadByte() == '\r' && stream.ReadByte() == '\n') break;
                    end--;
                }
                if (end < 2) end = 0;
                if (end < stream.Length) stream.SetLength(end);
                stream.Position = end;
                try
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                catch (IOException)
                {
                    try { stream.SetLength(end); }
                    catch (IOException ex) { PluginLog.Warn("idmap.append.rollback", ex.Message); }
                    throw;
                }
            }
        }
    }
}
