using System;
using System.Collections.Generic;
using InfiniDesktop.Native;
using static InfiniDesktop.Native.ShellComNative;

namespace InfiniDesktop.Shell
{
    /// <summary>One of our own menu entries: a command (id), a submenu (children), or a separator.</summary>
    internal sealed class MenuEntry
    {
        private const uint MF_POPUP = 0x10, MF_GRAYED = 0x1;

        public int Id;
        public string Text;
        public bool Checked, Disabled;
        public List<MenuEntry> Children;

        public static MenuEntry Item(int id, string text, bool isChecked = false, bool disabled = false) =>
            new MenuEntry { Id = id, Text = text, Checked = isChecked, Disabled = disabled };

        public static MenuEntry Sub(string text, params MenuEntry[] children) => new MenuEntry { Text = text, Children = new List<MenuEntry>(children) };

        public static readonly MenuEntry Separator = new MenuEntry();

        /// <summary>A name shown as-is in menu text: a lone "&amp;" would otherwise mark the next letter as the access key.</summary>
        public static string Escape(string name) => name?.Replace("&", "&&");

        public static implicit operator MenuEntry((int id, string text, bool isChecked) t) => Item(t.id, t.text, t.isChecked);

        private uint Flags => Text == null ? MF_SEPARATOR : MF_STRING | (Checked ? MF_CHECKED : 0) | (Disabled ? MF_GRAYED : 0) | (Children != null ? MF_POPUP : 0);

        /// <summary>The item's id, or for a submenu a new popup menu with its children (owned by the parent menu).</summary>
        private UIntPtr Handle()
        {
            if (Children == null) return (UIntPtr)Id;
            IntPtr sub = CreatePopupMenu();
            foreach (var c in Children) Append(sub, c);
            return (UIntPtr)(ulong)sub.ToInt64();
        }

        public static void Append(IntPtr menu, MenuEntry e)
        {
            var handle = e.Text == null ? UIntPtr.Zero : e.Handle();
            if (!AppendMenu(menu, e.Flags, handle, e.Text)) DestroyOrphan(e, handle);
        }

        public static void Insert(IntPtr menu, uint position, MenuEntry e)
        {
            var handle = e.Text == null ? UIntPtr.Zero : e.Handle();
            if (!InsertMenu(menu, position, MF_BYPOSITION | e.Flags, handle, e.Text)) DestroyOrphan(e, handle);
        }

        /// <summary>A submenu the parent didn't take is ours to destroy (the parent destroys the ones it holds).</summary>
        private static void DestroyOrphan(MenuEntry e, UIntPtr handle)
        {
            if (e.Children != null) DestroyMenu((IntPtr)(long)handle.ToUInt64());
        }
    }
}
