using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using NeoBanking.Application.Common;

namespace NeoBanking.Api.Documents;

/// <summary>A customer file that passed <see cref="UploadGate"/>: its type comes from its bytes and its name is safe to pass on.</summary>
public sealed record CheckedUpload(byte[] Bytes, string ContentType, string FileName)
{
    public ByteArrayContent ToContent()
    {
        var content = new ByteArrayContent(Bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(ContentType);
        return content;
    }
}

/// <summary>
/// The one check every customer file passes before this API hands it to anyone else (the platform,
/// a banking partner, compliance staff). The app only offers PDF, JPEG and PNG up to 10 MB, but a
/// caller can skip the app, so the same rule is enforced here on the bytes themselves: the declared
/// type and the file name are never trusted, and PDFs that can run or carry something are refused.
/// This check alone is not a virus scan; <see cref="UploadRebuilder"/> is what makes a passed file safe to open.
/// </summary>
public static partial class UploadGate
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public const int MaxFiles = 10;

    public static async Task<(IReadOnlyList<CheckedUpload> Files, ApplicationError? Error)> CheckAsync(
        IEnumerable<IFormFile?> files, CancellationToken cancellationToken)
    {
        var passed = new List<CheckedUpload>();
        foreach (var file in files)
        {
            if (file is null) continue;
            if (passed.Count == MaxFiles) return ([], Fail("count", $"Upload at most {MaxFiles} files at a time.", 400));
            if (file.Length <= 0) return ([], Fail("empty", "The file is empty. Please choose it again.", 400));
            if (file.Length > MaxBytes) return ([], Fail("size", "Choose a file smaller than 10 MB.", 413));

            using var buffer = new MemoryStream();
            await using (var source = file.OpenReadStream())
            {
                // The declared length is the caller's claim; stop at the limit whatever it says.
                var chunk = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(chunk, cancellationToken)) > 0)
                {
                    if (buffer.Length + read > MaxBytes) return ([], Fail("size", "Choose a file smaller than 10 MB.", 413));
                    buffer.Write(chunk, 0, read);
                }
            }
            var bytes = buffer.ToArray();
            var type = Detect(bytes);
            if (type is null) return ([], Fail("type", "Choose a PDF, JPG or PNG file.", 400));
            if (type == "application/pdf" && HasActiveContent(bytes))
                return ([], Fail("active_content",
                    "This PDF contains scripts or embedded files, which we cannot accept. Upload a photo or scan of the document, or print it to a new PDF.", 400));
            passed.Add(new CheckedUpload(bytes, type, SafeName(file.FileName, type)));
        }
        return (passed, null);
    }

    /// <summary>Checks the files, then replaces each with a copy this server made (see <see cref="UploadRebuilder"/>).</summary>
    public static async Task<(IReadOnlyList<CheckedUpload> Files, ApplicationError? Error)> CheckAsync(
        IEnumerable<IFormFile?> files, IUploadRebuilder rebuilder, CancellationToken cancellationToken)
    {
        var (passed, error) = await CheckAsync(files, cancellationToken);
        return error is not null ? ([], error) : await rebuilder.RebuildAsync(passed, cancellationToken);
    }

    /// <summary>
    /// Checks an image sent as base64 text and returns the base64 of the rebuilt copy to pass on
    /// (the value unchanged when rebuilding is not configured).
    /// </summary>
    public static async Task<(string? Value, ApplicationError? Error)> CheckBase64ImageAsync(
        string value, IUploadRebuilder rebuilder, CancellationToken cancellationToken)
    {
        var error = CheckBase64Image(value, out var bytes);
        if (error is not null) return (null, error);
        if (!rebuilder.Enabled) return (value, null);
        var (files, rebuildError) = await rebuilder.RebuildAsync([new CheckedUpload(bytes, Detect(bytes)!, "image")], cancellationToken);
        return rebuildError is not null ? (null, rebuildError) : (Convert.ToBase64String(files[0].Bytes), null);
    }

    public static ApplicationError? CheckBase64Image(string value) => CheckBase64Image(value, out _);

    /// <summary>
    /// Checks an image sent as base64 text (optionally a data: URI) instead of a file part. Null when it is a JPEG or PNG within the size limit.
    /// </summary>
    public static ApplicationError? CheckBase64Image(string value, out byte[] image)
    {
        image = [];
        var text = value.Trim();
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = text.IndexOf(',');
            if (comma < 0 || !text[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                return Fail("type", "Choose a JPG or PNG image.", 400);
            text = text[(comma + 1)..];
        }
        if (text.Length > MaxBytes / 3 * 4 + 4) return Fail("size", "Choose a file smaller than 10 MB.", 413);
        var bytes = new byte[text.Length / 4 * 3 + 3];
        if (!Convert.TryFromBase64String(text, bytes, out var written) || written == 0)
            return Fail("type", "Choose a JPG or PNG image.", 400);
        if (Detect(bytes.AsSpan(0, written)) is not ("image/jpeg" or "image/png")) return Fail("type", "Choose a JPG or PNG image.", 400);
        image = bytes[..written];
        return null;
    }

    /// <summary>The type the bytes actually are, or null when they are not a PDF, JPEG or PNG.</summary>
    public static string? Detect(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff ? "image/jpeg" :
        bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }) ? "image/png" :
        bytes.StartsWith("%PDF-"u8) ? "application/pdf" : null;

    /// <summary>
    /// True when a PDF declares JavaScript, a launch action or an embedded file: the ways a PDF does
    /// something to whoever opens it. Names hidden inside compressed object streams are not seen.
    /// </summary>
    public static bool HasActiveContent(byte[] pdf)
    {
        // PDF names may spell any character as #xx, so "/J#61vaScript" is "/JavaScript".
        var text = HexEscape().Replace(Encoding.Latin1.GetString(pdf), match => ((char)Convert.ToByte(match.Groups[1].Value, 16)).ToString());
        return ActiveName().IsMatch(text);
    }

    /// <summary>A name with no path, no control or shell-significant characters, and the extension of the real type.</summary>
    public static string SafeName(string? original, string contentType)
    {
        var name = Path.GetFileNameWithoutExtension((original ?? string.Empty).Replace('\\', '/'));
        var cleaned = new string(name.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_').Take(100).ToArray()).Trim();
        var extension = contentType switch { "image/jpeg" => ".jpg", "image/png" => ".png", _ => ".pdf" };
        return (cleaned.Length == 0 ? "document" : cleaned) + extension;
    }

    private static ApplicationError Fail(string code, string message, int status) => new("upload." + code, message, status);

    [GeneratedRegex("#([0-9A-Fa-f]{2})")]
    private static partial Regex HexEscape();

    // A name ends at whitespace or a PDF delimiter, so "/JS" does not match "/JSON" or "/JScript".
    [GeneratedRegex(@"/(JavaScript|JS|Launch|EmbeddedFile|EmbeddedFiles)(?![A-Za-z0-9])")]
    private static partial Regex ActiveName();
}
