using System.Text;

namespace OttoZampe;

public static partial class ImapScanner
{
    // Decodes RFC 3501 modified UTF-7 (&...- and &-); leaves plain ASCII and already-decoded Unicode intact.
    public static string DecodeImapUtf7(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('&'))
            return value;

        var sb = new StringBuilder(value.Length);
        int i = 0;
        while (i < value.Length)
        {
            if (value[i] != '&')
            {
                sb.Append(value[i++]);
                continue;
            }

            int dash = value.IndexOf('-', i + 1);
            if (dash < 0)
            {
                sb.Append(value[i++]);
                continue;
            }

            if (dash == i + 1)
            {
                sb.Append('&');
                i = dash + 1;
                continue;
            }

            if (TryDecodeModifiedBase64Utf16Be(value.AsSpan(i + 1, dash - i - 1), out var decoded))
            {
                sb.Append(decoded);
                i = dash + 1;
            }
            else
            {
                sb.Append(value[i++]);
            }
        }

        return sb.ToString();
    }

    private static bool TryDecodeModifiedBase64Utf16Be(ReadOnlySpan<char> encoded, out string decoded)
    {
        decoded = "";
        if (encoded.Length == 0)
            return false;

        int maxBytes = (encoded.Length * 6) / 8;
        if (maxBytes < 2 || (maxBytes % 2) != 0)
            return false;

        var bytes = new byte[maxBytes];
        int bitBuffer = 0;
        int bitCount = 0;
        int byteIndex = 0;

        foreach (char ch in encoded)
        {
            int sextet = ch switch
            {
                >= 'A' and <= 'Z' => ch - 'A',
                >= 'a' and <= 'z' => ch - 'a' + 26,
                >= '0' and <= '9' => ch - '0' + 52,
                '+' => 62,
                ',' => 63,
                _ => -1
            };

            if (sextet < 0)
                return false;

            bitBuffer = (bitBuffer << 6) | sextet;
            bitCount += 6;

            if (bitCount >= 8)
            {
                bitCount -= 8;
                bytes[byteIndex++] = (byte)((bitBuffer >> bitCount) & 0xFF);
                bitBuffer &= (1 << bitCount) - 1;
            }
        }

        // RFC 3501 requires unused trailing pad bits to be zero and complete UTF-16 code units.
        if (bitBuffer != 0 || byteIndex == 0 || (byteIndex % 2) != 0)
            return false;

        decoded = Encoding.BigEndianUnicode.GetString(bytes, 0, byteIndex);
        return true;
    }

    public static IReadOnlyList<string>? NormalizeGmailLabels(IEnumerable<string>? rawLabels)
    {
        if (rawLabels is null)
            return null;

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawLabels)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var decoded = DecodeImapUtf7(raw.Trim());
            if (decoded.Length > 0 && seen.Add(decoded))
                result.Add(decoded);
        }

        return result;
    }

    public static bool IsGmailHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var trimmed = host.Trim();
        return string.Equals(trimmed, "imap.gmail.com", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".gmail.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsGmailAccount(AccountConfig account)
    {
        if (string.Equals(account.Provider.Trim(), "gmail", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            return IsGmailHost(ConfigLoader.ResolveEndpoint(account).Host);
        }
        catch
        {
            return false;
        }
    }

    public static bool HasHeaderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        foreach (var ch in value)
        {
            if (!char.IsWhiteSpace(ch) && !char.IsControl(ch))
                return true;
        }

        return false;
    }

    public static string ExtractEmailAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var cleaned = NormalizeHeaderValue(raw);
        if (cleaned.Length == 0)
            return "";

        var lt = cleaned.LastIndexOf('<');
        if (lt >= 0)
        {
            var gt = cleaned.IndexOf('>', lt + 1);
            if (gt > lt + 1)
            {
                var inside = cleaned.Substring(lt + 1, gt - lt - 1).Trim();
                if (inside.Contains('@'))
                    return inside;
            }
        }

        return cleaned.Trim('<', '>', '"', '\'', ' ');
    }

    public static string NormalizeHeaderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var chars = new char[value.Length];
        int len = 0;
        foreach (var ch in value)
        {
            if (!char.IsControl(ch))
                chars[len++] = ch;
        }

        return new string(chars, 0, len).Trim();
    }
}
