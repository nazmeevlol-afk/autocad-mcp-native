using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.PlottingServices;

namespace AutoCadMcpPlugin;

public sealed partial class Entry
{
    private const string DefaultPdfDevice = "DWG To PDF.pc3";

    private static object ListLayouts()
    {
        var doc = Doc();
        var current = LayoutManager.Current.CurrentLayout;
        using var transaction = doc.Database.TransactionManager.StartOpenCloseTransaction();
        var layouts = (DBDictionary)transaction.GetObject(doc.Database.LayoutDictionaryId, OpenMode.ForRead);
        var paperLayouts = new List<Layout>();
        foreach (DBDictionaryEntry entry in layouts)
        {
            var layout = (Layout)transaction.GetObject(entry.Value, OpenMode.ForRead);
            if (!layout.ModelType) paperLayouts.Add(layout);
        }
        var sheets = paperLayouts
            .OrderBy(layout => layout.TabOrder)
            .Select(layout => new
            {
                name = layout.LayoutName,
                current = layout.LayoutName == current,
                device = layout.PlotConfigurationName,
                media = layout.CanonicalMediaName,
                paperWidth = layout.PlotPaperSize.X,
                paperHeight = layout.PlotPaperSize.Y,
                paperUnits = layout.PlotPaperUnits.ToString(),
                rotation = layout.PlotRotation.ToString(),
                plotArea = layout.PlotType.ToString(),
                styleSheet = layout.CurrentStyleSheet
            }).ToArray();
        return new { drawing = doc.Name, layouts = sheets };
    }

    private static object PlotLayoutToPdf(JsonElement args, bool preview)
    {
        var doc = RequireDrawing(args);

        var layoutName = Str(args, "layout");
        var path = FullPath(Str(args, "path"), ".pdf");
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException("The PDF output directory must already exist.");
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("The PDF output path already exists. Choose a new file name.");
        if (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
            throw new InvalidOperationException("AutoCAD is already plotting. Wait for that job to finish.");

        using var settings = new PlotSettings(false);
        ObjectId layoutId;
        using (var transaction = doc.Database.TransactionManager.StartOpenCloseTransaction())
        {
            var layout = RequirePaperLayout(transaction, doc.Database, layoutName);
            layoutId = layout.ObjectId;
            settings.CopyFrom(layout);
            layoutName = layout.LayoutName;
        }

        ConfigurePdfDevice(settings);
        var temporary = Path.Combine(directory, $".cad-agent-{Guid.NewGuid():N}.pdf");
        try
        {
            RenderLayoutPdf(doc, layoutId, layoutName, settings, temporary);
            VerifyPdf(temporary);
            File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }

        return new
        {
            drawing = doc.Name,
            layout = layoutName,
            path,
            preview,
            pages = 1,
            device = settings.PlotConfigurationName,
            media = settings.CanonicalMediaName,
            paperWidth = settings.PlotPaperSize.X,
            paperHeight = settings.PlotPaperSize.Y,
            paperUnits = settings.PlotPaperUnits.ToString(),
            rotation = settings.PlotRotation.ToString(),
            styleSheet = settings.CurrentStyleSheet
        };
    }

    private static string FullPath(string path, string extension)
    {
        if (!Path.IsPathRooted(path) || Path.GetPathRoot(path)!.Length < 3 ||
            !string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"An absolute {extension} file path is required.");
        return Path.GetFullPath(path);
    }

    private static Document RequireDrawing(JsonElement args)
    {
        var doc = Doc();
        var expected = FullPath(Str(args, "expectedDrawing"), ".dwg");
        if (!string.Equals(doc.Name, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The active drawing changed. Confirm the DWG path before retrying.");
        return doc;
    }

    private static Layout RequirePaperLayout(Transaction transaction, Database db, string name)
    {
        var layouts = (DBDictionary)transaction.GetObject(db.LayoutDictionaryId, OpenMode.ForRead);
        if (!layouts.Contains(name))
            throw new ArgumentException("Paper-space layout not found. Use a name returned by list_layouts.");
        var layout = (Layout)transaction.GetObject(layouts.GetAt(name), OpenMode.ForRead);
        if (layout.ModelType)
            throw new ArgumentException("Select a paper-space layout. Model space is not supported here.");
        return layout;
    }

    private static void ConfigurePdfDevice(PlotSettings settings)
    {
        var validator = PlotSettingsValidator.Current;
        validator.RefreshLists(settings);
        var devices = validator.GetPlotDeviceList().Cast<string>();
        var savedDevice = settings.PlotConfigurationName;
        var media = settings.CanonicalMediaName;
        if (string.IsNullOrWhiteSpace(media) || media == "none_user_media")
            throw new InvalidOperationException("The layout has no saved paper size. Set one in Page Setup first.");

        if (!savedDevice.EndsWith(".pc3", StringComparison.OrdinalIgnoreCase) ||
            savedDevice.IndexOf("PDF", StringComparison.OrdinalIgnoreCase) < 0 ||
            !devices.Contains(savedDevice, StringComparer.OrdinalIgnoreCase))
        {
            if (!devices.Contains(DefaultPdfDevice, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"PDF plotter '{DefaultPdfDevice}' is not available.");
            try
            {
                validator.SetPlotConfigurationName(settings, DefaultPdfDevice, media);
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                throw new InvalidOperationException($"PDF plotter does not accept saved media '{media}'. Set an equivalent PDF paper size in Page Setup.", ex);
            }
        }

        if (!string.Equals(settings.CanonicalMediaName, media, StringComparison.Ordinal))
            throw new InvalidOperationException($"The PDF plotter cannot use saved media '{media}' exactly.");

        var style = settings.CurrentStyleSheet;
        if (settings.PlotPlotStyles && !string.IsNullOrEmpty(style) &&
            !validator.GetPlotStyleSheetList().Cast<string>().Contains(style, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The plot style '{style}' from the layout is unavailable.");
    }

    private static void RenderLayoutPdf(Document doc, ObjectId layoutId, string layoutName, PlotSettings settings, string path)
    {
        var layouts = LayoutManager.Current;
        var originalLayout = layouts.CurrentLayout;
        var originalViewport = Convert.ToInt16(Application.GetSystemVariable("CVPORT"));
        var wasInFloatingViewport = !doc.Database.TileMode && originalViewport > 1;
        var backgroundPlot = Application.GetSystemVariable("BACKGROUNDPLOT");
        try
        {
            Application.SetSystemVariable("BACKGROUNDPLOT", 0);
            if (originalLayout != layoutName) layouts.CurrentLayout = layoutName;
            if (Convert.ToInt16(Application.GetSystemVariable("CVPORT")) > 1)
                doc.Editor.SwitchToPaperSpace();

            using var info = new PlotInfo { Layout = layoutId, OverrideSettings = settings };
            using var validator = new PlotInfoValidator { MediaMatchingPolicy = MatchingPolicy.MatchEnabled };
            validator.Validate(info);
            var validated = info.ValidatedSettings;
            if (!string.Equals(validated.CanonicalMediaName, settings.CanonicalMediaName, StringComparison.OrdinalIgnoreCase) ||
                validated.PlotPaperSize.GetDistanceTo(settings.PlotPaperSize) > 0.1)
                throw new InvalidOperationException($"AutoCAD selected media '{validated.CanonicalMediaName}' instead of '{settings.CanonicalMediaName}'. Verify the page setup.");
            using var engine = PlotFactory.CreatePublishEngine();
            using var progress = new PlotProgressDialog(false, 1, false);
            progress.OnBeginPlot();
            progress.IsVisible = false;
            engine.BeginPlot(progress, null);
            engine.BeginDocument(info, doc.Name, null, 1, true, path);
            progress.OnBeginSheet();
            using (var page = new PlotPageInfo())
                engine.BeginPage(page, info, true, null);
            engine.BeginGenerateGraphics(null);
            engine.EndGenerateGraphics(null);
            engine.EndPage(null);
            progress.OnEndSheet();
            engine.EndDocument(null);
            progress.OnEndPlot();
            engine.EndPlot(null);
        }
        finally
        {
            try
            {
                RestoreLayout(doc, originalLayout, originalViewport, wasInFloatingViewport);
            }
            finally
            {
                Application.SetSystemVariable("BACKGROUNDPLOT", backgroundPlot);
            }
        }
    }

    private static void RestoreLayout(Document doc, string name, short originalViewport, bool wasInFloatingViewport)
    {
        var layouts = LayoutManager.Current;
        if (layouts.CurrentLayout != name) layouts.CurrentLayout = name;
        if (!wasInFloatingViewport) return;
        var currentViewport = Convert.ToInt16(Application.GetSystemVariable("CVPORT"));
        if (currentViewport == originalViewport) return;
        if (currentViewport == 1) doc.Editor.SwitchToModelSpace();
        Application.SetSystemVariable("CVPORT", originalViewport);
    }

    private static void VerifyPdf(string path)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (System.Text.Encoding.ASCII.GetString(reader.ReadBytes(5)) != "%PDF-")
            throw new IOException("AutoCAD did not create a valid PDF file.");
    }
}
