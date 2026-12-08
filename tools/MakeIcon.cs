// Generates assets\app.ico (16..256 px, PNG entries) and assets\preview.png.
// Build & run:  see build.ps1 (-Icon switch).
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

static class MakeIcon
{
    static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath(); float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    static Bitmap Draw(int s)
    {
        var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float u = s / 256f;
            bool tiny = s <= 24;

            // background tile: deep indigo -> teal gradient
            var tile = new RectangleF(s * 0.03f, s * 0.03f, s * 0.94f, s * 0.94f);
            using (var bg = Round(tile, s * 0.22f))
            using (var br = new LinearGradientBrush(new PointF(0, 0), new PointF(s, s), Color.FromArgb(46, 49, 146), Color.FromArgb(27, 179, 166)))
            {
                g.FillPath(br, bg);
                using (var hi = new LinearGradientBrush(new PointF(0, 0), new PointF(0, s + 1), Color.FromArgb(45, 255, 255, 255), Color.FromArgb(0, 255, 255, 255)))
                    g.FillPath(hi, bg);
            }

            // battery body (horizontal), slightly lower when wireless arcs are drawn
            float bw = 150 * u, bh = 82 * u, bx = (s - bw) / 2 - 8 * u, by = tiny ? (s - bh) / 2 : 118 * u;
            var body = new RectangleF(bx, by, bw, bh);
            float stroke = Math.Max(1.5f, 13 * u);
            using (var pen = new Pen(Color.White, stroke))
            using (var bp = Round(body, 18 * u)) g.DrawPath(pen, bp);
            // terminal
            using (var tp = Round(new RectangleF(bx + bw + stroke * 0.3f, by + bh * 0.3f, 16 * u + 1, bh * 0.4f), 5 * u))
                g.FillPath(Brushes.White, tp);
            // charge fill (75%), bright green
            float inset = stroke * 1.15f;
            var fill = new RectangleF(bx + inset, by + inset, (bw - inset * 2) * 0.75f, bh - inset * 2);
            using (var fp = Round(fill, Math.Max(1, 8 * u)))
            using (var fb = new LinearGradientBrush(fill, Color.FromArgb(140, 255, 120), Color.FromArgb(40, 210, 110), LinearGradientMode.Vertical))
                g.FillPath(fb, fp);

            // wireless arcs above the battery (skipped at tiny sizes for legibility)
            if (!tiny)
            {
                float cx = s / 2f - 8 * u, cy = 104 * u;
                using (var ap = new Pen(Color.White, Math.Max(1.5f, 12 * u)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    foreach (float r in new[] { 30f, 58f })
                        g.DrawArc(ap, cx - r * u, cy - r * u, 2 * r * u, 2 * r * u, 225, 90);
                }
                g.FillEllipse(Brushes.White, cx - 9 * u, cy - 9 * u, 18 * u, 18 * u);
            }
        }
        return bmp;
    }

    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : "assets";
        Directory.CreateDirectory(dir);
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var pngs = new byte[sizes.Length][];
        for (int i = 0; i < sizes.Length; i++)
            using (var b = Draw(sizes[i])) using (var ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); pngs[i] = ms.ToArray(); }

        using (var fs = File.Create(Path.Combine(dir, "app.ico")))
        using (var w = new BinaryWriter(fs))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(pngs[i].Length); w.Write(offset); offset += pngs[i].Length;
            }
            foreach (var p in pngs) w.Write(p);
        }

        // preview strip on a light and a dark background
        using (var prev = new Bitmap(720, 300))
        using (var g = Graphics.FromImage(prev))
        {
            g.FillRectangle(Brushes.WhiteSmoke, 0, 0, 720, 150); g.FillRectangle(new SolidBrush(Color.FromArgb(32, 32, 32)), 0, 150, 720, 150);
            foreach (int y in new[] { 0, 150 })
            {
                int x = 10;
                foreach (int sz in new[] { 128, 64, 48, 32, 24, 16 })
                    using (var b = Draw(sz)) { g.DrawImage(b, x, y + (150 - sz) / 2); x += sz + 30; }
            }
            prev.Save(Path.Combine(dir, "preview.png"), ImageFormat.Png);
        }
        Console.WriteLine("icon written to " + dir);
    }
}
