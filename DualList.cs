// Двухколоночный список последних файлов — самостоятельный модуль для иконки в трее.
//
// Модуль не зависит от ScadRecent и Theme: цвета задаёт DualListPalette,
// иконка лежит рядом в RenameIcon.cs. Его можно скопировать в другой проект.
//
// Данные:
//   list.Columns                       — колонки (ListColumn: Files, Header, Folder, HeaderClick),
//                                        число колонок произвольное;
//   list.RowCount                      — строк в колонке (по умолчанию 10);
//   list.Selected                      — выбранные файлы (галочки);
//   list.SetFiles(lists)               — обновить с анимацией перестроения.
//
// Обработчики (каждый необязателен; можно подставить любую функцию):
//   Hover(path)             — наведение на строку (path = null, когда курсор ушёл);
//   Open(path, column)      — одиночный клик по файлу (индекс колонки);
//   Copy(path)              — клик по файлу с удержанием (если Reveal не задан);
//   Reveal(path)            — удержание с нажатой кнопкой точпада;
//   TerminalReveal(path)    — tap-and-drag: удержание после быстрого тапа (кнопка не нажата);
//   Delete(path)            — удаление одного файла;
//   DeleteSelected()        — удержание корзины в шапке (0.5 с с прогрессом);
//   SwipeDelete(path)       — свайп влево, удаление с отменой;
//   SwipeCopy(path)         — копирование из drop-зоны «Буфер»;
//   ListColumn.HeaderClick() — клик по заголовку колонки;
//   PadButtonDown()         — нажата ли физическая кнопка точпада (для различения
//                             удержания и tap-and-drag);
//   RenameSuggestions(path) — имена для Tab-автодополнения (файловая система снаружи);
//   AgeFor(path)            — подпись возраста файла (файловая система снаружи);
//   Trace(text)             — диагностические строки в лог.
//
// Поведение:
//   * свежие файлы внизу, пустые строки выравнивают колонки;
//   * наведение подсвечивает строку и зовёт Hover;
//   * наведение на поле времени показывает квадратик выбора, клик отмечает файл;
//   * клик — Open; удержание — Reveal; tap-and-drag — TerminalReveal;
//   * перетаскивание отдаёт все выбранные файлы плюс тот, с которого начали;
//     в режиме выделения клик без движения переключает выбор, а движение
//     перетаскивает выбранные файлы (плюс строку, с которой начали);
//     при перетаскивании нескольких файлов показывается стопка строк с их числом;
//   * свайп влево удаляет: красная полоса, затем 5 секунд «Отменить»;
//   * в правом верхнем углу — восстановление последнего удалённого файла.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using System.IO;
using System.Windows.Forms;


[ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDropSource
{
    [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool escapePressed, int keyState);
    [PreserveSig] int GiveFeedback(int effect);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
sealed class RightButtonDropSource : IDropSource
{
    readonly Func<bool> held;
    readonly Func<int, int> feedback;
    int lastEffect;
    public RightButtonDropSource(Func<bool> held, Func<int, int> feedback) { this.held = held; this.feedback = feedback; }
    public int QueryContinueDrag(bool escapePressed, int keyState)
    {
        if (escapePressed) return 0x00040101; // DRAGDROP_S_CANCEL
        if (held == null || !held()) return 0x00040100; // DRAGDROP_S_DROP
        if (feedback != null) feedback(lastEffect);
        return 0; // S_OK, continue
    }
    public int GiveFeedback(int effect)
    {
        lastEffect = effect;
        if (feedback != null) return feedback(effect);
        return 0x00040102; // DRAGDROP_S_USEDEFAULTCURSORS
    }
}

static class OleDragCursors
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string name);
    [DllImport("user32.dll")] static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
    [DllImport("user32.dll")] public static extern IntPtr SetCursor(IntPtr cursor);

    static Cursor Load(int id)
    {
        try
        {
            IntPtr lib = LoadLibrary("ole32.dll");
            if (lib == IntPtr.Zero) return null;
            IntPtr h = LoadCursor(lib, new IntPtr(id));
            return h == IntPtr.Zero ? null : new Cursor(h);
        }
        catch { return null; }
    }

    public static readonly Cursor Copy = Load(6);
    public static readonly Cursor Move = Load(2);
    public static readonly Cursor No = Load(1);
}

sealed class DragZoneOverlay : Form
{
    public Rectangle Wheel; // screen coordinates
    public int Hover = -1;
    public Action<int> DropZone;
    public Action<float> OnAppear;
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    Rectangle finalWheel;
    float appearProgress;
    readonly Font labelFont;
    readonly Timer deleteTimer;
    System.Threading.Timer deletePump;
    DateTime deleteStarted;
    public float DeleteProgress { get; private set; }
    public bool DeleteReady { get { return DeleteProgress >= 1f; } }
    public DragZoneOverlay(Action<int> drop)
    {
        DropZone = drop;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(0, 100, 100);
        AllowDrop = true;
        Bounds = new Rectangle(0, 0, 1, 1);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        labelFont = new Font(SystemFonts.MenuFont.FontFamily, 9.5f, FontStyle.Bold);
        deleteTimer = new Timer();
        deleteTimer.Interval = 30;
        deleteTimer.Tick += DeleteTick;
        deletePump = new System.Threading.Timer(DeletePump, null, System.Threading.Timeout.Infinite, 30);
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x00080000; return cp; }
    }
    Rectangle ClientWheel { get { return new Rectangle(Wheel.Left - Bounds.Left, Wheel.Top - Bounds.Top, Wheel.Width, Wheel.Height); } }
    Rectangle InnerWheel
    {
        get
        {
            Rectangle w = ClientWheel;
            int inset = (int)(w.Width * 0.34f);
            return Rectangle.Inflate(w, -inset, -inset);
        }
    }
    public void ShowWheel(Rectangle wheel, int hover)
    {
        finalWheel = wheel;
        Hover = hover;
        StopDelete();
        Rectangle bounds = wheel;
        bounds.Inflate(6, 6);
        Bounds = bounds;
        appearProgress = 0;
        ApplyWheelFrame(0.94f, 0f, true);
        if (!Visible) Show();
        DateTime start = DateTime.Now;
        const int duration = 300;
        while (true)
        {
            double t = (DateTime.Now - start).TotalMilliseconds / duration;
            if (t > 1) t = 1;
            float eased = (float)(1 - Math.Pow(1 - t, 3));
            ApplyWheelFrame(0.94f + 0.06f * eased, eased, true);
            Update();
            if (t >= 1) break;
            System.Threading.Thread.Sleep(6);
        }
        ApplyWheelFrame(1f, 1f, true);
        Update();
    }
    public void AnimateOut(Action<float> step)
    {
        if (!Visible) return;
        DateTime start = DateTime.Now;
        const int duration = 300;
        while (true)
        {
            if (IsDisposed) return;
            double t = (DateTime.Now - start).TotalMilliseconds / duration;
            if (t > 1) t = 1;
            float eased = (float)(1 - Math.Pow(1 - t, 3));
            ApplyWheelFrame(1f - 0.06f * eased, 1f - eased, false);
            if (step != null) step(1f - eased);
            Update();
            if (t >= 1) break;
            System.Threading.Thread.Sleep(6);
        }
        Hide();
    }

    void ApplyWheelFrame(float scale, float progress, bool notify)
    {
        appearProgress = progress;
        if (notify && OnAppear != null) OnAppear(progress);
        int w = (int)Math.Round(finalWheel.Width * scale);
        int h = (int)Math.Round(finalWheel.Height * scale);
        int cx = finalWheel.Left + finalWheel.Width / 2;
        int cy = finalWheel.Top + finalWheel.Height / 2;
        Wheel = new Rectangle(cx - w / 2, cy - h / 2, w, h);
        Region old = Region;
        using (GraphicsPath p = new GraphicsPath(FillMode.Alternate))
        {
            p.AddEllipse(ClientWheel);
            p.AddEllipse(InnerWheel);
            Region = new Region(p);
        }
        if (old != null) old.Dispose();
        try { SetLayeredWindowAttributes(Handle, 0, (byte)(255 * progress), 2); } catch { }
        Invalidate();
    }
    public void SetHover(int hover)
    {
        if (hover == Hover) return;
        Hover = hover;
        if (hover == 0)
        {
            DeleteProgress = 0;
            deleteStarted = DateTime.Now;
            deleteTimer.Start();
            deletePump.Change(30, 30);
        }
        else StopDelete();
        UpdateDeleteProgress();
        Invalidate();
    }
    public void ResetDelete() { StopDelete(); Invalidate(); }
    void StopDelete() { deleteTimer.Stop(); if (deletePump != null) deletePump.Change(System.Threading.Timeout.Infinite, 30); DeleteProgress = 0; }
    void DeleteTick(object sender, EventArgs e) { UpdateDeleteProgress(); }
    public void UpdateDeleteProgress()
    {
        if (Hover != 0) return;
        float p = (float)((DateTime.Now - deleteStarted).TotalMilliseconds / 1000.0);
        if (p >= 1f) { p = 1f; deleteTimer.Stop(); if (deletePump != null) deletePump.Change(System.Threading.Timeout.Infinite, 30); }
        if (p > DeleteProgress) { DeleteProgress = p; Invalidate(); }
    }
    void DeletePump(object state)
    {
        if (Hover != 0 || !IsHandleCreated) return;
        try { BeginInvoke((Action)UpdateDeleteProgress); } catch { }
    }
    public int ZoneAtScreen(Point screen)
    {
        Point c = PointToClient(screen);
        Rectangle outer = ClientWheel;
        Rectangle inner = InnerWheel;
        int cx = outer.Left + outer.Width / 2;
        int cy = outer.Top + outer.Height / 2;
        int dx = c.X - cx, dy = c.Y - cy;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < inner.Width / 2 || dist > outer.Width / 2) return -1;
        double angle = Math.Atan2(dy, dx) * 180.0 / Math.PI; // 0 = right, -90 = up
        double rel = angle - (-126.0);
        while (rel < 0) rel += 360;
        while (rel >= 360) rel -= 360;
        return (int)(rel / 72.0) % 5;
    }
    public bool InHole(Point screen)
    {
        Point c = PointToClient(screen);
        Rectangle outer = ClientWheel;
        Rectangle inner = InnerWheel;
        int cx = outer.Left + outer.Width / 2;
        int cy = outer.Top + outer.Height / 2;
        int dx = c.X - cx, dy = c.Y - cy;
        return dx * dx + dy * dy <= (inner.Width / 2) * (inner.Width / 2);
    }
    public bool InWheel(Point screen)
    {
        Point c = PointToClient(screen);
        Rectangle outer = ClientWheel;
        int cx = outer.Left + outer.Width / 2;
        int cy = outer.Top + outer.Height / 2;
        int dx = c.X - cx, dy = c.Y - cy;
        return dx * dx + dy * dy <= (outer.Width / 2) * (outer.Width / 2);
    }

    int ZoneAt(Point client)
    {
        return ZoneAtScreen(PointToScreen(client));
    }
    static Color Blend(Color fg, Color bg, float alpha)
    {
        return Color.FromArgb(
            (int)Math.Round(fg.R * alpha + bg.R * (1 - alpha)),
            (int)Math.Round(fg.G * alpha + bg.G * (1 - alpha)),
            (int)Math.Round(fg.B * alpha + bg.B * (1 - alpha)));
    }
    void DrawArcText(Graphics g, string text, double centerAngle, int radius, int cx, int cy, Color color, bool reverse)
    {
        if (string.IsNullOrEmpty(text)) return;
        StringFormat sf = StringFormat.GenericTypographic;
        sf.Alignment = StringAlignment.Center;
        sf.LineAlignment = StringAlignment.Center;
        sf.FormatFlags = StringFormatFlags.NoWrap;
        float total = 0f;
        float[] widths = new float[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            widths[i] = g.MeasureString(text[i].ToString(), labelFont, 1000, sf).Width;
            total += widths[i] + 1.2f;
        }
        double span = total / Math.Max(1, radius);
        double angle = reverse ? centerAngle + span / 2.0 : centerAngle - span / 2.0;
        using (Brush tb = new SolidBrush(color))
        {
            for (int i = 0; i < text.Length; i++)
            {
                double a = angle + (reverse ? -1 : 1) * (widths[i] / 2.0 + 0.6) / Math.Max(1, radius);
                int x = cx + (int)Math.Round(Math.Cos(a) * radius);
                int y = cy + (int)Math.Round(Math.Sin(a) * radius);
                float rot = (float)(a * 180.0 / Math.PI + 90.0);
                rot = ((rot + 180f) % 360f + 360f) % 360f - 180f;
                if (rot > 90f) rot -= 180f;
                if (rot < -90f) rot += 180f;
                GraphicsState st = g.Save();
                g.TranslateTransform(x, y);
                g.RotateTransform(rot);
                g.DrawString(text[i].ToString(), labelFont, tb, 0, 0, sf);
                g.Restore(st);
                angle += (reverse ? -1 : 1) * (widths[i] + 1.2f) / Math.Max(1, radius);
            }
        }
    }

    void DrawSector(Graphics g, int index, bool hover)
    {
        Rectangle outer = ClientWheel;
        Rectangle inner = InnerWheel;
        float start = -126f + index * 72f;
        using (GraphicsPath path = new GraphicsPath())
        {
            path.AddArc(outer, start, 72f);
            path.AddArc(inner, start + 72f, -72f);
            path.CloseFigure();
            Color borderColor = index == 0 ? Color.FromArgb(196, 38, 38) : DualListPalette.Accent;
            Color fill = hover ? DualListPalette.Accent : Blend(DualListPalette.Accent, Color.FromArgb(232, 232, 232), 42f / 255f);
            Color fg = hover ? Color.White : DualListPalette.Accent;
            using (Brush b = new SolidBrush(fill)) g.FillPath(b, path);
            if (index == 0 && hover && DeleteProgress > 0f)
            {
                float innerR = inner.Width / 2f;
                float outerR = outer.Width / 2f;
                float r = innerR + (outerR - innerR) * Math.Min(1f, DeleteProgress);
                int rcx = outer.Left + outer.Width / 2;
                int rcy = outer.Top + outer.Height / 2;
                RectangleF redOuter = new RectangleF(rcx - r, rcy - r, r * 2, r * 2);
                RectangleF redInner = new RectangleF(rcx - innerR, rcy - innerR, innerR * 2, innerR * 2);
                using (GraphicsPath red = new GraphicsPath())
                {
                    red.AddArc(redOuter, start, 72f);
                    red.AddArc(redInner, start + 72f, -72f);
                    red.CloseFigure();
                    using (Brush rb = new SolidBrush(Color.FromArgb(196, 38, 38))) g.FillPath(rb, red);
                }
            }
            using (Pen p = new Pen(borderColor, hover ? 2f : 1.4f)) g.DrawPath(p, path);
        }
        double mid = (-126.0 + index * 72.0 + 36.0) * Math.PI / 180.0;
        int cx = outer.Left + outer.Width / 2;
        int cy = outer.Top + outer.Height / 2;
        int mr = (outer.Width / 2 + inner.Width / 2) / 2;
        int mx = cx + (int)(Math.Cos(mid) * mr);
        int my = cy + (int)(Math.Sin(mid) * mr);
        float local = Math.Max(0f, Math.Min(1f, (appearProgress - index * 0.04f) / 0.70f));
        Color icon = Color.FromArgb((int)(255 * local), hover ? Color.White : DualListPalette.Accent);
        Rectangle ia = new Rectangle(mx - 28, my - 28, 56, 56);
        DualListUi.DualListControl.DrawDropIcon(g, index, ia, icon);

        string label = index == 0 ? "Удалить" : index == 1 ? "Имя" : index == 2 ? "Терминал" : index == 3 ? "Папка" : "Буфер";
        int labelRadius = outer.Width / 2 - 20;
        DrawArcText(g, label, mid, labelRadius, cx, cy, icon, Math.Sin(mid) > 0);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i = 0; i < 5; i++) DrawSector(e.Graphics, i, i == Hover);
        Rectangle outer = ClientWheel;
        Rectangle inner = InnerWheel;
        using (Pen p = new Pen(DualListPalette.Accent, 2f)) e.Graphics.DrawEllipse(p, outer);
        using (Pen p = new Pen(DualListPalette.Accent, 1.6f)) e.Graphics.DrawEllipse(p, inner);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && deletePump != null) deletePump.Dispose();
        if (disposing && deleteTimer != null) deleteTimer.Dispose();
        if (disposing && labelFont != null) labelFont.Dispose();
        base.Dispose(disposing);
    }
    protected override void OnDragEnter(DragEventArgs e) { base.OnDragEnter(e); e.Effect = DragDropEffects.Copy; }
    protected override void OnDragOver(DragEventArgs e)
    {
        int zone = ZoneAt(PointToClient(new Point(e.X, e.Y)));
        SetHover(zone);
        if (zone == 0) UpdateDeleteProgress();
        e.Effect = zone >= 0 ? DragDropEffects.Copy : DragDropEffects.None;
    }
    protected override void OnDragLeave(EventArgs e) { SetHover(-1); ResetDelete(); base.OnDragLeave(e); }
    protected override void OnDragDrop(DragEventArgs e)
    {
        int zone = ZoneAt(PointToClient(new Point(e.X, e.Y)));
        if (zone == 0) UpdateDeleteProgress();
        bool ready = zone != 0 || DeleteReady;
        ResetDelete();
        e.Effect = zone >= 0 && ready ? DragDropEffects.Copy : DragDropEffects.None;
        if (zone >= 0 && ready && DropZone != null) DropZone(zone);
    }
}


/// <summary>Стопка строк, которые сейчас перетаскиваются: имена файлов и их количество.</summary>
sealed class DragStackOverlay : Form
{
    const int MaxCards = 4;
    const double FullOpacity = 0.97;
    readonly System.Windows.Forms.Timer animTimer;
    readonly Font titleFont;
    readonly Font rowFont;
    readonly string[] files;
    readonly int visible;
    readonly int cardW, cardH, stepX, stepY, pad, headerH;
    readonly float radius;
    float fan;
    DateTime started;
    Point pos;
    bool closing;

    public DragStackOverlay(string[] files, Point sourceScreen)
    {
        this.files = files ?? new string[0];
        visible = Math.Max(0, Math.Min(this.files.Length, MaxCards));
        rowFont = new Font(SystemFonts.MenuFont.FontFamily, SystemFonts.MenuFont.SizeInPoints, FontStyle.Regular);
        titleFont = new Font(SystemFonts.MenuFont, FontStyle.Bold);
        cardH = rowFont.Height + 14;
        cardW = Math.Max(220, Math.Min(360, rowFont.Height * 11));
        stepX = Math.Max(6, rowFont.Height / 3);
        stepY = Math.Max(4, rowFont.Height / 4);
        pad = Math.Max(7, rowFont.Height / 4);
        headerH = titleFont.Height + 4;
        Width = cardW + Math.Max(0, visible - 1) * stepX + pad * 2;
        Height = headerH + cardH + Math.Max(0, visible - 1) * stepY + pad * 2;
        radius = Math.Max(14f, rowFont.Height * 0.6f);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(40, 40, 40);
        AllowDrop = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        using (GraphicsPath rp = Rounded.Rect(0, 0, Width, Height, radius))
            Region = new Region(rp);
        pos = TargetFor(sourceScreen);
        Location = pos;
        Opacity = 0;
        Show();
        animTimer = new System.Windows.Forms.Timer();
        animTimer.Interval = 16;
        animTimer.Tick += delegate { Tick(); };
        started = DateTime.Now;
        animTimer.Start();
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x00000020;   // WS_EX_TRANSPARENT: не мешает Drag&Drop под курсором
            cp.ExStyle |= 0x00080000;   // WS_EX_LAYERED
            cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE
            cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    void Tick()
    {
        if (closing) return;
        double ms = (DateTime.Now - started).TotalMilliseconds;
        float appear = (float)Math.Min(1.0, ms / 180.0);
        appear = 1f - (float)Math.Pow(1 - appear, 3);
        fan = appear;
        try { Opacity = FullOpacity * Math.Min(1.0, ms / 140.0); } catch { }
        Point target = TargetFor(Cursor.Position);
        pos = new Point(
            (int)Math.Round(pos.X + (target.X - pos.X) * 0.35),
            (int)Math.Round(pos.Y + (target.Y - pos.Y) * 0.35));
        Location = pos;
        Invalidate();
    }

    /// <summary>Плашка под курсором и его значком перетаскивания: ниже и правее, в пределах экрана.</summary>
    Point TargetFor(Point cursor)
    {
        Rectangle area = Screen.FromPoint(cursor).WorkingArea;
        Size cs = SystemInformation.CursorSize;
        int tx = cursor.X + Math.Max(20, cs.Width);
        int ty = cursor.Y + Math.Max(28, cs.Height + 4);
        if (tx + Width > area.Right) tx = area.Right - Width;
        if (ty + Height > area.Bottom) ty = area.Bottom - Height;
        if (tx < area.Left) tx = area.Left;
        if (ty < area.Top) ty = area.Top;
        return new Point(tx, ty);
    }

    public void CloseStack()
    {
        if (closing) return;
        closing = true;
        try { animTimer.Stop(); } catch { }
        DateTime t0 = DateTime.Now;
        while (!IsDisposed)
        {
            double t = (DateTime.Now - t0).TotalMilliseconds / 140.0;
            if (t >= 1) break;
            try { Opacity = FullOpacity * (1 - t); } catch { }
            Update();
            System.Threading.Thread.Sleep(6);
        }
        try { Hide(); } catch { }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (GraphicsPath panel = Rounded.Rect(0.5f, 0.5f, Width - 1, Height - 1, radius))
        using (SolidBrush fill = new SolidBrush(Color.FromArgb(40, 40, 40)))
            g.FillPath(fill, panel);
        using (GraphicsPath border = Rounded.Rect(1.5f, 1.5f, Width - 3, Height - 3, radius))
        using (Pen pen = new Pen(Color.FromArgb(190, DualListPalette.Accent), 2f))
            g.DrawPath(pen, border);
        string header = files.Length + " " + FileWord(files.Length);
        TextRenderer.DrawText(g, header, titleFont, new Rectangle(pad, pad, Width - pad * 2, headerH + 2), Color.White,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        for (int i = visible - 1; i >= 0; i--)
        {
            int dx = pad + (int)Math.Round(i * stepX * fan);
            int dy = pad + headerH + (int)Math.Round(i * stepY * fan);
            DrawCard(g, i, new Rectangle(dx, dy, cardW, cardH));
        }
    }

    void DrawCard(Graphics g, int index, Rectangle r)
    {
        float rad = Math.Max(6f, rowFont.Height * 0.3f);
        using (GraphicsPath cardPath = Rounded.Rect(r.X, r.Y, r.Width, r.Height, rad))
        {
            using (SolidBrush fill = new SolidBrush(index == 0 ? Color.FromArgb(252, 251, 251) : Color.FromArgb(230, 228, 228)))
                g.FillPath(fill, cardPath);
            using (Pen pen = new Pen(Color.FromArgb(200, 200, 200), 1.4f)) g.DrawPath(pen, cardPath);
        }
        int barW = Math.Max(3, rowFont.Height / 7);
        using (GraphicsPath bar = Rounded.Rect(r.Left + barW, r.Top + 8, barW, Math.Max(2, r.Height - 16), barW / 2f))
        using (SolidBrush accent = new SolidBrush(DualListPalette.Accent))
            g.FillPath(accent, bar);
        string name = System.IO.Path.GetFileName(files[index]);
        if (string.IsNullOrEmpty(name)) name = files[index];
        Rectangle text = new Rectangle(r.Left + barW * 2 + 12, r.Top, r.Width - barW * 2 - 22, r.Height);
        TextRenderer.DrawText(g, name, rowFont, text, DualListPalette.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    static string FileWord(int n)
    {
        int a = Math.Abs(n) % 100;
        if (a >= 11 && a <= 19) return "файлов";
        switch (Math.Abs(n) % 10)
        {
            case 1: return "файл";
            case 2:
            case 3:
            case 4: return "файла";
            default: return "файлов";
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (animTimer != null) animTimer.Dispose();
            if (rowFont != null) rowFont.Dispose();
            if (titleFont != null) titleFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
sealed class WindowBlurOverlay : Form
{
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    readonly Bitmap image;
    System.Threading.Timer fade;
    DateTime fadeStarted;
    byte currentAlpha;
    bool fadingOut;
    public WindowBlurOverlay(Bitmap image, Rectangle bounds)
    {
        this.image = image;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Bounds = bounds;
        BackColor = Color.FromArgb(232, 232, 232);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x00000020 | 0x00080000 | 0x00000080; return cp; }
    }
    public void DisableShadow()
    {
        try { int v = 1; DwmSetWindowAttribute(Handle, 2, ref v, 4); } catch { }
    }
    public void SetAlpha(byte alpha)
    {
        currentAlpha = alpha;
        try { SetLayeredWindowAttributes(Handle, 0, alpha, 2); } catch { }
    }
    public void PrepareFade()
    {
        CreateControl();
        DisableShadow();
        currentAlpha = 255;
        try { SetLayeredWindowAttributes(Handle, 0, 255, 2); } catch { }
    }
    public void BeginFade()
    {
        fadeStarted = DateTime.Now;
        currentAlpha = 0;
        try { SetLayeredWindowAttributes(Handle, 0, 0, 2); } catch { }
        if (fade != null) fade.Dispose();
        fade = new System.Threading.Timer(delegate
        {
            if (!IsHandleCreated) return;
            double t = (DateTime.Now - fadeStarted).TotalMilliseconds / 300.0;
            if (t > 1) t = 1;
            byte a = (byte)(255 * t);
            currentAlpha = a;
            try { SetLayeredWindowAttributes(Handle, 0, a, 2); } catch { }
            if (t >= 1 && fade != null) fade.Change(System.Threading.Timeout.Infinite, 15);
        }, null, 15, 15);
    }
    public void FadeOut()
    {
        if (fadingOut) return;
        fadingOut = true;
        if (fade != null) fade.Dispose();
        DateTime start = DateTime.Now;
        byte from = currentAlpha;
        fade = new System.Threading.Timer(delegate
        {
            if (!IsHandleCreated) return;
            double t = (DateTime.Now - start).TotalMilliseconds / 300.0;
            if (t > 1) t = 1;
            byte a = (byte)(from * (1.0 - t));
            try { SetLayeredWindowAttributes(Handle, 0, a, 2); } catch { }
            if (t >= 1)
            {
                if (fade != null) fade.Change(System.Threading.Timeout.Infinite, 15);
                try { BeginInvoke((Action)(delegate { Hide(); Dispose(); })); } catch { }
            }
        }, null, 15, 15);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImage(image, ClientRectangle);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (fade != null) fade.Dispose();
            image.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class InlineRenameBox : Control
{
    public event Action CommitRequested;
    public event Action CancelRequested;
    public event Action PointerMoved;
    public int TextOffset = 50;
    public int IconIndex;
    public bool ReadOnly;
    public bool ForceCaretVisible;
    bool suppressDecorations;
    public bool SuppressDecorations
    {
        get { return suppressDecorations; }
        set
        {
            if (suppressDecorations == value) return;
            suppressDecorations = value;
            if (value) { if (blink != null) blink.Stop(); }
            else if (Focused && blink != null) blink.Start();
            Invalidate();
        }
    }
    public Color CaretColor = Color.White;
    public int CaretIndex { get { return caret; } }
    public int AnchorIndex { get { return anchor; } }
    int caret;
    int anchor;
    Timer blink;
    DateTime pencilStart = DateTime.Now;
    sealed class EditSnapshot
    {
        public string Text;
        public int Caret;
        public int Anchor;
    }
    readonly List<EditSnapshot> undo = new List<EditSnapshot>();
    readonly List<EditSnapshot> redo = new List<EditSnapshot>();
    readonly List<string> suggestions = new List<string>();
    int suggestionIndex = -1;
    string suggestionPrefix;
    bool applyingSuggestion;

    public InlineRenameBox()
    {
        TabStop = true;
        SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Font = SystemFonts.MenuFont;
        BackColor = Color.FromArgb(124, 58, 237);
        ForeColor = Color.White;
        Cursor = Cursors.IBeam;
    }

    public int TextLength { get { return Text.Length; } }
    protected override bool IsInputKey(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        if (key == Keys.Left || key == Keys.Right || key == Keys.Home || key == Keys.End || key == Keys.Delete || key == Keys.Tab)
            return true;
        return base.IsInputKey(keyData);
    }
    public int SelectionStart
    {
        get { return Math.Min(caret, anchor); }
        set { caret = Math.Max(0, Math.Min(Text.Length, value)); anchor = caret; Invalidate(); }
    }
    public int SelectionLength
    {
        get { return Math.Abs(caret - anchor); }
        set { anchor = Math.Min(caret, Math.Max(0, Math.Min(Text.Length, caret + value))); Invalidate(); }
    }
    public void SelectAll() { anchor = 0; caret = Text.Length; Invalidate(); }
    public void SetSelection(int start, int length)
    {
        start = Math.Max(0, Math.Min(Text.Length, start));
        int end = Math.Max(start, Math.Min(Text.Length, start + length));
        anchor = start;
        caret = end;
        Invalidate();
    }
    public void SetCaret(int index) { caret = anchor = Math.Max(0, Math.Min(Text.Length, index)); Invalidate(); }
    public void MoveSubword(int direction, bool extend)
    {
        int pos = extend ? caret : (SelectionLength > 0 ? (direction < 0 ? SelectionStart : SelectionStart + SelectionLength) : caret);
        caret = direction < 0 ? PrevSubword(pos) : NextSubword(pos);
        if (!extend) anchor = caret;
        Invalidate();
    }
    public int UndoCount { get { return undo.Count; } }
    public int RedoCount { get { return redo.Count; } }
    public void ResetUndo() { undo.Clear(); redo.Clear(); ResetSuggestion(); }
    public void SetSuggestions(List<string> names)
    {
        suggestions.Clear();
        if (names != null)
        {
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;
                bool exists = false;
                foreach (string old in suggestions) if (string.Equals(old, name, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
                if (!exists) suggestions.Add(name);
            }
            suggestions.Sort(StringComparer.OrdinalIgnoreCase);
        }
        ResetSuggestion();
    }
    public void CycleSuggestion(bool backwards) { ApplySuggestion(backwards); }
    void ResetSuggestion() { suggestionIndex = -1; suggestionPrefix = null; }
    void ApplySuggestion(bool backwards)
    {
        if (suggestions.Count == 0) return;
        string prefix = suggestionPrefix ?? Text;
        List<string> matches = new List<string>();
        foreach (string name in suggestions)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) matches.Add(name);
        if (matches.Count == 0) { ResetSuggestion(); return; }
        int next = suggestionIndex < 0 ? (backwards ? matches.Count - 1 : 0) : (suggestionIndex + (backwards ? -1 : 1) + matches.Count) % matches.Count;
        string candidate = matches[next];
        applyingSuggestion = true;
        Replace(0, Text.Length, candidate);
        applyingSuggestion = false;
        suggestionPrefix = prefix;
        suggestionIndex = next;
        Invalidate();
    }
    public void DeleteSelection() { if (SelectionLength > 0) Replace(SelectionStart, SelectionLength, ""); }
    public void DeleteWordLeft() { int from = PrevSubword(caret); if (caret > from) Replace(from, caret - from, ""); }
    public void Undo()
    {
        if (undo.Count == 0) return;
        redo.Add(TakeSnapshot());
        EditSnapshot s = undo[undo.Count - 1];
        undo.RemoveAt(undo.Count - 1);
        Restore(s);
    }
    public void Redo()
    {
        if (redo.Count == 0) return;
        undo.Add(TakeSnapshot());
        EditSnapshot s = redo[redo.Count - 1];
        redo.RemoveAt(redo.Count - 1);
        Restore(s);
    }
    EditSnapshot TakeSnapshot() { return new EditSnapshot { Text = Text, Caret = caret, Anchor = anchor }; }
    void Restore(EditSnapshot s)
    {
        ResetSuggestion();
        Text = s.Text;
        caret = Math.Max(0, Math.Min(Text.Length, s.Caret));
        anchor = Math.Max(0, Math.Min(Text.Length, s.Anchor));
        Invalidate();
    }
    public override string Text
    {
        get { return base.Text; }
        set { base.Text = value ?? ""; caret = Math.Min(caret, Text.Length); anchor = Math.Min(anchor, Text.Length); Invalidate(); }
    }

    protected override void OnTextChanged(EventArgs e)
    {
        if (caret > Text.Length) caret = Text.Length;
        if (anchor > Text.Length) anchor = Text.Length;
        Invalidate();
        base.OnTextChanged(e);
    }
    protected override void OnVisibleChanged(EventArgs e)
    {
        if (Visible) pencilStart = DateTime.Now;
        base.OnVisibleChanged(e);
    }
    protected override void OnGotFocus(EventArgs e)
    {
        if (blink == null)
        {
            blink = new Timer();
            blink.Interval = 30;
            blink.Tick += delegate { Invalidate(); };
        }
        if (!suppressDecorations) blink.Start();
        Invalidate();
        base.OnGotFocus(e);
    }
    protected override void OnLostFocus(EventArgs e)
    {
        if (blink != null) blink.Stop();
        Invalidate();
        base.OnLostFocus(e);
    }
    protected override void OnMouseEnter(EventArgs e)
    {
        if (PointerMoved != null) PointerMoved();
        base.OnMouseEnter(e);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (PointerMoved != null) PointerMoved();
        Cursor = Cursors.IBeam;
        if (Capture && (e.Button & MouseButtons.Left) != 0)
        {
            caret = IndexFromX(e.X);
            Invalidate();
        }
        base.OnMouseMove(e);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        caret = anchor = IndexFromX(e.X);
        Capture = true;
        Invalidate();
        base.OnMouseDown(e);
    }
    protected override void OnMouseUp(MouseEventArgs e) { Capture = false; base.OnMouseUp(e); }
    protected override void OnDoubleClick(EventArgs e) { SelectAll(); base.OnDoubleClick(e); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (ReadOnly) { base.OnKeyDown(e); return; }
        if (e.KeyCode == Keys.Tab) { ApplySuggestion(e.Shift); e.SuppressKeyPress = true; return; }
        int start = SelectionStart, len = SelectionLength;
        if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; if (CommitRequested != null) CommitRequested(); return; }
        if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; if (CancelRequested != null) CancelRequested(); return; }
        if (e.Control && e.KeyCode == Keys.Z) { Undo(); e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.Y) { Redo(); e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.A) { SelectAll(); e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.C) { if (len > 0) try { Clipboard.SetText(Text.Substring(start, len)); } catch { } e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.X) { if (len > 0) { try { Clipboard.SetText(Text.Substring(start, len)); } catch { } Replace(start, len, ""); } e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.V) { try { Replace(start, len, Clipboard.GetText()); } catch { } e.SuppressKeyPress = true; return; }
        if (e.Control && e.KeyCode == Keys.Back)
        {
            int from = len > 0 ? start : PrevSubword(caret);
            Replace(from, len > 0 ? len : caret - from, "");
            e.SuppressKeyPress = true; return;
        }
        if (e.Control && e.KeyCode == Keys.Delete)
        {
            int to = len > 0 ? start + len : NextSubword(caret);
            Replace(start, len > 0 ? len : to - caret, "");
            e.SuppressKeyPress = true; return;
        }
        if (e.KeyCode == Keys.Back)
        {
            if (len > 0) Replace(start, len, "");
            else if (caret > 0) { Replace(caret - 1, 1, ""); }
            e.SuppressKeyPress = true; return;
        }
        if (e.KeyCode == Keys.Delete)
        {
            if (len > 0) Replace(start, len, "");
            else if (caret < Text.Length) Replace(caret, 1, "");
            e.SuppressKeyPress = true; return;
        }
        if (e.Control && e.KeyCode == Keys.Left)
        {
            int pos = e.Shift ? caret : (SelectionLength > 0 ? SelectionStart : caret);
            caret = PrevSubword(pos);
            if (!e.Shift) anchor = caret;
            Invalidate(); e.SuppressKeyPress = true; return;
        }
        if (e.Control && e.KeyCode == Keys.Right)
        {
            int pos = e.Shift ? caret : SelectionStart + SelectionLength;
            caret = NextSubword(pos);
            if (!e.Shift) anchor = caret;
            Invalidate(); e.SuppressKeyPress = true; return;
        }
        if (e.KeyCode == Keys.Left)
        {
            int pos = e.Shift ? caret : SelectionStart;
            caret = Math.Max(0, pos - 1);
            if (!e.Shift) anchor = caret;
            Invalidate(); e.SuppressKeyPress = true; return;
        }
        if (e.KeyCode == Keys.Right)
        {
            int pos = e.Shift ? caret : SelectionStart + SelectionLength;
            caret = Math.Min(Text.Length, pos + 1);
            if (!e.Shift) anchor = caret;
            Invalidate(); e.SuppressKeyPress = true; return;
        }
        if (e.KeyCode == Keys.Home) { caret = 0; if (!e.Shift) anchor = 0; Invalidate(); e.SuppressKeyPress = true; return; }
        if (e.KeyCode == Keys.End) { caret = Text.Length; if (!e.Shift) anchor = caret; Invalidate(); e.SuppressKeyPress = true; return; }
        base.OnKeyDown(e);
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        if (!ReadOnly && !char.IsControl(e.KeyChar)) { Replace(SelectionStart, SelectionLength, e.KeyChar.ToString()); e.Handled = true; }
        base.OnKeyPress(e);
    }

    static bool Separator(char c) { return !char.IsLetterOrDigit(c) && c != '.'; }
    static bool BoundaryAt(string s, int i)
    {
        if (i <= 0 || i >= s.Length) return false;
        char a = s[i - 1], b = s[i];
        if (Separator(a) || Separator(b)) return true;
        if (char.IsLower(a) && char.IsUpper(b)) return true;
        if (char.IsUpper(a) && char.IsUpper(b) && i + 1 < s.Length && char.IsLower(s[i + 1])) return true;
        return false;
    }
    int PrevSubword(int pos)
    {
        string s = Text;
        if (pos > s.Length) pos = s.Length;
        while (pos > 0 && Separator(s[pos - 1])) pos--;
        if (pos == 0) return 0;
        pos--;
        while (pos > 0)
        {
            if (Separator(s[pos - 1]) || BoundaryAt(s, pos)) break;
            pos--;
        }
        return pos;
    }
    int NextSubword(int pos)
    {
        string s = Text;
        if (pos < 0) pos = 0;
        if (pos >= s.Length) return s.Length;
        pos++;
        while (pos < s.Length && !Separator(s[pos - 1]) && !BoundaryAt(s, pos)) pos++;
        while (pos < s.Length && Separator(s[pos])) pos++;
        return pos;
    }

    void Replace(int start, int length, string value)
    {
        string t = Text;
        if (start < 0) start = 0;
        if (length < 0) length = 0;
        if (start + length > t.Length) length = t.Length - start;
        string insert = value ?? "";
        string next = t.Remove(start, length).Insert(start, insert);
        if (next == t) return;
        if (!applyingSuggestion) ResetSuggestion();
        if (undo.Count >= 100) undo.RemoveAt(0);
        undo.Add(TakeSnapshot());
        redo.Clear();
        Text = next;
        caret = start + insert.Length;
        anchor = caret;
        Invalidate();
    }

    int Measure(string value)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        using (Graphics g = CreateGraphics())
        using (StringFormat sf = StringFormat.GenericTypographic)
            return (int)Math.Ceiling(g.MeasureString(value, Font, int.MaxValue, sf).Width);
    }
    int IndexFromX(int x)
    {
        int target = x - TextOffset;
        if (target <= 0) return 0;
        for (int i = 0; i <= Text.Length; i++)
            if (Measure(Text.Substring(0, i)) >= target) return i;
        return Text.Length;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using (Brush b = new SolidBrush(BackColor)) e.Graphics.FillRectangle(b, ClientRectangle);
        int baseSize = Math.Min(36, Math.Min(Width - 12, Height - 8));
        double blinkMs = (DateTime.Now - pencilStart).TotalMilliseconds;
        double blinkPhase = blinkMs % 900.0;
        bool caretOn = blinkPhase < 450.0;
        float pulse = caretOn ? (float)(1f + 0.22f * Math.Sin(Math.PI * (blinkPhase / 450.0))) : 1f;
        int size = Math.Max(8, (int)(baseSize * pulse));
        RenameIcon.Draw(e.Graphics, IconIndex,
            new Rectangle(8 + (baseSize - size) / 2, (Height - size) / 2, size, size), Color.White);

        int start = SelectionStart, len = SelectionLength;
        int textX = TextOffset;
        if (len > 0 && !SuppressDecorations)
        {
            int x1 = textX + Measure(Text.Substring(0, start));
            int x2 = x1 + Measure(Text.Substring(start, len));
            using (Brush sb = new SolidBrush(Color.FromArgb(80, 255, 255, 255)))
                e.Graphics.FillRectangle(sb, x1, Math.Max(0, (Height - Font.Height) / 2), Math.Max(1, x2 - x1), Font.Height);
        }
        int textY = Math.Max(0, (Height - Font.Height) / 2);
        using (StringFormat sf = StringFormat.GenericTypographic)
        {
            sf.Alignment = StringAlignment.Near;
            sf.LineAlignment = StringAlignment.Near;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            sf.FormatFlags = StringFormatFlags.NoWrap;
            using (Brush tb = new SolidBrush(ForeColor))
                e.Graphics.DrawString(Text, Font, tb,
                    new RectangleF(textX, textY, Math.Max(1, Width - textX - 6), Font.Height + 2), sf);
        }

        if (!SuppressDecorations && (Focused || ForceCaretVisible) && !ReadOnly && (ForceCaretVisible || caretOn))
        {
            int cx = textX + Measure(Text.Substring(0, caret));
            cx = Math.Max(textX, Math.Min(cx, Width - 1));
            using (Brush cb = new SolidBrush(CaretColor))
                e.Graphics.FillRectangle(cb, cx, Math.Max(0, (Height - Font.Height) / 2), 5, Font.Height);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (blink != null) { blink.Stop(); blink.Dispose(); }
        base.Dispose(disposing);
    }
}

sealed class CancelRevealOverlay : Control
{
    readonly Bitmap image;
    Region region;
    public CancelRevealOverlay(Bitmap image)
    {
        this.image = image;
        TabStop = false;
        Enabled = false;
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Visible = false;
    }
    public void Reveal(int width)
    {
        width = Math.Max(0, Math.Min(Width, width));
        if (width <= 0) { Visible = false; return; }
        Region old = region;
        region = new Region(new Rectangle(Width - width, 0, width, Height));
        Region = region;
        if (old != null) old.Dispose();
        Visible = true;
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (image != null) e.Graphics.DrawImageUnscaled(image, 0, 0);
    }
}

sealed class RowPulseOverlay : Control
{
    readonly Bitmap image;
    readonly string name;
    readonly int nameX;
    readonly Font font;
    readonly Color accent;
    readonly Timer timer;
    readonly DateTime started;
    readonly int duration;
    public event Action Finished;

    public RowPulseOverlay(Bitmap image, string name, int nameX, Font font, Color accent)
    {
        this.image = image;
        this.name = name ?? "";
        this.nameX = Math.Max(0, nameX);
        this.font = font;
        this.accent = accent;
        duration = 300 + Math.Min(30, this.name.Length) * 12;
        TabStop = false;
        Enabled = false;
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        started = DateTime.Now;
        timer = new Timer();
        timer.Interval = 15;
        timer.Tick += delegate
        {
            if ((DateTime.Now - started).TotalMilliseconds >= duration)
            {
                timer.Stop();
                if (Finished != null) Finished();
                return;
            }
            Invalidate();
        };
        timer.Start();
    }

    int CharWidth(int start, int end)
    {
        if (end <= start) return 0;
        string prefix = name.Substring(0, Math.Min(name.Length, end));
        int total = TextRenderer.MeasureText(prefix, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding).Width;
        return total;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (image == null) return;
        double elapsed = (DateTime.Now - started).TotalMilliseconds;
        e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        e.Graphics.DrawImageUnscaled(image, 0, 0);

        // Дата/время слева — один общий блок.
        float leftT = (float)Math.Min(1.0, elapsed / 300.0);
        float leftScale = 1f + 0.33f * (float)Math.Sin(Math.PI * leftT);
        int lw = Math.Max(1, (int)Math.Round(nameX * leftScale));
        int lh = Math.Max(1, (int)Math.Round(Height * leftScale));
        GraphicsState leftState = e.Graphics.Save();
        e.Graphics.SetClip(new Rectangle(0, 0, nameX, Height));
        e.Graphics.DrawImage(image, new Rectangle((nameX - lw) / 2, (Height - lh) / 2, lw, lh),
            new Rectangle(0, 0, nameX, Height), GraphicsUnit.Pixel);
        e.Graphics.Restore(leftState);

        // Имя: заливаем акцентом и рисуем каждую букву отдельным куском.
        using (var bg = new SolidBrush(accent)) e.Graphics.FillRectangle(bg, nameX, 0, Width - nameX, Height);
        int previous = 0;
        for (int i = 0; i < name.Length; i++)
        {
            int next = CharWidth(0, i + 1);
            int x0 = nameX + previous;
            int w = Math.Max(1, next - previous);
            if (x0 >= Width) break;
            float local = (float)Math.Min(1.0, Math.Max(0.0, (elapsed - i * 12.0) / 300.0));
            float scale = 1f + 0.33f * (float)Math.Sin(Math.PI * local);
            int sw = Math.Max(1, (int)Math.Round(w * scale));
            int sh = Math.Max(1, (int)Math.Round(Height * scale));
            int dx = x0 - (sw - w) / 2;
            int dy = (Height - sh) / 2;
            e.Graphics.DrawImage(image, new Rectangle(dx, dy, sw, sh),
                new Rectangle(x0, 0, w, Height), GraphicsUnit.Pixel);
            previous = next;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (timer != null) { timer.Stop(); timer.Dispose(); }
        if (image != null) { image.Dispose(); }
        base.Dispose(disposing);
    }
}

sealed class AccentCaret : Form
{
    public AccentCaret()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = DualListPalette.Accent;
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x00000020 | 0x08000000 | 0x00000080; return cp; }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        using (Brush b = new SolidBrush(BackColor)) e.Graphics.FillRectangle(b, ClientRectangle);
    }
}

/// <summary>Скруглённый прямоугольник: рамка окна и скругление углов превью.</summary>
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

static class DualListPalette
{
    public static Color Accent = Color.FromArgb(14, 143, 147);
    public static Color AccentSoft = Color.FromArgb(215, 244, 244);
    public static Color Surface = SystemColors.Menu;
    public static Color Text = SystemColors.MenuText;
    public static Color Muted = SystemColors.GrayText;
    public static Color Header = Color.FromArgb(232, 232, 232);
    public static Color HeaderLine = Color.FromArgb(210, 210, 210);
    public static Color Separator = Color.FromArgb(190, 190, 190);
    public static Color RowAlt = Color.FromArgb(247, 247, 247);
    public static Color NumCell = Color.FromArgb(238, 238, 238);
    public static Color EditRow = Color.FromArgb(246, 247, 249);
}

namespace DualListUi
{
    /// <summary>Одна колонка: файлы, подпись, папка и действие по клику на заголовок.</summary>
    public sealed class ListColumn
    {
        public List<string> Files = new List<string>();
        public string Header = "";
        public string Folder = "";
        public Action HeaderClick;
    }

    /// <summary>Две колонки последних файлов: возраст, превью, мультивыбор, корзина.</summary>
    sealed class DualListControl : Control
    {
        // --- Данные ---


        /// <summary>Колонки слева направо; число колонок произвольное.</summary>
        public List<ListColumn> Columns = new List<ListColumn>();

        int ColumnCount { get { return Columns.Count; } }

        /// <summary>Левая граница колонки на экране.</summary>
        int RowX(int column) { return column * (colW + Gap); }

        List<string> FilesAt(int column)
        {
            return column >= 0 && column < Columns.Count ? Columns[column].Files : new List<string>();
        }

        int ColumnOf(string path)
        {
            for (int i = 0; i < Columns.Count; i++) if (Columns[i].Files.Contains(path)) return i;
            return -1;
        }

        /// <summary>Строк в каждой колонке; недостающие строки рисуются пустыми.</summary>
        public int RowCount = 10;

        /// <summary>Выбранные файлы (галочки в поле времени).</summary>
        public readonly HashSet<string> Selected = new HashSet<string>();

        /// <summary>True while a two-finger swipe owns the row state.</summary>
        public bool DragActive { get { return dragging; } }

        /// <summary>Удержание строки открывает режим выбора (true) или Reveal (false).</summary>
        public bool HoldEntersSelection = true;

        public bool SwipeActive
        {
            get { return swipeIndex >= 0 || Math.Abs(swipeOffset) > 0.5f || pendingDeletePath != null; }
        }

        // --- Обработчики ---

        /// <summary>Наведение на строку; null — курсор ушёл со строк.</summary>
        public Action<string> Hover;

        /// <summary>Текст ошибки для строки; null — ошибки нет.</summary>
        public Func<string, string> ErrorFor;

        /// <summary>Бейдж версий строки («v7 · ещё 6»); null — у модели одна версия.</summary>
        public Func<string, string> BadgeFor;

        /// <summary>Клик по бейджу (или клавиша V): страница со всеми версиями модели.</summary>
        public Action<string> BadgeClick;

        /// <summary>Разовая подсказка под списком; пустая строка — без неё.</summary>
        public string HintText = "";

        /// <summary>Красная полоса внизу окна (запись экрана); пустая строка — без неё.</summary>
        public string FooterText = "";

        /// <summary>Клик по красной полосе внизу.</summary>
        public Action FooterClick;
        bool footerHover;

        public void SetFooter(string text, Action click)
        {
            FooterText = text ?? "";
            FooterClick = click;
            footerHover = false;
            Invalidate();
        }


        /// <summary>Клик по файлу; второй аргумент — true для левой колонки.</summary>
        public Action<string, int> Open;

        /// <summary>Удержание на файле.</summary>
        public Action<string> Copy;

        /// <summary>Клик по корзине справа у файла.</summary>
        public Action<string> Delete;

        /// <summary>Свайп-удаление (может быть тестовым, без удаления).</summary>
        public Action<string> SwipeDelete;

        /// <summary>Свайп-копирование: без дополнительного уведомления (сообщение уже на строке).</summary>
        public Action<string> SwipeCopy;

        /// <summary>Current HID touch count query.</summary>
        /// <summary>Переименовать файл: путь и новое имя без расширения.</summary>
        public Action<string, string> Rename;

        /// <summary>Клик по корзине в заголовке: удалить все выбранные файлы колонки (true — левая).</summary>
        public Action DeleteSelected;

        /// <summary>Долгое нажатие на строке: открыть Проводник с выделением файла.</summary>
        public Action<string> Reveal;

        /// <summary>Тап + быстрый второй тап с удержанием: терминал в папке и имя в буфер.</summary>
        public Action<string> TerminalReveal;

        /// <summary>Трассировка событий для лога (может быть null).</summary>
        public Action<string> Trace;

        /// <summary>Нажата ли физическая кнопка точпада (false = tap-and-drag).</summary>
        public Func<bool> PadButtonDown;

        /// <summary>Имена для Tab-автодополнения; null — без подсказок.</summary>
        public Func<string, List<string>> RenameSuggestions;

        /// <summary>Подпись возраста файла для левой ячейки; null — пусто.</summary>
        public Func<string, string> AgeFor;


        public Action OpenSelected;


        // --- Геометрия ---

        const int NumWidth = 44;      // поле времени/галочки
        const int TrashWidth = NumWidth;   // зона корзины = ширине столбца с датами
        const int Gap = 0;            // промежуток между колонками
        static Color Accent { get { return DualListPalette.Accent; } }   // единый акцент приложения

        public int RenameIconIndex;
        public bool RestoreAvailable;
        public Action RestoreLast;
        int restoreHover;
        Rectangle RestoreRect { get { return new Rectangle(Math.Max(0, Width - 34), 0, 30, headerH); } }
        public void SetRenameIcon(int index)
        {
            RenameIconIndex = Math.Max(0, Math.Min(RenameIcon.Count - 1, index));
            if (editBox != null) { editBox.IconIndex = RenameIconIndex; editBox.Invalidate(); }
            Invalidate();
        }
        readonly Font font = SystemFonts.MenuFont;
        readonly Font smallFont;
        readonly Font headerFont;
        readonly ToolTip tip = new ToolTip();
        readonly SolidBrush rowHoverBrush;
        readonly SolidBrush rowSelectedBrush;
        readonly SolidBrush rowAltBrush;
        readonly SolidBrush numHoverBrush;
        readonly SolidBrush numSelectedBrush;
        readonly SolidBrush numNormalBrush;
        readonly SolidBrush headerBrush;
        readonly Pen headerLinePen;
        readonly SolidBrush columnSepBrush;
        readonly Pen windowBorderPen;
        readonly SolidBrush selectionBgBrush;
        readonly Pen selectionLinePen;
        int paintFrames;
        long paintMsTotal;
        long paintWindowStart = Stopwatch.GetTimestamp();

        int rowH;
        int headerH;
        int colW;
        bool selectionMode;
        bool selectionClosing;
        float selectionAnim;
        int selectionHover = -1;
        Timer selectionAnimTimer;
        const int SelGap = 6;
        const int SelMargin = 20;
        static readonly Color SwipeRenameColor = Color.FromArgb(124, 58, 237);
        int hoverIndex = -1;
        int hoverCheckbox = -1;
        string lastErrorPath;
        int tracedHover = -1;
        int pressIndex = -1;
        bool pressedCheckbox;
        Point pressPoint;
        bool dragging;
        bool copied;
        Timer rightDragPoll;
        Timer padHoldPoll;
        bool padHoldWasDown;
        int padHoldRow = -1;
        Point padHoldPoint;
        DateTime suppressRightClickUntil = DateTime.MinValue;
        bool rightOleDragging;
        Timer rightCursorPoll;
        bool manualDrag;
        string manualDragPath;
        bool dragZonesVisible;
        string dragZonePath;
        Rectangle dragZoneRect;
        DragZoneOverlay dragZoneOverlay;
        WindowBlurOverlay blurOverlay;
        Point dragZoneCenter;
        Rectangle dragSourceRowRect;
        int dragZoneHover = -1;
        DateTime lastTapTime = DateTime.MinValue;
        int lastTapRow = -1;
        Timer pendingOpenTimer;
        string pendingOpenPath;
        int pendingOpenRow;
        bool pressPhysical;
        Timer holdTimer;

        // Анимация перестроения: смещение каждой строки относительно её места.
        readonly float[] offsets = new float[8 * 40];

        // Горизонтальный свайп двумя пальцами (Raw Input, см. Touchpad.cs).
        int swipeIndex = -1;
        float swipeVelocity;
        DateTime swipeLastMove = DateTime.MinValue;
        Timer swipeInertia;
        float swipeOffset;
        Timer swipeIdle;
        Timer swipeBack;
        string swipeMessage;
        int swipeVisualStage = -1;
        int swipeFrameNo;
        string swipePendingPath;
        string pendingDeletePath;
        DateTime pendingDeleteStarted;
        float pendingDeleteProgress;
        bool pendingDeleteFull;
        Timer pendingDeleteTimer;
        Bitmap pendingRestoreUnderlay;
        DateTime pendingRestoreStarted = DateTime.MinValue;
        Timer pendingRestoreTimer;
        InlineRenameBox editBox;
        string editPath;
        bool editCommitting;
        Timer editAnim;
        DateTime editAnimStart;
        Rectangle editTarget;
        int editStartWidth;
        bool editClosing;
        float editFade;
        float editCancelPull;
        Bitmap editUnderlay;
        CancelRevealOverlay editReveal;
        RowPulseOverlay rowPulse;
        bool editPulseOnClose = true;
        int editHoverIndex = -1;
        string editPulseName = "";
        Timer editCancelIdle;
        Timer editCancelInertia;
        float editCancelVelocity;
        DateTime editCancelLastMove;
        bool editCancelConsumed;
        bool editGestureEnded;
        DateTime editCancelUnlockAt;
        Timer animTimer;
        bool animating;
        bool helpVisible;

        public DualListControl()
        {
            rowH = font.Height + 10;
            headerH = font.Height + 12;
            headerFont = new Font(font, FontStyle.Bold);
            smallFont = new Font(font.FontFamily, Math.Max(6.5f, font.SizeInPoints - 2.5f), FontStyle.Regular);
            rowHoverBrush = new SolidBrush(Accent);
            rowSelectedBrush = new SolidBrush(Color.FromArgb(38, Accent.R, Accent.G, Accent.B));
            rowAltBrush = new SolidBrush(DualListPalette.RowAlt);
            numHoverBrush = new SolidBrush(Color.FromArgb(28, 255, 255, 255));
            numSelectedBrush = new SolidBrush(Color.FromArgb(42, Accent.R, Accent.G, Accent.B));
            numNormalBrush = new SolidBrush(DualListPalette.NumCell);
            headerBrush = new SolidBrush(DualListPalette.Header);
            headerLinePen = new Pen(DualListPalette.HeaderLine);
            columnSepBrush = new SolidBrush(DualListPalette.Separator);
            windowBorderPen = new Pen(Color.FromArgb(255, Accent.R, Accent.G, Accent.B), 3);
            selectionBgBrush = new SolidBrush(Color.Transparent);
            selectionLinePen = new Pen(Accent, 2);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.Selectable, true);
            TabStop = true;
            AllowDrop = true;
            padHoldPoll = new Timer();
            padHoldPoll.Interval = 20;
            padHoldPoll.Tick += PadHoldTick;
            padHoldPoll.Start();
            BackColor = DualListPalette.Surface;
            tip.InitialDelay = 400;
            tip.ReshowDelay = 100;
            editBox = new InlineRenameBox();
            editBox.Visible = false;
            editBox.Font = font;
            editBox.CommitRequested += CommitInlineRename;
            editBox.CancelRequested += CancelInlineRename;
            editBox.LostFocus += delegate { if (!editCommitting) CancelInlineRename(); };
            editBox.PointerMoved += delegate
            {
                ClearHover();
                if (editPath != null && editHoverIndex >= 0) { hoverIndex = editHoverIndex; Invalidate(); }
            };
            Controls.Add(editBox);
        }

        /// <summary>Рассчитывает ширину колонок по именам файлов и задаёт размер контрола.</summary>
        public void Measure()
        {
            using (Graphics g = CreateGraphics())
            {
                int w = 200;
                foreach (ListColumn column in Columns)
                    foreach (string f in column.Files)
                        w = Math.Max(w, (int)g.MeasureString(Path.GetFileName(f), font).Width + NumWidth + TrashWidth + 20 + BadgeWidth(f));
                colW = Math.Min(460, Math.Max(260, w));
            }
            Size = new Size(colW * Math.Max(1, ColumnCount) + Gap * Math.Max(0, ColumnCount - 1), headerH + RowCount * rowH + HintHeight + FooterHeight);
        }

        /// <summary>Высота полосы с разовой подсказкой под строками (0 — подсказки нет).</summary>
        int HintHeight
        {
            get { return string.IsNullOrEmpty(HintText) ? 0 : smallFont.Height + 12; }
        }

        /// <summary>Высота красной полосы внизу (0 — полосы нет).</summary>
        int FooterHeight
        {
            get { return string.IsNullOrEmpty(FooterText) ? 0 : headerFont.Height + 16; }
        }

        int BadgeWidth(string path)
        {
            string text = BadgeFor != null ? BadgeFor(path) : null;
            return string.IsNullOrEmpty(text) ? 0 : TextRenderer.MeasureText(text, smallFont).Width + 16;
        }

        /// <summary>Бейдж версий у правого края строки (левее значка ошибки); shift — сдвиг свайпа.</summary>
        Rectangle BadgeBounds(Rectangle row, string text, bool hasError, int shift)
        {
            Size textSize = TextRenderer.MeasureText(text, smallFont);
            int w = textSize.Width + 10;
            int h = Math.Max(18, textSize.Height + 2);
            if (row.Height > 4) h = Math.Min(h, row.Height - 2);
            int right = row.Right - 6 - (hasError ? 22 : 0) + shift;
            return new Rectangle(right - w, row.Top + (row.Height - h) / 2, w, h);
        }

        /// <summary>Курсор над бейджем версий строки idx; badgePath — файл этой строки.</summary>
        bool OverBadge(Point p, int idx, out string badgePath)
        {
            badgePath = null;
            if (idx < 0 || BadgeFor == null) return false;
            string path = PathAt(idx);
            string text = path != null ? BadgeFor(path) : null;
            if (string.IsNullOrEmpty(text)) return false;
            Rectangle row = new Rectangle(RowX(idx / RowCount), headerH + (idx % RowCount) * rowH, colW, rowH);
            bool hasError = ErrorFor != null && !string.IsNullOrEmpty(ErrorFor(path));
            if (!BadgeBounds(row, text, hasError, 0).Contains(p)) return false;
            badgePath = path;
            return true;
        }

        /// <summary>Заменяет списки с анимацией: строки съезжают, новые файлы въезжают сверху.</summary>
        public void SetFiles(params List<string>[] lists)
        {
            // Свайп-состояние сбрасываем при смене данных.
            swipeOffset = 0;
            swipeIndex = -1;
            if (swipeIdle != null) swipeIdle.Stop();
            if (swipeBack != null) swipeBack.Stop();
            if (swipeInertia != null) swipeInertia.Stop();
            swipeMessage = null;
            swipePendingPath = null;

            List<List<string>> old = new List<List<string>>();
            for (int i = 0; i < Columns.Count; i++) old.Add(new List<string>(Columns[i].Files));

            int count = Math.Max(lists == null ? 0 : lists.Length, Columns.Count);
            while (Columns.Count < count) Columns.Add(new ListColumn());
            for (int i = 0; i < count; i++)
            {
                Columns[i].Files = (lists != null && i < lists.Length && lists[i] != null) ? lists[i] : new List<string>();
            }

            for (int i = 0; i < offsets.Length; i++) offsets[i] = 0;
            for (int i = 0; i < Columns.Count; i++)
                AnimateColumn(i < old.Count ? old[i] : new List<string>(), Columns[i].Files, i * RowCount);

            if (animTimer == null)
            {
                animTimer = new Timer();
                animTimer.Interval = 15;
                animTimer.Tick += AnimTick;
            }
            animating = true;
            animTimer.Start();
            Invalidate();
        }

        void AnimateColumn(List<string> oldFiles, List<string> newFiles, int baseIndex)
        {
            for (int i = 0; i < RowCount; i++)
            {
                int fileIndex = RowCount - 1 - i;
                if (fileIndex >= newFiles.Count) continue;

                string file = newFiles[fileIndex];
                int oldIndex = oldFiles.IndexOf(file);
                if (oldIndex >= 0)
                {
                    int oldSlot = RowCount - 1 - oldIndex;
                    offsets[baseIndex + i] = (oldSlot - i) * rowH;
                }
                else
                {
                    offsets[baseIndex + i] = -rowH;   // новый файл въезжает сверху
                }
            }
        }

        void AnimTick(object sender, EventArgs e)
        {
            bool moving = false;
            for (int i = 0; i < offsets.Length; i++)
            {
                if (offsets[i] == 0) continue;
                offsets[i] *= 0.72f;
                if (Math.Abs(offsets[i]) < 0.5f) offsets[i] = 0;
                else moving = true;
            }

            Invalidate();
            if (!moving)
            {
                animating = false;
                animTimer.Stop();
            }
        }

        // --- Свайп двумя пальцами ---

        void SwipeIdleTick(object sender, EventArgs e)
        {
            if (swipeIdle != null) swipeIdle.Stop();
            if (swipeIndex < 0) return;
            if (swipeOffset <= -colW + 0.5f) BeginSwipeDelete();
            else if (swipeOffset >= colW - 0.5f) BeginSwipeRename();
            else StartSwipeReturn();
        }

        public void EndSwipe()
        {
            if (editCancelConsumed) { editCancelConsumed = false; return; }
            if (editBox != null && editBox.Visible)
            {
                editGestureEnded = true;
                if (editClosing) return;
                if (editCancelPull <= 0.5f)
                {
                    StopEditCancelIdle();
                    editBox.SuppressDecorations = false;
                    if (editReveal != null) editReveal.Reveal(0);
                }
                else if (EditCancelAtEdge())
                {
                    editCancelPull = editTarget.Width;
                    ShowEditReveal(editTarget.Width);
                    CompleteEditCancel();
                }
                else if (editCancelVelocity < -0.8f)
                {
                    StartEditCancelInertia();
                }
                else
                {
                    StartEditCancelIdle();
                }
                return;
            }
            if (swipeIdle != null) swipeIdle.Stop();
            if (swipeIndex < 0) return;
            FinishSwipe();
        }

        public void ApplySwipeDelta(int dx)
        {
            if (animating) return;
            if (editCancelConsumed && DateTime.Now >= editCancelUnlockAt) editCancelConsumed = false;
            if (editCancelConsumed)
            {
                if (Trace != null) Trace("edit cancel blocked until " + editCancelUnlockAt.ToString("HH:mm:ss.fff"));
                return;
            }
            DisposeRowPulse();
            if (editBox != null && editBox.Visible)
            {
                // Inline rename: a right-to-left pull cancels, never deletes.
                if (dx != 0)
                {
                    StopEditCancelIdle(); StopEditCancelInertia(); editGestureEnded = false;
                    if (Trace != null) Trace("edit pull dx=" + dx + " pull=" + (int)editCancelPull + "/" + editTarget.Width);
                }
                DateTime editNow = DateTime.Now;
                double editDt = editCancelLastMove == DateTime.MinValue ? 15 : Math.Max(1, (editNow - editCancelLastMove).TotalMilliseconds);
                editCancelLastMove = editNow;
                float editInstant = (float)(dx / editDt * 15.0);
                editCancelVelocity = editCancelVelocity * 0.6f + editInstant * 0.4f;
                if (dx < 0) editCancelPull = Math.Min(editTarget.Width, editCancelPull - dx);
                else if (dx > 0) editCancelPull = Math.Max(0, editCancelPull - dx);
                if (editCancelPull > 0)
                {
                    if (editAnim != null && !editClosing) editAnim.Stop();
                    editBox.SuppressDecorations = true;
                    ShowEditReveal((int)editCancelPull);
                    StartEditCancelIdle();
                }
                else
                {
                    StopEditCancelIdle();
                    editBox.SuppressDecorations = false;
                    if (editReveal != null) editReveal.Reveal(0);
                }
                if (EditCancelAtEdge())
                {
                    editCancelPull = editTarget.Width;
                    ShowEditReveal(editTarget.Width);
                    CompleteEditCancel();
                    return;
                }
                Invalidate();
                return;
            }
            Point cursor = PointToClient(Cursor.Position);
            int idx = HitTest(cursor);
            if (idx < 0 || PathAt(idx) == null) return;

            if (pendingDeletePath != null) return;

            if (swipeIndex != idx)
            {
                swipeIndex = idx;
                swipeOffset = 0;
                swipeFrameNo = 0;
            }

            DateTime now = DateTime.Now;
            double dt = swipeLastMove == DateTime.MinValue ? 15 : Math.Max(1, (now - swipeLastMove).TotalMilliseconds);
            swipeLastMove = now;
            float instant = (float)(dx / dt * 15.0);
            swipeVelocity = swipeVelocity * 0.6f + instant * 0.4f;

            // Влево — удаление, вправо — переименование.
            swipeOffset = Math.Max(-colW, Math.Min(colW, swipeOffset + dx));
            UpdateSwipeVisualStage();
            if (swipeInertia != null) swipeInertia.Stop();
            if (swipeIdle != null) swipeIdle.Stop();

            if (swipeOffset <= -colW + 0.5f)
            {
                BeginSwipeDelete();
                return;
            }
            if (swipeOffset >= colW - 0.5f)
            {
                BeginSwipeRename();
                return;
            }

            if (swipeIdle == null)
            {
                swipeIdle = new Timer();
                swipeIdle.Interval = 1500;
                swipeIdle.Tick += SwipeIdleTick;
            }
            swipeIdle.Stop();
            swipeIdle.Start();
            Invalidate();
        }

        void BeginSwipeDelete()
        {
            if (swipeIndex < 0) return;
            string path = PathAt(swipeIndex);
            if (swipeIdle != null) swipeIdle.Stop();
            if (swipeInertia != null) swipeInertia.Stop();
            if (swipeBack != null) swipeBack.Stop();
            swipeOffset = 0;
            swipeIndex = -1;
            swipeVisualStage = -1;
            swipeMessage = null;
            if (!string.IsNullOrEmpty(path)) StartPendingDelete(path);
            Invalidate();
        }

        void BeginSwipeRename()
        {
            if (swipeIndex < 0) return;
            string path = PathAt(swipeIndex);
            if (swipeIdle != null) swipeIdle.Stop();
            if (swipeInertia != null) swipeInertia.Stop();
            if (swipeBack != null) swipeBack.Stop();
            swipeOffset = 0;
            swipeIndex = -1;
            swipeVisualStage = -1;
            swipeMessage = null;
            Invalidate();
            if (string.IsNullOrEmpty(path)) return;
            if (Rename == null)
            {
                if (SwipeCopy != null) SwipeCopy(path);
                else if (Copy != null) Copy(path);
                return;
            }
            StartInlineRename(path);
        }

        void StartPendingDelete(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (pendingDeletePath != null) CommitPendingDelete();
            DisposePendingRestore();
            Rectangle row;
            int visual;
            if (RowForPath(path, out row, out visual))
                pendingRestoreUnderlay = CaptureEditRow(row);
            pendingDeletePath = path;
            pendingDeleteStarted = DateTime.Now;
            pendingDeleteProgress = 0;
            pendingDeleteFull = false;
            if (pendingDeleteTimer == null)
            {
                pendingDeleteTimer = new Timer();
                pendingDeleteTimer.Interval = 30;
                pendingDeleteTimer.Tick += PendingDeleteTick;
            }
            pendingDeleteTimer.Start();
            Invalidate();
        }

        void PendingDeleteTick(object sender, EventArgs e)
        {
            if (pendingDeletePath == null) { pendingDeleteTimer.Stop(); return; }
            float p = (float)((DateTime.Now - pendingDeleteStarted).TotalMilliseconds / 5000.0);
            if (p >= 1f)
            {
                pendingDeleteProgress = 1f;
                if (!pendingDeleteFull) { pendingDeleteFull = true; Invalidate(); return; }
                CommitPendingDelete();
                return;
            }
            pendingDeleteProgress = p;
            Invalidate();
        }

        bool RowForPath(string path, out Rectangle row, out int visualIndex)
        {
            row = Rectangle.Empty;
            visualIndex = -1;
            int column = ColumnOf(path);
            if (column < 0) return false;
            int idx = Columns[column].Files.IndexOf(path);
            visualIndex = RowCount - 1 - idx;
            row = new Rectangle(RowX(column), headerH + visualIndex * rowH, colW, rowH);
            return true;
        }

        void StartPendingRestore()
        {
            if (pendingDeletePath == null || pendingRestoreStarted != DateTime.MinValue) return;
            if (pendingDeleteTimer != null) pendingDeleteTimer.Stop();
            pendingRestoreStarted = DateTime.Now;
            if (pendingRestoreTimer == null)
            {
                pendingRestoreTimer = new Timer();
                pendingRestoreTimer.Interval = 15;
                pendingRestoreTimer.Tick += delegate
                {
                    if (pendingRestoreStarted == DateTime.MinValue) { pendingRestoreTimer.Stop(); return; }
                    if ((DateTime.Now - pendingRestoreStarted).TotalMilliseconds >= 300)
                    {
                        pendingRestoreTimer.Stop();
                        FinishPendingRestore();
                        return;
                    }
                    Invalidate();
                };
            }
            pendingRestoreTimer.Start();
            Invalidate();
        }

        void FinishPendingRestore()
        {
            pendingRestoreStarted = DateTime.MinValue;
            if (pendingRestoreTimer != null) pendingRestoreTimer.Stop();
            pendingDeletePath = null;
            pendingDeleteProgress = 0;
            pendingDeleteFull = false;
            DisposePendingRestore();
            Invalidate();
        }

        void DisposePendingRestore()
        {
            pendingRestoreStarted = DateTime.MinValue;
            if (pendingRestoreTimer != null) pendingRestoreTimer.Stop();
            if (pendingRestoreUnderlay != null) { pendingRestoreUnderlay.Dispose(); pendingRestoreUnderlay = null; }
        }

        void CommitPendingDelete()
        {
            if (pendingDeleteTimer != null) pendingDeleteTimer.Stop();
            string path = pendingDeletePath;
            pendingDeletePath = null;
            pendingDeleteProgress = 0;
            pendingDeleteFull = false;
            DisposePendingRestore();
            Invalidate();
            if (string.IsNullOrEmpty(path)) return;
            if (SwipeDelete != null) SwipeDelete(path);
            else if (Delete != null) Delete(path);
        }

        void DrawPendingDeleteRow(Graphics g, Rectangle r)
        {
            using (Brush rb = new SolidBrush(Color.FromArgb(214, 45, 45))) g.FillRectangle(rb, r);

            double ms = (DateTime.Now - pendingDeleteStarted).TotalMilliseconds;
            double phase = (ms % 500.0) / 500.0;
            float pulse = phase < 0.44 ? (float)(1f + 0.22f * Math.Sin(Math.PI * (phase / 0.44))) : 1f;
            int baseSize = Math.Min(36, Math.Min(r.Width - 12, rowH - 8));
            int iconSize = Math.Max(8, (int)(baseSize * pulse));
            int iconCx = r.Left + 8 + baseSize / 2;
            int iconX = iconCx - iconSize / 2;
            int iconY = r.Top + (r.Height - iconSize) / 2;
            DrawTrashIcon(g, new Rectangle(iconX, iconY, iconSize, iconSize), Color.White);

            // 300 ms cross-fade: the swipe caption leaves, the undo caption arrives.
            float t = (float)Math.Max(0, Math.Min(1, ms / 300.0));
            float ease = 1f - (float)Math.Pow(1 - t, 3);
            int oldAlpha = (int)Math.Round(255 * (1 - ease));
            int newAlpha = (int)Math.Round(255 * ease);

            int baseTextX = r.Left + 8 + baseSize + 8;
            int timerW = 52;
            Rectangle oldLabel = new Rectangle(baseTextX, r.Top, Math.Max(40, r.Right - baseTextX - timerW - 8), r.Height);
            if (oldAlpha > 0)
                DrawAlphaText(g, "Удалить", headerFont, oldLabel, oldAlpha, StringAlignment.Near);

            Rectangle undo = new Rectangle(baseTextX, r.Top, Math.Max(80, r.Right - timerW - baseTextX - 12), r.Height);
            if (newAlpha > 0)
                DrawAlphaText(g, "Отменить удаление", headerFont, undo, newAlpha, StringAlignment.Center);

            int sec = Math.Max(0, (int)Math.Ceiling(5.0 - pendingDeleteProgress * 5.0));
            Rectangle timer = new Rectangle(r.Right - timerW - 8, r.Top, timerW, r.Height);
            if (newAlpha > 0)
                DrawAlphaText(g, sec + " с", headerFont, timer, newAlpha, StringAlignment.Far);

            if (pendingRestoreStarted != DateTime.MinValue && pendingRestoreUnderlay != null)
            {
                float restoreT = (float)Math.Max(0, Math.Min(1, (DateTime.Now - pendingRestoreStarted).TotalMilliseconds / 300.0));
                int reveal = (int)Math.Round(r.Width * restoreT);
                if (reveal > 0)
                {
                    Rectangle dst = new Rectangle(r.Left, r.Top, reveal, r.Height);
                    Rectangle src = new Rectangle(0, 0, reveal, r.Height);
                    g.DrawImage(pendingRestoreUnderlay, dst, src, GraphicsUnit.Pixel);
                }
            }
        }

        static void DrawAlphaText(Graphics g, string text, Font font, Rectangle rect, int alpha, StringAlignment align)
        {
            if (alpha <= 0) return;
            using (Brush b = new SolidBrush(Color.FromArgb(Math.Min(255, alpha), 255, 255, 255)))
            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = align;
                sf.LineAlignment = StringAlignment.Center;
                sf.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawString(text, font, b, rect, sf);
            }
        }

        void StartSwipeReturn()
        {
            if (swipeBack == null)
            {
                swipeBack = new Timer();
                swipeBack.Interval = 15;
                swipeBack.Tick += SwipeBackTick;
            }
            swipeBack.Start();
        }

        void SwipeBackTick(object sender, EventArgs e)
        {
            swipeOffset *= 0.7f;
            if (Math.Abs(swipeOffset) < 1)
            {
                swipeOffset = 0;
                swipeIndex = -1;
                swipeVisualStage = -1;
                swipeBack.Stop();
            }
            Invalidate();
        }

        void FinishSwipe()
        {
            if (swipeIndex < 0) return;
            string path = PathAt(swipeIndex);
            if (path == null) { StartSwipeReturn(); return; }
            float amount = Math.Abs(swipeOffset);
            bool right = swipeOffset > 0;
            if (amount >= colW - 0.5f)
            {
                if (right) BeginSwipeRename(); else BeginSwipeDelete();
                return;
            }
            if (amount > colW * 0.20f && Math.Abs(swipeVelocity) > 0.8f) { StartInertia(); return; }
            StartSwipeReturn();
        }

        /// <summary>Докат строки по инерции после отпускания пальцев.</summary>
        void StartInertia()
        {
            if (swipeInertia == null)
            {
                swipeInertia = new Timer();
                swipeInertia.Interval = 15;
                swipeInertia.Tick += InertiaTick;
            }
            swipeInertia.Start();
        }

        void InertiaTick(object sender, EventArgs e)
        {
            if (swipeIndex < 0) { swipeInertia.Stop(); return; }
            swipeOffset = Math.Max(-colW, Math.Min(colW, swipeOffset + swipeVelocity));
            swipeVelocity *= 0.86f;

            if (swipeOffset <= -colW + 0.5f)
            {
                swipeOffset = -colW;
                swipeVelocity = 0;
                swipeInertia.Stop();
                BeginSwipeDelete();
                return;
            }
            if (swipeOffset >= colW - 0.5f)
            {
                swipeOffset = colW;
                swipeVelocity = 0;
                swipeInertia.Stop();
                BeginSwipeRename();
                return;
            }
            if (Math.Abs(swipeVelocity) < 1.5f || Math.Abs(swipeOffset) < 1f)
            {
                swipeVelocity = 0;
                swipeInertia.Stop();
                StartSwipeReturn();
                return;
            }
            Invalidate();
        }

        // --- Клавиатура ---

        /// <summary>Индекс строки колонки (0 — SCAD, 1 — STL) по визуальному номеру v (0 — верх, RowCount-1 — самый новый файл).</summary>
        int RowIndex(int column, int v)
        {
            return column * RowCount + v;
        }

        /// <summary>Ближайшая к v строка колонки с файлом (при равенстве — новее); -1, если колонка пуста.</summary>
        int NearestFilledRow(int column, int v)
        {
            for (int d = 0; d < RowCount; d++)
            {
                int below = v + d, above = v - d;
                if (below >= 0 && below < RowCount && PathAt(RowIndex(column, below)) != null) return RowIndex(column, below);
                if (above >= 0 && above < RowCount && PathAt(RowIndex(column, above)) != null) return RowIndex(column, above);
            }
            return -1;
        }

        string CurrentPath()
        {
            return hoverIndex >= 0 ? PathAt(hoverIndex) : null;
        }

        /// <summary>Текущая строка — та же, что подсвечивает мышь: превью и действия работают одинаково.</summary>
        void SetCurrent(int idx)
        {
            if (idx == hoverIndex) return;
            CancelSwipeOnLeave();
            hoverIndex = idx;
            hoverCheckbox = -1;
            Invalidate();
            if (Hover != null) Hover(PathAt(idx));
        }

        void MoveCurrent(int dRow, int dColumn)
        {
            if (CurrentPath() == null)
            {
                for (int c = 0; c < ColumnCount; c++)
                {
                    int first = NearestFilledRow(c, RowCount - 1);
                    if (first >= 0) { SetCurrent(first); return; }
                }
                return;
            }
            int column = hoverIndex / RowCount;
            int v = hoverIndex % RowCount;
            int target = -1;
            if (dColumn != 0)
            {
                // Идём в сторону по колонкам, пропуская пустые: работает для любого числа колонок.
                for (int other = column + dColumn; other >= 0 && other < ColumnCount; other += dColumn)
                {
                    int found = NearestFilledRow(other, v);
                    if (found >= 0) { target = found; break; }
                }
                if (target < 0) return;
            }
            else
            {
                for (int n = v + dRow; n >= 0 && n < RowCount; n += dRow)
                {
                    if (PathAt(RowIndex(column, n)) == null) continue;
                    target = RowIndex(column, n);
                    break;
                }
            }
            if (target >= 0) SetCurrent(target);
        }

        void JumpCurrent(bool top)
        {
            int column = hoverIndex >= 0 ? hoverIndex / RowCount : 0;
            int target = -1;
            if (top)
            {
                for (int n = 0; n < RowCount && target < 0; n++)
                    if (PathAt(RowIndex(column, n)) != null) target = RowIndex(column, n);
            }
            else target = NearestFilledRow(column, RowCount - 1);
            if (target >= 0) SetCurrent(target);
        }

        /// <summary>
        /// Клавиши списка. false — клавишу получит форма (или поле переименования):
        /// пока имя редактируется, список ничего не перехватывает.
        /// </summary>
        public bool HandleKey(Keys keyData)
        {
            if (editPath != null || (editBox != null && editBox.Visible)) return false;
            if ((keyData & Keys.Alt) != 0) return false;
            Keys key = keyData & Keys.KeyCode;
            bool ctrl = (keyData & Keys.Control) != 0;

            if (helpVisible)
            {
                helpVisible = false;
                Invalidate();
                return true;
            }
            if (key == Keys.F1) { helpVisible = true; Invalidate(); return true; }
            if (ctrl)
            {
                if (key == Keys.Z) { if (pendingDeletePath != null) StartPendingRestore(); return true; }
                if (key == Keys.C)
                {
                    string copyPath = CurrentPath();
                    if (copyPath != null && Copy != null) Copy(copyPath);
                    return true;
                }
                return false;
            }

            string path = CurrentPath();
            switch (key)
            {
                case Keys.Up: MoveCurrent(-1, 0); return true;
                case Keys.Down: MoveCurrent(1, 0); return true;
                case Keys.Left: MoveCurrent(0, -1); return true;
                case Keys.Right: MoveCurrent(0, 1); return true;
                case Keys.Home: JumpCurrent(true); return true;
                case Keys.End: JumpCurrent(false); return true;
                case Keys.Return:
                    if (Selected.Count > 0) { if (OpenSelected != null) OpenSelected(); }
                    else if (path != null && Open != null) Open(path, hoverIndex / RowCount);
                    return true;
                case Keys.Space:
                    if (path != null) ToggleSelection(path);
                    return true;
                case Keys.Delete:
                    if (pendingRestoreStarted != DateTime.MinValue) return true;
                    if (Selected.Count > 0)
                    {
                        if (DeleteSelected != null) DeleteSelected();
                        ExitSelectionMode();
                    }
                    else if (path != null) StartPendingDelete(path);
                    return true;
                case Keys.F2:
                    if (path != null) StartInlineRename(path);
                    return true;
                case Keys.V:
                    if (path != null && BadgeClick != null && BadgeFor != null && !string.IsNullOrEmpty(BadgeFor(path))) BadgeClick(path);
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Esc: сначала закрыть справку, отменить переименование или удаление (5 секунд на отмену);
        /// true — что-то из этого было, окно закрывать не нужно.
        /// </summary>
        public bool DismissTransient()
        {
            if (helpVisible) { helpVisible = false; Invalidate(); return true; }
            if (editPath != null) { CancelInlineRename(); return true; }
            if (pendingDeletePath != null && pendingRestoreStarted == DateTime.MinValue) { StartPendingRestore(); return true; }
            return false;
        }

        static readonly string[][] HelpKeys =
        {
            new string[] { "↑ ↓ ← →", "выбрать строку (Home / End — первая и последняя)" },
            new string[] { "Enter", "открыть файл или все отмеченные" },
            new string[] { "Пробел", "отметить файл галочкой" },
            new string[] { "Delete", "удалить; 5 секунд на отмену (Esc, Ctrl+Z, клик)" },
            new string[] { "F2", "переименовать на месте" },
            new string[] { "V", "версии модели (если на строке есть бейдж)" },
            new string[] { "Ctrl+C", "скопировать файл в буфер" }
        };

        static readonly string[][] HelpGestures =
        {
            new string[] { "Свайп ← / →", "удалить / переименовать (два пальца на тачпаде)" },
            new string[] { "Удержание", "выбор нескольких файлов" },
            new string[] { "Перетаскивание", "колесо: удалить, имя, терминал, папка, буфер" }
        };

        /// <summary>Справка F1: клавиши и жесты поверх списка; любая клавиша или клик закрывают её.</summary>
        void DrawHelp(Graphics g)
        {
            Rectangle body = new Rectangle(0, headerH, Width, Height - headerH - FooterHeight);
            using (Brush shade = new SolidBrush(Color.FromArgb(244, DualListPalette.Surface))) g.FillRectangle(shade, body);
            int keyW = (int)(font.Height * 7.2f);
            int line = font.Height + 3;
            int x = 22;
            int y = body.Top + 8;
            string[][][] groups = { HelpKeys, HelpGestures };
            string[] titles = { "Клавиши", "Жесты" };
            for (int gi = 0; gi < groups.Length; gi++)
            {
                TextRenderer.DrawText(g, titles[gi], headerFont, new Rectangle(x, y, Width - x * 2, line), Accent,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                y += line;
                foreach (string[] row in groups[gi])
                {
                    TextRenderer.DrawText(g, row[0], headerFont, new Rectangle(x, y, keyW, line), DualListPalette.Text,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    TextRenderer.DrawText(g, row[1], font, new Rectangle(x + keyW, y, Width - x * 2 - keyW, line), DualListPalette.Muted,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    y += line;
                }
                y += 6;
            }
            TextRenderer.DrawText(g, "Esc — закрыть окно", smallFont, new Rectangle(x, body.Bottom - HintHeight - line - 4, Width - x * 2, line),
                DualListPalette.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        }

        /// <summary>Полоса разовой подсказки под строками.</summary>
        void DrawHint(Graphics g)
        {
            int h = HintHeight;
            if (h <= 0) return;
            Rectangle band = new Rectangle(0, Height - FooterHeight - h, Width, h);
            g.FillRectangle(headerBrush, band);
            g.DrawLine(headerLinePen, 0, band.Top, Width, band.Top);
            TextRenderer.DrawText(g, HintText, smallFont, new Rectangle(band.Left + 10, band.Top, band.Width - 20, band.Height),
                DualListPalette.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        /// <summary>Красная полоса внизу окна: запись идёт, клик останавливает.</summary>
        void DrawFooter(Graphics g)
        {
            int h = FooterHeight;
            if (h <= 0) return;
            Rectangle band = new Rectangle(0, Height - h, Width, h);
            using (Brush brush = new SolidBrush(footerHover ? Color.FromArgb(168, 48, 48) : Color.FromArgb(140, 40, 40)))
                g.FillRectangle(brush, band);
            using (Pen sep = new Pen(Color.FromArgb(110, 30, 30), 2f))
                g.DrawLine(sep, 0, band.Top, Width, band.Top);
            TextRenderer.DrawText(g, "●  Идёт запись — нажмите, чтобы остановить", headerFont,
                new Rectangle(band.Left + 12, band.Top, band.Width - 24, band.Height), Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        // --- Клавиатура ---

        /// <summary>Все клавиши списка (стрелки, Home/End, F1/F2, Delete и т. д.) — ввод, а не навигация формы.</summary>
        protected override bool IsInputKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            switch (key)
            {
                case Keys.Up:
                case Keys.Down:
                case Keys.Left:
                case Keys.Right:
                case Keys.Home:
                case Keys.End:
                case Keys.PageUp:
                case Keys.PageDown:
                case Keys.Return:
                case Keys.Space:
                case Keys.Delete:
                case Keys.F1:
                case Keys.F2:
                case Keys.V:
                    return true;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (HandleKey(e.KeyData))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            base.OnKeyDown(e);
        }

        // --- Индексация строк ---

        /// <summary>Индекс строки под курсором: 0..RowCount-1 — левая колонка, далее правая; -1 — вне строк.</summary>
        int HitTest(Point p)
        {
            if (animating) return -1;
            if (p.Y < headerH) return -1;
            int row = (p.Y - headerH) / rowH;
            if (row < 0 || row >= RowCount) return -1;
            for (int c = 0; c < ColumnCount; c++)
            {
                int x = RowX(c);
                if (p.X >= x && p.X < x + colW) return c * RowCount + row;
            }
            return -1;
        }

        /// <summary>Точка внутри поля времени/галочки указанной строки.</summary>
        bool InNumCell(Point p, int idx)
        {
            if (idx < 0) return false;
            int x = RowX(idx / RowCount);
            return p.X >= x && p.X < x + NumWidth;
        }

        /// <summary>Файл строки или null для пустой строки.</summary>
        string PathAt(int idx)
        {
            if (idx < 0) return null;
            int column = idx / RowCount;
            int row = RowCount - 1 - (idx % RowCount);
            List<string> files = FilesAt(column);
            return row >= 0 && row < files.Count ? files[row] : null;
        }

        // --- Режим выделения ---

        void EnsureSelectionTimer()
        {
            if (selectionAnimTimer != null) return;
            selectionAnimTimer = new Timer();
            selectionAnimTimer.Interval = 15;
            selectionAnimTimer.Tick += SelectionAnimTick;
        }

        void StartSelectionAnimation()
        {
            EnsureSelectionTimer();
            selectionAnimTimer.Start();
            Invalidate();
        }

        void SelectionAnimTick(object sender, EventArgs e)
        {
            float target = selectionMode && !selectionClosing ? 1f : 0f;
            selectionAnim += (target - selectionAnim) * 0.24f;
            if (Math.Abs(target - selectionAnim) < 0.01f)
            {
                selectionAnim = target;
                selectionAnimTimer.Stop();
                if (target == 0f)
                {
                    selectionMode = false;
                    selectionClosing = false;
                }
            }
            Invalidate();
        }

        void EnterSelectionMode(string path)
        {
            if (Trace != null) Trace("enter selection " + (path == null ? "null" : Path.GetFileName(path)));
            if (path == null) return;
            selectionMode = true;
            selectionClosing = false;
            Selected.Add(path);
            copied = true;
            StopHold();
            StartSelectionAnimation();
        }

        public void ExitSelectionMode()
        {
            if (!selectionMode) return;
            Selected.Clear();
            selectionClosing = true;
            selectionHover = -1;
            StartSelectionAnimation();
        }

        void ToggleSelection(string path)
        {
            if (path == null) return;
            if (Selected.Contains(path)) Selected.Remove(path);
            else Selected.Add(path);

            if (selectionMode && Selected.Count == 0)
            {
                ExitSelectionMode();
                return;
            }
            if (!selectionMode && Selected.Count > 0)
            {
                selectionMode = true;
                selectionClosing = false;
                StartSelectionAnimation();
            }
            Invalidate();
        }

        Rectangle SelectionButtonRect(int index)
        {
            int offset = (int)(-(1f - selectionAnim) * Width);
            int width = Math.Max(80, (Width - SelMargin * 2 - SelGap * 2) / 3);
            int x = offset + SelMargin + index * (width + SelGap);
            int y = 6;
            int h = Math.Max(18, headerH - 12);
            return new Rectangle(x, y, width, h);
        }

        int SelectionButtonAt(Point pt)
        {
            if (!selectionMode || selectionClosing || selectionAnim < 0.75f) return -1;
            for (int i = 0; i < 3; i++)
                if (SelectionButtonRect(i).Contains(pt)) return i;
            return -1;
        }

        void DrawSelectionBar(Graphics g)
        {
            if (selectionAnim <= 0.001f) return;
            float alpha = Math.Max(0f, Math.Min(1f, selectionAnim));
            int offset = (int)(-(1f - selectionAnim) * Width);
            selectionBgBrush.Color = Color.FromArgb((int)(255 * alpha), DualListPalette.AccentSoft.R, DualListPalette.AccentSoft.G, DualListPalette.AccentSoft.B);
            g.FillRectangle(selectionBgBrush, offset, 0, Width, headerH);
            selectionLinePen.Color = Color.FromArgb((int)(255 * alpha), Accent.R, Accent.G, Accent.B);
            g.DrawLine(selectionLinePen, Math.Max(0, offset), headerH - 1, Width, headerH - 1);

            DrawSelectionButton(g, 0, "Удалить");
            DrawSelectionButton(g, 1, "Открыть");
            DrawSelectionButton(g, 2, "Снять выделение");
        }

        void DrawSelectionButton(Graphics g, int index, string text)
        {
            Rectangle r = SelectionButtonRect(index);
            bool hover = selectionHover == index;
            using (GraphicsPath path = Rounded.Rect(r.X, r.Y, r.Width, r.Height, 8))
            using (Brush fill = new SolidBrush(hover ? Accent : Color.FromArgb(42, Accent.R, Accent.G, Accent.B)))
            using (Pen border = new Pen(hover ? Accent : Color.FromArgb(180, Accent.R, Accent.G, Accent.B), 1.6f))
            {
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }
            TextRenderer.DrawText(g, text, headerFont, r, hover ? Color.White : Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        // --- Отрисовка ---

        [DllImport("ole32.dll", PreserveSig = true)]
        static extern int DoDragDrop(
            [MarshalAs(UnmanagedType.Interface)] ComIDataObject data,
            [MarshalAs(UnmanagedType.Interface)] IDropSource source,
            int allowedEffects,
            out int effect);

        void ShowWindowBlur()
        {
            HideWindowBlur(false);
            Form f = FindForm();
            if (f == null || !f.Visible || f.WindowState == FormWindowState.Minimized) return;
            Rectangle b = f.RectangleToScreen(f.ClientRectangle);
            const int margin = 8;
            b.Inflate(margin, margin);
            if (b.Width < 8 || b.Height < 8) return;
            try
            {
                using (Bitmap full = new Bitmap(b.Width, b.Height))
                {
                    using (Graphics g = Graphics.FromImage(full))
                        g.CopyFromScreen(b.Location, Point.Empty, b.Size);
                    int sw = Math.Max(1, b.Width / 4);
                    int sh = Math.Max(1, b.Height / 4);
                    using (Bitmap small = new Bitmap(sw, sh))
                    {
                        using (Graphics g = Graphics.FromImage(small))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                            g.DrawImage(full, 0, 0, sw, sh);
                        }
                        BoxBlur(small, 2);
                        Bitmap result = new Bitmap(b.Width, b.Height);
                        using (Graphics g = Graphics.FromImage(result))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                            g.DrawImage(small, 0, 0, b.Width, b.Height);
                        }
                        blurOverlay = new WindowBlurOverlay(result, b);
                        if (f.Region != null)
                        {
                            Region reg = f.Region.Clone();
                            using (Matrix m = new Matrix())
                            {
                                m.Translate(margin, margin);
                                reg.Transform(m);
                            }
                            blurOverlay.Region = reg;
                        }
                        else using (GraphicsPath rp = Rounded.Rect(margin, margin, b.Width - 2 * margin, b.Height - 2 * margin, 18))
                            blurOverlay.Region = new Region(rp);
                        blurOverlay.PrepareFade();
                        blurOverlay.Show();
                        blurOverlay.Update();
                        blurOverlay.SetAlpha(0);
                    }
                }
            }
            catch { HideWindowBlur(false); }
        }

        void HideWindowBlur(bool fade)
        {
            if (blurOverlay == null) return;
            WindowBlurOverlay old = blurOverlay;
            blurOverlay = null;
            if (fade) old.FadeOut();
            else { old.Hide(); old.Dispose(); }
        }

        static void BoxBlur(Bitmap bmp, int radius)
        {
            int w = bmp.Width, h = bmp.Height;
            Rectangle rect = new Rectangle(0, 0, w, h);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            int[] src = new int[w * h];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, src, 0, src.Length);
            int[] dst = new int[w * h];
            for (int pass = 0; pass < 2; pass++)
            {
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int r = 0, g = 0, b = 0, n = 0;
                        for (int yy = Math.Max(0, y - radius); yy <= Math.Min(h - 1, y + radius); yy++)
                        {
                            for (int xx = Math.Max(0, x - radius); xx <= Math.Min(w - 1, x + radius); xx++)
                            {
                                int c = src[yy * w + xx];
                                b += c & 255; g += (c >> 8) & 255; r += (c >> 16) & 255; n++;
                            }
                        }
                        dst[y * w + x] = unchecked((int)0xFF000000) | ((r / n) << 16) | ((g / n) << 8) | (b / n);
                    }
                }
                int[] swap = src; src = dst; dst = swap;
            }
            System.Runtime.InteropServices.Marshal.Copy(src, 0, data.Scan0, src.Length);
            bmp.UnlockBits(data);
        }

        void PrepareDragZones(int visualIndex, string path)
        {
            int column = visualIndex / RowCount;
            int local = visualIndex - column * RowCount;
            int rowTop = headerH + local * rowH;
            dragSourceRowRect = new Rectangle(RowX(column), rowTop, colW, rowH);

            int diameter = Math.Max(300, Math.Min(420, rowH * 9));
            dragZoneRect = new Rectangle(dragZoneCenter.X - diameter / 2, dragZoneCenter.Y - diameter / 2, diameter, diameter);
            dragZonePath = path;
            dragZoneHover = -1;
            dragZonesVisible = true;
            if (dragZoneOverlay == null)
                dragZoneOverlay = new DragZoneOverlay(delegate(int zone) { PerformDragZone(zone, dragZonePath); });
            dragZoneOverlay.OnAppear = delegate(float p) { if (blurOverlay != null) blurOverlay.SetAlpha((byte)(255 * p)); };
            ShowWindowBlur();
            dragZoneOverlay.ShowWheel(dragZoneRect, -1);
            dragZoneOverlay.BringToFront();
            Invalidate();
        }

        void HideDragZones()
        {
            bool wasVisible = dragZonesVisible;
            dragZonesVisible = false;
            dragZoneHover = -1;
            dragZonePath = null;
            if (dragZoneOverlay != null)
            {
                dragZoneOverlay.ResetDelete();
                if (wasVisible)
                {
                    dragZoneOverlay.AnimateOut(delegate(float p)
                    {
                        if (blurOverlay != null) blurOverlay.SetAlpha((byte)(255 * p));
                    });
                }
                else dragZoneOverlay.Hide();
            }
            if (blurOverlay != null) { blurOverlay.SetAlpha(0); HideWindowBlur(false); }
            Invalidate();
        }

        int DragZoneAt(Point p)
        {
            if (!dragZonesVisible || dragZoneOverlay == null) return -1;
            return dragZoneOverlay.ZoneAtScreen(PointToScreen(p));
        }

        internal static void DrawDropIcon(Graphics g, int zone, Rectangle area, Color color)
        {
            int s = Math.Min(44, Math.Min(area.Width - 8, area.Height - 12));
            if (s < 12) return;
            int x = area.Left + (area.Width - s) / 2;
            int y = area.Top + 2;
            using (Pen pen = new Pen(color, 1.8f))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                if (zone == 0)
                {
                    g.DrawLine(pen, x + s * .18f, y + s * .28f, x + s * .82f, y + s * .28f);
                    g.DrawLine(pen, x + s * .38f, y + s * .16f, x + s * .62f, y + s * .16f);
                    g.DrawRectangle(pen, x + s * .26f, y + s * .34f, s * .48f, s * .5f);
                }
                else if (zone == 1)
                {
                    g.DrawLine(pen, x + s * .2f, y + s * .8f, x + s * .72f, y + s * .28f);
                    g.DrawLine(pen, x + s * .3f, y + s * .9f, x + s * .82f, y + s * .38f);
                    g.DrawLine(pen, x + s * .2f, y + s * .8f, x + s * .3f, y + s * .9f);
                }
                else if (zone == 2)
                {
                    g.DrawRectangle(pen, x + s * .12f, y + s * .18f, s * .76f, s * .64f);
                    g.DrawLine(pen, x + s * .28f, y + s * .38f, x + s * .42f, y + s * .5f);
                    g.DrawLine(pen, x + s * .42f, y + s * .5f, x + s * .28f, y + s * .62f);
                    g.DrawLine(pen, x + s * .52f, y + s * .62f, x + s * .7f, y + s * .62f);
                }
                else if (zone == 3)
                {
                    g.DrawLine(pen, x + s * .1f, y + s * .32f, x + s * .4f, y + s * .32f);
                    g.DrawLine(pen, x + s * .4f, y + s * .32f, x + s * .5f, y + s * .42f);
                    g.DrawLine(pen, x + s * .5f, y + s * .42f, x + s * .9f, y + s * .42f);
                    g.DrawLine(pen, x + s * .9f, y + s * .42f, x + s * .9f, y + s * .78f);
                    g.DrawLine(pen, x + s * .9f, y + s * .78f, x + s * .1f, y + s * .78f);
                    g.DrawLine(pen, x + s * .1f, y + s * .78f, x + s * .1f, y + s * .32f);
                }
                else
                {
                    g.DrawRectangle(pen, x + s * .18f, y + s * .28f, s * .42f, s * .54f);
                    g.DrawRectangle(pen, x + s * .4f, y + s * .42f, s * .42f, s * .54f);
                }
            }
        }

        void PerformDragZone(int zone, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (zone == 0) { if (SwipeDelete != null) SwipeDelete(path); else if (Delete != null) Delete(path); }
            else if (zone == 1) StartInlineRename(path);
            else if (zone == 2) { if (TerminalReveal != null) TerminalReveal(path); }
            else if (zone == 3) { if (Reveal != null) Reveal(path); }
            else { if (SwipeCopy != null) SwipeCopy(path); else if (Copy != null) Copy(path); }
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            if (editPath != null) CancelInlineRename();
            base.OnDragEnter(e);
            if (dragZonesVisible) e.Effect = DragDropEffects.None;
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            if (!dragZonesVisible) { base.OnDragOver(e); return; }
            Point p = PointToClient(new Point(e.X, e.Y));
            int zone = DragZoneAt(p);
            if (zone != dragZoneHover) { dragZoneHover = zone; Invalidate(); }
            e.Effect = zone >= 0 ? DragDropEffects.Copy
                : dragSourceRowRect.Contains(p) ? DragDropEffects.Move
                : ClientRectangle.Contains(p) ? DragDropEffects.None
                : DragDropEffects.None;
        }

        protected override void OnGiveFeedback(GiveFeedbackEventArgs e)
        {
            base.OnGiveFeedback(e);
            if (!dragZonesVisible || dragZoneOverlay == null) return;
            Point p = PointToClient(Cursor.Position);
            Point s = PointToScreen(p);

            e.UseDefaultCursors = false;
            if (dragZoneOverlay.InHole(s))
            {
                Cursor.Current = Cursors.SizeAll;
                return;
            }
            if (dragZoneOverlay.InWheel(s))
            {
                Cursor.Current = OleDragCursors.Copy ?? Cursors.Hand;
                return;
            }
            if (!ClientRectangle.Contains(p))
            {
                Cursor.Current = OleDragCursors.Copy ?? Cursors.Hand;
                return;
            }
            Cursor.Current = OleDragCursors.No ?? Cursors.No;
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            if (dragZonesVisible)
            {
                int zone = DragZoneAt(PointToClient(new Point(e.X, e.Y)));
                string path = dragZonePath;
                HideDragZones();
                if (zone >= 0) { e.Effect = DragDropEffects.Copy; PerformDragZone(zone, path); }
                else e.Effect = DragDropEffects.None;
                return;
            }
            base.OnDragDrop(e);
        }

        protected override void OnDragLeave(EventArgs e)
        {
            if (dragZoneHover != -1) { dragZoneHover = -1; Invalidate(); }
            base.OnDragLeave(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            long paintStart = Stopwatch.GetTimestamp();
            Graphics g = e.Graphics;
            g.Clear(DualListPalette.Surface);

            for (int c = 0; c < ColumnCount; c++)
                DrawHeader(g, RowX(c), c < Columns.Count ? Columns[c].Header : "", c, colW);
            if (RestoreAvailable) DrawRestore(g);
            DrawSelectionBar(g);

            // Строки рисуем с обрезкой по телу списка: въезжающие сверху не залезают на заголовок.
            GraphicsState state = g.Save();
            g.SetClip(new Rectangle(0, headerH, Width, Height - headerH - HintHeight - FooterHeight));
            for (int c = 0; c < ColumnCount; c++)
                DrawRows(g, RowX(c), FilesAt(c), c * RowCount);
            g.Restore(state);
            DrawHint(g);
            if (helpVisible) DrawHelp(g);
            DrawFooter(g);
            if (Trace != null && hoverIndex >= 0 && hoverIndex != tracedHover)
            {
                tracedHover = hoverIndex;
                Trace("paint hover idx=" + hoverIndex);
            }

            if (Trace != null && (swipeIndex >= 0 || Math.Abs(swipeOffset) > 0.5f))
            {
                swipeFrameNo++;
                int pct = (int)Math.Round(Math.Abs(swipeOffset) * 100.0 / Math.Max(1, colW));
                Trace("swipe frame=" + swipeFrameNo + " off=" + (int)Math.Round(swipeOffset) + " pct=" + pct + " stage=" + swipeVisualStage);
            }

            // Рамка окна по скруглённому контуру.
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath round = Rounded.Rect(1.5f, 1.5f, Width - 3, Height - 3, 16.5f))
            {
                g.DrawPath(windowBorderPen, round);
            }

            // Тонкий разделитель ровно по стыку колонок; в шапке он скрыт,
            // пока поверх неё выехала панель выделения.
            for (int c = 1; c < ColumnCount; c++)
            {
                int sx = RowX(c) - Gap;
                if (selectionAnim <= 0.001f) g.FillRectangle(columnSepBrush, sx, 0, 2, headerH);
                g.FillRectangle(columnSepBrush, sx, headerH, 2, Math.Max(0, Height - headerH - HintHeight - FooterHeight));
            }

            paintFrames++;
            paintMsTotal += (Stopwatch.GetTimestamp() - paintStart) * 1000 / Stopwatch.Frequency;
            long paintNow = Stopwatch.GetTimestamp();
            long paintWindow = (paintNow - paintWindowStart) * 1000 / Stopwatch.Frequency;
            if (Trace != null && paintWindow >= 1000)
            {
                Trace("fps=" + paintFrames + " paintMs=" + (paintFrames > 0 ? paintMsTotal / paintFrames : 0));
                paintFrames = 0;
                paintMsTotal = 0;
                paintWindowStart = paintNow;
            }
        }

        /// <summary>Заголовок колонки.</summary>
        void DrawHeader(Graphics g, int x, string header, int headerIndex, int width)
        {
            Rectangle headerRect = new Rectangle(x, 0, width, headerH);
            g.FillRectangle(headerBrush, headerRect);
            TextRenderer.DrawText(g, header, headerFont, new Rectangle(x, 0, width, headerH), DualListPalette.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            g.DrawLine(headerLinePen, x, headerH - 1, x + width, headerH - 1);
        }

        void DrawRestore(Graphics g)
        {
            Rectangle zone = RestoreRect;
            if (restoreHover == 1)
                using (Brush b = new SolidBrush(Color.FromArgb(34, Accent.R, Accent.G, Accent.B))) g.FillRectangle(b, zone);
            using (Pen pen = new Pen(restoreHover == 1 ? Accent : Color.FromArgb(190, Accent.R, Accent.G, Accent.B), 2f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                int size = 14;
                int x = zone.Left + (zone.Width - size) / 2;
                int y = zone.Top + (zone.Height - size) / 2;
                g.DrawArc(pen, x, y, size, size, 35, 255);
                g.DrawLine(pen, x + 1, y + 3, x + 6, y + 3);
                g.DrawLine(pen, x + 1, y + 3, x + 3, y + 7);
            }
        }

        void DrawRows(Graphics g, int x, List<string> files, int baseIndex)
        {
            for (int i = 0; i < RowCount; i++)
            {
                float dy = offsets[baseIndex + i];
                Rectangle r = new Rectangle(x, (int)Math.Round(headerH + i * rowH + dy), colW, rowH);
                int idx = baseIndex + i;
                bool hover = idx == hoverIndex;
                int fileIndex = RowCount - 1 - i;
                string filePath = fileIndex < files.Count ? files[fileIndex] : null;
                bool selected = filePath != null && Selected.Contains(filePath);

                if (filePath != null && filePath == pendingDeletePath)
                {
                    DrawPendingDeleteRow(g, r);
                    continue;
                }
                if (hover) g.FillRectangle(rowHoverBrush, r);
                else if (selected) g.FillRectangle(rowSelectedBrush, r);
                else if (i % 2 == 1) g.FillRectangle(rowAltBrush, r);

                Color rowText = hover ? Color.White : DualListPalette.Text;
                Color rowMuted = hover ? Color.White : DualListPalette.Muted;

                // Сдвиг строки за пальцами; в освободившейся полосе — крупная иконка действия.
                int cs = (idx == swipeIndex) ? (int)Math.Round(swipeOffset) : 0;
                if (cs < 0 && filePath != null)
                {
                    DrawSwipeAction(g, new Rectangle(r.Right + cs, r.Top, -cs, rowH), true, false, false, null);
                }
                else if (cs > 0 && filePath != null)
                {
                    DrawSwipeAction(g, new Rectangle(r.Left, r.Top, cs, rowH), false, true, false, null);
                }

                GraphicsState state = g.Save();
                g.SetClip(r);

                // Поле времени или галочка выбора.
                Rectangle numRect = new Rectangle(x + 4 + cs, r.Top, NumWidth - 4, rowH);
                g.FillRectangle(hover ? numHoverBrush : selected ? numSelectedBrush : numNormalBrush, numRect);

                if (filePath != null && Selected.Contains(filePath))
                {
                    TextRenderer.DrawText(g, "✓", smallFont, numRect, hover ? Color.White : Accent,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
                else if (idx == hoverCheckbox && filePath != null)
                {
                    // Пустой квадратик выбора цвета рамки — хорошо видно, куда нажимать.
                    Rectangle box = new Rectangle(numRect.Left + (numRect.Width - 16) / 2, numRect.Top + (rowH - 16) / 2, 16, 16);
                    using (Brush fill = new SolidBrush(hover ? Color.FromArgb(70, 255, 255, 255) : Color.FromArgb(40, Accent.R, Accent.G, Accent.B)))
                    using (Pen pb = new Pen(hover ? Color.White : Accent, 2f))
                    {
                        g.FillRectangle(fill, box);
                        g.DrawRectangle(pb, box);
                    }
                }
                else
                {
                    string text = fileIndex < files.Count && AgeFor != null ? AgeFor(files[fileIndex]) : "";
                    TextRenderer.DrawText(g, text, smallFont, numRect, rowMuted,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }

                if (filePath != null)
                {
                    // Имя файла (сдвигается при свайпе).
                    Rectangle textRect = new Rectangle(x + NumWidth + 6 + cs, r.Top, colW - NumWidth - 10, rowH);
                    string error = ErrorFor != null ? ErrorFor(filePath) : null;
                    if (!string.IsNullOrEmpty(error)) textRect.Width -= 24;
                    string versions = BadgeFor != null ? BadgeFor(filePath) : null;
                    Rectangle badgeRect = Rectangle.Empty;
                    if (!string.IsNullOrEmpty(versions))
                    {
                        badgeRect = BadgeBounds(r, versions, !string.IsNullOrEmpty(error), cs);
                        textRect.Width = Math.Max(20, badgeRect.Left - 4 - textRect.Left);
                    }
                    TextRenderer.DrawText(g, Path.GetFileName(filePath), font, textRect,
                        rowText,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

                    if (badgeRect.Width > 0)
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (GraphicsPath pill = Rounded.Rect(badgeRect.Left, badgeRect.Top, badgeRect.Width, badgeRect.Height, Math.Max(4, badgeRect.Height / 2)))
                        using (Brush pillFill = new SolidBrush(hover ? Color.FromArgb(70, 255, 255, 255) : Color.FromArgb(40, Accent.R, Accent.G, Accent.B)))
                            g.FillPath(pillFill, pill);
                        TextRenderer.DrawText(g, versions, smallFont, badgeRect, hover ? Color.White : Accent,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    }

                    if (!string.IsNullOrEmpty(error))
                    {
                        Rectangle badge = new Rectangle(r.Right - 22, r.Top + (rowH - 16) / 2, 16, 16);
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (Brush red = new SolidBrush(Color.FromArgb(211, 47, 47)))
                            g.FillEllipse(red, badge);
                        TextRenderer.DrawText(g, "!", font, badge, Color.White, Color.Transparent,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    }
                }

                g.Restore(state);
            }
        }

        static Color EditRowColor
        {
            get { return SwipeRenameColor; }
        }

        Bitmap CaptureEditRow(Rectangle row)
        {
            try
            {
                using (var full = new Bitmap(Width, Height))
                {
                    DrawToBitmap(full, new Rectangle(0, 0, Width, Height));
                    return full.Clone(row, full.PixelFormat);
                }
            }
            catch { return null; }
        }

        void ShowEditReveal(int width)
        {
            if (editUnderlay == null) return;
            if (editReveal == null)
            {
                editReveal = new CancelRevealOverlay(editUnderlay);
                Controls.Add(editReveal);
            }
            editReveal.SetBounds(editTarget.X, editTarget.Y, editTarget.Width, editTarget.Height);
            editReveal.Reveal(width);
            editReveal.BringToFront();
        }

        void StartRowPulse()
        {
            if (editUnderlay == null) { DisposeEditReveal(); return; }
            if (editReveal != null) { Controls.Remove(editReveal); editReveal.Dispose(); editReveal = null; }
            DisposeRowPulse();
            var pulse = new RowPulseOverlay(editUnderlay, editPulseName, NumWidth + 6, font, Accent);
            editUnderlay = null;
            pulse.SetBounds(editTarget.X, editTarget.Y, editTarget.Width, editTarget.Height);
            pulse.Finished += delegate
            {
                DisposeRowPulse();
                editCancelConsumed = false;
                editGestureEnded = false;
                if (Trace != null) Trace("edit pulse finished");
                Invalidate();
            };
            rowPulse = pulse;
            if (Trace != null) Trace("edit pulse start " + editPulseName);
            Controls.Add(pulse);
            pulse.BringToFront();
            Invalidate();
        }

        void DisposeRowPulse()
        {
            if (rowPulse != null) { Controls.Remove(rowPulse); rowPulse.Dispose(); rowPulse = null; }
        }

        void DisposeEditReveal()
        {
            DisposeRowPulse();
            if (editReveal != null) { Controls.Remove(editReveal); editReveal.Dispose(); editReveal = null; }
            if (editUnderlay != null) { editUnderlay.Dispose(); editUnderlay = null; }
        }

        void CompleteEditCancel()
        {
            StopEditCancelIdle();
            StopEditCancelInertia();
            editCancelPull = 0;
            editCancelConsumed = !editGestureEnded;
            editCancelUnlockAt = DateTime.Now.AddMilliseconds(300);
            if (Trace != null) Trace("edit cancel complete consumed=" + editCancelConsumed);
            editCommitting = false;
            editClosing = false;
            editBox.Visible = false;
            editBox.SuppressDecorations = false;
            editBox.ReadOnly = false;
            editPath = null;
            if (editHoverIndex >= 0) hoverIndex = editHoverIndex;
            if (editPulseOnClose) StartRowPulse(); else DisposeEditReveal();
            Invalidate();
        }

        bool EditCancelAtEdge()
        {
            return editTarget.Width > 0 && editCancelPull >= editTarget.Width - Math.Max(2f, editTarget.Width * 0.02f);
        }

        void StartEditCancelIdle()
        {
            if (editCancelIdle == null)
            {
                editCancelIdle = new Timer();
                editCancelIdle.Interval = 1500;
                editCancelIdle.Tick += EditCancelIdleTick;
            }
            editCancelIdle.Stop();
            editCancelIdle.Start();
        }

        void StartEditCancelInertia()
        {
            if (editCancelInertia == null)
            {
                editCancelInertia = new Timer();
                editCancelInertia.Interval = 15;
                editCancelInertia.Tick += EditCancelInertiaTick;
            }
            editCancelInertia.Stop();
            editCancelInertia.Start();
        }

        void StopEditCancelInertia()
        {
            if (editCancelInertia != null) editCancelInertia.Stop();
        }

        void EditCancelInertiaTick(object sender, EventArgs e)
        {
            if (editBox == null || !editBox.Visible || editClosing) { StopEditCancelInertia(); return; }
            editCancelPull = Math.Min(editTarget.Width, editCancelPull + Math.Max(0, -editCancelVelocity));
            editCancelVelocity *= 0.86f;
            editBox.SuppressDecorations = true;
            ShowEditReveal((int)editCancelPull);
            Invalidate();
            if (EditCancelAtEdge())
            {
                editCancelPull = editTarget.Width;
                ShowEditReveal(editTarget.Width);
                CompleteEditCancel();
                return;
            }
            if (Math.Abs(editCancelVelocity) < 1.5f)
            {
                StopEditCancelInertia();
                StartEditCancelIdle();
            }
        }

        void StopEditCancelIdle()
        {
            if (editCancelIdle != null) editCancelIdle.Stop();
        }

        void EditCancelIdleTick(object sender, EventArgs e)
        {
            StopEditCancelIdle();
            if (editBox == null || !editBox.Visible || editClosing) return;
            editCancelPull = 0;
            editBox.SuppressDecorations = false;
            if (editReveal != null) editReveal.Reveal(0);
        }

        void ClearHover()
        {
            if (hoverIndex >= 0)
            {
                hoverIndex = -1;
                hoverCheckbox = -1;
                if (Hover != null) Hover(null);
                Invalidate();
            }
        }

        void StartInlineRename(string path)
        {
            if (string.IsNullOrEmpty(path) || Rename == null) return;
            int columnIndex = ColumnOf(path);
            if (columnIndex < 0) return;
            int idx = Columns[columnIndex].Files.IndexOf(path);

            if (editAnim != null) editAnim.Stop();
            editClosing = false;
            editPath = path;
            editCommitting = false;
            editCancelPull = 0;
            editPulseOnClose = true;
            editPulseName = Path.GetFileName(path);
            editCancelConsumed = false;
            editGestureEnded = false;
            editCancelVelocity = 0;
            editCancelLastMove = DateTime.MinValue;
            StopEditCancelIdle();
            StopEditCancelInertia();
            editBox.SuppressDecorations = false;
            editBox.Text = Path.GetFileNameWithoutExtension(path);
            editBox.ResetUndo();
            editBox.SetSuggestions(RenameSuggestions != null ? RenameSuggestions(path) : new List<string>());
            int visualRow = RowCount - 1 - idx;
            int x = RowX(columnIndex);
            int y = headerH + visualRow * rowH;
            editHoverIndex = columnIndex * RowCount + visualRow;
            ClearHover();
            hoverIndex = editHoverIndex;
            hoverCheckbox = -1;
            editTarget = new Rectangle(x, y, colW, rowH);
            editStartWidth = editTarget.Width;
            DisposeEditReveal();
            editBox.Visible = false;
            editUnderlay = CaptureEditRow(editTarget);
            editBox.TextOffset = NumWidth + 6;
            editBox.IconIndex = RenameIconIndex;
            editBox.Font = font;
            editBox.SetBounds(editTarget.X, editTarget.Y, editTarget.Width, editTarget.Height);
            editBox.Enabled = true;
            editBox.ReadOnly = false;
            ApplyEditAppearance(0f);
            editBox.Visible = true;
            editBox.BringToFront();
            editBox.Focus();
            editBox.SelectAll();
            StartEditAnimation();
        }

        void StartEditAnimation()
        {
            editAnimStart = DateTime.Now;
            if (editAnim == null)
            {
                editAnim = new Timer();
                editAnim.Interval = 15;
                editAnim.Tick += EditAnimTick;
            }
            editAnim.Stop();
            editAnim.Start();
        }

        void EditAnimTick(object sender, EventArgs e)
        {
            if (editBox == null) { editAnim.Stop(); return; }
            float t = (float)Math.Min(1.0, (DateTime.Now - editAnimStart).TotalMilliseconds / 300.0);
            float eased = 1f - (float)Math.Pow(1 - t, 3);
            ApplyEditAppearance(editClosing ? 1f - eased : eased);
            if (editClosing && editStartWidth > 0)
            {
                int w = Math.Max(0, (int)Math.Round(editStartWidth * (1 - eased)));
                editBox.SetBounds(editTarget.X, editTarget.Y, w, editTarget.Height);
            }
            if (t >= 1f)
            {
                editAnim.Stop();
                if (editClosing)
                {
                    editBox.Visible = false;
                    editBox.SuppressDecorations = false;
                    editBox.ReadOnly = false;
                    editPath = null;
                    editClosing = false;
                    if (editHoverIndex >= 0) hoverIndex = editHoverIndex;
                    if (editPulseOnClose) StartRowPulse(); else DisposeEditReveal();
                }
                Invalidate();
            }
        }

        void ApplyEditAppearance(float p)
        {
            Color rowBg = DualListPalette.EditRow;
            // Opening: the strip is already purple, only the text fades in.
            // Closing: hold the purple for the first half, then fade the strip.
            editFade = editClosing ? Math.Min(1f, p * 2f) : 1f;
            editBox.BackColor = BlendColor(rowBg, EditRowColor, editFade);
            editBox.ForeColor = BlendColor(EditRowColor, Color.White, p);
        }

        static Color BlendColor(Color from, Color to, float amount)
        {
            amount = Math.Max(0f, Math.Min(1f, amount));
            return Color.FromArgb(
                (int)Math.Round(from.R + (to.R - from.R) * amount),
                (int)Math.Round(from.G + (to.G - from.G) * amount),
                (int)Math.Round(from.B + (to.B - from.B) * amount));
        }

        void CommitInlineRename()
        {
            if (editPath == null || Rename == null) { CancelInlineRename(); return; }
            string name = editBox.Text.Trim();
            string path = editPath;
            if (name.Length == 0) { CancelInlineRename(); return; }
            editCommitting = true;
            editPath = null;
            try { Rename(path, name); } catch { }
            editCommitting = false;
            CancelInlineRename(false);
            Invalidate();
        }

        public void CancelInlineRename() { CancelInlineRename(true); }

        void CancelInlineRename(bool pulse)
        {
            editPulseOnClose = pulse;
            editCommitting = false;
            editCancelPull = 0;
            if (editBox == null || !editBox.Visible) { editPath = null; return; }
            if (editClosing) return;
            editClosing = true;
            StopEditCancelIdle();
            StopEditCancelInertia();
            editBox.SuppressDecorations = true;
            editStartWidth = Math.Max(8, editBox.Width);
            editTarget = editBox.Bounds;
            editBox.ReadOnly = true;
            StartEditAnimation();
            Invalidate();
        }

        void UpdateSwipeVisualStage()
        {
            swipeVisualStage = swipeOffset < 0 ? 1 : 0;
        }

        static void DrawTrashIcon(Graphics g, Rectangle area, Color color)
        {
            int size = Math.Min(area.Width, area.Height);
            if (size < 6) return;
            using (Pen pen = new Pen(color, Math.Max(1.8f, size / 10f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                float x = area.Left, y = area.Top, s = size;
                g.DrawLine(pen, x + s * .2f, y + s * .28f, x + s * .8f, y + s * .28f);
                g.DrawLine(pen, x + s * .4f, y + s * .16f, x + s * .6f, y + s * .16f);
                g.DrawRectangle(pen, x + s * .28f, y + s * .34f, s * .44f, s * .5f);
                g.DrawLine(pen, x + s * .43f, y + s * .42f, x + s * .43f, y + s * .76f);
                g.DrawLine(pen, x + s * .57f, y + s * .42f, x + s * .57f, y + s * .76f);
            }
        }

        /// <summary>Цветная полоса с крупной иконкой действия при свайпе.</summary>
        void DrawSwipeAction(Graphics g, Rectangle area, bool delete, bool rename, bool neutral, string message)
        {
            Color tint = neutral ? Color.FromArgb(218, 218, 218)
                : rename ? SwipeRenameColor
                : delete ? Color.FromArgb(214, 45, 45)
                : Color.FromArgb(46, 160, 90);
            using (Brush b = new SolidBrush(tint)) g.FillRectangle(b, area);

            string caption = neutral ? null : rename ? "Переименовать" : delete ? "Удалить" : null;
            if (string.IsNullOrEmpty(caption) && !string.IsNullOrEmpty(message)) caption = message;
            int box = Math.Min(36, Math.Min(area.Width - 12, rowH - 8));
            if (box < 12) return;
            int size = Math.Max(8, box);
            int px = area.Left + 8 + (box - size) / 2;
            int py = area.Top + (rowH - size) / 2;
            Color iconColor = neutral ? Color.FromArgb(150, 80, 80, 80) : Color.White;
            using (Pen pen = new Pen(iconColor, Math.Max(1.8f, size / 10f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;

                if (neutral || rename)
                {
                    RenameIcon.Draw(g, RenameIconIndex, new Rectangle(px, py, size, size), iconColor);
                }
                else if (delete)
                {
                    DrawTrashIcon(g, new Rectangle(px, py, size, size), iconColor);
                }
                else
                {
                    // Две страницы — «копировать в буфер».
                    g.DrawRectangle(pen, px + size * 0.2f, py + size * 0.22f, size * 0.4f, size * 0.5f);
                    g.DrawRectangle(pen, px + size * 0.42f, py + size * 0.4f, size * 0.4f, size * 0.5f);
                }
            }
            if (caption != null)
            {
                int labelX = area.Left + 8 + box + 8;
                int labelW = area.Right - labelX - 8;
                if (labelW > 20)
                {
                    Rectangle label = new Rectangle(labelX, area.Top, labelW, rowH);
                    TextRenderer.DrawText(g, caption, headerFont, label, Color.White,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                }
            }
        }

        // --- Мышь ---

        void PadHoldTick(object sender, EventArgs e)
        {
            bool down = PadButtonDown != null && PadButtonDown();
            Point p = PointToClient(Cursor.Position);

            if (editPath != null && editBox != null && editBox.Visible)
            {
                padHoldWasDown = down;
                padHoldRow = -1;
                return;
            }

            if (rightOleDragging || manualDrag)
            {
                padHoldWasDown = down;
                if (manualDrag)
                {
                    if (!down) FinishManualDrag();
                    else UpdateManualDrag(p);
                }
                return;
            }

            if (down && !padHoldWasDown)
            {
                padHoldWasDown = true;
                padHoldRow = HitTest(p);
                padHoldPoint = p;
                if (Trace != null) Trace("pad hold down idx=" + padHoldRow);
            }
            else if (!down)
            {
                padHoldWasDown = false;
                padHoldRow = -1;
            }

            if (down && padHoldWasDown && !dragging && !selectionMode && pressIndex < 0 && padHoldRow >= 0 &&
                (Math.Abs(p.X - padHoldPoint.X) > 4 || Math.Abs(p.Y - padHoldPoint.Y) > 4))
            {
                int row = padHoldRow;
                padHoldRow = -1;
                if (PathAt(row) != null)
                {
                    if (Trace != null) Trace("pad hold drag idx=" + row);
                    StartRightOleDrag(row);
                }
            }
        }

        int RightDropFeedback(int effect)
        {
            Point p = PointToClient(Cursor.Position);
            Point s = PointToScreen(p);

            if (dragZoneOverlay != null && dragZoneOverlay.InHole(s))
            {
                OleDragCursors.SetCursor(Cursors.SizeAll.Handle);
                return 0;
            }
            if (!ClientRectangle.Contains(p) || (dragZoneOverlay != null && dragZoneOverlay.InWheel(s)))
            {
                if (OleDragCursors.Copy != null) OleDragCursors.SetCursor(OleDragCursors.Copy.Handle);
                else Cursor.Current = Cursors.Hand;
                return 0;
            }
            if (OleDragCursors.No != null) OleDragCursors.SetCursor(OleDragCursors.No.Handle);
            else Cursor.Current = Cursors.No;
            return 0;
        }

        void StartRightCursorPoll()
        {
            if (rightCursorPoll == null)
            {
                rightCursorPoll = new Timer();
                rightCursorPoll.Interval = 20;
                rightCursorPoll.Tick += delegate
                {
                    if (!rightOleDragging) { rightCursorPoll.Stop(); return; }
                    Point p = PointToClient(Cursor.Position);
                    if (!ClientRectangle.Contains(p) && OleDragCursors.Copy != null)
                    {
                        OleDragCursors.SetCursor(OleDragCursors.Copy.Handle);
                    }
                };
            }
            rightCursorPoll.Stop();
            rightCursorPoll.Start();
        }

        void StopRightCursorPoll()
        {
            if (rightCursorPoll != null) rightCursorPoll.Stop();
        }

        void StartRightOleDrag(int row)
        {
            if (editPath != null && editBox != null && editBox.Visible) return;
            if (dragging) return;
            string path = PathAt(row);
            if (path == null) return;

            List<string> files = new List<string>();
            if (Selected.Count > 0)
            {
                if (!Selected.Contains(path)) files.Add(path);
                foreach (string sel in Selected)
                    if (!files.Contains(sel)) files.Add(sel);
            }
            else files.Add(path);

            DataObject data = new DataObject(DataFormats.FileDrop, files.ToArray());
            ComIDataObject comData = data as ComIDataObject;
            if (comData == null) { StartManualDrag(row); return; }

            dragging = true;
            copied = false;
            pressIndex = -1;
            rightOleDragging = true;
            padHoldRow = -1;
            padHoldWasDown = false;
            StartRightCursorPoll();
            dragZoneCenter = PointToScreen(padHoldPoint);
            PrepareDragZones(row, path);
            Cursor.Current = Cursors.SizeAll;
            if (Trace != null) Trace("right ole drag start idx=" + row);
            try
            {
                int effect;
                DoDragDrop(comData, new RightButtonDropSource(delegate
                {
                    return PadButtonDown != null && PadButtonDown();
                }, RightDropFeedback), 1, out effect);
            }
            catch { }
            finally
            {
                HideDragZones();
                rightOleDragging = false;
                padHoldRow = -1;
                padHoldWasDown = false;
                StopRightCursorPoll();
                Cursor.Current = Cursors.Default;
                suppressRightClickUntil = DateTime.Now.AddMilliseconds(700);
                dragging = false;
                pressIndex = -1;
                copied = true;
                Invalidate();
            }
        }

        void StartManualDrag(int row)
        {
            if (editPath != null && editBox != null && editBox.Visible) return;
            string path = PathAt(row);
            if (path == null || dragging) return;
            manualDrag = true;
            manualDragPath = path;
            padHoldRow = -1;
            padHoldWasDown = false;
            dragging = true;
            copied = false;
            pressIndex = -1;
            rightOleDragging = true;
            padHoldRow = -1;
            padHoldWasDown = false;
            StartRightCursorPoll();
            dragZoneCenter = PointToScreen(padHoldPoint);
            PrepareDragZones(row, path);
            Cursor.Current = Cursors.SizeAll;
            if (Trace != null) Trace("manual drag start idx=" + row);
            Invalidate();
        }

        void UpdateManualDrag(Point p)
        {
            int zone = DragZoneAt(p);
            if (zone != dragZoneHover)
            {
                dragZoneHover = zone;
                if (dragZoneOverlay != null) dragZoneOverlay.SetHover(zone);
                if (zone == 0 && dragZoneOverlay != null) dragZoneOverlay.UpdateDeleteProgress();
                Invalidate();
            }
            Point s = PointToScreen(p);
            if (dragZoneOverlay != null && dragZoneOverlay.InHole(s))
                OleDragCursors.SetCursor(Cursors.SizeAll.Handle);
            else if (zone >= 0 || !ClientRectangle.Contains(p))
            {
                if (OleDragCursors.Copy != null) OleDragCursors.SetCursor(OleDragCursors.Copy.Handle);
            }
            else
            {
                if (OleDragCursors.No != null) OleDragCursors.SetCursor(OleDragCursors.No.Handle);
            }
        }

        void FinishManualDrag()
        {
            if (!manualDrag) return;
            int zone = dragZoneHover;
            if (dragZoneOverlay != null) dragZoneOverlay.UpdateDeleteProgress();
            bool ready = zone != 0 || (dragZoneOverlay != null && dragZoneOverlay.DeleteReady);
            string path = manualDragPath;
            manualDrag = false;
            manualDragPath = null;
            padHoldRow = -1;
            padHoldWasDown = false;
            dragging = false;
            copied = true;
            pressIndex = -1;
            suppressRightClickUntil = DateTime.Now.AddMilliseconds(700);
            HideDragZones();
            Cursor.Current = Cursors.Default;
            if (Trace != null) Trace("manual drag end zone=" + zone + " path=" + (path == null ? "null" : Path.GetFileName(path)));
            if (zone >= 0 && ready) PerformDragZone(zone, path);
            Invalidate();
        }

        void StartRightDragPoll()
        {
            if (rightDragPoll == null)
            {
                rightDragPoll = new Timer();
                rightDragPoll.Interval = 30;
                rightDragPoll.Tick += delegate
                {
                    if (pressIndex < 0 || (Control.MouseButtons & MouseButtons.Right) == 0)
                    {
                        rightDragPoll.Stop();
                        return;
                    }
                    Point p = PointToClient(Cursor.Position);
                    if (Math.Abs(p.X - pressPoint.X) > 4 || Math.Abs(p.Y - pressPoint.Y) > 4)
                    {
                        rightDragPoll.Stop();
                        if (Trace != null) Trace("right drag poll started idx=" + pressIndex);
                        BeginFileDrag(pressIndex);
                    }
                };
            }
            rightDragPoll.Stop();
            rightDragPoll.Start();
        }

        void StopRightDragPoll()
        {
            if (rightDragPoll != null) rightDragPoll.Stop();
        }

        void BeginFileDrag(int idx)
        {
            if (dragging || idx < 0 || editPath != null || (editBox != null && editBox.Visible)) return;
            string path = PathAt(idx);
            if (path == null) return;
            dragging = true;
            StopHold();
            if (Hover != null) Hover(null);

            List<string> files = new List<string>();
            if (Selected.Count > 0)
            {
                if (!Selected.Contains(path)) files.Add(path);
                foreach (string sel in Selected)
                    if (!files.Contains(sel)) files.Add(sel);
            }
            else files.Add(path);

            dragZoneCenter = PointToScreen(pressPoint);
            PrepareDragZones(idx, path);
            DragStackOverlay stack = null;
            try
            {
                if (files.Count > 1)
                {
                    // На передней карточке — файл, за который взялись; за ним остальные.
                    List<string> shown = new List<string>();
                    shown.Add(path);
                    foreach (string f in files)
                        if (!string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) shown.Add(f);
                    stack = new DragStackOverlay(shown.ToArray(), Cursor.Position);
                }
                DoDragDrop(new DataObject(DataFormats.FileDrop, files.ToArray()), DragDropEffects.Copy);
            }
            catch { }
            finally
            {
                if (stack != null)
                {
                    try { stack.CloseStack(); } catch { }
                    try { stack.Dispose(); } catch { }
                }
                HideDragZones();
                suppressRightClickUntil = DateTime.Now.AddMilliseconds(600);
                Capture = false;
                dragging = false;
                pressIndex = -1;
                copied = true;
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (editPath != null && editBox != null && editBox.Visible && editBox.Bounds.Contains(e.Location)) Cursor = Cursors.IBeam;
            else if (Cursor.Current == Cursors.IBeam) Cursor = Cursors.Default;
            if (editPath != null && editBox != null && editBox.Visible)
            {
                // While renaming, no other row may become hovered/previewed.
                if (hoverIndex != editHoverIndex || hoverCheckbox != -1)
                {
                    hoverIndex = editHoverIndex;
                    hoverCheckbox = -1;
                    Invalidate();
                }
                return;
            }
            bool overRestore = RestoreAvailable && RestoreRect.Contains(e.Location);
            if ((restoreHover == 1) != overRestore)
            {
                restoreHover = overRestore ? 1 : -1;
                Invalidate();
            }
            int newSelection = selectionMode && !selectionClosing ? SelectionButtonAt(e.Location) : -1;
            if (newSelection != selectionHover)
            {
                selectionHover = newSelection;
                Invalidate();
            }

            bool overFooter = FooterHeight > 0 && e.Y >= Height - FooterHeight;
            if (overFooter != footerHover) { footerHover = overFooter; Invalidate(); }
            int idx = overFooter ? -1 : HitTest(e.Location);
            string errorPath = null;
            if (idx >= 0 && ErrorFor != null)
            {
                string candidate = PathAt(idx);
                int right = RowX(idx / RowCount) + colW;
                if (candidate != null && e.X >= right - 28 && !string.IsNullOrEmpty(ErrorFor(candidate)))
                    errorPath = candidate;
            }
            if (errorPath != null)
                tip.Show("Ошибка рендера: " + ErrorFor(errorPath), this, e.X + 14, e.Y + 16, 10000);
            else if (lastErrorPath != null)
                tip.Hide(this);
            lastErrorPath = errorPath;
            int newCheck = (idx >= 0 && InNumCell(e.Location, idx) && PathAt(idx) != null) ? idx : -1;
            if (newCheck != hoverCheckbox)
            {
                hoverCheckbox = newCheck;
                Invalidate();
            }

            string overBadgePath;
            Cursor = overFooter || OverBadge(e.Location, idx, out overBadgePath) ? Cursors.Hand : Cursors.Default;

            // Подсветка строки и превью.
            if (idx != hoverIndex)
            {
                if (Trace != null) Trace("hover start idx=" + idx + " path=" + (PathAt(idx) == null ? "null" : Path.GetFileName(PathAt(idx))));
                // Свайп привязан к строке: курсор ушёл на другую — сразу возвращаем.
                CancelSwipeOnLeave();
                hoverIndex = idx;
                Invalidate();
                if (Hover != null) Hover(PathAt(idx));
                if (Trace != null) Trace("hover callback end idx=" + idx);
            }

            // Перетаскивание: все выбранные плюс файл, с которого начали.
            MouseButtons held = Control.MouseButtons;
            if (editPath == null && (editBox == null || !editBox.Visible) &&
                (e.Button == MouseButtons.Left || e.Button == MouseButtons.Right || (held & (MouseButtons.Left | MouseButtons.Right)) != 0) && !dragging && pressIndex >= 0 &&
                (Math.Abs(e.X - pressPoint.X) > 4 || Math.Abs(e.Y - pressPoint.Y) > 4))
            {
                BeginFileDrag(pressIndex);
            }
            base.OnMouseMove(e);
        }

        /// <summary>Отменяет активный свайп и плавно возвращает строку.</summary>
        void CancelSwipeOnLeave()
        {
            if (swipeIndex < 0) return;

            // Действие уже взведено (показано сообщение) — уход курсора его не отменяет.
            if (swipeMessage != null) return;

            if (swipeOffset == 0) return;

            if (swipeIdle != null) swipeIdle.Stop();
            if (swipeInertia != null) swipeInertia.Stop();
            swipeVelocity = 0;
            swipePendingPath = null;
            swipeMessage = null;
            StartSwipeReturn();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            if (Trace != null) Trace("mouse enter");
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            restoreHover = -1;
            selectionHover = -1;
            footerHover = false;
            Invalidate();
            CancelSwipeOnLeave();
            base.OnMouseLeave(e);
        }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (editPath != null) CancelInlineRename();
            base.OnMouseWheel(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            DisposeRowPulse();
            editCancelConsumed = false;
            editGestureEnded = false;
            if (Trace != null) Trace("mouse down button=" + e.Button + " x=" + e.X + " y=" + e.Y + " idx=" + HitTest(e.Location));
            if (e.Button == MouseButtons.Left && FooterHeight > 0 && e.Y >= Height - FooterHeight && FooterClick != null)
            {
                pressIndex = -1;
                dragging = false;
                copied = true;
                FooterClick();
                return;
            }
            if (helpVisible)
            {
                // Первый клик только закрывает справку.
                helpVisible = false;
                Invalidate();
                pressIndex = -1;
                dragging = false;
                copied = true;
                return;
            }
            if (editPath != null)
            {
                // First click anywhere inside the window only leaves edit mode.
                CancelInlineRename();
                pressIndex = -1;
                dragging = false;
                copied = true;
                return;
            }
            if (pendingDeletePath != null)
            {
                int pendingIdx = HitTest(e.Location);
                if (pendingIdx >= 0 && PathAt(pendingIdx) == pendingDeletePath)
                {
                    StartPendingRestore();
                    copied = true;
                    dragging = false;
                    pressIndex = -1;
                    return;
                }
            }
            if (e.Button == MouseButtons.Left)
            {
                if (e.Y < headerH)
                {
                    if (RestoreAvailable && RestoreLast != null && RestoreRect.Contains(e.Location))
                    {
                        RestoreLast();
                        return;
                    }
                    if (selectionMode && !selectionClosing)
                    {
                        int button = SelectionButtonAt(e.Location);
                        if (button == 0) { if (DeleteSelected != null) DeleteSelected(); ExitSelectionMode(); }
                        else if (button == 1) { if (OpenSelected != null) OpenSelected(); }
                        else if (button == 2) ExitSelectionMode();
                        return;
                    }
                    int headCol = e.X / Math.Max(1, colW + Gap);
                    if (headCol >= 0 && headCol < ColumnCount && Columns[headCol].HeaderClick != null)
                        Columns[headCol].HeaderClick();
                    return;
                }

                Focus();
                int idx = HitTest(e.Location);
                // В режиме выделения нажатие запоминает строку: короткий клик
                // переключит выбор на отпускании, а движение начнёт перетаскивание.
                if (selectionMode && !selectionClosing && idx >= 0 && PathAt(idx) != null)
                {
                    pressIndex = idx;
                    pressPoint = e.Location;
                    dragging = false;
                    copied = false;
                    StopHold();
                    base.OnMouseDown(e);
                    return;
                }
                if (Trace != null) Trace("down idx=" + idx + " hover=" + hoverIndex + " tapRow=" + lastTapRow + " dt=" + (DateTime.Now - lastTapTime).TotalMilliseconds.ToString("0"));

                // Бейдж версий: страница со всеми версиями модели.
                string badgePath;
                if (BadgeClick != null && OverBadge(e.Location, idx, out badgePath))
                {
                    pressedCheckbox = true;
                    BadgeClick(badgePath);
                    return;
                }

                // Поле времени: переключить галочку выбора.
                if (idx >= 0 && InNumCell(e.Location, idx) && PathAt(idx) != null)
                {
                    ToggleSelection(PathAt(idx));
                    pressedCheckbox = true;
                    Invalidate();
                    return;
                }

                // Обычное нажатие на файл: удержание копирует, движение перетаскивает.
                pressIndex = idx;
                pressPoint = e.Location;
                dragging = false;
                copied = false;
                StopHold();

                string path = PathAt(pressIndex);
                if (path != null)
                {
                    pressPhysical = PadButtonDown == null || PadButtonDown();
                    // Было ли перед этим нажатием короткое нажатие по той же строке.
                    bool chained = lastTapRow == pressIndex &&
                                   (DateTime.Now - lastTapTime).TotalMilliseconds < 400;
                    if (chained) CancelPendingOpen();
                    lastTapRow = -1;

                    holdTimer = new Timer();
                    holdTimer.Interval = 600;
                    holdTimer.Tick += delegate
                    {
                        StopHold();
                        if (dragging) return;
                        copied = true;
                        bool physical = PadButtonDown == null || PadButtonDown();
                        if (chained || !physical)
                        {
                            if (TerminalReveal != null) TerminalReveal(path);
                        }
                        else if (!HoldEntersSelection)
                        {
                            if (Reveal != null) Reveal(path);
                        }
                        else EnterSelectionMode(path);
                    };
                    holdTimer.Start();
                }
            }
            else if (e.Button == MouseButtons.Right && e.Y >= headerH)
            {
                if (DateTime.Now < suppressRightClickUntil) return;
                int idx = HitTest(e.Location);
                if (idx >= 0 && PathAt(idx) != null)
                {
                    pressIndex = idx;
                    pressPoint = e.Location;
                    dragging = false;
                    copied = false;
                    StopHold();
                    Capture = true;
                    if (Trace != null) Trace("right down armed idx=" + idx + " path=" + Path.GetFileName(PathAt(idx)));
                    StartRightDragPoll();
                }
                else if (Trace != null) Trace("right down no row idx=" + idx);
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            StopHold();
            StopRightDragPoll();
            if (Trace != null) Trace("up btn=" + e.Button + " hover=" + hoverIndex + " press=" + pressIndex + " copied=" + copied + " drag=" + dragging);
            if (manualDrag)
            {
                FinishManualDrag();
                base.OnMouseUp(e);
                return;
            }
            if (selectionMode)
            {
                // В режиме выделения короткий клик без движения переключает выбор;
                // если успело начаться перетаскивание, pressIndex уже сброшен.
                bool toggle = e.Button == MouseButtons.Left && pressIndex >= 0 && !dragging && !copied;
                int toggleRow = pressIndex;
                pressIndex = -1;
                dragging = false;
                if (toggle)
                {
                    string path = PathAt(toggleRow);
                    if (path != null) ToggleSelection(path);
                    copied = true;
                }
                base.OnMouseUp(e);
                return;
            }

            // Правый клик (два пальца на точпаде) — терминал в папке файла и имя в буфер.
            if (e.Button == MouseButtons.Right && hoverIndex >= 0 && !copied && DateTime.Now >= suppressRightClickUntil)
            {
                string rightPath = PathAt(hoverIndex);
                if (rightPath != null && TerminalReveal != null)
                {
                    if (Trace != null) Trace("terminal by right click idx=" + hoverIndex);
                    TerminalReveal(rightPath);
                    return;
                }
            }
            if (pressedCheckbox)
            {
                pressedCheckbox = false;
                base.OnMouseUp(e);
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                // Короткий тап запоминаем всегда — даже если открытие не сработало.
                int row = hoverIndex >= 0 ? hoverIndex : pressIndex;
                if (row >= 0 && !dragging && !copied)
                {
                    lastTapTime = DateTime.Now;
                    lastTapRow = row;
                }

                if (!dragging && !copied && hoverIndex >= 0)
                {
                    string path = PathAt(hoverIndex);
                    if (path != null)
                    {
                        if (pressPhysical) { if (Open != null) Open(path, hoverIndex / RowCount); }
                        else ScheduleOpen(path, hoverIndex);
                    }
                }
            }
            pressIndex = -1;
            dragging = false;
            base.OnMouseUp(e);
        }

        void CancelPendingOpen()
        {
            if (pendingOpenTimer != null)
            {
                pendingOpenTimer.Stop();
                pendingOpenTimer.Dispose();
                pendingOpenTimer = null;
            }
            pendingOpenPath = null;
            pendingOpenRow = -1;
        }

        void ScheduleOpen(string path, int row)
        {
            CancelPendingOpen();
            pendingOpenPath = path;
            pendingOpenRow = row;
            pendingOpenTimer = new Timer();
            pendingOpenTimer.Interval = 450;
            pendingOpenTimer.Tick += delegate
            {
                string target = pendingOpenPath;
                int targetRow = pendingOpenRow;
                CancelPendingOpen();
                if (target != null && Open != null) Open(target, targetRow / RowCount);
            };
            pendingOpenTimer.Start();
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
                // Закрытие окна не подтверждает отложенное удаление: файл остаётся.
                pendingDeletePath = null;
                if (pendingDeleteTimer != null) { pendingDeleteTimer.Stop(); pendingDeleteTimer.Dispose(); }
                StopHold();
                CancelPendingOpen();
                if (animTimer != null) { animTimer.Stop(); animTimer.Dispose(); }
                if (swipeIdle != null) { swipeIdle.Stop(); swipeIdle.Dispose(); }
                if (swipeInertia != null) { swipeInertia.Stop(); swipeInertia.Dispose(); }
                if (swipeBack != null) { swipeBack.Stop(); swipeBack.Dispose(); }
                if (rightDragPoll != null) { rightDragPoll.Stop(); rightDragPoll.Dispose(); }
                if (padHoldPoll != null) { padHoldPoll.Stop(); padHoldPoll.Dispose(); }
                if (rightCursorPoll != null) { rightCursorPoll.Stop(); rightCursorPoll.Dispose(); }
                HideWindowBlur(false);
                if (pendingRestoreTimer != null) { pendingRestoreTimer.Stop(); pendingRestoreTimer.Dispose(); }
                if (pendingRestoreUnderlay != null) { pendingRestoreUnderlay.Dispose(); pendingRestoreUnderlay = null; }
                if (editCancelIdle != null) { editCancelIdle.Stop(); editCancelIdle.Dispose(); }
                if (editCancelInertia != null) { editCancelInertia.Stop(); editCancelInertia.Dispose(); }
                if (editAnim != null) { editAnim.Stop(); editAnim.Dispose(); }
                if (editBox != null) editBox.Dispose();
                rowHoverBrush.Dispose(); rowSelectedBrush.Dispose(); rowAltBrush.Dispose();
                numHoverBrush.Dispose(); numSelectedBrush.Dispose(); numNormalBrush.Dispose();
                headerBrush.Dispose(); headerLinePen.Dispose();
                columnSepBrush.Dispose(); windowBorderPen.Dispose();
                selectionBgBrush.Dispose(); selectionLinePen.Dispose();
                tip.Dispose();
                headerFont.Dispose();
                smallFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
