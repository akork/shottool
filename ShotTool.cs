// ShotTool — маленький трей-инструмент, который связывает нестандартную
// клавишу снимка HONOR и жесты тачпада с ShareX и «Фотографиями» Windows.
//
// Что он делает:
//  1. Fn+F12 (скан-код 0x78, VK 0xFF) — клавиша, которую не умеют привязать
//     ни ShareX, ни AHK. Хук съедает её и посылает ShareX Ctrl+Alt+Shift+F10
//     (снимок всего экрана), затем включает в редакторе ShareX обрезку.
//  2. Win+M / Ctrl+Alt+M — снимок активного окна без заголовка и панели задач:
//     M съедается (окно не сворачивается), безвредная F24 гасит жест
//     «Win нажата одна» (иначе вылезает меню Пуск), затем ShareX получает
//     Win+Ctrl+Alt+Shift+F8 (для Win+M) или Ctrl+Alt+Shift+F9 (для Ctrl+Alt+M).
//  3. Жесты тачпада: Ctrl+Alt+Shift+F7 (три пальца вниз) = сохранить,
//     Ctrl+Alt+Shift+F6 (вверх) = отмена — только когда активен редактор ShareX;
//     тот же F6 в активном окне VLC = выход из плеера (Ctrl+Q).
//  4. Клавиша Меню в редакторе ShareX = отменить действие (Ctrl+Z).
//  5. Пункт трея «Редактор последнего снимка» открывает самый свежий PNG
//     из папки снимков в «Фотографиях» Windows сразу в режиме редактирования.
//
// Приложение установлено в C:\Program Files\ShotTool и запускается задачей
// Планировщика с наивысшими правами, чтобы хук видел клавиатуру окон,
// запущенных от администратора (например, VLC).

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ShotTool
{
    /// <summary>P/Invoke для хуков клавиатуры, инъекции клавиш и работы с окнами.</summary>
    static class Native
    {
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        public const int WH_KEYBOARD_LL = 13;
        public const int WM_KEYDOWN = 0x100;
        public const int WM_KEYUP = 0x101;
        public const uint KEYUP = 0x0002;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    }

    /// <summary>Простой лог в %TEMP%\ShotTool.log — чтобы можно было разобраться, что происходило.</summary>
    static class Log
    {
        static readonly string path = Path.Combine(Path.GetTempPath(), "ShotTool.log");

        public static void Write(string msg)
        {
            try
            {
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg + Environment.NewLine);
            }
            catch { }
        }
    }

    /// <summary>Пути к ShareX и папке снимков.</summary>
    static class ShareXInfo
    {
        public const string Exe = @"C:\Users\ak\scoop\apps\sharex\current\ShareX.exe";
        public const string ShotsDir = @"C:\Users\ak\ss-pc";
    }

    /// <summary>
    /// Горячие клавиши, которые зарегистрированы в ShareX (HotkeysConfig.json):
    ///   Ctrl+Alt+Shift+F10 — снимок всего экрана;
    ///   Ctrl+Alt+Shift+F9  — снимок активного окна;
    ///   Win+Ctrl+Alt+Shift+F8 — то же окно, но когда физически зажата Win.
    /// Наша задача — отправить нужную комбинацию в нужный момент.
    /// </summary>
    static class ShareXKeys
    {
        /// <summary>Полное сочетание Ctrl+Alt+Shift+&lt;key&gt;, когда ничего не зажато.</summary>
        public static void Send(byte key)
        {
            Native.keybd_event(0xA0, 0, 0, IntPtr.Zero);          // Shift down
            System.Threading.Thread.Sleep(25);
            Native.keybd_event(0xA2, 0, 0, IntPtr.Zero);          // Ctrl down
            System.Threading.Thread.Sleep(25);
            Native.keybd_event(0xA4, 0, 0, IntPtr.Zero);          // Alt down
            System.Threading.Thread.Sleep(35);
            Native.keybd_event(key, 0, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(35);
            Native.keybd_event(key, 0, Native.KEYUP, IntPtr.Zero);
            System.Threading.Thread.Sleep(25);
            Native.keybd_event(0xA4, 0, Native.KEYUP, IntPtr.Zero);
            Native.keybd_event(0xA2, 0, Native.KEYUP, IntPtr.Zero);
            Native.keybd_event(0xA0, 0, Native.KEYUP, IntPtr.Zero);
            Log.Write("sharex hotkey sent key=0x" + key.ToString("X2"));
        }

        /// <summary>
        /// Физически зажаты Ctrl+Alt (вариант Ctrl+Alt+M): досылаем только Shift+F9,
        /// чтобы не «отпустить» чужие модификаторы.
        /// </summary>
        public static void SendWindowFast()
        {
            Native.keybd_event(0xA0, 0x2A, 0, IntPtr.Zero);
            Native.keybd_event(0x78, 0, 0, IntPtr.Zero);
            Native.keybd_event(0x78, 0, Native.KEYUP, IntPtr.Zero);
            Native.keybd_event(0xA0, 0x2A, Native.KEYUP, IntPtr.Zero);
            Log.Write("window capture hotkey sent");
        }

        /// <summary>
        /// Физически зажата Win: сначала F24 (система видит «Win+F24» и не открывает
        /// Пуск на отпускании Win), затем Win+Ctrl+Alt+Shift+F8.
        /// Инжектированные Ctrl/Alt/Shift отпускаем сразу, физическую Win не трогаем.
        /// </summary>
        public static void SendWindowWinFast()
        {
            Native.keybd_event(0x87, 0x76, 0, IntPtr.Zero);       // F24 down
            Native.keybd_event(0x87, 0x76, Native.KEYUP, IntPtr.Zero);
            Native.keybd_event(0xA2, 0x1D, 0, IntPtr.Zero);       // Ctrl down
            Native.keybd_event(0xA4, 0x38, 0, IntPtr.Zero);       // Alt down
            Native.keybd_event(0xA0, 0x2A, 0, IntPtr.Zero);       // Shift down
            Native.keybd_event(0x77, 0, 0, IntPtr.Zero);          // F8 down
            Native.keybd_event(0x77, 0, Native.KEYUP, IntPtr.Zero);
            Native.keybd_event(0xA0, 0x2A, Native.KEYUP, IntPtr.Zero);
            Native.keybd_event(0xA4, 0x38, Native.KEYUP, IntPtr.Zero);
            Native.keybd_event(0xA2, 0x1D, Native.KEYUP, IntPtr.Zero);
            Log.Write("win+m window hotkey sent");
        }
    }

    /// <summary>Работа с окном редактора ShareX (определение, обрезка, отмена).</summary>
    static class Editor
    {
        /// <summary>
        /// Редактор считается активным, если foreground-окно принадлежит ShareX
        /// и в его заголовке есть «Редактор»/«Editor». Заголовок у него вида
        /// «ShareX — Редактор изображений - 3120x2080».
        /// </summary>
        public static bool IsShareXEditorActive()
        {
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid == 0) return false;
            string name;
            try { name = Process.GetProcessById((int)pid).ProcessName; }
            catch { return false; }
            if (!string.Equals(name, "ShareX", StringComparison.OrdinalIgnoreCase)) return false;
            StringBuilder sb = new StringBuilder(256);
            Native.GetWindowText(h, sb, 256);
            string t = sb.ToString();
            return t.IndexOf("Редактор", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf("Editor", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Отмена последнего действия в редакторе ShareX (Ctrl+Z).</summary>
        public static void SendCtrlZ()
        {
            Native.keybd_event(0xA2, 0x1D, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(20);
            Native.keybd_event(0x5A, 0x2C, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(20);
            Native.keybd_event(0x5A, 0x2C, Native.KEYUP, IntPtr.Zero);
            System.Threading.Thread.Sleep(20);
            Native.keybd_event(0xA2, 0x1D, Native.KEYUP, IntPtr.Zero);
            Log.Write("undo sent (Ctrl+Z)");
        }

        /// <summary>Ищет видимое окно редактора ShareX среди всех окон процесса ShareX.</summary>
        static IntPtr FindEditorWindow()
        {
            IntPtr found = IntPtr.Zero;
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!Native.IsWindowVisible(h)) return true;
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (pid == 0) return true;
                string name;
                try { name = Process.GetProcessById((int)pid).ProcessName; }
                catch { return true; }
                if (!string.Equals(name, "ShareX", StringComparison.OrdinalIgnoreCase)) return true;
                StringBuilder sb = new StringBuilder(256);
                Native.GetWindowText(h, sb, 256);
                string t = sb.ToString();
                if (t.IndexOf("Редактор", StringComparison.OrdinalIgnoreCase) >= 0
                    || t.IndexOf("Editor", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        static void SendCharC()
        {
            Native.keybd_event(0x43, 0x2E, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(40);
            Native.keybd_event(0x43, 0x2E, Native.KEYUP, IntPtr.Zero);
        }

        /// <summary>
        /// После снимка ждём окно редактора ShareX (до 10 секунд), затем жмём C —
        /// в ShareX это инструмент обрезки. Асинхронный вариант для трея.
        /// </summary>
        public static void ActivateCropWhenEditorOpens()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate { ActivateCropSync(); });
        }

        /// <summary>
        /// Синхронный вариант: ждёт редактор и жмёт C. Нужен команде --fullshot,
        /// где процесс должен дожить до конца работы, а не выйти сразу.
        /// </summary>
        public static void ActivateCropSync()
        {
            DateTime end = DateTime.Now.AddSeconds(10);
            while (DateTime.Now < end)
            {
                IntPtr h = FindEditorWindow();
                if (h != IntPtr.Zero)
                {
                    // Дожидаемся, что редактор стал активным, и только тогда жмём C.
                    DateTime focusEnd = DateTime.Now.AddSeconds(2);
                    while (DateTime.Now < focusEnd && Native.GetForegroundWindow() != h)
                    {
                        Native.SetForegroundWindow(h);
                        System.Threading.Thread.Sleep(30);
                    }
                    System.Threading.Thread.Sleep(60);
                    SendCharC();
                    System.Threading.Thread.Sleep(60);
                    SendCharC();
                    Log.Write("crop shortcut sent");
                    return;
                }
                System.Threading.Thread.Sleep(50);
            }
            Log.Write("sharex editor not found for crop shortcut");
        }
    }

    /// <summary>
    /// VLC: жест «три пальца вверх» (Windows посылает Ctrl+Alt+Shift+F6) закрывает
    /// плеер. Жмём штатное Media → Quit (Ctrl+Q): оно завершает VLC целиком,
    /// а не только окно видео, и работает в полноэкранном режиме.
    /// </summary>
    static class Vlc
    {
        /// <summary>Активно ли окно VLC — плеер, окно видео или полноэкранный вывод.</summary>
        public static bool IsActive()
        {
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid == 0) return false;
            try
            {
                return string.Equals(Process.GetProcessById((int)pid).ProcessName,
                                     "vlc", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// Выход из VLC: сначала снимаем модификаторы жеста (иначе VLC получит
        /// Ctrl+Alt+Shift+Q и не найдёт такого сочетания), затем жмём Ctrl+Q.
        /// </summary>
        public static void Quit()
        {
            Native.keybd_event(0xA2, 0x1D, Native.KEYUP, IntPtr.Zero);      // Ctrl up
            Native.keybd_event(0xA4, 0x38, Native.KEYUP, IntPtr.Zero);      // Alt up
            Native.keybd_event(0xA0, 0x2A, Native.KEYUP, IntPtr.Zero);      // Shift up
            System.Threading.Thread.Sleep(40);
            Native.keybd_event(0xA2, 0x1D, 0, IntPtr.Zero);                 // Ctrl down
            System.Threading.Thread.Sleep(20);
            Native.keybd_event(0x51, 0x10, 0, IntPtr.Zero);                 // Q down
            System.Threading.Thread.Sleep(30);
            Native.keybd_event(0x51, 0x10, Native.KEYUP, IntPtr.Zero);      // Q up
            System.Threading.Thread.Sleep(20);
            Native.keybd_event(0xA2, 0x1D, Native.KEYUP, IntPtr.Zero);      // Ctrl up
            Log.Write("vlc quit sent (Ctrl+Q)");
        }
    }

    /// <summary>Открытие последнего снимка в штатных «Фотографиях» Windows в режиме правки.</summary>
    static class Photos
    {
        /// <summary>
        /// Берёт самый свежий PNG из папки снимков, открывает его через протокол
        /// ms-photos:viewer?fileName=... и после появления окна Photos посылает
        /// Ctrl+E — в «Фотографиях» это вход в режим редактирования.
        /// </summary>
        public static void OpenLast()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string[] files = Directory.GetFiles(ShareXInfo.ShotsDir, "*.png");
                    if (files.Length == 0)
                    {
                        Log.Write("photos: no screenshots");
                        return;
                    }
                    // Сортируем по времени изменения, а не по имени.
                    Array.Sort(files, delegate(string a, string b)
                    {
                        return File.GetLastWriteTime(a).CompareTo(File.GetLastWriteTime(b));
                    });
                    string file = files[files.Length - 1];
                    string name = Path.GetFileName(file);

                    Process.Start("ms-photos:viewer?fileName=" + Uri.EscapeDataString(file));
                    Log.Write("photos open: " + file);

                    DateTime end = DateTime.Now.AddSeconds(15);
                    while (DateTime.Now < end)
                    {
                        IntPtr h = FindWindow(name);
                        if (h != IntPtr.Zero)
                        {
                            DateTime focusEnd = DateTime.Now.AddSeconds(3);
                            while (DateTime.Now < focusEnd && Native.GetForegroundWindow() != h)
                            {
                                Native.SetForegroundWindow(h);
                                System.Threading.Thread.Sleep(50);
                            }
                            System.Threading.Thread.Sleep(500);
                            SendCtrlE();
                            Log.Write("photos edit sent");
                            return;
                        }
                        System.Threading.Thread.Sleep(200);
                    }
                    Log.Write("photos window not found");
                }
                catch (Exception ex)
                {
                    Log.Write("photos: " + ex.Message);
                }
            });
        }

        static IntPtr FindWindow(string fileName)
        {
            IntPtr found = IntPtr.Zero;
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!Native.IsWindowVisible(h)) return true;
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (pid == 0) return true;
                string procName;
                try { procName = Process.GetProcessById((int)pid).ProcessName; }
                catch { return true; }
                if (!string.Equals(procName, "Photos", StringComparison.OrdinalIgnoreCase)) return true;
                StringBuilder sb = new StringBuilder(256);
                Native.GetWindowText(h, sb, 256);
                if (sb.ToString().IndexOf(fileName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        static void SendCtrlE()
        {
            Native.keybd_event(0xA2, 0x1D, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(30);
            Native.keybd_event(0x45, 0x12, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(40);
            Native.keybd_event(0x45, 0x12, Native.KEYUP, IntPtr.Zero);
            System.Threading.Thread.Sleep(30);
            Native.keybd_event(0xA2, 0x1D, Native.KEYUP, IntPtr.Zero);
        }
    }

    /// <summary>
    /// Глобальный низкоуровневый хук клавиатуры. Через него ловятся:
    ///  0x78 (Fn+F12 HONOR), Win+M / Ctrl+Alt+M, F6/F7 от жестов тачпада
    ///  (F6 в VLC = выход из плеера), клавиша Меню (скан-код 0x5D)
    ///  в редакторе ShareX.
    /// </summary>
    class HookManager : IDisposable
    {
        public event EventHandler Pressed;   // Fn+F12

        IntPtr handle = IntPtr.Zero;
        Native.HookProc proc;
        DateTime lastDown = DateTime.MinValue;
        DateTime lastWinM = DateTime.MinValue;
        DateTime lastGesture = DateTime.MinValue;

        public IntPtr Handle { get { return handle; } }

        public void Install()
        {
            if (handle != IntPtr.Zero) return;
            proc = Callback;
            handle = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
            Log.Write("hook install = " + handle + " err=" + Marshal.GetLastWin32Error());
        }

        IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                Native.KBDLLHOOKSTRUCT k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));

                // --- Fn+F12 HONOR: скан-код 0x78, VK 0xFF ---
                // Клавишу съедаем, чтобы HONOR ничего не запускал, и отдаём событие трею.
                if (k.scanCode == 0x78)
                {
                    if (wParam.ToInt32() == Native.WM_KEYDOWN && (DateTime.Now - lastDown).TotalMilliseconds > 150)
                    {
                        lastDown = DateTime.Now;
                        EventHandler h = Pressed;
                        if (h != null)
                        {
                            try { h(this, EventArgs.Empty); }
                            catch (Exception ex) { Log.Write("hook handler: " + ex.Message); }
                        }
                    }
                    return (IntPtr)1;   // гасим и нажатие, и отпускание
                }

                // --- Win+M и Ctrl+Alt+M: снимок активного окна ---
                // Условие: M, зажата Win (или Ctrl+Alt) и не зажаты прочие модификаторы.
                if (k.vkCode == 0x4D)
                {
                    bool winDown = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0;
                    bool ctrlDown = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                    bool altDown = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                    bool shiftDown = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                    if ((winDown && !ctrlDown && !altDown && !shiftDown) ||
                        (ctrlDown && altDown && !winDown && !shiftDown))
                    {
                        if (wParam.ToInt32() == Native.WM_KEYDOWN && (DateTime.Now - lastWinM).TotalMilliseconds > 150)
                        {
                            lastWinM = DateTime.Now;
                            if (winDown) ShareXKeys.SendWindowWinFast();
                            else ShareXKeys.SendWindowFast();
                            Editor.ActivateCropWhenEditorOpens();
                        }
                        return (IntPtr)1;   // гасим M, чтобы Windows не свернула окно
                    }
                }

                // --- Жесты тачпада (назначены в Windows на Ctrl+Alt+Shift+F7/F6) ---
                // F7 (вниз) = сохранить, F6 (вверх) = отмена в редакторе ShareX;
                // F6 в активном окне VLC = выход из плеера.
                if (k.vkCode == 0x76 || k.vkCode == 0x75)
                {
                    bool gctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                    bool galt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                    bool gshift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                    if (gctrl && galt && gshift && Editor.IsShareXEditorActive())
                    {
                        if (wParam.ToInt32() == Native.WM_KEYDOWN && (DateTime.Now - lastGesture).TotalMilliseconds > 200)
                        {
                            lastGesture = DateTime.Now;
                            byte sendKey = (k.vkCode == 0x76) ? (byte)0x0D : (byte)0x1B;   // Enter или Esc
                            System.Threading.ThreadPool.QueueUserWorkItem(delegate
                            {
                                // Снимаем модификаторы жеста, чтобы Enter/Esc не превратились в Ctrl+Alt+Shift+Enter.
                                Native.keybd_event(0xA2, 0x1D, Native.KEYUP, IntPtr.Zero);
                                Native.keybd_event(0xA4, 0x38, Native.KEYUP, IntPtr.Zero);
                                Native.keybd_event(0xA0, 0x2A, Native.KEYUP, IntPtr.Zero);
                                System.Threading.Thread.Sleep(30);
                                Native.keybd_event(sendKey, 0, 0, IntPtr.Zero);
                                Native.keybd_event(sendKey, 0, Native.KEYUP, IntPtr.Zero);
                                Log.Write("gesture -> key 0x" + sendKey.ToString("X2"));
                            });
                        }
                        return (IntPtr)1;
                    }
                    // В VLC «три пальца вверх» закрывают плеер, «вниз» ничего не делают.
                    if (k.vkCode == 0x75 && gctrl && galt && gshift && Vlc.IsActive())
                    {
                        if (wParam.ToInt32() == Native.WM_KEYDOWN && (DateTime.Now - lastGesture).TotalMilliseconds > 200)
                        {
                            lastGesture = DateTime.Now;
                            System.Threading.ThreadPool.QueueUserWorkItem(delegate { Vlc.Quit(); });
                        }
                        return (IntPtr)1;
                    }
                }

                // --- Клавиша Меню в редакторе ShareX = отмена (Ctrl+Z) ---
                if (k.scanCode == 0x5D && Editor.IsShareXEditorActive())
                {
                    if (wParam.ToInt32() == Native.WM_KEYDOWN) Editor.SendCtrlZ();
                    return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(handle, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            if (handle != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(handle);
                handle = IntPtr.Zero;
            }
        }
    }

    /// <summary>Иконка трея рисуется программно: красный круг со стрелкой.</summary>
    static class Icons
    {
        public static Icon Create()
        {
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.FillEllipse(new SolidBrush(Color.FromArgb(214, 45, 45)), 1, 1, 30, 30);
                using (Pen p = new Pen(Color.White, 2.4f))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    g.DrawLine(p, 9, 22, 23, 10);
                }
                g.FillPolygon(Brushes.White, new Point[] {
                    new Point(23, 10), new Point(18, 11), new Point(22, 15)
                });
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    /// <summary>Приложение-трей: меню, иконка, установка хука и ожидание Проводника.</summary>
    class TrayApp : ApplicationContext
    {
        readonly NotifyIcon tray;
        readonly HookManager hook;
        readonly Timer poll;
        Timer shellTimer;

        public TrayApp()
        {
            hook = new HookManager();
            hook.Pressed += delegate
            {
                ShareXKeys.Send(0x79);              // Ctrl+Alt+Shift+F10 — весь экран
                Editor.ActivateCropWhenEditorOpens();
            };
            hook.Install();

            tray = new NotifyIcon();
            tray.Icon = Icons.Create();
            tray.Text = "Скриншот: Fn+F12 — весь экран, Win+M — окно";
            tray.DoubleClick += delegate
            {
                ShareXKeys.Send(0x79);
                Editor.ActivateCropWhenEditorOpens();
            };

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Снимок всего экрана (Fn+F12)", null, delegate
            {
                ShareXKeys.Send(0x79);
                Editor.ActivateCropWhenEditorOpens();
            });
            menu.Items.Add("Снимок окна (Win+M)", null, delegate
            {
                ShareXKeys.Send(0x78);
                Editor.ActivateCropWhenEditorOpens();
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Редактор последнего снимка (Фотографии)", null, delegate { Photos.OpenLast(); });
            menu.Items.Add("Открыть папку снимков", null, delegate
            {
                try { Process.Start("explorer.exe", "\"" + ShareXInfo.ShotsDir + "\""); } catch { }
            });
            menu.Items.Add("Открыть ShareX", null, delegate
            {
                try { Process.Start(ShareXInfo.Exe); } catch (Exception ex) { Log.Write("sharex start: " + ex.Message); }
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Выход", null, delegate { ExitThread(); });
            tray.ContextMenuStrip = menu;

            // Раз в 40 мс проверяем, что хук жив (Windows может его снять при таймауте).
            poll = new Timer();
            poll.Interval = 40;
            poll.Tick += delegate
            {
                if (hook.Handle == IntPtr.Zero) hook.Install();
            };
            poll.Start();

            ShowTrayWhenShellReady();
            Log.Write("tray started");
        }

        /// <summary>
        /// При старте из задачи Планировщика Проводник может быть ещё не готов —
        /// ждём появления панели задач (Shell_TrayWnd), иначе иконка не создастся.
        /// </summary>
        void ShowTrayWhenShellReady()
        {
            if (Native.FindWindow("Shell_TrayWnd", null) != IntPtr.Zero)
            {
                tray.Visible = true;
                return;
            }
            Log.Write("waiting for shell");
            shellTimer = new Timer();
            shellTimer.Interval = 1500;
            shellTimer.Tick += delegate
            {
                if (Native.FindWindow("Shell_TrayWnd", null) != IntPtr.Zero)
                {
                    tray.Visible = true;
                    shellTimer.Stop();
                    Log.Write("tray shown after shell ready");
                }
            };
            shellTimer.Start();
        }

        protected override void ExitThreadCore()
        {
            try
            {
                if (shellTimer != null) shellTimer.Stop();
                poll.Stop();
                hook.Dispose();
                tray.Visible = false;
                tray.Dispose();
            }
            catch { }
            base.ExitThreadCore();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Режим по требованию (например, удержание F12 в AHK):
            // снимок всего экрана через ShareX и включение обрезки, без трея и хука.
            if (args.Length > 0 && string.Equals(args[0], "--fullshot", StringComparison.OrdinalIgnoreCase))
            {
                ShareXKeys.Send(0x79);          // Ctrl+Alt+Shift+F10
                Editor.ActivateCropSync();
                return;
            }

            bool created;
            using (System.Threading.Mutex mutex = new System.Threading.Mutex(true, "Local\\ShotTool.Instance", out created))
            {
                if (!created) return;              // один экземпляр на сеанс
                Native.SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }
}
