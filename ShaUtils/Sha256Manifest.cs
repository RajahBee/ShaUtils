using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;

namespace ShaUtils;

/// <summary>
/// Represents a single checksum entry within a <c>.sha256</c> manifest file.
/// </summary>
/// <param name="hash">The 64-character hexadecimal SHA-256 digest.</param>
/// <param name="fileName">The relative or bare file name associated with <paramref name="hash"/>.</param>
public class Sha256Entry(string hash, string fileName)
{
    /// <summary>Gets or sets the hexadecimal SHA-256 digest string.</summary>
    public string Hash { get; set; } = hash;

    /// <summary>Gets or sets the file name or relative path associated with the digest.</summary>
    public string FileName { get; set; } = fileName;

    /// <summary>
    /// Formats this entry using the industry-standard GNU <c>sha256sum</c> binary-mode representation.
    /// </summary>
    /// <returns>The formatted manifest line without a trailing newline.</returns>
    public override string ToString() => Sha256Manifest.FormatEntry(this);
}

/// <summary>
/// Reads, parses, formats, and writes cross-platform <c>.sha256</c> manifest files.
/// </summary>
/// <remarks>
/// Files are written in GNU <c>sha256sum</c> binary mode (<c>&lt;hash&gt; *&lt;filename&gt;</c>),
/// UTF-8 without a byte order mark (BOM), with LF (<c>\n</c>) line endings and a trailing LF.
/// Reading accepts GNU binary mode, GNU text mode (<c>"  "</c>), GNU backslash-escaped lines,
/// BSD/OpenSSL tagged lines (<c>SHA256 (file) = hash</c>), tab-separated lines, and legacy
/// single-space ShaUtils lines.
/// </remarks>
public static class Sha256Manifest
{
    private const int Sha256HexLength = 64;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly SearchValues<char> EscapeTriggerChars = SearchValues.Create("\\\r\n");

    /// <summary>
    /// Formats a <see cref="Sha256Entry"/> as a GNU <c>sha256sum</c> binary-mode line.
    /// </summary>
    /// <param name="entry">The checksum entry to format.</param>
    /// <returns>
    /// A line of the form <c>&lt;lowercase-hash&gt; *&lt;filename&gt;</c>, prefixed with a backslash
    /// and escaped per GNU coreutils rules if the filename contains <c>\</c>, <c>\r</c>, or <c>\n</c>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    public static string FormatEntry(Sha256Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        string normalizedHash = entry.Hash.Trim().ToLowerInvariant();
        string fileName = entry.FileName;

        // Escape only when required so standard Windows filenames stay unprefixed and maximally readable.
        return fileName.AsSpan().ContainsAny(EscapeTriggerChars)
            ? $@"\{normalizedHash} *{EscapeFileName(fileName)}"
            : $"{normalizedHash} *{fileName}";
    }

    /// <summary>
    /// Writes checksum entries to <paramref name="sha256FilePath"/> sorted case-insensitively by file name,
    /// encoded as UTF-8 without BOM with LF line endings and a trailing LF.
    /// </summary>
    /// <param name="sha256FilePath">Destination path for the <c>.sha256</c> manifest file.</param>
    /// <param name="entries">Entries to serialize into the manifest.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is <see langword="null"/>.</exception>
    /// <exception cref="IOException">An I/O error occurred while writing the file.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller lacks permission to write <paramref name="sha256FilePath"/>.</exception>
    public static void WriteFile(string sha256FilePath, IEnumerable<Sha256Entry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var sortedEntries = entries.OrderBy(e => e.FileName, StringComparer.OrdinalIgnoreCase);
        StringBuilder sb = new();
        foreach (var entry in sortedEntries)
        {
            sb.Append(FormatEntry(entry));
            sb.Append('\n');
        }

        File.WriteAllText(sha256FilePath, sb.ToString(), Utf8NoBom);
    }

    /// <summary>
    /// Reads all valid checksum entries from <paramref name="sha256FilePath"/> into a case-insensitive map keyed by file name.
    /// </summary>
    /// <param name="sha256FilePath">Path of the <c>.sha256</c> manifest file to read.</param>
    /// <returns>
    /// A dictionary keyed by normalized file name using <see cref="StringComparer.OrdinalIgnoreCase"/>.
    /// Returns an empty dictionary when the file does not exist.
    /// </returns>
    /// <exception cref="IOException">An I/O error occurred while reading the file.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller lacks permission to read <paramref name="sha256FilePath"/>.</exception>
    public static Dictionary<string, Sha256Entry> ReadFile(string sha256FilePath)
    {
        var entries = new Dictionary<string, Sha256Entry>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(sha256FilePath))
        {
            return entries;
        }

        // File.ReadLines with Encoding.UTF8 auto-detects UTF-8/UTF-16 BOMs and handles CRLF, LF, and CR endings.
        foreach (string line in File.ReadLines(sha256FilePath, Encoding.UTF8))
        {
            if (TryParseLine(line, out Sha256Entry? entry))
            {
                entries[entry.FileName] = entry;
            }
        }

        return entries;
    }

    /// <summary>
    /// Attempts to parse a single line from a <c>.sha256</c> manifest file in any supported format.
    /// </summary>
    /// <param name="rawLine">Raw line text read from the manifest file.</param>
    /// <param name="entry">When this method returns <see langword="true"/>, contains the parsed entry with a normalized lowercase hash and trimmed leading <c>./</c> or <c>.\</c> prefix.</param>
    /// <returns><see langword="true"/> if the line contained a valid 64-character SHA-256 hex digest and non-empty file name; otherwise, <see langword="false"/>.</returns>
    public static bool TryParseLine(string? rawLine, [NotNullWhen(true)] out Sha256Entry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return false;
        }

        // Strip any stray leading UTF-8 BOM and trailing CR before inspecting delimiters so filenames keep trailing/leading spaces intact.
        string line = rawLine.TrimStart('\uFEFF').TrimEnd('\r');
        string trimmedStart = line.TrimStart();
        if (trimmedStart.Length == 0 || trimmedStart[0] is '#' or ';')
        {
            return false;
        }

        bool isEscaped = false;
        string candidate = trimmedStart;
        if (candidate[0] == '\\')
        {
            isEscaped = true;
            candidate = candidate[1..];
        }

        string hash;
        string rawFileName;

        // 1. Check BSD / OpenSSL tag format first (e.g., "SHA256 (file.txt) = <64hex>").
        if (TryParseBsdTagLine(candidate, out string bsdHash, out string bsdFileName))
        {
            hash = bsdHash;
            rawFileName = bsdFileName;
        }
        // 2. Otherwise parse GNU binary (" *"), GNU text ("  "), tab-separated ("\t"), or legacy ShaUtils single-space (" ") lines.
        else if (TryParseDigestFirstLine(candidate, out string gnuHash, out string gnuFileName))
        {
            hash = gnuHash;
            rawFileName = gnuFileName;
        }
        else
        {
            return false;
        }

        // 3. Unescape GNU sequences (single-pass so "\\n" stays literal "\n") and normalize relative current-dir prefixes.
        string fileName = isEscaped ? UnescapeFileName(rawFileName) : rawFileName;
        while (fileName.StartsWith("./", StringComparison.Ordinal) || fileName.StartsWith(".\\", StringComparison.Ordinal))
        {
            fileName = fileName[2..];
        }

        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        entry = new Sha256Entry(hash.ToLowerInvariant(), fileName);
        return true;
    }

    /// <summary>
    /// Attempts to parse a BSD or OpenSSL tagged SHA-256 line such as <c>SHA256 (file.txt) = &lt;hash&gt;</c>
    /// or <c>SHA2-256(file.txt)= &lt;hash&gt;</c>.
    /// </summary>
    /// <param name="candidate">Line text with any leading BOM, whitespace, CR, and optional escape backslash already removed.</param>
    /// <param name="hash">Extracted 64-character hex digest when parsing succeeds.</param>
    /// <param name="fileName">Extracted raw file name between the outer parentheses when parsing succeeds.</param>
    /// <returns><see langword="true"/> if <paramref name="candidate"/> matches the BSD/OpenSSL tag format; otherwise, <see langword="false"/>.</returns>
    private static bool TryParseBsdTagLine(string candidate, out string hash, out string fileName)
    {
        hash = string.Empty;
        fileName = string.Empty;

        int prefixLength;
        if (candidate.StartsWith("SHA2-256", StringComparison.OrdinalIgnoreCase))
        {
            prefixLength = "SHA2-256".Length;
        }
        else if (candidate.StartsWith("SHA256", StringComparison.OrdinalIgnoreCase))
        {
            prefixLength = "SHA256".Length;
        }
        else
        {
            return false;
        }

        int openParenIndex = prefixLength;
        while (openParenIndex < candidate.Length && candidate[openParenIndex] == ' ')
        {
            openParenIndex++;
        }

        if (openParenIndex >= candidate.Length || candidate[openParenIndex] != '(')
        {
            return false;
        }

        // Anchor on the last '=' so filenames containing '=' or parentheses parse unambiguously.
        int equalsIndex = candidate.LastIndexOf('=');
        if (equalsIndex <= openParenIndex)
        {
            return false;
        }

        ReadOnlySpan<char> hashSpan = candidate.AsSpan(equalsIndex + 1).Trim();
        if (!IsValidSha256Hex(hashSpan))
        {
            return false;
        }

        ReadOnlySpan<char> beforeEquals = candidate.AsSpan(0, equalsIndex).TrimEnd();
        if (beforeEquals.Length <= openParenIndex + 1 || beforeEquals[^1] != ')')
        {
            return false;
        }

        fileName = beforeEquals[(openParenIndex + 1)..^1].ToString();
        hash = hashSpan.ToString();
        return true;
    }

    /// <summary>
    /// Attempts to parse a digest-first line: GNU binary (<c>" *"</c>), GNU text (<c>"  "</c>),
    /// tab-separated (<c>"\t"</c>), or legacy single-space ShaUtils format (<c>" "</c>).
    /// </summary>
    /// <param name="candidate">Line text with any leading BOM, whitespace, CR, and optional escape backslash already removed.</param>
    /// <param name="hash">Extracted 64-character hex digest when parsing succeeds.</param>
    /// <param name="fileName">Extracted raw file name preserving any legitimate leading spaces when parsing succeeds.</param>
    /// <returns><see langword="true"/> if <paramref name="candidate"/> matches a supported digest-first format; otherwise, <see langword="false"/>.</returns>
    private static bool TryParseDigestFirstLine(string candidate, out string hash, out string fileName)
    {
        hash = string.Empty;
        fileName = string.Empty;

        if (candidate.Length <= Sha256HexLength || !IsValidSha256Hex(candidate.AsSpan(0, Sha256HexLength)))
        {
            return false;
        }

        char firstDelim = candidate[Sha256HexLength];
        if (firstDelim == ' ')
        {
            if (candidate.Length > Sha256HexLength + 2 && candidate[Sha256HexLength + 1] is '*' or ' ')
            {
                // Standard two-character GNU delimiter (" *" binary or "  " text): keep any leading spaces in the filename.
                fileName = candidate[(Sha256HexLength + 2)..];
            }
            else if (candidate.Length > Sha256HexLength + 1 && candidate[Sha256HexLength + 1] is not ('*' or ' '))
            {
                // Legacy single-space ShaUtils format.
                fileName = candidate[(Sha256HexLength + 1)..];
            }
            else
            {
                return false;
            }
        }
        else if (firstDelim == '\t' && candidate.Length > Sha256HexLength + 1)
        {
            fileName = candidate[(Sha256HexLength + 1)..];
        }
        else
        {
            return false;
        }

        hash = candidate[..Sha256HexLength];
        return true;
    }

    /// <summary>
    /// Validates that <paramref name="value"/> is an exact 64-character ASCII hexadecimal digest.
    /// </summary>
    /// <param name="value">Character span to validate.</param>
    /// <returns><see langword="true"/> if the span has length 64 and contains only ASCII hex digits.</returns>
    private static bool IsValidSha256Hex(ReadOnlySpan<char> value)
    {
        if (value.Length != Sha256HexLength)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Escapes backslashes, line feeds, and carriage returns according to GNU coreutils manifest rules.
    /// </summary>
    /// <param name="fileName">Unescaped file name containing at least one special character.</param>
    /// <returns>The escaped representation suitable for a backslash-prefixed manifest line.</returns>
    private static string EscapeFileName(string fileName)
    {
        StringBuilder sb = new(fileName.Length + 4);
        foreach (char c in fileName)
        {
            switch (c)
            {
                case '\\':
                    sb.Append(@"\\");
                    break;
                case '\n':
                    sb.Append(@"\n");
                    break;
                case '\r':
                    sb.Append(@"\r");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Reverses GNU coreutils backslash escaping in a single left-to-right pass so <c>\\n</c> yields literal <c>\n</c>.
    /// </summary>
    /// <param name="escaped">Escaped file name extracted from a backslash-prefixed manifest line.</param>
    /// <returns>The unescaped file name.</returns>
    private static string UnescapeFileName(string escaped)
    {
        StringBuilder sb = new(escaped.Length);
        for (int i = 0; i < escaped.Length; i++)
        {
            char c = escaped[i];
            if (c == '\\' && i + 1 < escaped.Length)
            {
                char next = escaped[i + 1];
                switch (next)
                {
                    case '\\':
                        sb.Append('\\');
                        i++;
                        continue;
                    case 'n':
                        sb.Append('\n');
                        i++;
                        continue;
                    case 'r':
                        sb.Append('\r');
                        i++;
                        continue;
                }
            }

            sb.Append(c);
        }

        return sb.ToString();
    }
}
