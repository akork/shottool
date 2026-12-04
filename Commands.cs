// Интерфейс между слоем ввода (клавиатура, мышь, жесты) и слоем действий приложения.
//
// Слой ввода ничего не знает о снимках, редакторе и списках: он лишь передаёт имя команды.
// Те же команды можно послать снаружи через именованный пайп \\.\pipe\ShotTool.command —
// это готовый контракт для InputHelper: одна строка на команду, ответ "ok".
//
//   fullscreen        — снимок всего экрана (как удержание F12 / Win+,)
//   page              — снимок страницы активного браузера (Win+.)
//   f12.tap           — короткое нажатие F12: сброс модификаторов и CapsLock
//   editor.crop       — в редакторе ShareX: обрезка + скрыть панели (K)
//   editor.freehand   — в редакторе ShareX: кисть + показать панели (J)
//   editor.undo       — в редакторе ShareX: Ctrl+Z (; или клавиша Меню)
//   list.close        — закрыть списки последних файлов (Esc)
//   vlc.quit          — выход из VLC (жест «три пальца вверх»)
//   ping              — проверка живой связи

using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Threading;

namespace ShotTool
{
    /// <summary>Имена команд, которые понимает приложение.</summary>
    static class CommandNames
    {
        public const string FullScreen = "fullscreen";
        public const string Page = "page";
        public const string F12Tap = "f12.tap";
        public const string EditorCrop = "editor.crop";
        public const string EditorFreehand = "editor.freehand";
        public const string EditorUndo = "editor.undo";
        public const string ListClose = "list.close";
        public const string VlcQuit = "vlc.quit";
        public const string Ping = "ping";
    }

    /// <summary>Метка, которой InputHelper помечает свои синтетические клавиши (LLKHF dwExtraInfo).</summary>
    static class InputHelperMarker
    {
        public const long Value = 0x1A2B3C4E;
    }
    /// <summary>Включает SeSecurityPrivilege, чтобы пометить пайп средним мандатным уровнем.</summary>
    static class PipePrivileges
    {
        [StructLayout(LayoutKind.Sequential)]
        struct LUID { public int LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        struct LUID_AND_ATTRIBUTES { public LUID Luid; public int Attributes; }

        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_PRIVILEGES { public int PrivilegeCount; public LUID_AND_ATTRIBUTES Privilege; }

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool LookupPrivilegeValue(string system, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int length, IntPtr previous, IntPtr returnLength);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        public static bool Enable()
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out token)) return false;   // ADJUST | QUERY
            try
            {
                LUID luid;
                if (!LookupPrivilegeValue(null, "SeSecurityPrivilege", out luid)) return false;

                TOKEN_PRIVILEGES state = new TOKEN_PRIVILEGES();
                state.PrivilegeCount = 1;
                state.Privilege.Luid = luid;
                state.Privilege.Attributes = 0x0002;   // SE_PRIVILEGE_ENABLED

                if (!AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero)) return false;
                return Marshal.GetLastWin32Error() == 0;
            }
            finally { CloseHandle(token); }
        }

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
    }
    /// <summary>Сервер именованного пайпа: принимает строки-команды и отдаёт их обработчику.</summary>
    sealed class CommandServer : IDisposable
    {
        public const string PipeName = "ShotTool.command";

        /// <summary>Обработчик команды; вызывается в фоновом потоке сервера.</summary>
        public Action<string> Handler;

        volatile bool running;
        Thread thread;

        public void Start()
        {
            running = true;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Name = "ShotTool commands";
            thread.Start();
        }

        void Loop()
        {
            while (running)
            {
                try
                {
                    NamedPipeServerStream pipe = null;
                    try
                    {
                        // DACL для обычных (Medium) процессов плюс средний мандатный уровень пайпа:
                        // иначе приложение, запущенное от администратора, недоступно из трея пользователя.
                        bool privileged = PipePrivileges.Enable();
                        Log.Write("pipe privilege: " + privileged);
                        PipeSecurity security = new PipeSecurity();
                        security.SetSecurityDescriptorSddlForm(
                            "D:(A;;GRGW;;;AU)S:(ML;;NW;;;ME)",
                            AccessControlSections.Access | AccessControlSections.Audit);
                        pipe = new NamedPipeServerStream(
                            PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.None, 0, 0, security);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("pipe security: " + ex.Message);
                        pipe = new NamedPipeServerStream(
                            PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.None);
                    }

                    using (pipe)
                    {
                        pipe.WaitForConnection();
                        using (StreamReader reader = new StreamReader(pipe, Encoding.UTF8))
                        using (StreamWriter writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true })
                        {
                            string line = reader.ReadLine();
                            if (line != null)
                            {
                                line = line.Trim();
                                if (line.Length > 0)
                                {
                                    Action<string> handler = Handler;
                                    if (handler != null) handler(line);
                                }
                                writer.WriteLine("ok");
                            }
                        }
                    }
                }
                catch (Exception ex) { Log.Write("command server: " + ex.Message); System.Threading.Thread.Sleep(200); }
            }
        }

        public void Dispose()
        {
            running = false;
            try
            {
                // Будим WaitForConnection, чтобы поток завершился.
                using (NamedPipeClientStream wake = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    wake.Connect(100);
                }
            }
            catch { }
        }
    }
}
