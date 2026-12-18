using Sandbox.ModAPI;
using System;
using System.IO;

namespace ToolCore.Utils
{
    /// <summary>
    /// Per-session log writer, owned by the session component so nothing survives a world unload.
    /// Lines are buffered and flushed once a second by the session, and straight away after an exception.
    /// </summary>
    internal class Logs
    {
        private const string LOG_PREFIX = "ToolCore";
        private const string LOG_SUFFIX = ".log";
        private const int LOGS_TO_KEEP = 5;
        private const int MAX_LINES = 20000;
        private const int MAX_CHARS = 4000000;

        private readonly object _lock = new object();
        private TextWriter _writer;
        private int _loggedLines;
        private int _loggedChars;
        private bool _paused;
        private bool _dirty;

        internal void Init()
        {
            try
            {
                // Keeping old logs is not needed for logging: a failure here does not stop it
                try
                {
                    int last = LOGS_TO_KEEP - 1;
                    string lastName = LOG_PREFIX + last + LOG_SUFFIX;
                    if (MyAPIGateway.Utilities.FileExistsInLocalStorage(lastName, typeof(Logs)))
                        MyAPIGateway.Utilities.DeleteFileInLocalStorage(lastName, typeof(Logs));

                    for (int i = last; i > 0; i--)
                    {
                        string oldName = LOG_PREFIX + (i - 1) + LOG_SUFFIX;
                        string newName = LOG_PREFIX + i + LOG_SUFFIX;
                        RenameFileInLocalStorage(oldName, newName);
                    }
                }
                catch (Exception)
                {
                }

                string fileName = LOG_PREFIX + 0 + LOG_SUFFIX;
                _writer = MyAPIGateway.Utilities.WriteFileInLocalStorage(fileName, typeof(Logs));
                _writer.WriteLine($"{DateTime.Now:dd-MM-yy HH-mm-ss} - Logging Started");
                _writer.Flush();
            }
            catch (Exception)
            {
                _writer = null;
                _paused = true;
            }
        }

        private void RenameFileInLocalStorage(string oldName, string newName)
        {
            if (!MyAPIGateway.Utilities.FileExistsInLocalStorage(oldName, typeof(Logs)))
                return;

            if (MyAPIGateway.Utilities.FileExistsInLocalStorage(newName, typeof(Logs)))
                return;

            using (var read = MyAPIGateway.Utilities.ReadFileInLocalStorage(oldName, typeof(Logs)))
            using (var write = MyAPIGateway.Utilities.WriteFileInLocalStorage(newName, typeof(Logs)))
            {
                write.Write(read.ReadToEnd());
                write.Flush();
            }
            MyAPIGateway.Utilities.DeleteFileInLocalStorage(oldName, typeof(Logs));
        }

        internal void WriteLine(string text)
        {
            if (_paused || _writer == null) return;
            try
            {
                var line = $"{DateTime.Now:dd-MM-yy HH-mm-ss} - " + text;
                lock (_lock)
                {
                    if (_paused || _writer == null) return;
                    if (_loggedLines >= MAX_LINES || _loggedChars + line.Length > MAX_CHARS)
                    {
                        _writer.WriteLine($"{DateTime.Now:dd-MM-yy HH-mm-ss} - Logging stopped at {_loggedLines} lines ({_loggedChars} characters) for overflow protection");
                        _writer.Flush();
                        _paused = true;
                        return;
                    }
                    _loggedLines++;
                    _loggedChars += line.Length;
                    _writer.WriteLine(line);
                    _dirty = true;
                }
            }
            catch
            {
                _paused = true;
            }
        }

        internal void Flush()
        {
            if (!_dirty) return;
            try
            {
                lock (_lock)
                {
                    if (_writer == null) return;
                    _writer.Flush();
                    _dirty = false;
                }
            }
            catch
            {
                _paused = true;
            }
        }

        internal void Close()
        {
            try
            {
                lock (_lock)
                {
                    if (_writer == null) return;
                    _writer.WriteLine($"{DateTime.Now:dd-MM-yy HH-mm-ss} - Logging Stopped");
                    _writer.Flush();
                    _writer.Dispose();
                }
            }
            catch
            {
                // nothing more can be logged
            }
            finally
            {
                _writer = null;
                _paused = true;
            }
        }

        /// <summary>
        /// Names players can set (blocks, grids, characters) may hold line breaks; keep them to one line in the log.
        /// </summary>
        internal static string Clean(string text)
        {
            if (text == null)
                return "null";

            var chars = text.ToCharArray();
            var changed = false;
            for (int i = 0; i < chars.Length; i++)
            {
                // Control characters, line and paragraph separators, and invisible format marks (bidi overrides)
                var category = char.GetUnicodeCategory(chars[i]);
                if (char.IsControl(chars[i]) || category == System.Globalization.UnicodeCategory.Format
                    || category == System.Globalization.UnicodeCategory.LineSeparator || category == System.Globalization.UnicodeCategory.ParagraphSeparator)
                {
                    chars[i] = ' ';
                    changed = true;
                }
            }
            return changed ? new string(chars) : text;
        }

        internal void LogException(Exception ex)
        {
            while (ex != null)
            {
                WriteLine(ex.InnerException == null ? $"{ex.Message}\n{ex.StackTrace}" : ex.Message);
                ex = ex.InnerException;
            }
            Flush();
        }
    }
}
