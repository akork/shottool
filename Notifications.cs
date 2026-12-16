// Переносимый модуль всплывающих уведомлений (не стандартные balloon-тосты Windows).
//
// Одна скруглённая плашка: новые строки не заменяют предыдущие, а мгновенно добавляются
// вниз; плавно растёт, держится HideSeconds секунд (наведение мыши продлевает), не крадёт
// фокус (WS_EX_NOACTIVATE) и не появляется в панели задач (WS_EX_TOOLWINDOW).
// Если в правом нижнем углу уже висит чужая NOACTIVATE-плашка (например, другого
// приложения), эта встаёт на 8 px выше неё.
//
// За HideSeconds до исчезновения плашка плавно затеняется слева направо: к моменту
// скрытия всё окно становится чуть темнее. Наведение мыши сбрасывает таймер и за
// TimeoutResetMs откатывает уже появившееся затенение обратно. Всё это рисуется
// внутри модуля и не требует изменений в приложении, которое его использует.
//
// Новая строка не «допрыгивает» снизу: плашка заранее знает конечную высоту и
// конечный верх, а за AddLineMs одновременно поднимается вверх и раскрывает
// новую строку снизу. Нижний край при этом остаётся на месте.
//
// Поддерживается смахивание плашки: если курсор на ней и приходят горизонтальные
// дельты Swipe(dx), плашка едет за пальцем, а после SwipeEnd() уезжает вправо
// с анимацией (если смещение больше SwipeThreshold) или возвращается назад.
//
// Модуль не зависит от остального кода: наружу нужны Notifications.Show(...),
// необязательные настройки ниже и, при желании, Swipe/SwipeEnd/Dismiss.
// Свайпы приложение передаёт само (Notifications.Swipe); модуль не открывает точпад
// и не ставит глобальный хук клавиатуры — Ctrl+C проверяется только при наведении.
// Show(text, action, filePath): клик по строке вызывает action, а Ctrl+C при наведении
// копирует файл (UnicodeText + FileDropList).
//
// Подключение в другом приложении:
//
//     NotifyUi.Notifications.Title  = "Моё приложение";
//     NotifyUi.Notifications.Accent = Color.FromArgb(140, 40, 40);
//     NotifyUi.Notifications.Log    = msg => File.AppendAllText(logPath, msg + "\n");
//     NotifyUi.Notifications.Show("Программа запущена");
//
// Зависимости: System.Windows.Forms, System.Drawing, System.IO и Win32 (user32.dll).

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace NotifyUi
{
    /// <summary>Настройка и точка входа модуля; методы можно звать с любого потока.</summary>
    public static class Notifications
    {
        /// <summary>Заголовок плашки.</summary>
        public static string Title = "Уведомления";
        /// <summary>Цвет верха градиента.</summary>
        public static Color Accent = Color.FromArgb(178, 58, 58);
        /// <summary>Цвет низа градиента.</summary>
        public static Color AccentDark = Color.FromArgb(122, 32, 32);
        /// <summary>Цвет текста строк.</summary>
        public static Color TextColor = Color.FromArgb(248, 242, 242);
        /// <summary>Цвет времени.</summary>
        public static Color TimeColor = Color.FromArgb(214, 168, 168);
        /// <summary>Иконка; null — берётся из exe текущего процесса.</summary>
        public static Icon Icon;
        /// <summary>Куда писать ошибки модуля (по умолчанию — никуда).</summary>
        public static Action<string> Log = delegate { };

        /// <summary>Ширина плашки в пикселях.</summary>
        public static int Width = 700;
        /// <summary>Сколько держать плашку после последней строки.</summary>
        public static int HideSeconds = 10;
        /// <summary>Максимальная плотность затемнения плашки к моменту скрытия (альфа 0–255).</summary>
        public static int TimeoutShadeAlpha = 40;
        /// <summary>За сколько миллисекунд затемнение откатывается при наведении.</summary>
        public static int TimeoutResetMs = 300;
        /// <summary>Длительность одновременного подъёма плашки и появления новой строки.</summary>
        public static int AddLineMs = 500;
        /// <summary>Сколько строк максимум (с учётом высоты экрана).</summary>
        public static int MaxLines = 15;
        /// <summary>Отступ от низа рабочей области.</summary>
        public static int BottomOffset = 200;
        /// <summary>Одинаковые строки ближе этого интервала считаются дублем доставки.</summary>
        public static double DedupeSeconds = 0.5;
        /// <summary>Отступ плашки от правого края и зазор над чужой плашкой.</summary>
        public static int Margin = 14;
        /// <summary>Смещение вправо, после которого смахивание закрывает плашку.</summary>
        public static int SwipeThreshold = 60;

        public static void Show(string text)
        {
            Show(text, null);
        }

        /// <summary>Показать уведомление с действием по клику на его строку.</summary>
        public static void Show(string text, Action action)
        {
            Show(text, action, null);
        }

        /// <summary>
        /// Показать уведомление с действием по клику и путём к файлу.
        /// Ctrl+C при наведении на строку копирует этот файл (путь и FileDropList).
        /// </summary>
        public static void Show(string text, Action action, string filePath)
        {
            if (text == null || text.Length == 0) return;
            NotificationPopup.Show(text, action, filePath);
        }

        /// <summary>Курсор сейчас над плашкой.</summary>
        public static bool PointerOver
        {
            get
            {
                NotificationPopup p = NotificationPopup.Instance;
                return p != null && p.PointerOverNow;
            }
        }

        /// <summary>Плашка сейчас на экране.</summary>
        public static bool PopupVisible
        {
            get
            {
                NotificationPopup p = NotificationPopup.Instance;
                return p != null && p.Visible;
            }
        }

        /// <summary>Области строк в экранных координатах (для тестов и подсказок).</summary>
        public static Rectangle[] PopupRows
        {
            get
            {
                NotificationPopup p = NotificationPopup.Instance;
                return p == null ? new Rectangle[0] : p.RowsSnapshot();
            }
        }

        /// <summary>Текущие границы плашки (для тестов/позиционирования).</summary>
        public static Rectangle PopupBounds
        {
            get
            {
                NotificationPopup p = NotificationPopup.Instance;
                return p == null ? Rectangle.Empty : p.Bounds;
            }
        }

        /// <summary>
        /// Сдвиг пальцами по горизонтали (пиксели, вправо — плюс). Возвращает true,
        /// если жест «поймала» плашка (курсор над ней или уже началось смахивание).
        /// </summary>
        public static bool Swipe(int dx)
        {
            NotificationPopup p = NotificationPopup.Instance;
            if (p == null || !p.CanCatchSwipe) return false;
            NotificationPopup.AddSwipe(dx);
            return true;
        }

        /// <summary>Конец жеста: закрыть с анимацией или вернуть плашку на место.</summary>
        public static void SwipeEnd()
        {
            NotificationPopup.EndSwipe();
        }

        /// <summary>Закрыть плашку с анимацией вправо (без жеста).</summary>
        public static void Dismiss()
        {
            NotificationPopup.DismissNow();
        }
    }

    /// <summary>Накопительная плашка уведомлений.</summary>
    sealed class NotificationPopup : Form
    {
        sealed class Entry
        {
            public string Time;
            public string Ms;
            public string Text;
            public int Height;
            public Action Action;
            public string FilePath;
        }

        sealed class Item
        {
            public string Text;
            public Action Action;
            public string FilePath;
        }

        static readonly Queue<Item> pending = new Queue<Item>();
        static readonly List<Entry> lines = new List<Entry>();
        static NotificationPopup instance;
        static System.Windows.Forms.Timer timer;
        static bool polledCtrlC;
        static int lastCopyTick;
        static DateTime copyAgain1;
        static DateTime copyAgain2;
        static DateTime hideAt;
        static string lastText;
        static DateTime lastTextAt;
        static int pendingSwipeDx;
        static int pendingSwipeEnd;
        static int pendingDismiss;

        const int Pad = 14;
        const int IconBox = 34;
        const int Gap = 12;
        const int Radius = 18;
        const int BlockerGap = 8;
        const int CloseSize = 30;
        const int TimeMsGap = 8;

        readonly Font titleFont = new Font("Segoe UI", 11f, FontStyle.Bold);
        readonly Font lineFont = new Font("Segoe UI", 10f);
        readonly Font timeFont = new Font("Segoe UI", 8f);
        readonly Font timeMsFont = new Font("Segoe UI", 6f);
        Icon icon;

        int targetH = 64;
        double targetOpacity;
        bool hiding;

        int cachedTop;
        int lastAvoidScan;
        int baseLeft;

        // Смахивание.
        volatile bool swiping;
        volatile bool dismissing;
        bool settling;
        int swipeX;
        int dismissSlide;
        volatile bool pointerOver;
        int hoverIndex = -1;
        bool closeHover;
        int flashIndex = -1;
        DateTime flashUntil;

        // Таймерное затенение (часть модуля уведомлений, наружу не торчит).
        // timeoutShade — текущая доля затенения 0..1; при наведении она
        // откатывается от timeoutResetFrom к нулю за TimeoutResetMs.
        double timeoutShade;
        bool timeoutResetActive;
        DateTime timeoutResetStarted;
        double timeoutResetFrom;
        bool wasPointerOver;

        // Анимация добавления строки: высота и верх интерполируются
        // одновременно, чтобы нижний край плашки не прыгал.
        bool addAnimating;
        DateTime addAnimStarted;
        int addFromH;
        int addFromTop;
        int addToH;
        int addToTop;

        public static NotificationPopup Instance { get { return instance; } }

        public bool PointerOverNow { get { return pointerOver && Visible; } }
        public bool CanCatchSwipe { get { return Visible && (pointerOver || swiping); } }

        public static void AddSwipe(int dx) { Interlocked.Add(ref pendingSwipeDx, dx); }
        public static void EndSwipe() { Interlocked.Exchange(ref pendingSwipeEnd, 1); }
        public static void DismissNow() { Interlocked.Exchange(ref pendingDismiss, 1); }

        static NotificationPopup()
        {
            Thread t = new Thread(RunThread);
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Name = "NotifyUi popup";
            t.Start();
        }

        static void RunThread()
        {
            try
            {
                instance = new NotificationPopup();
                timer = new System.Windows.Forms.Timer();
                timer.Interval = 20;
                timer.Tick += delegate
                {
                    try { Pump(); }
                    catch (Exception ex) { Report("pump: " + ex.Message); }
                    try
                    {
                        if (instance != null && instance.flashIndex >= 0)
                        {
                            if (instance.flashIndex >= lines.Count || DateTime.Now >= instance.flashUntil)
                            {
                                instance.flashIndex = -1;
                            }
                            instance.Invalidate();
                        }
                    }
                    catch { }
                };
                timer.Start();
                Application.Run(new ApplicationContext());
            }
            catch (Exception ex) { Report("popup: " + ex.Message); }
        }

        static void Report(string message)
        {
            Action<string> log = Notifications.Log;
            if (log != null) { try { log(message); } catch { } }
        }

        public static void Show(string text, Action action, string filePath)
        {
            lock (pending) pending.Enqueue(new Item { Text = text, Action = action, FilePath = filePath });
        }

        static void Pump()
        {
            if (instance == null) return;
            try
            {
                // Ctrl+C ловим только когда курсор над плашкой и файл строки известен:
                // глобального хука клавиатуры модуль не ставит.
                bool both = false;
                if (instance.Visible && instance.PointerOverNow)
                {
                    bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                    bool c = (Native.GetAsyncKeyState(0x43) & 0x8000) != 0;
                    both = ctrl && c;
                }
                if (both && !polledCtrlC && Environment.TickCount - lastCopyTick > 300)
                {
                    if (instance.CopyFileAtCursor())
                    {
                        // Без глобального хука активное окно тоже получит Ctrl+C и может
                        // перезаписать буфер своим текстом. Повторяем копирование файла
                        // чуть позже, чтобы в буфере остался именно файл уведомления.
                        copyAgain1 = DateTime.Now.AddMilliseconds(180);
                        copyAgain2 = DateTime.Now.AddMilliseconds(500);
                    }
                }
                polledCtrlC = both;
                if (copyAgain1 != DateTime.MinValue && DateTime.Now >= copyAgain1)
                {
                    copyAgain1 = DateTime.MinValue;
                    instance.CopyFileAtCursor();
                }
                if (copyAgain2 != DateTime.MinValue && DateTime.Now >= copyAgain2)
                {
                    copyAgain2 = DateTime.MinValue;
                    instance.CopyFileAtCursor();
                }
            }
            catch { }
            bool added = false;
            lock (pending)
            {
                while (pending.Count > 0)
                {
                    Item item = pending.Dequeue();
                    string text = item.Text;
                    DateTime now = DateTime.Now;
                    // Защита только от мгновенного дубля (одно событие пришло дважды).
                    if (text == lastText && (now - lastTextAt).TotalSeconds < Notifications.DedupeSeconds) continue;
                    lastText = text;
                    lastTextAt = now;
                    lines.Add(new Entry
                    {
                        Time = now.ToString("HH:mm:ss"),
                        Ms = "." + now.ToString("fff"),
                        Text = text,
                        Height = instance.MeasureLine(text),
                        Action = item.Action,
                        FilePath = item.FilePath
                    });
                    added = true;
                }
            }

            int cap = instance.MaxLinesForScreen();
            if (lines.Count > cap) lines.RemoveRange(0, lines.Count - cap);
            if (added) instance.lastAvoidScan = 0;

            if (added)
            {
                instance.targetH = instance.MeasureTotal();
                instance.hiding = false;
                instance.ResetSwipe();
                instance.ResetTimeoutShade();
                instance.targetOpacity = 1.0;
                if (!instance.Visible)
                {
                    Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                    instance.Opacity = 0;
                    instance.ApplySize(instance.targetH);
                    instance.baseLeft = wa.Right - Notifications.Width - Notifications.Margin;
                    instance.Left = instance.baseLeft;
                    instance.cachedTop = instance.ComputeTop(instance.targetH);
                    instance.Top = instance.cachedTop + 20;
                    instance.Show();
                    instance.addAnimating = false;
                }
                else
                {
                    // Строка добавляется в уже видимую плашку: сразу считаем
                    // конечную высоту/верх и запускаем 500-мс подъём.
                    instance.BeginAddAnimation();
                }
                instance.TopMost = true;
                instance.Invalidate();
                hideAt = DateTime.Now.AddSeconds(Notifications.HideSeconds);
            }

            if (!instance.Visible) return;

            // Состояние курсора и обработка жеста.
            instance.pointerOver = instance.Bounds.Contains(Cursor.Position);
            int swipePx = Interlocked.Exchange(ref pendingSwipeDx, 0);
            bool swipeEnded = Interlocked.Exchange(ref pendingSwipeEnd, 0) != 0;
            bool dismissWanted = Interlocked.Exchange(ref pendingDismiss, 0) != 0;

            if (dismissWanted && !instance.dismissing) instance.BeginDismiss();
            if (swipePx != 0 && !instance.dismissing)
            {
                instance.swiping = true;
                instance.settling = false;
                instance.swipeX += swipePx;
                if (instance.swipeX < 0) instance.swipeX = 0;
                if (instance.swipeX > Notifications.Width) instance.swipeX = Notifications.Width;
                hideAt = DateTime.Now.AddSeconds(Notifications.HideSeconds);
            }
            if (swipeEnded && instance.swiping && !instance.dismissing)
            {
                instance.swiping = false;
                if (instance.swipeX >= Notifications.SwipeThreshold) instance.BeginDismiss();
                else instance.settling = true;
            }

            instance.Animate();

            bool hover = instance.Bounds.Contains(Cursor.Position);
            if (hover)
            {
                hideAt = DateTime.Now.AddSeconds(Notifications.HideSeconds);
                // Наведение в самом начале исчезновения возвращает плашку.
                if (instance.hiding && !instance.dismissing) instance.hiding = false;
            }
            if (!hover && DateTime.Now >= hideAt && !instance.swiping && !instance.settling && !instance.dismissing)
                instance.hiding = true;
            if (instance.hiding && instance.Opacity <= 0.02)
            {
                instance.FinishHide();
            }
        }

        public NotificationPopup()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            icon = Notifications.Icon;
            if (icon == null)
            {
                try { icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
                catch { }
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        void ResetSwipe()
        {
            swiping = false;
            dismissing = false;
            settling = false;
            swipeX = 0;
            dismissSlide = 0;
            Interlocked.Exchange(ref pendingSwipeDx, 0);
            Interlocked.Exchange(ref pendingSwipeEnd, 0);
            Interlocked.Exchange(ref pendingDismiss, 0);
        }

        void BeginDismiss()
        {
            if (dismissing) return;
            dismissing = true;
            swiping = false;
            settling = false;
            dismissSlide = swipeX;
            targetOpacity = 0;
            hideAt = DateTime.MaxValue;
        }

        void FinishHide()
        {
            Hide();
            hiding = false;
            Opacity = 0;
            lines.Clear();
            addAnimating = false;
            ResetSwipe();
            pointerOver = false;
            hoverIndex = -1;
            closeHover = false;
            Cursor = Cursors.Default;
        }

        int TextLeft { get { return Pad + IconBox + Gap; } }
        int TextWidth { get { return Notifications.Width - TextLeft - Pad; } }

        Rectangle CloseButtonRect
        {
            get
            {
                return new Rectangle(Notifications.Width - Pad - CloseSize, Pad, CloseSize, CloseSize);
            }
        }

        int TitleWidth
        {
            get { return Math.Max(10, TextWidth - CloseSize - 4); }
        }

        int MeasureTextWidth(Graphics graphics, string text, Font font)
        {
            return (int)Math.Ceiling(
                graphics.MeasureString(text, font, PointF.Empty, StringFormat.GenericTypographic).Width);
        }

        int TimeWidth
        {
            get
            {
                using (Graphics graphics = CreateGraphics())
                {
                    int main = MeasureTextWidth(graphics, "00:00:00", timeFont);
                    int ms = MeasureTextWidth(graphics, ".000", timeMsFont);
                    return main + TimeMsGap + ms + 8;
                }
            }
        }

        int MessageLeft
        {
            get { return Pad + TimeWidth; }
        }

        int MessageWidth
        {
            get { return Math.Max(10, Notifications.Width - MessageLeft - Pad); }
        }

        int TitleHeight
        {
            get { return TextRenderer.MeasureText(Notifications.Title, titleFont).Height; }
        }

        int MeasureLine(string text)
        {
            int width = MessageWidth;
            Size size = TextRenderer.MeasureText(text, lineFont, new Size(width, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            return Math.Max(lineFont.Height + 5, size.Height + 5);
        }

        int MaxLinesForScreen()
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            int fixedPart = Pad + Math.Max(IconBox, TitleHeight) + Gap + Pad;
            int avail = (int)(area.Height * 0.6) - fixedPart;
            int cap = avail / (lineFont.Height + 5);
            if (cap < 1) cap = 1;
            int max = Notifications.MaxLines;
            if (max < 1) max = 1;
            if (cap > max) cap = max;
            return cap;
        }

        int MeasureTotal()
        {
            int total = Pad + Math.Max(IconBox, TitleHeight) + Gap + Pad;
            foreach (Entry e in lines) total += e.Height;
            return total;
        }

        int RowTopOffset { get { return Pad + Math.Max(IconBox, TitleHeight) + Gap; } }

        /// <summary>Строки в экранных координатах.</summary>
        public Rectangle[] RowsSnapshot()
        {
            Rectangle[] result = new Rectangle[lines.Count];
            int y = RowTopOffset;
            for (int i = 0; i < lines.Count; i++)
            {
                result[i] = new Rectangle(Left, Top + y, Width, lines[i].Height);
                y += lines[i].Height;
            }
            return result;
        }

        /// <summary>Индекс строки под точкой в клиентских координатах (-1 — мимо строк).</summary>
        int RowIndexAt(Point client)
        {
            int y = RowTopOffset;
            for (int i = 0; i < lines.Count; i++)
            {
                int hh = lines[i].Height;
                if (client.Y >= y && client.Y < y + hh) return i;
                y += hh;
            }
            return -1;
        }

        void FlashRow(int index)
        {
            if (index < 0 || index >= lines.Count) return;
            flashIndex = index;
            flashUntil = DateTime.Now.AddMilliseconds(300);
            Invalidate();
        }

        void InvokeEntry(int index)
        {
            if (index < 0 || index >= lines.Count) return;
            // Клик не закрывает уведомление: только выполняет действие и продлевает показ.
            Entry en = lines[index];
            Action action = en.Action;
            if (action != null)
            {
                FlashRow(index);
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { action(); }
                    catch (Exception ex) { Report("action: " + ex.Message); }
                });
            }
            hideAt = DateTime.Now.AddSeconds(Notifications.HideSeconds);
        }

        /// <summary>Верх плашки: базовое место или выше чужого уведомления в том же углу.</summary>
        int ComputeTop(int h)
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            int top = area.Bottom - h - Notifications.BottomOffset;
            for (int i = 0; i < 3; i++)
            {
                int blocker = FindBlockerTop(area, top, h);
                if (blocker == int.MinValue) break;
                top = blocker - BlockerGap - h;
            }
            if (top < area.Top + 8) top = area.Top + 8;
            return top;
        }

        /// <summary>Верх ближайшего чужого popup-окна, пересекающего нашу зону.</summary>
        int FindBlockerTop(Rectangle area, int top, int h)
        {
            int margin = Notifications.Margin;
            int width = Notifications.Width;
            int left = area.Right - width - margin;
            int right = area.Right - margin;
            int self = (int)System.Diagnostics.Process.GetCurrentProcess().Id;
            int result = int.MinValue;
            Native.EnumWindows(delegate(IntPtr hwnd, IntPtr param)
            {
                if (!Native.IsWindowVisible(hwnd)) return true;
                int ex = Native.GetWindowLong(hwnd, -20);
                if ((ex & 0x08000000) == 0) return true;   // только NOACTIVATE-плашки
                uint pid;
                Native.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == self) return true;

                Native.RECT r;
                if (!Native.GetWindowRect(hwnd, out r)) return true;
                int w = r.Right - r.Left, hh = r.Bottom - r.Top;
                if (w < 200 || w > 2400 || hh < 30 || hh > 1500) return true;
                if (r.Right < area.Right - 250) return true;          // не у правого края
                if (r.Bottom > area.Bottom + 60) return true;         // ниже рабочей области
                if (r.Right < left || r.Left > right) return true;    // не пересекается по X
                if (r.Bottom < top || r.Top > top + h) return true;   // не пересекается по Y
                if (result == int.MinValue || r.Top < result) result = r.Top;
                return true;
            }, IntPtr.Zero);
            return result;
        }

        /// <summary>
        /// Запускает 500-мс подъём уже видимой плашки под новую строку.
        /// Конечный верх считается сразу через ComputeTop(конечная высота),
        /// поэтому верх и высота идут к цели синхронно, а нижний край остаётся
        /// на месте. Если строку добавили посреди прошлой анимации, стартуем
        /// из текущих Height/Top — рывка не будет.
        /// </summary>
        void BeginAddAnimation()
        {
            int finalH = targetH;
            int finalTop = ComputeTop(finalH);
            addAnimating = true;
            addAnimStarted = DateTime.Now;
            addFromH = Height;
            addFromTop = Top;
            addToH = finalH;
            addToTop = finalTop;
            cachedTop = finalTop;
            lastAvoidScan = Environment.TickCount;
        }

        /// <summary>Сбросить затенение (новая строка/новое появление плашки).</summary>
        void ResetTimeoutShade()
        {
            timeoutShade = 0;
            timeoutResetActive = false;
            timeoutResetFrom = 0;
            wasPointerOver = false;
        }

        /// <summary>
        /// Обновляет долю таймерного затенения. Пока курсора нет, затенение растёт
        /// линейно от 0 до 1 за HideSeconds (от hideAt). При наведении уже
        /// нарисованная часть откатывается к 0 за TimeoutResetMs, а таймер
        /// скрытия в Pump сбрасывается на HideSeconds. Всё состояние локально.
        /// </summary>
        void UpdateTimeoutShade(DateTime now, bool hover)
        {
            if (hover && !wasPointerOver && timeoutShade > 0.0001)
            {
                timeoutResetActive = true;
                timeoutResetStarted = now;
                timeoutResetFrom = timeoutShade;
            }
            wasPointerOver = hover;

            if (timeoutResetActive)
            {
                double duration = Math.Max(1, Notifications.TimeoutResetMs);
                double elapsed = (now - timeoutResetStarted).TotalMilliseconds;
                double k = Math.Max(0.0, Math.Min(1.0, elapsed / duration));
                timeoutShade = timeoutResetFrom * (1.0 - k);
                if (k >= 1.0)
                {
                    timeoutShade = 0;
                    timeoutResetActive = false;
                }
                return;
            }

            if (hover)
            {
                timeoutShade = 0;
                return;
            }

            double total = Math.Max(0.1, Notifications.HideSeconds);
            double remain = (hideAt - now).TotalSeconds;
            timeoutShade = Math.Max(0.0, Math.Min(1.0, 1.0 - remain / total));
        }

        void Animate()
        {
            double previousShade = timeoutShade;
            UpdateTimeoutShade(DateTime.Now, pointerOver);
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            int now = Environment.TickCount;

            if (addAnimating)
            {
                // Высота и верх идут к заранее посчитанной цели одновременно.
                // Пока растёт высота, новая строка раскрывается снизу; Top
                // поднимается на ту же величину, поэтому нижний край не едет.
                double elapsed = (DateTime.Now - addAnimStarted).TotalMilliseconds;
                double duration = Math.Max(1, Notifications.AddLineMs);
                double k = Math.Max(0.0, Math.Min(1.0, elapsed / duration));
                double eased = 1.0 - Math.Pow(1.0 - k, 3.0);
                int animH = addFromH + (int)Math.Round((addToH - addFromH) * eased);
                ApplySize(animH);
                Top = addFromTop + (int)Math.Round((addToTop - addFromTop) * eased);
                if (k >= 1.0)
                {
                    addAnimating = false;
                    ApplySize(addToH);
                    Top = addToTop;
                    cachedTop = addToTop;
                    lastAvoidScan = now;
                }
                // Новая строка не должна ждать следующей смены размера.
                Invalidate();
            }
            else
            {
                int h = Height + (int)Math.Round((targetH - Height) * 0.35);
                if (Math.Abs(targetH - h) <= 1) h = targetH;
                ApplySize(h);

                if (now - lastAvoidScan > 400 || lastAvoidScan == 0)
                {
                    lastAvoidScan = now;
                    cachedTop = ComputeTop(h);
                }
                int desiredTop = cachedTop;
                int top = Top + (int)Math.Round((desiredTop - Top) * 0.35);
                if (Math.Abs(desiredTop - top) <= 1) top = desiredTop;
                Top = top;
            }

            if (baseLeft == 0) baseLeft = area.Right - Notifications.Width - Notifications.Margin;

            int slide = 0;
            if (dismissing)
            {
                int dismissTarget = Notifications.Width + 80;
                dismissSlide += (int)Math.Round((dismissTarget - dismissSlide) * 0.28);
                if (dismissTarget - dismissSlide < 2) dismissSlide = dismissTarget;
                slide = dismissSlide;
            }
            else if (swiping)
            {
                slide = swipeX;
            }
            else if (settling)
            {
                swipeX = (int)Math.Round(swipeX * 0.6);
                if (swipeX <= 1) { swipeX = 0; settling = false; }
                slide = swipeX;
            }
            Left = baseLeft + slide;

            double target = (hiding || dismissing) ? 0.0 : targetOpacity;
            double op = Opacity + (target - Opacity) * 0.22;
            if (Math.Abs(target - op) < 0.02) op = target;
            Opacity = Math.Max(0, Math.Min(1, op));

            // Затемнение меняется без изменения размеров/позиции формы, поэтому
            // его обязательно нужно перерисовать вручную — иначе на экране
            // остаётся первая узкая полоса и анимация визуально «замирает».
            if (Math.Abs(timeoutShade - previousShade) > 0.001)
                Invalidate();

            if (dismissing && (slide >= Notifications.Width + 40 || Opacity <= 0.02))
                FinishHide();
        }

        void ApplySize(int h)
        {
            if (h < 40) h = 40;
            if (Height == h && Width == Notifications.Width) return;
            Width = Notifications.Width;
            Height = h;
            try
            {
                int r = Radius;
                using (GraphicsPath path = new GraphicsPath())
                {
                    path.AddArc(0, 0, r, r, 180, 90);
                    path.AddArc(Notifications.Width - r, 0, r, r, 270, 90);
                    path.AddArc(Notifications.Width - r, h - r, r, r, 0, 90);
                    path.AddArc(0, h - r, r, r, 90, 90);
                    path.CloseFigure();
                    Region old = Region;
                    Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
            catch { }
            Invalidate();
        }


        public bool CopyFileAtCursor()
        {
            if (!Visible) return false;
            Point cursor = Cursor.Position;
            if (!Bounds.Contains(cursor)) return false;
            int index = RowIndexAt(PointToClient(cursor));
            if (index < 0) index = lines.Count == 1 ? 0 : lines.Count - 1;
            if (index < 0 || index >= lines.Count) return false;
            string path = lines[index].FilePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                // Строка могла устареть: у начала записи путь до переименования, а после
                // остановки файл уже называется иначе. Берём последний существующий файл.
                path = null;
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    string candidate = lines[i].FilePath;
                    if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                    {
                        path = candidate;
                        index = i;
                        break;
                    }
                }
                if (path == null) return false;
            }
            try
            {
                DataObject data = new DataObject();
                data.SetData(DataFormats.UnicodeText, path);
                StringCollection files = new StringCollection();
                files.Add(path);
                data.SetFileDropList(files);
                Clipboard.SetDataObject(data, true, 5, 100);
                lastCopyTick = Environment.TickCount;
                FlashRow(index);
                hideAt = DateTime.Now.AddSeconds(Notifications.HideSeconds);
                return true;
            }
            catch (Exception ex)
            {
                Report("clipboard: " + ex.Message);
                return false;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            bool overClose = CloseButtonRect.Contains(e.Location);
            if (overClose != closeHover) { closeHover = overClose; Invalidate(); }
            int index = overClose ? -1 : RowIndexAt(e.Location);
            if (index != hoverIndex) { hoverIndex = index; Invalidate(); }
            Cursor = (overClose || index >= 0 || lines.Count == 1) ? Cursors.Hand : Cursors.Default;
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (hoverIndex != -1 || closeHover)
            {
                hoverIndex = -1;
                closeHover = false;
                Invalidate();
            }
            Cursor = Cursors.Default;
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && Visible)
            {
                if (CloseButtonRect.Contains(e.Location) && !dismissing)
                {
                    closeHover = false;
                    BeginDismiss();
                    base.OnMouseClick(e);
                    return;
                }
                if (!swiping && !dismissing)
                {
                    int index = RowIndexAt(e.Location);
                    if (index < 0 && lines.Count == 1) index = 0;               // одна строка — вся плашка
                    if (index < 0 && lines.Count > 1) index = lines.Count - 1;  // несколько — последняя
                    if (index >= 0) InvokeEntry(index);
                }
            }
            base.OnMouseClick(e);
        }

        static GraphicsPath Rounded(Rectangle rect, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, radius, radius, 180, 90);
            path.AddArc(rect.Right - radius, rect.Y, radius, radius, 270, 90);
            path.AddArc(rect.Right - radius, rect.Bottom - radius, radius, radius, 0, 90);
            path.AddArc(rect.X, rect.Bottom - radius, radius, radius, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (LinearGradientBrush brush = new LinearGradientBrush(ClientRectangle,
                       Notifications.Accent, Notifications.AccentDark, 90f))
                g.FillRectangle(brush, ClientRectangle);

            if (icon != null)
            {
                try { g.DrawIcon(icon, new Rectangle(Pad, Pad, IconBox, IconBox)); }
                catch { }
            }

            TextRenderer.DrawText(g, Notifications.Title, titleFont,
                new Rectangle(TextLeft, Pad, TitleWidth, TitleHeight), Color.White,
                TextFormatFlags.NoPrefix);

            int y = RowTopOffset;
            int timeW = TimeWidth;
            const TextFormatFlags timeFlags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            int mainTimeW = MeasureTextWidth(g, "00:00:00", timeFont);
            int msWidth = MeasureTextWidth(g, ".000", timeMsFont);
            int msOffset = Math.Max(0, (timeFont.Height - timeMsFont.Height) / 2);
            DateTime now = DateTime.Now;
            for (int i = 0; i < lines.Count; i++)
            {
                Entry en = lines[i];
                bool rowHot = i == hoverIndex;
                bool rowFlash = i == flashIndex && now < flashUntil;
                int flashShift = 0;
                int flashAlpha = 0;
                if (rowFlash)
                {
                    double progress = Math.Max(0.0, Math.Min(1.0,
                        (now - flashUntil.AddMilliseconds(-300)).TotalMilliseconds / 300.0));
                    flashShift = (int)Math.Round(3.0 * Math.Sin(Math.PI * progress));
                    flashAlpha = (int)Math.Round(90.0 * (1.0 - progress));
                }
                if (rowHot || rowFlash)
                {
                    Rectangle hot = new Rectangle(Pad, y + flashShift,
                        Notifications.Width - 2 * Pad, en.Height);
                    using (GraphicsPath path = Rounded(hot, 8))
                    {
                        if (rowHot)
                        {
                            using (SolidBrush brush = new SolidBrush(Color.FromArgb(48, 255, 255, 255)))
                                g.FillPath(brush, path);
                        }
                        if (rowFlash && flashAlpha > 0)
                        {
                            using (SolidBrush brush = new SolidBrush(Color.FromArgb(flashAlpha, 255, 255, 255)))
                                g.FillPath(brush, path);
                        }
                    }
                }
                TextRenderer.DrawText(g, en.Time, timeFont,
                    new Rectangle(Pad, y + flashShift, mainTimeW + 4, en.Height), Notifications.TimeColor,
                    timeFlags | TextFormatFlags.VerticalCenter);
                TextRenderer.DrawText(g, en.Ms, timeMsFont,
                    new Rectangle(Pad + mainTimeW + TimeMsGap, y + flashShift + msOffset,
                        msWidth + 2, en.Height), Notifications.TimeColor,
                    timeFlags | TextFormatFlags.VerticalCenter);
                int textLeft = Pad + timeW;
                TextRenderer.DrawText(g, en.Text, lineFont,
                    new Rectangle(textLeft, y + flashShift, Notifications.Width - textLeft - Pad, en.Height),
                    Notifications.TextColor,
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                y += en.Height;
            }

            // Кнопка закрытия в правом верхнем углу: белый крестик,
            // при наведении — полупрозрачная светлая подложка.
            Rectangle closeRect = CloseButtonRect;
            if (closeHover)
            {
                using (GraphicsPath closePath = Rounded(closeRect, 8))
                using (SolidBrush closeBrush = new SolidBrush(Color.FromArgb(72, 255, 255, 255)))
                    g.FillPath(closeBrush, closePath);
            }
            float cInset = 8.5f;
            using (Pen closePen = new Pen(Color.White, closeHover ? 2.2f : 1.9f))
            {
                closePen.StartCap = LineCap.Round;
                closePen.EndCap = LineCap.Round;
                g.DrawLine(closePen,
                    closeRect.Left + cInset, closeRect.Top + cInset,
                    closeRect.Right - cInset, closeRect.Bottom - cInset);
                g.DrawLine(closePen,
                    closeRect.Left + cInset, closeRect.Bottom - cInset,
                    closeRect.Right - cInset, closeRect.Top + cInset);
            }

            // Таймерное затенение поверх содержимого: слева направо растёт
            // прямоугольник с небольшой чёрной полупрозрачностью. Он рисуется
            // последним, поэтому постепенно приглушает и текст, и иконку.
            // При наведении timeoutShade плавно уменьшается к нулю (см.
            // UpdateTimeoutShade), то есть затенение откатывается вправо-влево.
            if (timeoutShade > 0.001 && Notifications.TimeoutShadeAlpha > 0)
            {
                int shadeWidth = (int)Math.Round(ClientRectangle.Width * timeoutShade);
                int shadeAlpha = Math.Max(0, Math.Min(255, Notifications.TimeoutShadeAlpha));
                if (shadeWidth > 0 && shadeAlpha > 0)
                {
                    using (SolidBrush shade = new SolidBrush(Color.FromArgb(shadeAlpha, 0, 0, 0)))
                        g.FillRectangle(shade, 0, 0, shadeWidth, ClientRectangle.Height);
                }
            }
        }

        static class Native
        {
            [StructLayout(LayoutKind.Sequential)]
            public struct RECT { public int Left, Top, Right, Bottom; }

            public delegate bool EnumProc(IntPtr hwnd, IntPtr param);

            [DllImport("user32.dll")]
            public static extern bool EnumWindows(EnumProc callback, IntPtr param);
            [DllImport("user32.dll")]
            public static extern bool IsWindowVisible(IntPtr hwnd);
            [DllImport("user32.dll")]
            public static extern int GetWindowLong(IntPtr hwnd, int index);
            [DllImport("user32.dll")]
            public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
            [DllImport("user32.dll")]
            public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

            [DllImport("user32.dll")]
            public static extern short GetAsyncKeyState(int vKey);
        }
    }
}
