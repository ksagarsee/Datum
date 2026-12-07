using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using DwgView.Core;
using SkiaSharp;

namespace DwgView.App;

/// <summary>
/// The drawing surface. Drag pans and the wheel zooms. During the gesture the last bitmap is moved.
/// A new bitmap is drawn after the gesture stops. Y points up, the same way the drawing does.
/// </summary>
public sealed class DwgCanvas : Control
{
    DwgScene? _scene;
    bool[] _visible = [];
    WorldDraw? _world;
    SheetHold? _sheet;
    float _sheetCenterX;
    float _sheetCenterY;
    float _sheetZoom = 1;
    int _sheetWidth;
    int _sheetHeight;
    Bounds _fitBounds;
    int _page;
    bool _pendingFit;
    int _worldGeneration;
    int _settle;
    float _centerX;
    float _centerY;
    float _zoom = 1;
    Point? _drag;
    float _dragCenterX;
    float _dragCenterY;
    bool _navigated;
    bool _awaitingFrame;
    int _openId;

    /// <summary>Raised with the id from <see cref="SetScene"/> when that open's first bitmap is ready.</summary>
    public event Action<int>? FirstFrame;

    public DwgCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.SizeAll);
    }

    /// <summary>
    /// Shows <paramref name="scene"/>, fitted to model space.
    /// <paramref name="openId"/> is passed back through <see cref="FirstFrame"/> so an older open cannot clear the progress bar of a newer one.
    /// </summary>
    public void SetScene(DwgScene scene, bool[] visible, int openId)
    {
        _openId = openId;
        _awaitingFrame = true;
        _scene = scene;
        _visible = visible;
        _page = 0;
        _fitBounds = scene.MainBounds;
        _pendingFit = true;
        ReplaceWorld(null);
        ReplaceSheet(null, 0, 0, 1, 0, 0);
        TryFit();
        RebuildWorld();
    }

    /// <summary>Redraws with a new layer mask. The camera stays where it is.</summary>
    public void SetVisible(bool[] visible)
    {
        _visible = visible;
        if (_scene is null)
        {
            return;
        }

        RebuildWorld();
    }

    /// <summary>Switches to a page tab and fits that page.</summary>
    public void SetPage(int index)
    {
        if (_scene is null || (uint)index >= (uint)_scene.Pages.Length)
        {
            return;
        }

        var page = _scene.Pages[index];
        var bounds = page.IsModel ? _scene.MainBounds : page.Fit;
        if (index != _page)
        {
            _page = index;
            ReplaceSheet(null, 0, 0, 1, 0, 0);
        }

        Fit(bounds);
    }

    /// <summary>Fits the page that is currently showing.</summary>
    public void FitMain()
    {
        if (_scene is null)
        {
            return;
        }

        if ((uint)_page < (uint)_scene.Pages.Length)
        {
            var page = _scene.Pages[_page];
            Fit(page.IsModel ? _scene.MainBounds : page.Fit);
            return;
        }

        Fit(_scene.MainBounds);
    }

    public override void Render(DrawingContext context)
    {
        if (_scene is null || Bounds.Width < 1 || Bounds.Height < 1)
        {
            return;
        }

        var view = new Rect(0, 0, Bounds.Width, Bounds.Height);
        context.FillRectangle(Brushes.White, view);
        if (_sheet is null)
        {
            return;
        }

        context.Custom(new PaintOp(view, _sheet.Retain(), _centerX, _centerY, _zoom, _sheetCenterX, _sheetCenterY, _sheetZoom, _sheetWidth, _sheetHeight));
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_pendingFit || !_navigated)
        {
            TryFit();
        }

        if (_scene is not null)
        {
            RequestSettle(immediate: true);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (_scene is null)
        {
            return;
        }

        _navigated = true;
        var point = e.GetPosition(this);
        var before = ScreenToWorld(point);
        _zoom = Math.Clamp(_zoom * (e.Delta.Y > 0 ? 1.15f : 1f / 1.15f), 1e-4f, 1e6f);
        var after = ScreenToWorld(point);
        _centerX += before.X - after.X;
        _centerY += before.Y - after.Y;
        InvalidateVisual();
        RequestSettle(immediate: false);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus();
        _drag = e.GetPosition(this);
        _dragCenterX = _centerX;
        _dragCenterY = _centerY;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_scene is null || _drag is not Point start)
        {
            return;
        }

        _navigated = true;
        var point = e.GetPosition(this);
        _centerX = _dragCenterX - (float)(point.X - start.X) / _zoom;
        _centerY = _dragCenterY + (float)(point.Y - start.Y) / _zoom;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_drag is null)
        {
            return;
        }

        _drag = null;
        e.Pointer.Capture(null);
        RequestSettle(immediate: true);
    }

    void Fit(Bounds? bounds)
    {
        if (_scene is null || bounds is not Bounds target || target.IsEmpty)
        {
            return;
        }

        _navigated = false;
        _fitBounds = target;
        _pendingFit = true;
        TryFit();
        RequestSettle(immediate: true);
    }

    void TryFit()
    {
        if (Bounds.Width < 1 || Bounds.Height < 1)
        {
            return;
        }

        _pendingFit = false;
        _centerX = _fitBounds.CenterX;
        _centerY = _fitBounds.CenterY;
        _zoom = 0.92f * MathF.Min((float)Bounds.Width / Math.Max(_fitBounds.Width, 1e-6f), (float)Bounds.Height / Math.Max(_fitBounds.Height, 1e-6f));
        InvalidateVisual();
    }

    void RebuildWorld()
    {
        if (_scene is null)
        {
            return;
        }

        var ticket = ++_worldGeneration;
        var scene = _scene;
        var visible = (bool[])_visible.Clone();
        _ = Task.Run(() =>
        {
            var world = WorldDraw.Create(scene, visible);
            Dispatcher.UIThread.Post(() =>
            {
                if (ticket != _worldGeneration)
                {
                    world.Dispose();
                    return;
                }

                ReplaceWorld(world);
                RequestSettle(immediate: true);
            });
        });
    }

    void RequestSettle(bool immediate)
    {
        var ticket = ++_settle;
        if (immediate)
        {
            _ = RunSettle(ticket);
            return;
        }

        _ = DebouncedSettle(ticket);
    }

    async Task DebouncedSettle(int ticket)
    {
        await Task.Delay(80);
        if (ticket != _settle)
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ticket == _settle)
            {
                _ = RunSettle(ticket);
            }
        });
    }

    async Task RunSettle(int ticket)
    {
        var world = _world;
        if (world is null || Bounds.Width < 2 || Bounds.Height < 2)
        {
            return;
        }

        var width = Math.Max(1, (int)Bounds.Width);
        var height = Math.Max(1, (int)Bounds.Height);
        var centerX = _centerX;
        var centerY = _centerY;
        var zoom = _zoom;
        var page = _page;
        world.Retain();
        SKBitmap bitmap;
        try
        {
            bitmap = await Task.Run(() => world.Render(width, height, centerX, centerY, zoom, page));
        }
        catch (Exception)
        {
            return;
        }
        finally
        {
            world.Dispose();
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ticket != _settle || !ReferenceEquals(world, _world))
            {
                bitmap.Dispose();
                return;
            }

            ReplaceSheet(bitmap, centerX, centerY, zoom, width, height);
            InvalidateVisual();
            if (_awaitingFrame)
            {
                _awaitingFrame = false;
                FirstFrame?.Invoke(_openId);
            }
        });
    }

    void ReplaceWorld(WorldDraw? world)
    {
        _world?.Dispose();
        _world = world;
    }

    void ReplaceSheet(SKBitmap? bitmap, float centerX, float centerY, float zoom, int width, int height)
    {
        _sheet?.Dispose();
        _sheet = bitmap is null ? null : new SheetHold(bitmap);
        _sheetCenterX = centerX;
        _sheetCenterY = centerY;
        _sheetZoom = zoom;
        _sheetWidth = width;
        _sheetHeight = height;
    }

    (float X, float Y) ScreenToWorld(Point point)
    {
        var x = _centerX + ((float)point.X - (float)Bounds.Width / 2f) / _zoom;
        var y = _centerY - ((float)point.Y - (float)Bounds.Height / 2f) / _zoom;
        return (x, y);
    }

    sealed class SheetHold(SKBitmap bitmap) : IDisposable
    {
        int _count = 1;
        public SKBitmap Bitmap { get; } = bitmap;

        public SheetHold Retain()
        {
            Interlocked.Increment(ref _count);
            return this;
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _count) == 0)
            {
                Bitmap.Dispose();
            }
        }
    }

    sealed class PaintOp(
        Rect bounds,
        SheetHold sheet,
        float centerX,
        float centerY,
        float zoom,
        float sheetCenterX,
        float sheetCenterY,
        float sheetZoom,
        int sheetWidth,
        int sheetHeight) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = bounds;
        public bool HitTest(Point p) => Bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() => sheet.Dispose();

        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) as ISkiaSharpApiLeaseFeature;
            if (feature is null)
            {
                return;
            }

            using var lease = feature.Lease();
            WorldDraw.Blit(
                lease.SkCanvas,
                sheet.Bitmap,
                (float)Bounds.Width,
                (float)Bounds.Height,
                centerX,
                centerY,
                zoom,
                sheetCenterX,
                sheetCenterY,
                sheetZoom,
                sheetWidth,
                sheetHeight);
        }
    }
}
