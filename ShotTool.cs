// ShotTool — трей-инструмент для Windows: снимки экрана, окна и страницы браузера,
// два списка последних файлов, свайпы точпада и переназначение клавиш.
//
// Что он делает:
//  1. F12: короткое нажатие — сброс залипших модификаторов и CapsLock; удержание (~0.9 с) —
//     снимок всего экрана. Win+, — тоже снимок экрана, Win+. — снимок только страницы
//     активного браузера. Win+M / Ctrl+Alt+M — снимок активного окна.
//     Все снимки открываются в ShareX с активной обрезкой и скрытыми панелями.
//  2. Сочетания Win+, / Win+. перехватываются хуком, а безвредная F24 гасит жест
//     «Win нажата одна» (иначе открывается меню Пуск). Оверлеи PowerToys игнорируются.
//  3. Жесты точпада: Ctrl+Alt+Shift+F7 (три пальца вниз) = Enter, Ctrl+Alt+Shift+F6
//     (вверх) = Esc в редакторе ShareX; тот же F6 в VLC = выход из плеера.
//  4. В редакторе ShareX: K — обрезка и скрыть панели, J — кисть и показать панели,
//     ; или клавиша Меню — отмена (Ctrl+Z). Порядок хуков: Kanata перезапускается
//     последней, чтобы обрабатывать клавиши раньше нас.
//  5. Левый клик по иконке — окно с тремя колонками: «Скриншоты», «Загрузки» и «Claude»
//     (модуль DualList.cs): превью, возраст файла, мультивыбор, перетаскивание,
//     удержание — Проводник, тап с удержанием — терминал, свайпы двумя пальцами.
//  6. Правое меню: снимки, рамка, иконка, таблица переназначений, версия, перезапуск,
//     перезапуск Kanata, выход.
//
// Приложение установлено в C:\Program Files\ShotTool и запускается задачей
// Планировщика с наивысшими правами, чтобы хук видел клавиатуру окон,
// запущенных от администратора (например, VLC).
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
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
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern short GetKeyState(int nVirtKey);

        // Для перехвата физического нажатия по иконке трея (NotifyIcon отдаёт «отпускание» сразу).
        public const int WH_MOUSE_LL = 14;
        public const int WM_LBUTTONDOWN = 0x0201;
        public const int WM_LBUTTONUP = 0x0202;
        public const int WM_RBUTTONDOWN = 0x0204;
        public const int WM_MBUTTONDOWN = 0x0207;
        public const int WM_XBUTTONDOWN = 0x020B;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct NOTIFYICONIDENTIFIER
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public Guid guidItem;
        }

        [DllImport("shell32.dll")]
        public static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [StructLayout(LayoutKind.Sequential)]
        public struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ICONINFO
        {
            public bool fIcon;
            public int xHotspot;
            public int yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO pci);
        [DllImport("user32.dll")] public static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
        [DllImport("user32.dll")] public static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, int istepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        public static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")]
        public static extern IntPtr SetFocus(IntPtr hWnd);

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

    /// <summary>Версия приложения: её подставляет сборка (AssemblyInformationalVersion в build.ps1).</summary>
    /// <summary>Выбранный вариант иконки трея (индекс в Icons.Names), хранится в %APPDATA%\ShotTool\icon.txt.</summary>
    static class IconStyle
    {
        public static int Current = 6;   // по умолчанию «Диафрагма»
        public static int Percent = 110; // размер белого рисунка, проценты

        static string FilePath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ShotTool", "icon.txt");
            }
        }

        public static void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;

                string[] parts = File.ReadAllText(FilePath).Trim().Split(';');
                int value;
                if (int.TryParse(parts[0], out value) && value >= 0 && value < Icons.Names.Length) Current = value;
                if (parts.Length > 1 && int.TryParse(parts[1], out value)) Percent = Math.Min(160, Math.Max(70, value));
            }
            catch { }
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, Current + ";" + Percent);
            }
            catch { }
        }
    }
    static class AppInfo
    {
        public static string Version
        {
            get
            {
                try
                {
                    object[] attrs = Assembly.GetExecutingAssembly()
                        .GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
                    if (attrs.Length > 0)
                        return ((AssemblyInformationalVersionAttribute)attrs[0]).InformationalVersion;
                }
                catch { }
                return "dev";
            }
        }
    }

    /// <summary>Пути к ShareX, папке снимков и временной папке до сохранения.</summary>
    static class ShareXInfo
    {
        /// <summary>Путь к ShareX: scoop-установка, иначе Program Files.</summary>
        public static string Exe
        {
            get
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string scoop = Path.Combine(profile, "scoop", "apps", "sharex", "current", "ShareX.exe");
                if (File.Exists(scoop)) return scoop;
                string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ShareX", "ShareX.exe");
                if (File.Exists(pf)) return pf;
                return scoop;
            }
        }

        /// <summary>Папка сохранённых снимков.</summary>
        public static string ShotsDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ss-pc"); }
        }

        /// <summary>Папка загрузок пользователя.</summary>
        public static string DownloadsDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"); }
        }

        /// <summary>Снимки сначала лежат здесь и попадают в папку только после сохранения в редакторе.</summary>
        public static string TempDir
        {
            get { return Path.Combine(Path.GetTempPath(), "ShotTool"); }
        }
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
            System.Threading.Thread.Sleep(20);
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

        /// <summary>Запущен ли ShareX (его горячие клавиши регистрирует сам процесс).</summary>
        public static bool IsRunning()
        {
            return Process.GetProcessesByName("ShareX").Length > 0;
        }

        /// <summary>
        /// Если ShareX не запущен — поднимаем его через Проводник (чтобы процесс остался
        /// обычных прав, как при автозапуске) и ждём регистрации горячих клавиш.
        /// </summary>
        public static void EnsureRunning()
        {
            if (IsRunning()) return;
            try
            {
                // Через explorer.exe, а не Process.Start: наш процесс запущен от админа,
                // иначе ShareX тоже получил бы повышенные права.
                Process.Start("explorer.exe", "\"" + ShareXInfo.Exe + "\"");
            }
            catch (Exception ex)
            {
                Log.Write("sharex start failed: " + ex.Message);
                return;
            }
            DateTime end = DateTime.Now.AddSeconds(15);
            while (DateTime.Now < end)
            {
                if (IsRunning())
                {
                    // ShareX регистрирует горячие клавиши не сразу: в логе видно,
                    // что от появления процесса до HotkeyManager проходит ~2-3 секунды.
                    System.Threading.Thread.Sleep(4000);
                    Log.Write("sharex started");
                    return;
                }
                System.Threading.Thread.Sleep(100);
            }
            Log.Write("sharex did not start");
        }

        /// <summary>Ждём, пока пользователь отпустит модификаторы (до 3 секунд).</summary>
        public static void EnsureModifiersReleased()
        {
            DateTime end = DateTime.Now.AddMilliseconds(3000);
            while (DateTime.Now < end)
            {
                bool any = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0
                        || (Native.GetAsyncKeyState(0x11) & 0x8000) != 0
                        || (Native.GetAsyncKeyState(0x12) & 0x8000) != 0
                        || (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                if (!any) return;
                System.Threading.Thread.Sleep(30);
            }
        }
    }

    /// <summary>Работа с окном редактора ShareX (определение, обрезка, отмена).</summary>
    static class Editor
    {
        /// <summary>Когда редактор открыт нашей командой — для защиты от ложного жеста.</summary>
        public static DateTime LastOpenedAt = DateTime.MinValue;

        /// <summary>Имя файла, который мы открыли из временной папки (Enter = сохранить в папку снимков).</summary>
        public static string LastTempName = "";

        /// <summary>Редактор открыт из нашего временного файла (Enter сохранит снимок в папку).</summary>
        public static bool IsTempEditor()
        {
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            StringBuilder sb = new StringBuilder(512);
            Native.GetWindowText(h, sb, 512);
            string title = sb.ToString();
            int idx = title.LastIndexOf(" - ");
            if (idx < 0) return false;
            string name = title.Substring(idx + 3).Trim();
            return name.Length > 0 && File.Exists(Path.Combine(ShareXInfo.TempDir, name));
        }
        /// <summary>Содержит ли заголовок редактора указанный текст.</summary>
        public static bool IsTitleContaining(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            StringBuilder sb = new StringBuilder(512);
            Native.GetWindowText(h, sb, 512);
            return sb.ToString().IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Редактор открыт из файла (в заголовке имя с расширением) — сохраняем поверх.</summary>
        public static bool IsFileBacked()
        {
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            StringBuilder sb = new StringBuilder(512);
            Native.GetWindowText(h, sb, 512);
            string t = sb.ToString().ToLowerInvariant();
            return t.Contains(".png") || t.Contains(".jpg") || t.Contains(".jpeg")
                || t.Contains(".bmp") || t.Contains(".gif");
        }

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
        /// <summary>Принудительно выводит окно на передний план (в обход блокировки фокуса).</summary>
        public static void ForceForeground(IntPtr hwnd)
        {
            try
            {
                uint pid;
                uint targetThread = Native.GetWindowThreadProcessId(hwnd, out pid);
                uint ourThread = Native.GetCurrentThreadId();
                Native.AttachThreadInput(ourThread, targetThread, true);
                Native.SetForegroundWindow(hwnd);
                Native.SetFocus(hwnd);
                Native.AttachThreadInput(ourThread, targetThread, false);
            }
            catch { }
        }
        /// <summary>Ищет видимое окно редактора ShareX, сверяя окна по PID процесса (быстро).</summary>
        static IntPtr FindEditorWindow()
        {
            IntPtr found = IntPtr.Zero;

            HashSet<uint> sharex = new HashSet<uint>();
            foreach (Process p in Process.GetProcessesByName("ShareX")) sharex.Add((uint)p.Id);
            if (sharex.Count == 0) return IntPtr.Zero;

            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!Native.IsWindowVisible(h)) return true;

                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (pid == 0 || !sharex.Contains(pid)) return true;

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
        /// <summary>Открыт ли хоть один редактор ShareX.</summary>
        public static bool AnyOpen()
        {
            return FindEditorWindow() != IntPtr.Zero;
        }

        public static void ActivateCropSync()
        {
            // Каждый редактор открывается с панелями — для его окна запоминаем это отдельно.
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            DateTime end = DateTime.Now.AddSeconds(10);
            while (DateTime.Now < end)
            {
                IntPtr h = FindEditorWindow();
                if (h != IntPtr.Zero)
                {
                    Log.Write("editor window found at " + sw.ElapsedMilliseconds + "ms");
                    // Активируем редактор принудительно, без долгого ожидания фокуса.
                    ForceForeground(h);
                    DateTime focusEnd = DateTime.Now.AddMilliseconds(500);
                    while (DateTime.Now < focusEnd && Native.GetForegroundWindow() != h)
                    {
                        ForceForeground(h);
                        System.Threading.Thread.Sleep(20);
                    }

                    if (Patched)
                    {
                        SetHidden(h, true);    // патченный ShareX открывает редактор уже без панелей
                        Log.Write("editor focus at " + sw.ElapsedMilliseconds + "ms");
                        Log.Write("editor ready: crop, toolbars hidden");
                    }
                    else
                    {
                        SetHidden(h, false);
                        Log.Write("editor focus at " + sw.ElapsedMilliseconds + "ms");
                        CropAndHide();
                    }
                    return;
                }
                System.Threading.Thread.Sleep(50);
            }
            Log.Write("sharex editor not found for crop shortcut");
        }

        /// <summary>J: свободное рисование и возврат панелей, если они были скрыты.</summary>
        public static void FreehandAndShow()
        {
            IntPtr hwnd = EditorWindowOf(Native.GetForegroundWindow());
            SendCharF();

            if (hwnd != IntPtr.Zero && IsHidden(hwnd))
            {
                System.Threading.Thread.Sleep(50);
                SendCtrlH();
                SetHidden(hwnd, false);
                Log.Write("freehand+show sent");
            }
            else
            {
                Log.Write("freehand sent, toolbars visible");
            }
        }
        /// <summary>Скрыты ли панели — своё состояние для каждого окна редактора.</summary>
        static readonly Dictionary<IntPtr, bool> toolbarsHidden = new Dictionary<IntPtr, bool>();
        static readonly object toolbarLock = new object();

        /// <summary>Патченный ShareX открывает редактор в обрезке без панелей.</summary>
        public static bool Patched;

        static bool IsHidden(IntPtr hwnd)
        {
            lock (toolbarLock)
            {
                bool value;
                return toolbarsHidden.TryGetValue(hwnd, out value) && value;
            }
        }

        static void SetHidden(IntPtr hwnd, bool value)
        {
            lock (toolbarLock) { toolbarsHidden[hwnd] = value; }
        }

        /// <summary>Окно редактора ShareX по заголовку (иначе IntPtr.Zero).</summary>
        static IntPtr EditorWindowOf(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;
            StringBuilder sb = new StringBuilder(256);
            Native.GetWindowText(hwnd, sb, 256);
            string t = sb.ToString();
            return (t.IndexOf("Редактор", StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf("Editor", StringComparison.OrdinalIgnoreCase) >= 0) ? hwnd : IntPtr.Zero;
        }

        /// <summary>Выбирает обрезку; панели прячет только если они ещё видны.</summary>
        public static void CropAndHide()
        {
            if (Patched)
            {
                Log.Write("crop: patched editor, nothing to send");
                return;
            }

            IntPtr hwnd = EditorWindowOf(Native.GetForegroundWindow());
            bool hidden = hwnd == IntPtr.Zero || IsHidden(hwnd);

            if (hidden)
            {
                // Патченный ShareX уже открывает редактор в обрезке без панелей.
                Log.Write("crop: already active, toolbars hidden");
                return;
            }

            SendCharC();
            System.Threading.Thread.Sleep(50);
            SendCtrlH();
            SetHidden(hwnd, true);
            Log.Write("crop+hide sent");
        }
        /// <summary>Отправляет 'C' — в ShareX это инструмент обрезки.</summary>
        static void SendCharC()
        {
            Native.keybd_event(0x43, 0x2E, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(40);
            Native.keybd_event(0x43, 0x2E, Native.KEYUP, IntPtr.Zero);
        }

        /// <summary>Отправляет 'F' — свободное рисование в ShareX.</summary>
        static void SendCharF()
        {
            Native.keybd_event(0x46, 0x21, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(40);
            Native.keybd_event(0x46, 0x21, Native.KEYUP, IntPtr.Zero);
        }
        /// <summary>Ctrl+H в редакторе ShareX: скрыть/показать панели инструментов.</summary>
        static void SendCtrlH()
        {
            Native.keybd_event(0x11, 0x1D, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(20);
            Native.keybd_event(0x48, 0x23, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(30);
            Native.keybd_event(0x48, 0x23, Native.KEYUP, IntPtr.Zero);
            System.Threading.Thread.Sleep(20);
            Native.keybd_event(0x11, 0x1D, Native.KEYUP, IntPtr.Zero);
        }

        /// <summary>После снимка ждём окно редактора и включаем обрезку в фоне.</summary>
        /// <summary>Открывает файл в ShareX и включает кроп со скрытием панелей.</summary>
        public static void OpenFileInEditor(string file)
        {
            Process.Start(ShareXInfo.Exe, "-ImageEditor \"" + file + "\"");
            LastOpenedAt = DateTime.Now;
            ActivateCropWhenEditorOpens();
        }
        public static void ActivateCropWhenEditorOpens()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate { ActivateCropSync(); });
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

    /// <summary>Сброс залипших модификаторов (F12 теперь обрабатывает ShotTool).</summary>
    static class ModKeys
    {
        public static List<string> ReleaseAll()
        {
            var released = new List<string>();
            TryRelease(0xA0, "LShift", released);
            TryRelease(0xA1, "RShift", released);
            TryRelease(0xA2, "LCtrl", released);
            TryRelease(0xA3, "RCtrl", released);
            TryRelease(0xA4, "LAlt", released);
            TryRelease(0xA5, "RAlt", released);
            TryRelease(0x5B, "LWin", released);
            TryRelease(0x5C, "RWin", released);
            return released;
        }

        static void TryRelease(int vk, string name, List<string> released)
        {
            if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0)
            {
                Native.keybd_event((byte)vk, 0, Native.KEYUP, IntPtr.Zero);
                released.Add(name);
            }
        }

        public static bool ReleaseCapsLock()
        {
            if ((Native.GetKeyState(0x14) & 1) != 0)
            {
                Native.keybd_event(0x14, 0x3A, 0, IntPtr.Zero);
                Native.keybd_event(0x14, 0x3A, Native.KEYUP, IntPtr.Zero);
                return true;
            }
            return false;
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
        /// <summary>Если после Win-комбинации открылось меню Пуск — закрываем его Esc.</summary>
        static void CloseStartMenuIfOpened()
        {
            try
            {
                System.Threading.Thread.Sleep(400);
                IntPtr h = Native.GetForegroundWindow();
                if (h == IntPtr.Zero) return;

                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                string name = null;
                try { name = Process.GetProcessById((int)pid).ProcessName; } catch { }
                if (name == null || !name.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase)) return;

                Log.Write("start menu opened after Win combo — closing");
                Native.keybd_event(0x1B, 0x01, 0, IntPtr.Zero);
                System.Threading.Thread.Sleep(25);
                Native.keybd_event(0x1B, 0x01, Native.KEYUP, IntPtr.Zero);
            }
            catch { }
        }

        /// <summary>Команда слою действий; имена — в CommandNames.</summary>
        public event Action<string> Command;

        void Emit(string command)
        {
            Action<string> handler = Command;
            if (handler != null) handler(command);
        }

        IntPtr handle = IntPtr.Zero;
        Native.HookProc proc;
        DateTime lastDown = DateTime.MinValue;
        DateTime lastWinM = DateTime.MinValue;
        DateTime lastGesture = DateTime.MinValue;
        DateTime lastComma = DateTime.MinValue;
        DateTime lastK = DateTime.MinValue;
        DateTime lastJ = DateTime.MinValue;
        DateTime lastSemicolon = DateTime.MinValue;

        public IntPtr Handle { get { return handle; } }

        /// <summary>Переставляет хук (Windows может молча удалить LL-хук после таймаута).</summary>
        public void Reinstall()
        {
            Dispose();
            Install();
            Log.Write("mouse hook reinstalled = " + handle.ToInt64());
        }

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
                if (k.dwExtraInfo == (IntPtr)InputHelperMarker.Value) return Native.CallNextHookEx(handle, nCode, wParam, lParam); // игнорируем только инъекции InputHelper
                if (k.vkCode == 0x1B && wParam.ToInt32() == Native.WM_KEYDOWN)
                {
                    Emit(CommandNames.ListClose);
                }


                // --- Fn+F12 HONOR: скан-код 0x78, VK 0xFF ---
                // Клавишу съедаем, чтобы HONOR ничего не запускал, и отдаём событие трею.
                // Часть других Fn-клавиш приходит с тем же скан-кодом, но другим VK — их не трогаем.
                if (k.scanCode == 0x78)
                {
                    if (k.vkCode != 0xFF) return Native.CallNextHookEx(handle, nCode, wParam, lParam);

                    // Fn-клавишу гасим: функции (яркость и т.п.) обрабатывает контроллер HONOR,
                    // а не приложения. Своих действий на Fn у нас нет.
                    return (IntPtr)1;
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
                            if (ShareXKeys.IsRunning())
                            {
                                // ShareX уже работает: шлём сочетание, пока физическая Win ещё зажата.
                                if (winDown) ShareXKeys.SendWindowWinFast();
                                else ShareXKeys.SendWindowFast();
                                Editor.ActivateCropWhenEditorOpens();
                            }
                            else
                            {
                                // ShareX не запущен: поднимаем его в фоне, ждём отпускания
                                // модификаторов и только потом шлём обычное сочетание.
                                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                                {
                                    ShareXKeys.EnsureRunning();
                                    ShareXKeys.EnsureModifiersReleased();
                                    ShareXKeys.Send(0x78);
                                    Editor.ActivateCropWhenEditorOpens();
                                });
                            }
                        }
                        return (IntPtr)1;   // гасим M, чтобы Windows не свернула окно
                    }
                }

                // --- ; в редакторе ShareX: отмена последнего действия (Ctrl+Z) ---
                if (k.vkCode == 0xBA && Editor.IsShareXEditorActive() && !Editor.Patched)
                {
                    bool sctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                    bool salt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                    bool sshift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                    bool swin = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0;
                    if (!sctrl && !salt && !sshift && !swin)
                    {
                        if (wParam.ToInt32() == Native.WM_KEYDOWN && (DateTime.Now - lastSemicolon).TotalMilliseconds > 200)
                        {
                            lastSemicolon = DateTime.Now;
                            Emit(CommandNames.EditorUndo);
                        }
                        return (IntPtr)1;
                    }
                }
                // --- J в редакторе ShareX: свободное рисование + показ панелей ---
                if (k.vkCode == 0x4A && Editor.IsShareXEditorActive() && !Editor.Patched)
                {
                    bool jctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                    bool jalt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                    bool jshift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                    bool jwin = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0;
                    if (!jctrl && !jalt && !jshift && !jwin)
                    {
                        if (wParam.ToInt32() == Native.WM_KEYDOWN && (DateTime.Now - lastJ).TotalMilliseconds > 300)
                        {
                            lastJ = DateTime.Now;
                            Emit(CommandNames.EditorFreehand);
                        }
                        return (IntPtr)1;
                    }
                }
                // --- K в редакторе ShareX: обрезка + скрытие панелей ---
                if (k.vkCode == 0x4B && Editor.IsShareXEditorActive() && !Editor.Patched)
                {
                    bool kctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                    bool kalt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                    bool kshift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                    bool kwin = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0;
                    if (!kctrl && !kalt && !kshift && !kwin)
                    {
                        if (wParam.ToInt32() == Native.WM_KEYDOWN && (DateTime.Now - lastK).TotalMilliseconds > 300)
                        {
                            lastK = DateTime.Now;
                            Emit(CommandNames.EditorCrop);
                        }
                        return (IntPtr)1;   // K не отдаём редактору
                    }
                }
                // --- Win+, : снимок всего экрана; Win+. : снимок страницы браузера ---
                if (k.vkCode == 0xBC || k.vkCode == 0xBE)
                {
                    bool wDown = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0;
                    bool cDown = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                    bool aDown = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                    bool sDown = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                    if (wDown && !cDown && !aDown && !sDown)
                    {
                        if (wParam.ToInt32() == Native.WM_KEYDOWN && (DateTime.Now - lastComma).TotalMilliseconds > 300)
                        {
                            lastComma = DateTime.Now;

                            // Без этого shell увидит «одинокую» Win и откроет Пуск.
                            Native.keybd_event(0x87, 0x76, 0, IntPtr.Zero);
                            System.Threading.Thread.Sleep(20);
                            Native.keybd_event(0x87, 0x76, Native.KEYUP, IntPtr.Zero);

                            if (k.vkCode == 0xBC)
                            {
                                Emit(CommandNames.FullScreen);
                            }
                            else
                            {
                                Emit(CommandNames.Page);
                            }
                            System.Threading.ThreadPool.QueueUserWorkItem(delegate { CloseStartMenuIfOpened(); });
                        }
                        return (IntPtr)1;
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
                        // Патченный редактор сам закрывается по Ctrl+Alt+Shift+F6 (без сохранения).
                        if (k.vkCode == 0x75 && Editor.Patched)
                        {
                            return Native.CallNextHookEx(handle, nCode, wParam, lParam);
                        }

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

                                // Снимок из временной папки: Enter (Continue) сохранит его в папку снимков.
                                // Файл, открытый из папки (меню «Открыть в ShareX»), сохраняем поверх — Ctrl+S.
                                if (sendKey == 0x0D && Editor.IsFileBacked() && !Editor.IsTempEditor())
                                {
                                    Native.keybd_event(0x11, 0x1D, 0, IntPtr.Zero);
                                    System.Threading.Thread.Sleep(20);
                                    Native.keybd_event(0x53, 0x1F, 0, IntPtr.Zero);
                                    System.Threading.Thread.Sleep(40);
                                    Native.keybd_event(0x53, 0x1F, Native.KEYUP, IntPtr.Zero);
                                    Native.keybd_event(0x11, 0x1D, Native.KEYUP, IntPtr.Zero);
                                    Log.Write("gesture -> ctrl+s (overwrite)");

                                    // Файл сохранён — закрываем редактор, как это делает Enter.
                                    System.Threading.Thread.Sleep(600);
                                    Native.keybd_event(0x1B, 0x01, 0, IntPtr.Zero);
                                    Native.keybd_event(0x1B, 0x01, Native.KEYUP, IntPtr.Zero);
                                    Log.Write("editor closed");
                                    return;
                                }

                                if (sendKey == 0x1B)
                                {
                                    // Первый Esc снимает активный инструмент/выделение, следующий закрывает
                                    // редактор без сохранения. Доводим до закрытия одним жестом.
                                    for (int attempt = 1; attempt <= 3; attempt++)
                                    {
                                        if (!Editor.AnyOpen()) { Log.Write("editor closed after esc x" + (attempt - 1)); break; }
                                        Native.keybd_event(0x1B, 0x01, 0, IntPtr.Zero);
                                        Native.keybd_event(0x1B, 0x01, Native.KEYUP, IntPtr.Zero);
                                        Log.Write("gesture -> Esc #" + attempt);
                                        System.Threading.Thread.Sleep(140);
                                    }
                                    return;
                                }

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
                            Emit(CommandNames.VlcQuit);
                        }
                        return (IntPtr)1;
                    }
                }

                // --- Клавиша Меню в редакторе ShareX = отмена (Ctrl+Z) ---
                if (k.scanCode == 0x5D && Editor.IsShareXEditorActive() && !Editor.Patched)
                {
                    if (wParam.ToInt32() == Native.WM_KEYDOWN) Emit(CommandNames.EditorUndo);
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

    /// <summary>
    /// Низкоуровневый хук мыши. Нужен потому, что NotifyIcon отдаёт MouseDown и MouseUp
    /// почти одновременно (при нажатии), и удержание кнопки по его событиям не поймать.
    /// </summary>
    sealed class MouseHook : IDisposable
    {
        public event Action<Point> LeftDown;
        public event Action LeftUp;
        public event Action RightDown;
        public event Action<Point> ButtonDown;

        IntPtr handle;
        Native.HookProc proc;

        public IntPtr Handle { get { return handle; } }

        /// <summary>Переставляет хук (Windows может молча удалить LL-хук после таймаута).</summary>
        public void Reinstall()
        {
            Dispose();
            Install();
            Log.Write("mouse hook reinstalled = " + handle.ToInt64());
        }

        public void Install()
        {
            if (handle != IntPtr.Zero) return;
            proc = Callback;
            handle = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, proc, Native.GetModuleHandle(null), 0);
            Log.Write("mouse hook install = " + handle.ToInt64() + " err=" + Marshal.GetLastWin32Error());
        }

        IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    if (wParam == (IntPtr)Native.WM_LBUTTONDOWN)
                    {
                        Native.MSLLHOOKSTRUCT s = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                        Point p = new Point(s.pt.X, s.pt.Y);
                        Action<Point> d = LeftDown;
                        if (d != null) d(p);
                        Action<Point> any = ButtonDown;
                        if (any != null) any(p);
                    }
                    else if (wParam == (IntPtr)Native.WM_LBUTTONUP)
                    {
                        Action u = LeftUp;
                        if (u != null) u();
                    }
                    else if (wParam == (IntPtr)Native.WM_MBUTTONDOWN || wParam == (IntPtr)Native.WM_XBUTTONDOWN)
                    {
                        Native.MSLLHOOKSTRUCT ms = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                        Action<Point> anyBtn = ButtonDown;
                        if (anyBtn != null) anyBtn(new Point(ms.pt.X, ms.pt.Y));
                    }
                    else if (wParam == (IntPtr)Native.WM_RBUTTONDOWN)
                    {
                        Action r = RightDown;
                        if (r != null) r();

                        Native.MSLLHOOKSTRUCT rs = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                        Action<Point> anyR = ButtonDown;
                        if (anyR != null) anyR(new Point(rs.pt.X, rs.pt.Y));
                    }
                }
            }
            catch { }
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
        public static readonly string[] Names =
        {
            "Уголок кадра", "Фотокадр", "Горы", "Плёнка", "Монитор", "Стопка", "Диафрагма", "Ножницы"
        };

        static readonly Color TileColor = Color.FromArgb(140, 40, 40);   // #8C2828

        /// <summary>Иконка трея: вариант из меню, отрисованный с запасом и уменьшенный.</summary>
        public static Icon Create(int variant, int size, int percent)
        {
            int big = Math.Max(size, 16) * 3;
            using (Bitmap canvas = new Bitmap(big, big))
            {
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    Draw(g, variant, big / 120f, Math.Max(50, percent) / 100f);
                }

                using (Bitmap small = new Bitmap(size, size))
                {
                    using (Graphics g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(canvas, 0, 0, size, size);
                    }

                    IntPtr handle = small.GetHicon();
                    try
                    {
                        using (Icon temp = Icon.FromHandle(handle)) return (Icon)temp.Clone();
                    }
                    finally { Native.DestroyIcon(handle); }
                }
            }
        }

        /// <summary>Рисует вариант в координатах 120×120 с масштабом s.</summary>
        static void Draw(Graphics g, int variant, float s, float scale)
        {
            // Плитка без полей: занимает всё поле иконки.
            using (Brush tile = new SolidBrush(TileColor))
            using (GraphicsPath shape = Rounded.Rect(0, 0, 120 * s, 120 * s, 24 * s))
            {
                g.FillPath(tile, shape);
            }

            // Общий масштаб белого рисунка относительно центра плитки.
            g.TranslateTransform(60 * s, 60 * s);
            g.ScaleTransform(scale, scale);
            g.TranslateTransform(-60 * s, -60 * s);

            using (Pen white = new Pen(Color.White, 6 * s))
            using (Pen thin = new Pen(Color.White, 5 * s))
            using (Brush whiteBrush = new SolidBrush(Color.White))
            {
                white.StartCap = LineCap.Round;
                white.EndCap = LineCap.Round;
                white.LineJoin = LineJoin.Round;
                thin.StartCap = LineCap.Round;
                thin.EndCap = LineCap.Round;

                switch (variant)
                {
                    case 0: // Уголок кадра
                        g.DrawPath(white, Rounded.Rect(30 * s, 30 * s, 60 * s, 60 * s, 10 * s));
                        using (Brush tile = new SolidBrush(TileColor))
                            g.FillRectangle(tile, 74 * s, 74 * s, 24 * s, 24 * s);
                        g.DrawPath(thin, Rounded.Rect(74 * s, 74 * s, 18 * s, 18 * s, 4 * s));
                        break;

                    case 1: // Фотокадр
                        g.DrawPath(white, Rounded.Rect(28 * s, 34 * s, 64 * s, 54 * s, 9 * s));
                        g.FillEllipse(whiteBrush, 40 * s, 46 * s, 12 * s, 12 * s);
                        g.DrawLines(white, new PointF[]
                        {
                            new PointF(36 * s, 82 * s), new PointF(52 * s, 62 * s), new PointF(64 * s, 74 * s),
                            new PointF(72 * s, 66 * s), new PointF(86 * s, 82 * s)
                        });
                        break;

                    case 2: // Горы
                        g.FillEllipse(whiteBrush, 70 * s, 32 * s, 16 * s, 16 * s);
                        using (Brush snow = new SolidBrush(Color.White))
                            g.FillPolygon(snow, new PointF[]
                            {
                                new PointF(24 * s, 88 * s), new PointF(46 * s, 52 * s), new PointF(62 * s, 74 * s),
                                new PointF(74 * s, 60 * s), new PointF(98 * s, 88 * s)
                            });
                        break;

                    case 3: // Плёнка
                        g.DrawPath(thin, Rounded.Rect(42 * s, 36 * s, 36 * s, 48 * s, 4 * s));
                        for (int y = 40; y <= 82; y += 14)
                        {
                            g.FillRectangle(whiteBrush, 24 * s, (y - 5) * s, 10 * s, 6 * s);
                            g.FillRectangle(whiteBrush, 86 * s, (y - 5) * s, 10 * s, 6 * s);
                        }
                        break;

                    case 4: // Монитор со стрелкой
                        g.DrawPath(white, Rounded.Rect(26 * s, 32 * s, 68 * s, 46 * s, 8 * s));
                        g.DrawLine(white, 60 * s, 78 * s, 60 * s, 88 * s);
                        g.DrawLine(white, 46 * s, 90 * s, 74 * s, 90 * s);
                        g.DrawLine(white, 60 * s, 44 * s, 60 * s, 64 * s);
                        g.DrawLines(white, new PointF[]
                        {
                            new PointF(52 * s, 56 * s), new PointF(60 * s, 64 * s), new PointF(68 * s, 56 * s)
                        });
                        break;

                    case 5: // Стопка
                        using (Brush back = new SolidBrush(Color.FromArgb(130, Color.White)))
                            g.FillPath(back, Rounded.Rect(30 * s, 30 * s, 52 * s, 52 * s, 9 * s));
                        g.FillPath(whiteBrush, Rounded.Rect(44 * s, 44 * s, 50 * s, 50 * s, 9 * s));
                        using (Brush tile = new SolidBrush(TileColor))
                            g.FillPath(tile, Rounded.Rect(52 * s, 52 * s, 32 * s, 32 * s, 5 * s));
                        break;

                    case 6: // Диафрагма
                        g.DrawEllipse(white, 30 * s, 30 * s, 60 * s, 60 * s);
                        for (int i = 0; i < 6; i++)
                        {
                            double a = (i * 60 + 30) * Math.PI / 180.0;
                            double b = a + 0.55;
                            g.DrawLine(thin,
                                (float)(60 + 28 * Math.Cos(a)) * s, (float)(60 + 28 * Math.Sin(a)) * s,
                                (float)(60 + 12 * Math.Cos(b)) * s, (float)(60 + 12 * Math.Sin(b)) * s);
                        }
                        g.ResetTransform();
                        break;

                    case 7: // Ножницы
                        g.DrawEllipse(thin, 33 * s, 75 * s, 18 * s, 18 * s);
                        g.DrawEllipse(thin, 69 * s, 75 * s, 18 * s, 18 * s);
                        g.DrawLine(white, 48 * s, 76 * s, 76 * s, 40 * s);
                        g.DrawLine(white, 72 * s, 76 * s, 44 * s, 40 * s);
                        g.FillEllipse(whiteBrush, 56 * s, 56 * s, 8 * s, 8 * s);
                        break;
                }
                g.ResetTransform();
            }
        }
    }
    /// <summary>Снимок всего экрана нашим процессом: без активации окон, меню и подсказки остаются в кадре.</summary>
    static class ScreenCapture
    {
        public static bool TryCapture(out string file, out string error)
        {
            file = null;
            error = null;
            try
            {
                System.Drawing.Rectangle vs = System.Windows.Forms.SystemInformation.VirtualScreen;
                if (vs.Width <= 0 || vs.Height <= 0) { error = "экран не определён"; return false; }

                using (Bitmap bmp = new Bitmap(vs.Width, vs.Height))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(vs.Left, vs.Top, 0, 0, new Size(vs.Width, vs.Height));
                        DrawCursor(g, vs);
                    }

                    Directory.CreateDirectory(ShareXInfo.TempDir);
                    string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
                    string path = Path.Combine(ShareXInfo.TempDir, stamp + ".png");
                    int n = 1;
                    while (File.Exists(path))
                    {
                        path = Path.Combine(ShareXInfo.TempDir, stamp + "-" + n + ".png");
                        n++;
                    }
                    bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                    file = path;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
        /// <summary>GDI-снимок не содержит курсор — рисуем его сами по хотспоту.</summary>
        static void DrawCursor(Graphics g, Rectangle vs)
        {
            try
            {
                Native.CURSORINFO ci = new Native.CURSORINFO();
                ci.cbSize = Marshal.SizeOf(typeof(Native.CURSORINFO));
                if (!Native.GetCursorInfo(ref ci)) return;
                if ((ci.flags & 1) == 0) return;   // CURSOR_SHOWING

                Native.ICONINFO ii;
                if (!Native.GetIconInfo(ci.hCursor, out ii)) return;
                try
                {
                    int x = ci.ptScreenPos.X - vs.Left - ii.xHotspot;
                    int y = ci.ptScreenPos.Y - vs.Top - ii.yHotspot;
                    IntPtr hdc = g.GetHdc();
                    try { Native.DrawIconEx(hdc, x, y, ci.hCursor, 0, 0, 0, IntPtr.Zero, 0x0003); }
                    finally { g.ReleaseHdc(hdc); }
                }
                finally
                {
                    if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
                    if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
                }
            }
            catch { }
        }
    }
    /// <summary>
    /// Снимок окна по дескриптору: PrintWindow рисует содержимое окна даже под другими
    /// окнами, поэтому таскбар в кадр не попадает и переключать фокус не нужно.
    /// Берём клиентскую область — как ShareX с CaptureClientArea.
    /// </summary>
    static class WindowCapture
    {
        public static bool TryCapture(IntPtr hwnd, out string file, out string error)
        {
            file = null;
            error = null;
            try
            {
                if (Native.IsIconic(hwnd))
                {
                    Native.ShowWindow(hwnd, 9);      // SW_RESTORE
                    System.Threading.Thread.Sleep(250);
                }

                Native.RECT cr;
                Native.GetClientRect(hwnd, out cr);
                Native.POINT pt;
                pt.X = 0;
                pt.Y = 0;
                Native.ClientToScreen(hwnd, ref pt);

                int cw = cr.Right - cr.Left;
                int ch = cr.Bottom - cr.Top;
                if (cw < 50 || ch < 50) { error = "слишком маленькая клиентская область"; return false; }

                using (Bitmap bmp = new Bitmap(cw, ch))
                {
                    bool printed;
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        IntPtr hdc = g.GetHdc();
                        printed = Native.PrintWindow(hwnd, hdc, 2);   // PW_RENDERFULLCONTENT
                        g.ReleaseHdc(hdc);
                    }
                    Log.Write("window capture: printwindow=" + printed + " " + cw + "x" + ch);

                    // Некоторые окна с GPU-рендерингом PrintWindow отдают пустое — тогда снимаем с экрана.
                    if (!printed)
                    {
                        using (Graphics g = Graphics.FromImage(bmp))
                            g.CopyFromScreen(pt.X, pt.Y, 0, 0, new Size(cw, ch));
                    }

                    using (Graphics g = Graphics.FromImage(bmp))
                        DrawCursorIfInside(g, pt.X, pt.Y, cw, ch);

                    Directory.CreateDirectory(ShareXInfo.TempDir);
                    string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
                    string path = Path.Combine(ShareXInfo.TempDir, stamp + ".png");
                    int n = 1;
                    while (File.Exists(path))
                    {
                        path = Path.Combine(ShareXInfo.TempDir, stamp + "-" + n + ".png");
                        n++;
                    }
                    bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                    file = path;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>Рисует реальный курсор Windows, если он попал в снимаемую область.</summary>
        static void DrawCursorIfInside(Graphics g, int left, int top, int width, int height)
        {
            try
            {
                Native.CURSORINFO ci = new Native.CURSORINFO();
                ci.cbSize = Marshal.SizeOf(typeof(Native.CURSORINFO));
                if (!Native.GetCursorInfo(ref ci)) return;
                if ((ci.flags & 1) == 0) return;   // CURSOR_SHOWING

                Native.ICONINFO ii;
                if (!Native.GetIconInfo(ci.hCursor, out ii)) return;
                try
                {
                    int x = ci.ptScreenPos.X - left - ii.xHotspot;
                    int y = ci.ptScreenPos.Y - top - ii.yHotspot;
                    if (x < -8 || y < -8 || x > width || y > height) return;

                    IntPtr hdc = g.GetHdc();
                    try { Native.DrawIconEx(hdc, x, y, ci.hCursor, 0, 0, 0, IntPtr.Zero, 0x0003); }
                    finally { g.ReleaseHdc(hdc); }
                }
                finally
                {
                    if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
                    if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
                }
            }
            catch { }
        }
    }
    /// <summary>
    /// Снимок только области страницы браузера (без панелей и адресной строки).
    /// Прямоугольник берём у документа через UI Automation; у Zen сверху дополнительно
    /// лежит панель zen-appcontent-navbar-container, её низ и считаем началом страницы.
    /// </summary>
    static class PageCapture
    {
        public static bool TryCapture(IntPtr hwnd, out string file, out string error)
        {
            file = null;
            error = null;
            try
            {
                System.Windows.Automation.AutomationElement root =
                    System.Windows.Automation.AutomationElement.FromHandle(hwnd);
                if (root == null) { error = "UIA не видит окно"; return false; }

                System.Windows.Rect? page = FindPage(root);
                if (page == null) { error = "не найдена область страницы"; return false; }

                System.Windows.Rect r = page.Value;
                int x = (int)Math.Round(r.X);
                int y = (int)Math.Round(r.Y);
                int w = (int)Math.Round(r.Width);
                int h = (int)Math.Round(r.Height);
                if (w < 100 || h < 100) { error = "слишком маленькая область"; return false; }

                Directory.CreateDirectory(ShareXInfo.TempDir);
                // Имя как у ShareX: дата-время, чтобы файлы сортировались по времени.
                string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
                string path = Path.Combine(ShareXInfo.TempDir, stamp + ".png");
                int n = 1;
                while (File.Exists(path))
                {
                    path = Path.Combine(ShareXInfo.TempDir, stamp + "-" + n + ".png");
                    n++;
                }
                using (Bitmap bmp = new Bitmap(w, h))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                        g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
                    bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                }
                file = path;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        static System.Windows.Rect? FindPage(System.Windows.Automation.AutomationElement root)
        {
            var condition = new System.Windows.Automation.PropertyCondition(
                System.Windows.Automation.AutomationElement.ControlTypeProperty,
                System.Windows.Automation.ControlType.Document);
            var docEl = root.FindFirst(System.Windows.Automation.TreeScope.Descendants, condition);
            if (docEl == null) return null;
            System.Windows.Rect doc = docEl.Current.BoundingRectangle;
            if (doc.Width < 100 || doc.Height < 100) return null;
            if (doc.Left < 0 || doc.Top < 0) return null;

            // Ничего не отрезаем: прямоугольник документа уже равен области страницы
            // (боковая панель Zen слева в него не входит, сверху страница начинается с 16 px).
            return doc;
        }

    }

    /// <summary>Слоистое окно-превью: картинка кладётся в DIB-секцию и композитится DWM целиком.</summary>
    sealed class PreviewPopup : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SIZE
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("user32.dll")]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
        static extern void CopyMemory(IntPtr dest, IntPtr src, UIntPtr count);

        const int SW_SHOWNOACTIVATE = 4;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_SHOWWINDOW = 0x0040;
        const int SW_HIDE = 0;
        const int ULW_ALPHA = 2;
        const byte AC_SRC_OVER = 0;
        const byte AC_SRC_ALPHA = 1;

        public PreviewPopup()
        {
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00080000;   // WS_EX_LAYERED
                cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        public void ShowBitmap(Bitmap bmp)
        {
            IntPtr hDib = IntPtr.Zero;
            IntPtr hdcMem = IntPtr.Zero;
            IntPtr hdcScreen = IntPtr.Zero;
            System.Drawing.Imaging.BitmapData data = null;
            try
            {
                data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                    System.Drawing.Imaging.ImageLockMode.ReadOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);

                BITMAPINFO bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = bmp.Width;
                bmi.bmiHeader.biHeight = -bmp.Height;
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;

                IntPtr bits;
                hDib = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (hDib == IntPtr.Zero) { Log.Write("preview: CreateDIBSection failed"); return; }

                int bytes = Math.Abs(data.Stride) * bmp.Height;
                CopyMemory(bits, data.Scan0, (UIntPtr)(uint)bytes);

                hdcScreen = GetDC(IntPtr.Zero);
                hdcMem = CreateCompatibleDC(hdcScreen);
                IntPtr old = SelectObject(hdcMem, hDib);

                Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
                POINT ptDst;
                ptDst.X = area.Left + (area.Width - bmp.Width) / 2;
                ptDst.Y = area.Top + (int)(area.Height * 0.06);
                SIZE size;
                size.cx = bmp.Width;
                size.cy = bmp.Height;
                POINT ptSrc;
                ptSrc.X = 0;
                ptSrc.Y = 0;
                BLENDFUNCTION blend;
                blend.BlendOp = AC_SRC_OVER;
                blend.BlendFlags = 0;
                blend.SourceConstantAlpha = 255;
                blend.AlphaFormat = AC_SRC_ALPHA;

                bool ok = UpdateLayeredWindow(Handle, hdcScreen, ref ptDst, ref size, hdcMem, ref ptSrc, 0, ref blend, ULW_ALPHA);

                SelectObject(hdcMem, old);
                if (ok)
                {
                    SetWindowPos(Handle, HWND_TOPMOST, ptDst.X, ptDst.Y, size.cx, size.cy, SWP_NOACTIVATE | SWP_SHOWWINDOW);
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                }
                else Log.Write("preview: UpdateLayeredWindow failed");
            }
            catch (Exception ex) { Log.Write("preview: " + ex.Message); }
            finally
            {
                if (data != null) bmp.UnlockBits(data);
                if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
                if (hDib != IntPtr.Zero) DeleteObject(hDib);
                if (hdcScreen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdcScreen);
            }
        }

        public void HideImage()
        {
            if (IsHandleCreated) ShowWindow(Handle, SW_HIDE);
        }
    }
    /// <summary>Приложение-трей: меню, иконка, установка хука и ожидание Проводника.</summary>
    class TrayApp : ApplicationContext
    {
        readonly NotifyIcon tray;
        readonly HookManager hook;
        readonly Timer poll;
        Timer shellTimer;
        Timer fgTimer;
        // Клики по иконке считаем от физического нажатия: System.Threading.Timer
        // не зависит от потока, в котором доставляется событие хука мыши.
        System.Threading.Timer holdTimer;
        MouseHook mouseHook;
        Form marshal;
        ContextMenuStrip menu;
        DualListControl listControl;
        DateTime lastListOpen = DateTime.MinValue;
        DateTime lastLongPressAt = DateTime.MinValue;
        System.Windows.Forms.Timer hookWatch;
        CommandServer commandServer;
        System.Windows.Forms.Timer commandPoll;

        /// <summary>Папка файловой очереди команд: сюда может писать и обычный процесс.</summary>
        static string CommandFolder
        {
            get { return Path.Combine(Path.GetTempPath(), "ShotTool", "commands"); }
        }
        TouchpadRaw touchpad;
        const float TouchpadScale = 0.35f;   // пикселей на единицу координаты точпада
        readonly List<Form> openLists = new List<Form>();
        PreviewPopup preview;
        readonly object previewLock = new object();
        readonly Dictionary<string, Bitmap> previewCache = new Dictionary<string, Bitmap>();
        readonly Dictionary<string, DateTime> previewStamp = new Dictionary<string, DateTime>();
        volatile bool longPressFired;
        volatile bool pressInTray;
        IntPtr lastAppWindow = IntPtr.Zero;

        public TrayApp()
        {
            // Чистим старые временные снимки (старше суток).
            try
            {
                Directory.CreateDirectory(ShareXInfo.TempDir);
                foreach (string f in Directory.GetFiles(ShareXInfo.TempDir))
                {
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-1)) File.Delete(f);
                }
            }
            catch { }
            hook = new HookManager();
            hook.Command += HandleCommand;
            hook.Install();

            // Внешний интерфейс: те же команды можно послать через пайп (для InputHelper).
            commandServer = new CommandServer();
            commandServer.Handler = HandleCommand;
            commandServer.Start();
            Log.Write("command server started: \\\\.\\pipe\\" + CommandServer.PipeName);

            // Вторая дверь: файловая очередь в %TEMP% (доступна процессам без повышения прав).
            Directory.CreateDirectory(CommandFolder);
            commandPoll = new System.Windows.Forms.Timer();
            commandPoll.Interval = 120;
            commandPoll.Tick += delegate { PollCommands(); };
            commandPoll.Start();

            IconStyle.Load();
            tray = new NotifyIcon();
            tray.Icon = Icons.Create(IconStyle.Current, Math.Max(16, SystemInformation.SmallIconSize.Width), IconStyle.Percent);
            // Резервный путь: если глобальный хук мыши не отработал, клик всё равно откроет списки.
            tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if ((DateTime.Now - lastLongPressAt).TotalMilliseconds < 700) return;
                ShowLists();
            };
            tray.Text = "ShotTool " + AppInfo.Version;

            // Клики по иконке обрабатываем сами: NotifyIcon отдаёт MouseDown/MouseUp
            // почти одновременно, поэтому удержание по его событиям не поймать.
            // Скрытая форма: через неё с таймера удержания попадаем в UI-поток
            // (буфер обмена и уведомление требуют STA).
            marshal = new Form();
            IntPtr marshalHandle = marshal.Handle;
            mouseHook = new MouseHook();
            mouseHook.LeftDown += delegate(Point pt) { OnPhysicalDown(pt); };
            mouseHook.LeftUp += delegate { OnPhysicalUp(); };
            mouseHook.RightDown += delegate { if (marshal != null) marshal.BeginInvoke((Action)CloseRecentList); };
            mouseHook.ButtonDown += delegate(Point pt)
            {
                if (openLists.Count == 0 || marshal == null) return;
                foreach (Form list in openLists)
                {
                    if (list.Bounds.Contains(pt)) return;
                }
                marshal.BeginInvoke((Action)CloseRecentList);
            };
            mouseHook.Install();

            // Сырой ввод точпада: двухпальцевый свайп по списку.
            touchpad = new TouchpadRaw(Path.Combine(Path.GetTempPath(), "ShotTool.log"));
            touchpad.TwoFingerMoved += delegate(int dx)
            {
                if (listControl == null || openLists.Count == 0) return;
                listControl.ApplySwipeDelta((int)Math.Round(dx * TouchpadScale));
            };
            touchpad.TwoFingerEnded += delegate { if (listControl != null) listControl.EndSwipe(); };
            touchpad.Start();

            // Сторож: переставляем хук мыши, если Windows его сняла (трей перестаёт реагировать).
            hookWatch = new System.Windows.Forms.Timer();
            hookWatch.Interval = 120000;
            hookWatch.Tick += delegate { if (mouseHook != null) mouseHook.Reinstall(); };
            hookWatch.Start();

            // Kanata ставит хук последней — тогда она обрабатывает клавиши раньше нас.
            System.Threading.ThreadPool.QueueUserWorkItem(delegate { RestartKanata(); });

            preview = new PreviewPopup();
            IntPtr previewHandle = preview.Handle;   // создаём окно заранее

            menu = new ContextMenuStrip();
            menu.Opening += delegate { RebuildMenu(); };
            menu.Closed += delegate { HidePreview(); };
            RebuildMenu();
            tray.ContextMenuStrip = menu;

            // Раз в 40 мс проверяем, что хук жив (Windows может его снять при таймауте).
            poll = new Timer();
            poll.Interval = 40;
            poll.Tick += delegate
            {
                if (hook.Handle == IntPtr.Zero) hook.Install();
            };
            poll.Start();

            // Запоминаем последнее «настоящее» окно: клик по трею делает активным таскбар,
            // и без этого ShareX снимал бы панель задач вместо нужного окна.
            fgTimer = new Timer();
            fgTimer.Interval = 150;
            fgTimer.Tick += delegate { TrackForeground(); };
            fgTimer.Start();

            ShowTrayWhenShellReady();
            Log.Write("tray started");
        }

        /// <summary>
        /// При старте из задачи Планировщика Проводник может быть ещё не готов —
        /// ждём появления панели задач (Shell_TrayWnd), иначе иконка не создастся.
        /// </summary>
        /// <summary>Снимок всего экрана: при необходимости поднимаем ShareX.</summary>
        void ShotFullScreen()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                string file, error;
                if (ScreenCapture.TryCapture(out file, out error))
                {
                    if (marshal != null) marshal.BeginInvoke((Action)delegate { FinishCapture(file); });
                    return;
                }
                Log.Write("screen capture failed: " + error);

                // Запасной путь — через ShareX.
                ShareXKeys.EnsureRunning();
                ShareXKeys.Send(0x79);
                Editor.ActivateCropWhenEditorOpens();
            });
        }

        /// <summary>Короткий тап F12: отпускаем залипшие модификаторы и гасим CapsLock.</summary>
        void TapReset()
        {
            List<string> released = ModKeys.ReleaseAll();
            bool caps = ModKeys.ReleaseCapsLock();

            string msg;
            if (released.Count == 0 && !caps) msg = "No modifiers or CapsLock held";
            else
            {
                msg = released.Count > 0 ? "Released: " + string.Join(", ", released.ToArray()) : "";
                if (caps) msg += (msg.Length > 0 ? " | " : "") + "CapsLock off";
            }

            Log.Write("f12 tap: " + msg);
            if (marshal != null) marshal.BeginInvoke((Action)delegate { Notify(msg); });
        }
        /// <summary>Похоже ли окно на браузер; proc и cls — для лога и сообщения.</summary>
        static bool IsBrowserWindow(IntPtr hwnd, out string proc, out string cls)
        {
            proc = null;
            cls = null;
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;

            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            try { if (pid != 0) proc = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant(); } catch { }

            StringBuilder sb = new StringBuilder(256);
            Native.GetClassName(hwnd, sb, 256);
            cls = sb.ToString();

            if (proc == "zen" || proc == "firefox" || proc == "chrome" || proc == "msedge"
                || proc == "brave" || proc == "vivaldi" || proc == "opera"
                || proc == "librewolf" || proc == "waterfox" || proc == "floorp" || proc == "thorium")
                return true;

            // Chrome_WidgetWin_1 есть и у Electron — доверяем только Mozilla.
            return cls == "MozillaWindowClass";
        }
        /// <summary>Читает файловую очередь команд: каждая команда — отдельный *.cmd файл.</summary>
        void PollCommands()
        {
            try
            {
                foreach (string file in Directory.GetFiles(CommandFolder, "*.cmd"))
                {
                    string command;
                    try { command = File.ReadAllText(file).Trim(); }
                    catch { continue; }
                    try { File.Delete(file); } catch { }

                    if (command.Length > 0)
                    {
                        Log.Write("command file: " + command);
                        HandleCommand(command);
                    }
                }
            }
            catch { }
        }
        /// <summary>Принимает команду от хука или из пайпа и выполняет её в UI-потоке.</summary>
        void HandleCommand(string command)
        {
            if (marshal == null) return;
            marshal.BeginInvoke((Action)delegate { ExecuteCommand(command); });
        }

        /// <summary>Слой действий: единственная точка, где команды превращаются в операции.</summary>
        void ExecuteCommand(string command)
        {
            Log.Write("command: " + command);
            switch (command)
            {
                case CommandNames.FullScreen: ShotFullScreen(); break;
                case CommandNames.Page: CapturePageOfBrowser(); break;
                case CommandNames.F12Tap: TapReset(); break;
                case CommandNames.EditorCrop: Editor.CropAndHide(); break;
                case CommandNames.EditorFreehand: Editor.FreehandAndShow(); break;
                case CommandNames.EditorUndo: Editor.SendCtrlZ(); break;
                case CommandNames.ListClose: CloseRecentList(); break;
                case CommandNames.VlcQuit: System.Threading.ThreadPool.QueueUserWorkItem(delegate { Vlc.Quit(); }); break;
                case CommandNames.Ping: break;
                default: Log.Write("unknown command: " + command); break;
            }
        }
        /// <summary>Win+. — снимок только области страницы активного браузера.</summary>
        void CapturePageOfBrowser()
        {
            IntPtr target = Native.GetForegroundWindow();
            if (target == IntPtr.Zero || IsShellWindow(target) || !Native.IsWindowVisible(target)) target = lastAppWindow;

            string proc;
            string cls;
            bool browser = IsBrowserWindow(target, out proc, out cls);
            Log.Write("page capture: proc=" + (proc ?? "?") + " class=" + (cls ?? "?") + " ok=" + browser);

            if (!browser)
            {
                Notify("Активное окно — не браузер: " + (proc ?? "?") + " / " + (cls ?? "?"));
                return;
            }

            IntPtr hwnd = target;
            if (marshal != null) marshal.BeginInvoke((Action)delegate { CapturePage(hwnd); });
        }
        /// <summary>Снимок окна, активного до клика по трею: без переключения фокуса и без таскбара.</summary>
        void ShotWindow()
        {
            IntPtr target = lastAppWindow;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                if (target != IntPtr.Zero && Native.IsWindow(target))
                {
                    string file, error;
                    if (WindowCapture.TryCapture(target, out file, out error))
                    {
                        if (marshal != null)
                            marshal.BeginInvoke((Action)delegate { FinishCapture(file); });
                        return;
                    }
                    Log.Write("window capture failed: " + error);
                }

                // Запасной путь — через ShareX ActiveWindow (если окно уже недоступно).
                ShareXKeys.EnsureRunning();
                ShareXKeys.EnsureModifiersReleased();
                ShareXKeys.Send(0x78);              // Ctrl+Alt+Shift+F9
                Editor.ActivateCropWhenEditorOpens();
            });
        }

        /// <summary>Финал для наших снимков: буфер обмена и открытие в редакторе ShareX.</summary>
        void FinishCapture(string file)
        {
            try
            {
                using (Image img = Image.FromFile(file)) Clipboard.SetImage(img);
            }
            catch (Exception ex) { Log.Write("clipboard: " + ex.Message); }

            Log.Write("captured: " + file);

            try
            {
                Editor.OpenFileInEditor(file);
                Editor.LastTempName = Path.GetFileName(file);
                Log.Write("editor opened");
            }
            catch (Exception ex)
            {
                Log.Write("editor: " + ex.Message);
                Notify("Снимок: " + Path.GetFileName(file));
            }
        }

        /// <summary>Окно оболочки (таскбар, трей, рабочий стол) — его не запоминаем.</summary>
        static bool IsShellWindow(IntPtr h)
        {
            StringBuilder sb = new StringBuilder(256);
            Native.GetClassName(h, sb, 256);
            string c = sb.ToString();
            return c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" || c == "TrayNotifyWnd"
                || c == "NotifyIconOverflowWindow" || c == "Progman" || c == "WorkerW"
                || c == "Windows.UI.Core.CoreWindow" || c == "MultitaskingViewFrame"
                || c == "WinUIDesktopWin32WindowClass";   // оверлеи PowerToys (Shortcut Guide)
        }

        /// <summary>Запоминаем foreground-окно, если это обычное приложение, а не оболочка.</summary>
        void TrackForeground()
        {
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero || !Native.IsWindowVisible(h)) return;
            if (IsShellWindow(h)) return;

            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid == 0) return;
            if (pid == (uint)Process.GetCurrentProcess().Id) return;

            // PowerToys (Shortcut Guide и пр.) — не «активное приложение».
            try
            {
                string name = Process.GetProcessById((int)pid).ProcessName;
                if (name.StartsWith("PowerToys", StringComparison.OrdinalIgnoreCase)) return;
            }
            catch { }

            lastAppWindow = h;
        }

        /// <summary>
        /// Физическое нажатие левой кнопки. Если оно пришлось на нашу иконку —
        /// запускаем таймер удержания и готовим распознавание двойного клика.
        /// </summary>
        void OnPhysicalDown(Point pt)
        {
            // Клик мимо открытого списка закрывает его.
            if (openLists.Count > 0 && marshal != null)
            {
                bool inside = false;
                foreach (Form l in openLists)
                {
                    if (l.Bounds.Contains(pt)) { inside = true; break; }
                }
                if (!inside) marshal.BeginInvoke((Action)CloseRecentList);
            }

            pressInTray = IsOnTrayIcon(pt);
            if (!pressInTray) return;
            Log.Write("tray physical down");
            longPressFired = false;
            if (holdTimer != null)
            {
                holdTimer.Dispose();
                holdTimer = null;
            }
            holdTimer = new System.Threading.Timer(delegate
            {
                if (!pressInTray) return;
                longPressFired = true;
                lastLongPressAt = DateTime.Now;
                Log.Write("tray hold fired");
                OnLongPress();
            }, null, 700, System.Threading.Timeout.Infinite);
        }

        /// <summary>
        /// Физическое отпускание: удержание уже обработано, иначе сразу открываем списки.
        /// Двойной клик не различается — задержки на ожидание второго клика нет.
        /// </summary>
        void OnPhysicalUp()
        {
            if (!pressInTray) return;
            pressInTray = false;
            if (holdTimer != null)
            {
                holdTimer.Dispose();
                holdTimer = null;
            }
            Log.Write("tray physical up long=" + longPressFired);
            if (longPressFired)
            {
                longPressFired = false;
                return;
            }

            // Двойной клик больше не используется: список открывается сразу по отпусканию.
            if (marshal != null) marshal.BeginInvoke((Action)ShowLists);
        }
        /// <summary>Точка внутри иконки трея (или, как запасной вариант, области уведомлений).</summary>
        bool IsOnTrayIcon(Point pt)
        {
            Native.RECT r;
            if (TryGetTrayIconRect(out r))
                return pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom;
            if (TryGetNotifyAreaRect(out r))
                return pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom;
            return false;
        }

        /// <summary>Прямоугольник нашей иконки через Shell_NotifyIconGetRect (поля NotifyIcon — приватные).</summary>
        bool TryGetTrayIconRect(out Native.RECT rect)
        {
            rect = new Native.RECT();
            try
            {
                object window = null;
                uint id = 0;
                foreach (FieldInfo f in typeof(NotifyIcon).GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    object v = f.GetValue(tray);
                    if (v == null) continue;
                    if (v.GetType().Name.IndexOf("NativeWindow", StringComparison.OrdinalIgnoreCase) >= 0) window = v;
                    if (f.Name == "id" || f.Name == "_id") id = Convert.ToUInt32(v);
                }
                if (window == null) return false;
                PropertyInfo hp = window.GetType().GetProperty("Handle");
                if (hp == null) return false;
                IntPtr hWnd = (IntPtr)hp.GetValue(window, null);
                if (hWnd == IntPtr.Zero) return false;

                Native.NOTIFYICONIDENTIFIER nid = new Native.NOTIFYICONIDENTIFIER();
                nid.cbSize = (uint)Marshal.SizeOf(typeof(Native.NOTIFYICONIDENTIFIER));
                nid.hWnd = hWnd;
                nid.uID = id;
                return Native.Shell_NotifyIconGetRect(ref nid, out rect) == 0;
            }
            catch { return false; }
        }

        /// <summary>Запасной вариант: прямоугольник области уведомлений на панели задач.</summary>
        bool TryGetNotifyAreaRect(out Native.RECT rect)
        {
            rect = new Native.RECT();
            IntPtr trayWnd = Native.FindWindow("Shell_TrayWnd", null);
            if (trayWnd != IntPtr.Zero)
            {
                IntPtr notify = Native.FindWindowEx(trayWnd, IntPtr.Zero, "TrayNotifyWnd", null);
                if (notify != IntPtr.Zero && Native.GetWindowRect(notify, out rect)) return true;
            }
            IntPtr overflow = Native.FindWindow("NotifyIconOverflowWindow", null);
            if (overflow != IntPtr.Zero && Native.IsWindowVisible(overflow))
            {
                Native.RECT r;
                if (Native.GetWindowRect(overflow, out r))
                {
                    rect = r;
                    return true;
                }
            }
            return false;
        }
        void OnLongPress()
        {
            IntPtr target = Native.GetForegroundWindow();
            if (target == IntPtr.Zero || IsShellWindow(target) || !Native.IsWindowVisible(target)) target = lastAppWindow;

            string proc;
            string cls;
            bool browser = IsBrowserWindow(target, out proc, out cls);
            Log.Write("long press: proc=" + (proc ?? "?") + " class=" + (cls ?? "?") + " ok=" + browser);
            if (!browser)
            {
                OpenShotsFolder();
                return;
            }

            IntPtr hwnd = target;
            if (marshal != null) marshal.BeginInvoke((Action)delegate { CapturePage(hwnd); });
        }

        /// <summary>Снимок области страницы в UI-потоке (буфер обмена) и уведомление.</summary>
        void CapturePage(IntPtr hwnd)
        {
            // UIA-захват — в фоне: на UI-потоке он блокирует хуки и провоцирует меню Пуск.
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (Native.IsIconic(hwnd))
                    {
                        Native.ShowWindow(hwnd, 9);          // SW_RESTORE
                        Native.SetForegroundWindow(hwnd);
                        System.Threading.Thread.Sleep(350);
                    }

                    string file, error;
                    if (!PageCapture.TryCapture(hwnd, out file, out error))
                    {
                        Log.Write("page capture failed: " + error);
                        Notify("Не удалось снять страницу: " + error);
                        return;
                    }

                    if (marshal != null) marshal.BeginInvoke((Action)delegate { FinishCapture(file); });
                    else FinishCapture(file);
                }
                catch (Exception ex)
                {
                    Log.Write("page capture: " + ex.Message);
                    Notify("Ошибка снимка страницы: " + ex.Message);
                }
            });
        }

        void Notify(string text)
        {
            try { tray.ShowBalloonTip(2500, "ShotTool", text, ToolTipIcon.Info); } catch { }
        }

        void OpenShotsFolder()
        {
            try
            {
                // Открываем папку и сразу выделяем в ней самый свежий снимок.
                string newest = null;
                DateTime newestTime = DateTime.MinValue;
                if (Directory.Exists(ShareXInfo.ShotsDir))
                {
                    foreach (string f in Directory.GetFiles(ShareXInfo.ShotsDir))
                    {
                        DateTime t = File.GetLastWriteTime(f);
                        if (t > newestTime)
                        {
                            newestTime = t;
                            newest = f;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(newest))
                    Process.Start("explorer.exe", "/select,\"" + newest + "\"");
                else
                    Process.Start("explorer.exe", "\"" + ShareXInfo.ShotsDir + "\"");
            }
            catch (Exception ex) { Log.Write("open shots folder: " + ex.Message); }
        }

        /// <summary>Открывает локальный CHANGELOG.md (лежит рядом с exe) в приложении по умолчанию.</summary>
        void OpenChangelog()
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CHANGELOG.md");
                if (!File.Exists(path))
                {
                    MessageBox.Show("CHANGELOG.md не найден рядом с приложением.", "ShotTool");
                    return;
                }
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Write("changelog: " + ex.Message);
                MessageBox.Show("Не удалось открыть CHANGELOG.md: " + ex.Message, "ShotTool");
            }
        }

        /// <summary>Перезапуск приложения через задачу Планировщика RestartShotTool.</summary>
        void RestartApp()
        {
            try
            {
                Process.Start("schtasks.exe", "/Run /TN \"RestartShotTool\"");
                Log.Write("restart requested");
            }
            catch (Exception ex) { Log.Write("restart: " + ex.Message); }
            ExitThread();
        }
        /// <summary>Список последних снимков по левому клику на иконке: только файлы.</summary>
        /// <summary>Окно с двумя колонками по левому клику: слева скриншоты, справа загрузки.</summary>
        void ShowLists()
        {
            // Дублируем вызовы (хук + NotifyIcon): открываем не чаще раза в 350 мс.
            if ((DateTime.Now - lastListOpen).TotalMilliseconds < 350) return;
            lastListOpen = DateTime.Now;
            Log.Write("open lists");
            string plodDir = Path.Combine(ShareXInfo.DownloadsDir, "Claude");
            List<string> shots = RecentFiles(ShareXInfo.ShotsDir, 10);
            List<string> downloads = RecentFiles(ShareXInfo.DownloadsDir, 10);
            List<string> plod = RecentFiles(plodDir, 10);

            DualListControl control = new DualListControl();
            control.Columns = new List<ListColumn>
            {
                new ListColumn { Files = shots, Header = "Скриншоты", Folder = ShareXInfo.ShotsDir, HeaderClick = delegate { OpenFolderSelectNewest(ShareXInfo.ShotsDir); } },
                new ListColumn { Files = downloads, Header = "Загрузки", Folder = ShareXInfo.DownloadsDir, HeaderClick = delegate { OpenFolderSelectNewest(ShareXInfo.DownloadsDir); } },
                new ListColumn { Files = plod, Header = "Claude", Folder = plodDir, HeaderClick = delegate { OpenFolderSelectNewest(plodDir); } }
            };
            control.Hover = delegate(string path)
            {
                if (path != null) ShowPreview(null, path);
                else HidePreview();
            };
            control.Copy = delegate(string path) { CopyFileToClipboard(path); };
            control.Delete = delegate(string path) { DeleteFile(path); };
            control.DeleteSelected = delegate { DeleteSelectedFiles(); };
            control.Reveal = delegate(string path) { RevealFile(path); };
            control.TerminalReveal = delegate(string path) { RevealInTerminal(path); };
            control.Trace = delegate(string text) { Log.Write("list " + text); };
            control.PadButtonDown = delegate { return touchpad != null && touchpad.ButtonDown; };
            // Временно: свайп-удаление только пишет в лог, файлы не трогаем.
            control.SwipeDelete = delegate(string path) { DeleteFile(path); };
            control.SwipeCopy = delegate(string path) { CopyFileToClipboard(path, true); };
            control.Open = delegate(string path, int column)
            {
                Log.Write("open: " + Path.GetFileName(path) + " column=" + column);                try
                {
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    bool image = ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".gif" || ext == ".bmp";
                    if (image) Editor.OpenFileInEditor(path);
                    else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    HidePreview();
                    CloseRecentList();
                }
                catch (Exception ex) { Log.Write("open file: " + ex.Message); }
            };
            listControl = control;
            control.Measure();
            Size target = control.Size;   // фиксируем до Dock=Fill

            // Безрамочное окно ровно по размеру контрола — без белых полей меню.
            Form host = new Form();
            host.FormBorderStyle = FormBorderStyle.None;
            host.StartPosition = FormStartPosition.Manual;
            host.ShowInTaskbar = false;
            host.TopMost = true;
            host.BackColor = SystemColors.Menu;
            host.Padding = Padding.Empty;
            host.AutoScaleMode = AutoScaleMode.None;
            control.Dock = DockStyle.Fill;
            host.Controls.Add(control);
            host.ClientSize = target;
            try
            {
                IntPtr rgn = Native.CreateRoundRectRgn(0, 0, host.Width + 1, host.Height + 1, 36, 36);
                host.Region = Region.FromHrgn(rgn);
            }
            catch { }

            openLists.Clear();
            openLists.Add(host);

            List<string> all = new List<string>(shots);
            foreach (string f in downloads) if (!all.Contains(f)) all.Add(f);
            foreach (string f in plod) if (!all.Contains(f)) all.Add(f);
            PrunePreviewCache(all);
            Rectangle screenArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            int pmaxW = Math.Max(200, (int)(screenArea.Width * 0.66));
            int pmaxH = Math.Max(150, (int)(screenArea.Height * 0.60));
            foreach (string file in all)
            {
                string path = file;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate { PreloadPreview(path, pmaxW, pmaxH); });
            }

            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int anchorX = Cursor.Position.X;
            int anchorY = Cursor.Position.Y;
            Native.RECT icon;
            if (TryGetTrayIconRect(out icon))
            {
                anchorX = (icon.Left + icon.Right) / 2;
                anchorY = icon.Top;
            }

            int posX = anchorX - control.Width / 2;
            int posY = anchorY - control.Height - 10;
            if (posX < wa.Left) posX = wa.Left;
            if (posY < wa.Top) posY = wa.Top;
            if (posX + control.Width > wa.Right) posX = wa.Right - control.Width;

            host.Location = new Point(posX, posY);
            // Деактивация закрывает список, но игнорируем мгновенную при показе окна.
            DateTime shownAt = DateTime.Now;
            bool becameActive = false;
            host.Activated += delegate { becameActive = true; };
            host.Deactivate += delegate
            {
                if (!becameActive) return;
                if ((DateTime.Now - shownAt).TotalMilliseconds < 300) return;
                CloseRecentList();
            };

            host.Show();
            if (Native.GetForegroundWindow() != host.Handle) Editor.ForceForeground(host.Handle);
        }
        /// <summary>Скрипт, который держит заголовок вкладки равным текущему каталогу.</summary>
        static string TerminalScript()
        {
            return "$o = $function:prompt; " +
                   "function global:prompt { $Host.UI.RawUI.WindowTitle = 'ShotTool: ' + (Get-Location).Path; & $o }; " +
                   "$Host.UI.RawUI.WindowTitle = 'ShotTool: ' + (Get-Location).Path";
        }

        static string EncodeScript(string text)
        {
            return Convert.ToBase64String(Encoding.Unicode.GetBytes(text));
        }
        /// <summary>Терминал в нужной папке: существующая вкладка, вкладка в текущем окне или новое окно.</summary>
        void OpenTerminalAt(string folder)
        {
            try
            {
                if (TryActivateTerminalTab(folder)) return;

                bool running = Process.GetProcessesByName("WindowsTerminal").Length > 0;
                string pwshArgs = "pwsh.exe -NoExit -EncodedCommand " + EncodeScript(TerminalScript());
                if (running) Process.Start("wt.exe", "-w 0 new-tab -d \"" + folder + "\" " + pwshArgs);
                else Process.Start("wt.exe", "new-tab -d \"" + folder + "\" " + pwshArgs);
                System.Threading.Thread.Sleep(400);
                BringTerminalToFront();
                Log.Write("terminal opened: " + folder + " inTab=" + running);
            }
            catch (Exception ex)
            {
                Log.Write("terminal: " + ex.Message);
                try { Process.Start("cmd.exe", "/K cd /d \"" + folder + "\""); } catch { }
            }
        }

        /// <summary>Переключается на уже открытую вкладку терминала с этой папкой, если она есть.</summary>
        /// <summary>Поднимает окно Windows Terminal на передний план (в том числе из свёрнутого).</summary>
        void BringTerminalToFront()
        {
            try
            {
                IntPtr found = IntPtr.Zero;
                Native.EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    StringBuilder sb = new StringBuilder(128);
                    Native.GetClassName(h, sb, 128);
                    if (sb.ToString() == "CASCADIA_HOSTING_WINDOW_CLASS" && Native.IsWindowVisible(h))
                    {
                        found = h;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);

                if (found == IntPtr.Zero) return;
                if (Native.IsIconic(found)) Native.ShowWindow(found, 9);   // SW_RESTORE
                Editor.ForceForeground(found);
                Log.Write("terminal brought to front");
            }
            catch (Exception ex) { Log.Write("terminal focus: " + ex.Message); }
        }
        bool TryActivateTerminalTab(string folder)
        {
            try
            {
                System.Windows.Automation.AutomationElement root = System.Windows.Automation.AutomationElement.RootElement;
                var windows = root.FindAll(System.Windows.Automation.TreeScope.Children,
                    new System.Windows.Automation.PropertyCondition(
                        System.Windows.Automation.AutomationElement.ClassNameProperty, "CASCADIA_HOSTING_WINDOW_CLASS"));

                foreach (System.Windows.Automation.AutomationElement window in windows)
                {
                    var tabs = window.FindAll(System.Windows.Automation.TreeScope.Descendants,
                        new System.Windows.Automation.PropertyCondition(
                            System.Windows.Automation.AutomationElement.ControlTypeProperty,
                            System.Windows.Automation.ControlType.TabItem));

                    foreach (System.Windows.Automation.AutomationElement tab in tabs)
                    {
                        string name = tab.Current.Name ?? "";
                        bool match = name.IndexOf(folder, StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!match) continue;

                        object pattern;
                        if (tab.TryGetCurrentPattern(System.Windows.Automation.SelectionItemPattern.Pattern, out pattern))
                        {
                            ((System.Windows.Automation.SelectionItemPattern)pattern).Select();
                            IntPtr wtHwnd = new IntPtr(window.Current.NativeWindowHandle);
                            if (Native.IsIconic(wtHwnd)) Native.ShowWindow(wtHwnd, 9);
                            Editor.ForceForeground(wtHwnd);
                            Log.Write("terminal tab activated: " + name);
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Write("terminal uia: " + ex.Message); }
            return false;
        }
        /// <summary>Тап + второй тап с удержанием: закрыть список, имя файла в буфер, терминал в папке.</summary>
        void RevealInTerminal(string path)
        {
            string name = Path.GetFileName(path);
            string folder = Path.GetDirectoryName(path);
            Log.Write("terminal reveal: " + folder + " / " + name);

            // Закрытие и буфер — на UI-потоке; UIA-поиск вкладки — в фоне, чтобы не блокировать хук мыши.
            if (marshal != null)
            {
                marshal.BeginInvoke((Action)delegate
                {
                    HidePreview();
                    CloseRecentList();
                    try { Clipboard.SetText(name); } catch (Exception ex) { Log.Write("clipboard name: " + ex.Message); }
                });
            }
            else
            {
                HidePreview();
                CloseRecentList();
                try { Clipboard.SetText(name); } catch { }
            }

            System.Threading.ThreadPool.QueueUserWorkItem(delegate { OpenTerminalAt(folder); });
        }
        /// <summary>Открывает Проводник с выделением файла (долгое нажатие на строке).</summary>
        /// <summary>Удержание на строке: закрыть список и превью, открыть Проводник с выделением файла.</summary>
        void RevealFile(string path)
        {
            Action open = delegate
            {
                HidePreview();
                CloseRecentList();
                try { Process.Start("explorer.exe", "/select,\"" + path + "\""); }
                catch (Exception ex) { Log.Write("reveal: " + ex.Message); }
            };

            if (marshal != null) marshal.BeginInvoke(open);
            else open();
        }

        /// <summary>Удаляет все отмеченные файлы (обе колонки) и обновляет списки.</summary>
        void DeleteSelectedFiles()
        {
            if (listControl == null) return;

            List<string> victims = new List<string>();
            foreach (string file in listControl.Selected) victims.Add(file);

            if (victims.Count == 0)
            {
                Notify("Ничего не выбрано");
                return;
            }

            int deleted = 0;
            foreach (string file in victims)
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                    if (!File.Exists(file))
                    {
                        deleted++;
                        listControl.Selected.Remove(file);
                        Log.Write("deleted: " + file);
                    }
                }
                catch (Exception ex) { Log.Write("delete: " + ex.Message); }
            }

            if (deleted == 0)
            {
                Notify("Не удалось удалить");
                return;
            }

            lock (previewLock)
            {
                foreach (string file in victims)
                {
                    Bitmap bmp;
                    if (previewCache.TryGetValue(file, out bmp))
                    {
                        previewCache.Remove(file);
                        previewStamp.Remove(file);
                        if (bmp != null) bmp.Dispose();
                    }
                }
            }

            listControl.SetFiles(RecentFiles(ShareXInfo.ShotsDir, 10), RecentFiles(ShareXInfo.DownloadsDir, 10));
        }
        /// <summary>Удаляет файл с диска и плавно перестраивает оба списка.</summary>
        void DeleteFile(string path)
        {
            try
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Write("delete: " + ex.Message);
                Notify("Не удалось удалить: " + Path.GetFileName(path));
                return;
            }

            if (File.Exists(path))
            {
                Notify("Не удалось удалить: " + Path.GetFileName(path));
                return;
            }

            Log.Write("deleted: " + path);

            // Убираем снимок из кэша превью.
            lock (previewLock)
            {
                Bitmap bmp;
                if (previewCache.TryGetValue(path, out bmp))
                {
                    previewCache.Remove(path);
                    previewStamp.Remove(path);
                    if (bmp != null) bmp.Dispose();
                }
            }

            if (listControl != null)
            {
                listControl.SetFiles(
                    RecentFiles(ShareXInfo.ShotsDir, 10),
                    RecentFiles(ShareXInfo.DownloadsDir, 10),
                    RecentFiles(Path.Combine(ShareXInfo.DownloadsDir, "plod"), 10));
            }
        }
        /// <summary>Открывает папку в Проводнике и выделяет самый свежий файл.</summary>
        void OpenFolderSelectNewest(string folder)
        {
            try
            {
                string newest = null;
                DateTime newestTime = DateTime.MinValue;
                if (Directory.Exists(folder))
                {
                    foreach (string f in Directory.GetFiles(folder))
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext != ".png" && ext != ".jpg" && ext != ".jpeg" && ext != ".webp" && ext != ".gif" && ext != ".bmp" && ext != ".webm") continue;

                        DateTime ft = File.GetLastWriteTime(f);
                        if (ft > newestTime)
                        {
                            newestTime = ft;
                            newest = f;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(newest))
                    Process.Start("explorer.exe", "/select,\"" + newest + "\"");
                else
                    Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception ex) { Log.Write("open folder: " + ex.Message); }
        }
        /// <summary>Закрывает список последних снимков (по клику вне меню).</summary>
        void CloseRecentList()
        {
            foreach (Form list in openLists.ToArray())
            {
                try { list.Close(); } catch { }
            }
            openLists.Clear();
            HidePreview();
        }
        /// <summary>Собирает меню заново: пять последних снимков идут отдельной секцией.</summary>
        /// <summary>Таблица всех переназначений клавиш, жестов и кликов.</summary>
        void ShowRemaps()
        {
            Form f = new Form();
            f.Text = "Все переназначения — ShotTool";
            f.StartPosition = FormStartPosition.CenterScreen;
            f.AutoScaleMode = AutoScaleMode.None;
            f.Padding = new Padding(8);
            f.MinimizeBox = false;
            f.MaximizeBox = false;

            DataGridView grid = new DataGridView();
            grid.Dock = DockStyle.Fill;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.AllowUserToResizeRows = false;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.MultiSelect = false;
            grid.BackgroundColor = SystemColors.Window;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
            grid.Columns.Add("key", "Что нажимаем");
            grid.Columns.Add("act", "Что делает ShotTool");
            grid.Columns[0].FillWeight = 34;
            grid.Columns[1].FillWeight = 66;
            string[,] rows =
            {
                { "F12 — короткое нажатие", "Сбрасывает зажатые модификаторы и CapsLock" },
                { "F12 — удержание ~0.9 с", "Снимок всего экрана: ShareX с обрезкой и скрытыми панелями" },
                { "Win+M или Ctrl+Alt+M", "Снимок активного окна без смены фокуса" },
                { "Win+,", "Снимок всего экрана: ShareX с обрезкой и скрытыми панелями" },
                { "Win+.", "Снимок страницы активного браузера" },
                { "Fn+клавиша (HONOR)", "Событие Fn пропускается, действие не назначено" },
                { "Тачпад, 3 пальца вниз (Ctrl+Alt+Shift+F7)", "Enter в редакторе ShareX — сохранить" },
                { "Тачпад, 3 пальца вверх (Ctrl+Alt+Shift+F6)", "Esc в редакторе ShareX — отмена; в VLC — выход" },
                { "Тачпад, касание 3 пальцами", "Ctrl+V — глобальная вставка (настроена в Windows)" },
                { "K в редакторе ShareX", "Выбрать обрезку и скрыть панели инструментов" },
                { "J в редакторе ShareX", "Свободное рисование и вернуть панели" },
                { "; в редакторе ShareX", "Отменить последнее действие (Ctrl+Z)" },
                { "Клавиша Меню в редакторе ShareX", "Отменить последнее действие (Ctrl+Z)" },
                { "Левый клик по иконке в трее", "Окно с колонками «Скриншоты», «Загрузки» и «Claude»" },
                { "Правый клик по иконке", "Контекстное меню: снимки, рамка, переназначения, перезапуск, выход" },
                { "Клик по файлу в списке", "Изображения — ShareX, видео — приложение по умолчанию" },
                { "Удержание на файле (кнопка точпада)", "Открыть Проводник с выделением файла" },
                { "Тап + второй тап с удержанием", "Терминал в папке файла и имя файла в буфер" },
                { "Свайп двумя пальцами влево", "Удалить файл после сообщения на строке" },
                { "Свайп двумя пальцами вправо", "Скопировать файл в буфер обмена" },
                { "Удержание корзины в шапке (0.5 с)", "Удалить все выбранные файлы" },
                { "Клик по времени в строке", "Галочка выбора файла (можно выбрать несколько)" },
                { "Перетаскивание файла", "Все выбранные файлы вставляются в окно назначения" },
                { "Клик по заголовку колонки", "Открыть папку и выделить свежий файл" },
                { "Esc или клик мимо списка", "Закрыть список" },            };

            for (int i = 0; i < rows.GetLength(0); i++) grid.Rows.Add(rows[i, 0], rows[i, 1]);

            f.Controls.Add(grid);

            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            f.ClientSize = new Size(Math.Min(1200, wa.Width - 80), Math.Min(820, wa.Height - 80));
            f.ShowDialog();
        }
        /// <summary>Переключает иконку трея, запоминает выбор и обновляет меню.</summary>
        void SetIconStyle(int index)
        {
            IconStyle.Current = index;
            IconStyle.Save();
            tray.Icon = Icons.Create(index, Math.Max(16, SystemInformation.SmallIconSize.Width), IconStyle.Percent);
            RebuildMenu();
        }

        /// <summary>Меняет размер белого рисунка у всех иконок и запоминает выбор.</summary>
        void SetIconScale(int percent)
        {
            IconStyle.Percent = percent;
            IconStyle.Save();
            tray.Icon = Icons.Create(IconStyle.Current, Math.Max(16, SystemInformation.SmallIconSize.Width), IconStyle.Percent);
            // Резервный путь: если глобальный хук мыши не отработал, клик всё равно откроет списки.
            tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if ((DateTime.Now - lastLongPressAt).TotalMilliseconds < 700) return;
                ShowLists();
            };
            RebuildMenu();
        }

        /// <summary>Перезапускает Kanata, чтобы её хук стал последним и обрабатывал клавиши раньше нашего.</summary>
        static void RestartKanata(bool initialDelay = true)
        {
            try
            {
                const string exe = @"C:\Users\ak\scoop\apps\kanata\current\kanata_windows_gui_winIOv2_x64.exe";
                const string config = @"C:\Users\ak\rc\input\kanata\kanata.kbd";
                if (!File.Exists(exe) || !File.Exists(config)) { Log.Write("kanata: files not found"); return; }

                if (initialDelay) System.Threading.Thread.Sleep(1500);   // даём нашему хуку встать

                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.ProcessName.StartsWith("kanata", StringComparison.OrdinalIgnoreCase)) p.Kill();
                    }
                    catch { }
                }

                System.Threading.Thread.Sleep(500);
                ModKeys.ReleaseAll();

                Process.Start(new ProcessStartInfo(exe, "-c \"" + config + "\" --no-wait")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                Log.Write("kanata restarted");
            }
            catch (Exception ex) { Log.Write("kanata: " + ex.Message); }
        }
        void RebuildMenu()
        {
            menu.Items.Clear();

            menu.Items.Add("Снимок всего экрана (Win+, / F12)", null, delegate { ShotFullScreen(); });
            menu.Items.Add("Снимок окна (Win+M)", null, delegate { ShotWindow(); });
            menu.Items.Add("Снимок страницы браузера (Win+.)", null, delegate { CapturePageOfBrowser(); });
            menu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem iconMenu = new ToolStripMenuItem("Иконка");
            for (int i = 0; i < Icons.Names.Length; i++)
            {
                int index = i;
                ToolStripMenuItem item = new ToolStripMenuItem(Icons.Names[i], null, delegate { SetIconStyle(index); });
                item.Checked = IconStyle.Current == index;
                iconMenu.DropDownItems.Add(item);
            }
            iconMenu.DropDownItems.Add(new ToolStripSeparator());
            ToolStripMenuItem sizeMenu = new ToolStripMenuItem("Размер рисунка");
            foreach (int percent in new int[] { 90, 100, 110, 120, 130 })
            {
                int value = percent;
                ToolStripMenuItem sizeItem = new ToolStripMenuItem(percent + " %", null, delegate { SetIconScale(value); });
                sizeItem.Checked = IconStyle.Percent == percent;
                sizeMenu.DropDownItems.Add(sizeItem);
            }
            iconMenu.DropDownItems.Add(sizeMenu);
            menu.Items.Add(iconMenu);
            menu.Items.Add("Все переназначения клавиш", null, delegate { ShowRemaps(); });
            menu.Items.Add("Версия " + AppInfo.Version, null, delegate { OpenChangelog(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Перезапуск", null, delegate { RestartApp(); });
            menu.Items.Add("Перезапуск Kanata", null, delegate { System.Threading.ThreadPool.QueueUserWorkItem(delegate { RestartKanata(false); }); });
            menu.Items.Add("Выход", null, delegate { ExitThread(); });
        }

        /// <summary>Кладёт файл в буфер обмена (как Ctrl+C по файлу в Проводнике).</summary>
        void CopyFileToClipboard(string path)
        {
            CopyFileToClipboard(path, false);
        }

        void CopyFileToClipboard(string path, bool silent)
        {
            if (marshal == null) return;
            marshal.BeginInvoke((Action)delegate
            {
                try
                {
                    StringCollection files = new StringCollection();
                    files.Add(path);
                    Clipboard.SetFileDropList(files);
                    Log.Write("clipboard file: " + path);
                    if (!silent) Notify("Файл в буфере: " + Path.GetFileName(path));
                }
                catch (Exception ex) { Log.Write("clipboard file: " + ex.Message); }
            });
        }
        /// <summary>Самые свежие картинки и видео из папки.</summary>
        static List<string> RecentFiles(string folder, int count)
        {
            List<string> list = new List<string>();
            try
            {
                if (!Directory.Exists(folder)) return list;
                string[] masks = { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif", "*.bmp", "*.webm" };
                foreach (string mask in masks)
                {
                    foreach (string f in Directory.GetFiles(folder, mask))
                    {
                        if (!list.Contains(f)) list.Add(f);
                    }
                }
                list.Sort(delegate(string a, string b)
                {
                    return File.GetLastWriteTime(b).CompareTo(File.GetLastWriteTime(a));
                });
            }
            catch { }
            if (list.Count > count) list.RemoveRange(count, list.Count - count);
            return list;
        }

        void ShowPreview(ToolStripItem item, string path)
        {
            try
            {
                Bitmap bmp;
                lock (previewLock) previewCache.TryGetValue(path, out bmp);
                if (bmp == null)
                {
                    Rectangle sa = Screen.FromPoint(Cursor.Position).WorkingArea;
                    PreloadPreview(path, Math.Max(200, (int)(sa.Width * 0.66)), Math.Max(150, (int)(sa.Height * 0.60)));
                    lock (previewLock) previewCache.TryGetValue(path, out bmp);
                }
                if (bmp == null) return;

                if (preview == null) preview = new PreviewPopup();
                preview.ShowBitmap(bmp);
            }
            catch { }
        }

        /// <summary>Заранее масштабирует превью снимка и держит его в кэше.</summary>
        void PreloadPreview(string path, int maxW, int maxH)
        {
            try
            {
                if (Path.GetExtension(path).ToLowerInvariant() == ".webm") return;
                DateTime stamp;
                try { stamp = File.GetLastWriteTimeUtc(path); } catch { return; }

                lock (previewLock)
                {
                    DateTime known;
                    if (previewCache.ContainsKey(path) && previewStamp.TryGetValue(path, out known) && known == stamp) return;
                }
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();


                Bitmap scaled;
                using (Image img = Image.FromFile(path))
                {
                    double k = Math.Min((double)maxW / img.Width, (double)maxH / img.Height);
                    int w = Math.Max(80, (int)(img.Width * k));
                    int h = Math.Max(60, (int)(img.Height * k));
                    scaled = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (Graphics g = Graphics.FromImage(scaled))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;

                        int bw = Math.Max(5, w / 260);
                        int radius = Math.Max(6, w / 120);
                        using (GraphicsPath round = Rounded.Rect(bw / 2f, bw / 2f, w - bw, h - bw, radius))
                        {
                            g.SetClip(round);
                            g.DrawImage(img, 0, 0, w, h);
                            g.ResetClip();
                            using (Pen pen = new Pen(Color.FromArgb(255, 140, 40, 40), bw))
                            {
                                g.DrawPath(pen, round);
                            }
                        }
                    }
                }

                lock (previewLock)
                {
                    if (previewCache.ContainsKey(path)) previewCache[path].Dispose();
                    previewCache[path] = scaled;
                    previewStamp[path] = stamp;
                }
                Log.Write("preload " + Path.GetFileName(path) + " " + sw.ElapsedMilliseconds + "ms" );
            }
            catch { }
        }

        /// <summary>Убирает из кэша снимки, которых больше нет в списке.</summary>
        void PrunePreviewCache(List<string> keep)
        {
            lock (previewLock)
            {
                List<string> remove = new List<string>();
                foreach (string key in previewCache.Keys)
                {
                    if (!keep.Contains(key)) remove.Add(key);
                }
                foreach (string key in remove)
                {
                    previewCache[key].Dispose();
                    previewCache.Remove(key);
                }
            }
        }

        void HidePreview()
        {
            if (preview != null) preview.HideImage();
        }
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
                if (holdTimer != null) holdTimer.Dispose();
                if (fgTimer != null) fgTimer.Stop();
                if (marshal != null) marshal.Dispose();
                if (preview != null) { preview.Dispose(); preview = null; }
                lock (previewLock)
                {
                    foreach (Bitmap b in previewCache.Values) b.Dispose();
                    previewCache.Clear();
                }
                poll.Stop();
                hook.Dispose();
                if (mouseHook != null) mouseHook.Dispose();
                if (touchpad != null) touchpad.Dispose();
                if (hookWatch != null) hookWatch.Dispose();
                if (commandServer != null) commandServer.Dispose();
                if (commandPoll != null) commandPoll.Dispose();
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
                string file, error;
                if (ScreenCapture.TryCapture(out file, out error))
                {
                    try { using (Image img = Image.FromFile(file)) Clipboard.SetImage(img); } catch { }
                    try
                    {
                        Process.Start(ShareXInfo.Exe, "-ImageEditor \"" + file + "\"");
                        Editor.ActivateCropSync();
                    }
                    catch { }
                }
                else
                {
                    Log.Write("--fullshot failed: " + error);
                }
                return;
            }

            // Патч ShareX применяем до запуска трея (приложение уже с правами администратора).
            Editor.Patched = ShareXPatch.EnsureApplied();

            bool created;
            using (System.Threading.Mutex mutex = new System.Threading.Mutex(true, "Local\\ShotTool.Instance", out created))
            {
                if (!created) return;              // один экземпляр на сеанс
                try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
                Native.SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }
}


































































