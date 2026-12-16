using System;
using System.Collections.Generic;
using System.Text;
using System.Runtime.InteropServices;

namespace Utter
{
    internal static class Keys
    {
        public const int LeftShift = 0xA0, RightShift = 0xA1, LeftCtrl = 0xA2, RightCtrl = 0xA3, LeftAlt = 0xA4, RightAlt = 0xA5;
        public const int LeftWin = 0x5B, RightWin = 0x5C, CapsLock = 0x14, Escape = 0x1B;
        public const int Shift = 0x10, Ctrl = 0x11, Alt = 0x12;

        static readonly Dictionary<int, string> Names = new Dictionary<int, string>
        {
            { RightCtrl, "Right Ctrl" }, { LeftCtrl, "Left Ctrl" }, { RightAlt, "Right Alt" }, { LeftAlt, "Left Alt" },
            { RightShift, "Right Shift" }, { LeftShift, "Left Shift" }, { LeftWin, "Left Windows" }, { RightWin, "Right Windows" },
            { CapsLock, "Caps Lock" }, { 0x5D, "Menu" }, { 0x2D, "Insert" }, { 0x2E, "Delete" }, { 0x24, "Home" }, { 0x23, "End" },
            { 0x21, "Page Up" }, { 0x22, "Page Down" }, { 0x13, "Pause" }, { 0x91, "Scroll Lock" }, { 0x90, "Num Lock" },
            { 0x2C, "Print Screen" }, { 0x20, "Space" }, { 0x09, "Tab" }, { 0x0D, "Enter" }, { 0x08, "Backspace" },
            { 0x25, "Left" }, { 0x26, "Up" }, { 0x27, "Right" }, { 0x28, "Down" },
            { 0xAD, "Mute" }, { 0xAE, "Volume Down" }, { 0xAF, "Volume Up" }, { 0xB3, "Play/Pause" },
        };

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetKeyNameText(int lParam, StringBuilder buf, int size);

        public static string Name(int vk)
        {
            string n;
            if (Names.TryGetValue(vk, out n)) return n;
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
            if ((vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A)) return ((char)vk).ToString();
            if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60);
            try
            {
                uint scan = Native.MapVirtualKey((uint)vk, 0);
                var sb = new StringBuilder(64);
                if (scan != 0 && GetKeyNameText((int)(scan << 16), sb, 64) > 0) return sb.ToString();
            }
            catch { }
            return "Key " + vk;
        }

        public static bool IsModifier(int vk)
        {
            return vk == LeftShift || vk == RightShift || vk == LeftCtrl || vk == RightCtrl || vk == LeftAlt || vk == RightAlt
                || vk == LeftWin || vk == RightWin || vk == Shift || vk == Ctrl || vk == Alt;
        }

        /// <summary>Alt and Win open menus when tapped alone; we mask that with an unassigned key.</summary>
        public static bool NeedsMask(int vk)
        {
            return vk == LeftAlt || vk == RightAlt || vk == LeftWin || vk == RightWin;
        }

        /// <summary>Keys that would be risky to steal entirely.</summary>
        public static bool IsAllowedHotkey(int vk)
        {
            if (vk == Escape || vk == 0x0D || vk == 0x08 || vk == 0x09 || vk == 0x20) return false; // Esc, Enter, Backspace, Tab, Space
            if (vk >= 0x01 && vk <= 0x06) return false; // mouse buttons
            if ((vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A)) return false; // letters and digits
            return true;
        }
    }
}
