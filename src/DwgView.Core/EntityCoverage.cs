using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.Objects;
using CSMath;

namespace DwgView.Core;

public sealed partial class DwgScene
{
    sealed partial class Builder
    {
        void AddPolyline2D(Polyline2D poly, XForm xform, int color, int layer)
        {
            if (poly.Vertices.Count < 2)
            {
                return;
            }

            var splineFit = poly.Flags.HasFlag(PolylineFlags.SplineFit);
            var vertices = new List<(double X, double Y, double Bulge)>(poly.Vertices.Count);
            foreach (var vertex in poly.Vertices)
            {
                if (splineFit && vertex.Flags.HasFlag(VertexFlags.SplineFrameControlPoint))
                {
                    continue;
                }

                vertices.Add((vertex.Location.X, vertex.Location.Y, vertex.Bulge));
            }

            if (vertices.Count < 2)
            {
                vertices.Clear();
                foreach (var vertex in poly.Vertices)
                {
                    vertices.Add((vertex.Location.X, vertex.Location.Y, vertex.Bulge));
                }
            }

            AddPoly(vertices.ToArray(), poly.IsClosed, xform, color, layer);
        }

        void AddMText(MText mtext, XForm xform, int color, int layer)
        {
            var (vertical, horizontal) = mtext.AttachmentPoint switch
            {
                AttachmentPointType.TopLeft => ((byte)2, (byte)0),
                AttachmentPointType.TopCenter => ((byte)2, (byte)1),
                AttachmentPointType.TopRight => ((byte)2, (byte)2),
                AttachmentPointType.MiddleLeft => ((byte)1, (byte)0),
                AttachmentPointType.MiddleCenter => ((byte)1, (byte)1),
                AttachmentPointType.MiddleRight => ((byte)1, (byte)2),
                AttachmentPointType.BottomLeft => ((byte)0, (byte)0),
                AttachmentPointType.BottomCenter => ((byte)0, (byte)1),
                AttachmentPointType.BottomRight => ((byte)0, (byte)2),
                _ => ((byte)2, (byte)0)
            };
            AddText(xform, mtext.InsertPoint, mtext.Height, mtext.Rotation, mtext.Value, color, layer, vertical, horizontal, mtext.Style);
        }

        void AddTextEntity(TextEntity text, XForm xform, int color, int layer)
        {
            var baselineLeft = text.HorizontalAlignment == TextHorizontalAlignment.Left
                && text.VerticalAlignment == TextVerticalAlignmentType.Baseline;
            var point = baselineLeft ? text.InsertPoint : text.AlignmentPoint;
            byte horizontal = text.HorizontalAlignment switch
            {
                TextHorizontalAlignment.Center or TextHorizontalAlignment.Middle => 1,
                TextHorizontalAlignment.Right => 2,
                _ => 0
            };
            byte vertical = text.VerticalAlignment switch
            {
                TextVerticalAlignmentType.Top => 2,
                TextVerticalAlignmentType.Middle => 1,
                _ => 0
            };
            if (text.HorizontalAlignment == TextHorizontalAlignment.Middle
                && text.VerticalAlignment == TextVerticalAlignmentType.Baseline)
            {
                vertical = 1;
            }

            AddText(xform, point, text.Height, text.Rotation, text.Value, color, layer, vertical, horizontal, text.Style, text.WidthFactor, text.ObliqueAngle);
        }

        void AddInsert(Insert insert, XForm xform, HashSet<string> stack, int depth)
        {
            var columns = insert.ColumnCount < 1 ? 1 : Math.Min((int)insert.ColumnCount, 64);
            var rows = insert.RowCount < 1 ? 1 : Math.Min((int)insert.RowCount, 64);
            var cos = Math.Cos(insert.Rotation);
            var sin = Math.Sin(insert.Rotation);
            for (var row = 0; row < rows; row++)
            {
                for (var column = 0; column < columns; column++)
                {
                    var offsetX = column * insert.ColumnSpacing * cos - row * insert.RowSpacing * sin;
                    var offsetY = column * insert.ColumnSpacing * sin + row * insert.RowSpacing * cos;
                    var origin = new XYZ(insert.InsertPoint.X + offsetX, insert.InsertPoint.Y + offsetY, insert.InsertPoint.Z);
                    Walk(insert.Block, xform.Then(origin, insert.Rotation, insert.XScale, insert.YScale), stack, depth + 1);
                }
            }

            foreach (var attribute in insert.Attributes)
            {
                if (attribute.IsInvisible || attribute.Flags.HasFlag(AttributeFlags.Hidden))
                {
                    continue;
                }

                var layer = LayerOf(attribute);
                var color = ColorOf(attribute, layer);
                BeginEntity(attribute, xform);
                if (attribute.MText is not null && attribute.AttributeType != AttributeType.SingleLine)
                {
                    AddMText(attribute.MText, xform, color, layer);
                }
                else
                {
                    AddTextEntity(attribute, xform, color, layer);
                }
            }
        }

        void AddPointMark(Point point, XForm xform, int color, int layer)
        {
            if (string.Equals(point.Layer?.Name, "DEFPOINTS", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // PDMODE 0 is a one-pixel dot and 1 draws nothing. A 2-unit cross becomes a stray line through the title block.
            var symbol = PointMode % 32;
            if (symbol is 0 or 1)
            {
                return;
            }

            var location = point.Location;
            Add(xform.Apply(new XYZ(location.X - 1, location.Y, location.Z)), xform.Apply(new XYZ(location.X + 1, location.Y, location.Z)), color, layer);
            Add(xform.Apply(new XYZ(location.X, location.Y - 1, location.Z)), xform.Apply(new XYZ(location.X, location.Y + 1, location.Z)), color, layer);
        }

        void AddSolid(Solid solid, XForm xform, int color, int layer)
        {
            var first = solid.FirstCorner;
            var second = solid.SecondCorner;
            var third = solid.ThirdCorner;
            var fourth = solid.FourthCorner;
            var triangle = DistanceSquared(third, fourth) <= 1e-12;
            var points = new List<(double X, double Y)>
            {
                (first.X, first.Y),
                (second.X, second.Y)
            };
            if (!triangle)
            {
                points.Add((fourth.X, fourth.Y));
            }

            points.Add((third.X, third.Y));
            if (SignedArea(points) == 0)
            {
                return;
            }

            AddPatch(xform, points, [0], color, layer);
        }

        void AddMLine(MLine mline, XForm xform, int color, int layer)
        {
            for (var i = 1; i < mline.Vertices.Count; i++)
            {
                Add(xform.Apply(mline.Vertices[i - 1].Position), xform.Apply(mline.Vertices[i].Position), color, layer);
            }
        }

        void AddLeader(Leader leader, XForm xform, int color, int layer)
        {
            if (leader.Vertices.Count < 2)
            {
                return;
            }

            var vertices = new (double X, double Y, double Bulge)[leader.Vertices.Count];
            for (var i = 0; i < leader.Vertices.Count; i++)
            {
                vertices[i] = (leader.Vertices[i].X, leader.Vertices[i].Y, 0);
            }

            AddPoly(vertices, false, xform, color, layer);
            if (!leader.ArrowHeadEnabled)
            {
                return;
            }

            var tip = leader.Vertices[0];
            var next = leader.Vertices[1];
            AddArrow(xform, tip, tip.X - next.X, tip.Y - next.Y, LeaderArrowSize(leader), color, layer);
        }

        void AddMultiLeader(MultiLeader leader, XForm xform, int color, int layer)
        {
            var data = leader.ContextData;
            if (data is null)
            {
                return;
            }

            var arrow = data.ArrowheadSize > 1e-9 ? data.ArrowheadSize : Math.Max(data.TextHeight * 0.15, 0.18);
            foreach (var root in data.LeaderRoots)
            {
                foreach (var line in root.Lines)
                {
                    if (line.Points.Count == 0)
                    {
                        continue;
                    }

                    if (line.Points.Count == 1)
                    {
                        Add(xform.Apply(line.Points[0]), xform.Apply(root.ConnectionPoint), color, layer);
                    }
                    else
                    {
                        var vertices = new (double X, double Y, double Bulge)[line.Points.Count];
                        for (var i = 0; i < line.Points.Count; i++)
                        {
                            vertices[i] = (line.Points[i].X, line.Points[i].Y, 0);
                        }

                        AddPoly(vertices, false, xform, color, layer);
                        var last = line.Points[^1];
                        if (DistanceSquared(last, root.ConnectionPoint) > 1e-8)
                        {
                            Add(xform.Apply(last), xform.Apply(root.ConnectionPoint), color, layer);
                        }
                    }

                    var previous = line.Points.Count > 1 ? line.Points[1] : root.ConnectionPoint;
                    var tip = line.Points[0];
                    AddArrow(xform, tip, tip.X - previous.X, tip.Y - previous.Y, arrow, color, layer);
                }

                AddLanding(root, data.TextLocation, xform, color, layer);
            }

            if (leader.ContentType == LeaderContentType.Block)
            {
                AddTagBlock(leader, data, xform, color, layer);
                return;
            }

            if (string.IsNullOrWhiteSpace(data.TextLabel) || data.TextHeight <= 0)
            {
                return;
            }

            byte horizontal = data.TextAlignment switch
            {
                TextAlignmentType.Center => 1,
                TextAlignmentType.Right => 2,
                _ => 0
            };
            AddText(xform, data.TextLocation, data.TextHeight, data.TextRotation, data.TextLabel, color, layer, vAlign: 1, horizontal, leader.TextStyle ?? data.TextStyle);
        }

        void AddTagBlock(MultiLeader leader, MultiLeaderObjectContextData data, XForm xform, int color, int layer)
        {
            var block = data.BlockContent ?? leader.BlockContent;
            if (block is null)
            {
                return;
            }

            var scaleX = data.BlockContentScale.X;
            var scaleY = data.BlockContentScale.Y;
            if (Math.Abs(scaleX) < 1e-9)
            {
                scaleX = Math.Abs(leader.BlockContentScale.X) < 1e-9 ? 1 : leader.BlockContentScale.X;
            }

            if (Math.Abs(scaleY) < 1e-9)
            {
                scaleY = Math.Abs(leader.BlockContentScale.Y) < 1e-9 ? 1 : leader.BlockContentScale.Y;
            }

            // The block keeps a negative scale, so a mirrored balloon flips. The tag text uses the absolute scale and stays upright.
            var placed = xform.Then(data.BlockContentLocation, data.BlockContentRotation, scaleX, scaleY);
            Walk(block, placed, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
            var parent = Math.Sqrt(xform.A * xform.A + xform.C * xform.C);
            if (parent < 1e-9)
            {
                parent = 1;
            }

            var readable = data.BlockContentRotation + xform.Rotation;
            foreach (var attribute in leader.BlockAttributes)
            {
                var definition = attribute.AttributeDefinition;
                if (definition is null || string.IsNullOrWhiteSpace(attribute.Text) || definition.Height <= 0)
                {
                    continue;
                }

                var aligned = definition.HorizontalAlignment != TextHorizontalAlignment.Left
                    || definition.VerticalAlignment != TextVerticalAlignmentType.Baseline;
                var local = aligned ? definition.AlignmentPoint : definition.InsertPoint;
                var horizontal = definition.HorizontalAlignment switch
                {
                    TextHorizontalAlignment.Center or TextHorizontalAlignment.Middle => (byte)1,
                    TextHorizontalAlignment.Right => (byte)2,
                    _ => (byte)0
                };
                var vertical = definition.VerticalAlignment switch
                {
                    TextVerticalAlignmentType.Top => (byte)2,
                    TextVerticalAlignmentType.Middle => (byte)1,
                    _ => (byte)0
                };
                AddText(
                    XForm.Identity,
                    placed.Apply(local),
                    definition.Height * Math.Abs(scaleY) * parent,
                    readable,
                    attribute.Text,
                    color,
                    layer,
                    vertical,
                    horizontal,
                    definition.Style);
            }
        }

        void AddLanding(MultiLeaderObjectContextData.LeaderRoot root, XYZ textLocation, XForm xform, int color, int layer)
        {
            if (root.LandingDistance <= 1e-6)
            {
                return;
            }

            var dirX = root.Direction.X;
            var dirY = root.Direction.Y;
            var length = Math.Sqrt(dirX * dirX + dirY * dirY);
            if (length < 1e-9)
            {
                dirX = textLocation.X - root.ConnectionPoint.X;
                dirY = textLocation.Y - root.ConnectionPoint.Y;
                length = Math.Sqrt(dirX * dirX + dirY * dirY);
            }

            if (length < 1e-9)
            {
                return;
            }

            dirX /= length;
            dirY /= length;
            var towardX = textLocation.X - root.ConnectionPoint.X;
            var towardY = textLocation.Y - root.ConnectionPoint.Y;
            if (dirX * towardX + dirY * towardY < 0)
            {
                dirX = -dirX;
                dirY = -dirY;
            }

            var end = new XYZ(
                root.ConnectionPoint.X + dirX * root.LandingDistance,
                root.ConnectionPoint.Y + dirY * root.LandingDistance,
                root.ConnectionPoint.Z);
            Add(xform.Apply(root.ConnectionPoint), xform.Apply(end), color, layer);
        }

        void AddDimension(Dimension dimension, XForm xform, HashSet<string> stack, int depth, int color, int layer)
        {
            if (dimension.Block is { } block && block.Entities.Count > 0)
            {
                Walk(block, xform, stack, depth + 1);
                return;
            }

            if (dimension is DimensionAligned aligned)
            {
                AddAlignedDimension(aligned, xform, color, layer);
                return;
            }

            var text = DimensionLabel(dimension);
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            AddText(xform, dimension.TextMiddlePoint, DimensionSize(dimension, arrow: false), dimension.TextRotation, text, color, layer, vAlign: 1, hAlign: 1, dimension.Style?.Style);
        }

        void AddAlignedDimension(DimensionAligned dimension, XForm xform, int color, int layer)
        {
            double rotation;
            if (dimension is DimensionLinear linear)
            {
                rotation = linear.Rotation;
            }
            else
            {
                var dx = dimension.SecondPoint.X - dimension.FirstPoint.X;
                var dy = dimension.SecondPoint.Y - dimension.FirstPoint.Y;
                if (dx * dx + dy * dy < 1e-12)
                {
                    return;
                }

                rotation = Math.Atan2(dy, dx);
            }

            var dirX = Math.Cos(rotation);
            var dirY = Math.Sin(rotation);
            var definition = dimension.DefinitionPoint;
            var along = (dimension.FirstPoint.X - definition.X) * dirX + (dimension.FirstPoint.Y - definition.Y) * dirY;
            var start = new XYZ(definition.X + dirX * along, definition.Y + dirY * along, definition.Z);
            Add(xform.Apply(dimension.FirstPoint), xform.Apply(start), color, layer);
            Add(xform.Apply(dimension.SecondPoint), xform.Apply(definition), color, layer);
            Add(xform.Apply(start), xform.Apply(definition), color, layer);

            var spanX = definition.X - start.X;
            var spanY = definition.Y - start.Y;
            var span = Math.Sqrt(spanX * spanX + spanY * spanY);
            var arrow = DimensionSize(dimension, arrow: true);
            if (span > 1e-6)
            {
                arrow = Math.Min(arrow, span * 0.3);
            }

            AddArrow(xform, start, -spanX, -spanY, arrow, color, layer);
            AddArrow(xform, definition, spanX, spanY, arrow, color, layer);

            var text = DimensionLabel(dimension);
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            var textRotation = rotation;
            if (textRotation > Math.PI / 2 && textRotation <= Math.PI * 1.5)
            {
                textRotation += Math.PI;
            }

            AddText(xform, dimension.TextMiddlePoint, DimensionSize(dimension, arrow: false), textRotation, text, color, layer, vAlign: 1, hAlign: 1, dimension.Style?.Style);
        }

        void AddHatch(Hatch hatch, XForm xform, int color, int layer)
        {
            var points = new List<(double X, double Y)>();
            var rings = new List<int>();
            foreach (var path in hatch.Paths)
            {
                foreach (var edge in path.Edges)
                {
                    StrokeHatchEdge(edge, xform, color, layer);
                }

                if (path.Edges.Count == 0)
                {
                    foreach (var entity in path.Entities)
                    {
                        StrokeBoundaryEntity(entity, xform, color, layer);
                    }
                }

                if (path.Flags.HasFlag(BoundaryPathFlags.NotClosed))
                {
                    continue;
                }

                var ring = new List<(double X, double Y)>();
                foreach (var edge in path.Edges)
                {
                    AppendHatchEdge(edge, ring);
                }

                TrimClosed(ring);
                if (ring.Count < 3)
                {
                    continue;
                }

                rings.Add(points.Count);
                points.AddRange(ring);
            }

            var solid = hatch.IsSolid
                || hatch.PatternType == HatchPatternType.SolidFill
                || string.Equals(hatch.Pattern?.Name, "SOLID", StringComparison.OrdinalIgnoreCase);
            if (solid && points.Count >= 3 && rings.Count > 0)
            {
                AddPatch(xform, points, rings.ToArray(), color, layer);
            }

            var gradientOnly = hatch.GradientColor?.Enabled == true && (hatch.Pattern?.Lines.Count ?? 0) == 0;
            if (!solid && !gradientOnly)
            {
                AddHatchPattern(hatch, points, rings, xform, color, layer);
            }
        }

        void StrokeBoundaryEntity(Entity entity, XForm xform, int color, int layer)
        {
            switch (entity)
            {
                case Arc arc:
                    AddArc(xform, arc.Center, arc.Radius, arc.StartAngle, arc.EndAngle, color, layer);
                    break;
                case Circle circle:
                    AddArc(xform, circle.Center, circle.Radius, 0, Math.PI * 2, color, layer);
                    break;
                case Line line:
                    Add(xform.Apply(line.StartPoint), xform.Apply(line.EndPoint), color, layer);
                    break;
                case LwPolyline poly:
                    AddPoly(poly.Vertices.Select(vertex => (vertex.Location.X, vertex.Location.Y, vertex.Bulge)).ToArray(), poly.IsClosed, xform, color, layer);
                    break;
                case Polyline2D poly2d:
                    AddPolyline2D(poly2d, xform, color, layer);
                    break;
                case Ellipse ellipse:
                    AddEllipse(ellipse, xform, color, layer);
                    break;
                case Spline spline:
                    AddSpline(spline, xform, color, layer);
                    break;
            }
        }

        void StrokeHatchEdge(Hatch.BoundaryPath.Edge edge, XForm xform, int color, int layer)
        {
            switch (edge)
            {
                case Hatch.BoundaryPath.Line line:
                    Add(xform.Apply(new XYZ(line.Start.X, line.Start.Y, 0)), xform.Apply(new XYZ(line.End.X, line.End.Y, 0)), color, layer);
                    break;
                case Hatch.BoundaryPath.Arc arc:
                    var start = arc.CounterClockWise ? arc.StartAngle : Math.PI * 2 - arc.EndAngle;
                    var end = arc.CounterClockWise ? arc.EndAngle : Math.PI * 2 - arc.StartAngle;
                    AddArc(xform, new XYZ(arc.Center.X, arc.Center.Y, 0), arc.Radius, start, end, color, layer);
                    break;
                case Hatch.BoundaryPath.Ellipse ellipse when ellipse.ToEntity() is Ellipse entity:
                    AddEllipse(entity, xform, color, layer);
                    break;
                case Hatch.BoundaryPath.Polyline poly:
                    AddPoly(Bulged(poly), poly.IsClosed, xform, color, layer);
                    break;
                case Hatch.BoundaryPath.Spline spline when spline.ToEntity() is Spline entity:
                    AddSpline(entity, xform, color, layer);
                    break;
            }
        }

        void AppendHatchEdge(Hatch.BoundaryPath.Edge edge, List<(double X, double Y)> ring)
        {
            switch (edge)
            {
                case Hatch.BoundaryPath.Line line:
                    Push(ring, line.Start.X, line.Start.Y);
                    Push(ring, line.End.X, line.End.Y);
                    break;
                case Hatch.BoundaryPath.Arc arc:
                    foreach (var point in arc.PolygonalVertexes(12))
                    {
                        Push(ring, point.X, point.Y);
                    }

                    break;
                case Hatch.BoundaryPath.Ellipse ellipse:
                    foreach (var point in ellipse.PolygonalVertexes(16))
                    {
                        Push(ring, point.X, point.Y);
                    }

                    break;
                case Hatch.BoundaryPath.Spline spline when spline.FitPoints.Count + spline.ControlPoints.Count >= 2:
                    CloseKnots(spline.Knots, 1e-7);
                    var samples = spline.PolygonalVertexes(12);
                    if (samples is null || samples.Count < 2)
                    {
                        foreach (var point in spline.ControlPoints)
                        {
                            Push(ring, point.X, point.Y);
                        }

                        break;
                    }

                    PullIntoControls(samples, spline.ControlPoints);
                    foreach (var point in samples)
                    {
                        Push(ring, point.X, point.Y);
                    }

                    break;
                case Hatch.BoundaryPath.Polyline poly:
                    AppendBulged(poly, ring);
                    break;
            }
        }

        void AddHatchPattern(Hatch hatch, List<(double X, double Y)> points, List<int> rings, XForm xform, int color, int layer)
        {
            if (points.Count < 3 || rings.Count == 0 || hatch.Pattern is null || hatch.Pattern.Lines.Count == 0 || points.Count > 800)
            {
                return;
            }

            var minX = double.PositiveInfinity;
            var minY = double.PositiveInfinity;
            var maxX = double.NegativeInfinity;
            var maxY = double.NegativeInfinity;
            foreach (var point in points)
            {
                minX = Math.Min(minX, point.X);
                minY = Math.Min(minY, point.Y);
                maxX = Math.Max(maxX, point.X);
                maxY = Math.Max(maxY, point.Y);
            }

            if (maxX - minX < 1e-6 && maxY - minY < 1e-6)
            {
                return;
            }

            var budget = 160;
            var families = hatch.IsDouble ? 2 : 1;
            foreach (var line in hatch.Pattern.Lines)
            {
                if (budget <= 0)
                {
                    break;
                }

                var dirX = line.Direction.X;
                var dirY = line.Direction.Y;
                var dirLength = Math.Sqrt(dirX * dirX + dirY * dirY);
                if (dirLength < 1e-9)
                {
                    dirX = Math.Cos(line.Angle);
                    dirY = Math.Sin(line.Angle);
                }
                else
                {
                    dirX /= dirLength;
                    dirY /= dirLength;
                }

                var offX = line.Offset.X;
                var offY = line.Offset.Y;
                for (var family = 0; family < families && budget > 0; family++)
                {
                    var familyDirX = family == 0 ? dirX : -dirY;
                    var familyDirY = family == 0 ? dirY : dirX;
                    var familyOffX = family == 0 ? offX : -offY;
                    var familyOffY = family == 0 ? offY : offX;
                    var normalX = -familyDirY;
                    var normalY = familyDirX;
                    var spacing = familyOffX * normalX + familyOffY * normalY;
                    if (Math.Abs(spacing) < 1e-9)
                    {
                        spacing = line.LineOffset;
                        familyOffX = normalX * spacing;
                        familyOffY = normalY * spacing;
                    }

                    if (Math.Abs(spacing) < 1e-9)
                    {
                        continue;
                    }

                    var low = double.PositiveInfinity;
                    var high = double.NegativeInfinity;
                    Project(minX, minY);
                    Project(minX, maxY);
                    Project(maxX, minY);
                    Project(maxX, maxY);
                    var coverage = Math.Abs((high - low) / spacing);
                    if (coverage > 48)
                    {
                        var scale = coverage / 48;
                        familyOffX *= scale;
                        familyOffY *= scale;
                        spacing *= scale;
                    }

                    var origin = line.BasePoint.X * normalX + line.BasePoint.Y * normalY;
                    var kStart = (int)Math.Floor((low - origin) / spacing) - 1;
                    var kEnd = (int)Math.Ceiling((high - origin) / spacing) + 1;
                    if (kEnd < kStart)
                    {
                        (kStart, kEnd) = (kEnd, kStart);
                    }

                    var step = 1;
                    for (var k = kStart; k <= kEnd && budget > 0; k += step)
                    {
                        budget -= ClipPatternLine(
                            line.BasePoint.X + familyOffX * k,
                            line.BasePoint.Y + familyOffY * k,
                            familyDirX,
                            familyDirY,
                            points,
                            rings,
                            xform,
                            color,
                            layer,
                            budget);
                    }

                    void Project(double x, double y)
                    {
                        var value = x * normalX + y * normalY;
                        low = Math.Min(low, value);
                        high = Math.Max(high, value);
                    }
                }
            }
        }

        int ClipPatternLine(double originX, double originY, double dirX, double dirY, List<(double X, double Y)> points, List<int> rings, XForm xform, int color, int layer, int budget)
        {
            var hits = new List<double>();
            for (var ring = 0; ring < rings.Count; ring++)
            {
                var start = rings[ring];
                var end = ring + 1 < rings.Count ? rings[ring + 1] : points.Count;
                for (var i = start; i < end; i++)
                {
                    var next = i + 1 < end ? i + 1 : start;
                    if (LineHits(originX, originY, dirX, dirY, points[i].X, points[i].Y, points[next].X, points[next].Y, out var t))
                    {
                        hits.Add(t);
                    }
                }
            }

            if (hits.Count < 2)
            {
                return 0;
            }

            hits.Sort();
            var drawn = 0;
            for (var i = 0; i + 1 < hits.Count && drawn < budget; i++)
            {
                if (hits[i + 1] - hits[i] < 1e-6)
                {
                    continue;
                }

                var mid = (hits[i] + hits[i + 1]) * 0.5;
                var x = originX + dirX * mid;
                var y = originY + dirY * mid;
                if (!Inside(x, y, points, rings))
                {
                    continue;
                }

                var x0 = originX + dirX * hits[i];
                var y0 = originY + dirY * hits[i];
                var x1 = originX + dirX * hits[i + 1];
                var y1 = originY + dirY * hits[i + 1];
                Add(xform.Apply(new XYZ(x0, y0, 0)), xform.Apply(new XYZ(x1, y1, 0)), color, layer);
                drawn++;
            }

            return drawn;
        }

        static bool LineHits(double originX, double originY, double dirX, double dirY, double x0, double y0, double x1, double y1, out double t)
        {
            var sx = x1 - x0;
            var sy = y1 - y0;
            var den = dirX * sy - dirY * sx;
            t = 0;
            if (Math.Abs(den) < 1e-12)
            {
                return false;
            }

            var qx = x0 - originX;
            var qy = y0 - originY;
            t = (qx * sy - qy * sx) / den;
            var u = (qx * dirY - qy * dirX) / den;
            return u >= -1e-7 && u <= 1 + 1e-7;
        }

        static bool Inside(double x, double y, List<(double X, double Y)> points, List<int> rings)
        {
            var hits = 0;
            for (var ring = 0; ring < rings.Count; ring++)
            {
                var start = rings[ring];
                var end = ring + 1 < rings.Count ? rings[ring + 1] : points.Count;
                for (var i = start; i < end; i++)
                {
                    var next = i + 1 < end ? i + 1 : start;
                    var y0 = points[i].Y;
                    var y1 = points[next].Y;
                    if ((y0 > y) == (y1 > y))
                    {
                        continue;
                    }

                    var xHit = points[i].X + (y - y0) * (points[next].X - points[i].X) / (y1 - y0);
                    if (xHit >= x)
                    {
                        hits++;
                    }
                }
            }

            return hits % 2 == 1;
        }

        static (double X, double Y, double Bulge)[] Bulged(Hatch.BoundaryPath.Polyline poly)
        {
            var vertices = new (double X, double Y, double Bulge)[poly.Vertices.Count];
            for (var i = 0; i < poly.Vertices.Count; i++)
            {
                vertices[i] = (poly.Vertices[i].X, poly.Vertices[i].Y, poly.Vertices[i].Z);
            }

            return vertices;
        }

        void AppendBulged(Hatch.BoundaryPath.Polyline poly, List<(double X, double Y)> ring)
        {
            if (poly.Vertices.Count == 0)
            {
                return;
            }

            var vertices = Bulged(poly);
            Push(ring, vertices[0].X, vertices[0].Y);
            var count = poly.IsClosed ? vertices.Length : vertices.Length - 1;
            for (var i = 0; i < count; i++)
            {
                var start = vertices[i];
                var end = vertices[(i + 1) % vertices.Length];
                var chain = new List<XYZ>();
                Bulge(start.X, start.Y, end.X, end.Y, start.Bulge, chain);
                foreach (var point in chain)
                {
                    Push(ring, point.X, point.Y);
                }
            }
        }

        void AddArrow(XForm xform, XYZ tip, double dirX, double dirY, double size, int color, int layer)
        {
            var length = Math.Sqrt(dirX * dirX + dirY * dirY);
            if (length < 1e-9 || size <= 1e-9)
            {
                return;
            }

            dirX /= length;
            dirY /= length;
            var backX = tip.X - dirX * size;
            var backY = tip.Y - dirY * size;
            var sideX = -dirY * size * 0.32;
            var sideY = dirX * size * 0.32;
            AddPatch(
                xform,
                [
                    (tip.X, tip.Y),
                    (backX + sideX, backY + sideY),
                    (backX - sideX, backY - sideY)
                ],
                [0],
                color,
                layer);
        }

        static void Push(List<(double X, double Y)> points, double x, double y)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                return;
            }

            if (points.Count > 0)
            {
                var last = points[^1];
                var dx = last.X - x;
                var dy = last.Y - y;
                if (dx * dx + dy * dy < 1e-12)
                {
                    return;
                }
            }

            points.Add((x, y));
        }

        static void TrimClosed(List<(double X, double Y)> points)
        {
            if (points.Count < 2)
            {
                return;
            }

            var first = points[0];
            var last = points[^1];
            var dx = first.X - last.X;
            var dy = first.Y - last.Y;
            if (dx * dx + dy * dy < 1e-12)
            {
                points.RemoveAt(points.Count - 1);
            }
        }

        static double SignedArea(List<(double X, double Y)> points)
        {
            double area = 0;
            for (var i = 0; i < points.Count; i++)
            {
                var next = points[(i + 1) % points.Count];
                area += points[i].X * next.Y - next.X * points[i].Y;
            }

            return area;
        }

        static string? DimensionLabel(Dimension dimension)
        {
            var text = dimension.Text;
            if (text == " ")
            {
                return null;
            }

            var measured = dimension.GetMeasurementText();
            if (string.IsNullOrEmpty(text))
            {
                return measured;
            }

            return text.Replace("<>", measured, StringComparison.Ordinal);
        }

        static double DimensionSize(Dimension dimension, bool arrow)
        {
            var style = dimension.Style;
            var size = style is null ? 0.18 : arrow ? style.ArrowSize : style.TextHeight;
            var scale = style?.ScaleFactor ?? 1;
            if (scale < 1e-9)
            {
                scale = 1;
            }

            size *= scale;
            return size > 1e-9 ? size : 0.18 * scale;
        }

        static double LeaderArrowSize(Leader leader)
        {
            var style = leader.Style;
            if (style is null)
            {
                return 0.18;
            }

            var size = style.ArrowSize;
            if (style.ScaleFactor > 1e-9)
            {
                size *= style.ScaleFactor;
            }

            return size > 1e-9 ? size : 0.18;
        }

        static double DistanceSquared(XYZ a, XYZ b)
        {
            var dx = a.X - b.X;
            var dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }
    }
}
