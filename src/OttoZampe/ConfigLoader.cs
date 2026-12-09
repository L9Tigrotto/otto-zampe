using System.Text.Json;
using System.Text.Json.Serialization;

namespace OttoZampe;

public sealed class AccountConfig
{
    public string Name { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Username { get; set; } = "";
    public string[]? Folders { get; set; }
    [JsonIgnore]
    public string[] EffectiveFolders => Folders ?? ["INBOX"];
    public string[]? Aliases { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public bool? UseSsl { get; set; }
}

public sealed record ServerEndpoint(string Host, int Port, bool UseSsl);

public static class ConfigLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private sealed class AccountsFile
    {
        public List<AccountConfig>? Accounts { get; set; }
    }

    public static List<AccountConfig> Load(string path)
    {
        var json = File.ReadAllText(path);
        List<AccountConfig>? accounts;

        using (var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        }))
        {
            accounts = doc.RootElement.ValueKind == JsonValueKind.Array
                ? JsonSerializer.Deserialize<List<AccountConfig>>(json, JsonOptions)
                : JsonSerializer.Deserialize<AccountsFile>(json, JsonOptions)?.Accounts;
        }

        if (accounts is null || accounts.Count == 0)
            throw new InvalidOperationException($"No accounts found in '{path}'.");

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var account in accounts)
        {
            if (string.IsNullOrWhiteSpace(account.Name))
                throw new InvalidOperationException("Every account must have a non-empty 'name'.");
            if (string.IsNullOrWhiteSpace(account.Username))
                throw new InvalidOperationException($"Account '{account.Name}' must have a non-empty 'username'.");
            if (string.IsNullOrWhiteSpace(account.Provider))
                throw new InvalidOperationException($"Account '{account.Name}' must have a 'provider'.");

            account.Name = account.Name.Trim();
            if (!seenNames.Add(account.Name))
                throw new InvalidOperationException($"Duplicate account name '{account.Name}' (account names are compared case-insensitively).");
            account.Username = account.Username.Trim();
            account.Provider = account.Provider.Trim();
            account.Folders = account.Folders is { Length: > 0 }
                ? account.Folders.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).ToArray()
                : ["INBOX"];

            if (account.Folders.Length == 0)
                account.Folders = ["INBOX"];

            account.Aliases = account.Aliases is { Length: > 0 }
                ? account.Aliases.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).ToArray()
                : null;

            _ = ResolveEndpoint(account);
        }

        return accounts;
    }

    public static ServerEndpoint ResolveEndpoint(AccountConfig account) =>
        account.Provider.Trim().ToLowerInvariant() switch
        {
            "gmail" => new ServerEndpoint("imap.gmail.com", 993, true),
            "outlook" => new ServerEndpoint("outlook.office365.com", 993, true),
            "icloud" => new ServerEndpoint("imap.mail.me.com", 993, true),
            "yahoo" => new ServerEndpoint("imap.mail.yahoo.com", 993, true),
            "custom" => ResolveCustom(account),
            _ => throw new InvalidOperationException(
                $"Unknown provider '{account.Provider}' for account '{account.Name}'. Use gmail, outlook, icloud, yahoo, or custom.")
        };

    private static ServerEndpoint ResolveCustom(AccountConfig account)
    {
        if (string.IsNullOrWhiteSpace(account.Host))
            throw new InvalidOperationException($"Custom account '{account.Name}' requires 'host'.");
        if (account.Port is null or <= 0 or > 65535)
            throw new InvalidOperationException($"Custom account '{account.Name}' requires a valid 'port' (1-65535).");

        return new ServerEndpoint(account.Host.Trim(), account.Port.Value, account.UseSsl ?? true);
    }

    public static string PasswordEnvVarName(string accountName) =>
        $"OTTOZAMPE_PASS_{accountName.Trim().ToUpperInvariant()}";

    public static (string StatePath, string ReportsDir) ResolveOutputPaths(string configPath)
    {
        var configDir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? Environment.CurrentDirectory;
        return (Path.Combine(configDir, "state.db"), Path.Combine(configDir, "reports"));
    }

    public static bool IsNonDefaultConfigPath(string configPath, string? defaultWorkingDir = null)
    {
        var defaultPath = string.IsNullOrWhiteSpace(defaultWorkingDir)
            ? Path.GetFullPath("accounts.json")
            : Path.Combine(Path.GetFullPath(defaultWorkingDir), "accounts.json");
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return !string.Equals(Path.GetFullPath(configPath), defaultPath, comparison);
    }

    public static string ResolveAgentStatePath(
        Func<string, string?>? getEnvVar = null,
        string? defaultDir = null)
    {
        var home = (getEnvVar ?? Environment.GetEnvironmentVariable)("OTTOZAMPE_HOME");
        if (!string.IsNullOrWhiteSpace(home))
            return Path.Combine(Path.GetFullPath(home.Trim()), "state.db");

        if (!string.IsNullOrWhiteSpace(defaultDir))
            return Path.Combine(Path.GetFullPath(defaultDir), "state.db");

        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var parentDir = Path.GetDirectoryName(baseDir) ?? baseDir;
        return Path.Combine(parentDir, "state.db");
    }
}
