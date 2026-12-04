// Многоколоночный список последних файлов — самостоятельный модуль для иконки в трее.
//
// Модуль ничего не знает о приложении: наружу отдаются данные и обработчики, поэтому любое
// действие можно заменить одной строкой в вызывающем коде. Число колонок произвольное;
// средняя колонка визуально приходится на центр окна (если окно отцентровано по иконке).
//
// Данные:
//   list.Columns          — список колонок (ListColumn: Files, Header, Folder, HeaderClick);
//   list.RowCount         — строк в колонке (по умолчанию 10);
//   list.Selected         — выбранные файлы (галочки);
//   list.SetFiles(lists)  — обновить списки с анимацией перестроения.
//
// Обработчики (каждый необязателен; можно подставить любую функцию):
//   Hover(path)             — наведение на строку (path = null, когда курсор ушёл);
//   Open(path, column)      — клик по файлу (column — индекс колонки);
//   Copy(path)              — клик с удержанием (если Reveal не задан);
//   Reveal(path)            — удержание с нажатой кнопкой точпада;
//   TerminalReveal(path)    — tap-and-drag: удержание после быстрого тапа (кнопка не нажата);
//   Delete(path)            — удаление одного файла;
//   DeleteSelected()        — удержание корзины в шапке (0.5 с с прогрессом);
//   SwipeDelete(path)       — свайп влево (по умолчанию Delete);
//   SwipeCopy(path)         — свайп вправо (по умолчанию Copy);
//   PadButtonDown()         — нажата ли физическая кнопка точпада (для различения
//                             удержания и tap-and-drag);
//   Trace(text)             — диагностические строки в лог.
//
// Поведение:
//   * свежие файлы снизу, строки-пустышки выравнивают колонки;
//   * наведение подсвечивает строку и зовёт Hover;
//   * наведение на поле времени показывает квадратик выбора, клик отмечает файл;
//   * клик — Open; удержание — Reveal; tap-and-drag — TerminalReveal;
//   * перетаскивание отдаёт все выбранные файлы плюс тот, с которого начали;
//   * свайп двумя пальцами двигает строку 1:1, с инерцией и сообщением на строке;
//   * корзина в шапке удаляет выбранные (удержание 0.5 с).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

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

namespace ShotTool
{
    /// <summary>Одна колонка списка: файлы, подпись, путь и обработчик клика по заголовку.</summary>
    sealed class ListColumn
    {
        public List<string> Files = new List<string>();
        public string Header = "";
        public string Folder = "";
        public Action HeaderClick;
    }

    /// <summary>Многоколоночный список последних файлов: возраст, превью, мультивыбор, корзина.</summary>
    sealed class DualListControl : Control
    {
        // --- Данные ---

        public List<ListColumn> Columns = new List<ListColumn>();

        /// <summary>Строк в каждой колонке; недостающие строки рисуются пустыми.</summary>
        public int RowCount = 10;

        /// <summary>Выбранные файлы (галочки в поле времени).</summary>
        public readonly HashSet<string> Selected = new HashSet<string>();

        // --- Обработчики ---

        /// <summary>Наведение на строку; null — курсор ушёл со строк.</summary>
        public Action<string> Hover;

        /// <summary>Клик по файлу; второй аргумент — индекс колонки.</summary>
        public Action<string, int> Open;

        /// <summary>Удержание на файле (если Reveal не задан).</summary>
        public Action<string> Copy;

        /// <summary>Клик по корзине справа у файла (оставлен для совместимости).</summary>
        public Action<string> Delete;

        /// <summary>Удержание корзины в шапке: удалить все выбранные файлы.</summary>
        public Action DeleteSelected;

        /// <summary>Долгое нажатие на строке: открыть Проводник с выделением файла.</summary>
        public Action<string> Reveal;

        /// <summary>Тап + второй тап с удержанием: терминал в папке и имя в буфер.</summary>
        public Action<string> TerminalReveal;

        /// <summary>Свайп-удаление (по умолчанию Delete).</summary>
        public Action<string> SwipeDelete;

        /// <summary>Свайп-копирование: без дополнительного уведомления.</summary>
        public Action<string> SwipeCopy;

        /// <summary>Трассировка событий для лога (может быть null).</summary>
        public Action<string> Trace;

        /// <summary>Нажата ли физическая кнопка точпада (false = tap-and-drag).</summary>
        public Func<bool> PadButtonDown;

        // --- Геометрия ---

        const int NumWidth = 44;      // поле времени/галочки
        const int TrashWidth = NumWidth;   // ширина кнопки корзины в шапке
        const int Gap = 0;            // промежуток между колонками
        static readonly Color Accent = Color.FromArgb(140, 40, 40);   // цвет рамки

        static readonly StringFormat CenterText = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter
        };

        static readonly StringFormat LeftText = new StringFormat
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter
        };

        readonly Font font = SystemFonts.MenuFont;
        readonly Font smallFont;
        readonly Font headerFont;
        readonly ToolTip tip = new ToolTip();

        int rowH;
        int headerH;
        int colW;
        int hoverIndex = -1;
        int hoverCheckbox = -1;
        int headerHover = -1;
        int headerTrashHover = -1;
        int pressIndex = -1;
        bool pressedCheckbox;
        Point pressPoint;
        bool dragging;
        bool copied;
        System.Threading.Timer holdTimer;
        Timer trashHoldTimer;
        float trashProgress;
        DateTime lastTapTime = DateTime.MinValue;
        int lastTapRow = -1;

        // Анимация перестроения: смещение каждой строки относительно её места.
        readonly float[] offsets = new float[80];
        Timer animTimer;
        bool animating;

        // Горизонтальный свайп двумя пальцами.
        public float SwipeScale = 1.0f;      // пикселей на единицу колеса (1:1)
        public int SwipeThreshold = 80;      // не используется, порог = ширина колонки
        int swipeIndex = -1;
        float swipeOffset;
        float swipeVelocity;
        DateTime swipeLastMove = DateTime.MinValue;
        Timer swipeIdle;
        Timer swipeBack;
        Timer swipeHold;
        Timer swipeInertia;
        string swipeMessage;
        string swipePendingPath;
        bool swipePendingDelete;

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

        int ColumnCount
        {
            get { return Math.Max(1, Columns.Count); }
        }

        /// <summary>Рассчитывает ширину колонок по именам файлов и задаёт размер контрола.</summary>
        public void Measure()
        {
            using (Graphics g = CreateGraphics())
            {
                int w = 200;
                foreach (ListColumn column in Columns)
                {
                    foreach (string f in column.Files)
                        w = Math.Max(w, (int)g.MeasureString(Path.GetFileName(f), font).Width + NumWidth + 20);
                }
                colW = Math.Min(430, Math.Max(240, w));
            }
            Size = new Size(colW * ColumnCount + Gap * (ColumnCount - 1), headerH + RowCount * rowH);
        }

        /// <summary>Заменяет списки с анимацией: строки съезжают, новые файлы въезжают сверху.</summary>
        public void SetFiles(params List<string>[] lists)
        {
            // Свайп-состояние сбрасываем при смене данных.
            swipeOffset = 0;
            swipeIndex = -1;
            if (swipeIdle != null) swipeIdle.Stop();
            if (swipeBack != null) swipeBack.Stop();
            if (swipeHold != null) swipeHold.Stop();
            if (swipeInertia != null) swipeInertia.Stop();
            swipeVelocity = 0;
            swipeMessage = null;
            swipePendingPath = null;

            for (int i = 0; i < offsets.Length; i++) offsets[i] = 0;

            int count = Math.Min(lists.Length, Columns.Count);
            for (int c = 0; c < count; c++)
            {
                List<string> oldFiles = new List<string>(Columns[c].Files);
                Columns[c].Files = lists[c];
                AnimateColumn(oldFiles, lists[c], c * RowCount);
            }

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

        // --- Индексация строк ---

        /// <summary>Глобальный индекс строки: колонка * RowCount + строка; -1 — вне строк.</summary>
        int HitTest(Point p)
        {
            if (animating) return -1;
            if (p.Y < headerH) return -1;
            int row = (p.Y - headerH) / rowH;
            if (row < 0 || row >= RowCount) return -1;

            for (int c = 0; c < ColumnCount; c++)
            {
                int left = c * (colW + Gap);
                if (p.X >= left && p.X < left + colW) return c * RowCount + row;
            }
            return -1;
        }

        /// <summary>Точка внутри поля времени/галочки указанной строки.</summary>
        bool InNumCell(Point p, int idx)
        {
            if (idx < 0) return false;
            int column = idx / RowCount;
            int left = column * (colW + Gap);
            return p.X >= left && p.X < left + NumWidth;
        }

        /// <summary>Файл строки или null для пустой строки.</summary>
        string PathAt(int idx)
        {
            if (idx < 0) return null;
            int column = idx / RowCount;
            int row = idx % RowCount;
            if (column < 0 || column >= Columns.Count) return null;

            int fileIndex = RowCount - 1 - row;
            List<string> files = Columns[column].Files;
            return fileIndex < files.Count ? files[fileIndex] : null;
        }

        /// <summary>Возраст файла в виде 05m, 12h, 03d, 02M, 01y.</summary>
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

        // --- Свайп двумя пальцами ---

        /// <summary>Сдвигает строку под курсором за пальцами; за порогом — удаление (влево) или копирование (вправо).</summary>
        public void ApplyHorizontalWheel(int delta)
        {
            if (animating) return;

            Point cursor = PointToClient(Cursor.Position);
            int idx = HitTest(cursor);
            if (idx < 0 || PathAt(idx) == null) return;

            if (swipeIndex != idx)
            {
                swipeIndex = idx;
                swipeOffset = 0;
            }

            swipeOffset -= delta * SwipeScale;   // физическое влево = отрицательное смещение
            swipeOffset = Math.Max(-colW, Math.Min(colW, swipeOffset));

            if (Math.Abs(swipeOffset) >= colW)
            {
                BeginSwipeAction();
                Invalidate();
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

        /// <summary>Придвижение двумя пальцами: dx в пикселях (сырой точпад).</summary>
        public void ApplySwipeDelta(int dx)
        {
            if (animating) return;

            Point cursor = PointToClient(Cursor.Position);
            int idx = HitTest(cursor);
            if (idx < 0 || PathAt(idx) == null) return;

            if (swipeIndex != idx)
            {
                swipeIndex = idx;
                swipeOffset = 0;
            }

            DateTime now = DateTime.Now;
            double dt = swipeLastMove == DateTime.MinValue ? 15 : Math.Max(1, (now - swipeLastMove).TotalMilliseconds);
            swipeLastMove = now;
            float instant = (float)(dx / dt * 15.0);
            swipeVelocity = swipeVelocity * 0.6f + instant * 0.4f;

            swipeOffset = Math.Max(-colW, Math.Min(colW, swipeOffset + dx));

            // Пока пальцы на тачпаде, действие не запускаем — только доводим строку.
            if (swipeInertia != null) swipeInertia.Stop();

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

        /// <summary>Пальцы подняты: решаем — действие, инерция или возврат.</summary>
        public void EndSwipe()
        {
            if (swipeIndex < 0) return;
            if (swipeMessage != null) return;

            if (Math.Abs(swipeOffset) >= colW)
            {
                BeginSwipeAction();
                return;
            }

            if (Math.Abs(swipeVelocity) > 5f)
            {
                StartInertia();
                return;
            }

            StartSwipeReturn();
        }

        void SwipeIdleTick(object sender, EventArgs e)
        {
            swipeIdle.Stop();
            if (swipeIndex < 0) return;

            string path = PathAt(swipeIndex);
            if (path == null) { StartSwipeReturn(); return; }

            if (Math.Abs(swipeOffset) >= colW)
            {
                BeginSwipeAction();
                return;
            }

            StartSwipeReturn();
        }

        /// <summary>Показывает сообщение на строке и через секунду выполняет действие.</summary>
        void BeginSwipeAction()
        {
            if (swipeMessage != null) return;

            string path = PathAt(swipeIndex);
            if (path == null) return;

            swipePendingPath = path;
            swipePendingDelete = swipeOffset < 0;
            swipeMessage = swipePendingDelete ? "Файл удалён" : "Скопировано в буфер";
            if (Trace != null) Trace("swipe armed delete=" + swipePendingDelete + " path=" + Path.GetFileName(path));

            if (swipeIdle != null) swipeIdle.Stop();
            if (swipeHold == null)
            {
                swipeHold = new Timer();
                swipeHold.Interval = 1000;
                swipeHold.Tick += SwipeHoldTick;
            }
            swipeHold.Stop();
            swipeHold.Start();
            Invalidate();
        }

        void SwipeHoldTick(object sender, EventArgs e)
        {
            swipeHold.Stop();

            string path = swipePendingPath;
            bool delete = swipePendingDelete;
            if (Trace != null) Trace("swipe fired delete=" + delete + " path=" + (path == null ? "null" : Path.GetFileName(path)));
            swipePendingPath = null;
            swipeMessage = null;
            Invalidate();

            if (!string.IsNullOrEmpty(path))
            {
                if (delete) { if (SwipeDelete != null) SwipeDelete(path); else if (Delete != null) Delete(path); }
                else { if (SwipeCopy != null) SwipeCopy(path); else if (Copy != null) Copy(path); }
            }

            StartSwipeReturn();
        }

        /// <summary>Плавно возвращает строку на место.</summary>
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
                swipeBack.Stop();
            }
            Invalidate();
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
            swipeOffset += swipeVelocity;
            swipeVelocity *= 0.86f;

            if (Math.Abs(swipeOffset) >= colW)
            {
                swipeOffset = Math.Sign(swipeOffset) * colW;
                swipeVelocity = 0;
                swipeInertia.Stop();
                BeginSwipeAction();
                return;
            }

            if (Math.Abs(swipeVelocity) < 1.5f)
            {
                swipeVelocity = 0;
                swipeInertia.Stop();
                StartSwipeReturn();
                return;
            }

            Invalidate();
        }

        // --- Отрисовка ---

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(SystemColors.Menu);

            for (int c = 0; c < ColumnCount; c++)
            {
                ListColumn column = CoversColumn(c);
                DrawHeader(g, c * (colW + Gap), column == null ? "" : column.Header, c);
            }

            // Корзина в левом верхнем углу окна.
            DrawHeaderTrash(g);

            // Строки рисуем с обрезкой по телу списка.
            GraphicsState state = g.Save();
            g.SetClip(new Rectangle(0, headerH, Width, Height - headerH));
            for (int c = 0; c < ColumnCount; c++)
            {
                ListColumn column = CoversColumn(c);
                DrawRows(g, c * (colW + Gap), column == null ? new List<string>() : column.Files, c * RowCount);
            }
            g.Restore(state);

            // Рамка окна по скруглённому контуру.
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen border = new Pen(Color.FromArgb(255, Accent.R, Accent.G, Accent.B), 3))
            using (GraphicsPath round = Rounded.Rect(1.5f, 1.5f, Width - 3, Height - 3, 16.5f))
            {
                g.DrawPath(border, round);
            }

            // Тонкие разделители ровно по стыкам колонок.
            using (Brush sep = new SolidBrush(Color.FromArgb(190, 190, 190)))
            {
                for (int c = 1; c < ColumnCount; c++)
                {
                    g.FillRectangle(sep, c * (colW + Gap) - 1, 0, 2, Height);
                }
            }
        }

        ListColumn CoversColumn(int index)
        {
            return index >= 0 && index < Columns.Count ? Columns[index] : null;
        }

        void DrawHeader(Graphics g, int x, string header, int headerIndex)
        {
            Rectangle headerRect = new Rectangle(x, 0, colW, headerH);
            bool headHover = headerHover == headerIndex;
            using (Brush hb = new SolidBrush(headHover ? Color.FromArgb(255, 214, 220, 236) : Color.FromArgb(232, 232, 232)))
                g.FillRectangle(hb, headerRect);
            TextRenderer.DrawText(g, header, headerFont, new Rectangle(x, 0, colW, headerH), SystemColors.MenuText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            using (Pen pen = new Pen(Color.FromArgb(210, 210, 210))) g.DrawLine(pen, x, headerH - 1, x + colW, headerH - 1);
        }

        /// <summary>Корзина в левом верхнем углу: удаляет все выбранные файлы.</summary>
        void DrawHeaderTrash(Graphics g)
        {
            Rectangle zone = new Rectangle(0, 0, TrashWidth, headerH);
            bool hover = headerTrashHover == 1;
            if (hover || trashProgress > 0)
            {
                using (Brush b = new SolidBrush(Color.FromArgb(40, Accent.R, Accent.G, Accent.B))) g.FillRectangle(b, zone);
            }

            if (trashProgress > 0)
            {
                int barWidth = (int)(zone.Width * Math.Min(1f, trashProgress));
                using (Brush b = new SolidBrush(Accent)) g.FillRectangle(b, zone.Left, zone.Bottom - 4, barWidth, 4);
            }

            using (Pen sep = new Pen(Color.FromArgb(205, 205, 205))) g.DrawLine(sep, zone.Right, 0, zone.Right, headerH);

            int size = hover ? 19 : 16;
            int x = zone.Left + (zone.Width - size) / 2;
            int y = zone.Top + (zone.Height - size) / 2;
            Color color = hover ? Accent : Color.FromArgb(190, 140, 40, 40);

            using (Pen pen = new Pen(color, 1.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, x + 2, y + 4, x + size - 2, y + 4);
                g.DrawLine(pen, x + 6, y + 2, x + size - 6, y + 2);
                g.DrawRectangle(pen, x + 4, y + 5, size - 8, size - 6);
                g.DrawLine(pen, x + 7, y + 8, x + 7, y + size - 4);
                g.DrawLine(pen, x + size - 7, y + 8, x + size - 7, y + size - 4);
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
                if (hover) using (Brush hb = new SolidBrush(SystemColors.Highlight)) g.FillRectangle(hb, r);
                else if (i % 2 == 1) using (Brush hb = new SolidBrush(Color.FromArgb(247, 247, 247))) g.FillRectangle(hb, r);

                int fileIndex = RowCount - 1 - i;
                string filePath = fileIndex < files.Count ? files[fileIndex] : null;

                // Сдвиг строки за пальцами; в освободившейся полосе — крупная иконка действия.
                int cs = (idx == swipeIndex) ? (int)Math.Round(swipeOffset) : 0;
                if (cs != 0 && filePath != null)
                {
                    string message = idx == swipeIndex ? swipeMessage : null;
                    if (cs < 0) DrawSwipeAction(g, new Rectangle(r.Right + cs, r.Top, -cs, rowH), true, message);
                    else DrawSwipeAction(g, new Rectangle(r.Left, r.Top, cs, rowH), false, message);
                }

                GraphicsState state = g.Save();
                g.SetClip(r);

                // Поле времени или галочка выбора.
                Rectangle numRect = new Rectangle(x + 4 + cs, r.Top, NumWidth - 4, rowH);
                using (Brush nb = new SolidBrush(hover ? SystemColors.Highlight : Color.FromArgb(238, 238, 238))) g.FillRectangle(nb, numRect);

                if (filePath != null && Selected.Contains(filePath))
                {
                    using (Brush mark = new SolidBrush(hover ? SystemColors.HighlightText : Accent))
                    {
                        g.DrawString("✓", smallFont, mark, numRect, CenterText);
                    }
                }
                else if (idx == hoverCheckbox && filePath != null)
                {
                    Rectangle box = new Rectangle(numRect.Left + (numRect.Width - 16) / 2, numRect.Top + (rowH - 16) / 2, 16, 16);
                    using (Brush fill = new SolidBrush(Color.FromArgb(40, Accent.R, Accent.G, Accent.B)))
                    using (Pen pb = new Pen(Accent, 2f))
                    {
                        g.FillRectangle(fill, box);
                        g.DrawRectangle(pb, box);
                    }
                }
                else
                {
                    string text = fileIndex < files.Count ? AgeLabel(files[fileIndex]) : "";
                    using (Brush age = new SolidBrush(hover ? SystemColors.HighlightText : SystemColors.GrayText))
                    {
                        g.DrawString(text, smallFont, age, numRect, CenterText);
                    }
                }

                if (filePath != null)
                {
                    Rectangle textRect = new Rectangle(x + NumWidth + 6 + cs, r.Top, colW - NumWidth - 10, rowH);
                    using (Brush nameBrush = new SolidBrush(hover ? SystemColors.HighlightText : SystemColors.MenuText))
                    {
                        g.DrawString(Path.GetFileName(filePath), font, nameBrush, textRect, LeftText);
                    }
                }

                g.Restore(state);
            }
        }

        /// <summary>Цветная полоса с крупной иконкой действия при свайпе.</summary>
        void DrawSwipeAction(Graphics g, Rectangle area, bool delete, string message)
        {
            Color tint = delete ? Color.FromArgb(214, 45, 45) : Color.FromArgb(46, 160, 90);
            using (Brush b = new SolidBrush(tint)) g.FillRectangle(b, area);

            if (!string.IsNullOrEmpty(message))
            {
                TextRenderer.DrawText(g, message, headerFont, area, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }

            int size = Math.Min(30, Math.Min(area.Width - 8, rowH - 8));
            if (size < 12) return;

            int px = area.Left + (area.Width - size) / 2;
            int py = area.Top + (rowH - size) / 2;
            using (Pen pen = new Pen(Color.White, Math.Max(1.8f, size / 9f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;

                if (delete)
                {
                    g.DrawLine(pen, px + size * 0.2f, py + size * 0.28f, px + size * 0.8f, py + size * 0.28f);
                    g.DrawLine(pen, px + size * 0.4f, py + size * 0.16f, px + size * 0.6f, py + size * 0.16f);
                    g.DrawRectangle(pen, px + size * 0.28f, py + size * 0.34f, size * 0.44f, size * 0.5f);
                    g.DrawLine(pen, px + size * 0.43f, py + size * 0.42f, px + size * 0.43f, py + size * 0.76f);
                    g.DrawLine(pen, px + size * 0.57f, py + size * 0.42f, px + size * 0.57f, py + size * 0.76f);
                }
                else
                {
                    g.DrawRectangle(pen, px + size * 0.2f, py + size * 0.22f, size * 0.4f, size * 0.5f);
                    g.DrawRectangle(pen, px + size * 0.42f, py + size * 0.4f, size * 0.4f, size * 0.5f);
                }
            }
        }

        // --- Мышь ---

        protected override void OnMouseMove(MouseEventArgs e)
        {
            // Корзина в шапке.
            int trashState = (e.Y < headerH && e.X < TrashWidth) ? 1 : -1;
            if (trashState != headerTrashHover)
            {
                headerTrashHover = trashState;
                Invalidate();
                if (trashState == 1) tip.Show("Держите 0.5 с — удалить выбранные файлы", this, e.X + 14, e.Y + 16, 3000);
                if (trashState != 1) StopTrashHold();
            }

            // Заголовки колонок: подсветка и подсказка с путём папки.
            int newHeader = -1;
            if (e.Y < headerH)
            {
                for (int c = 0; c < ColumnCount; c++)
                {
                    int left = c * (colW + Gap);
                    if (e.X >= left && e.X < left + colW) { newHeader = c; break; }
                }
            }
            if (newHeader != headerHover)
            {
                headerHover = newHeader;
                Invalidate();
                if (newHeader >= 0)
                {
                    ListColumn column = CoversColumn(newHeader);
                    tip.Show("Открыть папку: " + (column == null ? "" : column.Folder), this, e.X + 14, e.Y + 14, 3000);
                }
                else tip.Hide(this);
            }

            int idx = HitTest(e.Location);

            int newCheck = (idx >= 0 && InNumCell(e.Location, idx) && PathAt(idx) != null) ? idx : -1;
            if (newCheck != hoverCheckbox)
            {
                hoverCheckbox = newCheck;
                Invalidate();
            }

            if (idx != hoverIndex)
            {
                CancelSwipeOnLeave();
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
                    List<string> files = new List<string>();
                    if (Selected.Count > 0)
                    {
                        if (!Selected.Contains(path)) files.Add(path);
                        foreach (string sel in Selected)
                        {
                            if (!files.Contains(sel)) files.Add(sel);
                        }
                    }
                    else
                    {
                        files.Add(path);
                    }

                    try { DoDragDrop(new DataObject(DataFormats.FileDrop, files.ToArray()), DragDropEffects.Copy); }
                    catch { }
                }
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                // Заголовок: корзина удаляет выбранные, остальное открывает папку.
                if (e.Y < headerH)
                {
                    if (headerTrashHover == 1) { StartTrashHold(); return; }
                    for (int c = 0; c < ColumnCount; c++)
                    {
                        int left = c * (colW + Gap);
                        if (e.X >= left && e.X < left + colW)
                        {
                            ListColumn column = CoversColumn(c);
                            if (column != null && column.HeaderClick != null) column.HeaderClick();
                            return;
                        }
                    }
                    return;
                }

                int idx = HitTest(e.Location);
                if (Trace != null) Trace("down idx=" + idx + " hover=" + hoverIndex + " tapRow=" + lastTapRow + " dt=" + (DateTime.Now - lastTapTime).TotalMilliseconds.ToString("0"));

                // Поле времени: переключить галочку выбора.
                if (idx >= 0 && InNumCell(e.Location, idx) && PathAt(idx) != null)
                {
                    string pth = PathAt(idx);
                    if (Selected.Contains(pth)) Selected.Remove(pth);
                    else Selected.Add(pth);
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
                    bool chained = lastTapRow == pressIndex &&
                                   (DateTime.Now - lastTapTime).TotalMilliseconds < 400;
                    lastTapRow = -1;

                    holdTimer = new System.Threading.Timer(delegate
                    {
                        if (dragging) return;
                        copied = true;
                        bool physical = PadButtonDown == null || PadButtonDown();
                        if (Trace != null) Trace("hold idx=" + pressIndex + " chained=" + chained + " physical=" + physical + " path=" + Path.GetFileName(path));

                        if (chained || !physical)
                        {
                            if (TerminalReveal != null) TerminalReveal(path);
                        }
                        else if (Reveal != null) Reveal(path);
                    }, null, 600, System.Threading.Timeout.Infinite);
                }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            StopTrashHold();
            StopHold();
            if (Trace != null) Trace("up btn=" + e.Button + " hover=" + hoverIndex + " press=" + pressIndex + " copied=" + copied + " drag=" + dragging);

            // Правый клик (два пальца на точпаде) — терминал в папке файла и имя в буфер.
            if (e.Button == MouseButtons.Right && hoverIndex >= 0)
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
                    if (path != null && Open != null) Open(path, hoverIndex / RowCount);
                }
            }

            pressIndex = -1;
            dragging = false;
            base.OnMouseUp(e);
        }

        /// <summary>Отменяет активный свайп и плавно возвращает строку.</summary>
        void CancelSwipeOnLeave()
        {
            if (swipeIndex < 0) return;

            // Действие уже взведено (показано сообщение) — уход курсора его не отменяет.
            if (swipeMessage != null) return;
            if (swipeOffset == 0) return;

            if (swipeIdle != null) swipeIdle.Stop();
            if (swipeHold != null) swipeHold.Stop();
            if (swipeInertia != null) swipeInertia.Stop();
            swipeVelocity = 0;
            swipePendingPath = null;
            swipeMessage = null;
            StartSwipeReturn();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            CancelSwipeOnLeave();
            base.OnMouseLeave(e);
        }

        // --- Корзина в шапке ---

        void StartTrashHold()
        {
            trashProgress = 0;
            if (trashHoldTimer == null)
            {
                trashHoldTimer = new Timer();
                trashHoldTimer.Interval = 15;
                trashHoldTimer.Tick += TrashHoldTick;
            }
            trashHoldTimer.Start();
            Invalidate();
        }

        void TrashHoldTick(object sender, EventArgs e)
        {
            trashProgress += 15f / 500f;
            if (trashProgress >= 1f)
            {
                trashProgress = 0;
                trashHoldTimer.Stop();
                if (DeleteSelected != null) DeleteSelected();
                Invalidate();
                return;
            }
            Invalidate();
        }

        void StopTrashHold()
        {
            if (trashHoldTimer != null) trashHoldTimer.Stop();
            if (trashProgress != 0)
            {
                trashProgress = 0;
                Invalidate();
            }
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
                if (animTimer != null) { animTimer.Stop(); animTimer.Dispose(); }
                if (swipeIdle != null) { swipeIdle.Stop(); swipeIdle.Dispose(); }
                if (swipeBack != null) { swipeBack.Stop(); swipeBack.Dispose(); }
                if (swipeHold != null) { swipeHold.Stop(); swipeHold.Dispose(); }
                if (swipeInertia != null) { swipeInertia.Stop(); swipeInertia.Dispose(); }
                if (trashHoldTimer != null) { trashHoldTimer.Stop(); trashHoldTimer.Dispose(); }
                tip.Dispose();
                headerFont.Dispose();
                smallFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
