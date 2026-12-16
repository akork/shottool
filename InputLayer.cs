// ПЕРЕНОСИМЫЙ слой системного ввода: только то, что не связано с GUI приложения.
// Входит: низкоуровневый хук клавиатуры (альтернативные снимки Ctrl+Alt+Shift+F1/F2/F3)
// и проверка живости хука по Raw Input физической клавиатуры (без синтетического ввода).
// Не входит: клики мыши по иконке трея, закрытие списка по клику мимо, тачпад — это части
// графического интерфейса самого приложения (см. MouseHook.cs и Touchpad.cs).
// Windows-сочетания (Win+, / Win+. / Win+M и отложенная Win с «Пуском») обрабатывает InputHelper;
// сюда он присылает готовые команды по именованному каналу (см. Commands.cs). Чтобы ShotTool
// не реагировал на собственные инъекции InputHelper, приложение задаёт InputRouter.IgnoreExtraInfo.
//
// Модуль не знает о приложении: наружу отдаются только имена команд (InputRouter.Commands),
// приложение само решает, что делать. Зависимости — только Win32 и WinForms.
//
// Подключение в приложении:
//   Logger.Sink = Log.Write;
//   InputRouter.IgnoreExtraInfo = otherLayerMarker;                  // если нужно
//   InputRouter.Ui = myForm;                                        // UI-поток для Command
//   router = new InputRouter();
//   router.Command += HandleCommand;
//   router.Install();
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace InputLayer
{
    /// <summary>Внешний логгер модуля (необязателен).</summary>
    public static class Logger
    {
        public static Action<string> Sink = delegate { };
        public static void Write(string text)
        {
            Action<string> handler = Sink;
            if (handler != null) handler(text);
        }
    }

    /// <summary>Win32-вызовы и структуры, нужные слою ввода.</summary>
    internal static class InputNative
    {
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);


        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        public const int WM_INPUT = 0x00FF;
        public const uint RIDEV_INPUTSINK = 0x00000100;
        public const uint RIDEV_REMOVE = 0x00000001;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint numDevices, uint size);


        public const int WH_KEYBOARD_LL = 13;
        public const int WM_KEYDOWN = 0x0100;
        public const int WM_KEYUP = 0x0101;
        public const int KEYUP = 0x0002;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")]
        public static extern short GetKeyState(int nVirtKey);
        [DllImport("user32.dll")]
        public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
        [DllImport("user32.dll")]
        public static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string lpszWindow);
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    }
        /// <summary>Выделенный поток с циклом сообщений: здесь живут хуки, независимо от UI приложения.</summary>
    internal static class HookHost
    {
        static Thread thread;
        static Control dispatcher;
        static readonly object gate = new object();

        public static void Ensure()
        {
            lock (gate)
            {
                if (thread != null) return;
                ManualResetEvent ready = new ManualResetEvent(false);
                thread = new Thread(delegate()
                {
                    try
                    {
                        dispatcher = new Control();
                        IntPtr h = dispatcher.Handle;   // handle создаётся на этом потоке
                        ready.Set();
                        Application.Run(new ApplicationContext());
                    }
                    catch (Exception ex) { Logger.Write("hook host: " + ex.Message); }
                });
                thread.IsBackground = true;
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.WaitOne(3000);
            }
        }

        public static void Post(Action action)
        {
            Ensure();
            Control d = dispatcher;
            if (d != null && d.IsHandleCreated)
            {
                try { d.BeginInvoke(action); return; } catch { }
            }
            action();
        }
    }


        /// <summary>Невидимое окно, принимающее Raw Input клавиатуры (фоном, без фокуса).</summary>
        internal sealed class InputSink : NativeWindow
        {
            readonly Action onKey;

            public InputSink(Action onKey)
            {
                this.onKey = onKey;
                CreateParams cp = new CreateParams();
                cp.Caption = "ShotTool.InputSink";
                cp.Style = 0;
                cp.ExStyle = 0x00000080 | 0x08000000;   // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                cp.Parent = IntPtr.Zero;
                cp.X = 0; cp.Y = 0; cp.Width = 1; cp.Height = 1;
                CreateHandle(cp);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == InputNative.WM_INPUT)
                {
                    Action a = onKey;
                    if (a != null) { try { a(); } catch { } }
                    return;
                }
                base.WndProc(ref m);
            }
        }

        /// <summary>
        /// Глобальный низкоуровневый хук клавиатуры. Через него обрабатываются только
        /// альтернативные Ctrl+Alt+Shift+F1/F2/F3 (окно/экран/страница): Windows-сочетания
        /// (Win+, / Win+. / Win+M, отложенная Win) обрабатывает InputHelper и присылает команды.
        /// Живость хука проверяется по Raw Input реальной клавиатуры (без синтетики).
        /// </summary>
        public sealed class InputRouter : IDisposable
        {
            long lastHookInput;
            long lastDeadReport;
            InputSink sink;
            bool rawSeen;

            /// <summary>Команда слою действий; имена — в Commands.</summary>
            public event Action<string> Command;


            void Emit(string command)
            {
                if (Command == null) return;
                Control ui = Ui;
                if (ui != null && ui.IsHandleCreated && ui.InvokeRequired)
                {
                    try
                    {
                        ui.BeginInvoke(new Action(delegate()
                        {
                            Action<string> h = Command;
                            if (h != null) h(command);
                        }));
                        return;
                    }
                    catch { }
                }
                Action<string> direct = Command;
                if (direct != null) direct(command);
            }

            IntPtr handle = IntPtr.Zero;
            InputNative.HookProc proc;

            DateTime lastFCombo = DateTime.MinValue;


            /// <summary>Имена команд, которые модуль отдаёт наружу (совпадают с протоколом приложения).</summary>
            public static class Commands
            {
                public const string FullScreen = "fullscreen";
                public const string Window = "window";
                public const string Page = "page";
    
            }

                    /// <summary>Инъекции с этой меткой (dwExtraInfo) модуль не обрабатывает.</summary>
            public static IntPtr IgnoreExtraInfo;

            /// <summary>UI-поток с циклом сообщений: туда маршалится Command (Emit).</summary>
            public static System.Windows.Forms.Control Ui;
            /// <summary>Хук потерялся и переустановлен — приложение может восстановить порядок хуков.</summary>
            public event Action HookDead;

            public IntPtr Handle { get { return handle; } }

            /// <summary>Переставляет хук (Windows может молча удалить LL-хук после таймаута).</summary>
            public void Reinstall()
            {
                HookHost.Post(delegate()
                {
                    if (handle != IntPtr.Zero)
                    {
                        InputNative.UnhookWindowsHookEx(handle);
                        handle = IntPtr.Zero;
                    }
                    proc = Callback;
                    handle = InputNative.SetWindowsHookEx(InputNative.WH_KEYBOARD_LL, proc, InputNative.GetModuleHandle(null), 0);
                    System.Threading.Interlocked.Exchange(ref lastHookInput, DateTime.Now.Ticks);
                    EnsureRawSink();
                    Logger.Write("keyboard hook reinstalled = " + handle.ToInt64());
                });
            }

            public void Install()
            {
                if (handle != IntPtr.Zero) return;
                HookHost.Post(delegate()
                {
                    if (handle != IntPtr.Zero) return;
                    proc = Callback;
                    handle = InputNative.SetWindowsHookEx(InputNative.WH_KEYBOARD_LL, proc, InputNative.GetModuleHandle(null), 0);
                    System.Threading.Interlocked.Exchange(ref lastHookInput, DateTime.Now.Ticks);
                    EnsureRawSink();
                    Logger.Write("hook install = " + handle + " err=" + Marshal.GetLastWin32Error());
                });
            }

            /// <summary>Завести невидимое окно Raw Input, если его ещё нет.</summary>
            void EnsureRawSink()
            {
                if (sink != null) return;
                try
                {
                    sink = new InputSink(OnRawKey);
                    InputNative.RAWINPUTDEVICE[] devices = new InputNative.RAWINPUTDEVICE[1];
                    devices[0].usUsagePage = 0x01;      // Generic Desktop
                    devices[0].usUsage = 0x06;          // Keyboard
                    devices[0].dwFlags = InputNative.RIDEV_INPUTSINK;
                    devices[0].hwndTarget = sink.Handle;
                    bool ok = InputNative.RegisterRawInputDevices(devices, 1,
                        (uint)Marshal.SizeOf(typeof(InputNative.RAWINPUTDEVICE)));
                    Logger.Write("raw input keyboard sink = " + ok + " err=" + Marshal.GetLastWin32Error());
                    if (!ok)
                    {
                        sink.DestroyHandle();
                        sink = null;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Write("raw input sink: " + ex.Message);
                }
            }

            /// <summary>Пришла физическая клавиша: если хук её не видел — он мёртв, переустанавливаем.</summary>
            void OnRawKey()
            {
                if (!rawSeen)
                {
                    rawSeen = true;
                    Logger.Write("raw input keyboard seen");
                }
                long last = System.Threading.Interlocked.Read(ref lastHookInput);
                long now = DateTime.Now.Ticks;
                if (last == 0 || now - last < TimeSpan.FromMilliseconds(1500).Ticks) return;
                long prev = System.Threading.Interlocked.Read(ref lastDeadReport);
                if (prev != 0 && now - prev < TimeSpan.FromSeconds(10).Ticks) return;
                System.Threading.Interlocked.Exchange(ref lastDeadReport, now);
                Logger.Write("keyboard hook dead (raw input) — reinstalling");
                Reinstall();
                Action handler = HookDead;
                if (handler != null) { try { handler(); } catch { } }
            }

            /// <summary>Снять регистрацию Raw Input и уничтожить окно.</summary>
            void ReleaseRawSink()
            {
                InputSink s = sink;
                sink = null;
                if (s == null) return;
                HookHost.Post(delegate()
                {
                    try
                    {
                        InputNative.RAWINPUTDEVICE[] devices = new InputNative.RAWINPUTDEVICE[1];
                        devices[0].usUsagePage = 0x01;
                        devices[0].usUsage = 0x06;
                        devices[0].dwFlags = InputNative.RIDEV_REMOVE;
                        devices[0].hwndTarget = IntPtr.Zero;
                        InputNative.RegisterRawInputDevices(devices, 1,
                            (uint)Marshal.SizeOf(typeof(InputNative.RAWINPUTDEVICE)));
                    }
                    catch { }
                    try { s.DestroyHandle(); } catch { }
                });
            }

            IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
            {
                if (nCode >= 0)
                {
                    InputNative.KBDLLHOOKSTRUCT k = (InputNative.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(InputNative.KBDLLHOOKSTRUCT));
                    // Хук жив: любое событие (в том числе инъекции) отмечает отметку времени.
                    System.Threading.Interlocked.Exchange(ref lastHookInput, DateTime.Now.Ticks);
                    if (IgnoreExtraInfo != IntPtr.Zero && k.dwExtraInfo == IgnoreExtraInfo) return InputNative.CallNextHookEx(handle, nCode, wParam, lParam); // инъекции внешнего слоя ввода


                    // ---- Альтернативные снимки: Ctrl+Alt+Shift+F1/F2/F3 ----
                    // F1 — окно, F2 — весь экран, F3 — страница браузера.
                    if (wParam.ToInt32() == InputNative.WM_KEYDOWN &&
                        (k.vkCode == 0x70 || k.vkCode == 0x71 || k.vkCode == 0x72))
                    {
                        bool fctrl = (InputNative.GetAsyncKeyState(0x11) & 0x8000) != 0;
                        bool falt = (InputNative.GetAsyncKeyState(0x12) & 0x8000) != 0;
                        bool fshift = (InputNative.GetAsyncKeyState(0x10) & 0x8000) != 0;
                        bool fwin = (InputNative.GetAsyncKeyState(0x5B) & 0x8000) != 0 ||
                                    (InputNative.GetAsyncKeyState(0x5C) & 0x8000) != 0;
                        if (fctrl && falt && fshift && !fwin &&
                            (DateTime.Now - lastFCombo).TotalMilliseconds > 200)
                        {
                            lastFCombo = DateTime.Now;
                            if (k.vkCode == 0x70) Emit(Commands.Window);
                            else if (k.vkCode == 0x71) Emit(Commands.FullScreen);
                            else Emit(Commands.Page);
                            return (IntPtr)1;
                        }
                    }



                }
                return InputNative.CallNextHookEx(handle, nCode, wParam, lParam);
            }

            public void Dispose()
            {
                ReleaseRawSink();
                if (handle != IntPtr.Zero)
                {
                    InputNative.UnhookWindowsHookEx(handle);
                    handle = IntPtr.Zero;
                }
            }
        }




}