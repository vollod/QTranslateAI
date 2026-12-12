using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QTranslateAI.Models;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using DrawingImaging = System.Drawing.Imaging;
using Forms = System.Windows.Forms;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;

namespace QTranslateAI.Native;

public partial class ScreenCaptureOverlay : Window
{
    private readonly Drawing.Bitmap _virtualBitmap;
    private readonly int _virtualLeftPx;
    private readonly int _virtualTopPx;
    private readonly int _virtualWidthPx;
    private readonly int _virtualHeightPx;

    private bool _isDragging;
    private WpfPoint _startDip;

    public byte[]? CapturedPngBytes { get; private set; }
    public ScreenRegion? SelectedRegionPx { get; private set; }

    public ScreenCaptureOverlay() : this(null)
    {
    }

    public ScreenCaptureOverlay(string? customHint)
    {
        InitializeComponent();

        if (!string.IsNullOrWhiteSpace(customHint))
        {
            HintTextBlock.Text = customHint;
        }

        var bounds = Forms.SystemInformation.VirtualScreen;
        _virtualLeftPx = bounds.Left;
        _virtualTopPx = bounds.Top;
        _virtualWidthPx = Math.Max(1, bounds.Width);
        _virtualHeightPx = Math.Max(1, bounds.Height);

        _virtualBitmap = new Drawing.Bitmap(_virtualWidthPx, _virtualHeightPx, DrawingImaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(_virtualBitmap))
        {
            g.CopyFromScreen(_virtualLeftPx, _virtualTopPx, 0, 0, new Drawing.Size(_virtualWidthPx, _virtualHeightPx));
        }

        FrozenScreenImage.Source = ToBitmapSource(_virtualBitmap);
        Loaded += OnLoadedAlignDpi;
    }

    private void OnLoadedAlignDpi(object sender, RoutedEventArgs e)
    {
        var source = PresentationSource.FromVisual(this);
        var m = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;

        var topLeft = m.Transform(new WpfPoint(_virtualLeftPx, _virtualTopPx));
        var bottomRight = m.Transform(new WpfPoint(_virtualLeftPx + _virtualWidthPx, _virtualTopPx + _virtualHeightPx));

        Left = topLeft.X;
        Top = topLeft.Y;
        Width = Math.Max(1, bottomRight.X - topLeft.X);
        Height = Math.Max(1, bottomRight.Y - topLeft.Y);

        Activate();
        Focus();
    }

    private void OnWindowKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CapturedPngBytes = null;
            DialogResult = false;
            Close();
        }
    }

    private void OnCanvasMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDragging = true;
        _startDip = e.GetPosition(OverlayCanvas);
        OverlayCanvas.CaptureMouse();

        Canvas.SetLeft(SelectionRect, _startDip.X);
        Canvas.SetTop(SelectionRect, _startDip.Y);
        SelectionRect.Width = 0;
        SelectionRect.Height = 0;
        SelectionRect.Visibility = Visibility.Visible;
        DimensionBadge.Visibility = Visibility.Visible;
    }

    private void OnCanvasMouseMove(object sender, WpfMouseEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        var current = e.GetPosition(OverlayCanvas);
        var x = Math.Min(_startDip.X, current.X);
        var y = Math.Min(_startDip.Y, current.Y);
        var w = Math.Abs(current.X - _startDip.X);
        var h = Math.Abs(current.Y - _startDip.Y);

        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);
        SelectionRect.Width = w;
        SelectionRect.Height = h;

        var scaleX = _virtualWidthPx / Math.Max(1.0, ActualWidth);
        var scaleY = _virtualHeightPx / Math.Max(1.0, ActualHeight);
        DimensionText.Text = $"{(int)Math.Round(w * scaleX)} x {(int)Math.Round(h * scaleY)} px";

        Canvas.SetLeft(DimensionBadge, x);
        Canvas.SetTop(DimensionBadge, Math.Max(4, y - 30));
    }

    private void OnCanvasMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        OverlayCanvas.ReleaseMouseCapture();

        var endDip = e.GetPosition(OverlayCanvas);
        var dipX = Math.Min(_startDip.X, endDip.X);
        var dipY = Math.Min(_startDip.Y, endDip.Y);
        var dipW = Math.Abs(endDip.X - _startDip.X);
        var dipH = Math.Abs(endDip.Y - _startDip.Y);

        if (dipW < 6 || dipH < 6)
        {
            CapturedPngBytes = null;
            DialogResult = false;
            Close();
            return;
        }

        // Преобразуем DIP-координаты с учётом фактического масштаба мониторов в физические пиксели
        var source = PresentationSource.FromVisual(this);
        var toDevice = source?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;

        var topLeftPx = toDevice.Transform(new WpfPoint(dipX, dipY));
        var bottomRightPx = toDevice.Transform(new WpfPoint(dipX + dipW, dipY + dipH));

        var cropX = Math.Clamp((int)Math.Floor(topLeftPx.X), 0, _virtualWidthPx - 1);
        var cropY = Math.Clamp((int)Math.Floor(topLeftPx.Y), 0, _virtualHeightPx - 1);
        var cropW = Math.Clamp((int)Math.Ceiling(bottomRightPx.X - topLeftPx.X), 1, _virtualWidthPx - cropX);
        var cropH = Math.Clamp((int)Math.Ceiling(bottomRightPx.Y - topLeftPx.Y), 1, _virtualHeightPx - cropY);

        using var cropped = _virtualBitmap.Clone(
            new Drawing.Rectangle(cropX, cropY, cropW, cropH),
            DrawingImaging.PixelFormat.Format32bppArgb);

        using var ms = new MemoryStream();
        cropped.Save(ms, DrawingImaging.ImageFormat.Png);
        CapturedPngBytes = ms.ToArray();
        SelectedRegionPx = new ScreenRegion
        {
            X = _virtualLeftPx + cropX,
            Y = _virtualTopPx + cropY,
            Width = cropW,
            Height = cropH
        };

        DialogResult = true;
        Close();
    }

    public static byte[] CaptureRegionPng(ScreenRegion region)
    {
        var bounds = Forms.SystemInformation.VirtualScreen;
        var x = Math.Clamp(region.X, bounds.Left, bounds.Right - 1);
        var y = Math.Clamp(region.Y, bounds.Top, bounds.Bottom - 1);
        var w = Math.Clamp(region.Width, 1, bounds.Right - x);
        var h = Math.Clamp(region.Height, 1, bounds.Bottom - y);

        using var bmp = new Drawing.Bitmap(w, h, DrawingImaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(x, y, 0, 0, new Drawing.Size(w, h));
        }

        using var ms = new MemoryStream();
        bmp.Save(ms, DrawingImaging.ImageFormat.Png);
        return ms.ToArray();
    }

    public static byte[] StitchRegionsToPng(IReadOnlyList<(int Index, byte[] PngBytes)> captures)
    {
        if (captures.Count == 0)
        {
            return [];
        }

        if (captures.Count == 1)
        {
            return captures[0].PngBytes;
        }

        var loaded = new List<(int Index, Drawing.Bitmap Bitmap)>();
        try
        {
            foreach (var (index, bytes) in captures)
            {
                using var ms = new MemoryStream(bytes);
                using var temp = new Drawing.Bitmap(ms);
                loaded.Add((index, new Drawing.Bitmap(temp)));
            }

            const int headerHeight = 24;
            const int gap = 8;
            var maxWidth = loaded.Max(x => x.Bitmap.Width);
            var totalHeight = loaded.Sum(x => headerHeight + x.Bitmap.Height) + gap * (loaded.Count - 1);

            using var canvas = new Drawing.Bitmap(maxWidth, totalHeight, DrawingImaging.PixelFormat.Format32bppArgb);
            using (var g = Drawing.Graphics.FromImage(canvas))
            {
                g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Drawing.Color.FromArgb(255, 11, 15, 23));
                using var headerBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 30, 41, 59));
                using var textBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 147, 197, 253));
                using var font = new Drawing.Font("Segoe UI", 10f, Drawing.FontStyle.Bold);

                var y = 0;
                foreach (var (index, bmp) in loaded)
                {
                    g.FillRectangle(headerBrush, 0, y, maxWidth, headerHeight);
                    g.DrawString($"[{index}]", font, textBrush, 8, y + 3);
                    g.DrawImageUnscaled(bmp, 0, y + headerHeight);
                    y += headerHeight + bmp.Height + gap;
                }
            }

            using var outMs = new MemoryStream();
            canvas.Save(outMs, DrawingImaging.ImageFormat.Png);
            return outMs.ToArray();
        }
        finally
        {
            foreach (var (_, bmp) in loaded)
            {
                bmp.Dispose();
            }
        }
    }

    private static BitmapSource ToBitmapSource(Drawing.Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, DrawingImaging.ImageFormat.Bmp);
        ms.Position = 0;

        var decoder = new BmpBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
    }

    protected override void OnClosed(EventArgs e)
    {
        _virtualBitmap.Dispose();
        base.OnClosed(e);
    }
}