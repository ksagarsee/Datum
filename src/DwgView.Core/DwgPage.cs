using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.Tables;
using CSMath;

namespace DwgView.Core;

public sealed partial class DwgScene
{
    public DwgPage[] Pages { get; init; } = [];

    static DwgPage[] BuildPages(CadDocument doc, Builder build, Dictionary<string, int> layers, Bounds modelFit)
    {
        var pages = new List<DwgPage>
        {
            new()
            {
                Name = "Model",
                IsModel = true,
                Fit = modelFit
            }
        };

        foreach (var layout in doc.Layouts.OrderBy(layout => layout.TabOrder).ThenBy(layout => layout.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!layout.IsPaperSpace || layout.AssociatedBlock is null)
            {
                continue;
            }

            build.Segments.Clear();
            build.Labels.Clear();
            build.Patches.Clear();
            build.Dashes.Clear();
            build.LimitBlockSize = true;
            var guard = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                build.Walk(layout.AssociatedBlock, XForm.Identity, guard, 0);
            }
            finally
            {
                build.LimitBlockSize = false;
            }

            var views = new List<SheetView>();
            foreach (var viewport in layout.Viewports)
            {
                if (TrySheetView(viewport, layers, out var view))
                {
                    views.Add(view);
                }
            }

            var segments = build.Segments.ToArray();
            var labels = build.Labels.ToArray();
            var patches = build.Patches.ToArray();
            pages.Add(new DwgPage
            {
                Name = string.IsNullOrWhiteSpace(layout.Name) ? "Layout" + pages.Count : layout.Name,
                Fit = PageFit(segments, labels, patches, views),
                Segments = segments,
                Labels = labels,
                Patches = patches,
                Dashes = build.Dashes.ToArray(),
                Views = views.ToArray()
            });
        }

        build.Segments.Clear();
        build.Labels.Clear();
        build.Patches.Clear();
        build.Dashes.Clear();
        return pages.ToArray();
    }

    static bool TrySheetView(Viewport viewport, Dictionary<string, int> layers, out SheetView view)
    {
        view = default;
        if (viewport.IsInvisible || viewport.RepresentsPaper || viewport.Id == Viewport.PaperViewId || viewport.ActiveStatus == 0)
        {
            return false;
        }

        if (viewport.Width < 1e-6 || viewport.Height < 1e-6 || viewport.ViewHeight < 1e-6)
        {
            return false;
        }

        var direction = viewport.ViewDirection;
        var length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y + direction.Z * direction.Z);
        if (length > 1e-9 && direction.Z / length < 0.9)
        {
            return false;
        }

        var scale = viewport.Height / viewport.ViewHeight;
        if (!double.IsFinite(scale) || scale < 1e-9)
        {
            return false;
        }

        var twist = viewport.TwistAngle;
        var cos = Math.Cos(twist);
        var sin = Math.Sin(twist);
        var tx = viewport.ViewTarget.X;
        var ty = viewport.ViewTarget.Y;
        var vcx = viewport.ViewCenter.X;
        var vcy = viewport.ViewCenter.Y;
        var cx = viewport.Center.X;
        var cy = viewport.Center.Y;
        var viewWidth = viewport.ViewWidth > 1e-6 ? viewport.ViewWidth : viewport.Width / scale;
        var halfWidth = viewWidth / 2;
        var halfHeight = viewport.ViewHeight / 2;
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        (double X, double Y)[] corners =
        [
            (vcx - halfWidth, vcy - halfHeight),
            (vcx + halfWidth, vcy - halfHeight),
            (vcx - halfWidth, vcy + halfHeight),
            (vcx + halfWidth, vcy + halfHeight)
        ];
        foreach (var (vx, vy) in corners)
        {
            var mx = tx + vx * cos - vy * sin;
            var my = ty + vx * sin + vy * cos;
            minX = Math.Min(minX, mx);
            minY = Math.Min(minY, my);
            maxX = Math.Max(maxX, mx);
            maxY = Math.Max(maxY, my);
        }

        var padX = (maxX - minX) * 0.01 + 1;
        var padY = (maxY - minY) * 0.01 + 1;
        var frozen = new List<int>();
        foreach (var layer in viewport.FrozenLayers)
        {
            if (layer is not null && layers.TryGetValue(layer.Name, out var index) && !frozen.Contains(index))
            {
                frozen.Add(index);
            }
        }

        frozen.Sort();
        TryClip(viewport.Boundary, out var clipXs, out var clipYs);
        var layerName = viewport.Layer?.Name ?? "0";
        view = new SheetView(
            (float)(cx - viewport.Width / 2),
            (float)(cy - viewport.Height / 2),
            (float)(cx + viewport.Width / 2),
            (float)(cy + viewport.Height / 2),
            (float)(scale * cos),
            (float)(scale * sin),
            (float)(-scale * sin),
            (float)(scale * cos),
            (float)(cx - scale * vcx - scale * cos * tx - scale * sin * ty),
            (float)(cy - scale * vcy + scale * sin * tx - scale * cos * ty),
            (float)(minX - padX),
            (float)(minY - padY),
            (float)(maxX + padX),
            (float)(maxY + padY),
            (float)scale,
            layers.TryGetValue(layerName, out var layerIndex) ? layerIndex : 0,
            frozen.ToArray(),
            clipXs,
            clipYs);
        return true;
    }

    static void TryClip(Entity? boundary, out float[]? xs, out float[]? ys)
    {
        xs = null;
        ys = null;
        switch (boundary)
        {
            case LwPolyline poly:
                ClipPoly(poly.Vertices.Select(vertex => (vertex.Location.X, vertex.Location.Y, vertex.Bulge)).ToArray(), poly.IsClosed, out xs, out ys);
                break;
            case Polyline2D poly:
                ClipPoly(poly.Vertices.Select(vertex => (vertex.Location.X, vertex.Location.Y, vertex.Bulge)).ToArray(), poly.IsClosed, out xs, out ys);
                break;
            case Circle circle when circle.Radius > 1e-6:
                xs = new float[32];
                ys = new float[32];
                for (var i = 0; i < 32; i++)
                {
                    var angle = i * Math.PI * 2 / 32;
                    xs[i] = (float)(circle.Center.X + circle.Radius * Math.Cos(angle));
                    ys[i] = (float)(circle.Center.Y + circle.Radius * Math.Sin(angle));
                }

                break;
        }
    }

    static void ClipPoly((double X, double Y, double Bulge)[] vertices, bool closed, out float[]? xs, out float[]? ys)
    {
        xs = null;
        ys = null;
        if (vertices.Length < 3)
        {
            return;
        }

        var chain = new List<XYZ>();
        var count = closed ? vertices.Length : Math.Max(vertices.Length - 1, 0);
        for (var i = 0; i < count; i++)
        {
            var start = vertices[i];
            var end = vertices[(i + 1) % vertices.Length];
            if (chain.Count == 0)
            {
                chain.Add(new XYZ(start.X, start.Y, 0));
            }

            Builder.Bulge(start.X, start.Y, end.X, end.Y, start.Bulge, chain);
        }

        if (chain.Count < 3)
        {
            return;
        }

        xs = new float[chain.Count];
        ys = new float[chain.Count];
        for (var i = 0; i < chain.Count; i++)
        {
            xs[i] = (float)chain[i].X;
            ys[i] = (float)chain[i].Y;
        }
    }

    static Bounds PageFit(Seg[] segments, Label[] labels, Patch[] patches, List<SheetView> views)
    {
        var hasPaper = segments.Length > 0 || labels.Length > 0 || patches.Length > 0;
        if (views.Count == 0)
        {
            if (!hasPaper)
            {
                return new Bounds(0, 0, 12, 9);
            }

            return segments.Length >= 32 ? PercentileBounds(segments) : Bounds.From(segments, labels, patches);
        }

        var anchor = ViewsFit(views);
        if (!hasPaper)
        {
            return anchor;
        }

        // Stacked title blocks sit one sheet apart. Follow paper geometry from the main view and stop at the gap.
        return ConnectedSheet(anchor, segments, labels, patches);
    }

    static Bounds ConnectedSheet(Bounds anchor, Seg[] segments, Label[] labels, Patch[] patches)
    {
        const float cell = 0.25f;
        var occupied = new HashSet<(int X, int Y)>();
        void Mark(float x, float y)
        {
            if (float.IsFinite(x) && float.IsFinite(y))
            {
                occupied.Add(((int)MathF.Floor(x / cell), (int)MathF.Floor(y / cell)));
            }
        }

        foreach (var seg in segments)
        {
            Mark(seg.X0, seg.Y0);
            Mark(seg.X1, seg.Y1);
        }

        foreach (var label in labels)
        {
            Mark(label.X, label.Y);
        }

        foreach (var patch in patches)
        {
            for (var i = 0; i < patch.Xs.Length; i++)
            {
                Mark(patch.Xs[i], patch.Ys[i]);
            }
        }

        var queue = new Queue<(int X, int Y)>();
        var seen = new HashSet<(int X, int Y)>();
        var x0 = (int)MathF.Floor(anchor.MinX / cell) - 1;
        var x1 = (int)MathF.Floor(anchor.MaxX / cell) + 1;
        var y0 = (int)MathF.Floor(anchor.MinY / cell) - 1;
        var y1 = (int)MathF.Floor(anchor.MaxY / cell) + 1;
        foreach (var key in occupied)
        {
            if (key.X >= x0 && key.X <= x1 && key.Y >= y0 && key.Y <= y1 && seen.Add(key))
            {
                queue.Enqueue(key);
            }
        }

        var minX = anchor.MinX;
        var minY = anchor.MinY;
        var maxX = anchor.MaxX;
        var maxY = anchor.MaxY;
        while (queue.Count > 0)
        {
            var (x, y) = queue.Dequeue();
            minX = MathF.Min(minX, x * cell);
            minY = MathF.Min(minY, y * cell);
            maxX = MathF.Max(maxX, (x + 1) * cell);
            maxY = MathF.Max(maxY, (y + 1) * cell);
            (int X, int Y)[] next = [(x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1)];
            foreach (var step in next)
            {
                if (occupied.Contains(step) && seen.Add(step))
                {
                    queue.Enqueue(step);
                }
            }
        }

        return new Bounds(minX, minY, maxX, maxY);
    }

    static Bounds ViewsFit(List<SheetView> views)
    {
        if (views.Count == 0)
        {
            return new Bounds(0, 0, 12, 9);
        }

        var largest = 0f;
        foreach (var view in views)
        {
            largest = Math.Max(largest, Math.Max(0, view.Right - view.Left) * Math.Max(0, view.Top - view.Bottom));
        }

        Bounds? fit = null;
        foreach (var view in views)
        {
            var area = Math.Max(0, view.Right - view.Left) * Math.Max(0, view.Top - view.Bottom);
            if (largest > 0 && area < largest * 0.2f)
            {
                continue;
            }

            fit = fit is Bounds box
                ? Union(box, view.Left, view.Bottom, view.Right, view.Top)
                : new Bounds(view.Left, view.Bottom, view.Right, view.Top);
        }

        return fit ?? new Bounds(0, 0, 12, 9);
    }

    static Bounds Union(Bounds bounds, float minX, float minY, float maxX, float maxY)
    {
        return new Bounds(
            Math.Min(bounds.MinX, Math.Min(minX, maxX)),
            Math.Min(bounds.MinY, Math.Min(minY, maxY)),
            Math.Max(bounds.MaxX, Math.Max(minX, maxX)),
            Math.Max(bounds.MaxY, Math.Max(minY, maxY)));
    }
}

/// <summary>
/// One sheet tab. The model page carries no geometry of its own. The scene holds that.
/// A paper page stores the title block and the viewports that look into the model.
/// </summary>
public sealed class DwgPage
{
    public required string Name { get; init; }
    public bool IsModel { get; init; }
    public Bounds Fit { get; init; }
    public Seg[] Segments { get; init; } = [];
    public Label[] Labels { get; init; } = [];
    public Patch[] Patches { get; init; } = [];
    public float[][] Dashes { get; init; } = [];
    public SheetView[] Views { get; init; } = [];
}

/// <summary>
/// A paper-space viewport that looks down on the model.
/// Left, Bottom, Right, and Top are the window on the sheet.
/// A model point maps to paper as <c>x' = A * x + B * y + E</c> and <c>y' = C * x + D * y + F</c>.
/// ModelMin and ModelMax bound the model area drawn in the window. Frozen holds layer indexes hidden in this view.
/// ClipXs and ClipYs, when set, replace the rectangular window with a boundary.
/// </summary>
public readonly record struct SheetView(
    float Left,
    float Bottom,
    float Right,
    float Top,
    float A,
    float B,
    float C,
    float D,
    float E,
    float F,
    float ModelMinX,
    float ModelMinY,
    float ModelMaxX,
    float ModelMaxY,
    float Scale,
    int Layer,
    int[] Frozen,
    float[]? ClipXs,
    float[]? ClipYs);
