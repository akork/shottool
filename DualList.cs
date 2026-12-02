// Двухколоночный список последних файлов — самостоятельный модуль для иконки в трее.
//
// Модуль ничего не знает о ShotTool: наружу отдаются списки файлов, каталоги для заголовков
// и обработчики событий. Его можно скопировать в другой проект вместе с этим файлом.
//
// Пример использования:
//   DualListControl list = new DualListControl();
//   list.LeftFiles  = new List<string> { @"C:\shots\a.png" };
//   list.RightFiles = new List<string> { @"C:\Downloads\b.png" };
//   list.RowCount   = 10;                 // строк в каждой колонке (по умолчанию 10)
//   list.Hover = path => ShowPreview(path);      // наведение: путь или null
//   list.Open  = (path, fromLeft) => OpenFile(path, fromLeft);
//   list.Copy  = path => CopyFile(path);         // удержание левой кнопки
//   list.LeftHeaderClick  = () => OpenFolder(@"C:\shots");
//   list.RightHeaderClick = () => OpenFolder(@"C:\Downloads");
//   list.Measure();                        // рассчитывает и запоминает размер
//   host.Controls.Add(list); host.ClientSize = list.Size; host.Show();
//
// Поведение:
//   * свежие файлы внизу (номер времени уменьшается к низу), строки-пустышки выравнивают колонки;
//   * наведение на строку подсвечивает её и вызывает Hover(path);
//   * наведение на поле времени показывает пустую галочку, клик по нему выбирает файл;
//   * перетаскивание нескольких выбранных файлов отдаёт все выбранные плюс файл, с которого начали;
//   * удержание левой кнопки ~600 мс вызывает Copy(path).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

/// <summary>Скруглённый прямоугольник: используется для рамки окна и обрезки углов превью.</summary>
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
    /// <summary>Две колонки последних файлов с номерами-возрастом, превью и мультивыбором.</summary>
    sealed class DualListControl : Control
    {
        // --- Данные ---

        public List<string> LeftFiles = new List<string>();
        public List<string> RightFiles = new List<string>();
        public string LeftHeader = "Скриншоты";
        public string RightHeader = "Загрузки";
        public string LeftFolder = "";
        public string RightFolder = "";

        /// <summary>Строк в каждой колонке; недостающие строки рисуются пустыми.</summary>
        public int RowCount = 10;

        /// <summary>Выбранные файлы (галочки в поле времени).</summary>
        public readonly HashSet<string> Selected = new HashSet<string>();

        // --- Обработчики ---

        /// <summary>Наведение на строку; null — курсор ушёл со строк.</summary>
        public Action<string> Hover;

        /// <summary>Клик по файлу; второй аргумент — true для левой колонки.</summary>
        public Action<string, bool> Open;

        /// <summary>Удержание на файле или клик по заголовку.</summary>
        public Action<string> Copy;

        public Action LeftHeaderClick;
        public Action RightHeaderClick;

        // --- Геометрия ---

        const int NumWidth = 44;     // ширина поля времени/галочки
        const int Gap = 0;           // промежуток между колонками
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
        int pressIndex = -1;
        bool pressedCheckbox;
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

        /// <summary>Рассчитывает ширину колонок по именам файлов и задаёт размер контрола.</summary>
        public void Measure()
        {
            using (Graphics g = CreateGraphics())
            {
                int w = 200;
                foreach (string f in LeftFiles) w = Math.Max(w, (int)g.MeasureString(Path.GetFileName(f), font).Width + NumWidth + 20);
                foreach (string f in RightFiles) w = Math.Max(w, (int)g.MeasureString(Path.GetFileName(f), font).Width + NumWidth + 20);
                colW = Math.Min(430, Math.Max(240, w));
            }
            Size = new Size(colW * 2 + Gap, headerH + RowCount * rowH);
        }

        // --- Индексация строк ---

        /// <summary>Индекс строки под курсором: 0..RowCount-1 — левая колонка, далее правая; -1 — вне строк.</summary>
        int HitTest(Point p)
        {
            if (p.Y < headerH) return -1;
            int row = (p.Y - headerH) / rowH;
            if (row < 0 || row >= RowCount) return -1;
            if (p.X < colW) return row;
            if (p.X >= colW + Gap) return RowCount + row;
            return -1;
        }

        /// <summary>Точка внутри поля времени/галочки указанной строки.</summary>
        bool InNumCell(Point p, int idx)
        {
            if (idx < 0) return false;
            if (idx < RowCount) return p.X < NumWidth;
            return p.X >= colW + Gap && p.X < colW + Gap + NumWidth;
        }

        /// <summary>Файл строки или null для пустой строки.</summary>
        string PathAt(int idx)
        {
            if (idx < 0) return null;
            if (idx < RowCount)
            {
                int fi = RowCount - 1 - idx;
                return fi < LeftFiles.Count ? LeftFiles[fi] : null;
            }
            int j = idx - RowCount;
            int fj = RowCount - 1 - j;
            return fj < RightFiles.Count ? RightFiles[fj] : null;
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

        // --- Отрисовка ---

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(SystemColors.Menu);
            DrawColumn(g, 0, LeftHeader, LeftFiles, 0, 0);
            DrawColumn(g, colW + Gap, RightHeader, RightFiles, RowCount, 1);

            // Рамка окна по скруглённому контуру; радиус совпадает со скруглением формы.
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen border = new Pen(Color.FromArgb(255, 140, 40, 40), 3))
            using (GraphicsPath round = Rounded.Rect(1.5f, 1.5f, Width - 3, Height - 3, 16.5f))
            {
                g.DrawPath(border, round);
            }

            // Тонкий разделитель ровно по стыку колонок.
            using (Brush sep = new SolidBrush(Color.FromArgb(190, 190, 190))) g.FillRectangle(sep, colW, 0, 2, Height);
        }

        void DrawColumn(Graphics g, int x, string header, List<string> files, int baseIndex, int headerIndex)
        {
            // Заголовок-кнопка: жирный, при наведении подсвечивается.
            Rectangle headerRect = new Rectangle(x, 0, colW, headerH);
            bool headHover = headerHover == headerIndex;
            using (Brush hb = new SolidBrush(headHover ? Color.FromArgb(255, 214, 220, 236) : Color.FromArgb(232, 232, 232)))
                g.FillRectangle(hb, headerRect);
            TextRenderer.DrawText(g, header, headerFont, new Rectangle(x + 8, 0, colW - 12, headerH), SystemColors.MenuText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            using (Pen pen = new Pen(Color.FromArgb(210, 210, 210))) g.DrawLine(pen, x, headerH - 1, x + colW, headerH - 1);

            for (int i = 0; i < RowCount; i++)
            {
                Rectangle r = new Rectangle(x, headerH + i * rowH, colW, rowH);
                int idx = baseIndex + i;
                bool hover = idx == hoverIndex;
                if (hover) using (Brush hb = new SolidBrush(SystemColors.Highlight)) g.FillRectangle(hb, r);
                else if (i % 2 == 1) using (Brush hb = new SolidBrush(Color.FromArgb(247, 247, 247))) g.FillRectangle(hb, r);

                Rectangle numRect = new Rectangle(x + 4, r.Top, NumWidth - 4, rowH);
                using (Brush nb = new SolidBrush(hover ? SystemColors.Highlight : Color.FromArgb(238, 238, 238))) g.FillRectangle(nb, numRect);
                int fileIndex = RowCount - 1 - i;
                string filePath = fileIndex < files.Count ? files[fileIndex] : null;

                if (filePath != null && Selected.Contains(filePath))
                {
                    // Выбранный файл: вместо времени стоит галочка.
                    TextRenderer.DrawText(g, "✓", smallFont, numRect, hover ? SystemColors.HighlightText : Color.FromArgb(70, 130, 70),
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
                else if (idx == hoverCheckbox && filePath != null)
                {
                    // Наведение на поле времени: пустой квадратик для выбора.
                    Rectangle box = new Rectangle(numRect.Left + (numRect.Width - 14) / 2, numRect.Top + (rowH - 14) / 2, 14, 14);
                    using (Pen pb = new Pen(Color.FromArgb(120, 120, 120), 1.6f)) g.DrawRectangle(pb, box);
                }
                else
                {
                    string text = fileIndex < files.Count ? AgeLabel(files[fileIndex]) : "";
                    TextRenderer.DrawText(g, text, smallFont, numRect, hover ? SystemColors.HighlightText : SystemColors.GrayText,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }

                if (filePath != null)
                {
                    Rectangle textRect = new Rectangle(x + NumWidth + 6, r.Top, colW - NumWidth - 10, rowH);
                    TextRenderer.DrawText(g, Path.GetFileName(filePath), font, textRect,
                        hover ? SystemColors.HighlightText : SystemColors.MenuText,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                }
            }
        }

        // --- Мышь ---

        protected override void OnMouseMove(MouseEventArgs e)
        {
            // Заголовки: подсветка и подсказка с путём папки.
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

            // Квадратик выбора на поле времени.
            int idx = HitTest(e.Location);
            int newCheck = (idx >= 0 && InNumCell(e.Location, idx) && PathAt(idx) != null) ? idx : -1;
            if (newCheck != hoverCheckbox)
            {
                hoverCheckbox = newCheck;
                Invalidate();
            }

            // Подсветка строки и превью.
            if (idx != hoverIndex)
            {
                hoverIndex = idx;
                Invalidate();
                if (Hover != null) Hover(PathAt(idx));
            }

            // Перетаскивание: все выбранные плюс файл, с которого начали.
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
                // Клик по заголовку открывает папку.
                if (e.Y < headerH)
                {
                    if (e.X < colW) { if (LeftHeaderClick != null) LeftHeaderClick(); }
                    else if (e.X >= colW + Gap) { if (RightHeaderClick != null) RightHeaderClick(); }
                    return;
                }

                // Клик по полю времени переключает галочку выбора.
                int idx = HitTest(e.Location);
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
            if (pressedCheckbox)
            {
                pressedCheckbox = false;
                base.OnMouseUp(e);
                return;
            }
            if (e.Button == MouseButtons.Left && !dragging && !copied && hoverIndex >= 0)
            {
                string path = PathAt(hoverIndex);
                if (path != null && Open != null) Open(path, hoverIndex < RowCount);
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
}
