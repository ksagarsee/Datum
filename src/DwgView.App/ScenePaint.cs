using DwgView.Core;
using SkiaSharp;

namespace DwgView.App;

/// <summary>
/// Paints one scene with Skia. Segments sit in a grid so a zoomed view does not walk the whole file.
/// Lineweights at or below 0.25 mm stay hairlines. Heavier weights are drawn wider.
/// </summary>
sealed class WorldDraw : IDisposable
{
    readonly DwgScene _scene;
    readonly bool[] _visible;
    int[]? _frozen;
    readonly List<SKPath> _patches = new();
    readonly List<int> _patchColors = new();
    readonly List<int> _patchLayers = new();
    readonly List<int>[] _cells;
    readonly List<int> _wide = new();
    readonly int[] _stamp;
    readonly int _columns;
    readonly int _rows;
    readonly float _originX;
    readonly float _originY;
    readonly float _cellWidth;
    readonly float _cellHeight;
    readonly object _renderGate = new();
    int _stampGeneration = 1;
    int _users = 1;

    WorldDraw(DwgScene scene, bool[] visible, int columns, int rows, float originX, float originY, float cellWidth, float cellHeight)
    {
        _scene = scene;
        _visible = visible;
        _columns = columns;
        _rows = rows;
        _originX = originX;
        _originY = originY;
        _cellWidth = cellWidth;
        _cellHeight = cellHeight;
        _cells = new List<int>[columns * rows];
        _stamp = new int[scene.Segments.Length];
    }

    public static WorldDraw Create(DwgScene scene, bool[] visible)
    {
        var bounds = scene.FullBounds;
        var columns = 64;
        var rows = 64;
        var width = Math.Max(bounds.Width, 1e-3f);
        var height = Math.Max(bounds.Height, 1e-3f);
        var draw = new WorldDraw(scene, visible, columns, rows, bounds.MinX, bounds.MinY, width / columns, height / rows);
        var segments = scene.Segments;
        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if ((uint)seg.Layer >= (uint)visible.Length || !visible[seg.Layer])
            {
                continue;
            }

            draw.IndexSegment(i, seg);
        }

        foreach (var patch in scene.Patches)
        {
            if ((uint)patch.Layer >= (uint)visible.Length || !visible[patch.Layer] || patch.Xs.Length < 3 || patch.Rings.Length == 0)
            {
                continue;
            }

            var path = new SKPath { FillType = SKPathFillType.EvenOdd };
            for (var ring = 0; ring < patch.Rings.Length; ring++)
            {
                var start = patch.Rings[ring];
                var end = ring + 1 < patch.Rings.Length ? patch.Rings[ring + 1] : patch.Xs.Length;
                if (end - start < 3 || (uint)start >= (uint)patch.Xs.Length)
                {
                    continue;
                }

                path.MoveTo(patch.Xs[start], patch.Ys[start]);
                for (var p = start + 1; p < end; p++)
                {
                    path.LineTo(patch.Xs[p], patch.Ys[p]);
                }

                path.Close();
            }

            draw._patches.Add(path);
            draw._patchColors.Add(patch.Color);
            draw._patchLayers.Add(patch.Layer);
        }

        return draw;
    }

    public void Retain() => Interlocked.Increment(ref _users);

    public SKBitmap Render(int width, int height, float centerX, float centerY, float zoom, int pageIndex = 0)
    {
        lock (_renderGate)
        {
            if (pageIndex > 0 && pageIndex < _scene.Pages.Length && !_scene.Pages[pageIndex].IsModel)
            {
                return RenderSheet(width, height, centerX, centerY, zoom, _scene.Pages[pageIndex]);
            }

            return RenderCore(width, height, centerX, centerY, zoom);
        }
    }

    SKBitmap RenderSheet(int width, int height, float centerX, float centerY, float zoom, DwgPage page)
    {
        var info = new SKImageInfo(Math.Max(width, 1), Math.Max(height, 1), SKColorType.Rgba8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        canvas.Save();
        canvas.Translate(width / 2f, height / 2f);
        canvas.Scale(zoom, -zoom);
        canvas.Translate(-centerX, -centerY);
        var halfW = width / 2f / Math.Max(zoom, 1e-6f);
        var halfH = height / 2f / Math.Max(zoom, 1e-6f);
        var paper = new Bounds(centerX - halfW, centerY - halfH, centerX + halfW, centerY + halfH);
        foreach (var view in page.Views)
        {
            if (SkipLayer(view.Layer) || view.Scale <= 1e-9f)
            {
                continue;
            }

            canvas.Save();
            try
            {
                if (view.ClipXs is { Length: >= 3 } xs && view.ClipYs is { Length: >= 3 } ys && xs.Length == ys.Length)
                {
                    using var clip = new SKPath();
                    clip.MoveTo(xs[0], ys[0]);
                    for (var i = 1; i < xs.Length; i++)
                    {
                        clip.LineTo(xs[i], ys[i]);
                    }

                    clip.Close();
                    canvas.ClipPath(clip, SKClipOperation.Intersect, true);
                }
                else
                {
                    canvas.ClipRect(new SKRect(
                        Math.Min(view.Left, view.Right),
                        Math.Min(view.Bottom, view.Top),
                        Math.Max(view.Left, view.Right),
                        Math.Max(view.Bottom, view.Top)), SKClipOperation.Intersect, true);
                }

                var matrix = new SKMatrix
                {
                    ScaleX = view.A,
                    SkewX = view.B,
                    TransX = view.E,
                    SkewY = view.C,
                    ScaleY = view.D,
                    TransY = view.F,
                    Persp2 = 1
                };
                canvas.Concat(ref matrix);
                _frozen = view.Frozen.Length == 0 ? null : view.Frozen;
                var model = new Bounds(view.ModelMinX, view.ModelMinY, view.ModelMaxX, view.ModelMaxY);
                var cover = model.Width * model.Height / Math.Max(_scene.FullBounds.Width * _scene.FullBounds.Height, 1e-6f);
                var modelZoom = zoom * view.Scale;
                DrawPatches(canvas, model);
                if (cover > 0.35f)
                {
                    DrawHairlines(canvas, null, modelZoom);
                    DrawStyled(canvas, null, modelZoom, antialias: false);
                }
                else
                {
                    DrawVisible(canvas, model, modelZoom);
                }

                DrawLabels(canvas, model);
            }
            finally
            {
                _frozen = null;
                canvas.Restore();
            }
        }

        DrawLoosePatches(canvas, page.Patches, paper);
        DrawLoose(canvas, page.Segments, page.Dashes, paper, zoom);
        DrawLabels(canvas, page.Labels, paper);
        canvas.Restore();
        return bitmap;
    }

    SKBitmap RenderCore(int width, int height, float centerX, float centerY, float zoom)
    {
        var info = new SKImageInfo(Math.Max(width, 1), Math.Max(height, 1), SKColorType.Rgba8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        canvas.Save();
        canvas.Translate(width / 2f, height / 2f);
        canvas.Scale(zoom, -zoom);
        canvas.Translate(-centerX, -centerY);

        var halfW = width / 2f / Math.Max(zoom, 1e-6f);
        var halfH = height / 2f / Math.Max(zoom, 1e-6f);
        var view = new Bounds(centerX - halfW, centerY - halfH, centerX + halfW, centerY + halfH);
        var cover = view.Width * view.Height / Math.Max(_scene.FullBounds.Width * _scene.FullBounds.Height, 1e-6f);
        DrawPatches(canvas, view);
        if (cover > 0.35f)
        {
            DrawHairlines(canvas, null, zoom);
            DrawStyled(canvas, null, zoom, antialias: false);
        }
        else
        {
            DrawVisible(canvas, view, zoom);
        }

        DrawLabels(canvas, view);
        canvas.Restore();
        return bitmap;
    }

    public static void Blit(SKCanvas canvas, SKBitmap bitmap, float viewWidth, float viewHeight, float centerX, float centerY, float zoom, float sheetCenterX, float sheetCenterY, float sheetZoom, int sheetWidth, int sheetHeight)
    {
        canvas.Clear(SKColors.White);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Low };
        if (sheetWidth != (int)viewWidth || sheetHeight != (int)viewHeight || sheetZoom <= 1e-8f)
        {
            canvas.DrawBitmap(bitmap, new SKRect(0, 0, viewWidth, viewHeight), paint);
            return;
        }

        var scale = zoom / sheetZoom;
        var tx = viewWidth / 2f + (sheetCenterX - centerX) * zoom - viewWidth / 2f * scale;
        var ty = viewHeight / 2f - (sheetCenterY - centerY) * zoom - viewHeight / 2f * scale;
        canvas.Save();
        canvas.Translate(tx, ty);
        canvas.Scale(scale, scale);
        canvas.DrawBitmap(bitmap, 0, 0, paint);
        canvas.Restore();
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _users) != 0)
        {
            return;
        }

        lock (_renderGate)
        {
            foreach (var patch in _patches)
            {
                patch.Dispose();
            }

            _patches.Clear();
        }
    }

    void IndexSegment(int index, Seg seg)
    {
        var minX = Math.Min(seg.X0, seg.X1);
        var maxX = Math.Max(seg.X0, seg.X1);
        var minY = Math.Min(seg.Y0, seg.Y1);
        var maxY = Math.Max(seg.Y0, seg.Y1);
        var c0 = Column(minX);
        var c1 = Column(maxX);
        var r0 = Row(minY);
        var r1 = Row(maxY);
        if (c1 - c0 > 6 || r1 - r0 > 6)
        {
            _wide.Add(index);
            return;
        }

        for (var row = r0; row <= r1; row++)
        {
            for (var column = c0; column <= c1; column++)
            {
                var cell = row * _columns + column;
                (_cells[cell] ??= new List<int>()).Add(index);
            }
        }
    }

    void DrawHairlines(SKCanvas canvas, List<int>? indexes, float zoom)
    {
        using var hairline = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 0,
            IsAntialias = false,
            StrokeCap = SKStrokeCap.Butt
        };
        var ranked = new Dictionary<(int Color, int Rank), SKPaint>();
        var segments = _scene.Segments;
        var count = indexes?.Count ?? segments.Length;
        var color = int.MinValue;
        try
        {
            for (var n = 0; n < count; n++)
            {
                var index = indexes is null ? n : indexes[n];
                var seg = segments[index];
                if (SkipLayer(seg.Layer))
                {
                    continue;
                }

                if (IsStyled(seg, zoom))
                {
                    continue;
                }

                var rank = PixelRank(seg.Width);
                if (rank == 0)
                {
                    if (seg.Color != color)
                    {
                        color = seg.Color;
                        hairline.Color = new SKColor((uint)color);
                    }

                    canvas.DrawLine(seg.X0, seg.Y0, seg.X1, seg.Y1, hairline);
                    continue;
                }

                var key = (seg.Color, rank);
                var stroke = UserStroke(seg.Width, rank, zoom);
                if (!ranked.TryGetValue(key, out var paint))
                {
                    paint = new SKPaint
                    {
                        Style = SKPaintStyle.Stroke,
                        Color = new SKColor((uint)seg.Color),
                        StrokeWidth = stroke,
                        IsAntialias = false,
                        StrokeCap = SKStrokeCap.Butt
                    };
                    ranked.Add(key, paint);
                }
                else if (paint.StrokeWidth != stroke)
                {
                    paint.StrokeWidth = stroke;
                }

                canvas.DrawLine(seg.X0, seg.Y0, seg.X1, seg.Y1, paint);
            }
        }
        finally
        {
            foreach (var paint in ranked.Values)
            {
                paint.Dispose();
            }
        }
    }

    bool IsStyled(Seg seg, float zoom)
    {
        if (seg.Dash == 0 || seg.Dash > _scene.Dashes.Length)
        {
            return false;
        }

        foreach (var part in _scene.Dashes[seg.Dash - 1])
        {
            if (part * zoom >= 1.5f)
            {
                return true;
            }
        }

        return false;
    }

    int PixelRank(float width)
    {
        if (!(width > 0f))
        {
            return 0;
        }

        // Width is drawing units and does not round-trip exactly as a float.
        var hundredths = Math.Round(width * _scene.MillimetersPerUnit * 100.0, MidpointRounding.AwayFromZero);
        if (hundredths <= 25d)
        {
            return 0;
        }

        if (hundredths < 50d)
        {
            return 2;
        }

        if (hundredths < 70d)
        {
            return 3;
        }

        if (hundredths < 100d)
        {
            return 4;
        }

        return 5;
    }

    static float UserStroke(float width, int rank, float zoom)
    {
        if (rank <= 0)
        {
            return 0f;
        }

        if (width * zoom > rank)
        {
            return width;
        }

        return rank / MathF.Max(zoom, 1e-6f);
    }

    void DrawVisible(SKCanvas canvas, Bounds view, float zoom)
    {
        if (_stampGeneration == int.MaxValue)
        {
            Array.Clear(_stamp);
            _stampGeneration = 1;
        }

        var generation = ++_stampGeneration;
        var hits = new List<int>(4096);
        var c0 = Column(view.MinX);
        var c1 = Column(view.MaxX);
        var r0 = Row(view.MinY);
        var r1 = Row(view.MaxY);
        for (var row = r0; row <= r1; row++)
        {
            for (var column = c0; column <= c1; column++)
            {
                var cell = _cells[row * _columns + column];
                if (cell is null)
                {
                    continue;
                }

                foreach (var index in cell)
                {
                    if (_stamp[index] == generation)
                    {
                        continue;
                    }

                    _stamp[index] = generation;
                    hits.Add(index);
                }
            }
        }

        var segments = _scene.Segments;
        foreach (var index in _wide)
        {
            if (_stamp[index] == generation)
            {
                continue;
            }

            var seg = segments[index];
            if (!Intersects(seg, view))
            {
                continue;
            }

            _stamp[index] = generation;
            hits.Add(index);
        }

        DrawHairlines(canvas, hits, zoom);
        DrawStyled(canvas, hits, zoom, hits.Count < 25000);
    }

    void DrawStyled(SKCanvas canvas, List<int>? indexes, float zoom, bool antialias)
    {
        var segments = _scene.Segments;
        var count = indexes?.Count ?? segments.Length;
        var batches = new Dictionary<StrokeKey, StrokeBatch>();
        var created = new List<StrokeBatch>();
        try
        {
            for (var n = 0; n < count; n++)
            {
                var index = indexes is null ? n : indexes[n];
                var seg = segments[index];
                if (SkipLayer(seg.Layer))
                {
                    continue;
                }

                if (!IsStyled(seg, zoom))
                {
                    continue;
                }

                var stroke = UserStroke(seg.Width, PixelRank(seg.Width), zoom);
                var key = new StrokeKey(seg.Color, stroke, seg.Dash);
                if (!batches.TryGetValue(key, out var batch) || batch.Lines >= 2000)
                {
                    batch = StrokeBatch.Create(_scene, key);
                    batch.Paint.IsAntialias = antialias;
                    batches[key] = batch;
                    created.Add(batch);
                }

                batch.Path.MoveTo(seg.X0, seg.Y0);
                batch.Path.LineTo(seg.X1, seg.Y1);
                batch.Lines++;
            }

            foreach (var batch in created)
            {
                canvas.DrawPath(batch.Path, batch.Paint);
            }
        }
        finally
        {
            foreach (var batch in created)
            {
                batch.Dispose();
            }
        }
    }

    void DrawPatches(SKCanvas canvas, Bounds view)
    {
        using var paint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = false };
        for (var i = 0; i < _patches.Count; i++)
        {
            if (SkipLayer(_patchLayers[i]))
            {
                continue;
            }

            var bounds = _patches[i].Bounds;
            if (bounds.Right < view.MinX || bounds.Left > view.MaxX || bounds.Top > view.MaxY || bounds.Bottom < view.MinY)
            {
                continue;
            }

            paint.Color = new SKColor((uint)_patchColors[i]);
            canvas.DrawPath(_patches[i], paint);
        }
    }

    void DrawLabels(SKCanvas canvas, Bounds view) => DrawLabels(canvas, _scene.Labels, view);

    bool SkipLayer(int layer)
    {
        if ((uint)layer >= (uint)_visible.Length || !_visible[layer])
        {
            return true;
        }

        return _frozen is not null && Array.BinarySearch(_frozen, layer) >= 0;
    }

    void DrawLabels(SKCanvas canvas, Label[] labels, Bounds view)
    {
        using var typeface = SKTypeface.FromFamilyName("Arial") ?? SKTypeface.Default;
        using var font = new SKFont(typeface, 1);
        using var fill = new SKPaint { IsAntialias = true };
        using var measure = new SKPaint { Typeface = typeface, TextSize = 1 };
        foreach (var label in labels)
        {
            if (SkipLayer(label.Layer) || label.Height <= 0 || string.IsNullOrEmpty(label.Text))
            {
                continue;
            }

            var pad = Math.Max(label.Height * 40f, 1f);
            if (label.X < view.MinX - pad || label.X > view.MaxX + pad || label.Y < view.MinY - pad || label.Y > view.MaxY + pad)
            {
                continue;
            }

            fill.Color = new SKColor((uint)label.Color);
            font.Size = label.Height;
            canvas.Save();
            canvas.Translate(label.X, label.Y);
            if (Math.Abs(label.Rotation) > 1e-4)
            {
                canvas.RotateRadians(label.Rotation);
            }

            canvas.Scale(1, -1);
            var x = 0f;
            if (label.Align != 0)
            {
                measure.TextSize = label.Height;
                var advance = measure.MeasureText(label.Text);
                x = label.Align == 1 ? -advance / 2f : -advance;
            }

            canvas.DrawText(label.Text, x, 0, font, fill);
            canvas.Restore();
        }
    }

    void DrawLoose(SKCanvas canvas, Seg[] segments, float[][] dashes, Bounds view, float zoom)
    {
        using var hairline = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 0,
            IsAntialias = false,
            StrokeCap = SKStrokeCap.Butt
        };
        var ranked = new Dictionary<(int Color, int Rank), SKPaint>();
        var batches = new Dictionary<StrokeKey, StrokeBatch>();
        var created = new List<StrokeBatch>();
        var color = int.MinValue;
        var antialias = segments.Length < 25000;
        try
        {
            foreach (var seg in segments)
            {
                if (SkipLayer(seg.Layer) || !Intersects(seg, view))
                {
                    continue;
                }

                if (PageStyled(seg, dashes, zoom))
                {
                    var stroke = UserStroke(seg.Width, PixelRank(seg.Width), zoom);
                    var key = new StrokeKey(seg.Color, stroke, seg.Dash);
                    if (!batches.TryGetValue(key, out var batch) || batch.Lines >= 2000)
                    {
                        batch = StrokeBatch.Create(dashes, key);
                        batch.Paint.IsAntialias = antialias;
                        batches[key] = batch;
                        created.Add(batch);
                    }

                    batch.Path.MoveTo(seg.X0, seg.Y0);
                    batch.Path.LineTo(seg.X1, seg.Y1);
                    batch.Lines++;
                    continue;
                }

                var rank = PixelRank(seg.Width);
                if (rank == 0)
                {
                    if (seg.Color != color)
                    {
                        color = seg.Color;
                        hairline.Color = new SKColor((uint)color);
                    }

                    canvas.DrawLine(seg.X0, seg.Y0, seg.X1, seg.Y1, hairline);
                    continue;
                }

                var rankedKey = (seg.Color, rank);
                var width = UserStroke(seg.Width, rank, zoom);
                if (!ranked.TryGetValue(rankedKey, out var paint))
                {
                    paint = new SKPaint
                    {
                        Style = SKPaintStyle.Stroke,
                        Color = new SKColor((uint)seg.Color),
                        StrokeWidth = width,
                        IsAntialias = false,
                        StrokeCap = SKStrokeCap.Butt
                    };
                    ranked.Add(rankedKey, paint);
                }
                else if (paint.StrokeWidth != width)
                {
                    paint.StrokeWidth = width;
                }

                canvas.DrawLine(seg.X0, seg.Y0, seg.X1, seg.Y1, paint);
            }

            foreach (var batch in created)
            {
                canvas.DrawPath(batch.Path, batch.Paint);
            }
        }
        finally
        {
            foreach (var paint in ranked.Values)
            {
                paint.Dispose();
            }

            foreach (var batch in created)
            {
                batch.Dispose();
            }
        }
    }

    void DrawLoosePatches(SKCanvas canvas, Patch[] patches, Bounds view)
    {
        using var paint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = false };
        foreach (var patch in patches)
        {
            if (SkipLayer(patch.Layer) || patch.Xs.Length < 3 || patch.Rings.Length == 0)
            {
                continue;
            }

            using var path = new SKPath { FillType = SKPathFillType.EvenOdd };
            for (var ring = 0; ring < patch.Rings.Length; ring++)
            {
                var start = patch.Rings[ring];
                var end = ring + 1 < patch.Rings.Length ? patch.Rings[ring + 1] : patch.Xs.Length;
                if (end - start < 3 || (uint)start >= (uint)patch.Xs.Length)
                {
                    continue;
                }

                path.MoveTo(patch.Xs[start], patch.Ys[start]);
                for (var point = start + 1; point < end; point++)
                {
                    path.LineTo(patch.Xs[point], patch.Ys[point]);
                }

                path.Close();
            }

            var bounds = path.Bounds;
            if (bounds.Right < view.MinX || bounds.Left > view.MaxX || bounds.Top > view.MaxY || bounds.Bottom < view.MinY)
            {
                continue;
            }

            paint.Color = new SKColor((uint)patch.Color);
            canvas.DrawPath(path, paint);
        }
    }

    static bool PageStyled(Seg seg, float[][] dashes, float zoom)
    {
        if (seg.Dash == 0 || seg.Dash > dashes.Length)
        {
            return false;
        }

        foreach (var part in dashes[seg.Dash - 1])
        {
            if (part * zoom >= 1.5f)
            {
                return true;
            }
        }

        return false;
    }

    int Column(float x) => Math.Clamp((int)((x - _originX) / _cellWidth), 0, _columns - 1);

    int Row(float y) => Math.Clamp((int)((y - _originY) / _cellHeight), 0, _rows - 1);

    static bool Intersects(Seg seg, Bounds view)
    {
        var minX = Math.Min(seg.X0, seg.X1);
        var maxX = Math.Max(seg.X0, seg.X1);
        var minY = Math.Min(seg.Y0, seg.Y1);
        var maxY = Math.Max(seg.Y0, seg.Y1);
        return maxX >= view.MinX && minX <= view.MaxX && maxY >= view.MinY && minY <= view.MaxY;
    }

    readonly record struct StrokeKey(int Color, float Stroke, ushort Dash);

    sealed class StrokeBatch : IDisposable
    {
        public required SKPath Path { get; init; }
        public required SKPaint Paint { get; init; }
        public int Lines { get; set; }

        public static StrokeBatch Create(DwgScene scene, StrokeKey key) => Create(scene.Dashes, key);

        public static StrokeBatch Create(float[][] dashes, StrokeKey key)
        {
            var paint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = new SKColor((uint)key.Color),
                StrokeWidth = key.Stroke,
                IsAntialias = false,
                StrokeCap = SKStrokeCap.Butt,
                StrokeJoin = SKStrokeJoin.Miter
            };
            if (key.Dash > 0 && key.Dash <= dashes.Length)
            {
                paint.PathEffect = SKPathEffect.CreateDash(dashes[key.Dash - 1], 0);
            }

            return new StrokeBatch { Path = new SKPath(), Paint = paint };
        }

        public void Dispose()
        {
            Paint.Dispose();
            Path.Dispose();
        }
    }
}
