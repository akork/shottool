// ShotTool — трей-инструмент для Windows: снимки экрана, окна и страницы браузера,
// три списка последних файлов и свайпы точпада.
//
// Что он делает:
//  1. Снимки: Win+, — весь экран, Win+. — страница активного браузера,
//     Win+M — активное окно. InputHelper присылает команды по пайпу.
//     Все снимки открываются в ShareX, который патчен.
//  2. Windows-сочетания (Win+, / Win+. / Win+M, отложенная Win с «Пуском») перехватывает
//     InputHelper и присылает сюда готовые команды. ShotTool сам клавиатуру глобально
//     не перехватывает — глобальных хуков клавиатуры нет.
//  3. Всё поведение редактора — в патче ShareX.ImageEditor: обрезка и скрытые панели
//     при открытии, F7/Ctrl+C — итог в буфер + сохранить + закрыть, Ctrl+Alt+F8 — закрыть,
//     K/J — панели и инструменты, ; и Меню — отмена. ShotTool эти клавиши не эмулирует,
//     только пропускает их в редактор.
//  4. Kanata автоматически не перезапускаем и не управляем ей.
//  5. Левый клик по иконке — окно с тремя колонками: «Скриншоты», «Загрузки» и «Claude»
//     (модуль DualList.cs): превью, возраст файла, мультивыбор, перетаскивание,
//     удержание — Проводник, тап с удержанием — терминал, свайпы двумя пальцами.
//  6. Правое меню: снимки, рамка, иконка, таблица переназначений, версия, перезапуск,
//     перезапуск Kanata, выход.
//
// Приложение установлено в C:\Program Files\ShotTool и запускается задачей
// Планировщика с наивысшими правами, чтобы хук видел клавиатуру окон,
// запущенных от администратора.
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
using DualListUi;
using NotifyUi;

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
        [DllImport("kernel32.dll")] public static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int ret);


        [DllImport("user32.dll")]
        public static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr h, int index);

        [DllImport("user32.dll")]
        public static extern bool GetLayeredWindowAttributes(IntPtr h, out uint colorKey, out byte alpha, out uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr h);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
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
        public static extern bool IsZoomed(IntPtr hWnd);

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
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd);
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_SHOWWINDOW = 0x0040;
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

    /// <summary>Работа с окном редактора ShareX (определение, обрезка, отмена).</summary>
    static class Editor
    {
        /// <summary>
        /// Редактор считается активным, если foreground-окно принадлежит ShareX
        /// и в его заголовке есть «Редактор»/«Editor». Заголовок у него вида
        /// «ShareX — Редактор изображений - 3120x2080».
        /// </summary>
        /// <summary>Ищет видимое окно редактора ShareX среди всех окон процесса ShareX.</summary>
        /// <summary>Разворачивает окно на весь экран (если ещё не развёрнуто).</summary>
        public static void Maximize(IntPtr hwnd)
        {
            try
            {
                if (hwnd == IntPtr.Zero) return;
                if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, 9);      // SW_RESTORE
                if (!Native.IsZoomed(hwnd)) Native.ShowWindow(hwnd, 3);     // SW_MAXIMIZE
            }
            catch { }
        }
        /// <summary>Принудительно выводит окно на передний план (в обход блокировки фокуса).</summary>
        public static void ForceForeground(IntPtr hwnd)
        {
            try
            {
                if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, 9); // SW_RESTORE
                Native.ShowWindow(hwnd, 5);                            // SW_SHOW
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);
                Native.SetWindowPos(hwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);

                uint pid;
                uint targetThread = Native.GetWindowThreadProcessId(hwnd, out pid);
                uint ourThread = Native.GetCurrentThreadId();
                Native.AttachThreadInput(ourThread, targetThread, true);
                Native.BringWindowToTop(hwnd);
                Native.SetForegroundWindow(hwnd);
                Native.SetFocus(hwnd);
                Native.AttachThreadInput(ourThread, targetThread, false);
            }
            catch { }
        }
        /// <summary>Ищет видимое окно редактора ShareX, сверяя окна по PID процесса (быстро).</summary>
        /// <summary>Видимое окно редактора ShareX (первое найденное) или IntPtr.Zero.</summary>
        public static IntPtr FindEditorWindow()
        {
            IntPtr found = IntPtr.Zero;
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!Native.IsWindowVisible(h)) return true;
                StringBuilder sb = new StringBuilder(256);
                Native.GetWindowText(h, sb, 256);
                string t = sb.ToString();
                if (t.IndexOf("ShareX", StringComparison.OrdinalIgnoreCase) >= 0
                    && (t.IndexOf("Редактор", StringComparison.OrdinalIgnoreCase) >= 0
                        || t.IndexOf("Editor", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }
        /// <summary>Все открытые окна редакторов ShareX.</summary>
        public static List<IntPtr> FindEditorWindows()
        {
            List<IntPtr> result = new List<IntPtr>();
            HashSet<uint> sharex = new HashSet<uint>();
            foreach (Process p in Process.GetProcesses())
            {
                string n = p.ProcessName;
                if (n.StartsWith("ShareX", StringComparison.OrdinalIgnoreCase)) sharex.Add((uint)p.Id);
            }
            if (sharex.Count == 0) return result;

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
                    result.Add(h);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        /// <summary>
        /// Скрывает открытые редакторы на время снимка экрана: иначе в кадр попадают
        /// их затемнение и содержимое предыдущего снимка.
        /// </summary>
        public static List<IntPtr> HideEditors()
        {
            // Прячем не только редакторы по заголовку, но и любое крупное окно ShareX:
            // оверлей кропа может иметь другое название, но затемнять экран так же.
            List<IntPtr> hidden = new List<IntPtr>();
            HashSet<uint> sharex = new HashSet<uint>();
            foreach (Process p in Process.GetProcesses())
            {
                string n = p.ProcessName;
                if (n.StartsWith("ShareX", StringComparison.OrdinalIgnoreCase)) sharex.Add((uint)p.Id);
            }
            if (sharex.Count == 0) return hidden;

            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!Native.IsWindowVisible(h)) return true;
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (pid == 0 || !sharex.Contains(pid)) return true;
                Native.RECT r;
                Native.GetWindowRect(h, out r);
                if ((r.Right - r.Left) < 200 || (r.Bottom - r.Top) < 200) return true;
                Native.ShowWindow(h, 0);   // SW_HIDE
                hidden.Add(h);
                return true;
            }, IntPtr.Zero);
            return hidden;
        }
        public static void RestoreEditors(List<IntPtr> hidden)
        {
            foreach (IntPtr h in hidden)
            {
                if (!Native.IsWindow(h)) continue;
                Native.ShowWindow(h, 5);   // SW_SHOW
                Maximize(h);
            }
        }

        /// <summary>Дамп окон на экране — для диагностики затемнения кадра.</summary>
        public static void LogWindowDump(string reason)
        {
            try
            {
                Log.Write("windows dump (" + reason + ")");
                try
                {
                    IntPtr fg = Native.GetForegroundWindow();
                    uint fpid;
                    Native.GetWindowThreadProcessId(fg, out fpid);
                    StringBuilder ft = new StringBuilder(256);
                    Native.GetWindowText(fg, ft, 256);
                    StringBuilder fc = new StringBuilder(256);
                    Native.GetClassName(fg, fc, 256);
                    Log.Write("  foreground h=" + fg.ToInt64() + " pid=" + fpid + " class=" + fc + " title=" + ft);
                }
                catch { }
                int screenArea = Screen.PrimaryScreen.Bounds.Width * Screen.PrimaryScreen.Bounds.Height;
                Native.EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    if (!Native.IsWindowVisible(h)) return true;
                    Native.RECT r;
                    Native.GetWindowRect(h, out r);
                    int w = r.Right - r.Left, hh = r.Bottom - r.Top;
                    if (w <= 0 || hh <= 0) return true;
                    if (w * hh < screenArea / 3) return true;   // только крупные окна

                    StringBuilder sb = new StringBuilder(256);
                    Native.GetWindowText(h, sb, 256);
                    StringBuilder cls = new StringBuilder(256);
                    Native.GetClassName(h, cls, 256);
                    string layer = "";
                    int ex = Native.GetWindowLong(h, -20);
                    if ((ex & 0x80000) != 0)
                    {
                        uint key; byte alpha; uint flags;
                        if (Native.GetLayeredWindowAttributes(h, out key, out alpha, out flags))
                            layer = " layered alpha=" + alpha + " flags=0x" + flags.ToString("X");
                        else layer = " layered";
                    }
                    Log.Write("  win h=" + h.ToInt64() + " " + w + "x" + hh + " @" + r.Left + "," + r.Top
                        + " topmost=" + (((ex & 0x8) != 0) ? "1" : "0") + layer
                        + " class=" + cls + " title=" + sb);
                    return true;
                }, IntPtr.Zero);
            }
            catch (Exception ex) { Log.Write("dump failed: " + ex.Message); }
        }
        public static void FocusEditorWhenOpen()
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            DateTime end = DateTime.Now.AddSeconds(12);
            IntPtr last = IntPtr.Zero;
            while (DateTime.Now < end)
            {
                IntPtr h = FindEditorWindow();
                if (h == IntPtr.Zero) { System.Threading.Thread.Sleep(50); continue; }
                if (h != last)
                {
                    last = h;
                    Log.Write("editor window found at " + sw.ElapsedMilliseconds + "ms");
                }

                // The editor can create its real window late. Keep it in front
                // for a short settle window instead of trusting the first hit.
                DateTime settle = DateTime.Now.AddMilliseconds(1500);
                while (DateTime.Now < settle)
                {
                    ForceForeground(h);
                    if (Native.GetForegroundWindow() == h)
                    {
                        System.Threading.Thread.Sleep(80);
                        if (Native.GetForegroundWindow() == h)
                        {
                            Log.Write("editor focus at " + sw.ElapsedMilliseconds + "ms");
                            Log.Write("editor focused");
                            return;
                        }
                    }
                    System.Threading.Thread.Sleep(25);
                }
            }
            Log.Write("sharex editor window not found");
        }

        /// <summary>Открывает файл в ShareX и выводит редактор на передний план, когда он появится.</summary>
        /// <summary>Открывает файл в ShareX (редактор патчен: обрезка и без панелей).</summary>
        public static void OpenFileInEditor(string file)
        {
            EnsureShareX();
            Process.Start(ShareXInfo.Exe, "-ImageEditor \"" + file + "\"");
            FocusEditorWhenOpens();
        }

        /// <summary>Запущен ли процесс с повышенными правами (UIPI не пустит туда инъекции).</summary>
        static bool IsElevated(uint pid)
        {
            IntPtr proc = IntPtr.Zero, token = IntPtr.Zero;
            try
            {
                proc = Native.OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
                if (proc == IntPtr.Zero) return false;
                if (!Native.OpenProcessToken(proc, 0x0008, out token)) return false;   // TOKEN_QUERY
                int elevated, size;
                if (!Native.GetTokenInformation(token, 20, out elevated, 4, out size)) return false;  // TokenElevation
                return elevated != 0;
            }
            catch { return false; }
            finally
            {
                if (token != IntPtr.Zero) Native.CloseHandle(token);
                if (proc != IntPtr.Zero) Native.CloseHandle(proc);
            }
        }

        /// <summary>
        /// ShareX должен работать обычными правами: жесты приходят инъекцией из InputHelper
        /// (средний уровень), а UIPI не пропускает их в elevated-окно. Запускаем через
        /// explorer.exe, а если ShareX уже запущен повышенным — перезапускаем.
        /// </summary>
        static void EnsureShareX()
        {
            Process[] procs = Process.GetProcessesByName("ShareX");
            if (procs.Length == 0)
            {
                LaunchShareX();
                return;
            }

            bool elevated = false;
            foreach (Process p in procs)
            {
                if (IsElevated((uint)p.Id)) { elevated = true; break; }
            }
            if (!elevated) return;

            // Перезапускаем, только когда нечего терять: открытых редакторов нет.
            if (FindEditorWindow() != IntPtr.Zero)
            {
                Log.Write("sharex elevated with open editor — gestures blocked until restart");
                return;
            }

            Log.Write("sharex elevated — restarting through explorer");
            foreach (Process p in procs) { try { p.Kill(); } catch { } }
            DateTime end = DateTime.Now.AddSeconds(5);
            while (DateTime.Now < end && Process.GetProcessesByName("ShareX").Length > 0)
                System.Threading.Thread.Sleep(100);
            LaunchShareX();
        }

        static void LaunchShareX()
        {
            try { Process.Start("explorer.exe", "\"" + ShareXInfo.Exe + "\""); }
            catch (Exception ex) { Log.Write("sharex start failed: " + ex.Message); return; }

            DateTime end = DateTime.Now.AddSeconds(10);
            while (DateTime.Now < end && Process.GetProcessesByName("ShareX").Length == 0)
                System.Threading.Thread.Sleep(100);
            System.Threading.Thread.Sleep(1200);
            Log.Write("sharex started medium-integrity");
        }
        public static void FocusEditorWhenOpens()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate { FocusEditorWhenOpen(); });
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

        /// <summary>Иконка записи: тёмная плитка и красный кружок; frame 0 — залит, frame 1 — кольцо (мигание).</summary>
        public static Icon CreateRecording(int size, int frame)
        {
            int big = Math.Max(size, 16) * 3;
            using (Bitmap canvas = new Bitmap(big, big))
            {
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    DrawRecording(g, big / 120f, frame);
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

        static void DrawRecording(Graphics g, float s, int frame)
        {
            using (Brush tile = new SolidBrush(Color.FromArgb(34, 34, 34)))
            using (GraphicsPath shape = Rounded.Rect(0, 0, 120 * s, 120 * s, 24 * s))
            {
                g.FillPath(tile, shape);
            }

            float d = 58 * s;
            float x = 60 * s - d / 2f;
            float y = 60 * s - d / 2f;
            if (frame == 0)
            {
                using (Brush red = new SolidBrush(Color.FromArgb(232, 56, 56)))
                    g.FillEllipse(red, x, y, d, d);
            }
            else
            {
                using (Pen ring = new Pen(Color.FromArgb(170, 56, 56), 9 * s))
                    g.DrawEllipse(ring, x + 5 * s, y + 5 * s, d - 10 * s, d - 10 * s);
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
        static DateTime lastCaptureAt = DateTime.MinValue;
        public static bool TryCapture(out string file, out string error)
        {
            file = null;
            error = null;
            // Редакторы ShareX, открытые от прошлых снимков, затемняют экран — прячем их.
            // Редактор от только что сделанного снимка может появиться с задержкой: если снимок
            // был недавно, ждём и добиваем появляющиеся окна, иначе они попадут в кадр.
            List<IntPtr> hiddenEditors = Editor.HideEditors();
            try
            {
                DateTime recent = DateTime.Now;
                bool waitMore = (hiddenEditors.Count > 0) || (recent - lastCaptureAt).TotalMilliseconds < 4000;
                for (int i = 0; waitMore && i < 8; i++)
                {
                    System.Threading.Thread.Sleep(80);
                    List<IntPtr> more = Editor.HideEditors();
                    if (more.Count > 0) { hiddenEditors.AddRange(more); i = 0; }
                    else if ((DateTime.Now - lastCaptureAt).TotalMilliseconds > 4000) break;
                }
                if (hiddenEditors.Count > 0) System.Threading.Thread.Sleep(60);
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
                    lastCaptureAt = DateTime.Now;

                    // Диагностика: тёмный кадр — смотрим, что было на экране.
                    double sum = 0; int count = 0;
                    for (int yy = 0; yy < bmp.Height; yy += 60)
                        for (int xx = 0; xx < bmp.Width; xx += 60)
                        { Color c = bmp.GetPixel(xx, yy); sum += (c.R + c.G + c.B) / 3.0; count++; }
                    double avg = sum / Math.Max(1, count);
                    if (avg < 120)
                    {
                        Log.Write("capture dark: avg=" + Math.Round(avg, 1) + " hidden=" + hiddenEditors.Count);
                        Editor.LogWindowDump("dark capture");
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                Editor.RestoreEditors(hiddenEditors);
            }
        }        /// <summary>GDI-снимок не содержит курсор — рисуем его сами по хотспоту.</summary>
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

                // Сначала печать окна: PrintWindow рисует только содержимое браузера,
                // чужие окна поверх (редактор, диалоги) кадр не затемняют.
                Native.RECT win;
                if (Native.GetWindowRect(hwnd, out win))
                {
                    // PrintWindow рисует окно целиком, с рамкой: начало координат — угол окна,
                    // поэтому область страницы пересчитываем относительно него, а не клиента.
                    int cw = win.Right - win.Left;
                    int ch = win.Bottom - win.Top;
                    int lx = x - win.Left;
                    int ly = y - win.Top;

                    if (cw > 0 && ch > 0 && lx >= 0 && ly >= 0 && lx + w <= cw && ly + h <= ch)
                    {
                        using (Bitmap full = new Bitmap(cw, ch))
                        {
                            bool printed;
                            using (Graphics fg = Graphics.FromImage(full))
                            {
                                IntPtr hdc = fg.GetHdc();
                                try { printed = Native.PrintWindow(hwnd, hdc, 2); }   // PW_RENDERFULLCONTENT
                                finally { fg.ReleaseHdc(hdc); }
                            }
                            Log.Write("page capture: printwindow=" + printed + " " + cw + "x" + ch);

                            if (printed && !IsBlank(full))
                            {
                                string printedPath = NextPath();
                                using (Bitmap crop = full.Clone(new Rectangle(lx, ly, w, h), full.PixelFormat))
                                {
                                    crop.Save(printedPath, System.Drawing.Imaging.ImageFormat.Png);
                                }
                                file = printedPath;
                                return true;
                            }
                        }
                    }
                }

                // Запасной путь — с экрана (окно с GPU-рендерингом может печататься пустым).
                string path = NextPath();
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

        /// <summary>Имя файла как у ShareX: дата-время, чтобы файлы сортировались по времени.</summary>
        static string NextPath()
        {
            Directory.CreateDirectory(ShareXInfo.TempDir);
            string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            string path = Path.Combine(ShareXInfo.TempDir, stamp + ".png");
            int n = 1;
            while (File.Exists(path))
            {
                path = Path.Combine(ShareXInfo.TempDir, stamp + "-" + n + ".png");
                n++;
            }
            return path;
        }

        /// <summary>Пустой кадр (GPU-окно отдаёт чёрный/белый прямоугольник).</summary>
        static bool IsBlank(Bitmap bmp)
        {
            try
            {
                double sum = 0;
                int count = 0;
                int stepX = Math.Max(1, bmp.Width / 20), stepY = Math.Max(1, bmp.Height / 20);
                for (int yy = 0; yy < bmp.Height; yy += stepY)
                    for (int xx = 0; xx < bmp.Width; xx += stepX)
                    {
                        Color c = bmp.GetPixel(xx, yy);
                        sum += (c.R + c.G + c.B) / 3.0;
                        count++;
                    }
                double avg = sum / Math.Max(1, count);
                return avg < 3 || avg > 252;
            }
            catch { return true; }
        }
        static System.Windows.Rect? FindPage(System.Windows.Automation.AutomationElement root)
        {
            var condition = new System.Windows.Automation.PropertyCondition(
                System.Windows.Automation.AutomationElement.ControlTypeProperty,
                System.Windows.Automation.ControlType.Document);

            // В браузере несколько Document (вкладки), часть может быть скрыта или нулевой.
            // Берём самый крупный видимый прямоугольник в пределах экрана.
            var docs = root.FindAll(System.Windows.Automation.TreeScope.Descendants, condition);
            Log.Write("page capture: documents=" + docs.Count);

            System.Windows.Rect? best = null;
            double bestArea = 0;
            foreach (System.Windows.Automation.AutomationElement doc in docs)
            {
                System.Windows.Rect r = doc.Current.BoundingRectangle;
                if (r.Width < 100 || r.Height < 100) continue;
                if (r.Left < 0 || r.Top < 0) continue;
                double area = r.Width * r.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = r;
                }
            }

            // Ничего не отрезаем: прямоугольник документа уже равен области страницы
            // (боковая панель Zen слева в него не входит, сверху страница начинается с 16 px).
            return best;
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

    /// <summary>Красная полоса внизу списка во время записи; клик останавливает запись.</summary>
    sealed class RecordingBar : Control
    {
        public Action Clicked;
        static readonly Font BarFont = new Font(SystemFonts.MenuFont, FontStyle.Bold);
        bool hover;

        public RecordingBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            Cursor = Cursors.Hand;
            Font = BarFont;
            Height = BarFont.Height + 14;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Color bg = hover ? Color.FromArgb(168, 48, 48) : Color.FromArgb(140, 40, 40);
            using (SolidBrush brush = new SolidBrush(bg)) e.Graphics.FillRectangle(brush, ClientRectangle);
            TextRenderer.DrawText(e.Graphics, "●  Идёт запись — нажмите, чтобы остановить", BarFont, ClientRectangle,
                Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                Action h = Clicked;
                if (h != null) h();
            }
        }
    }

    /// <summary>Окно списка: перехватывает диалоговые клавиши (стрелки, Tab, Enter, Esc)
    /// до того, как WinForms использует их для навигации по контролам.</summary>
    sealed class ListHostForm : Form
    {
        public Func<Keys, bool> KeyHandler;
        public Size ListSize;
        public RecordingBar RecordingBar;

        /// <summary>Показать/убрать красную полосу записи; окно растёт вверх, нижний край остаётся на месте.</summary>
        public void ApplyRecording(bool on)
        {
            if (RecordingBar == null || ListSize.Width <= 0) return;
            bool wasVisible = Visible;
            int oldHeight = Height;
            RecordingBar.Visible = on;
            RecordingBar.SetBounds(0, ListSize.Height, ListSize.Width, RecordingBar.Height);
            RecordingBar.BringToFront();
            ClientSize = new Size(ListSize.Width, ListSize.Height + (on ? RecordingBar.Height : 0));
            if (wasVisible) Top -= Height - oldHeight;
            try
            {
                IntPtr rgn = Native.CreateRoundRectRgn(0, 0, Width + 1, Height + 1, 36, 36);
                Region = Region.FromHrgn(rgn);
            }
            catch { }
            Log.Write("list recording bar=" + (on ? "on" : "off") + " size=" + Width + "x" + Height);
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (KeyHandler != null && KeyHandler(keyData)) return true;
            return base.ProcessDialogKey(keyData);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (KeyHandler != null && KeyHandler(keyData)) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    class TrayApp : ApplicationContext
    {
        readonly NotifyIcon tray;
        Timer shellTimer;
        Timer fgTimer;
        System.Windows.Forms.Timer recAnimTimer;
        Icon recordingIconOn;
        Icon recordingIconOff;
        bool recordingIconLit = true;
        // Клики по иконке считаем от физического нажатия: System.Threading.Timer
        // не зависит от потока, в котором доставляется событие хука мыши.
        System.Threading.Timer holdTimer;
        MouseHook mouseHook;
        Form marshal;
        ContextMenuStrip menu;
        DualListControl listControl;
        string lastTrashed;
        string lastTrashedOriginal;
        DateTime lastListOpen = DateTime.MinValue;
        bool listOpening;
        IntPtr lastExternalEditor = IntPtr.Zero;
        int foregroundTick;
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
            // Внешний интерфейс: команды приходят через пайп и файловую очередь.
            commandServer = new CommandServer();
            commandServer.Handler = HandleCommand;
            commandServer.Start();
            Log.Write("command server started: \\\\.\\pipe\\" + CommandServer.PipeName);

            // Вторая дверь: файловая очередь в %TEMP% (доступна процессам без повышения прав).
            Directory.CreateDirectory(CommandFolder);
            commandPoll = new System.Windows.Forms.Timer();
            commandPoll.Interval = 300;
            commandPoll.Tick += delegate { PollCommands(); };
            commandPoll.Start();

            IconStyle.Load();
            SetupListPalette();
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
                int px = (int)Math.Round(dx * TouchpadScale);
                // Курсор на плашке уведомления — смахивание закрывает её (вправо).
                if (Notifications.Swipe(px)) return;
                if (listControl == null || openLists.Count == 0) return;
                listControl.ApplySwipeDelta(px);
            };
            touchpad.TwoFingerEnded += delegate
            {
                // Если жест «поймала» плашка, она сама закроется или вернётся на место.
                Notifications.SwipeEnd();
                if (listControl != null) listControl.EndSwipe();
            };
            touchpad.Start();

            // Сторож: переставляем хук мыши, если Windows его сняла (трей перестаёт реагировать).
            hookWatch = new System.Windows.Forms.Timer();
            hookWatch.Interval = 120000;
            hookWatch.Tick += delegate { if (mouseHook != null) mouseHook.Reinstall(); };
            hookWatch.Start();

            // Глобальных хуков клавиатуры приложение не ставит: Windows-сочетания
            // обрабатывает InputHelper и присылает готовые команды, Kanata не трогаем.

            preview = new PreviewPopup();

            menu = new ContextMenuStrip();
            menu.Opening += delegate { RebuildMenu(); };
            menu.Closed += delegate { HidePreview(); };
            RebuildMenu();
            tray.ContextMenuStrip = menu;


            // Запоминаем последнее «настоящее» окно: клик по трею делает активным таскбар,
            // и без этого ShareX снимал бы панель задач вместо нужного окна.
            fgTimer = new Timer();
            fgTimer.Interval = 150;
            fgTimer.Tick += delegate { TrackForeground(); };
            fgTimer.Start();


            ShowTrayWhenShellReady();
            Log.Write("tray started");
            // Анимация иконки и красная полоса в списке — по состоянию записи.
            RecorderHost.StateChanged += OnRecordingStateChanged;
            recAnimTimer = new System.Windows.Forms.Timer();
            recAnimTimer.Interval = 500;
            recAnimTimer.Tick += delegate { recordingIconLit = !recordingIconLit; ApplyTrayIcon(); };
            // Список кодеков ffmpeg заранее, чтобы первая запись не ждала проверки.
            System.Threading.ThreadPool.QueueUserWorkItem(delegate { RecorderHost.Warmup(); });
            Notifications.Show("Программа запущена");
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
                if (marshal != null) marshal.BeginInvoke((Action)delegate { Notify("Снимок не удался: " + error); });
            });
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
                case CommandNames.Window: ShotWindow(); break;

                case CommandNames.ListClose: CloseRecentList(); break;

                case CommandNames.RecordToggle:
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate { RecorderHost.Toggle(); });
                    break;
                case CommandNames.RecordStop:
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate { RecorderHost.Stop(); });
                    break;

                case CommandNames.AlreadyRunning:
                    Notify("Программа уже запущена", delegate
                    {
                        if (marshal != null) marshal.BeginInvoke((Action)MoveCursorToTrayIcon);
                    });
                    break;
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
                if (target == IntPtr.Zero || !Native.IsWindow(target))
                {
                    Log.Write("window capture: no target window");
                    if (marshal != null) marshal.BeginInvoke((Action)delegate { Notify("Нет активного окна для снимка"); });
                    return;
                }

                string file, error;
                if (WindowCapture.TryCapture(target, out file, out error))
                {
                    if (marshal != null) marshal.BeginInvoke((Action)delegate { FinishCapture(file); });
                    return;
                }

                Log.Write("window capture failed: " + error);
                if (marshal != null) marshal.BeginInvoke((Action)delegate { Notify("Снимок окна не удался: " + error); });
            });
        }
        /// <summary>Финал для наших снимков: буфер обмена и открытие в редакторе ShareX.</summary>
        void FinishCapture(string file)
        {
            // В буфер ничего не кладём: он заполнится итоговым снимком по жесту «три пальца вниз».
            Log.Write("captured: " + file);

            try
            {
                Editor.OpenFileInEditor(file);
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
            if (pid == Native.GetCurrentProcessId()) return;

            if (IsPowerToysWindow(pid)) return;

            lastAppWindow = h;

            // Редактор, открытый самим ShareX, не получает фокус от нас — выводим его вперёд.
            if (++foregroundTick % 8 == 0)
            {
                IntPtr editor = Editor.FindEditorWindow();
                if (editor != IntPtr.Zero && editor != lastExternalEditor)
                {
                    lastExternalEditor = editor;
                    if (Native.GetForegroundWindow() != editor)
                    {
                        Editor.ForceForeground(editor);
                        Log.Write("external editor focused");
                    }
                    Editor.Maximize(editor);
                }
            }
        }

        /// <summary>PowerToys-оверлеи (Shortcut Guide и пр.) — не считаем активным окном.</summary>
        static bool IsPowerToysWindow(uint pid)
        {
            IntPtr proc = Native.OpenProcess(0x1000, false, pid);
            if (proc == IntPtr.Zero) return false;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (!Native.QueryFullProcessImageName(proc, 0, sb, ref size)) return false;
                string path = sb.ToString();
                return path.IndexOf("\\PowerToys", StringComparison.OrdinalIgnoreCase) >= 0
                    || path.IndexOf("PowerToys.", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
            finally { Native.CloseHandle(proc); }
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
            Notifications.Show(text);
        }

        void Notify(string text, Action action)
        {
            Notifications.Show(text, action);
        }

        /// <summary>Действие по клику на «Программа уже запущена»: курсор на иконку в трее.</summary>
        void MoveCursorToTrayIcon()
        {
            try
            {
                Native.RECT r;
                if (TryGetTrayIconRect(out r))
                {
                    int x = r.Left + (r.Right - r.Left) / 2;
                    int y = r.Top + (r.Bottom - r.Top) / 2;
                    Log.Write("notify action: tray rect=" + r.Left + "," + r.Top + "," + r.Right + "," + r.Bottom + " -> " + x + "," + y);
                    Cursor.Position = new Point(x, y);
                }
                else Log.Write("notify action: tray icon not found");
            }
            catch (Exception ex) { Log.Write("notify action: " + ex.Message); }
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
        /// <summary>Короткая подпись возраста файла для колонок списка.</summary>
        static string AgeLabel(string path)
        {
            try
            {
                TimeSpan age = DateTime.Now - File.GetLastWriteTime(path);
                if (age.TotalMinutes < 1) return "сейчас";
                if (age.TotalHours < 1) return (int)age.TotalMinutes + "м";
                if (age.TotalDays < 1) return (int)age.TotalHours + "ч";
                if (age.TotalDays < 30) return (int)age.TotalDays + "д";
                if (age.TotalDays < 365) return (int)(age.TotalDays / 30) + "мес";
                return (int)(age.TotalDays / 365) + "г";
            }
            catch { return ""; }
        }

        /// <summary>Имена файлов той же папки для Tab-дополнения при переименовании.</summary>
        static List<string> RenameCandidates(string path)
        {
            List<string> names = new List<string>();
            try
            {
                string dir = Path.GetDirectoryName(path);
                string ext = Path.GetExtension(path);
                foreach (string f in Directory.GetFiles(dir))
                {
                    if (string.Equals(Path.GetExtension(f), ext, StringComparison.OrdinalIgnoreCase))
                        names.Add(Path.GetFileNameWithoutExtension(f));
                }
                names.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch { }
            return names;
        }

        /// <summary>Палитра списка: фирменный цвет ShotTool вместо бирюзы модуля.</summary>
        static void SetupListPalette()
        {
            DualListPalette.Accent = Color.FromArgb(140, 40, 40);
            DualListPalette.AccentSoft = Color.FromArgb(247, 228, 228);
        }

        void ShowLists()
        {
            // Дублируем вызовы (хук + NotifyIcon): открываем не чаще раза в 350 мс
            // и никогда не открываем второй список поверх уже открытого (иначе форма
            // успевает закрыться, и Show() падает с ObjectDisposedException).
            if ((DateTime.Now - lastListOpen).TotalMilliseconds < 350) return;
            if (openLists.Count > 0 || listOpening) return;
            listOpening = true;
            try
            {
            lastListOpen = DateTime.Now;
            Log.Write("open lists");
            string plodDir = Path.Combine(ShareXInfo.DownloadsDir, "Claude");
            List<string> shots = RecentFiles(ShareXInfo.ShotsDir, 10);
            List<string> downloads = RecentFiles(ShareXInfo.DownloadsDir, 10);
            List<string> plod = RecentFiles(plodDir, 10);

            DualListControl control = new DualListControl();
            control.HoldEntersSelection = false;
            control.AgeFor = AgeLabel;
            control.RenameSuggestions = RenameCandidates;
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
            control.Rename = delegate(string path, string newName) { RenameFile(path, newName); };
            control.RestoreAvailable = false;
            control.RestoreLast = delegate { RestoreLastTrashed(); };
            control.OpenSelected = delegate
            {
                List<string> files = new List<string>();
                if (listControl != null) foreach (string f in listControl.Selected) files.Add(f);
                foreach (string f in files) OpenListFile(f);
            };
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
            ListHostForm host = new ListHostForm();
            host.FormBorderStyle = FormBorderStyle.None;
            host.StartPosition = FormStartPosition.Manual;
            host.ShowInTaskbar = false;
            host.TopMost = true;
            host.BackColor = SystemColors.Menu;
            host.Padding = Padding.Empty;
            host.AutoScaleMode = AutoScaleMode.None;
            control.Dock = DockStyle.None;
            control.Location = new Point(0, 0);
            control.Size = target;
            host.Controls.Add(control);
            host.ListSize = target;
            host.ClientSize = target;

            // Красная полоса внизу списка, пока идёт запись: клик останавливает запись.
            RecordingBar recBar = new RecordingBar();
            recBar.Clicked = delegate
            {
                Log.Write("recording bar clicked: stop");
                System.Threading.ThreadPool.QueueUserWorkItem(delegate { RecorderHost.Stop(); });
            };
            host.RecordingBar = recBar;
            host.Controls.Add(recBar);
            host.ApplyRecording(RecorderHost.IsRecording);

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

            int posX = anchorX - host.Width / 2;
            int posY = anchorY - host.Height - 10;
            if (posX < wa.Left) posX = wa.Left;
            if (posY < wa.Top) posY = wa.Top;
            if (posX + control.Width > wa.Right) posX = wa.Right - control.Width;

            host.Location = new Point(posX, posY);
            // Деактивация закрывает список, но игнорируем мгновенную при показе окна.
            DateTime shownAt = DateTime.Now;
            bool becameActive = false;
            host.Activated += delegate { becameActive = true; };
            host.KeyHandler = delegate(Keys key)
            {
                if (listControl == null) return false;
                if ((key & Keys.KeyCode) == Keys.Escape)
                {
                    // Esc — часть списка: сначала отменить справку/переименование/удаление.
                    if (listControl.DismissTransient()) return true;
                    CloseRecentList();
                    return true;
                }
                return listControl.HandleKey(key);
            };
            host.KeyPreview = true;
            host.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (listControl != null && listControl.HandleKey(e.KeyData))
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
            };
            host.Deactivate += delegate
            {
                if (!becameActive) return;
                if (listControl != null && listControl.DragActive) return;
                if ((DateTime.Now - shownAt).TotalMilliseconds < 300) return;
                CloseRecentList();
            };

            host.Show();
            if (Native.GetForegroundWindow() != host.Handle) Editor.ForceForeground(host.Handle);
            host.Activate();
            control.Focus();
            }
            finally { listOpening = false; }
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
                if (TrashFile(file))
                {
                    deleted++;
                    listControl.Selected.Remove(file);
                }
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

            listControl.SetFiles(RecentFiles(ShareXInfo.ShotsDir, 10), RecentFiles(ShareXInfo.DownloadsDir, 10),
                RecentFiles(Path.Combine(ShareXInfo.DownloadsDir, "Claude"), 10));
        }
        /// <summary>Удаление в корзину ShotTool: файл можно вернуть кнопкой в списке.</summary>
        bool TrashFile(string path)
        {
            try
            {
                string trashDir = Path.Combine(ShareXInfo.TempDir, "trash");
                Directory.CreateDirectory(trashDir);
                string name = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + "_" + Path.GetFileName(path);
                string target = Path.Combine(trashDir, name);
                int n = 1;
                while (File.Exists(target)) { target = Path.Combine(trashDir, name + "_" + n); n++; }
                File.SetAttributes(path, FileAttributes.Normal);
                File.Move(path, target);
                File.WriteAllText(target + ".path", path);
                lastTrashed = target;
                lastTrashedOriginal = path;
                if (listControl != null) listControl.RestoreAvailable = true;
                Log.Write("trashed: " + path + " -> " + target);
                return true;
            }
            catch (Exception ex) { Log.Write("trash: " + ex.Message); return false; }
        }

        /// <summary>Вернуть последний удалённый файл на место (кнопка в углу списка).</summary>
        void RestoreLastTrashed()
        {
            try
            {
                if (lastTrashed == null || !File.Exists(lastTrashed)) return;
                string original = lastTrashedOriginal;
                if (File.Exists(original))
                    original = Path.Combine(Path.GetDirectoryName(original),
                        Path.GetFileNameWithoutExtension(original) + " (восстановлен)" + Path.GetExtension(original));
                File.Move(lastTrashed, original);
                try { File.Delete(lastTrashed + ".path"); } catch { }
                Log.Write("restored: " + original);
                lastTrashed = null;
                lastTrashedOriginal = null;
                if (listControl != null) listControl.RestoreAvailable = false;
                RefreshListFiles();
            }
            catch (Exception ex) { Log.Write("restore: " + ex.Message); }
        }

        /// <summary>Переименование из списка (F2): новое имя в той же папке, расширение сохраняется.</summary>
        void RenameFile(string path, string newName)
        {
            try
            {
                string name = (newName ?? "").Trim();
                if (name.Length == 0) return;
                foreach (char bad in Path.GetInvalidFileNameChars()) if (name.IndexOf(bad) >= 0) { Log.Write("rename: invalid name"); return; }
                string dir = Path.GetDirectoryName(path);
                string ext = Path.GetExtension(path);
                string target = Path.Combine(dir, name + ext);
                if (string.Equals(path, target, StringComparison.OrdinalIgnoreCase)) return;
                if (File.Exists(target)) { Log.Write("rename: exists " + Path.GetFileName(target)); return; }
                File.Move(path, target);
                Log.Write("rename: " + Path.GetFileName(path) + " -> " + Path.GetFileName(target));
                RefreshListFiles();
            }
            catch (Exception ex) { Log.Write("rename: " + ex.Message); }
        }

        /// <summary>Открыть файл из списка: картинки — в редактор, остальное — чем открывается.</summary>
        void OpenListFile(string path)
        {
            try
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                bool image = ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".gif" || ext == ".bmp";
                if (image) Editor.OpenFileInEditor(path);
                else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex) { Log.Write("open file: " + ex.Message); }
        }

        /// <summary>Перечитать списки после изменения файлов.</summary>
        void RefreshListFiles()
        {
            if (listControl == null) return;
            listControl.SetFiles(
                RecentFiles(ShareXInfo.ShotsDir, 10),
                RecentFiles(ShareXInfo.DownloadsDir, 10),
                RecentFiles(Path.Combine(ShareXInfo.DownloadsDir, "Claude"), 10));
        }

        /// <summary>Удаляет файл с диска и плавно перестраивает оба списка.</summary>
        void DeleteFile(string path)
        {
            if (!TrashFile(path))
            {
                Notify("Не удалось удалить: " + Path.GetFileName(path));
                return;
            }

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
                    RecentFiles(Path.Combine(ShareXInfo.DownloadsDir, "Claude"), 10));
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
            if (openLists.Count > 0) Log.Write("close lists");
            if (listControl != null) { try { listControl.DismissTransient(); } catch { } }
            foreach (Form list in openLists.ToArray())
            {
                try { list.Close(); } catch { }
            }
            openLists.Clear();
            HidePreview();
        }
        /// <summary>Собирает меню заново: пять последних снимков идут отдельной секцией.</summary>
        /// <summary>Таблица всех переназначений клавиш, жестов и кликов.</summary>
        /// <summary>Окно Info: версия, назначения клавиш (глобальные, редактор) и действия ShotTool.</summary>
        void ShowInfo()
        {
            Form f = new Form();
            f.Text = "Info — ShotTool";
            f.StartPosition = FormStartPosition.CenterScreen;
            f.AutoScaleMode = AutoScaleMode.None;
            f.Padding = new Padding(8);
            f.Font = SystemFonts.MessageBoxFont;
            f.MinimizeBox = true;
            f.MaximizeBox = true;

            Label title = new Label();
            title.Text = "ShotTool " + AppInfo.Version;
            title.Dock = DockStyle.Top;
            title.Height = 30;
            title.TextAlign = ContentAlignment.MiddleLeft;
            title.Font = new Font(f.Font.FontFamily, f.Font.SizeInPoints + 2f, FontStyle.Bold);

            ListView list = new ListView();
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.GridLines = true;
            list.ShowGroups = true;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            list.Columns.Add("Клавиши / действие", 470);
            list.Columns.Add("Что происходит", 700);

            AddInfoGroup(list, "Глобальные — команды от InputHelper (клавиатуру перехватывает он)", new string[,]
            {
                { "fullscreen — команда от InputHelper", "Снимок всего экрана (Win+,)" },
                { "window — команда от InputHelper", "Снимок активного окна без смены фокуса (Win+M)" },
                { "page — команда от InputHelper", "Снимок страницы активного браузера (Win+.)" },
                { "record.toggle / record.stop — от InputHelper", "Запись экрана: старт/стоп и остановить" },
            });

            AddInfoGroup(list, "Редактор ShareX — патч ShareX.ImageEditor", new string[,]
            {
                { "Открытие редактора", "Сразу выбран инструмент обрезки, панели скрыты" },
                { "K", "Принудительно скрыть панели и выбрать обрезку" },
                { "J", "Принудительно показать панели и выбрать «от руки»" },
                { "; и клавиша Меню", "Отмена последнего действия (кроме поля ввода текста)" },
                { "3 пальца вверх (Ctrl+Alt+F8)", "Закрыть редактор без сохранения из любого состояния" },
                { "3 пальца вниз (F7 или Ctrl+C)", "Итог в буфер, затем сохранить и закрыть" }
            });

            AddInfoGroup(list, "ShotTool — иконка в трее и списки", new string[,]
            {
                { "Левый клик по иконке", "Окно с колонками «Скриншоты», «Загрузки» и «Claude»" },
                { "Правый клик по иконке", "Меню: снимки, иконка, версия, Info, перезапуск, выход" },
                { "Клик по файлу", "Изображения — ShareX, видео — приложение по умолчанию" },
                { "Удержание на файле (кнопка точпада)", "Открыть Проводник с выделением файла" },
                { "Тап + второй тап с удержанием", "Терминал в папке файла и имя файла в буфер" },
                { "Свайп двумя пальцами влево", "Удалить: 5 секунд «Отменить», файл в корзине ShotTool" },
                { "Свайп двумя пальцами вправо / F2", "Переименовать файл на месте" },
                { "Кнопка в правом верхнем углу", "Вернуть последний удалённый файл" },
                { "Клик по времени в строке", "Галочка выбора файла (можно выбрать несколько)" },
                { "Перетаскивание файла", "Все выбранные файлы вставляются в окно назначения" },
                { "Клик по заголовку колонки", "Открыть папку и выделить свежий файл" },
                { "↑ ↓ ← → / Home / End", "Выбор строки; Enter — открыть, Delete — удалить, F1 — справка" },
                { "Esc или клик мимо списка", "Закрыть список" }
            });

            Label sourcesLabel = new Label();
            sourcesLabel.Text = "Исходники (размер, строк, назначение)";
            sourcesLabel.Dock = DockStyle.Fill;
            sourcesLabel.TextAlign = ContentAlignment.MiddleLeft;
            sourcesLabel.Font = new Font(f.Font, FontStyle.Bold);

            TreeView tree = new TreeView();
            tree.Dock = DockStyle.Fill;
            tree.ShowLines = true;
            tree.HideSelection = false;
            TreeNode rootNode = tree.Nodes.Add("ShotTool");
            Dictionary<string, TreeNode> folders = new Dictionary<string, TreeNode>();
            foreach (string row in ReadSources())
            {
                string[] parts = row.Split('|');
                if (parts.Length < 4) continue;

                string folder = Path.GetDirectoryName(parts[0]);
                TreeNode parent = rootNode;
                if (!string.IsNullOrEmpty(folder))
                {
                    TreeNode folderNode;
                    if (!folders.TryGetValue(folder, out folderNode))
                    {
                        folderNode = rootNode.Nodes.Add(folder);
                        folders[folder] = folderNode;
                    }
                    parent = folderNode;
                }
                string size = parts[2] == "-" ? "бинарный" : parts[2] + " строк";
                parent.Nodes.Add(Path.GetFileName(parts[0]) + " — " + parts[1] + " КБ (" + size + ") — " + parts[3]);
            }
            rootNode.ExpandAll();

            // Разделитель: таблицу назначений и дерево исходников можно тянуть мышью.
            SplitContainer split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.Orientation = Orientation.Horizontal;
            split.SplitterWidth = 6;
            split.Panel1.Controls.Add(list);
            split.Panel2.Controls.Add(tree);
            split.Panel2.Controls.Add(sourcesLabel);

            f.Controls.Add(split);
            f.Controls.Add(title);

            // Высота по содержимому (в пределах рабочего стола); окно можно развернуть.
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int rowH = list.Font.Height + 8;
            int listNeed = 50 + (list.Items.Count + list.Groups.Count) * rowH;
            int treeRows = 0;
            foreach (TreeNode node in tree.Nodes) treeRows += CountNodes(node);
            int treeNeed = 50 + treeRows * (tree.Font.Height + 6);
            int wanted = title.Height + listNeed + 26 + treeNeed + 24;

            int height = Math.Min(wa.Height - 20, Math.Max(600, wanted));
            int width = Math.Min(wa.Width - 60, 1500);
            f.ClientSize = new Size(width, height);
            f.MinimumSize = new Size(800, 540);

            int top = Math.Max(150, Math.Min(height - 200, listNeed));
            split.SplitterDistance = top;
            f.ShowDialog();
        }

        /// <summary>Добавляет секцию с строками «клавиша — действие».</summary>
        static void AddInfoGroup(ListView list, string title, string[,] rows)
        {
            ListViewGroup group = new ListViewGroup(title);
            list.Groups.Add(group);
            for (int i = 0; i < rows.GetLength(0); i++)
            {
                ListViewItem item = new ListViewItem(rows[i, 0]);
                item.SubItems.Add(rows[i, 1]);
                item.Group = group;
                list.Items.Add(item);
            }
        }
        /// <summary>Число узлов дерева вместе с корнем (для расчёта высоты).</summary>
        static int CountNodes(TreeNode node)
        {
            int count = 1;
            foreach (TreeNode child in node.Nodes) count += CountNodes(child);
            return count;
        }
        /// <summary>Читает вшитый при сборке список исходников (путь|КБ|строк|описание).</summary>
        static List<string> ReadSources()
        {
            List<string> rows = new List<string>();
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Sources.txt"))
                using (StreamReader reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Trim().Length > 0) rows.Add(line.Trim());
                    }
                }
            }
            catch { }
            return rows;
        }
        /// <summary>Переключает иконку трея, запоминает выбор и обновляет меню.</summary>
        void SetIconStyle(int index)
        {
            IconStyle.Current = index;
            IconStyle.Save();
            ApplyTrayIcon();
            RebuildMenu();
        }

        /// <summary>Меняет размер белого рисунка у всех иконок и запоминает выбор.</summary>
        void SetIconScale(int percent)
        {
            IconStyle.Percent = percent;
            IconStyle.Save();
            ApplyTrayIcon();
            RebuildMenu();
        }

        /// <summary>Состояние записи из фонового потока — в UI-поток.</summary>
        void OnRecordingStateChanged()
        {
            try
            {
                if (marshal != null && !marshal.IsDisposed) marshal.BeginInvoke((Action)UpdateRecordingUi);
            }
            catch { }
        }

        /// <summary>Иконка трея: при записи — мигающий красный кружок, иначе выбранная пользователем.</summary>
        void ApplyTrayIcon()
        {
            if (tray == null) return;
            int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
            if (RecorderHost.IsRecording)
            {
                EnsureRecordingIcons(size);
                tray.Icon = recordingIconLit ? recordingIconOn : recordingIconOff;
            }
            else
            {
                tray.Icon = Icons.Create(IconStyle.Current, size, IconStyle.Percent);
            }
        }

        void EnsureRecordingIcons(int size)
        {
            if (recordingIconOn != null) return;
            recordingIconOn = Icons.CreateRecording(size, 0);
            recordingIconOff = Icons.CreateRecording(size, 1);
        }

        /// <summary>Начало/конец записи: анимация иконки и красная полоса в открытом списке.</summary>
        void UpdateRecordingUi()
        {
            bool on = RecorderHost.IsRecording;
            if (on)
            {
                recordingIconLit = true;
                if (recAnimTimer != null) recAnimTimer.Start();
            }
            else
            {
                if (recAnimTimer != null) recAnimTimer.Stop();
            }
            ApplyTrayIcon();
            foreach (Form form in openLists)
            {
                ListHostForm host = form as ListHostForm;
                if (host != null) host.ApplyRecording(on);
            }
            Log.Write("recording ui: " + (on ? "on" : "off"));
        }

        /// <summary>Перезапускает Kanata вручную (пункт меню). Автоматически не вызывается.</summary>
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

            menu.Items.Add("Снимок всего экрана (Win+,)", null, delegate { ShotFullScreen(); });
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
            menu.Items.Add("Версия " + AppInfo.Version, null, delegate { OpenChangelog(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Info", null, delegate { ShowInfo(); });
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

                if (preview == null || preview.IsDisposed) preview = new PreviewPopup();
                preview.ShowBitmap(bmp);
            }
            catch { }
        }

        /// <summary>Картинка из файла: GDI+ не умеет WebP — для него идём через WPF/WIC.</summary>
        static Image LoadImageFile(string path, int maxW, int maxH)
        {
            try { return Image.FromFile(path); }
            catch { }
            try
            {
                var uri = new Uri(path);
                // DelayCreation: берём только размеры кадра, без декодирования пикселей.
                var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(uri,
                    System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation
                    | System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                    System.Windows.Media.Imaging.BitmapCacheOption.None);
                if (dec.Frames.Count == 0) return null;
                var frame = dec.Frames[0];

                int srcW = frame.PixelWidth;
                int srcH = frame.PixelHeight;
                double k = Math.Min((double)maxW / srcW, (double)maxH / srcH);
                if (k > 1) k = 1;

                System.Windows.Media.Imaging.BitmapSource src = frame;
                if (k < 1)
                {
                    var bi = new System.Windows.Media.Imaging.BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bi.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat;
                    bi.DecodePixelWidth = Math.Max(1, (int)(srcW * k));
                    bi.UriSource = uri;
                    bi.EndInit();
                    bi.Freeze();
                    src = bi;
                }

                using (var ms = new System.IO.MemoryStream())
                {
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(src));
                    enc.Save(ms);
                    ms.Position = 0;
                    using (var bmp = new Bitmap(ms))
                    {
                        return new Bitmap(bmp);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("decode failed " + Path.GetFileName(path) + ": " + ex.Message);
                return null;
            }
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
                using (Image img = LoadImageFile(path, maxW, maxH))
                {
                    if (img == null) { Log.Write("preview failed: " + Path.GetFileName(path)); return; }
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
            try { if (preview != null && !preview.IsDisposed) preview.HideImage(); } catch { }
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
                if (RecorderHost.IsRecording) RecorderHost.Stop();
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
                if (mouseHook != null) mouseHook.Dispose();
                if (touchpad != null) touchpad.Dispose();
                if (hookWatch != null) hookWatch.Dispose();
                if (commandServer != null) commandServer.Dispose();
                if (commandPoll != null) commandPoll.Dispose();
                RecorderHost.StateChanged -= OnRecordingStateChanged;
                if (recAnimTimer != null) { recAnimTimer.Stop(); recAnimTimer.Dispose(); recAnimTimer = null; }
                tray.Visible = false;
                tray.Dispose();
                if (recordingIconOn != null) { recordingIconOn.Dispose(); recordingIconOn = null; }
                if (recordingIconOff != null) { recordingIconOff.Dispose(); recordingIconOff = null; }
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
            // Настройка переносимого модуля уведомлений (цвета и заголовок ShotTool).
            NotifyUi.Notifications.Title = "ShotTool";
            NotifyUi.Notifications.Accent = Color.FromArgb(178, 58, 58);
            NotifyUi.Notifications.AccentDark = Color.FromArgb(122, 32, 32);
            NotifyUi.Notifications.TimeColor = Color.FromArgb(214, 168, 168);
            NotifyUi.Notifications.HideSeconds = 10;
            NotifyUi.Notifications.Log = Log.Write;

            // Логируем необработанные исключения, чтобы не терять причину.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
            {
                Log.Write("UI exception: " + e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log.Write("fatal: " + e.ExceptionObject);
            };

            // Режим по требованию (например, удержание клавиши в InputHelper):
            // снимок всего экрана и открытие редактора, без трея и хука (буфер не трогаем).
            if (args.Length > 0 && string.Equals(args[0], "--fullshot", StringComparison.OrdinalIgnoreCase))
            {
                string file, error;
                if (ScreenCapture.TryCapture(out file, out error))
                {
                    try
                    {
                        Process.Start(ShareXInfo.Exe, "-ImageEditor \"" + file + "\"");
                        Editor.FocusEditorWhenOpen();
                    }
                    catch { }
                }
                else
                {
                    Log.Write("--fullshot failed: " + error);
                }
                return;
            }

            // Второй запуск (ярлык, поиск): сразу просим работающий экземпляр показать уведомление.
            if (AnotherInstanceRunning())
            {
                SendAlreadyRunning();
                return;
            }

            // Запуск из «Пуска»/ярлыка идёт без прав администратора (UAC не показываем):
            // переадресуем в задачу Планировщика ShotTool — она стартует exe с наивысшими правами.
            if (!IsAdministrator())
            {
                if (RunScheduledTask("ShotTool"))
                {
                    Log.Write("launch: redirected to scheduled task ShotTool");
                    return;
                }
                Log.Write("launch: no task ShotTool — starting without elevation");
            }

            // Патч ShareX применяем до запуска трея (приложение уже с правами администратора).
            ShareXPatch.EnsureApplied();

            bool created;
            using (System.Threading.Mutex mutex = new System.Threading.Mutex(true, "Local\\ShotTool.Instance", out created))
            {
                if (!created)
                {
                    // Второй запуск: просим работающий экземпляр показать уведомление.
                    SendAlreadyRunning();
                    return;
                }
                try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
                Native.SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }

        /// <summary>Работает ли уже экземпляр приложения в этом сеансе.</summary>
        static bool AnotherInstanceRunning()
        {
            try
            {
                using (System.Threading.Mutex mutex = System.Threading.Mutex.OpenExisting("Local\\ShotTool.Instance"))
                {
                    return true;
                }
            }
            catch { return false; }
        }

        /// <summary>Сообщить работающему экземпляру, что его пытались запустить второй раз.</summary>
        static void SendAlreadyRunning()
        {
            try
            {
                using (System.IO.Pipes.NamedPipeClientStream pipe = new System.IO.Pipes.NamedPipeClientStream(
                    ".", "ShotTool.command", System.IO.Pipes.PipeDirection.InOut))
                {
                    pipe.Connect(600);
                    using (System.IO.StreamWriter writer = new System.IO.StreamWriter(pipe, System.Text.Encoding.UTF8) { AutoFlush = true })
                    using (System.IO.StreamReader reader = new System.IO.StreamReader(pipe, System.Text.Encoding.UTF8))
                    {
                        writer.WriteLine(CommandNames.AlreadyRunning);
                        try { reader.ReadLine(); } catch { }   // ответ "ok", чтобы сервер не ждал и не рвал пайп
                    }
                    return;   // запись прошла — файловая очередь не нужна
                }
            }
            catch { }

            // Запасной путь — файловая очередь: её видит процесс любой целостности.
            try
            {
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ShotTool", "commands");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, "already-running-" + Guid.NewGuid().ToString("N") + ".cmd"),
                    CommandNames.AlreadyRunning);
            }
            catch { }
        }

        /// <summary>Запущен ли процесс с правами администратора.</summary>
        static bool IsAdministrator()
        {
            try
            {
                System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent();
                System.Security.Principal.WindowsPrincipal principal = new System.Security.Principal.WindowsPrincipal(id);
                return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        /// <summary>Запустить задачу Планировщика скрыто; true — задача принята.</summary>
        static bool RunScheduledTask(string name)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/Run /TN \"" + name + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process p = Process.Start(psi))
                {
                    if (!p.WaitForExit(5000)) return false;
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }
    }
}


































































