using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;

namespace QTranslateAI.Native;

public static partial class AppIconHelper
{
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr hIcon);

    public static Drawing.Icon CreateTrayIcon()
    {
        using var bmp = RenderLogoBitmap(32);
        var hIcon = bmp.GetHicon();
        try
        {
            using var rawIcon = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)rawIcon.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public static ImageSource CreateWpfWindowIcon()
    {
        using var bmp = RenderLogoBitmap(64);
        using var ms = new MemoryStream();
        bmp.Save(ms, Drawing.Imaging.ImageFormat.Png);
        ms.Position = 0;

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static Drawing.Bitmap RenderLogoBitmap(int size)
    {
        var bmp = new Drawing.Bitmap(size, size, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
        g.InterpolationMode = Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = Drawing2D.PixelOffsetMode.HighQuality;
        g.Clear(Drawing.Color.Transparent);

        var s = size / 64f;
        var bgRect = new Drawing.RectangleF(2f * s, 2f * s, 60f * s, 60f * s);
        using var bgPath = CreateRoundedRect(bgRect, 15f * s);
        using var bgBrush = new Drawing2D.LinearGradientBrush(
            bgRect,
            Drawing.Color.FromArgb(255, 11, 18, 34),
            Drawing.Color.FromArgb(255, 24, 39, 68),
            Drawing2D.LinearGradientMode.ForwardDiagonal);
        g.FillPath(bgBrush, bgPath);

        using var borderBrush = new Drawing2D.LinearGradientBrush(
            bgRect,
            Drawing.Color.FromArgb(245, 56, 189, 248),
            Drawing.Color.FromArgb(245, 37, 99, 235),
            Drawing2D.LinearGradientMode.ForwardDiagonal);
        using var borderPen = new Drawing.Pen(borderBrush, Math.Max(1.4f, 2.5f * s));
        g.DrawPath(borderPen, bgPath);

        // Внешнее кольцо буквы Q
        var ringRect = new Drawing.RectangleF(13f * s, 12f * s, 34f * s, 34f * s);
        using var ringBrush = new Drawing2D.LinearGradientBrush(
            ringRect,
            Drawing.Color.FromArgb(255, 125, 211, 252),
            Drawing.Color.FromArgb(255, 59, 130, 246),
            Drawing2D.LinearGradientMode.ForwardDiagonal);
        using var ringPen = new Drawing.Pen(ringBrush, Math.Max(2.2f, 5.2f * s))
        {
            StartCap = Drawing2D.LineCap.Round,
            EndCap = Drawing2D.LineCap.Round
        };
        g.DrawEllipse(ringPen, ringRect);

        // Хвостик Q
        using var tailPen = new Drawing.Pen(Drawing.Color.FromArgb(255, 56, 189, 248), Math.Max(2.2f, 5.2f * s))
        {
            StartCap = Drawing2D.LineCap.Round,
            EndCap = Drawing2D.LineCap.Round
        };
        g.DrawLine(tailPen, 37.5f * s, 36.5f * s, 50f * s, 49.5f * s);

        // Три полосы звуковой волны внутри Q
        using var wavePen = new Drawing.Pen(Drawing.Color.FromArgb(255, 224, 242, 254), Math.Max(1.5f, 3.2f * s))
        {
            StartCap = Drawing2D.LineCap.Round,
            EndCap = Drawing2D.LineCap.Round
        };
        g.DrawLine(wavePen, 24.5f * s, 25f * s, 24.5f * s, 33f * s);
        g.DrawLine(wavePen, 30f * s, 21f * s, 30f * s, 37f * s);
        g.DrawLine(wavePen, 35.5f * s, 24.5f * s, 35.5f * s, 33.5f * s);

        // Световой AI-блик в правом верхнем углу
        using var sparkBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(240, 125, 211, 252));
        g.FillEllipse(sparkBrush, 46.5f * s, 11.5f * s, 5.5f * s, 5.5f * s);

        return bmp;
    }

    private static Drawing2D.GraphicsPath CreateRoundedRect(Drawing.RectangleF rect, float radius)
    {
        var path = new Drawing2D.GraphicsPath();
        var d = radius * 2f;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}