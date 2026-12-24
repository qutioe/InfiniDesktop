using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace InfiniDesktop.Folder
{
    /// <summary>
    /// #84 (Phase 33, docs/phase33-chat-tiles-decisions.md): a chat archive file (written by ChatArchive's
    /// chat_archive.py). A Markdown file whose front matter names the chat: shown as a tile with its title and gist, and
    /// opened at its web address instead of as a file.
    /// </summary>
    internal sealed class ChatFile
    {
        public string Title;
        public string Gist;
        public string Url;
        public string Account;
        public DateTime? Updated;
        public int? Messages;

        /// <summary>How much of a file is read looking for the header's end (headers are a few hundred bytes).</summary>
        private const int OnlineOnly = 0x00400000 /* FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS */ | 0x00040000 /* …_ON_OPEN */;

        public const int MaxHeaderBytes = 16 * 1024;

        private static readonly ConcurrentDictionary<string, (DateTime written, long length, ChatFile chat)> Cache =
            new ConcurrentDictionary<string, (DateTime, long, ChatFile)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The chat a file holds, or null when it isn't one (not .md, no front matter, no uuid or web address) or can't be
        /// read now. Remembered per file version, so asking again costs only a look at the file's time and size.
        /// </summary>
        public static ChatFile For(string path)
        {
            if (path == null || !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return null;
                // Only in the cloud (OneDrive and others, "online-only"): reading it would download it.
                if (((int)info.Attributes & (OnlineOnly | 0x1000 /* offline */)) != 0) return null;
                if (Cache.TryGetValue(path, out var c) && c.written == info.LastWriteTimeUtc && c.length == info.Length) return c.chat;
                var chat = Parse(ReadHeader(path));
                Cache[path] = (info.LastWriteTimeUtc, info.Length, chat);
                return chat;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                return null; // asked again at the next look
            }
        }

        /// <summary>The front matter's lines (between the first two "---" lines), or null if the file doesn't start with one.</summary>
        private static List<string> ReadHeader(string path)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(f, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                if (reader.ReadLine()?.Trim() != "---") return null;
                var lines = new List<string>();
                long read = 0;
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    read += line.Length + 1;
                    if (line.Trim() == "---") return lines;
                    if (read > MaxHeaderBytes) return null;
                    lines.Add(line);
                }
                return null; // never closed: not front matter
            }
        }

        internal static ChatFile Parse(List<string> header)
        {
            if (header == null) return null;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in header)
            {
                int colon = line.IndexOf(':');
                if (colon <= 0 || char.IsWhiteSpace(line[0])) continue;
                values[line.Substring(0, colon).Trim()] = Value(line.Substring(colon + 1).Trim());
            }
            if (!values.TryGetValue("uuid", out string uuid) || string.IsNullOrWhiteSpace(uuid)) return null;
            if (!values.TryGetValue("url", out string url) || !IsWebAddress(url)) return null;
            values.TryGetValue("title", out string title);
            values.TryGetValue("gist", out string gist);
            values.TryGetValue("account", out string account);
            var chat = new ChatFile
            {
                Title = string.IsNullOrWhiteSpace(title) ? "(untitled chat)" : OneLine(title),
                Gist = string.IsNullOrWhiteSpace(gist) ? null : OneLine(gist),
                Url = url,
                Account = string.IsNullOrWhiteSpace(account) ? null : account,
            };
            if (values.TryGetValue("updated", out string updated) &&
                DateTime.TryParse(updated, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when))
                chat.Updated = when;
            if (values.TryGetValue("messages", out string n) && int.TryParse(n, out int count)) chat.Messages = count;
            return chat;
        }

        /// <summary>Only web pages are opened from a file's header (never a program or a local path).</summary>
        internal static bool IsWebAddress(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

        /// <summary>A value as written: a JSON-quoted string (title, gist) unquoted and unescaped, otherwise as is.</summary>
        internal static string Value(string raw)
        {
            if (raw.Length < 2 || raw[0] != '"' || raw[raw.Length - 1] != '"') return raw;
            var sb = new StringBuilder(raw.Length);
            for (int i = 1; i < raw.Length - 1; i++)
            {
                char c = raw[i];
                if (c != '\\' || i + 1 >= raw.Length - 1) { sb.Append(c); continue; }
                char e = raw[++i];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u' when i + 4 < raw.Length - 1 && ushort.TryParse(raw.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out ushort code):
                        sb.Append((char)code); i += 4; break;
                    default: sb.Append(e); break; // \" \\ \/
                }
            }
            return sb.ToString();
        }

        private static string OneLine(string s) => s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
    }
}
