using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using XrealDesktop.Host;

namespace XrealDesktop.PcViewer
{
    /// <summary>
    /// Typing to Bubble. While a bubble is listening (after "Bubble" / Ctrl+Alt+B, or when he waits for an answer),
    /// the first ordinary key you press starts a typed message instead: from then on the keyboard goes to his card
    /// (not to the focused app) until Enter sends it or Esc drops it, and he waits however long you take.
    /// Ctrl+Alt shortcuts, Alt/Win combinations and the modifier keys themselves always pass through.
    /// </summary>
    sealed class ChatKeys : IDisposable
    {
        readonly Func<Crew> m_Crew;
        readonly LowLevelProc m_Proc;     // keep the delegate alive
        IntPtr m_Hook;
        readonly bool[] m_Swallowed = new bool[256];   // keys whose press we kept (their release is kept too)

        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] static extern short GetKeyState(int vk);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
        [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, StringBuilder buf, int size, uint flags, IntPtr hkl);

        const int VK_BACK = 0x08, VK_TAB = 0x09, VK_RETURN = 0x0D, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12,
                  VK_CAPITAL = 0x14, VK_ESCAPE = 0x1B, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

        public ChatKeys(Func<Crew> crew)
        {
            m_Crew = crew;
            m_Proc = Hook;
            m_Hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, m_Proc, Native.GetModuleHandle(null), 0);
            if (m_Hook == IntPtr.Zero) Log.W("WARNING: keyboard hook for typing to Bubble failed (" + Marshal.GetLastWin32Error() + ")");
        }

        static bool Held(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

        static bool IsModifier(uint vk) { return (vk >= 0x10 && vk <= 0x12) || (vk >= 0xA0 && vk <= 0xA5) || vk == VK_LWIN || vk == VK_RWIN || vk == VK_CAPITAL; }

        IntPtr Hook(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try { if (nCode >= 0 && Handle(wParam.ToInt32(), lParam)) return new IntPtr(1); }
            catch (Exception ex) { Log.W("ChatKeys: " + ex.Message); }
            return Native.CallNextHookEx(m_Hook, nCode, wParam, lParam);
        }

        /// <summary>True: the key is ours (swallowed).</summary>
        bool Handle(int msg, IntPtr lParam)
        {
            var k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
            if ((k.flags & 0x10) != 0 || k.dwExtraInfo == InputHook.InjectTag) return false;   // injected (Bubble typing for you)
            uint vk = k.vkCode & 0xFF;
            bool down = msg == 0x0100 || msg == 0x0104;
            if (!down)
            {
                if (m_Swallowed[vk]) { m_Swallowed[vk] = false; return true; }
                return false;
            }
            if (IsModifier(vk)) return false;
            var crew = m_Crew();
            if (crew == null) return false;
            bool ctrl = Held(VK_CONTROL), alt = Held(VK_MENU), win = Held(VK_LWIN) || Held(VK_RWIN);
            if (Held(0xA5) && !Held(0xA4) && !win) { ctrl = false; alt = false; }   // AltGr (right Alt) makes characters
            bool typing = crew.TypingFor != null;

            if (!typing)
            {
                // only an ordinary key while a bubble is listening starts a message
                if (ctrl || alt || win || !crew.CanStartTyping) return false;
                string first = CharOf(vk, k.scanCode);
                if (first == null) return false;
                if (!crew.StartTyping(first)) return false;
                m_Swallowed[vk] = true; return true;
            }

            if (alt || win) return false;                        // Ctrl+Alt shortcuts, Alt+Tab, Win+...: theirs
            m_Swallowed[vk] = true;
            if (ctrl)
            {
                if (vk == 'V') { string clip = null; try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); } catch { } if (clip != null) crew.TypeMore(clip.Replace("\r\n", " ").Replace('\n', ' ')); }
                else if (vk == VK_BACK) crew.TypeBackspace(true);
                return true;                                     // other Ctrl keys: nothing
            }
            switch ((int)vk)
            {
                case VK_RETURN: crew.SubmitTyping(); return true;
                case VK_ESCAPE: crew.CancelTyping("Never mind."); return true;
                case VK_BACK: crew.TypeBackspace(false); return true;
                case VK_TAB: crew.TypeMore(" "); return true;
            }
            string c = CharOf(vk, k.scanCode);
            if (c != null) crew.TypeMore(c);
            return true;                                         // arrows, F-keys and the like: kept, ignored
        }

        /// <summary>The printable text a key makes with the current Shift/Caps/AltGr state, or null.</summary>
        static string CharOf(uint vk, uint scan)
        {
            if (vk == VK_RETURN || vk == VK_ESCAPE || vk == VK_BACK || vk == VK_TAB) return null;
            var state = new byte[256];
            if (Held(VK_SHIFT)) { state[VK_SHIFT] = 0x80; state[0xA0] = 0x80; }
            if ((GetKeyState(VK_CAPITAL) & 1) != 0) state[VK_CAPITAL] = 0x01;
            if (Held(0xA5) && Held(VK_CONTROL)) { state[VK_CONTROL] = 0x80; state[VK_MENU] = 0x80; state[0xA5] = 0x80; }   // AltGr
            uint thread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
            var sb = new StringBuilder(8);
            int n = ToUnicodeEx(vk, scan, state, sb, sb.Capacity, 0x4, GetKeyboardLayout(thread));   // 0x4: leave the dead-key state alone
            if (n <= 0) return null;
            string s = sb.ToString(0, n);
            foreach (char ch in s) if (char.IsControl(ch)) return null;
            return s;
        }

        /// <summary>Windows silently drops a low-level hook whose thread was busy too long: put it back (UI thread).</summary>
        public void Reinstall()
        {
            if (m_Hook != IntPtr.Zero) Native.UnhookWindowsHookEx(m_Hook);
            m_Hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, m_Proc, Native.GetModuleHandle(null), 0);
        }

        public void Dispose()
        {
            if (m_Hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(m_Hook); m_Hook = IntPtr.Zero; }
        }
    }
}
