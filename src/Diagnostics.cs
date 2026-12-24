using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace InfiniDesktop
{
    /// <summary>
    /// 0.5: what to send with a bug report (About ▸ Diagnostics): the versions, the graphics card, the monitors, and the
    /// log's first and last lines with paths, names and addresses taken out. It's shown before it's copied, and
    /// InfiniDesktop itself sends nothing anywhere.
    /// </summary>
    internal static class Diagnostics
    {
        private const int FirstLines = 25, LastLines = 70;

        /// <param name="names">Names to take out wherever they appear (the user, this computer, others).</param>
        public static string Report(IEnumerable<(string what, string value)> facts, IEnumerable<string> log, IEnumerable<string> names)
        {
            var sb = new StringBuilder();
            foreach (var (what, value) in facts) sb.Append(what).Append(": ").AppendLine(value);
            var lines = log.ToList();
            sb.AppendLine().AppendLine("Log (paths, quoted names and addresses taken out):");
            foreach (string line in lines.Count <= FirstLines + LastLines ? lines
                     : lines.Take(FirstLines).Concat(new[] { $"… {lines.Count - FirstLines - LastLines} lines …" }).Concat(lines.Skip(lines.Count - LastLines)))
                sb.AppendLine(line);
            return Redact(sb.ToString(), AppDomain.CurrentDomain.BaseDirectory,
                          Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop"), names);
        }

        /// <summary>This run's log (it may still be written to), or a line saying why not.</summary>
        public static IReadOnlyList<string> LogLines()
        {
            try
            {
                Log.Flush();
                using (var stream = new FileStream(Log.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                    return reader.ReadToEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return new[] { "(can't be read: " + ex.GetType().Name + ")" }; }
        }

        // A path ends where a character comes that no file name can have; what follows a path on its line may go with it.
        private static readonly Regex Paths = new Regex(@"(?<root>[A-Za-z]:\\|\\\\)[^""<>|:*?\r\n]*", RegexOptions.Compiled);
        private static readonly Regex Quoted = new Regex(@"(?<=^|[\s(=])'[^\r\n]*?'(?=$|[\s.,:;)!])|“[^”\r\n]*”|(?<=[\s(=])""[^""\r\n]*""", RegexOptions.Compiled | RegexOptions.Multiline);
        private static readonly Regex Addresses = new Regex(@"(?<![\d.])(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?![\d.])", RegexOptions.Compiled);

        internal static string Redact(string text, string appFolder, string dataFolder, IEnumerable<string> names)
        {
            // InfiniDesktop's own folders say nothing about the user, and which plugin or file it was is worth knowing.
            text = ReplaceFolder(text, dataFolder, "<data>");
            text = ReplaceFolder(text, appFolder, "<app>");
            text = Paths.Replace(text, m => m.Groups["root"].Value + "…");
            text = Quoted.Replace(text, m => m.Value[0] + "…" + m.Value[m.Value.Length - 1]);
            text = Addresses.Replace(text, "<address>");
            foreach (string name in names.Where(n => !string.IsNullOrWhiteSpace(n) && n.Trim().Length > 1).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length))
                text = Regex.Replace(text, @"(?<!\w)" + Regex.Escape(name.Trim()) + @"(?!\w)", "<name>", RegexOptions.IgnoreCase);
            return text;
        }

        private static string ReplaceFolder(string text, string folder, string by)
        {
            folder = folder?.TrimEnd('\\');
            return string.IsNullOrEmpty(folder) ? text : Regex.Replace(text, Regex.Escape(folder) + @"(?=\\|\W|$)", by, RegexOptions.IgnoreCase);
        }
    }
}
