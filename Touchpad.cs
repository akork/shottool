// Сырой ввод с тачпада Windows Precision Touchpad.
// Это часть графического интерфейса ShotTool (свайпы по списку), а не переносимый
// слой системного ввода: в другой программе свайпы будут другими.
//
// Точпад отдаёт HID-отчёты через Raw Input, если регистрировать приёмник на
// служебном нативном окне (не WinForms) и открыть устройство без прав чтения.
// Класс ловит отчёты, считает среднюю X-координату двух пальцев и отдаёт наружу
// её приращение — этого достаточно для «1:1» отслеживания свайпа.

using System;
using System.IO;
using System.Runtime.InteropServices;

/// <summary>Двухпальцевый свайп по точпаду: приращения X и событие завершения.</summary>
sealed class TouchpadRaw : IDisposable
{
    const int WM_INPUT = 0x00FF;
    const int WM_CLOSE = 0x0010;
    const uint RID_INPUT = 0x10000003;
    const uint RIDI_DEVICENAME = 0x20000007;
    const int SUCCESS = 0x00110000;
    const uint WS_POPUP = 0x80000000;
    const uint RIDEV_INPUTSINK = 0x00000100;

    /// <summary>Приращение X (единицы устройства) при движении двух пальцев.</summary>
    public event Action<int> TwoFingerMoved;

    /// <summary>Пальцев стало меньше двух — жест закончился.</summary>
    public event Action TwoFingerEnded;

    /// <summary>Физическая кнопка точпада нажата (для tap-and-drag она НЕ нажата).</summary>
    public bool ButtonDown { get { return lastButton; } }

    readonly string logPath;
    int lastCount = -1;
    bool lastButton;
    IntPtr hwnd;
    IntPtr preparsed;
    long lastX = -1;
    bool logged;
    readonly WndProc wndProc;

    public TouchpadRaw(string logPath)
    {
        this.logPath = logPath;
        wndProc = OnMessage;
    }

    public void Start()
    {
        try
        {
            WNDCLASSEX wc = new WNDCLASSEX();
            wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
            wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc);
            wc.hInstance = GetModuleHandleW(null);
            wc.lpszClassName = Marshal.StringToHGlobalUni("ShotToolTouchpad");
            if (RegisterClassExW(ref wc) == 0) { Log("class failed " + Marshal.GetLastWin32Error()); return; }

            hwnd = CreateWindowExW(0, "ShotToolTouchpad", "dsh-touchpad", WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) { Log("window failed " + Marshal.GetLastWin32Error()); return; }

            int size = Marshal.SizeOf(typeof(RAWINPUTDEVICE));
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                for (int i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
                Marshal.WriteInt16(buffer, 0, 0x0D);
                Marshal.WriteInt16(buffer, 2, 0x05);
                Marshal.WriteInt32(buffer, 4, (int)RIDEV_INPUTSINK);
                Marshal.WriteIntPtr(buffer, 8, hwnd);
                bool ok = RegisterRawInputDevices(buffer, 1, (uint)size);
                Log("sink register=" + ok + " err=" + Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (Exception ex) { Log("start: " + ex.Message); }
    }

    IntPtr OnMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_INPUT)
        {
            try { HandleRaw(lParam); }
            catch (Exception ex) { Log("raw: " + ex.Message); }
        }
        else if (msg == WM_CLOSE)
        {
            DestroyWindow(hWnd);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    void HandleRaw(IntPtr lParam)
    {
        uint size = 0;
        const uint headerSize = 24;
        GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, headerSize);
        if (size == 0) return;

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            uint got = GetRawInputData(lParam, RID_INPUT, buffer, ref size, headerSize);
            if (got != size || (uint)Marshal.ReadInt32(buffer, 0) != 2) return;   // не HID

            OpenDevice(Marshal.ReadIntPtr(buffer, 8));
            if (preparsed == IntPtr.Zero) return;

            int reportSize = Marshal.ReadInt32(buffer, (int)headerSize);
            if (reportSize <= 0) return;

            byte[] report = new byte[reportSize];
            Marshal.Copy(buffer + (int)headerSize + 8, report, 0, reportSize);

            uint count;
            HidP_GetUsageValue(0, 0x0D, 0, 0x54, out count, preparsed, report, (uint)reportSize);

            // Состояние кнопки точпада (usage 0x09/0x01).
            ushort[] buttons = new ushort[8];
            uint buttonLen = 8;
            bool button = HidP_GetUsages(0, 0x09, 0, buttons, ref buttonLen, preparsed, report, (uint)reportSize) == SUCCESS && buttonLen > 0;
            if ((int)count != lastCount || button != lastButton)
            {
                lastCount = (int)count;
                lastButton = button;
                Log("count=" + count + " btn=" + (button ? 1 : 0));
            }

            // Только ровно два пальца: три и больше — жесты Windows.
            if (count == 2)
            {
                long x1 = ReadValue(0x30, 1, report, reportSize);
                long x2 = ReadValue(0x30, 2, report, reportSize);
                long x = x2 >= 0 ? (x1 + x2) / 2 : x1;
                if (x >= 0)
                {
                    if (lastX >= 0 && x != lastX)
                    {
                        Action<int> moved = TwoFingerMoved;
                        if (moved != null) moved((int)(x - lastX));
                    }
                    lastX = x;
                }
            }
            else if (lastX >= 0)
            {
                lastX = -1;
                Action ended = TwoFingerEnded;
                if (ended != null) ended();
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    long ReadValue(ushort usage, ushort link, byte[] report, int length)
    {
        uint value;
        int result = HidP_GetUsageValue(0, 0x01, link, usage, out value, preparsed, report, (uint)length);
        return result == SUCCESS ? (long)value : -1L;
    }

    void OpenDevice(IntPtr device)
    {
        if (preparsed != IntPtr.Zero) return;

        uint size = 0;
        GetRawInputDeviceInfoW(device, RIDI_DEVICENAME, IntPtr.Zero, ref size);
        if (size == 0) return;

        IntPtr nameBuffer = Marshal.AllocHGlobal((int)size * 2 + 2);
        string name;
        try
        {
            GetRawInputDeviceInfoW(device, RIDI_DEVICENAME, nameBuffer, ref size);
            name = Marshal.PtrToStringUni(nameBuffer);
        }
        finally { Marshal.FreeHGlobal(nameBuffer); }

        IntPtr handle = CreateFileW(name, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle == new IntPtr(-1)) { if (!logged) { Log("CreateFile " + Marshal.GetLastWin32Error()); logged = true; } return; }

        IntPtr pp;
        if (!HidD_GetPreparsedData(handle, out pp)) { Log("preparsed " + Marshal.GetLastWin32Error()); return; }
        preparsed = pp;
        Log("opened " + name);
    }

    void Log(string message)
    {
        try { File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + "  touchpad " + message + Environment.NewLine); } catch { }
    }

    public void Dispose()
    {
        if (preparsed != IntPtr.Zero) { try { HidD_FreePreparsedData(preparsed); } catch { } preparsed = IntPtr.Zero; }
        if (hwnd != IntPtr.Zero) { try { PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { } hwnd = IntPtr.Zero; }
    }

    // --- Win32 ---

    [StructLayout(LayoutKind.Sequential)]
    struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICE
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern ushort RegisterClassExW(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterRawInputDevices(IntPtr devices, uint count, uint size);
    [DllImport("user32.dll")]
    static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetRawInputDeviceInfoW(IntPtr device, uint command, IntPtr data, ref uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("hid.dll")]
    static extern bool HidD_GetPreparsedData(IntPtr handle, out IntPtr preparsed);
    [DllImport("hid.dll")]
    static extern bool HidD_FreePreparsedData(IntPtr preparsed);
    [DllImport("hid.dll")]
    static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort linkCollection, ushort[] list, ref uint length, IntPtr preparsed, byte[] report, uint reportLength);
    [DllImport("hid.dll")]
    static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage, out uint value, IntPtr preparsed, byte[] report, uint reportLength);
}
