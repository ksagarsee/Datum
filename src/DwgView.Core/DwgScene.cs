using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Tables;
using ACadSharp.Types.Units;
using CSMath;

namespace DwgView.Core;

/// <summary>
/// One opened drawing, flattened for viewing. Model-space geometry is stored here.
/// Each paper layout is a <see cref="DwgPage"/> with its own geometry and viewports.
/// </summary>
public sealed partial class DwgScene
{
    /// <summary>Full path of the DWG that was read.</summary>
    public required string Path { get; init; }

    /// <summary>File name shown in the window.</summary>
    public required string Name { get; init; }

    /// <summary>Layers in table order. Index matches <see cref="Seg.Layer"/> and <see cref="Label.Layer"/>.</summary>
    public LayerInfo[] Layers { get; init; } = [];

    /// <summary>Model-space strokes, in drawing units. Y points up.</summary>
    public Seg[] Segments { get; init; } = [];

    /// <summary>Model-space text that was not stroked from an SHX font.</summary>
    public Label[] Labels { get; init; } = [];

    /// <summary>Model-space fills, such as solids and solid hatches.</summary>
    public Patch[] Patches { get; init; } = [];

    /// <summary>Dash patterns. <see cref="Seg.Dash"/> is a 1-based index into this list. Zero means a solid stroke.</summary>
    public float[][] Dashes { get; init; } = [];

    /// <summary>Count of ACadSharp read warnings. This is not a count of entities Datum dropped.</summary>
    public int Skipped { get; init; }

    /// <summary>Millimeters in one drawing unit, from INSUNITS. Unitless drawings are treated as inches.</summary>
    public double MillimetersPerUnit { get; init; } = 25.4;

    /// <summary>Bounds of every model-space segment, label, and patch.</summary>
    public Bounds FullBounds { get; init; }

    /// <summary>Model-space fit target. The outer 1% of segment endpoints is dropped so one stray line does not fill the view.</summary>
    public Bounds MainBounds { get; init; }

    /// <summary>Reads <paramref name="path"/> and walks its entities into segments, labels, patches, and pages.</summary>
    public static DwgScene Load(string path)
    {
        var notes = 0;
        var doc = DwgReader.Read(path, (_, _) => notes++);
        var layers = new List<LayerInfo>();
        var layerIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in doc.Layers)
        {
            var on = layer.IsOn && !layer.Flags.HasFlag(LayerFlags.Frozen);
            layerIndex[layer.Name] = layers.Count;
            layers.Add(new LayerInfo(layer.Name, on, ToArgb(layer.Color)));
        }

        if (!layerIndex.ContainsKey("0"))
        {
            layerIndex["0"] = layers.Count;
            layers.Add(new LayerInfo("0", true, unchecked((int)0xFF000000)));
        }

        var millimetersPerUnit = MmPerUnit(doc.Header.InsUnits);
        var build = new Builder(layerIndex, layers.Select(layer => layer.Argb).ToArray(), millimetersPerUnit)
        {
            PointMode = doc.Header.PointDisplayMode
        };
        var guard = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        build.Walk(doc.ModelSpace, XForm.Identity, guard, 0);

        var segments = build.Segments.ToArray();
        var labels = build.Labels.ToArray();
        var patches = build.Patches.ToArray();
        var dashes = build.Dashes.ToArray();
        var full = Bounds.From(segments, labels, patches);
        var main = PercentileBounds(segments);
        var modelFit = main.IsEmpty ? full : main;
        return new DwgScene
        {
            Path = path,
            Name = System.IO.Path.GetFileName(path),
            Layers = layers.ToArray(),
            Segments = segments,
            Labels = labels,
            Patches = patches,
            Dashes = dashes,
            Skipped = notes,
            MillimetersPerUnit = millimetersPerUnit,
            FullBounds = full,
            MainBounds = modelFit,
            Pages = BuildPages(doc, build, layerIndex, modelFit)
        };
    }

    // Ignore the outer 1% of endpoints. A construction line far from the part would otherwise become the whole view.
    static Bounds PercentileBounds(Seg[] segments)
    {
        if (segments.Length < 32)
        {
            return Bounds.From(segments, []);
        }

        var xs = new float[segments.Length * 2];
        var ys = new float[segments.Length * 2];
        for (var i = 0; i < segments.Length; i++)
        {
            xs[i * 2] = segments[i].X0;
            xs[i * 2 + 1] = segments[i].X1;
            ys[i * 2] = segments[i].Y0;
            ys[i * 2 + 1] = segments[i].Y1;
        }

        Array.Sort(xs);
        Array.Sort(ys);
        var low = (int)(xs.Length * 0.01);
        var high = (int)(xs.Length * 0.99);
        if (high <= low)
        {
            return Bounds.From(segments, []);
        }

        return new Bounds(xs[low], ys[low], xs[high], ys[high]);
    }

    static double MmPerUnit(UnitsType units) => units switch
    {
        UnitsType.Millimeters => 1,
        UnitsType.Centimeters => 10,
        UnitsType.Decimeters => 100,
        UnitsType.Meters => 1000,
        UnitsType.Inches or UnitsType.USSurveyInches => 25.4,
        UnitsType.Feet or UnitsType.USSurveyFeet => 304.8,
        UnitsType.Yards or UnitsType.USSurveyYards => 914.4,
        UnitsType.Unitless => 25.4,
        _ => 25.4
    };

    static int ToArgb(Color color)
    {
        if (color.IsTrueColor)
        {
            return unchecked((int)(0xFF000000 | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B));
        }

        var index = color.Index;
        if (index is < 1 or > 255)
        {
            return unchecked((int)0xFF000000);
        }

        ReadOnlySpan<int> basics =
        [
            0xFF0000, 0xFFFF00, 0x00FF00, 0x00FFFF, 0x0000FF, 0xFF00FF, 0xFFFFFF, 0x808080, 0xC0C0C0
        ];
        var rgb = index <= basics.Length ? basics[index - 1] : AciRgb(index);
        if (index == 7)
        {
            rgb = 0x000000;
        }

        return unchecked((int)(0xFF000000 | (uint)rgb));
    }

    static int AciRgb(int index)
    {
        var h = (index - 10) % 240;
        var section = h / 40;
        var rise = (h % 40) / 40f;
        float r = 0, g = 0, b = 0;
        switch (section)
        {
            case 0: r = 1; g = rise; break;
            case 1: r = 1 - rise; g = 1; break;
            case 2: g = 1; b = rise; break;
            case 3: g = 1 - rise; b = 1; break;
            case 4: r = rise; b = 1; break;
            default: r = 1; b = 1 - rise; break;
        }

        return ((int)(r * 255) << 16) | ((int)(g * 255) << 8) | (int)(b * 255);
    }

    sealed partial class Builder(Dictionary<string, int> layers, int[] layerColors, double mmPerUnit)
    {
        public List<Seg> Segments { get; } = new(200_000);
        public List<Label> Labels { get; } = new();
        public List<Patch> Patches { get; } = new();
        public List<float[]> Dashes { get; } = new();
        public bool LimitBlockSize { get; set; }
        public int PointMode { get; set; }
        float _width;
        ushort _dash;
        List<PatternMark>? _marks;
        double _period;

        public void Walk(BlockRecord? block, XForm xform, HashSet<string> stack, int depth)
        {
            if (block is null || depth > 8 || !stack.Add(block.Name))
            {
                return;
            }

            // A paper layout can insert the model. Walking that copies millions of segments into the sheet.
            if (LimitBlockSize && block.Entities.Count > 20000)
            {
                stack.Remove(block.Name);
                return;
            }

            foreach (var entity in block.Entities)
            {
                if (entity.IsInvisible)
                {
                    continue;
                }

                var layer = LayerOf(entity);
                var color = ColorOf(entity, layer);
                BeginEntity(entity, xform);
                switch (entity)
                {
                    case Line line:
                        Add(xform.Apply(line.StartPoint), xform.Apply(line.EndPoint), color, layer);
                        break;
                    case Arc arc:
                        AddArc(xform, arc.Center, arc.Radius, arc.StartAngle, arc.EndAngle, color, layer);
                        break;
                    case Circle circle:
                        AddArc(xform, circle.Center, circle.Radius, 0, Math.PI * 2, color, layer);
                        break;
                    case LwPolyline poly:
                        AddPoly(poly.Vertices.Select(vertex => (vertex.Location.X, vertex.Location.Y, vertex.Bulge)).ToArray(), poly.IsClosed, xform, color, layer);
                        break;
                    case Polyline2D poly2d:
                        AddPolyline2D(poly2d, xform, color, layer);
                        break;
                    case Spline spline:
                        AddSpline(spline, xform, color, layer);
                        break;
                    case Ellipse ellipse:
                        AddEllipse(ellipse, xform, color, layer);
                        break;
                    case Hatch hatch:
                        AddHatch(hatch, xform, color, layer);
                        break;
                    case Solid solid:
                        AddSolid(solid, xform, color, layer);
                        break;
                    case Point point:
                        AddPointMark(point, xform, color, layer);
                        break;
                    case MText mtext:
                        AddMText(mtext, xform, color, layer);
                        break;
                    case AttributeDefinition definition:
                        if (definition.Flags.HasFlag(AttributeFlags.Constant) && !definition.Flags.HasFlag(AttributeFlags.Hidden))
                        {
                            AddTextEntity(definition, xform, color, layer);
                        }

                        break;
                    case AttributeEntity:
                        break;
                    case TextEntity text:
                        AddTextEntity(text, xform, color, layer);
                        break;
                    case Insert insert:
                        AddInsert(insert, xform, stack, depth);
                        break;
                    case Dimension dimension:
                        AddDimension(dimension, xform, stack, depth, color, layer);
                        break;
                    case Leader leader:
                        AddLeader(leader, xform, color, layer);
                        break;
                    case MultiLeader multiLeader:
                        AddMultiLeader(multiLeader, xform, color, layer);
                        break;
                    case MLine mline:
                        AddMLine(mline, xform, color, layer);
                        break;
                }
            }

            stack.Remove(block.Name);
        }

        int LayerOf(Entity entity)
        {
            var name = entity.Layer?.Name ?? "0";
            return layers.TryGetValue(name, out var index) ? index : 0;
        }

        int ColorOf(Entity entity, int layer)
        {
            var color = entity.GetActiveColor();
            if (color.IsByLayer || color.Index == 256)
            {
                return layerColors[layer];
            }

            return ToArgb(color);
        }

        void BeginEntity(Entity entity, XForm xform)
        {
            var scale = Math.Sqrt(xform.A * xform.A + xform.C * xform.C);
            if (scale < 1e-9)
            {
                scale = 1;
            }

            _width = WidthOf(entity) * (float)scale;
            _dash = DashOf(entity, scale);
            _marks = null;
            _period = 0;
            var pattern = entity.GetActiveLineType();
            if (pattern is not null && pattern.HasShapes)
            {
                BuildPattern(entity, pattern, scale);
            }
        }

        float WidthOf(Entity entity)
        {
            var weight = (int)entity.GetActiveLineWeightType();
            if (weight <= 0)
            {
                return 0;
            }

            return (float)(weight / 100.0 / mmPerUnit);
        }

        ushort DashOf(Entity entity, double scale)
        {
            var lineType = entity.GetActiveLineType();
            if (lineType is null || !lineType.IsComplex)
            {
                return 0;
            }

            var typeScale = entity.LineTypeScale;
            if (typeScale <= 1e-9)
            {
                typeScale = 1;
            }

            var parts = new List<float>();
            foreach (var segment in lineType.Segments)
            {
                var length = Math.Abs(segment.Length) * typeScale * scale;
                if (length < 1e-6)
                {
                    continue;
                }

                parts.Add((float)length);
            }

            if (parts.Count < 2)
            {
                return 0;
            }

            if (parts.Count % 2 == 1)
            {
                parts.Add(parts[0]);
            }

            for (var i = 0; i < Dashes.Count; i++)
            {
                var existing = Dashes[i];
                if (existing.Length != parts.Count)
                {
                    continue;
                }

                var same = true;
                for (var j = 0; j < parts.Count; j++)
                {
                    if (Math.Abs(existing[j] - parts[j]) > 1e-4f)
                    {
                        same = false;
                        break;
                    }
                }

                if (same)
                {
                    return (ushort)(i + 1);
                }
            }

            Dashes.Add(parts.ToArray());
            return (ushort)Dashes.Count;
        }

        void Add(XYZ a, XYZ b, int color, int layer)
        {
            if (double.IsFinite(a.X) && double.IsFinite(a.Y) && double.IsFinite(b.X) && double.IsFinite(b.Y))
            {
                Segments.Add(new Seg((float)a.X, (float)a.Y, (float)b.X, (float)b.Y, color, layer, _width, _dash));
                Stamp(a, b, color, layer);
            }
        }

        void BuildPattern(Entity entity, LineType lineType, double blockScale)
        {
            var typeScale = entity.LineTypeScale;
            if (typeScale <= 1e-9)
            {
                typeScale = 1;
            }

            var marks = new List<PatternMark>();
            var cursor = 0.0;
            foreach (var segment in lineType.Segments)
            {
                if ((segment.IsShape || segment.IsText) && segment.Style is not null)
                {
                    var font = ShxFont.Open(segment.Style.Filename);
                    var shapeScale = segment.Scale * typeScale * blockScale;
                    if (font is not null && shapeScale > 1e-9 && segment.IsShape && segment.ShapeNumber > 0
                        && font.TryGlyph(segment.ShapeNumber, out var glyph) && glyph.Segments.Length >= 4)
                    {
                        marks.Add(new PatternMark(
                            glyph.Segments,
                            cursor,
                            shapeScale,
                            segment.Rotation,
                            segment.Flags.HasFlag(LineTypeShapeFlags.RotationIsAbsolute),
                            segment.Offset.X * shapeScale,
                            segment.Offset.Y * shapeScale));
                    }
                }

                cursor += Math.Abs(segment.Length) * typeScale * blockScale;
            }

            var period = lineType.PatternLength * typeScale * blockScale;
            if (period < 1e-6)
            {
                period = cursor;
            }

            if (marks.Count > 0 && period > 1e-6)
            {
                _marks = marks;
                _period = period;
            }
        }

        void Stamp(XYZ a, XYZ b, int color, int layer)
        {
            if (_marks is null)
            {
                return;
            }

            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length < _period * 0.5)
            {
                return;
            }

            var dirX = dx / length;
            var dirY = dy / length;
            var upX = -dirY;
            var upY = dirX;
            var angle = Math.Atan2(dy, dx);
            var count = Math.Min((int)(length / _period), 2000);
            for (var n = 0; n < count; n++)
            {
                var origin = n * _period;
                foreach (var mark in _marks)
                {
                    var along = origin + mark.At;
                    if (along > length)
                    {
                        continue;
                    }

                    var rotation = mark.Upright ? mark.Rotation : angle + mark.Rotation;
                    var cos = Math.Cos(rotation);
                    var sin = Math.Sin(rotation);
                    var anchorX = a.X + dirX * (along + mark.OffX) + upX * mark.OffY;
                    var anchorY = a.Y + dirY * (along + mark.OffX) + upY * mark.OffY;
                    var pts = mark.Points;
                    for (var i = 0; i + 3 < pts.Length; i += 4)
                    {
                        var x0 = anchorX + (pts[i] * cos - pts[i + 1] * sin) * mark.Scale;
                        var y0 = anchorY + (pts[i] * sin + pts[i + 1] * cos) * mark.Scale;
                        var x1 = anchorX + (pts[i + 2] * cos - pts[i + 3] * sin) * mark.Scale;
                        var y1 = anchorY + (pts[i + 2] * sin + pts[i + 3] * cos) * mark.Scale;
                        if (double.IsFinite(x0) && double.IsFinite(y0) && double.IsFinite(x1) && double.IsFinite(y1))
                        {
                            Segments.Add(new Seg((float)x0, (float)y0, (float)x1, (float)y1, color, layer, _width));
                        }
                    }
                }
            }
        }

        readonly record struct PatternMark(float[] Points, double At, double Scale, double Rotation, bool Upright, double OffX, double OffY);

        void AddPatch(XForm xform, List<(double X, double Y)> points, int[] rings, int color, int layer)
        {
            if (points.Count < 3 || rings.Length == 0)
            {
                return;
            }

            var xs = new float[points.Count];
            var ys = new float[points.Count];
            for (var i = 0; i < points.Count; i++)
            {
                var world = xform.Apply(new XYZ(points[i].X, points[i].Y, 0));
                xs[i] = (float)world.X;
                ys[i] = (float)world.Y;
            }

            Patches.Add(new Patch(xs, ys, rings, color, layer));
        }

        void AddArc(XForm xform, XYZ center, double radius, double start, double end, int color, int layer)
        {
            if (radius <= 0 || !double.IsFinite(radius))
            {
                return;
            }

            var sweep = end - start;
            if (sweep <= 1e-6)
            {
                sweep += Math.PI * 2;
            }

            var steps = Math.Clamp((int)(sweep / (Math.PI / 12)), 8, 48);
            var previous = xform.Apply(new XYZ(center.X + radius * Math.Cos(start), center.Y + radius * Math.Sin(start), center.Z));
            for (var i = 1; i <= steps; i++)
            {
                var angle = start + sweep * i / steps;
                var point = xform.Apply(new XYZ(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle), center.Z));
                Add(previous, point, color, layer);
                previous = point;
            }
        }

        void AddPoly((double X, double Y, double Bulge)[] vertices, bool closed, XForm xform, int color, int layer)
        {
            if (vertices.Length < 2)
            {
                return;
            }

            var count = closed ? vertices.Length : vertices.Length - 1;
            for (var i = 0; i < count; i++)
            {
                var a = vertices[i];
                var b = vertices[(i + 1) % vertices.Length];
                var chain = new List<XYZ> { new(a.X, a.Y, 0) };
                Bulge(a.X, a.Y, b.X, b.Y, a.Bulge, chain);
                for (var p = 1; p < chain.Count; p++)
                {
                    Add(xform.Apply(chain[p - 1]), xform.Apply(chain[p]), color, layer);
                }
            }
        }

        public static void Bulge(double x1, double y1, double x2, double y2, double bulge, List<XYZ> into)
        {
            if (Math.Abs(bulge) < 1e-8)
            {
                into.Add(new XYZ(x2, y2, 0));
                return;
            }

            var dx = x2 - x1;
            var dy = y2 - y1;
            var chord = Math.Sqrt(dx * dx + dy * dy);
            if (chord < 1e-9)
            {
                into.Add(new XYZ(x2, y2, 0));
                return;
            }

            var sweep = 4 * Math.Atan(bulge);
            var radius = Math.Abs(chord / (2 * Math.Sin(sweep / 2)));
            var dist = Math.Sqrt(Math.Max(0, radius * radius - chord * chord / 4));
            if (Math.Abs(sweep) > Math.PI)
            {
                dist = -dist;
            }

            if (bulge < 0)
            {
                dist = -dist;
            }

            var cx = (x1 + x2) / 2 + (-dy / chord) * dist;
            var cy = (y1 + y2) / 2 + (dx / chord) * dist;
            var start = Math.Atan2(y1 - cy, x1 - cx);
            var steps = Math.Clamp((int)(Math.Abs(sweep) / (Math.PI / 8)), 2, 24);
            for (var i = 1; i <= steps; i++)
            {
                var angle = start + sweep * i / steps;
                into.Add(new XYZ(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle), 0));
            }
        }

        void AddSpline(Spline spline, XForm xform, int color, int layer)
        {
            // Knot gaps below double.Epsilon make ACadSharp emit (0,0). AutoCAD closes a repeated knot within KnotTolerance.
            CloseKnots(spline.Knots, spline.KnotTolerance);
            if (!spline.TryPolygonalVertexes(8, out var points) || points.Count < 2)
            {
                points = spline.FitPoints.Count >= 2 ? spline.FitPoints.ToList() : spline.ControlPoints.ToList();
            }
            else
            {
                PullIntoControls(points, spline.ControlPoints);
            }

            for (var i = 1; i < points.Count; i++)
            {
                Add(xform.Apply(points[i - 1]), xform.Apply(points[i]), color, layer);
            }
        }

        static void CloseKnots(List<double> knots, double tolerance)
        {
            if (knots.Count < 2)
            {
                return;
            }

            var tol = tolerance > 1e-9 ? tolerance : 1e-7;
            var anchor = knots[0];
            for (var i = 1; i < knots.Count; i++)
            {
                if (Math.Abs(knots[i] - anchor) <= tol)
                {
                    knots[i] = anchor;
                }
                else
                {
                    anchor = knots[i];
                }
            }
        }

        static void PullIntoControls(List<XYZ> points, List<XYZ> controls)
        {
            if (controls.Count == 0)
            {
                return;
            }

            var minX = double.PositiveInfinity;
            var minY = double.PositiveInfinity;
            var maxX = double.NegativeInfinity;
            var maxY = double.NegativeInfinity;
            foreach (var control in controls)
            {
                minX = Math.Min(minX, control.X);
                minY = Math.Min(minY, control.Y);
                maxX = Math.Max(maxX, control.X);
                maxY = Math.Max(maxY, control.Y);
            }

            var pad = Math.Max(Math.Max(maxX - minX, maxY - minY) * 0.5, 1d);
            minX -= pad;
            minY -= pad;
            maxX += pad;
            maxY += pad;
            for (var i = 0; i < points.Count; i++)
            {
                var point = points[i];
                if (double.IsFinite(point.X) && double.IsFinite(point.Y) && point.X >= minX && point.X <= maxX && point.Y >= minY && point.Y <= maxY)
                {
                    continue;
                }

                var nearest = controls[0];
                var best = double.PositiveInfinity;
                foreach (var control in controls)
                {
                    var dx = control.X - point.X;
                    var dy = control.Y - point.Y;
                    var distance = dx * dx + dy * dy;
                    if (distance < best)
                    {
                        best = distance;
                        nearest = control;
                    }
                }

                points[i] = nearest;
            }
        }

        void AddEllipse(Ellipse ellipse, XForm xform, int color, int layer)
        {
            var major = ellipse.MajorAxisEndPoint;
            var majorLength = Math.Sqrt(major.X * major.X + major.Y * major.Y);
            if (majorLength < 1e-9)
            {
                return;
            }

            var minorLength = majorLength * ellipse.RadiusRatio;
            var ux = major.X / majorLength;
            var uy = major.Y / majorLength;
            var start = ellipse.StartParameter;
            var sweep = ellipse.EndParameter - start;
            if (sweep <= 1e-6)
            {
                sweep += Math.PI * 2;
            }

            var steps = 24;
            XYZ previous = default;
            for (var i = 0; i <= steps; i++)
            {
                var t = start + sweep * i / steps;
                var point = new XYZ(
                    ellipse.Center.X + majorLength * Math.Cos(t) * ux - minorLength * Math.Sin(t) * uy,
                    ellipse.Center.Y + majorLength * Math.Cos(t) * uy + minorLength * Math.Sin(t) * ux,
                    ellipse.Center.Z);
                var world = xform.Apply(point);
                if (i > 0)
                {
                    Add(previous, world, color, layer);
                }

                previous = world;
            }
        }

        void AddText(XForm xform, XYZ point, double height, double rotation, string? value, int color, int layer, byte vAlign, byte hAlign, TextStyle? style = null, double widthFactor = double.NaN, double oblique = double.NaN)
        {
            if (height <= 0 || !double.IsFinite(height) || string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var lines = ShxFont.Decode(value, height);
            if (lines.All(line => line.All(run => run.Text.Length == 0)))
            {
                return;
            }

            var font = ShxFont.For(style);
            var width = widthFactor;
            if (!double.IsFinite(width) || width == 0)
            {
                width = style?.Width ?? 0;
            }

            if (width == 0)
            {
                width = 1;
            }

            var slant = double.IsFinite(oblique) ? oblique : style?.ObliqueAngle ?? 0;
            var shear = 0.0;
            if (double.IsFinite(slant))
            {
                var reduced = slant > Math.PI ? slant - Math.PI * 2 : slant;
                if (Math.Abs(reduced) > 1e-4 && Math.Abs(Math.Cos(reduced)) > 1e-3)
                {
                    shear = Math.Tan(reduced);
                }
            }

            var world = xform.Apply(point);
            var blockScale = Math.Sqrt(xform.A * xform.A + xform.C * xform.C);
            var size = height * (blockScale <= 1e-9 ? 1 : blockScale);
            var angle = rotation + xform.Rotation;
            var dirX = Math.Cos(angle);
            var dirY = Math.Sin(angle);
            var upX = -dirY;
            var upY = dirX;
            var lineHeights = new double[lines.Count];
            for (var index = 0; index < lines.Count; index++)
            {
                var scale = 0.0;
                foreach (var run in lines[index])
                {
                    if (run.Text.Length > 0 && run.Height > scale)
                    {
                        scale = run.Height;
                    }
                }

                lineHeights[index] = size * (scale <= 0 ? 1 : scale);
            }

            if (vAlign == 1 && lines.Count > 1)
            {
                var drop = 0.0;
                for (var index = 1; index < lines.Count; index++)
                {
                    drop += lineHeights[index - 1] * 1.2;
                }

                world = new XYZ(world.X, world.Y + drop / 2, world.Z);
            }

            for (var index = 0; index < lines.Count; index++)
            {
                var line = lines[index];
                var lineHeight = lineHeights[index];
                var plain = string.Concat(line.Select(run => run.Text));
                if (plain.Length == 0)
                {
                    world = new XYZ(world.X, world.Y - lineHeight * 1.2, world.Z);
                    continue;
                }

                var baseline = vAlign switch
                {
                    2 => world.Y - lineHeight,
                    1 => world.Y - lineHeight * 0.5,
                    _ => world.Y
                };
                if (font is null || !TryStrokeLine(line, font, size, width, shear, world.X, baseline, world.Z, dirX, dirY, upX, upY, color, layer, hAlign))
                {
                    Labels.Add(new Label((float)world.X, (float)baseline, (float)lineHeight, (float)angle, plain, color, layer, hAlign));
                }

                world = new XYZ(world.X, world.Y - lineHeight * 1.2, world.Z);
            }
        }

        bool TryStrokeLine(List<ShxFont.Run> line, ShxFont styleFont, double size, double width, double shear, double anchorX, double anchorY, double z, double dirX, double dirY, double upX, double upY, int color, int layer, byte hAlign)
        {
            var placed = new List<(ShxFont.Glyph Glyph, double Scale, double Width)>();
            var advance = 0.0;
            var drawn = false;
            var missing = 0;
            foreach (var run in line)
            {
                var font = run.Font is null ? styleFont : ShxFont.Open(run.Font);
                if (font is null)
                {
                    return false;
                }

                var runWidth = run.Width ?? width;
                var runSize = size * (run.Height > 0 ? run.Height : 1);
                var scale = runSize / font.Above;
                foreach (var ch in run.Text)
                {
                    if (ch < ' ')
                    {
                        continue;
                    }

                    if (!font.TryMap(ch, out var glyph))
                    {
                        if (!char.IsWhiteSpace(ch))
                        {
                            missing++;
                        }
                        else
                        {
                            advance += runSize * 0.5 * runWidth;
                        }

                        continue;
                    }

                    if (glyph.Segments.Length > 0)
                    {
                        drawn = true;
                    }

                    placed.Add((glyph, scale, runWidth));
                    advance += glyph.Advance * scale * runWidth;
                }
            }

            if (!drawn && missing > 0)
            {
                return false;
            }

            var pen = hAlign switch
            {
                1 => -advance / 2,
                2 => -advance,
                _ => 0
            };
            foreach (var (glyph, scale, runWidth) in placed)
            {
                var pts = glyph.Segments;
                for (var i = 0; i + 3 < pts.Length; i += 4)
                {
                    Add(Map(pts[i], pts[i + 1]), Map(pts[i + 2], pts[i + 3]), color, layer);
                }

                pen += glyph.Advance * scale * runWidth;

                XYZ Map(double gx, double gy)
                {
                    var x = pen + (gx * runWidth + gy * shear) * scale;
                    var y = gy * scale;
                    return new XYZ(anchorX + dirX * x + upX * y, anchorY + dirY * x + upY * y, z);
                }
            }

            return true;
        }

    }
}

/// <summary>A layer in the layer list. <paramref name="Argb"/> is the display color. ACI 7 (white) is stored as black.</summary>
public readonly record struct LayerInfo(string Name, bool Visible, int Argb);

/// <summary>
/// One straight stroke in drawing units. <paramref name="Width"/> is the lineweight in drawing units, or 0 for a hairline.
/// <paramref name="Dash"/> is 0 for solid, or a 1-based index into <see cref="DwgScene.Dashes"/>.
/// </summary>
public readonly record struct Seg(float X0, float Y0, float X1, float Y1, int Color, int Layer, float Width = 0, ushort Dash = 0);

/// <summary>
/// Text drawn with Arial because an SHX font or glyph was missing.
/// <paramref name="Align"/> is horizontal: 0 left, 1 center, 2 right. The anchor sits on the baseline.
/// </summary>
public readonly record struct Label(float X, float Y, float Height, float Rotation, string Text, int Color, int Layer, byte Align = 0);

/// <summary>A filled area. <paramref name="Rings"/> holds the start index of each contour in <paramref name="Xs"/> and <paramref name="Ys"/>. The fill is even-odd.</summary>
public readonly record struct Patch(float[] Xs, float[] Ys, int[] Rings, int Color, int Layer);

/// <summary>An axis-aligned rectangle in drawing units. Empty means the rectangle has no area.</summary>
public readonly record struct Bounds(float MinX, float MinY, float MaxX, float MaxY)
{
    public bool IsEmpty => MaxX <= MinX || MaxY <= MinY;
    public float Width => MaxX - MinX;
    public float Height => MaxY - MinY;
    public float CenterX => (MinX + MaxX) / 2;
    public float CenterY => (MinY + MaxY) / 2;

    public static Bounds From(Seg[] segments, Label[] labels, Patch[]? patches = null)
    {
        var minX = float.PositiveInfinity;
        var minY = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var maxY = float.NegativeInfinity;
        foreach (var seg in segments)
        {
            Include(seg.X0, seg.Y0);
            Include(seg.X1, seg.Y1);
        }

        foreach (var label in labels)
        {
            Include(label.X, label.Y);
            Include(label.X, label.Y + label.Height);
        }

        if (patches is not null)
        {
            foreach (var patch in patches)
            {
                for (var i = 0; i < patch.Xs.Length; i++)
                {
                    Include(patch.Xs[i], patch.Ys[i]);
                }
            }
        }

        if (float.IsInfinity(minX))
        {
            return new Bounds(0, 0, 1, 1);
        }

        return new Bounds(minX, minY, maxX, maxY);

        void Include(float x, float y)
        {
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }
    }
}

readonly record struct XForm(double A, double B, double C, double D, double E, double F)
{
    public static XForm Identity => new(1, 0, 0, 1, 0, 0);

    public double Rotation => Math.Atan2(C, A);

    public XYZ Apply(XYZ point)
    {
        return new XYZ(A * point.X + B * point.Y + E, C * point.X + D * point.Y + F, point.Z);
    }

    public XForm Then(XYZ origin, double rotation, double xScale, double yScale)
    {
        var cos = Math.Cos(rotation) * xScale;
        var sin = Math.Sin(rotation) * xScale;
        var ncos = Math.Cos(rotation) * yScale;
        var nsin = Math.Sin(rotation) * yScale;
        var a = cos;
        var b = -nsin;
        var c = sin;
        var d = ncos;
        return new XForm(
            A * a + B * c,
            A * b + B * d,
            C * a + D * c,
            C * b + D * d,
            A * origin.X + B * origin.Y + E,
            C * origin.X + D * origin.Y + F);
    }
}
