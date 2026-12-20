using System.Text;
using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Queue.Dispatch;

/// <summary>
/// Builds the deterministic file name that a dispatch attempt persists and uploads: the
/// caller-supplied name, sanitized and length-bounded. No attempt-scoped prefix is added, so a
/// retry or re-dispatch of the same file reuses the same backend name and relies on the
/// backend's native same-name replacement (Moonraker and OctoPrint overwrite silently;
/// PrusaLink uploads send <c>Overwrite: ?1</c>). Because the name is therefore not unique per
/// attempt, queue reconciliation never credits an uncertain attempt on a file-name match alone.
/// PrusaLink names are additionally constrained to the firmware's path and URL buffers.
/// </summary>
internal static class BackendFileNameBuilder
{
    internal const int DefaultMaxLength = 240;

    /// <summary>
    /// Prusa-Firmware-Buddy copies the URL-decoded <c>/usb/&lt;name&gt;</c> PUT path into a
    /// <c>max_sfn_path_length + 1</c> (104 byte) buffer and answers HTTP 414 when it does not
    /// fit (lib/WUI/link_content/prusa_link_api_v1.cpp, include/buddy/filename_defs.hpp).
    /// That allows 98 UTF-8 bytes for the name; keep a small margin below it.
    /// </summary>
    internal const int PrusaLinkMaxNameUtf8Bytes = 96;

    /// <summary>
    /// The firmware's raw request-target buffer is <c>MAX_URL_LEN</c> = 168 bytes
    /// (src/common/http/types.h, lib/WUI/nhttp/req_parser.cpp). Keep the percent-encoded
    /// upload target below it with margin.
    /// </summary>
    internal const int PrusaLinkMaxEncodedRequestTargetLength = 160;

    /// <summary>
    /// Buddy firmware exposes USB storage as <c>/usb</c>. A longer storage root such as
    /// <c>/local</c> still fits (103-byte decoded path, 162-byte encoded target), but with
    /// less headroom.
    /// </summary>
    internal const string PrusaLinkUploadPathPrefix = "/api/v1/files/usb/";

    // FAT long-file-name reserved characters plus URL delimiters that System.Uri would not
    // escape ('?', '#') or would treat as an existing escape ('%').
    private static readonly char[] PrusaLinkUnsafeChars = ['"', '*', ':', '<', '>', '?', '\\', '|', '#', '%'];

    public static string Build(string? requestedName, PrinterBackend backend)
    {
        string safeName = Path.GetFileName(string.IsNullOrWhiteSpace(requestedName)
            ? "print.gcode"
            : requestedName);
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            safeName = safeName.Replace(invalid, '_');
        }

        if (backend == PrinterBackend.PrusaLink)
        {
            return BuildForPrusaLink(safeName);
        }

        if (backend == PrinterBackend.PrusaConnectLocal)
        {
            safeName = SanitizeForPrusaConnectLocal(safeName);
        }

        if (safeName.Length > DefaultMaxLength)
        {
            string extension = Path.GetExtension(safeName);
            string stem = Path.GetFileNameWithoutExtension(safeName);

            // An "extension" that leaves no room for a stem is not a real G-code extension.
            if (extension.Length >= DefaultMaxLength)
            {
                stem = safeName;
                extension = string.Empty;
            }

            if (string.IsNullOrEmpty(stem))
            {
                stem = "print";
            }

            int stemLength = DefaultMaxLength - extension.Length;
            safeName = $"{stem[..Math.Min(stem.Length, stemLength)]}{extension}";
        }

        return backend == PrinterBackend.PrusaConnectLocal
            ? SanitizeForPrusaConnectLocal(safeName)
            : safeName;
    }

    /// <summary>
    /// Prusa Connect Local refuses a path that starts or ends in white space, ends in a dot, or
    /// holds a control character, and the printer's FAT storage rejects the characters PrusaLink
    /// names avoid. Sanitize here so the persisted identity equals the uploaded name.
    /// </summary>
    private static string SanitizeForPrusaConnectLocal(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            bool unsafeChar = char.IsControl(c) || Array.IndexOf(PrusaLinkUnsafeChars, c) >= 0;
            _ = unsafeChar ? builder.Append('_') : builder.Append(c);
        }

        string sanitized = builder.ToString().Trim().TrimEnd('.', ' ');
        return Path.GetFileNameWithoutExtension(sanitized).Length == 0
            ? "print" + sanitized
            : sanitized;
    }

    internal static bool FitsPrusaLink(string fileName) =>
        Encoding.UTF8.GetByteCount(fileName) <= PrusaLinkMaxNameUtf8Bytes &&
        PrusaLinkUploadPathPrefix.Length + Uri.EscapeDataString(fileName).Length <=
            PrusaLinkMaxEncodedRequestTargetLength;

    private static string BuildForPrusaLink(string safeName)
    {
        var sanitizedBuilder = new StringBuilder(safeName.Length);
        int index = 0;
        while (index < safeName.Length)
        {
            // Unpaired surrogates cannot be UTF-8 encoded and make Uri.EscapeDataString throw.
            if (Rune.DecodeFromUtf16(safeName.AsSpan(index), out Rune rune, out int consumed) !=
                System.Buffers.OperationStatus.Done)
            {
                _ = sanitizedBuilder.Append('_');
                index += Math.Max(1, consumed);
                continue;
            }

            bool unsafeRune = Rune.IsControl(rune) ||
                (rune.IsBmp && Array.IndexOf(PrusaLinkUnsafeChars, (char)rune.Value) >= 0);
            _ = unsafeRune ? sanitizedBuilder.Append('_') : sanitizedBuilder.Append(safeName, index, consumed);
            index += consumed;
        }

        string sanitized = sanitizedBuilder.ToString().TrimStart(' ');
        string extension = Path.GetExtension(sanitized);
        string stem = Path.GetFileNameWithoutExtension(sanitized);
        if (extension.Length == 0)
        {
            // FAT drops trailing dots/spaces, which would desynchronize the persisted identity.
            stem = stem.TrimEnd(' ', '.');
        }

        if (string.IsNullOrEmpty(stem))
        {
            stem = "print";
        }

        if (FitsPrusaLink(stem + extension))
        {
            return stem + extension;
        }

        // An "extension" that alone exceeds the budget is not a real G-code extension.
        if (!FitsPrusaLink("p" + extension))
        {
            extension = string.Empty;
        }

        var runes = stem.EnumerateRunes().ToList();
        while (runes.Count > 0)
        {
            string truncated = string.Concat(runes.Select(rune => rune.ToString())).TrimEnd(' ', '.');
            if (truncated.Length > 0 && FitsPrusaLink(truncated + extension))
            {
                return truncated + extension;
            }

            runes.RemoveAt(runes.Count - 1);
        }

        return "p" + extension;
    }
}
