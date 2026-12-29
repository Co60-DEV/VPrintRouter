using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using VPrintRouter.Models;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;
using GdiBitmap = System.Drawing.Bitmap;
using WpfBitmapFrame = System.Windows.Media.Imaging.BitmapFrame;
using WpfBrushMappingMode = System.Windows.Media.BrushMappingMode;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfDocumentPage = System.Windows.Documents.DocumentPage;
using WpfDrawingVisual = System.Windows.Media.DrawingVisual;
using WpfPixelFormats = System.Windows.Media.PixelFormats;
using WpfPngBitmapEncoder = System.Windows.Media.Imaging.PngBitmapEncoder;
using WpfRect = System.Windows.Rect;
using WpfRenderTargetBitmap = System.Windows.Media.Imaging.RenderTargetBitmap;
using WpfStretch = System.Windows.Media.Stretch;
using WpfVisualBrush = System.Windows.Media.VisualBrush;
using WpfXpsDocument = System.Windows.Xps.Packaging.XpsDocument;

namespace VPrintRouter.Services;

/// <summary>
/// Renders captured print jobs and sends the rasterized pages to the selected
/// printer through the normal GDI spooler path.  The virtual printer driver
/// produces XPS jobs (in the interleaved MXDC package layout); legacy PDF jobs
/// in the queue are also accepted (Windows.Data.Pdf for PDF, WPF XPS for XPS).
/// No third-party library or external executable is required.
/// </summary>
public static class JobRenderService
{
    private enum JobFormat
    {
        Unknown,
        Pdf,
        Xps
    }

    private sealed record RenderedPage(GdiBitmap Image, double WidthInches, double HeightInches);

    // The inbox XPS writer used by the virtual printer emits an interleaved
    // package: every part is split into "<part>/[n].piece" ZIP entries.  The
    // .NET (Core) packaging stack cannot read that layout directly, so the
    // pieces are merged into a regular XPS package before WPF opens it.
    private static readonly Regex PieceEntryPattern = new(
        @"^(?<part>.+)/\[(?<index>\d+)\]\.(?<last>last\.)?piece$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static async Task<JobInfo?> TryInspectAsync(string jobPath)
    {
        try
        {
            var fileInfo = new FileInfo(jobPath);
            if (!fileInfo.Exists || fileInfo.Length < 64)
            {
                return null;
            }

            var format = DetectFormat(jobPath);
            if (format == JobFormat.Pdf)
            {
                var file = await StorageFile.GetFileFromPathAsync(jobPath);
                var document = await PdfDocument.LoadFromFileAsync(file);
                if (document.PageCount == 0)
                {
                    return null;
                }
                return new JobInfo(checked((int)document.PageCount), fileInfo.Length);
            }

            if (format == JobFormat.Xps)
            {
                var pageCount = await RunOnStaThread(() => InspectXps(jobPath));
                if (pageCount <= 0)
                {
                    AppLog.Warn($"XPS job has no readable pages: '{jobPath}' (pageCount={pageCount})");
                    return null;
                }
                var printOptions = TryReadPrintOptions(jobPath);
                return new JobInfo(pageCount, fileInfo.Length, printOptions);
            }

            AppLog.Warn($"Unrecognized print job format for '{jobPath}' (detected={format}).");
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Print job validation failed for '{jobPath}': {ex}");
            return null;
        }
    }

    private static Task<T> RunOnStaThread<T>(Func<T> action)
    {
        // WPF XPS/DocumentPaginator objects require an STA thread.
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(action());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return completion.Task;
    }

    public static async Task PrintAsync(
        string jobPath,
        string printerName,
        string documentName,
        int dpi,
        JobPrintOptions? printOptions = null,
        JobDuplexMode? duplexOverride = null,
        bool forceA4ForNonA4Jobs = false)
    {
        if (string.IsNullOrWhiteSpace(printerName))
        {
            throw new ArgumentException("Принтер не выбран.", nameof(printerName));
        }

        dpi = Math.Clamp(dpi, 100, 400);
        var format = DetectFormat(jobPath);
        if (printOptions == null && format == JobFormat.Xps)
        {
            printOptions = TryReadPrintOptions(jobPath);
        }

        if (duplexOverride.HasValue)
        {
            var jobDuplex = printOptions?.Duplex;
            printOptions = (printOptions ?? new JobPrintOptions()) with { Duplex = duplexOverride.Value };
            AppLog.Info(
                $"Duplex override selected in the chooser: {duplexOverride.Value} " +
                $"(job ticket: {jobDuplex?.ToString() ?? "not specified"}).");
        }

        List<RenderedPage> pages;

        if (format == JobFormat.Pdf)
        {
            pages = await RenderPdfPagesAsync(jobPath, dpi);
        }
        else if (format == JobFormat.Xps)
        {
            pages = await RenderXpsPagesAsync(jobPath, dpi);
        }
        else
        {
            throw new InvalidOperationException("Файл задания не является PDF или XPS.");
        }

        if (pages.Count == 0)
        {
            throw new InvalidOperationException("Файл задания не содержит страниц.");
        }

        try
        {
            await Task.Run(() => SendToPrinter(pages, printerName, documentName, printOptions, forceA4ForNonA4Jobs));
        }
        finally
        {
            foreach (var page in pages)
            {
                page.Image.Dispose();
            }
        }
    }

    /// <summary>
    /// Reads paper, orientation and duplex from the job print ticket written by
    /// the XPS driver into Metadata/Job_PT.xml.  Legacy PDF jobs have no ticket.
    /// </summary>
    public static JobPrintOptions? TryReadPrintOptions(string jobPath)
    {
        try
        {
            using var stream = new FileStream(
                jobPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

            var entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.TrimStart('/'), "Metadata/Job_PT.xml", StringComparison.OrdinalIgnoreCase));
            if (entry != null)
            {
                using var entryStream = entry.Open();
                return ParsePrintTicket(entryStream);
            }

            // Defensive fallback for an interleaved package where the ticket is split into pieces.
            var pieces = new List<(int Index, ZipArchiveEntry Entry)>();
            foreach (var candidate in archive.Entries)
            {
                var match = PieceEntryPattern.Match(candidate.FullName);
                if (!match.Success)
                {
                    continue;
                }
                if (!string.Equals(match.Groups["part"].Value.TrimStart('/'), "Metadata/Job_PT.xml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                pieces.Add((
                    int.Parse(match.Groups["index"].Value, CultureInfo.InvariantCulture),
                    candidate));
            }

            if (pieces.Count == 0)
            {
                return null;
            }

            using var buffer = new MemoryStream();
            foreach (var piece in pieces.OrderBy(item => item.Index))
            {
                using var pieceStream = piece.Entry.Open();
                pieceStream.CopyTo(buffer);
            }
            buffer.Position = 0;
            return ParsePrintTicket(buffer);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not read job print ticket from '{jobPath}': {ex.Message}");
            return null;
        }
    }

    private static JobPrintOptions? ParsePrintTicket(Stream ticketStream)
    {
        var document = XDocument.Load(ticketStream);
        var features = document.Descendants()
            .Where(element => element.Name.LocalName == "Feature")
            .ToList();

        XElement? FindFeature(string localName) => features.FirstOrDefault(element =>
            string.Equals(StripOptionPrefix((string?)element.Attribute("name") ?? string.Empty),
                localName, StringComparison.OrdinalIgnoreCase));

        string? OptionName(string featureLocalName)
        {
            var option = FindFeature(featureLocalName)?.Elements()
                .FirstOrDefault(element => element.Name.LocalName == "Option");
            var name = (string?)option?.Attribute("name");
            return string.IsNullOrWhiteSpace(name) ? null : StripOptionPrefix(name);
        }

        int? ScoredInt(XElement? option, string propertyLocalName)
        {
            var property = option?.Elements().FirstOrDefault(element =>
                element.Name.LocalName == "ScoredProperty" &&
                string.Equals(StripOptionPrefix((string?)element.Attribute("name") ?? string.Empty),
                    propertyLocalName, StringComparison.OrdinalIgnoreCase));
            var value = property?.Elements()
                .FirstOrDefault(element => element.Name.LocalName == "Value")?.Value;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }

        var mediaFeature = FindFeature("PageMediaSize");
        var mediaOption = mediaFeature?.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "Option");
        var paperKeyword = OptionName("PageMediaSize");
        var paper = PrintSettingsCatalog.FindPaperByKeyword(paperKeyword);
        var widthMicrons = ScoredInt(mediaOption, "MediaSizeWidth");
        var heightMicrons = ScoredInt(mediaOption, "MediaSizeHeight");
        if (widthMicrons is not > 0)
        {
            widthMicrons = paper?.WidthMicrons;
        }
        if (heightMicrons is not > 0)
        {
            heightMicrons = paper?.HeightMicrons;
        }

        var paperName = paper?.Name;
        if (string.IsNullOrWhiteSpace(paperName) &&
            !string.IsNullOrWhiteSpace(paperKeyword) &&
            !paperKeyword.Equals("CustomMediaSize", StringComparison.OrdinalIgnoreCase) &&
            !paperKeyword.Equals("AutoSelect", StringComparison.OrdinalIgnoreCase))
        {
            paperName = paperKeyword;
        }

        var landscape = OptionName("PageOrientation") switch
        {
            "Landscape" => (bool?)true,
            "Portrait" => false,
            _ => null
        };

        var duplex = PrintSettingsCatalog.ParseJobDuplex(OptionName("JobDuplexAllDocumentsContiguously"));
        var outputColor = OptionName("PageOutputColor");
        var inputBin = OptionName("JobInputBin");

        var resolutionFeature = FindFeature("PageResolution");
        var resolutionOption = resolutionFeature?.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "Option");
        var resolutionX = ScoredInt(resolutionOption, "ResolutionX");
        var resolutionY = ScoredInt(resolutionOption, "ResolutionY");

        // JobCopiesAllDocuments is normally a ParameterInit, but accept a Feature as well.
        int? copies = null;
        var copiesParameter = document.Descendants().FirstOrDefault(element =>
            element.Name.LocalName == "ParameterInit" &&
            string.Equals(StripOptionPrefix((string?)element.Attribute("name") ?? string.Empty),
                "JobCopiesAllDocuments", StringComparison.OrdinalIgnoreCase));
        var copiesValue = copiesParameter?.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "Value")?.Value;
        if (int.TryParse(copiesValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCopies) &&
            parsedCopies > 0)
        {
            copies = parsedCopies;
        }
        else
        {
            var copiesFeature = FindFeature("JobCopiesAllDocuments");
            var copiesOption = copiesFeature?.Elements()
                .FirstOrDefault(element => element.Name.LocalName == "Option");
            var featureValue = copiesOption?.Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "Value")?.Value;
            if (int.TryParse(featureValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedCopies) &&
                parsedCopies > 0)
            {
                copies = parsedCopies;
            }
        }

        var options = new JobPrintOptions
        {
            PaperKeyword = paperKeyword,
            PaperName = paperName,
            PaperWidthMicrons = widthMicrons,
            PaperHeightMicrons = heightMicrons,
            Landscape = landscape,
            Duplex = duplex,
            Copies = copies,
            OutputColor = outputColor,
            ResolutionX = resolutionX,
            ResolutionY = resolutionY,
            InputBin = inputBin
        };
        return options.HasAny ? options : null;
    }

    private static string StripOptionPrefix(string value) => PrintSettingsCatalog.StripPrefix(value);

    private static JobFormat DetectFormat(string path)
    {
        Span<byte> signature = stackalloc byte[8];
        int read;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            read = stream.Read(signature);
        }

        if (read >= 5 && signature[0] == 0x25 && signature[1] == 0x50 && signature[2] == 0x44 &&
            signature[3] == 0x46 && signature[4] == 0x2D)
        {
            return JobFormat.Pdf;
        }

        // Both XPS and OpenXPS packages are ZIP containers.
        if (read >= 4 && signature[0] == 0x50 && signature[1] == 0x4B && signature[2] == 0x03 && signature[3] == 0x04)
        {
            return JobFormat.Xps;
        }

        return JobFormat.Unknown;
    }

    private static async Task<List<RenderedPage>> RenderPdfPagesAsync(string pdfPath, int dpi)
    {
        var file = await StorageFile.GetFileFromPathAsync(pdfPath);
        var document = await PdfDocument.LoadFromFileAsync(file);
        if (document.PageCount == 0)
        {
            throw new InvalidOperationException("Файл задания не содержит страниц.");
        }

        var pages = new List<RenderedPage>(checked((int)document.PageCount));
        try
        {
            for (uint index = 0; index < document.PageCount; index++)
            {
                using var page = document.GetPage(index);
                var size = page.Size; // device-independent pixels (1/96 inch)
                if (size.Width <= 1 || size.Height <= 1)
                {
                    throw new InvalidOperationException($"Страница {index + 1} имеет некорректный размер.");
                }

                var widthPx = size.Width / 96.0 * dpi;
                var heightPx = size.Height / 96.0 * dpi;

                // Keep memory usage sane for very large pages.
                var cap = 5200.0 / Math.Max(widthPx, heightPx);
                if (cap < 1.0)
                {
                    widthPx *= cap;
                    heightPx *= cap;
                }

                var options = new PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Max(1, Math.Round(widthPx)),
                    DestinationHeight = (uint)Math.Max(1, Math.Round(heightPx)),
                    BackgroundColor = new Windows.UI.Color { A = 255, R = 255, G = 255, B = 255 }
                };

                using var stream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(stream, options);
                var png = await ReadAllBytesAsync(stream);

                // GDI+ keeps a reference to the stream that created the Bitmap for the
                // lifetime of that Bitmap, so clone it while the MemoryStream is alive.
                using var memory = new MemoryStream(png, writable: false);
                using var decoded = new GdiBitmap(memory);
                var detached = decoded.Clone(
                    new Rectangle(0, 0, decoded.Width, decoded.Height),
                    PixelFormat.Format32bppArgb);
                pages.Add(new RenderedPage(detached, size.Width / 96.0, size.Height / 96.0));
            }

            return pages;
        }
        catch
        {
            foreach (var page in pages)
            {
                page.Image.Dispose();
            }
            throw;
        }
    }

    private static int InspectXps(string xpsPath)
    {
        return WithReadableXps(xpsPath, readablePath =>
        {
            using var xps = new WpfXpsDocument(readablePath, FileAccess.Read);
            var sequence = xps.GetFixedDocumentSequence();
            if (sequence == null)
            {
                return 0;
            }

            var total = 0;
            foreach (var reference in sequence.References)
            {
                var document = reference.GetDocument(false);
                total += document?.DocumentPaginator.PageCount ?? 0;
            }
            return total;
        });
    }

    private static T WithReadableXps<T>(string xpsPath, Func<string, T> action)
    {
        string? temporaryPath = null;
        try
        {
            string readablePath;
            if (TryNormalizeInterleavedXps(xpsPath, out var normalizedPath))
            {
                temporaryPath = normalizedPath;
                readablePath = normalizedPath!;
            }
            else
            {
                readablePath = xpsPath;
            }

            return action(readablePath);
        }
        finally
        {
            if (temporaryPath != null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"Could not delete temporary XPS file '{temporaryPath}': {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Merges an interleaved XPS package (ZIP entries named "&lt;part&gt;/[n].piece")
    /// into a standard XPS package. Returns false when the source is already a
    /// regular package; the caller can then open it in place.
    /// </summary>
    private static bool TryNormalizeInterleavedXps(string sourcePath, out string? normalizedPath)
    {
        normalizedPath = null;

        using (var sourceStream = new FileStream(
                   sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var source = new ZipArchive(sourceStream, ZipArchiveMode.Read, leaveOpen: false))
        {
            var hasPieces = false;
            foreach (var entry in source.Entries)
            {
                if (PieceEntryPattern.IsMatch(entry.FullName))
                {
                    hasPieces = true;
                    break;
                }
            }

            if (!hasPieces)
            {
                return false;
            }

            var regularEntries = new List<ZipArchiveEntry>();
            var pieceGroups = new Dictionary<string, List<(int Index, ZipArchiveEntry Entry)>>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var entry in source.Entries)
            {
                var match = PieceEntryPattern.Match(entry.FullName);
                if (!match.Success)
                {
                    regularEntries.Add(entry);
                    continue;
                }

                var partName = match.Groups["part"].Value;
                if (!pieceGroups.TryGetValue(partName, out var pieces))
                {
                    pieces = new List<(int, ZipArchiveEntry)>();
                    pieceGroups.Add(partName, pieces);
                }
                pieces.Add((int.Parse(match.Groups["index"].Value, System.Globalization.CultureInfo.InvariantCulture), entry));
            }

            var tempFolder = Path.Combine(Path.GetTempPath(), "VPrintRouter");
            Directory.CreateDirectory(tempFolder);
            var tempPath = Path.Combine(tempFolder, $"xps-{Guid.NewGuid():N}.xps");

            try
            {
                using (var targetStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var target = new ZipArchive(targetStream, ZipArchiveMode.Create, leaveOpen: false))
                {
                    foreach (var entry in regularEntries)
                    {
                        if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                        {
                            continue;
                        }
                        CopyZipEntry(entry, target, entry.FullName);
                    }

                    foreach (var group in pieceGroups)
                    {
                        var targetEntry = target.CreateEntry(group.Key, CompressionLevel.Optimal);
                        using var targetEntryStream = targetEntry.Open();
                        foreach (var piece in group.Value.OrderBy(item => item.Index))
                        {
                            using var pieceStream = piece.Entry.Open();
                            pieceStream.CopyTo(targetEntryStream);
                        }
                    }
                }
            }
            catch
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best effort cleanup.
                }
                throw;
            }

            normalizedPath = tempPath;
            return true;
        }
    }

    private static void CopyZipEntry(ZipArchiveEntry sourceEntry, ZipArchive target, string targetName)
    {
        var targetEntry = target.CreateEntry(targetName, CompressionLevel.Optimal);
        using var sourceStream = sourceEntry.Open();
        using var targetStream = targetEntry.Open();
        sourceStream.CopyTo(targetStream);
    }

    private static Task<List<RenderedPage>> RenderXpsPagesAsync(string xpsPath, int dpi)
    {
        // WPF XPS/DocumentPaginator objects require an STA thread; run the whole
        // rendering pass on a dedicated STA worker so the UI stays responsive.
        return RunOnStaThread(() => RenderXpsPages(xpsPath, dpi));
    }

    private static List<RenderedPage> RenderXpsPages(string xpsPath, int dpi)
    {
        return WithReadableXps(xpsPath, readablePath => RenderXpsPagesCore(readablePath, dpi));
    }

    private static List<RenderedPage> RenderXpsPagesCore(string xpsPath, int dpi)
    {
        var pages = new List<RenderedPage>();
        try
        {
            using var xps = new WpfXpsDocument(xpsPath, FileAccess.Read);
            var sequence = xps.GetFixedDocumentSequence();
            if (sequence == null)
            {
                return pages;
            }

            foreach (var reference in sequence.References)
            {
                var document = reference.GetDocument(false);
                if (document == null)
                {
                    continue;
                }

                var paginator = document.DocumentPaginator;
                var pageCount = paginator.PageCount;
                var pageNumber = 0;
                for (int index = 0; index < pageCount; index++)
                {
                    WpfDocumentPage? page = null;
                    try
                    {
                        page = paginator.GetPage(index);
                        var size = page.Size; // device-independent pixels (1/96 inch)
                        if (size.Width <= 1 || size.Height <= 1)
                        {
                            throw new InvalidOperationException($"Страница {++pageNumber} имеет некорректный размер.");
                        }
                        pageNumber++;

                        var widthPx = size.Width / 96.0 * dpi;
                        var heightPx = size.Height / 96.0 * dpi;
                        var cap = Math.Min(1.0, 5200.0 / Math.Max(widthPx, heightPx));
                        widthPx *= cap;
                        heightPx *= cap;

                        var targetWidth = (int)Math.Max(1, Math.Round(widthPx));
                        var targetHeight = (int)Math.Max(1, Math.Round(heightPx));

                        // RenderTargetBitmap draws in device-independent pixels (1/96 inch)
                        // scaled by its DPI. A visual sized to targetWidth x targetHeight DIPs
                        // would be zoomed by dpi/96 and cropped at dpi > 96, so the drawing
                        // surface must be the target bitmap size converted back to DIPs.
                        var renderWidth = targetWidth * 96.0 / dpi;
                        var renderHeight = targetHeight * 96.0 / dpi;

                        var visual = new WpfDrawingVisual();
                        using (var context = visual.RenderOpen())
                        {
                            context.DrawRectangle(
                                WpfBrushes.White, null, new WpfRect(0, 0, renderWidth, renderHeight));
                            var brush = new WpfVisualBrush(page.Visual)
                            {
                                Stretch = WpfStretch.Fill,
                                ViewboxUnits = WpfBrushMappingMode.Absolute,
                                Viewbox = new WpfRect(0, 0, size.Width, size.Height)
                            };
                            context.DrawRectangle(brush, null, new WpfRect(0, 0, renderWidth, renderHeight));
                        }

                        var bitmap = new WpfRenderTargetBitmap(
                            targetWidth, targetHeight, dpi, dpi, WpfPixelFormats.Pbgra32);
                        bitmap.Render(visual);

                        var encoder = new WpfPngBitmapEncoder();
                        encoder.Frames.Add(WpfBitmapFrame.Create(bitmap));
                        using var memory = new MemoryStream();
                        encoder.Save(memory);
                        memory.Position = 0;
                        using var decoded = new GdiBitmap(memory);
                        var detached = decoded.Clone(
                            new Rectangle(0, 0, decoded.Width, decoded.Height),
                            PixelFormat.Format32bppArgb);
                        pages.Add(new RenderedPage(detached, size.Width / 96.0, size.Height / 96.0));
                    }
                    finally
                    {
                        page?.Dispose();
                    }
                }
            }

            return pages;
        }
        catch
        {
            foreach (var page in pages)
            {
                page.Image.Dispose();
            }
            throw;
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(IRandomAccessStream stream)
    {
        stream.Seek(0);
        var size = checked((uint)stream.Size);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync(size);
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static void SendToPrinter(
        IReadOnlyList<RenderedPage> pages,
        string printerName,
        string documentName,
        JobPrintOptions? printOptions,
        bool forceA4ForNonA4Jobs)
    {
        using var document = new PrintDocument();
        document.PrinterSettings.PrinterName = printerName;
        if (!document.PrinterSettings.IsValid)
        {
            throw new InvalidOperationException($"Принтер «{printerName}» не найден или недоступен.");
        }

        document.DocumentName = string.IsNullOrWhiteSpace(documentName)
            ? "VPrint Router"
            : documentName.Trim();
        document.PrintController = new StandardPrintController();
        document.OriginAtMargins = false;

        var forwardingLog = new ForwardingLog(printerName, printOptions);
        if (printOptions != null)
        {
            AppLog.Info($"Job print settings for '{printerName}': {printOptions.DescribeForLog()}.");
        }

        // Decide per page whether the A4 override applies. A4 in portrait or landscape
        // counts as A4; any other sheet size (A5, Letter, A3, custom, ...) triggers it.
        var forceA4Pages = new bool[pages.Count];
        if (forceA4ForNonA4Jobs)
        {
            var nonA4Count = 0;
            for (var index = 0; index < pages.Count; index++)
            {
                var page = pages[index];
                var widthInches = page.WidthInches;
                var heightInches = page.HeightInches;
                if (widthInches <= 0.01 || heightInches <= 0.01)
                {
                    widthInches = printOptions?.PaperWidthInches ?? widthInches;
                    heightInches = printOptions?.PaperHeightInches ?? heightInches;
                }
                forceA4Pages[index] = widthInches > 0.01 && heightInches > 0.01 &&
                                      !IsA4Dimensions(widthInches, heightInches);
                if (forceA4Pages[index])
                {
                    nonA4Count++;
                }
            }
            if (nonA4Count > 0)
            {
                AppLog.Info(
                    $"Force A4 enabled for '{printerName}': {nonA4Count} of {pages.Count} page(s) differ from A4; " +
                    "target paper will be A4 and the content will be aligned to the top edge.");
            }
            else
            {
                AppLog.Info($"Force A4 enabled for '{printerName}': all job pages are A4; paper is unchanged.");
            }
        }

        ApplyPrinterSettings(document, printerName, printOptions, forwardingLog);

        var pageIndex = 0;
        ApplyPageLayout(
            document.DefaultPageSettings, pages[0], document.PrinterSettings,
            printOptions, forceA4Pages[0], forwardingLog);

        document.QueryPageSettings += (_, args) =>
        {
            // PrintController may repeat the page loop for PrinterSettings.Copies;
            // start the rendered page list from the beginning for every copy.
            if (pageIndex >= pages.Count)
            {
                pageIndex = 0;
            }
            ApplyPageLayout(
                args.PageSettings, pages[pageIndex], document.PrinterSettings,
                printOptions, forceA4Pages[pageIndex], forwardingLog);
        };

        document.PrintPage += (_, args) =>
        {
            if (pageIndex >= pages.Count)
            {
                pageIndex = 0;
            }
            var page = pages[pageIndex];
            var graphics = args.Graphics;
            if (graphics == null)
            {
                throw new InvalidOperationException("Драйвер принтера не предоставил графический контекст.");
            }

            graphics.Clear(System.Drawing.Color.White);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.CompositingQuality = CompositingQuality.HighQuality;

            var bounds = args.PageBounds; // 1/100 inch units
            var scale = Math.Min(
                (double)bounds.Width / page.Image.Width,
                (double)bounds.Height / page.Image.Height);
            var width = (float)(page.Image.Width * scale);
            var height = (float)(page.Image.Height * scale);
            var x = bounds.Left + (bounds.Width - width) / 2f;
            // Forced non-A4 jobs are pinned to the top edge of the A4 sheet;
            // regular jobs stay centered on the page.
            var y = forceA4Pages[pageIndex]
                ? bounds.Top
                : bounds.Top + (bounds.Height - height) / 2f;
            graphics.DrawImage(page.Image, new RectangleF(x, y, width, height));

            pageIndex++;
            args.HasMorePages = pageIndex < pages.Count;
        };

        document.Print();
    }

    private static void ApplyPrinterSettings(
        PrintDocument document,
        string printerName,
        JobPrintOptions? printOptions,
        ForwardingLog log)
    {
        if (printOptions == null)
        {
            return;
        }

        ApplyDuplex(document, printerName, printOptions, log);
        ApplyCopies(document, printerName, printOptions, log);
    }

    private static void ApplyDuplex(
        PrintDocument document,
        string printerName,
        JobPrintOptions? printOptions,
        ForwardingLog log)
    {
        var requested = printOptions?.Duplex;
        if (requested == null)
        {
            return;
        }

        var settings = document.PrinterSettings;
        try
        {
            if (requested == JobDuplexMode.OneSided)
            {
                settings.Duplex = Duplex.Simplex;
                log.InfoOnce("duplex", $"Duplex forwarding to '{printerName}': OneSided -> Simplex.");
                return;
            }

            if (!settings.CanDuplex)
            {
                log.WarnOnce(
                    "duplex",
                    $"Duplex fallback for '{printerName}': requested {requested} but printer reports CanDuplex=false; " +
                    "the job will be printed one-sided.");
                try
                {
                    settings.Duplex = Duplex.Simplex;
                }
                catch
                {
                    // A printer without duplex support may reject the property; keep its defaults.
                }
                return;
            }

            var mode = requested == JobDuplexMode.TwoSidedLongEdge
                ? Duplex.Vertical
                : Duplex.Horizontal;
            settings.Duplex = mode;
            log.InfoOnce("duplex", $"Duplex forwarding to '{printerName}': {requested} -> {mode}.");
        }
        catch (Exception ex)
        {
            log.WarnOnce("duplex-error", $"Could not apply duplex mode {requested} to printer '{printerName}': {ex.Message}");
        }
    }

    private static void ApplyCopies(
        PrintDocument document,
        string printerName,
        JobPrintOptions? printOptions,
        ForwardingLog log)
    {
        var requested = printOptions?.Copies ?? 0;
        if (requested <= 1)
        {
            return;
        }

        var maxCopies = 1;
        try
        {
            maxCopies = Math.Max(1, document.PrinterSettings.MaximumCopies);
        }
        catch (Exception ex)
        {
            log.WarnOnce("copies-error", $"Could not read maximum copies for printer '{printerName}': {ex.Message}");
        }

        var effective = Math.Min(requested, maxCopies);
        if (effective <= 1)
        {
            log.WarnOnce(
                "copies",
                $"Copies fallback for '{printerName}': requested {requested}, but the printer allows max {maxCopies}; using 1.");
            return;
        }

        try
        {
            document.PrinterSettings.Copies = (short)Math.Min(effective, short.MaxValue);
            if (effective < requested)
            {
                log.WarnOnce(
                    "copies",
                    $"Copies fallback for '{printerName}': requested {requested} -> {effective} (printer allows max {maxCopies}).");
            }
            else
            {
                log.InfoOnce("copies", $"Copies forwarding to '{printerName}': {requested}.");
            }
        }
        catch (Exception ex)
        {
            log.WarnOnce("copies-error", $"Could not apply copies {requested} to printer '{printerName}': {ex.Message}");
        }
    }

    private static void ApplyPageLayout(
        PageSettings pageSettings,
        RenderedPage page,
        PrinterSettings printerSettings,
        JobPrintOptions? printOptions,
        bool forceA4,
        ForwardingLog log)
    {
        var widthInches = page.WidthInches;
        var heightInches = page.HeightInches;
        if (widthInches <= 0.01 || heightInches <= 0.01)
        {
            widthInches = printOptions?.PaperWidthInches ?? widthInches;
            heightInches = printOptions?.PaperHeightInches ?? heightInches;
        }

        pageSettings.Landscape = widthInches > heightInches + 0.01;
        pageSettings.Margins = new Margins(0, 0, 0, 0);

        ApplyOutputColor(pageSettings, printerSettings, printOptions, log);
        ApplyResolution(pageSettings, printerSettings, printOptions, log);
        ApplyPaperSource(pageSettings, printerSettings, printOptions, log);

        if (widthInches <= 0.01 || heightInches <= 0.01)
        {
            return;
        }

        if (forceA4)
        {
            var a4 = FindA4Paper(printerSettings);
            if (a4 != null)
            {
                pageSettings.PaperSize = a4;
                log.ReportForcedA4(widthInches, heightInches, a4);
                return;
            }

            var fallback = FindClosestPaper(printerSettings, widthInches, heightInches);
            if (fallback != null)
            {
                pageSettings.PaperSize = fallback;
            }
            log.WarnOnce(
                "force-a4",
                $"Paper force A4 fallback for '{log.PrinterName}': destination offers no A4 paper; " +
                (fallback != null ? $"using '{fallback.PaperName}' instead. " : "its default paper is used. ") +
                "The content is aligned to the top edge.");
            return;
        }

        var paper = FindClosestPaper(printerSettings, widthInches, heightInches);
        if (paper != null)
        {
            pageSettings.PaperSize = paper;
            log.ReportPaper(widthInches, heightInches, paper);
        }
    }

    private static void ApplyOutputColor(
        PageSettings pageSettings,
        PrinterSettings printerSettings,
        JobPrintOptions? printOptions,
        ForwardingLog log)
    {
        var requested = printOptions?.OutputColor;
        if (string.IsNullOrWhiteSpace(requested))
        {
            return;
        }

        var value = PrintSettingsCatalog.StripPrefix(requested.Trim());
        bool? color = null;
        if (value.Equals("Color", StringComparison.OrdinalIgnoreCase))
        {
            var supportsColor = false;
            try
            {
                supportsColor = printerSettings.SupportsColor;
            }
            catch (Exception ex)
            {
                log.WarnOnce("color-error", $"Could not read color support for printer '{log.PrinterName}': {ex.Message}");
            }

            color = supportsColor;
            if (supportsColor)
            {
                log.InfoOnce("color", $"Color forwarding to '{log.PrinterName}': Color.");
            }
            else
            {
                log.WarnOnce(
                    "color",
                    $"Color fallback for '{log.PrinterName}': requested Color but printer reports SupportsColor=false; " +
                    "the job will be printed in grayscale.");
            }
        }
        else if (value.Equals("Grayscale", StringComparison.OrdinalIgnoreCase) ||
                 value.Equals("Monochrome", StringComparison.OrdinalIgnoreCase))
        {
            color = false;
            log.InfoOnce("color", $"Color forwarding to '{log.PrinterName}': {value} -> grayscale.");
        }
        else
        {
            log.InfoOnce(
                "color",
                $"Color setting '{requested}' from the job is not overridden; destination default is used.");
            return;
        }

        try
        {
            pageSettings.Color = color.Value;
        }
        catch (Exception ex)
        {
            log.WarnOnce("color-apply", $"Could not apply color mode '{requested}' for printer '{log.PrinterName}': {ex.Message}");
        }
    }

    private static void ApplyResolution(
        PageSettings pageSettings,
        PrinterSettings printerSettings,
        JobPrintOptions? printOptions,
        ForwardingLog log)
    {
        if (printOptions?.ResolutionX is not > 0 || printOptions.ResolutionY is not > 0)
        {
            return;
        }

        var targetX = printOptions.ResolutionX.Value;
        var targetY = printOptions.ResolutionY.Value;
        PrinterResolution? best = null;
        var bestScore = double.MaxValue;

        try
        {
            foreach (PrinterResolution candidate in printerSettings.PrinterResolutions)
            {
                if (candidate.X <= 0 || candidate.Y <= 0)
                {
                    continue;
                }
                var score = Math.Abs(Math.Log(candidate.X / (double)targetX)) +
                            Math.Abs(Math.Log(candidate.Y / (double)targetY));
                if (score < bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }
        }
        catch (Exception ex)
        {
            log.WarnOnce("resolution-error", $"Could not read printer resolutions for '{log.PrinterName}': {ex.Message}");
        }

        if (best == null)
        {
            log.WarnOnce(
                "resolution",
                $"Resolution fallback for '{log.PrinterName}': requested {targetX}x{targetY}, " +
                "destination reports no usable resolutions; its default is used.");
            return;
        }

        if (best.X == targetX && best.Y == targetY)
        {
            log.InfoOnce("resolution", $"Resolution forwarding to '{log.PrinterName}': {targetX}x{targetY}.");
        }
        else
        {
            log.WarnOnce(
                "resolution",
                $"Resolution fallback for '{log.PrinterName}': requested {targetX}x{targetY}, " +
                $"destination offers {best.X}x{best.Y}.");
        }

        try
        {
            pageSettings.PrinterResolution = best;
        }
        catch (Exception ex)
        {
            log.WarnOnce("resolution-apply", $"Could not apply resolution {best.X}x{best.Y} for printer '{log.PrinterName}': {ex.Message}");
        }
    }

    private static void ApplyPaperSource(
        PageSettings pageSettings,
        PrinterSettings printerSettings,
        JobPrintOptions? printOptions,
        ForwardingLog log)
    {
        var requested = PrintSettingsCatalog.StripPrefix(printOptions?.InputBin?.Trim() ?? string.Empty);
        if (string.IsNullOrEmpty(requested))
        {
            return;
        }

        if (requested.Equals("AutoSelect", StringComparison.OrdinalIgnoreCase) ||
            requested.Equals("Auto", StringComparison.OrdinalIgnoreCase) ||
            requested.Equals("Automatic", StringComparison.OrdinalIgnoreCase))
        {
            log.InfoOnce(
                "inputbin",
                $"Input tray forwarding to '{log.PrinterName}': {requested} -> automatic selection by destination.");
            return;
        }

        PaperSource? match = null;
        try
        {
            foreach (PaperSource candidate in printerSettings.PaperSources)
            {
                if (PaperSourceMatches(candidate, requested))
                {
                    match = candidate;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            log.WarnOnce("inputbin-error", $"Could not read paper sources for '{log.PrinterName}': {ex.Message}");
        }

        if (match == null)
        {
            log.WarnOnce(
                "inputbin",
                $"Input tray fallback for '{log.PrinterName}': requested {requested}, " +
                "destination has no matching paper source; its default is used.");
            return;
        }

        log.InfoOnce(
            "inputbin",
            $"Input tray forwarding to '{log.PrinterName}': {requested} -> '{match.SourceName}'.");
        try
        {
            pageSettings.PaperSource = match;
        }
        catch (Exception ex)
        {
            log.WarnOnce("inputbin-apply", $"Could not apply input tray {requested} for printer '{log.PrinterName}': {ex.Message}");
        }
    }

    private static bool PaperSourceMatches(PaperSource source, string requested)
    {
        var wanted = NormalizeToken(requested);
        var actual = NormalizeToken(source.SourceName ?? string.Empty);
        if (wanted.Length > 0 && actual.Length > 0 &&
            (actual.Contains(wanted, StringComparison.Ordinal) ||
             wanted.Contains(actual, StringComparison.Ordinal)))
        {
            return true;
        }

        var kind = source.Kind;
        return requested.ToLowerInvariant() switch
        {
            "cassette" => kind is PaperSourceKind.Cassette or PaperSourceKind.AutomaticFeed,
            "manual" => kind is PaperSourceKind.Manual or PaperSourceKind.ManualFeed,
            "envelope" => kind == PaperSourceKind.Envelope,
            "tractorfeed" => kind == PaperSourceKind.TractorFeed,
            "smallformat" => kind == PaperSourceKind.SmallFormat,
            "largeformat" => kind is PaperSourceKind.LargeFormat or PaperSourceKind.LargeCapacity,
            "upper" => kind == PaperSourceKind.Upper,
            "lower" => kind == PaperSourceKind.Lower,
            "middle" => kind == PaperSourceKind.Middle,
            _ => false
        };
    }

    private static string NormalizeToken(string value) =>
        new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private const double A4ShortSideMm = 210.0;
    private const double A4LongSideMm = 297.0;

    /// <summary>True when the sheet is A4 (portrait or landscape) within a small driver tolerance.</summary>
    private static bool IsA4Dimensions(double widthInches, double heightInches)
    {
        if (widthInches <= 0.01 || heightInches <= 0.01)
        {
            return false;
        }

        var shortMm = Math.Min(widthInches, heightInches) * 25.4;
        var longMm = Math.Max(widthInches, heightInches) * 25.4;
        return Math.Abs(shortMm - A4ShortSideMm) <= 2.0 &&
               Math.Abs(longMm - A4LongSideMm) <= 3.0;
    }

    private static PaperSize? FindA4Paper(PrinterSettings printerSettings)
    {
        PaperSize? named = null;
        PaperSize? sized = null;
        try
        {
            foreach (PaperSize paper in printerSettings.PaperSizes)
            {
                if (paper.Width <= 0 || paper.Height <= 0)
                {
                    continue;
                }
                if (!IsA4Dimensions(paper.Width / 100.0, paper.Height / 100.0))
                {
                    continue;
                }

                sized ??= paper;
                var name = (paper.PaperName ?? string.Empty).Trim();
                if (name.Equals("A4", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("A4 ", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("A4(", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("A4-", StringComparison.OrdinalIgnoreCase))
                {
                    named ??= paper;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not read paper sizes: {ex.Message}");
        }

        return named ?? sized;
    }

    private static PaperSize? FindClosestPaper(PrinterSettings printerSettings, double widthInches, double heightInches)
    {
        var targetShort = Math.Min(widthInches, heightInches) * 100.0;
        var targetLong = Math.Max(widthInches, heightInches) * 100.0;
        if (targetShort <= 0 || targetLong <= 0)
        {
            return null;
        }

        PaperSize? best = null;
        var bestScore = double.MaxValue;

        try
        {
            foreach (PaperSize paper in printerSettings.PaperSizes)
            {
                if (paper.Width <= 0 || paper.Height <= 0)
                {
                    continue;
                }
                var candidateShort = Math.Min(paper.Width, paper.Height);
                var candidateLong = Math.Max(paper.Width, paper.Height);
                var score = Math.Abs(Math.Log(candidateShort / targetShort)) +
                            1.5 * Math.Abs(Math.Log(candidateLong / targetLong));
                if (score < bestScore)
                {
                    bestScore = score;
                    best = paper;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not read paper sizes: {ex.Message}");
        }

        return best;
    }

    /// <summary>Logs each forwarded option once and tracks exact matches versus fallbacks.</summary>
    private sealed class ForwardingLog
    {
        private readonly JobPrintOptions? _options;
        private readonly HashSet<string> _reported = new(StringComparer.OrdinalIgnoreCase);

        public ForwardingLog(string printerName, JobPrintOptions? options)
        {
            PrinterName = printerName;
            _options = options;
        }

        public string PrinterName { get; }

        public void InfoOnce(string key, string message)
        {
            if (_reported.Add(key))
            {
                AppLog.Info(message);
            }
        }

        public void WarnOnce(string key, string message)
        {
            if (_reported.Add(key))
            {
                AppLog.Warn(message);
            }
        }

        public void ReportPaper(double widthInches, double heightInches, PaperSize paper)
        {
            var key = $"paper:{paper.RawKind}|{paper.Width}x{paper.Height}|{paper.PaperName}";
            if (!_reported.Add(key))
            {
                return;
            }

            var targetShort = Math.Min(widthInches, heightInches) * 25.4;
            var targetLong = Math.Max(widthInches, heightInches) * 25.4;
            var paperShort = Math.Min(paper.Width, paper.Height) * 0.254;
            var paperLong = Math.Max(paper.Width, paper.Height) * 0.254;
            var requested = !string.IsNullOrWhiteSpace(_options?.PaperName)
                ? _options!.PaperName!
                : $"{targetShort:0.#} × {targetLong:0.#} мм";

            var exact = Math.Abs(paperShort - targetShort) <= Math.Max(2.0, targetShort * 0.025) &&
                        Math.Abs(paperLong - targetLong) <= Math.Max(2.0, targetLong * 0.025);
            if (exact)
            {
                AppLog.Info(
                    $"Paper forwarding to '{PrinterName}': requested {requested} -> '{paper.PaperName}' " +
                    $"({paperShort:0.#} × {paperLong:0.#} мм).");
            }
            else
            {
                AppLog.Warn(
                    $"Paper fallback for '{PrinterName}': requested {requested} ({targetShort:0.#} × {targetLong:0.#} мм), " +
                    $"destination offers '{paper.PaperName}' ({paperShort:0.#} × {paperLong:0.#} мм); the page will be scaled to fit.");
            }
        }

        public void ReportForcedA4(double widthInches, double heightInches, PaperSize paper)
        {
            var key = $"force-a4:{paper.RawKind}|{paper.Width}x{paper.Height}|{paper.PaperName}";
            if (!_reported.Add(key))
            {
                return;
            }

            var targetShort = Math.Min(widthInches, heightInches) * 25.4;
            var targetLong = Math.Max(widthInches, heightInches) * 25.4;
            var paperShort = Math.Min(paper.Width, paper.Height) * 0.254;
            var paperLong = Math.Max(paper.Width, paper.Height) * 0.254;
            var jobPaper = !string.IsNullOrWhiteSpace(_options?.PaperName)
                ? $"{_options!.PaperName} ({targetShort:0.#} × {targetLong:0.#} мм)"
                : $"{targetShort:0.#} × {targetLong:0.#} мм";
            AppLog.Info(
                $"Paper forced to A4 for '{PrinterName}': job page {jobPaper} -> '{paper.PaperName}' " +
                $"({paperShort:0.#} × {paperLong:0.#} мм); the content is scaled to fit and aligned to the top edge.");
        }
    }
}
