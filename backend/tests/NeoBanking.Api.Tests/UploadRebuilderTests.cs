using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NeoBanking.Api.Documents;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace NeoBanking.Api.Tests;

/// <summary>These run the real render helper, so they need poppler's pdftoppm on the machine.</summary>
public sealed class RendererFactAttribute : FactAttribute
{
    public RendererFactAttribute()
    {
        if (!UploadRebuilderTests.RendererInstalled) Skip = "Install poppler (pdftoppm) to run the file rebuild tests.";
    }
}

public sealed class UploadRebuilderTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Marker = "EVIL-PAYLOAD-7f3a";

    public static bool RendererInstalled { get; } =
        new[] { "/usr/bin", "/usr/local/bin", "/opt/homebrew/bin" }.Any(folder => File.Exists(Path.Combine(folder, "pdftoppm")));

    private static string Script
    {
        get
        {
            for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            {
                var path = Path.Combine(folder.FullName, "deploy", "upload-rebuild", "rebuild.sh");
                if (File.Exists(path)) return path;
            }
            throw new FileNotFoundException("deploy/upload-rebuild/rebuild.sh");
        }
    }

    internal static UploadRebuilder Rebuilder(string? command = null, string socket = "") => new(
        Options.Create(new UploadRebuildOptions { Command = command ?? Script, Socket = socket, TimeoutSeconds = 60 }), NullLogger<UploadRebuilder>.Instance);

    private static async Task<CheckedUpload> RebuildAsync(byte[] bytes, string type, string name)
    {
        var (files, error) = await Rebuilder().RebuildAsync([new CheckedUpload(bytes, type, name)], Ct);
        Assert.Null(error);
        return Assert.Single(files);
    }

    [RendererFact]
    public async Task TheJpegWriterProducesAPictureAnIndependentReaderSeesAsTheSamePicture()
    {
        const int width = 203, height = 131; // Not multiples of eight, so edge blocks are covered.
        var pixels = Picture(width, height);
        var jpeg = JpegWriter.Encode(pixels, width, height, 90);
        Assert.Equal("image/jpeg", UploadGate.Detect(jpeg));

        var seen = await RenderAsync(WrapInPdf(jpeg), Math.Max(width, height));
        var page = Assert.Single(seen);
        Assert.Equal((width, height), (page.Width, page.Height));
        double difference = 0;
        for (var i = 0; i < pixels.Length; i++) difference += Math.Abs(pixels[i] - page.Pixels[i]);
        Assert.True(difference / pixels.Length < 3, $"Mean difference per channel was {difference / pixels.Length:F2}.");
    }

    [RendererFact]
    public async Task AnImageComesBackAsANewJpegThatCarriesNothingButThePicture()
    {
        // A real picture with a payload in a comment segment and more appended after the end marker.
        var original = JpegWriter.Encode(Picture(320, 200), 320, 200);
        var comment = Encoding.ASCII.GetBytes($"<script>{Marker}</script>");
        var hostile = original[..2].Concat(new byte[] { 0xff, 0xfe, (byte)((comment.Length + 2) >> 8), (byte)(comment.Length + 2) })
            .Concat(comment).Concat(original[2..]).Concat(Encoding.ASCII.GetBytes($"PK\u0003\u0004{Marker}")).ToArray();
        Assert.Contains(Marker, Encoding.Latin1.GetString(hostile));

        var copy = await RebuildAsync(hostile, "image/jpeg", "passport.jpg");

        Assert.Equal("image/jpeg", copy.ContentType);
        Assert.Equal("passport.jpg", copy.FileName);
        Assert.Equal("image/jpeg", UploadGate.Detect(copy.Bytes));
        Assert.Equal(new byte[] { 0xff, 0xd9 }, copy.Bytes[^2..]);
        Assert.DoesNotContain(Marker, Encoding.Latin1.GetString(copy.Bytes));
    }

    [RendererFact]
    public async Task APhonePhotoKeepsItsRotation()
    {
        // 320 wide, 200 high, with a camera note saying "turn a quarter clockwise": the copy must be 200 wide, 320 high.
        var original = JpegWriter.Encode(Picture(320, 200), 320, 200);
        byte[] exif = [0xff, 0xe1, 0, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8,
            0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0];
        var copy = await RebuildAsync(original[..2].Concat(exif).Concat(original[2..]).ToArray(), "image/jpeg", "id.jpg");
        Assert.Equal((200, 320), JpegSize(copy.Bytes));
        Assert.Equal((320, 200), JpegSize((await RebuildAsync(original, "image/jpeg", "id.jpg")).Bytes));
    }

    // Our own writer puts the frame header at a fixed place: after the 20-byte start and two 69-byte tables.
    private static (int Width, int Height) JpegSize(byte[] jpeg)
    {
        var at = 20 + 69 + 69;
        Assert.Equal(new byte[] { 0xff, 0xc0 }, jpeg[at..(at + 2)]);
        return (jpeg[at + 7] << 8 | jpeg[at + 8], jpeg[at + 5] << 8 | jpeg[at + 6]);
    }

    [RendererFact]
    public async Task APngBecomesAJpeg()
    {
        var copy = await RebuildAsync(Png(64, 48, Marker), "image/png", "bill.png");
        Assert.Equal(("image/jpeg", "bill.jpg"), (copy.ContentType, copy.FileName));
        Assert.Equal("image/jpeg", UploadGate.Detect(copy.Bytes));
        Assert.DoesNotContain(Marker, Encoding.Latin1.GetString(copy.Bytes));
    }

    [RendererFact]
    public async Task APdfComesBackAsPicturesOfItsPagesWithoutScriptsActionsOrAttachments()
    {
        var hostile = Pdf(pages: 2, extra: $"/OpenAction << /S /JavaScript /JS (app.alert('{Marker}')) >> /Names << /EmbeddedFiles << /Names [({Marker}.exe) 9 0 R] >> >>");
        Assert.True(UploadGate.HasActiveContent(hostile));

        var copy = await RebuildAsync(hostile, "application/pdf", "statement.pdf");

        Assert.Equal(("application/pdf", "statement.pdf"), (copy.ContentType, copy.FileName));
        var text = Encoding.Latin1.GetString(copy.Bytes);
        Assert.StartsWith("%PDF-", text);
        Assert.False(UploadGate.HasActiveContent(copy.Bytes));
        foreach (var name in new[] { Marker, "/OpenAction", "/AA", "/URI", "/SubmitForm", "/GoToR", "/RichMedia", "/XFA", "/AcroForm" })
            Assert.DoesNotContain(name, text);
        using var reread = PdfReader.Open(new MemoryStream(copy.Bytes), PdfDocumentOpenMode.Import);
        Assert.Equal(2, reread.PageCount);
    }

    [RendererFact]
    public async Task ADocumentLongerThanTheLimitIsRefusedNotCutShort()
    {
        var (files, error) = await Rebuilder().RebuildAsync([new CheckedUpload(Pdf(UploadRebuilder.MaxPages + 1), "application/pdf", "long.pdf")], Ct);
        Assert.Empty(files);
        Assert.Equal("upload.pages", error!.Code);
        Assert.Equal(UploadRebuilder.MaxPages, PdfReader.Open(new MemoryStream((await RebuildAsync(Pdf(UploadRebuilder.MaxPages), "application/pdf", "ok.pdf")).Bytes), PdfDocumentOpenMode.Import).PageCount);
    }

    [RendererFact]
    public async Task AFileTheHelperCannotDrawIsRefused()
    {
        foreach (var (bytes, type) in new[]
        {
            (Encoding.ASCII.GetBytes("%PDF-1.7\nnot really a document"), "application/pdf"),
            (new byte[] { 0xff, 0xd8, 0xff, 0xe0, 1, 2, 3 }, "image/jpeg"),
            (new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2 }, "image/png"),
        })
        {
            var (files, error) = await Rebuilder().RebuildAsync([new CheckedUpload(bytes, type, "x")], Ct);
            Assert.Empty(files);
            Assert.Equal("upload.unreadable", error!.Code);
        }
    }

    [RendererFact]
    public async Task OneBadFileRefusesTheWholeUpload()
    {
        var good = JpegWriter.Encode(Picture(40, 40), 40, 40);
        var (files, error) = await Rebuilder().RebuildAsync([new CheckedUpload(good, "image/jpeg", "a.jpg"),
            new CheckedUpload(Encoding.ASCII.GetBytes("%PDF-1.7\nbroken"), "application/pdf", "b.pdf")], Ct);
        Assert.Empty(files);
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("printf 'P6 60000 60000 255\\n'")]      // far larger than was asked for
    [InlineData("printf 'P6 4 4 255\\nabc'")]            // stops inside a page
    [InlineData("printf '<html>not pixels</html>'")]
    [InlineData("printf 'P3 1 1 255\\n1 2 3'")]
    public async Task TheHelperItselfIsNotTrusted(string misbehaviour)
    {
        var script = Path.Combine(Path.GetTempPath(), $"helper-{Guid.NewGuid():N}.sh");
        await File.WriteAllTextAsync(script, "cat > /dev/null\n" + misbehaviour + "\n", Ct);
        try
        {
            var (files, error) = await Rebuilder(script).RebuildAsync([new CheckedUpload(Pdf(1), "application/pdf", "a.pdf")], Ct);
            Assert.Empty(files);
            Assert.Equal("upload.unreadable", error!.Code);
        }
        finally { File.Delete(script); }
    }

    [RendererFact]
    public async Task TheSocketPathWorksTheWayTheServerRunsIt()
    {
        // Stands in for systemd: each connection becomes the helper's input and output.
        var path = $"/tmp/rb-{Guid.NewGuid():N}"[..20] + ".sock"; // Socket paths must stay short.
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path)); listener.Listen(2);
        var serving = Task.Run(async () =>
        {
            using var connection = await listener.AcceptAsync(Ct);
            await using var stream = new System.Net.Sockets.NetworkStream(connection);
            var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add(Script);
            using var helper = Process.Start(start)!;
            var feeding = Task.Run(async () => { await stream.CopyToAsync(helper.StandardInput.BaseStream, Ct); helper.StandardInput.Close(); }, Ct);
            await helper.StandardOutput.BaseStream.CopyToAsync(stream, Ct);
            await feeding;
        }, Ct);
        try
        {
            var (files, error) = await Rebuilder(command: "", socket: path).RebuildAsync([new CheckedUpload(Pdf(3), "application/pdf", "a.pdf")], Ct);
            Assert.Null(error);
            Assert.Equal(3, PdfReader.Open(new MemoryStream(Assert.Single(files).Bytes), PdfDocumentOpenMode.Import).PageCount);
            await serving;
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task WhenTheRenderServiceIsDownUploadsAreRefusedNotPassedThrough()
    {
        var rebuilder = Rebuilder(command: "", socket: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.sock"));
        Assert.True(rebuilder.Enabled);
        var (files, error) = await rebuilder.RebuildAsync([new CheckedUpload(Pdf(1), "application/pdf", "a.pdf")], Ct);
        Assert.Empty(files);
        Assert.Equal(("upload.unavailable", 503), (error!.Code, error.StatusCode));
    }

    [Fact]
    public async Task WithNothingConfiguredFilesPassUnchanged()
    {
        var rebuilder = Rebuilder(command: "");
        Assert.False(rebuilder.Enabled);
        var file = new CheckedUpload(Pdf(1), "application/pdf", "a.pdf");
        var (files, error) = await rebuilder.RebuildAsync([file], Ct);
        Assert.Null(error);
        Assert.Same(file, Assert.Single(files));
    }

    [RendererFact]
    public async Task ABase64ImageIsRebuiltToo()
    {
        var hostile = JpegWriter.Encode(Picture(64, 64), 64, 64).Concat(Encoding.ASCII.GetBytes(Marker)).ToArray();
        var (value, error) = await UploadGate.CheckBase64ImageAsync("data:image/jpeg;base64," + Convert.ToBase64String(hostile), Rebuilder(), Ct);
        Assert.Null(error);
        var copy = Convert.FromBase64String(value!);
        Assert.Equal("image/jpeg", UploadGate.Detect(copy));
        Assert.DoesNotContain(Marker, Encoding.Latin1.GetString(copy));
    }

    // A smooth colour gradient with a few hard-edged blocks.
    private static byte[] Picture(int width, int height)
    {
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var at = (y * width + x) * 3;
            var block = x / 40 % 2 == 0 && y / 40 % 2 == 1;
            pixels[at] = (byte)(block ? 30 : 255 * x / width);
            pixels[at + 1] = (byte)(block ? 60 : 255 * y / height);
            pixels[at + 2] = (byte)(block ? 200 : 128);
        }
        return pixels;
    }

    private static byte[] WrapInPdf(byte[] image)
    {
        using var document = new PdfDocument();
        using var picture = XImage.FromStream(new MemoryStream(image));
        var page = document.AddPage();
        page.Width = XUnit.FromPoint(picture.PixelWidth); page.Height = XUnit.FromPoint(picture.PixelHeight);
        using (var canvas = XGraphics.FromPdfPage(page)) canvas.DrawImage(picture, 0, 0, picture.PixelWidth, picture.PixelHeight);
        using var output = new MemoryStream();
        document.Save(output, false);
        return output.ToArray();
    }

    private static async Task<List<(byte[] Pixels, int Width, int Height)>> RenderAsync(byte[] pdf, int side)
    {
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(Script);
        using var process = Process.Start(start)!;
        var writing = Task.Run(async () =>
        {
            await process.StandardInput.BaseStream.WriteAsync(Encoding.ASCII.GetBytes(side + "\n").Concat(pdf).ToArray(), Ct);
            process.StandardInput.Close();
        }, Ct);
        using var output = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(output, Ct);
        await writing; await process.WaitForExitAsync(Ct);
        var data = output.ToArray(); var pages = new List<(byte[], int, int)>();
        for (var at = 0; at < data.Length;)
        {
            var fields = new string[4];
            for (var field = 0; field < 4; field++)
            {
                var from = at;
                while (!char.IsWhiteSpace((char)data[at])) at++;
                fields[field] = Encoding.ASCII.GetString(data, from, at - from);
                at++;
            }
            Assert.Equal(("P6", "255"), (fields[0], fields[3]));
            int width = int.Parse(fields[1]), height = int.Parse(fields[2]);
            pages.Add((data[at..(at + width * height * 3)], width, height));
            at += width * height * 3;
        }
        return pages;
    }

    private static byte[] Pdf(int pages, string extra = "")
    {
        var objects = new List<string>
        {
            $"<< /Type /Catalog /Pages 2 0 R {extra} >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, pages).Select(i => $"{5 + i} 0 R"))}] /Count {pages} >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            "<< /Length 44 >>\nstream\nBT /F1 24 Tf 40 100 Td (Statement page) Tj ET\nendstream",
        };
        for (var i = 0; i < pages; i++)
            objects.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Contents 4 0 R /Resources << /Font << /F1 3 0 R >> >> >>");
        var text = new StringBuilder("%PDF-1.4\n"); var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++) { offsets.Add(text.Length); text.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n"); }
        var table = text.Length;
        text.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) text.Append($"{offset:D10} 00000 n \n");
        text.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(text.ToString());
    }

    private static byte[] Png(int width, int height, string comment)
    {
        var raw = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (var x = 0; x < width; x++) raw.Write([(byte)(x * 4), (byte)(y * 5), 90]);
        }
        var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(raw.ToArray());
        var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
        Chunk(png, "IHDR", [(byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height, 8, 2, 0, 0, 0]);
        Chunk(png, "tEXt", Encoding.ASCII.GetBytes("Comment\0" + comment));
        Chunk(png, "IDAT", packed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream png, string kind, byte[] data)
    {
        var body = Encoding.ASCII.GetBytes(kind).Concat(data).ToArray();
        var crc = 0xffffffffu;
        foreach (var value in body)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xedb88320u : crc >> 1;
        }
        crc ^= 0xffffffffu;
        png.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        png.Write(body);
        png.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }
}
