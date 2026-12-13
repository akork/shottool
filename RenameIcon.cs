using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

/// <summary>Ten small rename glyphs. Each sprite is centred by its visible pixels.</summary>
static class RenameIcon
{
    public const int Count = 10;
    static readonly Color TileColor = Color.FromArgb(124, 58, 237);
    static readonly Dictionary<string, Bitmap> cache = new Dictionary<string, Bitmap>();

    public static void Draw(Graphics g, int index, Rectangle area, Color color)
    {
        int size = Math.Min(area.Width, area.Height);
        if (size < 6) return;
        Bitmap sprite = GetSprite(index, size, color);
        g.DrawImage(sprite, area.Left + (area.Width - size) / 2, area.Top + (area.Height - size) / 2, size, size);
    }

    public static Bitmap GetSprite(int index, int size, Color color)
    {
        index = Math.Max(0, Math.Min(Count - 1, index));
        size = Math.Max(8, size);
        string key = "s:" + index + ":" + size + ":" + color.ToArgb();
        Bitmap cached;
        if (cache.TryGetValue(key, out cached)) return cached;

        using (var raw = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(raw))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                DrawRaw(g, index, new Rectangle(0, 0, size, size), color);
            }
            Rectangle b = AlphaBounds(raw);
            var result = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(result))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.DrawImage(raw, (size - b.Width) / 2 - b.Left, (size - b.Height) / 2 - b.Top);
            }
            cache[key] = result;
            return result;
        }
    }

    public static Bitmap GetTile(int index, int size)
    {
        index = Math.Max(0, Math.Min(Count - 1, index));
        size = Math.Max(16, size);
        string key = "t:" + index + ":" + size;
        Bitmap cached;
        if (cache.TryGetValue(key, out cached)) return cached;
        var result = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(result))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(TileColor)) g.FillRectangle(b, 0, 0, size, size);
            int glyph = (int)(size * 0.72f);
            g.DrawImage(GetSprite(index, glyph, Color.White), (size - glyph) / 2, (size - glyph) / 2, glyph, glyph);
        }
        cache[key] = result;
        return result;
    }

    static Rectangle AlphaBounds(Bitmap bmp)
    {
        int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
        for (int y = 0; y < bmp.Height; y++)
        {
            for (int x = 0; x < bmp.Width; x++)
            {
                if (bmp.GetPixel(x, y).A <= 16) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX < 0) return new Rectangle(0, 0, bmp.Width, bmp.Height);
        return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
    }

    static void DrawRaw(Graphics g, int index, Rectangle area, Color color)
    {
        int size = Math.Min(area.Width, area.Height);
        if (size < 6) return;
        if (index == 0) { DrawLines(g, area.Left, area.Top, size, color); return; }
        if (index == 7) { DrawNib(g, area.Left, area.Top, size, color); return; }
        float angle = index == 4 ? 90f : -45f;
        bool fill = index == 2 || index == 5;
        bool eraser = index == 3;
        if (index == 9)
        {
            using (var pen = new Pen(color, Math.Max(1.4f, size / 18f)))
                g.DrawEllipse(pen, area.Left + size * .08f, area.Top + size * .08f, size * .84f, size * .84f);
            DrawPencil(g, area.Left + size / 2, area.Top + size / 2, size * .68f, -45, false, false);
            return;
        }
        DrawPencil(g, area.Left + size / 2, area.Top + size / 2, size, angle, fill, eraser);
        if (index == 6)
        {
            float sx = area.Left + size * .78f, sy = area.Top + size * .20f, r = size * .12f;
            using (var pen = new Pen(color, Math.Max(1.2f, size / 20f)))
            {
                g.DrawLine(pen, sx - r, sy, sx + r, sy);
                g.DrawLine(pen, sx, sy - r, sx, sy + r);
                g.DrawLine(pen, sx - r * .6f, sy - r * .6f, sx + r * .6f, sy + r * .6f);
                g.DrawLine(pen, sx - r * .6f, sy + r * .6f, sx + r * .6f, sy - r * .6f);
            }
        }
        if (index == 8)
        {
            using (var pen = new Pen(color, Math.Max(1.4f, size / 18f)))
                g.DrawLine(pen, area.Left + size * .18f, area.Top + size * .92f, area.Left + size * .82f, area.Top + size * .92f);
        }
    }

    static void DrawLines(Graphics g, float x, float y, float s, Color color)
    {
        using (var pen = new Pen(color, Math.Max(1.8f, s / 10f)))
        {
            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
            g.DrawLine(pen, x + s * .22f, y + s * .78f, x + s * .68f, y + s * .32f);
            g.DrawLine(pen, x + s * .32f, y + s * .88f, x + s * .78f, y + s * .42f);
            g.DrawLine(pen, x + s * .22f, y + s * .78f, x + s * .32f, y + s * .88f);
        }
    }

    static void DrawNib(Graphics g, float x, float y, float s, Color color)
    {
        using (var pen = new Pen(color, Math.Max(1.5f, s / 18f)))
        {
            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
            PointF[] pts = { new PointF(x + s * .5f, y + s * .08f), new PointF(x + s * .82f, y + s * .82f), new PointF(x + s * .5f, y + s * .62f), new PointF(x + s * .18f, y + s * .82f) };
            g.DrawPolygon(pen, pts);
            g.DrawLine(pen, x + s * .5f, y + s * .34f, x + s * .5f, y + s * .62f);
            g.DrawEllipse(pen, x + s * .44f, y + s * .18f, s * .12f, s * .12f);
        }
    }

    static void DrawPencil(Graphics g, float cx, float cy, float s, float angle, bool fill, bool eraser)
    {
        GraphicsState state = g.Save();
        g.TranslateTransform(cx, cy);
        g.RotateTransform(angle);
        float half = s * .105f, left = -s * .28f, right = s * .12f, tip = s * .40f;
        PointF[] body = { new PointF(left, -half), new PointF(right, -half), new PointF(right, half), new PointF(left, half) };
        PointF[] point = { new PointF(right, -half), new PointF(tip, 0), new PointF(right, half) };
        using (var pen = new Pen(Color.White, Math.Max(1.5f, s / 18f)))
        using (var brush = new SolidBrush(Color.White))
        {
            pen.LineJoin = LineJoin.Round; pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
            if (fill)
            {
                g.FillPolygon(brush, body);
                g.FillPolygon(brush, point);
                using (var cut = new Pen(TileColor, Math.Max(1f, s / 30f)))
                {
                    g.DrawLine(cut, left + s * .04f, 0, right - s * .01f, 0);
                    g.DrawLine(cut, left + s * .06f, -half, left + s * .06f, half);
                }
            }
            else
            {
                g.DrawPolygon(pen, body);
                g.DrawLine(pen, right, -half, tip, 0);
                g.DrawLine(pen, right, half, tip, 0);
            }
            if (eraser)
            {
                using (var pen2 = new Pen(Color.White, Math.Max(1.2f, s / 22f)))
                    g.DrawLine(pen2, left + s * .08f, -half, left + s * .08f, half);
            }
        }
        g.Restore(state);
    }
}
