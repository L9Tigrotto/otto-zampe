using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace OttoZampe;

internal static class Iso
{
    public static string Utc(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    public static bool TryParseUtc(string text, out DateTimeOffset result) =>
        DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out result);
}

internal static class Counts
{
    public static void Increment<TKey>(Dictionary<TKey, int> counts, TKey key)
        where TKey : notnull
    {
        counts.TryGetValue(key, out var current);
        counts[key] = current + 1;
    }

    public static string FormatKeyValues(IReadOnlyDictionary<string, int> counts) =>
        string.Join(", ", counts.Select(kv => $"{kv.Key}={kv.Value}"));
}

internal static class ShortHash
{
    public static string Sha256Hex8(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8].ToLowerInvariant();
}

// Filter client-side because IMAP UID range responses (e.g. N:* when N > max) can include out-of-range edge UIDs.
internal static class UidRange
{
    public static IEnumerable<uint> Filter(IEnumerable<uint> matched, uint minInclusive, uint maxInclusive) =>
        matched.Where(uid => uid >= minInclusive && uid <= maxInclusive);
}

internal static class SqliteHelpers
{
    public static bool TableExists(SqliteConnection connection, string tableName, SqliteTransaction? transaction = null) =>
        ObjectExists(connection, "table", tableName, transaction);

    public static bool ObjectExists(SqliteConnection connection, string objectType, string name, SqliteTransaction? transaction = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = $type AND name = $name;";
        cmd.Parameters.AddWithValue("$type", objectType);
        cmd.Parameters.AddWithValue("$name", name);
        return cmd.ExecuteScalar() is not null;
    }
}
