using System;
using System.Linq;
using System.Reflection;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 34: which build this is. Set in one place, Directory.Build.props (the phase during development, a number
    /// after a release). The build adds the git commit. Shared with the agent.
    /// </summary>
    internal static class AppVersion
    {
        private static readonly Assembly Self = typeof(AppVersion).Assembly;

        /// <summary>The version as shown: "0.5.0"; "Phase 44" for the development builds before it.</summary>
        public static string Name => Split().name;

        /// <summary>The git commit it was built from (short), or null.</summary>
        public static string Commit => Split().commit;

        /// <summary>When it was built (local time, as written by the build), or null.</summary>
        public static string BuildDate =>
            Self.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildDate")?.Value;

        /// <summary>0.5: the project's page on the web (InfiniDesktopRepository in Directory.Build.props), or null if it has none.</summary>
        public static string Repository
        {
            get
            {
                string url = Self.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "Repository")?.Value?.Trim().TrimEnd('/');
                return url != null && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : null;
            }
        }

        /// <summary>A development build (named after a phase) rather than a numbered release.</summary>
        public static bool IsDevelopment => Name.StartsWith("Phase", StringComparison.OrdinalIgnoreCase);

        /// <summary>One line for the log and the tray tooltip: "Phase 34 (abc1234)".</summary>
        public static string Line => Commit == null ? Name : $"{Name} ({Commit})";


        /// <summary>
        /// The Windows release as people know it, e.g. "Windows 11 (build 26200)". Windows 11 still reports version 10.0
        /// (and its registry product name still says "Windows 10"); only the build tells them apart: 22000 and later is
        /// Windows 11.
        /// </summary>
        public static string WindowsName
        {
            get
            {
                var v = Environment.OSVersion.Version;
                string name = v.Major == 10 ? (v.Build >= 22000 ? "Windows 11" : "Windows 10")
                            : v.Major == 6 && v.Minor == 1 ? "Windows 7"
                            : v.Major == 6 && v.Minor == 2 ? "Windows 8"
                            : v.Major == 6 && v.Minor == 3 ? "Windows 8.1"
                            : $"Windows {v.Major}.{v.Minor}";
                return $"{name} (build {v.Build})";
            }
        }
        private static (string name, string commit) Split()
        {
            // The .NET SDK appends "+<full commit hash>" when it can read the git repository.
            string info = Self.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? Self.GetName().Version?.ToString() ?? "unknown";
            int plus = info.IndexOf('+');
            if (plus < 0) return (info, null);
            string commit = info.Substring(plus + 1);
            return (info.Substring(0, plus), commit.Length > 7 ? commit.Substring(0, 7) : commit);
        }
    }
}
