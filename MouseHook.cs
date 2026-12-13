// Хук мыши приложения: клики по иконке трея и клики мимо открытого списка.
// Это часть нашего графического интерфейса, а не переносимый слой системного ввода,
// поэтому живёт в приложении (в отличие от InputLayer.cs).
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ShotTool
{
    /// <summary>
    /// Низкоуровневый хук мыши. Нужен потому, что NotifyIcon отдаёт MouseDown и MouseUp
    /// почти одновременно (при нажатии), и удержание кнопки по его событиям не поймать.
    /// </summary>
    public sealed class MouseHook : IDisposable
    {
        public event Action<Point> LeftDown;
        public event Action LeftUp;
        public event Action<Point> ButtonDown;

        IntPtr handle;
        Native.HookProc proc;

        public IntPtr Handle { get { return handle; } }

        /// <summary>Переставляет хук (Windows может молча удалить LL-хук после таймаута).</summary>
        public void Reinstall()
        {
            if (handle != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(handle);
                handle = IntPtr.Zero;
            }
            proc = Callback;
            handle = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, proc, Native.GetModuleHandle(null), 0);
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
                        Action<Point> anyDown = ButtonDown;
                        if (anyDown != null) anyDown(p);
                    }
                    else if (wParam == (IntPtr)Native.WM_LBUTTONUP)
                    {
                        Action u = LeftUp;
                        if (u != null) u();
                    }
                    else if (wParam == (IntPtr)Native.WM_MBUTTONDOWN || wParam == (IntPtr)Native.WM_XBUTTONDOWN)
                    {
                        Native.MSLLHOOKSTRUCT ms = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                        Point pm = new Point(ms.pt.X, ms.pt.Y);
                        Action<Point> anyBtn = ButtonDown;
                        if (anyBtn != null) anyBtn(pm);
                    }
                    else if (wParam == (IntPtr)Native.WM_RBUTTONDOWN)
                    {
                        // Правый клик закрывает список только за его пределами — это решает
                        // обработчик ButtonDown по координатам.
                        Native.MSLLHOOKSTRUCT rs = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                        Point pr = new Point(rs.pt.X, rs.pt.Y);
                        Action<Point> anyR = ButtonDown;
                        if (anyR != null) anyR(pr);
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
}
