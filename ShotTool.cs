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
        public const string Exe = @"C:\Users\ak\scoop\apps\sharex\current\ShareX.exe";
        public const string ShotsDir = @"C:\Users\ak\ss-pc";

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
        /// <summary>Открывает самый свежий снимок в штатной галерее Windows (без режима правки).</summary>
        public static void OpenLast()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string file = Newest();
                    if (file == null) { Log.Write("photos: no screenshots"); return; }
                    Process.Start("ms-photos:viewer?fileName=" + Uri.EscapeDataString(file));
                    Log.Write("photos open: " + file);
                }
                catch (Exception ex) { Log.Write("photos: " + ex.Message); }
            });
        }

        /// <summary>Самый свежий файл в папке снимков.</summary>
        public static string Newest()
        {
            string[] files = Directory.GetFiles(ShareXInfo.ShotsDir, "*.png");
            if (files.Length == 0) return null;
            Array.Sort(files, delegate(string a, string b)
            {
                return File.GetLastWriteTime(a).CompareTo(File.GetLastWriteTime(b));
            });
            return files[files.Length - 1];
        }
    }

    /// <summary>Открытие последнего снимка в редакторе ShareX через временную копию.</summary>
    static class ShareXEditor
    {
        public static void OpenLast()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string file = Photos.Newest();
                    if (file == null) { Log.Write("sharex editor: no screenshots"); return; }

                    // Открываем временную копию: сохранение в редакторе (Enter) запишет
                    // новую версию в папку снимков, оригинал останется, редактор закроется сразу.
                    Directory.CreateDirectory(ShareXInfo.TempDir);
                    string temp = Path.Combine(ShareXInfo.TempDir,
                        "edit-" + DateTime.Now.ToString("HH-mm-ss") + "-" + Path.GetFileName(file));
                    File.Copy(file, temp, true);

                    Process.Start(ShareXInfo.Exe, "-ImageEditor \"" + temp + "\"");
                    Editor.LastOpenedAt = DateTime.Now;
                    Editor.LastTempName = Path.GetFileName(temp);
                    Log.Write("sharex editor open: " + temp);
                }
                catch (Exception ex) { Log.Write("sharex editor: " + ex.Message); }
            });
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
        public event EventHandler Pressed;   // Fn+F12 / удержание F12
        public event EventHandler Tapped;    // короткий тап F12
        public event Action EscapePressed;   // Esc (для закрытия списка)

        IntPtr handle = IntPtr.Zero;
        Native.HookProc proc;
        DateTime lastDown = DateTime.MinValue;
        DateTime lastWinM = DateTime.MinValue;
        DateTime lastGesture = DateTime.MinValue;
        volatile bool f12Held;
        volatile bool f12Fired;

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
                if (k.vkCode == 0x1B && wParam.ToInt32() == Native.WM_KEYDOWN)
                {
                    Action esc = EscapePressed;
                    if (esc != null) esc();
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

                // --- F12: тап = сброс модификаторов, удержание ~0.9 с = снимок всего экрана ---
                if (k.vkCode == 0x7B)
                {
                    if (wParam.ToInt32() == Native.WM_KEYDOWN && !f12Held)
                    {
                        f12Held = true;
                        f12Fired = false;
                        System.Threading.ThreadPool.QueueUserWorkItem(delegate
                        {
                            System.Threading.Thread.Sleep(900);
                            if (f12Held && !f12Fired)
                            {
                                f12Fired = true;
                                Log.Write("f12 hold");
                                EventHandler h = Pressed;
                                if (h != null) h(this, EventArgs.Empty);
                            }
                        });
                    }
                    else if (wParam.ToInt32() == Native.WM_KEYUP)
                    {
                        f12Held = false;
                        if (!f12Fired)
                        {
                            f12Fired = true;
                            EventHandler t = Tapped;
                            if (t != null) t(this, EventArgs.Empty);
                        }
                    }
                    return (IntPtr)1;   // F12 больше никто не должен получать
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

    /// <summary>
    /// Низкоуровневый хук мыши. Нужен потому, что NotifyIcon отдаёт MouseDown и MouseUp
    /// почти одновременно (при нажатии), и удержание кнопки по его событиям не поймать.
    /// </summary>
    sealed class MouseHook : IDisposable
    {
        public event Action<Point> LeftDown;
        public event Action LeftUp;
        public event Action RightDown;

        IntPtr handle;
        Native.HookProc proc;

        public IntPtr Handle { get { return handle; } }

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
                        Action<Point> d = LeftDown;
                        if (d != null) d(new Point(s.pt.X, s.pt.Y));
                    }
                    else if (wParam == (IntPtr)Native.WM_LBUTTONUP)
                    {
                        Action u = LeftUp;
                        if (u != null) u();
                    }
                    else if (wParam == (IntPtr)Native.WM_RBUTTONDOWN)
                    {
                        Action r = RightDown;
                        if (r != null) r();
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
                        g.CopyFromScreen(vs.Left, vs.Top, 0, 0, new Size(vs.Width, vs.Height));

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
    /// <summary>Скруглённый прямоугольник для рамок и обрезки углов.</summary>
    static class Rounded
    {
        public static GraphicsPath Rect(float x, float y, float w, float h, float r)
        {
            GraphicsPath path = new GraphicsPath();
            float d = r * 2;
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
    /// <summary>Две колонки последних файлов: слева снимки, справа загрузки, с пустыми строками для симметрии.</summary>
    sealed class DualListControl : Control
    {
        public List<string> LeftFiles = new List<string>();
        public List<string> RightFiles = new List<string>();
        public string LeftHeader = "Скриншоты";
        public string RightHeader = "Загрузки";
        public string LeftFolder = "";
        public string RightFolder = "";
        public Action<string> Hover;
        public Action<string, bool> Open;
        public Action<string> Copy;
        public Action LeftHeaderClick;
        public Action RightHeaderClick;

        const int Rows = 10;
        const int NumWidth = 44;
        const int Gap = 0;
        readonly Font font = SystemFonts.MenuFont;
        readonly Font smallFont;
        readonly Font headerFont;
        readonly ToolTip tip = new ToolTip();
        int rowH;
        int headerH;
        int colW;
        int hoverIndex = -1;
        int headerHover = -1;
        int pressIndex = -1;
        Point pressPoint;
        bool dragging;
        bool copied;
        System.Threading.Timer holdTimer;

        public DualListControl()
        {
            rowH = font.Height + 10;
            headerH = font.Height + 12;
            headerFont = new Font(font, FontStyle.Bold);
            smallFont = new Font(font.FontFamily, Math.Max(6.5f, font.SizeInPoints - 2.5f), FontStyle.Regular);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = SystemColors.Menu;
            tip.InitialDelay = 400;
            tip.ReshowDelay = 100;
        }

        public void Measure()
        {
            using (Graphics g = CreateGraphics())
            {
                int w = 200;
                foreach (string f in LeftFiles) w = Math.Max(w, (int)g.MeasureString(Path.GetFileName(f), font).Width + NumWidth + 20);
                foreach (string f in RightFiles) w = Math.Max(w, (int)g.MeasureString(Path.GetFileName(f), font).Width + NumWidth + 20);
                colW = Math.Min(430, Math.Max(240, w));
            }
            Size = new Size(colW * 2 + Gap, headerH + Rows * rowH);
        }

        int HitTest(Point p)
        {
            if (p.Y < headerH) return -1;
            int row = (p.Y - headerH) / rowH;
            if (row < 0 || row >= Rows) return -1;
            if (p.X < colW) return row;
            if (p.X >= colW + Gap) return Rows + row;
            return -1;
        }

        string PathAt(int idx)
        {
            if (idx < 0) return null;
            if (idx < Rows)
            {
                int fi = Rows - 1 - idx;
                return fi < LeftFiles.Count ? LeftFiles[fi] : null;
            }
            int j = idx - Rows;
            int fj = Rows - 1 - j;
            return fj < RightFiles.Count ? RightFiles[fj] : null;
        }

        /// <summary>Сколько времени назад появился файл: 05m, 12h, 03d, 02M, 01y.</summary>
        static string AgeLabel(string path)
        {
            try
            {
                TimeSpan age = DateTime.Now - File.GetLastWriteTime(path);
                if (age.TotalMilliseconds < 0) age = TimeSpan.Zero;
                if (age.TotalMinutes < 60) return ((int)age.TotalMinutes).ToString("00") + "m";
                if (age.TotalHours < 24) return ((int)age.TotalHours).ToString("00") + "h";
                if (age.TotalDays < 30) return ((int)age.TotalDays).ToString("00") + "d";
                if (age.TotalDays < 365) return ((int)(age.TotalDays / 30)).ToString("00") + "M";
                return ((int)(age.TotalDays / 365)).ToString("00") + "y";
            }
            catch { return ""; }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(SystemColors.Menu);
            DrawColumn(g, 0, LeftHeader, LeftFiles, 0, 0);
            DrawColumn(g, colW + Gap, RightHeader, RightFiles, Rows, 1);

            // Рамка окна по скруглённому контуру (совпадает со скруглением формы).
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen border = new Pen(Color.FromArgb(255, 140, 40, 40), 3))
            using (GraphicsPath round = Rounded.Rect(1.5f, 1.5f, Width - 3, Height - 3, 12))
            {
                g.DrawPath(border, round);
            }

            // Тонкий разделитель между колонками.
            using (Brush sep = new SolidBrush(Color.FromArgb(190, 190, 190))) g.FillRectangle(sep, colW, 0, 2, Height);
        }

        void DrawColumn(Graphics g, int x, string header, List<string> files, int baseIndex, int headerIndex)
        {
            Rectangle headerRect = new Rectangle(x, 0, colW, headerH);
            bool headHover = headerHover == headerIndex;
            using (Brush hb = new SolidBrush(headHover ? Color.FromArgb(255, 214, 220, 236) : Color.FromArgb(232, 232, 232)))
                g.FillRectangle(hb, headerRect);
            TextRenderer.DrawText(g, header, headerFont, new Rectangle(x + 8, 0, colW - 12, headerH), SystemColors.MenuText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            using (Pen pen = new Pen(Color.FromArgb(210, 210, 210))) g.DrawLine(pen, x, headerH - 1, x + colW, headerH - 1);

            for (int i = 0; i < Rows; i++)
            {
                Rectangle r = new Rectangle(x, headerH + i * rowH, colW, rowH);
                int idx = baseIndex + i;
                bool hover = idx == hoverIndex;
                if (hover) using (Brush hb = new SolidBrush(SystemColors.Highlight)) g.FillRectangle(hb, r);
                else if (i % 2 == 1) using (Brush hb = new SolidBrush(Color.FromArgb(247, 247, 247))) g.FillRectangle(hb, r);

                Rectangle numRect = new Rectangle(x + 4, r.Top, NumWidth - 4, rowH);
                using (Brush nb = new SolidBrush(hover ? SystemColors.Highlight : Color.FromArgb(238, 238, 238))) g.FillRectangle(nb, numRect);
                int fileIndex = Rows - 1 - i;
                string text = fileIndex < files.Count ? AgeLabel(files[fileIndex]) : "";
                TextRenderer.DrawText(g, text, smallFont, numRect, hover ? SystemColors.HighlightText : SystemColors.GrayText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

                if (fileIndex < files.Count)
                {
                    Rectangle textRect = new Rectangle(x + NumWidth + 6, r.Top, colW - NumWidth - 10, rowH);
                    TextRenderer.DrawText(g, Path.GetFileName(files[fileIndex]), font, textRect,
                        hover ? SystemColors.HighlightText : SystemColors.MenuText,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            // Заголовки
            int newHeader = -1;
            if (e.Y < headerH)
            {
                if (e.X < colW) newHeader = 0;
                else if (e.X >= colW + Gap) newHeader = 1;
            }
            if (newHeader != headerHover)
            {
                headerHover = newHeader;
                Invalidate();
                if (newHeader == 0) tip.Show("Открыть папку: " + LeftFolder, this, e.X + 14, e.Y + 14, 3000);
                else if (newHeader == 1) tip.Show("Открыть папку: " + RightFolder, this, e.X + 14, e.Y + 14, 3000);
                else tip.Hide(this);
            }

            int idx = HitTest(e.Location);
            if (idx != hoverIndex)
            {
                hoverIndex = idx;
                Invalidate();
                if (Hover != null) Hover(PathAt(idx));
            }

            if (e.Button == MouseButtons.Left && !dragging && pressIndex >= 0 &&
                (Math.Abs(e.X - pressPoint.X) > 4 || Math.Abs(e.Y - pressPoint.Y) > 4))
            {
                dragging = true;
                StopHold();
                if (Hover != null) Hover(null);
                string path = PathAt(pressIndex);
                if (path != null)
                {
                    try { DoDragDrop(new DataObject(DataFormats.FileDrop, new string[] { path }), DragDropEffects.Copy); }
                    catch (Exception ex) { Log.Write("drag: " + ex.Message); }
                }
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (e.Y < headerH)
                {
                    if (e.X < colW) { if (LeftHeaderClick != null) LeftHeaderClick(); }
                    else if (e.X >= colW + Gap) { if (RightHeaderClick != null) RightHeaderClick(); }
                    return;
                }

                pressIndex = HitTest(e.Location);
                pressPoint = e.Location;
                dragging = false;
                copied = false;
                StopHold();

                string path = PathAt(pressIndex);
                if (path != null)
                {
                    holdTimer = new System.Threading.Timer(delegate
                    {
                        if (dragging) return;
                        copied = true;
                        if (Copy != null) Copy(path);
                    }, null, 600, System.Threading.Timeout.Infinite);
                }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            StopHold();
            if (e.Button == MouseButtons.Left && !dragging && !copied && hoverIndex >= 0)
            {
                string path = PathAt(hoverIndex);
                if (path != null && Open != null) Open(path, hoverIndex < Rows);
            }
            pressIndex = -1;
            dragging = false;
            base.OnMouseUp(e);
        }

        void StopHold()
        {
            if (holdTimer != null)
            {
                holdTimer.Dispose();
                holdTimer = null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopHold();
                tip.Dispose();
                headerFont.Dispose();
                smallFont.Dispose();
            }
            base.Dispose(disposing);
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
            hook.Pressed += delegate { ShotFullScreen(); };
            hook.Tapped += delegate { TapReset(); };
            hook.Install();

            tray = new NotifyIcon();
            tray.Icon = Icons.Create();
            tray.Text = "ЛКМ — окно, двойной — весь экран, удержание — папка";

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
            hook.EscapePressed += delegate { if (marshal != null) marshal.BeginInvoke((Action)CloseRecentList); };
            mouseHook.Install();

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
                Process.Start(ShareXInfo.Exe, "-ImageEditor \"" + file + "\"");
                Editor.LastOpenedAt = DateTime.Now;
                Editor.ActivateCropWhenEditorOpens();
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
                || c == "Windows.UI.Core.CoreWindow" || c == "MultitaskingViewFrame";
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
                Log.Write("tray hold fired");
                OnLongPress();
            }, null, 700, System.Threading.Timeout.Infinite);
        }

        /// <summary>
        /// Физическое отпускание. Удержание — папка уже открыта; двойной клик — весь экран;
        /// одиночный — снимок окна (с задержкой, чтобы успеть отличить двойной).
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
            IntPtr target = lastAppWindow;
            string proc = null;
            if (target != IntPtr.Zero && Native.IsWindow(target))
            {
                uint pid;
                Native.GetWindowThreadProcessId(target, out pid);
                try
                {
                    if (pid != 0) proc = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant();
                }
                catch { }
            }

            bool browser = proc == "zen" || proc == "firefox" || proc == "chrome" || proc == "msedge"
                        || proc == "brave" || proc == "vivaldi" || proc == "opera";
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

                FinishCapture(file);
            }
            catch (Exception ex)
            {
                Log.Write("page capture: " + ex.Message);
                Notify("Ошибка снимка страницы: " + ex.Message);
            }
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
            List<string> shots = RecentFiles(ShareXInfo.ShotsDir, 10);
            List<string> downloads = RecentFiles(ShareXInfo.DownloadsDir, 10);

            DualListControl control = new DualListControl();
            control.LeftFiles = shots;
            control.LeftFolder = ShareXInfo.ShotsDir;
            control.RightFolder = ShareXInfo.DownloadsDir;
            control.RightFiles = downloads;
            control.Hover = delegate(string path)
            {
                if (path != null) ShowPreview(null, path);
                else HidePreview();
            };
            control.Copy = delegate(string path) { CopyFileToClipboard(path); };
            control.Open = delegate(string path, bool fromLeft)
            {
                try
                {
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    bool image = ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".gif" || ext == ".bmp";
                    if (fromLeft && image) Process.Start(ShareXInfo.Exe, "-ImageEditor \"" + path + "\"");
                    else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch (Exception ex) { Log.Write("open file: " + ex.Message); }
            };
            control.LeftHeaderClick = delegate { OpenFolderSelectNewest(ShareXInfo.ShotsDir); };
            control.RightHeaderClick = delegate { OpenFolderSelectNewest(ShareXInfo.DownloadsDir); };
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
                IntPtr rgn = Native.CreateRoundRectRgn(0, 0, host.Width + 1, host.Height + 1, 14, 14);
                host.Region = Region.FromHrgn(rgn);
            }
            catch { }

            openLists.Clear();
            openLists.Add(host);

            List<string> all = new List<string>(shots);
            foreach (string f in downloads) if (!all.Contains(f)) all.Add(f);
            PrunePreviewCache(all);
            foreach (string file in all)
            {
                string path = file;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate { PreloadPreview(path); });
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
            host.Show();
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
        void RebuildMenu()
        {
            menu.Items.Clear();

            menu.Items.Add("Снимок всего экрана (Fn+F12)", null, delegate { ShotFullScreen(); });
            menu.Items.Add("Снимок окна (Win+M)", null, delegate { ShotWindow(); });
            menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add("Открыть в галерее Windows", null, delegate { Photos.OpenLast(); });
            menu.Items.Add("Открыть папку снимков", null, delegate { OpenShotsFolder(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Версия " + AppInfo.Version, null, delegate { OpenChangelog(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Перезапуск", null, delegate { RestartApp(); });
            menu.Items.Add("Выход", null, delegate { ExitThread(); });
        }

        /// <summary>Пункт меню для снимка: превью, удержание — файл в буфер, перетаскивание, клик — открыть в редакторе.</summary>
        ToolStripMenuItem MakeRecentItem(string path, int number, bool openInShareX)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(Path.GetFileName(path));
            item.Tag = path;
            item.Image = NumberImage(number);
            item.ImageScaling = ToolStripItemImageScaling.None;

            item.MouseEnter += delegate { ShowPreview(item, path); };

            Point downPoint = Point.Empty;
            bool dragging = false;
            bool heldCopy = false;
            System.Threading.Timer holdTimer = null;

            item.MouseDown += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                downPoint = e.Location;
                dragging = false;
                heldCopy = false;
                if (holdTimer != null) holdTimer.Dispose();
                holdTimer = new System.Threading.Timer(delegate
                {
                    if (dragging) return;
                    heldCopy = true;
                    CopyFileToClipboard(path);
                }, null, 600, System.Threading.Timeout.Infinite);
            };

            item.MouseUp += delegate
            {
                if (holdTimer != null)
                {
                    holdTimer.Dispose();
                    holdTimer = null;
                }
            };

            item.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left || dragging) return;
                if (Math.Abs(e.X - downPoint.X) < 4 && Math.Abs(e.Y - downPoint.Y) < 4) return;
                dragging = true;
                if (holdTimer != null)
                {
                    holdTimer.Dispose();
                    holdTimer = null;
                }
                HidePreview();
                try
                {
                    DataObject data = new DataObject(DataFormats.FileDrop, new string[] { path });
                    item.DoDragDrop(data, DragDropEffects.Copy);
                }
                catch (Exception ex) { Log.Write("drag: " + ex.Message); }
            };

            item.Click += delegate
            {
                if (heldCopy) { heldCopy = false; return; }
                try
                {
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    bool image = ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".gif" || ext == ".bmp";
                    if (openInShareX && image) Process.Start(ShareXInfo.Exe, "-ImageEditor \"" + path + "\"");
                    else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch (Exception ex) { Log.Write("open file: " + ex.Message); }
            };

            return item;
        }

        /// <summary>Маленькая картинка с номером для левой полосы пункта меню.</summary>
        static Image NumberImage(int number)
        {
            Bitmap bmp = new Bitmap(36, 36);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (Font f = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (Brush b = new SolidBrush(Color.FromArgb(210, 210, 210)))
                {
                    string s = number.ToString();
                    SizeF sz = g.MeasureString(s, f);
                    g.DrawString(s, f, b, (36 - sz.Width) / 2, (36 - sz.Height) / 2);
                }
            }
            return bmp;
        }
        /// <summary>Кладёт файл в буфер обмена (как Ctrl+C по файлу в Проводнике).</summary>
        void CopyFileToClipboard(string path)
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
                    Notify("Файл в буфере: " + Path.GetFileName(path));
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
                Log.Write("preview hover hit=" + (bmp != null));
                if (bmp == null)
                {
                    PreloadPreview(path);
                    lock (previewLock) previewCache.TryGetValue(path, out bmp);
                }
                if (bmp == null) return;

                if (preview == null) preview = new PreviewPopup();
                preview.ShowBitmap(bmp);
            }
            catch { }
        }

        /// <summary>Заранее масштабирует превью снимка и держит его в кэше.</summary>
        void PreloadPreview(string path)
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

                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                int maxW = Math.Max(200, (int)(wa.Width * 0.66));
                int maxH = Math.Max(150, (int)(wa.Height * 0.60));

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





































































