using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;
using NeoBanking.Application.Common;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace NeoBanking.Api.Documents;

public sealed class UploadRebuildOptions
{
    /// <summary>Unix socket of the sandboxed render service (deploy/upload-rebuild). Use this on servers.</summary>
    public string Socket { get; set; } = "";
    /// <summary>Path of rebuild.sh, run directly with no sandbox. For development machines only.</summary>
    public string Command { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 45;
}

public interface IUploadRebuilder
{
    /// <summary>True when customer files are rebuilt. When false they are only checked, not rebuilt.</summary>
    bool Enabled { get; }
    Task<(IReadOnlyList<CheckedUpload> Files, ApplicationError? Error)> RebuildAsync(IReadOnlyList<CheckedUpload> files, CancellationToken cancellationToken);
}

/// <summary>
/// Replaces each customer file with a copy this server made, so that nobody who later opens it
/// (compliance staff, a banking partner, another customer) opens bytes the customer wrote.
/// The file is drawn to plain pixels by a sandboxed helper, and a new JPEG or image-only PDF is
/// written here from those pixels. Scripts, embedded files, hidden layers and malformed structures
/// do not survive, whether or not anyone has seen that attack before. Once configured it fails
/// closed: a file that cannot be rebuilt is refused, never passed on as it came.
/// </summary>
public sealed class UploadRebuilder : IUploadRebuilder
{
    public const int MaxPages = 30, ImageSide = 2000, PageSide = 1600;
    private const int MaxSourcePixels = 60_000_000, MaxOutputSide = 2048;
    private readonly UploadRebuildOptions settings;
    private readonly ILogger<UploadRebuilder> logger;
    // Each rebuild holds a page of raw pixels; two at a time keeps memory bounded.
    private readonly SemaphoreSlim slots = new(2, 2);

    public UploadRebuilder(IOptions<UploadRebuildOptions> options, ILogger<UploadRebuilder> logger)
    {
        settings = options.Value; this.logger = logger;
        if (!Enabled) logger.LogWarning("Customer files are checked but not rebuilt: UploadRebuild:Socket is not set.");
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(settings.Socket) || !string.IsNullOrWhiteSpace(settings.Command);

    public async Task<(IReadOnlyList<CheckedUpload> Files, ApplicationError? Error)> RebuildAsync(
        IReadOnlyList<CheckedUpload> files, CancellationToken cancellationToken)
    {
        if (!Enabled || files.Count == 0) return (files, null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 300)));
        var rebuilt = new List<CheckedUpload>(files.Count);
        try
        {
            await slots.WaitAsync(timeout.Token);
            try
            {
                foreach (var file in files)
                {
                    var (copy, error) = await RebuildOneAsync(file, timeout.Token);
                    if (error is not null) return ([], error);
                    rebuilt.Add(copy!);
                }
            }
            finally { slots.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Rebuilding a customer file timed out.");
            return ([], Fail("busy", "We could not process this file in time. Please try again, or upload a smaller file.", 503));
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        {
            // The helper gave up part-way or sent something other than plain pages: the file is not passed on.
            logger.LogWarning("A customer file could not be rebuilt ({ErrorType}).", e.GetType().Name);
            return ([], Fail("unreadable", "We could not read this file. Please upload a JPG or PNG photo, or a PDF without a password.", 400));
        }
        catch (Exception e) when (e is SocketException or IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogError("The file rebuild service is not reachable ({ErrorType}).", e.GetType().Name);
            return ([], Fail("unavailable", "Document upload is temporarily unavailable. Please try again later.", 503));
        }
        return (rebuilt, null);
    }

    private async Task<(CheckedUpload? File, ApplicationError? Error)> RebuildOneAsync(CheckedUpload file, CancellationToken cancellationToken)
    {
        var isPdf = file.ContentType == "application/pdf";
        byte[] source; int side;
        if (isPdf) { source = file.Bytes; side = PageSide; }
        else
        {
            // The helper reads only PDF, so an image travels inside a one-page PDF. The image bytes are
            // still decoded only by the helper.
            try { (source, side) = WrapImage(file.Bytes); }
            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
            { return (null, Unreadable(isPdf)); }
        }

        var pages = new List<byte[]>();
        (int Width, int Height) first = default;
        await foreach (var (pixels, width, height) in RenderAsync(source, side, cancellationToken))
        {
            if (pages.Count == MaxPages)
                return (null, Fail("pages", $"This document has more than {MaxPages} pages. Please split it into smaller files.", 400));
            if (pages.Count == 0) first = (width, height);
            pages.Add(JpegWriter.Encode(pixels.AsSpan(0, width * height * 3), width, height));
        }
        if (pages.Count == 0 || !isPdf && pages.Count != 1) return (null, Unreadable(isPdf));

        var name = Path.GetFileNameWithoutExtension(file.FileName);
        if (!isPdf) return (new CheckedUpload(pages[0], "image/jpeg", name + ".jpg"), null);
        var document = BuildPdf(pages);
        if (document.Length > UploadGate.MaxBytes)
            return (null, Fail("size", "This document is too large once processed. Please split it into smaller files.", 413));
        return (new CheckedUpload(document, "application/pdf", name + ".pdf"), null);
    }

    private static (byte[] Pdf, int Side) WrapImage(byte[] image)
    {
        if (UploadGate.Detect(image) == "image/jpeg") return WrapJpeg(image);
        using var document = new PdfDocument();
        using var picture = XImage.FromStream(new MemoryStream(image, writable: false));
        int width = picture.PixelWidth, height = picture.PixelHeight;
        if (width < 1 || height < 1 || (long)width * height > MaxSourcePixels) throw new InvalidDataException("Image size is out of range.");
        // A PDF page may be at most 14,400 units a side.
        var unit = Math.Min(1d, 14000d / Math.Max(width, height));
        var page = document.AddPage();
        page.Width = XUnit.FromPoint(width * unit); page.Height = XUnit.FromPoint(height * unit);
        using (var canvas = XGraphics.FromPdfPage(page)) canvas.DrawImage(picture, 0, 0, width * unit, height * unit);
        using var output = new MemoryStream();
        document.Save(output, closeStream: false);
        return (output.ToArray(), Math.Clamp(Math.Max(width, height), 16, ImageSide));
    }

    /// <summary>
    /// A JPEG goes into the page as it is, so only its size, colour model and the camera's rotation
    /// note are read here. Phone photos rely on that note; without it they would come out sideways.
    /// </summary>
    private static (byte[] Pdf, int Side) WrapJpeg(byte[] jpeg)
    {
        int width = 0, height = 0, channels = 0, rotate = 0;
        for (var at = 2; width == 0;)
        {
            if (at + 4 > jpeg.Length || jpeg[at] != 0xff) throw new InvalidDataException("Not a readable JPEG.");
            var marker = jpeg[at + 1];
            if (marker == 0xff) { at++; continue; }
            if (marker is 0x01 or >= 0xd0 and <= 0xd7) { at += 2; continue; }
            var length = jpeg[at + 2] << 8 | jpeg[at + 3];
            if (length < 2 || at + 2 + length > jpeg.Length) throw new InvalidDataException("Not a readable JPEG.");
            var body = jpeg.AsSpan(at + 4, length - 2);
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (body.Length < 6 || body[0] != 8) throw new InvalidDataException("Unsupported JPEG.");
                (height, width, channels) = (body[1] << 8 | body[2], body[3] << 8 | body[4], body[5]);
            }
            // Other frame types (lossless, arithmetic) and image data before any frame are not accepted.
            else if (marker is >= 0xc3 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc) || marker is 0xda or 0xd9) throw new InvalidDataException("Unsupported JPEG.");
            else if (marker == 0xe1 && rotate == 0) rotate = ExifRotation(body);
            at += 2 + length;
        }
        if (height < 1 || channels is not (1 or 3) || (long)width * height > MaxSourcePixels) throw new InvalidDataException("Unsupported JPEG.");

        var unit = Math.Min(1d, 14000d / Math.Max(width, height));
        var size = FormattableString.Invariant($"{width * unit:0.###} {height * unit:0.###}");
        var draw = FormattableString.Invariant($"q {width * unit:0.###} 0 0 {height * unit:0.###} 0 0 cm /Im Do Q");
        var output = new MemoryStream(jpeg.Length + 1024);
        var offsets = new List<long>();
        void Text(string value) => output.Write(Encoding.ASCII.GetBytes(value));
        void Begin() { offsets.Add(output.Position); Text($"{offsets.Count} 0 obj\n"); }
        Text("%PDF-1.4\n");
        Begin(); Text("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Begin(); Text("<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        Begin(); Text($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {size}] /Rotate {rotate} /Resources << /XObject << /Im 5 0 R >> >> /Contents 4 0 R >>\nendobj\n");
        Begin(); Text($"<< /Length {draw.Length} >>\nstream\n{draw}\nendstream\nendobj\n");
        Begin(); Text($"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /BitsPerComponent 8 /ColorSpace /{(channels == 1 ? "DeviceGray" : "DeviceRGB")} /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n");
        output.Write(jpeg); Text("\nendstream\nendobj\n");
        var table = output.Position;
        Text("xref\n0 6\n0000000000 65535 f \n");
        foreach (var offset in offsets) Text($"{offset:D10} 00000 n \n");
        Text($"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        return (output.ToArray(), Math.Clamp(Math.Max(width, height), 16, ImageSide));
    }

    /// <summary>Degrees clockwise the picture must be turned to stand upright, from the camera's orientation note (0 when absent).</summary>
    private static int ExifRotation(ReadOnlySpan<byte> segment)
    {
        if (segment.Length < 14 || !segment[..6].SequenceEqual("Exif\0\0"u8)) return 0;
        var data = segment[6..];
        bool little;
        if (data[..2].SequenceEqual("II"u8)) little = true; else if (data[..2].SequenceEqual("MM"u8)) little = false; else return 0;
        int Short(ReadOnlySpan<byte> d, int at) => at + 2 > d.Length ? -1 : little ? d[at] | d[at + 1] << 8 : d[at] << 8 | d[at + 1];
        long Long(ReadOnlySpan<byte> d, int at) => at + 4 > d.Length ? -1 : little
            ? (uint)(d[at] | d[at + 1] << 8 | d[at + 2] << 16 | d[at + 3] << 24) : (uint)(d[at] << 24 | d[at + 1] << 16 | d[at + 2] << 8 | d[at + 3]);
        var directory = Long(data, 4);
        if (Short(data, 2) != 42 || directory < 8 || directory > data.Length - 2) return 0;
        var entries = Short(data, (int)directory);
        for (var i = 0; i < entries && i < 64; i++)
        {
            var entry = (int)directory + 2 + i * 12;
            if (entry + 12 > data.Length) return 0;
            if (Short(data, entry) == 0x0112)
                return Short(data, entry + 8) switch { 3 or 4 => 180, 5 or 6 => 90, 7 or 8 => 270, _ => 0 };
        }
        return 0;
    }

    private static byte[] BuildPdf(List<byte[]> pages)
    {
        using var document = new PdfDocument();
        foreach (var jpeg in pages)
        {
            using var picture = XImage.FromStream(new MemoryStream(jpeg, writable: false));
            // 1,600 pixels on the long side come out close to A4.
            double width = picture.PixelWidth * 842d / PageSide, height = picture.PixelHeight * 842d / PageSide;
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(width); page.Height = XUnit.FromPoint(height);
            using var canvas = XGraphics.FromPdfPage(page);
            canvas.DrawImage(picture, 0, 0, width, height);
        }
        using var output = new MemoryStream();
        document.Save(output, closeStream: false);
        return output.ToArray();
    }

    /// <summary>Sends one PDF to the helper and yields each page as raw RGB. The buffer is reused between pages.</summary>
    private async IAsyncEnumerable<(byte[] Pixels, int Width, int Height)> RenderAsync(byte[] pdf, int side,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var header = Encoding.ASCII.GetBytes(side.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
        await using var link = string.IsNullOrWhiteSpace(settings.Socket)
            ? await HelperLink.StartProcessAsync(settings.Command, header, pdf, cancellationToken)
            : await HelperLink.ConnectAsync(settings.Socket, header, pdf, cancellationToken);
        byte[] pixels = [];
        while (await ReadPageHeaderAsync(link.Output, cancellationToken) is var (width, height))
        {
            var length = width * height * 3;
            if (pixels.Length < length) pixels = new byte[length];
            await link.Output.ReadExactlyAsync(pixels.AsMemory(0, length), cancellationToken);
            yield return (pixels, width, height);
        }
    }

    /// <summary>
    /// Reads "P6 width height 255" and the single byte after it. Null at a clean end of the stream.
    /// The helper is not trusted either: anything but this exact shape, within the size asked for, is an error.
    /// </summary>
    private static async Task<(int Width, int Height)?> ReadPageHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var one = new byte[1];
        var fields = new List<string>(4);
        var current = new StringBuilder(8);
        for (var read = 0; fields.Count < 4; read++)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0)
            {
                if (read == 0) return null;
                throw new InvalidDataException("The helper stopped inside a page.");
            }
            var c = (char)one[0];
            if (c is ' ' or '\n' or '\r' or '\t')
            {
                if (current.Length > 0) { fields.Add(current.ToString()); current.Clear(); }
            }
            else if (current.Length < 6 && (char.IsAsciiDigit(c) || fields.Count == 0 && c is 'P')) current.Append(c);
            else throw new InvalidDataException("Unexpected data from the helper.");
            if (read > 40) throw new InvalidDataException("Unexpected data from the helper.");
        }
        if (fields[0] != "P6" || fields[3] != "255" || !int.TryParse(fields[1], out var width) || !int.TryParse(fields[2], out var height) ||
            width is < 1 or > MaxOutputSide || height is < 1 or > MaxOutputSide)
            throw new InvalidDataException("Unexpected page size from the helper.");
        return (width, height);
    }

    private static ApplicationError Unreadable(bool isPdf) => Fail("unreadable", isPdf
        ? "We could not read this PDF. If it is password-protected, remove the password, or upload a photo or scan of the document."
        : "We could not read this image. Please upload a JPG or PNG photo of the document.", 400);

    private static ApplicationError Fail(string code, string message, int status) => new("upload." + code, message, status);

    /// <summary>One conversation with the helper: the request is written, then its output is read to the end.</summary>
    private sealed class HelperLink : IAsyncDisposable
    {
        private Socket? socket; private Process? process; private Task? writing;
        public Stream Output { get; private set; } = Stream.Null;

        public static async Task<HelperLink> ConnectAsync(string path, byte[] header, byte[] body, CancellationToken cancellationToken)
        {
            var link = new HelperLink { socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) };
            try
            {
                await link.socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken);
                link.Output = new NetworkStream(link.socket, ownsSocket: false);
                // Written while the caller reads, so neither side waits on a full buffer.
                link.writing = Task.Run(async () =>
                {
                    await link.socket.SendAsync(header, cancellationToken);
                    await link.socket.SendAsync(body, cancellationToken);
                    link.socket.Shutdown(SocketShutdown.Send);
                }, cancellationToken);
                return link;
            }
            catch { await link.DisposeAsync(); throw; }
        }

        public static Task<HelperLink> StartProcessAsync(string script, byte[] header, byte[] body, CancellationToken cancellationToken)
        {
            var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(script);
            // The helper gets none of this process's settings or secrets.
            start.Environment.Clear();
            var link = new HelperLink { process = Process.Start(start) ?? throw new InvalidOperationException("The helper did not start.") };
            link.process.ErrorDataReceived += (_, _) => { };
            link.process.BeginErrorReadLine();
            link.Output = link.process.StandardOutput.BaseStream;
            link.writing = Task.Run(async () =>
            {
                var input = link.process.StandardInput.BaseStream;
                await input.WriteAsync(header, cancellationToken);
                await input.WriteAsync(body, cancellationToken);
                link.process.StandardInput.Close();
            }, cancellationToken);
            return Task.FromResult(link);
        }

        public async ValueTask DisposeAsync()
        {
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                process.Dispose();
            }
            socket?.Dispose();
            // The helper may close before taking all of the input; that is reported by the missing output, not here.
            if (writing is not null) try { await writing; } catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or InvalidOperationException) { }
            await Output.DisposeAsync();
        }
    }
}
