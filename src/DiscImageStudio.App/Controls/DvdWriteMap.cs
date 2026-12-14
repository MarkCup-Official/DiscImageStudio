using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DiscImageStudio.Services;
using DiscImageStudio.ViewModels;

namespace DiscImageStudio.Controls;

/// <summary>The same disc and guides as the design canvas. The rim is outside the
/// artwork square, so selections remain relative to the recorded area.</summary>
public sealed class DvdWriteMap : FrameworkElement
{
    private const double Side = DvdDataReplacementViewModel.MapSize;
    private const double Rim = 12;
    private Point? _pointer;
    private Point _previous;
    private MouseButton? _painting;
    private bool _erase;

    public DvdWriteMap()
    {
        Width = Height = Side + Rim * 2;
        Cursor = Cursors.Cross;
        ClipToBounds = true;
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is DvdDataReplacementViewModel old)
                PropertyChangedEventManager.RemoveHandler(old, OnMapChanged, string.Empty);
            if (e.NewValue is DvdDataReplacementViewModel current)
                PropertyChangedEventManager.AddHandler(current, OnMapChanged, string.Empty);
            InvalidateVisual();
        };
        Loaded += (_, _) =>
        {
            ThemeResolver.Changed += OnThemeChanged;
            InvalidateVisual();
        };
        Unloaded += (_, _) => ThemeResolver.Changed -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e) => InvalidateVisual();

    private void OnMapChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DvdDataReplacementViewModel.WriteRing)
            or nameof(DvdDataReplacementViewModel.ZoneOverlay) or nameof(DvdDataReplacementViewModel.Artwork)
            or nameof(DvdDataReplacementViewModel.BrushSize) or nameof(DvdDataReplacementViewModel.IsEraser))
            InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not DvdDataReplacementViewModel model)
            return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        dc.PushTransform(new TranslateTransform(Rim, Rim));
        Point center = new(Side / 2, Side / 2);
        double disc = Side / 2 + Rim - 2;
        double inner = Side / 2 * model.InnerRatio;
        double hub = disc * DesignViewModel.HubRadiusMm / DesignViewModel.DiscRadiusMm;
        DiscRenderCore.DrawDiscBody(dc, center, disc, Math.Min(hub, inner));
        if (model.Artwork is { } image)
            dc.DrawImage(image, new Rect(0, 0, Side, Side));
        DiscRenderCore.DrawGuideCircles(dc, center, disc, Side / 2, inner);
        DiscRenderCore.DrawOriginCross(dc, center, 5);
        dc.DrawGeometry(DiscTheme.DataRegion, new Pen(DiscTheme.Selection, 1.5), model.WriteRing);
        var warning = (Brush)FindResource("WarningBrush");
        if (model.ZoneOverlay is { } mask)
        {
            dc.PushOpacityMask(new ImageBrush(mask));
            dc.PushOpacity(0.65);
            dc.DrawRectangle(warning, null, new Rect(0, 0, Side, Side));
            dc.Pop();
            dc.Pop();
        }
        if (_pointer is Point cursor && IsEnabled)
        {
            bool erasing = _painting.HasValue ? _erase : model.IsEraser;
            double radius = model.BrushSize / 2.0;
            dc.DrawEllipse(null, new Pen(DiscTheme.Backdrop, 4), cursor, radius, radius);
            var outline = new Pen(erasing ? DiscTheme.Selection : warning, 2);
            if (erasing)
                outline.DashStyle = DashStyles.Dash;
            dc.DrawEllipse(null, outline, cursor, radius, radius);
        }
        dc.Pop();
    }

    private Point MapPoint(MouseEventArgs e) => e.GetPosition(this) - new Vector(Rim, Rim);

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (_painting.HasValue || e.ChangedButton is not (MouseButton.Left or MouseButton.Right)
            || DataContext is not DvdDataReplacementViewModel model || !model.CanEdit || !CaptureMouse())
            return;

        _painting = e.ChangedButton;
        _erase = model.IsEraser || e.ChangedButton == MouseButton.Right;
        _previous = MapPoint(e);
        _pointer = _previous;
        model.PaintZone(_previous, _previous, newStroke: true, erase: _erase);
        InvalidateVisual();
        e.Handled = true;
    }

    private void MoveBrush(Point point)
    {
        _pointer = point;
        if (_painting.HasValue && IsMouseCaptured && DataContext is DvdDataReplacementViewModel model)
        {
            model.PaintZone(_previous, point, newStroke: false, erase: _erase);
            _previous = point;
        }
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        MoveBrush(MapPoint(e));
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton != _painting)
            return;
        MoveBrush(MapPoint(e));
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _painting = null;
        if (!IsMouseOver)
            _pointer = null;
        InvalidateVisual();
        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _pointer = null;
        InvalidateVisual();
        base.OnMouseLeave(e);
    }
}
