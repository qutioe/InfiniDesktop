using System.Collections.Generic;
using System.Linq;

namespace InfiniDesktop.Surface
{
    /// <summary>Phase 42: what the hints panel says: a title for where the pointer is, and "do this → that happens" lines.</summary>
    internal sealed class Hint
    {
        public string Title;
        public readonly List<(string how, string what)> Lines = new List<(string, string)>();

        public Hint(string title) { Title = title; }

        public Hint Add(string how, string what) { Lines.Add((how, what)); return this; }

        /// <summary>Equal keys: nothing to redraw.</summary>
        public string Key => Title + "\n" + string.Join("\n", Lines.Select(l => l.how + "\t" + l.what));
    }

    /// <summary>
    /// The texts, one method per place (from the code's actual bindings; docs/phase42-release-decisions.md). Kept apart
    /// from finding the place (AppController.Hints) so they can be read and tested on their own.
    /// </summary>
    internal static class HintTexts
    {
        public static Hint Blank() => new Hint("Desktop")
            .Add("Drag", "pan (let go while moving to fling)")
            .Add("Wheel", "next / previous desktop")
            .Add("Shift+drag or right-drag", "select a group of icons")
            .Add("Alt+drag", "draw a zone")
            .Add("Right-click", "New, Paste, display and more")
            .Add("Backspace", "up a level")
            .Add("Alt+← / Alt+→", "back / forward")
            .Add("Ctrl+Z", "undo moving things");

        public static Hint FisheyeBorder() => new Hint("Fisheye border")
            .Add("Click", "glide the middle there")
            .Add("Drag", "pan")
            .Add("Wheel", "next / previous desktop");

        public static Hint File(string name) => Item("File", name)
            .Add("Double-click", "open it")
            .Add("Drag", "move it on the canvas (the file stays where it is)")
            .Add("Ctrl+click", "add to or take from the selection")
            .Add("Right-click", "Windows' menu (Shift: more)")
            .Add("Wheel back", "up to the parent folder");

        public static Hint Folder(string name) => Item("Folder", name)
            .Add("Wheel forward", "go into it")
            .Add("Double-click", "open it")
            .Add("Drop files on it", "move them in (Ctrl: copy)")
            .Add("Drag", "move it on the canvas")
            .Add("Right-click", "Windows' menu");

        public static Hint Note() => new Hint("Note")
            .Add("Double-click", "edit it")
            .Add("Drag", "move it")
            .Add("Right-click", "its menu")
            .Add("Del", "delete it (Ctrl+Z brings it back)");

        public static Hint Launcher(string name) => Item("Launcher", name)
            .Add("Double-click", "open a window of it")
            .Add("Drop files on it", "open them in a new window")
            .Add("Right-click", "its menu");

        public static Hint VirtualDesktop(string name) => Item("Virtual desktop", name)
            .Add("Double-click or wheel forward", "go into it")
            .Add("Drop files on it", "add them (the files don't move)")
            .Add("Right-click", "its menu");

        public static Hint Missing(string name) => Item("Missing", name)
            .Add("Double-click", "find where it went")
            .Add("Right-click", "its menu");

        public static Hint ShellIcon(string name) => Item("Icon", name)
            .Add("Double-click", "open it")
            .Add("Drop files on the Recycle Bin", "delete them")
            .Add("Right-click", "Windows' menu");

        /// <summary>Keys for the selection, added below an icon's lines.</summary>
        public static void AddSelectionKeys(Hint h, int count) =>
            h.Add(count == 1 ? "Keys (selected)" : $"Keys ({count} selected)", "F2 rename · Del delete · Enter open · Ctrl+C / X copy, cut");

        public static Hint WindowContent(string name, bool frameless, bool ownRightClick)
        {
            var h = Item("Window", name)
                .Add("Click", "type into it (Esc gives the keyboard back)")
                .Add("Wheel", "goes to the window");
            if (frameless) h.Add("Alt+drag", "move it (at the bottom-right corner: resize)");
            else h.Add("Hover its top edge", "its bar: drag to move, buttons");
            h.Add(ownRightClick ? "Shift+right-click" : "Right-click", "minimize, maximize, title bar, pin…");
            h.Add("On a map: middle-drag", "carry it somewhere else");
            return h;
        }

        public static Hint WindowBar(string name) => Item("Window bar", name)
            .Add("Click", "make it the active window (it gets the keyboard)")
            .Add("Drag", "move the window")
            .Add("Double-click", "maximize / back")
            .Add("Right-click", "the window's menu");

        public static Hint WindowButton(string name, string what) => Item("Window", name).Add("Click", what);

        public static Hint WindowGrip(string name) => Item("Window corner", name).Add("Drag", "resize it");

        public static Hint MinimizedWindow(string name) => Item("Minimized window", name)
            .Add("Double-click", "back to its size")
            .Add("Drag", "move it");

        public static Hint Taskbar() => new Hint("Taskbar")
            .Add("Click", "open it, or go to its window")
            .Add("Shift+click", "another window of it")
            .Add("Right-click", "its menu");

        public static Hint Breadcrumb() => new Hint("Path")
            .Add("Click a name", "go there")
            .Add("Click ›", "that level's folders");

        public static Hint PortalBar(string name) => Item("Portal", name)
            .Add("Drag", "move it")
            .Add("Right-click", "go to it, fullscreen, pan with the canvas, close");

        public static Hint PortalContent(string name, bool onIcon) => onIcon
            ? Item("In a portal", name)
                .Add("Double-click", "open it")
                .Add("Drag out of the portal", "move it to the canvas (Ctrl: copy)")
                .Add("Right-click", "Windows' menu")
            : Item("Portal", name)
                .Add("Drag", "pan inside it")
                .Add("Right-click", "go to it, fullscreen, pan with the canvas, close");

        public static Hint PortalGrip() => new Hint("Portal corner").Add("Drag", "resize it");

        public static Hint PortalButton(string what) => new Hint("Portal").Add("Click", what);

        public static Hint ZoneCollapse() => new Hint("Zone").Add("Click", "fold the zone into a bundle");

        public static Hint ZoneBundle() => new Hint("Folded zone").Add("Click", "open it out");

        public static Hint Well() => new Hint("Well")
            .Add("Drag", "move it to another cell")
            .Add("Double-click", "open its folder")
            .Add("Drop files on it", "put them there (Ctrl: copy)")
            .Add("Right-click", "its menu");

        public static Hint EditZones() => new Hint("Editing zones")
            .Add("Drag on empty space", "a new zone")
            .Add("Drag a zone · its edge", "move it · resize it")
            .Add("Click its chips", "layout, outline, style, rule; ✕ deletes")
            .Add("Shift+drag", "pan")
            .Add("Ctrl+Z", "undo")
            .Add("Done", "☰ ▸ Zones on the control panel, or the tray icon");

        public static Hint CornerMap() => new Hint("Map")
            .Add("Click", "jump there")
            .Add("Drag", "pan the view")
            .Add("Middle-drag", "carry a window, a note or the selected icons")
            .Add("Right-click", "the menu for what's there");

        public static Hint SurfaceMap() => new Hint("Map (control panel)")
            .Add("Click", "glide there, or to a bookmark")
            .Add("Drag", "pan the view")
            .Add("Wheel · double-click", "zoom · the whole desktop again")
            .Add("Middle-drag (or hold a finger)", "carry a window, a note or the selected icons")
            .Add("Two fingers", "zoom");

        public static Hint SurfacePanel(string hotkey) => new Hint("Control panel")
            .Add("☰", "display mode, preview, zones, where this panel goes")
            .Add("Hold or right-click a bookmark", "rename it, put it on every desktop, delete it")
            .Add("Drop files on the bookmark row", "buttons for them")
            .Add(string.IsNullOrEmpty(hotkey) ? "Tray icon" : hotkey, "show or hide this panel");

        /// <summary>Added while a window has the keyboard, wherever the pointer is.</summary>
        public static void AddKeyboardOwner(Hint h, string name, bool allKeys) =>
            h.Add("Keyboard", allKeys ? $"goes to {name} (click the desktop to take it back)" : $"goes to {name} (Esc gives it back)");

        private static Hint Item(string kind, string name) => new Hint(string.IsNullOrEmpty(name) ? kind : $"{kind}: {Shorten(name, 34)}");

        private static string Shorten(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";
    }
}
