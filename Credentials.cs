using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;

namespace OttoZampe;

public interface ICredentialStore
{
    bool IsAvailable { get; }
    string? Get(string accountName);
    void Set(string accountName, string password);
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

    public PasswordResolutionResult Resolve(string accountName)
    {
        var normalized = NormalizeAccountName(accountName);

        if (_store.IsAvailable)
        {
            var stored = _store.Get(normalized);
            if (!string.IsNullOrEmpty(stored))
                return new PasswordResolutionResult(new ResolvedPassword(stored, PasswordSource.CredentialManager), null);
        }

        var envVar = ConfigLoader.PasswordEnvVarName(normalized);
        var fromEnv = _getEnvVar(envVar);
        if (!string.IsNullOrEmpty(fromEnv))
            return new PasswordResolutionResult(new ResolvedPassword(fromEnv, PasswordSource.EnvironmentVariable), null);

        return new PasswordResolutionResult(
            null,
            $"No password found. Store one with 'dotnet run -- --set-password {normalized}' or set environment variable {envVar}.");
    }

    public void StorePassword(string accountName, string rawPassword)
    {
        if (!_store.IsAvailable)
            throw new PlatformNotSupportedException("Windows Credential Manager is only available on Windows.");

        var normalized = NormalizeAccountName(accountName);
        var cleaned = StripSpaces(rawPassword);
        if (cleaned.Length == 0)
            throw new ArgumentException("Password cannot be empty.", nameof(rawPassword));

        _store.Set(normalized, cleaned);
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

        return !string.IsNullOrEmpty(_store.Get(NormalizeAccountName(accountName)));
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

    public string? Get(string accountName)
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
                return Encoding.Unicode.GetString(bytes);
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

    public void Set(string accountName, string password)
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
