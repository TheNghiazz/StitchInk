using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InkFlow.Core.Models;

namespace StitchInk.V2.App.Services;

internal static class PageThumbnailRenderer
{
    public static BitmapSource Render(PageModel page, BitmapSource? pdfBg, int thumbW = 220, int thumbH = 296)
    {
        var (lw, lh) = page.Paper.GetLogicalSize();
        double sx = thumbW / Math.Max(100.0, lw);
        double sy = thumbH / Math.Max(100.0, lh);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            bool dark = page.Paper.IsBlackPaper && pdfBg is null;
            var bgBrush = new SolidColorBrush(dark ? Color.FromRgb(22, 24, 29) : Colors.White);
            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, thumbW, thumbH));

            if (pdfBg is not null)
            {
                dc.DrawImage(pdfBg, new Rect(0, 0, thumbW, thumbH));
            }
            else if (page.Paper.Pattern != PaperPattern.Blank)
            {
                var linePen = new Pen(new SolidColorBrush(dark
                    ? Color.FromArgb(65, 96, 125, 165)
                    : Color.FromArgb(85, 148, 178, 218)), 0.7);
                double step = Math.Max(7.0, page.Paper.LineSpacingMm * (96.0 / 25.4) * sy);
                for (double y = step; y < thumbH; y += step)
                    dc.DrawLine(linePen, new Point(0, y), new Point(thumbW, y));
                if (page.Paper.Pattern == PaperPattern.MathGrid)
                {
                    for (double x = step; x < thumbW; x += step)
                        dc.DrawLine(linePen, new Point(x, 0), new Point(x, thumbH));
                }
            }

            foreach (var ent in page.Entities)
            {
                switch (ent)
                {
                    case InkStrokeEntity st when st.Points.Count >= 2:
                    {
                        var c = ParseColorOrDefault(st.ColorHex, Colors.Black);
                        byte a = (byte)Math.Clamp(st.Opacity * 255.0, 20, 255);
                        var pen = new Pen(new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B)),
                            Math.Max(0.8, st.BaseWidthPx * sx))
                        {
                            StartLineCap = PenLineCap.Round,
                            EndLineCap = PenLineCap.Round,
                            LineJoin = PenLineJoin.Round
                        };
                        var geo = new StreamGeometry();
                        using (var ctx = geo.Open())
                        {
                            ctx.BeginFigure(new Point(st.Points[0].X * sx, st.Points[0].Y * sy), false, false);
                            for (int i = 1; i < st.Points.Count; i++)
                                ctx.LineTo(new Point(st.Points[i].X * sx, st.Points[i].Y * sy), true, true);
                        }
                        geo.Freeze();
                        dc.DrawGeometry(null, pen, geo);
                        break;
                    }
                    case ShapeEntity sh:
                    {
                        var c = ParseColorOrDefault(sh.StrokeColorHex, Colors.Black);
                        var brush = new SolidColorBrush(c);
                        var b = sh.LocalRect;
                        var rect = new Rect(b.Left * sx, b.Top * sy, Math.Max(2, b.Width * sx), Math.Max(2, b.Height * sy));
                        if (!string.IsNullOrEmpty(sh.FillColorHex))
                            dc.DrawRectangle(brush, null, rect);
                        else
                            dc.DrawRectangle(null, new Pen(brush, Math.Max(0.8, sh.StrokeWidthPx * sx)), rect);
                        break;
                    }
                    case TextEntity tx when !string.IsNullOrWhiteSpace(tx.PlainText):
                    {
                        var c = ParseColorOrDefault(tx.ColorHex, Colors.Black);
                        var brush = new SolidColorBrush(c);
                        var ft = new FormattedText(
                            tx.PlainText,
                            System.Globalization.CultureInfo.CurrentUICulture,
                            FlowDirection.LeftToRight,
                            new Typeface("Segoe UI"),
                            Math.Max(5.0, tx.FontSizePx * sy),
                            brush,
                            1.0);
                        dc.DrawText(ft, new Point(tx.LocalRect.X * sx, tx.LocalRect.Y * sy));
                        break;
                    }
                }
            }
        }

        var rtb = new RenderTargetBitmap(thumbW, thumbH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static Color ParseColorOrDefault(string hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }
}
