using System.Diagnostics;
using System.Numerics;
using InkFlow.Core.Geometry;
using InkFlow.Core.Models;
using InkFlow.Core.Scene;
using InkFlow.Rendering.Win2D.Surface;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.UI;

namespace InkFlow.App.Controls.Overlays;

public sealed partial class ZoomedWritingPane : UserControl
{
    private const float ZoomScale = 2.5f;
    private readonly OneEuroFilter2D _filter = new(minCutoff: 6.0, beta: 0.05);
    private SceneGraph? _scene;
    private Func<PenProfile>? _penProvider;
    private InkStrokeEntity? _wetStroke;
    private uint? _capturedId;

    public RectF TargetPageRect { get; private set; } = new(56, 260, 340, 74);
    public bool IsRightToLeft { get; private set; }
    public bool AutoAdvanceEnabled { get; private set; } = true;

    public event Action<InkStrokeEntity>? StrokeCommitted;
    public event Action<RectF>? TargetRectChanged;
    public event Action? CloseRequested;

    public ZoomedWritingPane() => InitializeComponent();

    public void Attach(SceneGraph scene, Func<PenProfile> penProvider)
    {
        _scene = scene;
        _penProvider = penProvider;
        _scene.DirtyRegionInvalidated += _ =>
        {
            if (Visibility == Visibility.Visible) WritingCanvas.Invalidate();
        };
        UpdateTargetRect(TargetPageRect);
    }

    public void RefreshSurface()
    {
        if (Visibility == Visibility.Visible) WritingCanvas.Invalidate();
    }

    public void UpdateTargetRect(RectF rect)
    {
        TargetPageRect = rect;
        TargetRectChanged?.Invoke(rect);
        if (Visibility == Visibility.Visible) WritingCanvas.Invalidate();
    }

    private void OnWritingCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_scene is null || sender.ActualWidth <= 0 || sender.ActualHeight <= 0) return;
        var ds = args.DrawingSession;
        var prev = ds.Transform;

        // Map TargetPageRect top-left to (0, 0) at 2.5x magnification
        ds.Transform = Matrix3x2.CreateTranslation(-TargetPageRect.X, -TargetPageRect.Y) *
                       Matrix3x2.CreateScale(ZoomScale) * prev;

        var overlay = new CanvasOverlayState(ActiveWetStroke: _wetStroke);
        SceneWin2DRenderer.RenderPage(ds, _scene, TargetPageRect.Inflate(32f), overlay, clipPaperToViewport: true);

        // Baseline Lock horizontal guide (Stitch Screen 3)
        float baselineY = TargetPageRect.Y + TargetPageRect.Height * 0.72f;
        ds.DrawLine(TargetPageRect.X, baselineY, TargetPageRect.Right, baselineY, Color.FromArgb(95, 30, 90, 168), 0.7f);
        ds.Transform = prev;
    }

    private void OnWritingPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_scene is null || _penProvider is null) return;
        var pt = e.GetCurrentPoint(WritingCanvas);
        bool isPen = pt.PointerDeviceType == PointerDeviceType.Pen;
        if (isPen)
        {
            if (!pt.IsInContact && !pt.Properties.IsLeftButtonPressed && !pt.Properties.IsEraser) return;
        }
        else if (pt.PointerDeviceType == PointerDeviceType.Touch || !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        _capturedId = e.Pointer.PointerId;
        WritingCanvas.CapturePointer(e.Pointer);
        _filter.Reset();

        var rawPagePt = ToPageCoords((float)pt.Position.X, (float)pt.Position.Y);
        var filtered = isPen ? rawPagePt : _filter.Filter(rawPagePt, pt.Timestamp / 1_000_000.0);
        var pen = _penProvider();
        float pressure = isPen ? Math.Clamp(pt.Properties.Pressure, 0.05f, 1.0f) : 0.6f;

        _wetStroke = new InkStrokeEntity
        {
            LayerId = _scene.GetDefaultInkLayerId(),
            PenKind = pen.Kind,
            ColorHex = pen.ColorHex,
            BaseWidthPx = Math.Max(1.0f, pen.WidthMm * 3.2f),
            Opacity = pen.Opacity,
            PressureEnabled = pen.PressureEnabled
        };
        _wetStroke.Points.Add(new InkPointData(filtered.X, filtered.Y, pressure, pt.Properties.XTilt, pt.Properties.YTilt, (long)(pt.Timestamp / 1000UL)));
        WritingCanvas.Invalidate();
    }

    private void OnWritingPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_capturedId != e.Pointer.PointerId || _wetStroke is null) return;
        e.Handled = true;
        bool isPen = e.Pointer.PointerDeviceType == PointerDeviceType.Pen;
        float minDistSq = isPen ? 0.04f : 0.45f;
        var intermediates = e.GetIntermediatePoints(WritingCanvas);
        bool added = false;
        for (int i = intermediates.Count - 1; i >= 0; i--)
        {
            var pt = intermediates[i];
            if (isPen && !pt.IsInContact && !pt.Properties.IsLeftButtonPressed && !pt.Properties.IsEraser)
                continue;
            var rawPagePt = ToPageCoords((float)pt.Position.X, (float)pt.Position.Y);
            var pagePt = isPen ? rawPagePt : _filter.Filter(rawPagePt, pt.Timestamp / 1_000_000.0);
            float pressure = isPen ? Math.Clamp(pt.Properties.Pressure, 0.05f, 1.0f) : 0.6f;
            var last = _wetStroke.Points[^1];
            float dx = pagePt.X - last.X, dy = pagePt.Y - last.Y;
            if (dx * dx + dy * dy < minDistSq && MathF.Abs(pressure - last.Pressure) < 0.05f) continue;

            _wetStroke.Points.Add(new InkPointData(pagePt.X, pagePt.Y, pressure, pt.Properties.XTilt, pt.Properties.YTilt, (long)(pt.Timestamp / 1000UL)));
            added = true;
        }
        if (added) WritingCanvas.Invalidate();
    }

    private void OnWritingPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_capturedId != e.Pointer.PointerId) return;
        e.Handled = true;
        _capturedId = null;
        WritingCanvas.ReleasePointerCapture(e.Pointer);

        if (_wetStroke is not null)
        {
            var pt = e.GetCurrentPoint(WritingCanvas);
            bool isPen = pt.PointerDeviceType == PointerDeviceType.Pen;
            var rawEnd = ToPageCoords((float)pt.Position.X, (float)pt.Position.Y);
            var endPt = isPen ? rawEnd : _filter.Filter(rawEnd, pt.Timestamp / 1_000_000.0);
            var last = _wetStroke.Points[^1];
            float dx = endPt.X - last.X, dy = endPt.Y - last.Y;
            if (dx * dx + dy * dy >= 0.06f)
            {
                float pressure = isPen ? Math.Clamp(pt.Properties.Pressure, 0.05f, 1.0f) : 0.6f;
                _wetStroke.Points.Add(new InkPointData(endPt.X, endPt.Y, pressure, pt.Properties.XTilt, pt.Properties.YTilt, (long)(pt.Timestamp / 1000UL)));
            }

            var committed = _wetStroke;
            _wetStroke = null;
            StrokeCommitted?.Invoke(committed);

            // Event-driven Auto-Advance when stroke enters right 20% zone (or left 20% in RTL)
            if (AutoAdvanceEnabled && WritingCanvas.ActualWidth > 100)
            {
                var bounds = committed.ComputeWorldBounds();
                float endCanvasX = (bounds.Right - TargetPageRect.X) * ZoomScale;
                float startCanvasX = (bounds.Left - TargetPageRect.X) * ZoomScale;
                if (!IsRightToLeft && endCanvasX >= WritingCanvas.ActualWidth * 0.78f)
                    AdvanceHorizontal(1);
                else if (IsRightToLeft && startCanvasX <= WritingCanvas.ActualWidth * 0.22f)
                    AdvanceHorizontal(-1);
            }
        }
        WritingCanvas.Invalidate();
    }

    private PointF ToPageCoords(float canvasX, float canvasY) =>
        new(TargetPageRect.X + canvasX / ZoomScale, TargetPageRect.Y + canvasY / ZoomScale);

    private void AdvanceHorizontal(int dir)
    {
        if (_scene is null) return;
        var (pw, ph) = _scene.Paper.GetLogicalSize();
        float hop = TargetPageRect.Width * 0.62f * dir;
        float nextX = TargetPageRect.X + hop;
        if (nextX + TargetPageRect.Width > pw - 20f || nextX < 20f)
        {
            MoveToNewLine();
            return;
        }
        UpdateTargetRect(TargetPageRect with { X = nextX });
    }

    private void MoveToNewLine()
    {
        if (_scene is null) return;
        var (pw, ph) = _scene.Paper.GetLogicalSize();
        float nextX = IsRightToLeft ? Math.Max(40f, pw - TargetPageRect.Width - 56f) : 56f;
        float nextY = Math.Min(ph - TargetPageRect.Height - 20f, TargetPageRect.Y + TargetPageRect.Height * 0.85f);
        UpdateTargetRect(TargetPageRect with { X = nextX, Y = nextY });
    }

    private void OnScrollLeftClick(object sender, RoutedEventArgs e) => AdvanceHorizontal(-1);
    private void OnScrollRightClick(object sender, RoutedEventArgs e) => AdvanceHorizontal(1);
    private void OnNewLineClick(object sender, RoutedEventArgs e) => MoveToNewLine();

    private void OnRtlToggled(object sender, RoutedEventArgs e)
    {
        IsRightToLeft = RtlToggle.IsChecked == true;
        RtlToggle.Content = IsRightToLeft ? "RTL" : "LTR";
        AutoAdvanceZoneOverlay.HorizontalAlignment = IsRightToLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private void OnAutoAdvanceToggled(object sender, RoutedEventArgs e)
    {
        AutoAdvanceEnabled = AutoAdvanceToggle.IsChecked == true;
        AutoAdvanceToggle.Content = AutoAdvanceEnabled ? "Auto-Advance: ON" : "Auto-Advance: OFF";
        AutoAdvanceZoneOverlay.Visibility = AutoAdvanceEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCycleGuardHeightClick(object sender, RoutedEventArgs e)
    {
        double next = PalmGuardRow.Height.Value switch
        {
            < 44 => 46,
            < 60 => 64,
            _ => 34
        };
        PalmGuardRow.Height = new GridLength(next);
        GuardHeightText.Text = $"{next:0}px";
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
