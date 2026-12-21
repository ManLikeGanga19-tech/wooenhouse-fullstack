namespace WoodenHousesAPI.Services;

/// <summary>
/// Rules for files the admin attaches to a composed email. Any file type is
/// allowed except archives (zip, rar, 7z, tar, gz…): they can hide anything
/// inside, get mail flagged as malware, and are a common phishing vector.
/// A renamed archive is caught by its leading bytes, not just its extension.
/// </summary>
public static class MailAttachments
{
    public const int  MaxFiles      = 10;
    public const long MaxTotalBytes = 25L * 1024 * 1024; // Gmail/Outlook won't take more; Resend's 40 MB cap is after base64

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".zipx", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".tbz", ".tbz2",
        ".xz", ".txz", ".lz", ".lzma", ".z", ".zst", ".cab", ".arj", ".lzh", ".ace",
        ".iso", ".img", ".dmg", ".jar", ".war", ".apk", ".xpi", ".sitx",
    };

    // Office / OpenDocument files are ZIP containers on the inside — those are
    // documents, not archives, so a ZIP signature is fine with these extensions.
    private static readonly HashSet<string> ZipBasedDocuments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".docm", ".dotx", ".xlsx", ".xlsm", ".xltx", ".pptx", ".pptm", ".potx",
        ".ppsx", ".odt", ".ods", ".odp", ".odg", ".epub", ".vsdx", ".pages", ".numbers", ".key",
    };

    /// <summary>Why this file can't be attached, or null when it's fine.</summary>
    public static string? Reject(string fileName, ReadOnlySpan<byte> head)
    {
        var name = FileName(fileName);
        if (string.IsNullOrWhiteSpace(name)) return "An attachment has no file name";

        var ext = Path.GetExtension(name);
        if (ArchiveExtensions.Contains(ext) || name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            return $"\"{name}\" is a compressed archive — zip and similar files can't be attached for security reasons";

        if (IsZip(head) && !ZipBasedDocuments.Contains(ext))
            return $"\"{name}\" is a zip archive in disguise — zip files can't be attached for security reasons";
        if (IsOtherArchive(head))
            return $"\"{name}\" is a compressed archive — zip and similar files can't be attached for security reasons";

        return null;
    }

    /// <summary>Just the file name — some browsers send a full Windows path.</summary>
    public static string FileName(string? clientName)
    {
        var name = clientName ?? string.Empty;
        var cut  = name.LastIndexOfAny(['/', '\\']);
        return (cut >= 0 ? name[(cut + 1)..] : name).Trim();
    }

    private static bool IsZip(ReadOnlySpan<byte> h) =>
        h.Length >= 4 && h[0] == 0x50 && h[1] == 0x4B &&
        ((h[2] == 0x03 && h[3] == 0x04) || (h[2] == 0x05 && h[3] == 0x06) || (h[2] == 0x07 && h[3] == 0x08));

    private static bool IsOtherArchive(ReadOnlySpan<byte> h) =>
        StartsWith(h, "Rar!"u8) ||
        StartsWith(h, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]) || // 7z
        StartsWith(h, [0x1F, 0x8B]) ||                          // gzip
        StartsWith(h, "BZh"u8) ||                               // bzip2
        StartsWith(h, [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]) ||  // xz
        StartsWith(h, [0x28, 0xB5, 0x2F, 0xFD]) ||              // zstd
        StartsWith(h, "MSCF"u8) ||                              // cab
        (h.Length >= 262 && h.Slice(257, 5).SequenceEqual("ustar"u8)); // tar

    private static bool StartsWith(ReadOnlySpan<byte> h, ReadOnlySpan<byte> sig) =>
        h.Length >= sig.Length && h[..sig.Length].SequenceEqual(sig);
}

/// <summary>An attachment read into memory, ready to send.</summary>
public record MailAttachment(string FileName, string ContentType, byte[] Content);
