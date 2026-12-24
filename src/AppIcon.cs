using System.Drawing;
using System.Windows.Forms;

namespace InfiniDesktop
{
    /// <summary>
    /// InfiniDesktop's icon (assets\icon: "the stack", drawn from icon-large.svg and icon-small.svg by build-icon.ps1),
    /// at the size Windows asks for. Embedded in each program as "InfiniDesktop.ico"; also the exes' own icon. Shared with
    /// the agent.
    /// </summary>
    internal static class AppIcon
    {
        /// <summary>The icon at a size (the nearest one in the file); Windows' generic one if it's missing.</summary>
        public static Icon Load(Size size)
        {
            using (var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("InfiniDesktop.ico"))
                return stream == null ? SystemIcons.Application : new Icon(stream, size);
        }

        /// <summary>For the tray, title bars and small lists.</summary>
        public static Icon Small => Load(SystemInformation.SmallIconSize);

        /// <summary>For Alt+Tab and the taskbar.</summary>
        public static Icon Large => Load(SystemInformation.IconSize);
    }
}
