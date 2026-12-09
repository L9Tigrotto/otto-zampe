using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;

namespace OttoZampe;

public sealed record StoredCredential(string Password, string? Binding);

public interface ICredentialStore
{
    bool IsAvailable { get; }
    StoredCredential? Get(string accountName);
    void Set(string accountName, string password, string? binding = null);
    bool Delete(string accountName);
}

public enum PasswordSource
{
    CredentialManager,
    EnvironmentVariable
}

public sealed record ResolvedPassword(string Password, PasswordSource Source)
{
    public string SourceLabel => Source switch
    {
        PasswordSource.CredentialManager => "credential manager",
        PasswordSource.EnvironmentVariable => "env var",
        _ => "unknown"
    };
}

public sealed record PasswordResolutionResult(ResolvedPassword? Resolved, string? ErrorMessage);

public sealed class PasswordResolver
{
    private readonly ICredentialStore _store;
    private readonly Func<string, string?> _getEnvVar;

    public PasswordResolver(ICredentialStore store, Func<string, string?>? getEnvVar = null)
    {
        _store = store;
        _getEnvVar = getEnvVar ?? Environment.GetEnvironmentVariable;
    }

    public bool IsStoreAvailable => _store.IsAvailable;

    public static string NormalizeAccountName(string accountName)
    {
        var normalized = accountName.Trim().ToLowerInvariant();
        if (normalized.Length == 0)
            throw new ArgumentException("Account name cannot be empty.", nameof(accountName));
        return normalized;
    }

    public static string TargetName(string accountName) =>
        $"otto-zampe:{NormalizeAccountName(accountName)}";

    public static string StripSpaces(string password) =>
        password.Replace(" ", "", StringComparison.Ordinal);

    private static bool IsGmailProvider(string? provider) =>
        string.Equals(provider?.Trim(), "gmail", StringComparison.OrdinalIgnoreCase);

    public static string ComputeBinding(string host, int port, string username)
    {
        var normalizedHost = host.Trim().ToLowerInvariant();
        var normalizedUser = username.Trim().ToLowerInvariant();
        if (normalizedHost.Length == 0)
            throw new ArgumentException("Host cannot be empty.", nameof(host));
        if (port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");
        if (normalizedUser.Length == 0)
            throw new ArgumentException("Username cannot be empty.", nameof(username));

        return $"{normalizedHost}|{port.ToString(CultureInfo.InvariantCulture)}|{normalizedUser}";
    }

    public static string ComputeBinding(AccountConfig account)
    {
        var endpoint = ConfigLoader.ResolveEndpoint(account);
        return ComputeBinding(endpoint.Host, endpoint.Port, account.Username);
    }

    private static string DescribeBindingMismatch(string storedBinding, string expectedBinding)
    {
        var storedParts = storedBinding.Split('|');
        var expectedParts = expectedBinding.Split('|');
        if (storedParts.Length != 3 || expectedParts.Length != 3)
            return "binding format";

        var diffs = new List<string>(3);
        if (!string.Equals(storedParts[0], expectedParts[0], StringComparison.Ordinal))
            diffs.Add("host");
        if (!string.Equals(storedParts[1], expectedParts[1], StringComparison.Ordinal))
            diffs.Add("port");
        if (!string.Equals(storedParts[2], expectedParts[2], StringComparison.Ordinal))
            diffs.Add("username");
        return diffs.Count > 0 ? string.Join(", ", diffs) : "endpoint";
    }

    public PasswordResolutionResult Resolve(AccountConfig account) =>
        Resolve(account.Name, account.Provider, ComputeBinding(account));

    public PasswordResolutionResult Resolve(string accountName, string? provider = null, string? expectedBinding = null)
    {
        var normalized = NormalizeAccountName(accountName);
        var stripSpaces = IsGmailProvider(provider);

        if (_store.IsAvailable)
        {
            var stored = _store.Get(normalized);
            if (stored is not null && !string.IsNullOrEmpty(stored.Password))
            {
                if (string.IsNullOrWhiteSpace(stored.Binding))
                {
                    return new PasswordResolutionResult(
                        null,
                        $"Stored credential for '{normalized}' is not bound to an endpoint. Run 'dotnet run --project src/OttoZampe -- --rebind-credentials' (or '--set-password {normalized}') to bind it.");
                }

                if (string.IsNullOrWhiteSpace(expectedBinding))
                {
                    return new PasswordResolutionResult(
                        null,
                        $"Cannot verify endpoint binding for stored credential '{normalized}': expected endpoint binding was not supplied.");
                }

                var storedBinding = stored.Binding.Trim().ToLowerInvariant();
                var normalizedExpected = expectedBinding.Trim().ToLowerInvariant();
                if (!string.Equals(storedBinding, normalizedExpected, StringComparison.Ordinal))
                {
                    var mismatchFields = DescribeBindingMismatch(storedBinding, normalizedExpected);
                    return new PasswordResolutionResult(
                        null,
                        $"Credential endpoint mismatch for '{normalized}' ({mismatchFields}): stored '{storedBinding}' does not match configured '{normalizedExpected}'. Run 'dotnet run --project src/OttoZampe -- --rebind-credentials' if you intentionally changed accounts.json.");
                }

                var value = stripSpaces ? StripSpaces(stored.Password) : stored.Password;
                if (value.Length > 0)
                    return new PasswordResolutionResult(new ResolvedPassword(value, PasswordSource.CredentialManager), null);
            }
        }

        var envVar = ConfigLoader.PasswordEnvVarName(normalized);
        var fromEnv = _getEnvVar(envVar);
        if (!string.IsNullOrEmpty(fromEnv))
        {
            var value = stripSpaces ? StripSpaces(fromEnv) : fromEnv;
            if (value.Length > 0)
                return new PasswordResolutionResult(new ResolvedPassword(value, PasswordSource.EnvironmentVariable), null);
        }

        return new PasswordResolutionResult(
            null,
            $"No password found. Store one with 'dotnet run --project src/OttoZampe -- --set-password {normalized}' or set environment variable {envVar}.");
    }

    public void StorePassword(AccountConfig account, string rawPassword) =>
        StorePassword(account.Name, rawPassword, account.Provider, ComputeBinding(account));

    public void StorePassword(string accountName, string rawPassword, string? provider = null, string? binding = null)
    {
        if (!_store.IsAvailable)
            throw new PlatformNotSupportedException("Windows Credential Manager is only available on Windows.");

        var normalized = NormalizeAccountName(accountName);
        if (string.IsNullOrWhiteSpace(rawPassword))
            throw new ArgumentException("Password cannot be empty.", nameof(rawPassword));

        var cleaned = IsGmailProvider(provider) ? StripSpaces(rawPassword) : rawPassword;
        if (cleaned.Length == 0)
            throw new ArgumentException("Password cannot be empty.", nameof(rawPassword));

        var normalizedBinding = string.IsNullOrWhiteSpace(binding) ? null : binding.Trim().ToLowerInvariant();
        _store.Set(normalized, cleaned, normalizedBinding);
    }

    public (bool HasCredential, string? StoredBinding, string TargetBinding) InspectBinding(AccountConfig account)
    {
        if (!_store.IsAvailable)
            throw new PlatformNotSupportedException("Windows Credential Manager is only available on Windows.");

        var normalized = NormalizeAccountName(account.Name);
        var targetBinding = ComputeBinding(account);
        var stored = _store.Get(normalized);
        if (stored is null || string.IsNullOrEmpty(stored.Password))
            return (false, null, targetBinding);

        var storedBinding = string.IsNullOrWhiteSpace(stored.Binding)
            ? null
            : stored.Binding.Trim().ToLowerInvariant();
        return (true, storedBinding, targetBinding);
    }

    public (bool Rebound, string Binding) RebindCredential(AccountConfig account)
    {
        if (!_store.IsAvailable)
            throw new PlatformNotSupportedException("Windows Credential Manager is only available on Windows.");

        var normalized = NormalizeAccountName(account.Name);
        var binding = ComputeBinding(account);
        var stored = _store.Get(normalized);
        if (stored is null || string.IsNullOrEmpty(stored.Password))
            return (false, binding);

        _store.Set(normalized, stored.Password, binding);
        return (true, binding);
    }

    public bool DeletePassword(string accountName)
    {
        if (!_store.IsAvailable)
            throw new PlatformNotSupportedException("Windows Credential Manager is only available on Windows.");

        return _store.Delete(NormalizeAccountName(accountName));
    }

    public bool HasStoredPassword(string accountName)
    {
        if (!_store.IsAvailable)
            return false;

        var stored = _store.Get(NormalizeAccountName(accountName));
        return stored is not null && !string.IsNullOrEmpty(stored.Password);
    }

    public static string ReadPasswordHidden(Func<ConsoleKeyInfo> readKey, TextWriter output)
    {
        var chars = new List<char>();
        try
        {
            while (true)
            {
                var key = readKey();
                if (key.Key == ConsoleKey.Enter)
                {
                    output.WriteLine();
                    break;
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (chars.Count > 0)
                        chars.RemoveAt(chars.Count - 1);
                    continue;
                }

                if (!char.IsControl(key.KeyChar))
                    chars.Add(key.KeyChar);
            }

            return new string(chars.ToArray());
        }
        finally
        {
            chars.Clear();
        }
    }
}

public sealed class WindowsCredentialStore : ICredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public bool IsAvailable => OperatingSystem.IsWindows();

    public StoredCredential? Get(string accountName)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var target = PasswordResolver.TargetName(accountName);
        if (!NativeMethods.CredRead(target, CredTypeGeneric, 0, out var credPtr))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorNotFound)
                return null;
            throw new Win32Exception(err);
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (credential.CredentialBlob == nint.Zero || credential.CredentialBlobSize == 0)
                return null;

            var bytes = new byte[credential.CredentialBlobSize];
            try
            {
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
                var password = Encoding.Unicode.GetString(bytes);
                var binding = string.IsNullOrWhiteSpace(credential.Comment) ? null : credential.Comment.Trim();
                return new StoredCredential(password, binding);
            }
            finally
            {
                Array.Clear(bytes);
            }
        }
        finally
        {
            NativeMethods.CredFree(credPtr);
        }
    }

    public void Set(string accountName, string password, string? binding = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Credential Manager is only available on Windows.");

        var normalized = PasswordResolver.NormalizeAccountName(accountName);
        var target = PasswordResolver.TargetName(normalized);
        var bytes = Encoding.Unicode.GetBytes(password);
        nint blobPtr = nint.Zero;

        try
        {
            if (bytes.Length > 0)
            {
                blobPtr = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, blobPtr, bytes.Length);
            }

            var credential = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                Comment = string.IsNullOrWhiteSpace(binding) ? null : binding.Trim(),
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                UserName = normalized
            };

            if (!NativeMethods.CredWrite(ref credential, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Array.Clear(bytes);
            if (blobPtr != nint.Zero)
            {
                for (int i = 0; i < bytes.Length; i++)
                    Marshal.WriteByte(blobPtr, i, 0);
                Marshal.FreeHGlobal(blobPtr);
            }
        }
    }

    public bool Delete(string accountName)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Credential Manager is only available on Windows.");

        var target = PasswordResolver.TargetName(accountName);
        if (NativeMethods.CredDelete(target, CredTypeGeneric, 0))
            return true;

        var err = Marshal.GetLastWin32Error();
        if (err == ErrorNotFound)
            return false;

        throw new Win32Exception(err);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string? TargetName;
        public string? Comment;
        public FILETIME LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [SupportedOSPlatform("windows")]
    private static class NativeMethods
    {
        [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredRead(string target, uint type, uint reservedFlag, out nint credentialPtr);

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredWrite(ref NativeCredential userCredential, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredDelete(string target, uint type, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = false)]
        public static extern void CredFree(nint buffer);
    }
}
