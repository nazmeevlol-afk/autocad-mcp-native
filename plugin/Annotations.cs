using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace AutoCadMcpPlugin;

public sealed partial class Entry
{
    private static object DrawMLeader(JsonElement args)
    {
        var doc = RequireDrawing(args);
        if (doc.IsReadOnly)
            throw new InvalidOperationException("The active drawing is read-only.");
        var arrow = Point(args, "arrow");
        var position = Point(args, "position");
        var text = Str(args, "text");
        if (text.Length > 2048)
            throw new ArgumentException("Text must be at most 2048 characters.");
        if (Math.Abs(arrow.Z - position.Z) > 1e-8 || arrow.DistanceTo(position) < 1e-8)
            throw new ArgumentException("Use distinct arrow and text points on the same XY plane.");

        var db = doc.Database;
        using var tr = db.TransactionManager.StartTransaction();
        var layoutName = OptStr(args, "layout");
        var ownerId = layoutName is null ? ModelSpace(tr, db) : RequirePaperLayout(tr, db, layoutName).BlockTableRecordId;
        var owner = (BlockTableRecord)tr.GetObject(ownerId, OpenMode.ForWrite);
        var styleId = db.MLeaderstyle;
        if (OptStr(args, "style") is string styleName)
        {
            var styles = (DBDictionary)tr.GetObject(db.MLeaderStyleDictionaryId, OpenMode.ForRead);
            if (!styles.Contains(styleName))
                throw new ArgumentException($"Multileader style '{styleName}' was not found.");
            styleId = styles.GetAt(styleName);
        }
        var style = (MLeaderStyle)tr.GetObject(styleId, OpenMode.ForRead);
        var height = Num(args, "height", style.TextHeight);
        if (height <= 0)
            throw new ArgumentOutOfRangeException("height", "Text height must be positive.");

        using var leader = new MLeader();
        leader.SetDatabaseDefaults(db);
        leader.MLeaderStyle = styleId;
        leader.ContentType = ContentType.MTextContent;
        leader.TextHeight = height;
        ApplyLayer(leader, args);

        using var content = new MText();
        content.SetDatabaseDefaults(db);
        if (!style.TextStyleId.IsNull) content.TextStyleId = style.TextStyleId;
        content.Color = style.TextColor;
        content.TextHeight = height;
        content.Location = new Point3d(position.X, position.Y, 0);
        content.Attachment = arrow.X <= position.X ? AttachmentPoint.MiddleLeft : AttachmentPoint.MiddleRight;
        content.Contents = text.Replace("\\", "\\\\").Replace("{", "\\{").Replace("}", "\\}")
            .Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\\P");
        leader.MText = content;
        leader.AddLeaderLine(new Point3d(arrow.X, arrow.Y, 0));
        if (arrow.Z != 0) leader.TransformBy(Matrix3d.Displacement(new Vector3d(0, 0, arrow.Z)));

        owner.AppendEntity(leader);
        tr.AddNewlyCreatedDBObject(leader, true);
        var result = new
        {
            handle = leader.Handle.ToString(),
            type = leader.GetRXClass().DxfName,
            layer = leader.Layer,
            layout = layoutName,
            style = style.Name,
            arrow = P(arrow),
            position = P(leader.TextLocation)
        };
        tr.Commit();
        return result;
    }

    private readonly struct TextBox
    {
        public readonly double Left, Bottom, Right, Top;

        public TextBox(double left, double bottom, double right, double top)
        {
            Left = left;
            Bottom = bottom;
            Right = right;
            Top = top;
        }

        public TextBox(Extents3d b) : this(b.MinPoint.X, b.MinPoint.Y, b.MaxPoint.X, b.MaxPoint.Y) { }

        public TextBox Intersect(TextBox b) =>
            new(Math.Max(Left, b.Left), Math.Max(Bottom, b.Bottom), Math.Min(Right, b.Right), Math.Min(Top, b.Top));

        public double Width => Right - Left;
        public double Height => Top - Bottom;
    }

    private sealed class Annotation
    {
        public string Handle { get; }
        public string Layer { get; }
        public ObjectId LayerId { get; }
        public ObjectId OwnerLayerId { get; }
        public string Kind { get; }
        public string Text { get; }
        public Extents3d Extents { get; }

        public Annotation(Entity entity, ObjectId ownerLayerId, string kind, string text, Extents3d extents)
        {
            Handle = entity.Handle.ToString();
            Layer = entity.Layer;
            LayerId = entity.LayerId;
            OwnerLayerId = ownerLayerId;
            Kind = kind;
            Text = text.Length <= 64 ? text : text.Substring(0, 63) + "…";
            Extents = extents;
        }

        public object Reference(string? viewport) => new { handle = Handle, layer = Layer, type = Kind, text = Text, viewport };
    }

    private static object CheckAnnotationOverlaps(JsonElement args)
    {
        var doc = RequireDrawing(args);
        var layoutName = Str(args, "layout");
        var tolerance = Num(args, "minOverlap", 0.01);
        var limit = Int(args, "limit", 100);
        if (tolerance < 0) throw new ArgumentOutOfRangeException("minOverlap", "Use a non-negative paper-unit tolerance.");
        if (limit < 1 || limit > 200) throw new ArgumentOutOfRangeException("limit", "Use a limit between 1 and 200.");

        var db = doc.Database;
        // AutoCAD reports every viewport on an inactive sheet as off.
        using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            layoutName = RequirePaperLayout(tr, db, layoutName).LayoutName;
        var layouts = LayoutManager.Current;
        var originalLayout = layouts.CurrentLayout;
        if (originalLayout == layoutName) return InspectSheetAnnotations(doc, layoutName, tolerance, limit);
        var originalViewport = Convert.ToInt16(Application.GetSystemVariable("CVPORT"));
        var wasInFloatingViewport = !db.TileMode && originalViewport > 1;
        try
        {
            layouts.CurrentLayout = layoutName;
            return InspectSheetAnnotations(doc, layoutName, tolerance, limit);
        }
        finally
        {
            RestoreLayout(doc, originalLayout, originalViewport, wasInFloatingViewport);
        }
    }

    private static object InspectSheetAnnotations(Document doc, string layoutName, double tolerance, int limit)
    {
        var db = doc.Database;
        using var tr = db.TransactionManager.StartOpenCloseTransaction();
        var layout = RequirePaperLayout(tr, db, layoutName);
        var paper = (BlockTableRecord)tr.GetObject(layout.BlockTableRecordId, OpenMode.ForRead);
        var layerVisibility = new Dictionary<ObjectId, bool>();
        var unavailable = 0;
        var paperText = CollectAnnotations(tr, paper, layerVisibility, ref unavailable);
        var labels = paperText.Select(a => (Source: a, Box: new TextBox(a.Extents), Viewport: (string?)null)).ToList();
        var skippedViewports = new List<object>();
        var viewports = 0;
        List<Annotation>? modelText = null;
        foreach (ObjectId id in paper)
        {
            if (!(tr.GetObject(id, OpenMode.ForRead) is Viewport viewport) ||
                viewport.Number == 1 || !viewport.On || !viewport.Visible)
                continue;
            var handle = viewport.Handle.ToString();
            if (viewport.PerspectiveOn || viewport.NonRectClipOn || viewport.FrontClipOn || viewport.BackClipOn || viewport.CustomScale <= 0)
            {
                skippedViewports.Add(new { handle, reason = "Perspective, clipped or invalid viewport." });
                continue;
            }
            modelText ??= CollectAnnotations(tr,
                (BlockTableRecord)tr.GetObject(ModelSpace(tr, db), OpenMode.ForRead), layerVisibility, ref unavailable);
            var frozen = new HashSet<ObjectId>(viewport.GetFrozenLayers().Cast<ObjectId>());
            var center = viewport.CenterPoint;
            var boundary = new TextBox(center.X - viewport.Width / 2, center.Y - viewport.Height / 2,
                center.X + viewport.Width / 2, center.Y + viewport.Height / 2);
            var projection = ModelToPaper(viewport);
            foreach (var text in modelText)
            {
                if (frozen.Contains(text.LayerId) || frozen.Contains(text.OwnerLayerId)) continue;
                var extents = text.Extents;
                extents.TransformBy(projection);
                var visible = new TextBox(extents).Intersect(boundary);
                if (visible.Width > 0 && visible.Height > 0) labels.Add((text, visible, handle));
            }
            viewports++;
        }

        labels.Sort((a, b) => a.Box.Left.CompareTo(b.Box.Left));
        var overlaps = new List<object>();
        for (var i = 0; i < labels.Count && overlaps.Count <= limit; i++)
        {
            var left = labels[i];
            for (var j = i + 1; j < labels.Count && labels[j].Box.Left < left.Box.Right - tolerance; j++)
            {
                var right = labels[j];
                var intersection = left.Box.Intersect(right.Box);
                if (intersection.Width <= tolerance || intersection.Height <= tolerance) continue;
                overlaps.Add(new
                {
                    first = left.Source.Reference(left.Viewport),
                    second = right.Source.Reference(right.Viewport),
                    paperBounds = new { minX = intersection.Left, minY = intersection.Bottom, maxX = intersection.Right, maxY = intersection.Top }
                });
                if (overlaps.Count > limit) break;
            }
        }
        return new
        {
            drawing = doc.Name, layout = layout.LayoutName, checkedLabels = labels.Count, checkedViewports = viewports,
            skippedViewports, annotationsWithoutBounds = unavailable, minOverlap = tolerance,
            truncated = overlaps.Count > limit, overlaps = overlaps.Take(limit).ToArray()
        };
    }

    private static Matrix3d ModelToPaper(Viewport viewport)
    {
        // The model view is centered at ViewCenter in display coordinates, not WCS.
        var viewToWorld = Matrix3d.Rotation(-viewport.TwistAngle, viewport.ViewDirection, viewport.ViewTarget) *
            Matrix3d.Displacement(viewport.ViewTarget - Point3d.Origin) * Matrix3d.PlaneToWorld(viewport.ViewDirection);
        var scale = viewport.CustomScale;
        var center = viewport.CenterPoint;
        var offset = new Vector3d(center.X - viewport.ViewCenter.X * scale, center.Y - viewport.ViewCenter.Y * scale, 0);
        return Matrix3d.Displacement(offset) * Matrix3d.Scaling(scale, Point3d.Origin) * viewToWorld.Inverse();
    }

    private static List<Annotation> CollectAnnotations(Transaction tr, BlockTableRecord space,
        Dictionary<ObjectId, bool> visibility, ref int unavailable)
    {
        var annotations = new List<Annotation>();
        foreach (ObjectId id in space)
        {
            if (!(tr.GetObject(id, OpenMode.ForRead) is Entity entity) ||
                !(entity is DBText || entity is MText || entity is MLeader || entity is BlockReference) ||
                !IsPrintable(tr, entity, visibility))
                continue;
            if (entity is BlockReference block)
            {
                foreach (ObjectId attributeId in block.AttributeCollection)
                {
                    if (tr.GetObject(attributeId, OpenMode.ForRead) is AttributeReference attribute &&
                        !attribute.Invisible && IsPrintable(tr, attribute, visibility))
                        AddAnnotation(attribute, block.LayerId, annotations, ref unavailable);
                }
            }
            else AddAnnotation(entity, ObjectId.Null, annotations, ref unavailable);
        }
        return annotations;
    }

    private static bool IsPrintable(Transaction tr, Entity entity, Dictionary<ObjectId, bool> visibility)
    {
        if (!entity.Visible) return false;
        var id = entity.LayerId;
        if (visibility.TryGetValue(id, out var visible)) return visible;
        var layer = (LayerTableRecord)tr.GetObject(id, OpenMode.ForRead);
        return visibility[id] = !layer.IsOff && !layer.IsFrozen && layer.IsPlottable;
    }

    private static void AddAnnotation(Entity entity, ObjectId ownerLayerId, List<Annotation> result, ref int unavailable)
    {
        try
        {
            string? text;
            Extents3d bounds;
            if (entity is MLeader leader)
            {
                if (leader.ContentType != ContentType.MTextContent) return;
                using var content = leader.MText;
                text = content?.Text;
                bounds = leader.GetContentGeomExtents();
            }
            else
            {
                text = entity is MText multiline ? multiline.Text : ((DBText)entity).TextString;
                bounds = entity.GeometricExtents;
            }
            if (string.IsNullOrWhiteSpace(text)) return;
            result.Add(new Annotation(entity, ownerLayerId, entity.GetRXClass().DxfName, text!, bounds));
        }
        catch (Autodesk.AutoCAD.Runtime.Exception)
        {
            unavailable++;
        }
    }
}
