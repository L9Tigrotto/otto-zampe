using MailKit.Security;
using OttoZampe;

namespace OttoZampe.Tests;

[Collection(SqliteTempDirCollection.Name)]
public class ConfigAndCredentialsTests
{
    [Fact]
    public void ConfigLoader_ResolvesProviderPresetsAndCustomAndEnvVar()
    {
        Assert.Equal(new ServerEndpoint("imap.gmail.com", 993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "g", Provider = "gmail", Username = "u" }));
        Assert.Equal(new ServerEndpoint("outlook.office365.com", 993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "o", Provider = "outlook", Username = "u" }));
        Assert.Equal(new ServerEndpoint("imap.mail.me.com", 993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "i", Provider = "icloud", Username = "u" }));
        Assert.Equal(new ServerEndpoint("imap.mail.yahoo.com", 993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "y", Provider = "yahoo", Username = "u" }));
        Assert.Equal(new ServerEndpoint("mail.example.org", 1993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "c", Provider = "custom", Username = "u", Host = "mail.example.org", Port = 1993 }));

        Assert.Equal("OTTOZAMPE_PASS_PERSONAL", ConfigLoader.PasswordEnvVarName("personal"));
        Assert.Equal(SecureSocketOptions.SslOnConnect, ImapScanner.ResolveSocketOptions(true));
        Assert.Equal(SecureSocketOptions.StartTls, ImapScanner.ResolveSocketOptions(false));
    }

    [Fact]
    public void ConfigLoader_Load_HandlesRootsDefaultsDuplicatesAndCustomValidation()
    {
        using var tmp = new TempDir("cfg");
        var dir = tmp.Path;
        // Array root with omitted folders -> defaults to INBOX.
        var arrayPath = Path.Combine(dir, "array.json");
        File.WriteAllText(arrayPath, """
            [
              { "name": "personal", "provider": "gmail", "username": "u@example.com" },
              { "name": "custom1", "provider": "custom", "username": "u@ex.com", "host": "imap.ex.com", "port": 143, "useSsl": false, "folders": [] }
            ]
            """);
        var arrayAccounts = ConfigLoader.Load(arrayPath);
        Assert.Equal(2, arrayAccounts.Count);
        Assert.Equal(["INBOX"], arrayAccounts[0].Folders!);
        Assert.Equal(["INBOX"], arrayAccounts[1].Folders!);
        Assert.Equal(new ServerEndpoint("imap.ex.com", 143, false), ConfigLoader.ResolveEndpoint(arrayAccounts[1]));

        // Object root.
        var objectPath = Path.Combine(dir, "object.json");
        File.WriteAllText(objectPath, """
            {
              "accounts": [
                { "name": "work", "provider": "outlook", "username": "w@ex.com", "folders": ["INBOX", "Archive"] }
              ]
            }
            """);
        var objectAccounts = ConfigLoader.Load(objectPath);
        Assert.Single(objectAccounts);
        Assert.Equal(["INBOX", "Archive"], objectAccounts[0].Folders!);

        // Duplicate names rejected case-insensitively.
        var dupPath = Path.Combine(dir, "dup.json");
        File.WriteAllText(dupPath, """
            {
              "accounts": [
                { "name": "personal", "provider": "gmail", "username": "a@example.com" },
                { "name": " PERSONAL ", "provider": "gmail", "username": "b@example.com" }
              ]
            }
            """);
        var dupEx = Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(dupPath));
        Assert.Contains("Duplicate", dupEx.Message, StringComparison.OrdinalIgnoreCase);

        // Custom provider requires host.
        var noHostPath = Path.Combine(dir, "nohost.json");
        File.WriteAllText(noHostPath, """
            [{ "name": "c", "provider": "custom", "username": "u@ex.com", "port": 993 }]
            """);
        Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(noHostPath));

        // Custom provider requires valid port.
        var noPortPath = Path.Combine(dir, "noport.json");
        File.WriteAllText(noPortPath, """
            [{ "name": "c", "provider": "custom", "username": "u@ex.com", "host": "imap.ex.com" }]
            """);
        Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(noPortPath));

        var badPortPath = Path.Combine(dir, "badport.json");
        File.WriteAllText(badPortPath, """
            [{ "name": "c", "provider": "custom", "username": "u@ex.com", "host": "imap.ex.com", "port": 70000 }]
            """);
        Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(badPortPath));

        // Output paths live next to the config file, not CWD.
        var (statePath, reportsDir) = ConfigLoader.ResolveOutputPaths(objectPath);
        Assert.Equal(Path.Combine(dir, "state.db"), statePath);
        Assert.Equal(Path.Combine(dir, "reports"), reportsDir);
    }

    [Fact]
    public void PasswordResolver_StoreWinsOverEnvVar()
    {
        var store = new FakeCredentialStore();
        const string binding = "imap.gmail.com|993|main@example.com";
        store.Set("main", "from-store", binding);
        var env = new Dictionary<string, string> { ["OTTOZAMPE_PASS_MAIN"] = "from-env" };
        var resolver = new PasswordResolver(store, name => env.GetValueOrDefault(name));

        var result = resolver.Resolve("main", expectedBinding: binding);

        Assert.NotNull(result.Resolved);
        Assert.Null(result.ErrorMessage);
        Assert.Equal("from-store", result.Resolved.Password);
        Assert.Equal(PasswordSource.CredentialManager, result.Resolved.Source);
        Assert.Equal("credential manager", result.Resolved.SourceLabel);
    }

    [Fact]
    public void PasswordResolver_FallsBackToEnvVar_WhenStoreEmptyOrUnavailable()
    {
        var env = new Dictionary<string, string> { ["OTTOZAMPE_PASS_MAIN"] = "from-env" };
        const string binding = "imap.gmail.com|993|main@example.com";

        // Store available, no entry for account -> falls back to env var.
        var emptyStore = new FakeCredentialStore(isAvailable: true);
        var resolver1 = new PasswordResolver(emptyStore, name => env.GetValueOrDefault(name));
        var r1 = resolver1.Resolve("main", expectedBinding: binding);
        Assert.NotNull(r1.Resolved);
        Assert.Equal("from-env", r1.Resolved.Password);
        Assert.Equal(PasswordSource.EnvironmentVariable, r1.Resolved.Source);
        Assert.Equal("env var", r1.Resolved.SourceLabel);

        // Store unavailable (non-Windows) -> ignores store, falls back to env var.
        var unavailableStore = new FakeCredentialStore(isAvailable: false);
        unavailableStore.Set("main", "ignored", binding);
        var resolver2 = new PasswordResolver(unavailableStore, name => env.GetValueOrDefault(name));
        var r2 = resolver2.Resolve("main", expectedBinding: binding);
        Assert.NotNull(r2.Resolved);
        Assert.Equal("from-env", r2.Resolved.Password);
        Assert.Equal(PasswordSource.EnvironmentVariable, r2.Resolved.Source);
        Assert.False(resolver2.HasStoredPassword("main"));
    }

    [Fact]
    public void PasswordResolver_NeitherPresent_ReturnsClearErrorNamingBothWays()
    {
        var store = new FakeCredentialStore();
        var resolver = new PasswordResolver(store, _ => null);

        var result = resolver.Resolve("Main", expectedBinding: "imap.gmail.com|993|main@example.com");

        Assert.Null(result.Resolved);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("--set-password main", result.ErrorMessage);
        Assert.Contains("OTTOZAMPE_PASS_MAIN", result.ErrorMessage);
    }

    [Fact]
    public void PasswordResolver_NormalizesAccountName_ForTargetStoreEnvAndDelete()
    {
        Assert.Equal("otto-zampe:main", PasswordResolver.TargetName("  Main  "));

        var store = new FakeCredentialStore();
        var env = new Dictionary<string, string>();
        var resolver = new PasswordResolver(store, name => env.GetValueOrDefault(name));
        const string binding = "imap.gmail.com|993|main@example.com";

        resolver.StorePassword("  Main ", "secret123", binding: " IMAP.GMAIL.COM|993|MAIN@example.com ");

        Assert.True(resolver.HasStoredPassword("MAIN"));
        var resolved = resolver.Resolve("MaiN", expectedBinding: binding);
        Assert.NotNull(resolved.Resolved);
        Assert.Equal("secret123", resolved.Resolved.Password);

        Assert.True(resolver.DeletePassword("  MAIN  "));
        Assert.False(resolver.DeletePassword("main"));
        Assert.False(resolver.HasStoredPassword("main"));

        env["OTTOZAMPE_PASS_MAIN"] = "env-secret";
        var fromEnv = resolver.Resolve("  MaiN ", expectedBinding: binding);
        Assert.NotNull(fromEnv.Resolved);
        Assert.Equal("env-secret", fromEnv.Resolved.Password);
        Assert.Equal(PasswordSource.EnvironmentVariable, fromEnv.Resolved.Source);
    }

    [Fact]
    public void PasswordResolver_StripsSpacesOnlyForGmail_OnStoreAndEnvVar_AndRejectsEmpty()
    {
        Assert.Equal("abcdefghijklmnop", PasswordResolver.StripSpaces("abcd efgh ijkl mnop"));

        var store = new FakeCredentialStore();
        var env = new Dictionary<string, string>
        {
            ["OTTOZAMPE_PASS_GMAILENV"] = "abcd efgh ijkl mnop",
            ["OTTOZAMPE_PASS_CUSTOMENV"] = "my pass phrase"
        };
        var resolver = new PasswordResolver(store, name => env.GetValueOrDefault(name));
        const string gmailBinding = "imap.gmail.com|993|main@example.com";
        const string customBinding = "imap.example.com|993|work@example.com";

        // Gmail strips spaces on store and env var.
        resolver.StorePassword("main", "abcd efgh ijkl mnop", provider: "gmail", binding: gmailBinding);
        Assert.Equal("abcdefghijklmnop", resolver.Resolve("main", provider: "gmail", expectedBinding: gmailBinding).Resolved!.Password);
        Assert.Equal("abcdefghijklmnop", resolver.Resolve("gmailenv", provider: "gmail", expectedBinding: gmailBinding).Resolved!.Password);

        // Non-Gmail providers preserve spaces on store and env var.
        resolver.StorePassword("work", "my pass phrase", provider: "custom", binding: customBinding);
        Assert.Equal("my pass phrase", resolver.Resolve("work", provider: "custom", expectedBinding: customBinding).Resolved!.Password);
        Assert.Equal("my pass phrase", resolver.Resolve("customenv", provider: "outlook", expectedBinding: customBinding).Resolved!.Password);

        Assert.Throws<ArgumentException>(() => resolver.StorePassword("main", "   ", provider: "gmail", binding: gmailBinding));
        Assert.Throws<ArgumentException>(() => resolver.StorePassword("work", "   ", provider: "custom", binding: customBinding));
        Assert.Throws<ArgumentException>(() => PasswordResolver.NormalizeAccountName("   "));
    }

    [Fact]
    public void PasswordResolver_ReadPasswordHidden_SupportsBackspaceNoEchoAndControlFiltering()
    {
        var keys = new Queue<ConsoleKeyInfo>(
        [
            new ConsoleKeyInfo('a', ConsoleKey.A, false, false, false),
            new ConsoleKeyInfo('x', ConsoleKey.X, false, false, false),
            new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false),
            new ConsoleKeyInfo('b', ConsoleKey.B, false, false, false),
            new ConsoleKeyInfo(' ', ConsoleKey.Spacebar, false, false, false),
            new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false),
            new ConsoleKeyInfo('c', ConsoleKey.C, false, false, false),
            new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false),
        ]);
        var output = new StringWriter();

        var entered = PasswordResolver.ReadPasswordHidden(() => keys.Dequeue(), output);

        Assert.Equal("ab c", entered);
        Assert.Equal("abc", PasswordResolver.StripSpaces(entered));
        Assert.Equal(Environment.NewLine, output.ToString());
    }

    [Fact]
    public async Task CredentialBinding_EnforcesEndpointMatchRefusesMismatchAndUnbound_AndRebindWorksSafely()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        const string superSecret = "TOP-SECRET-APP-PW-9999";
        var store = new FakeCredentialStore(isAvailable: true);
        var env = new Dictionary<string, string> { ["OTTOZAMPE_PASS_PERSONAL"] = "env-fallback" };
        var resolver = new PasswordResolver(store, name => env.GetValueOrDefault(name));

        var legitAccount = new AccountConfig { Name = "personal", Provider = "gmail", Username = "me@example.com" };
        var wrongHostAccount = new AccountConfig { Name = "personal", Provider = "custom", Username = "me@example.com", Host = "evil.example.com", Port = 993 };
        var wrongPortAccount = new AccountConfig { Name = "personal", Provider = "custom", Username = "me@example.com", Host = "imap.gmail.com", Port = 1993 };
        var wrongUserAccount = new AccountConfig { Name = "personal", Provider = "gmail", Username = "attacker@example.com" };

        // 1. Unbound stored credential is refused with clear instruction (never prints secret, never silently falls back).
        store.Set("personal", superSecret, binding: null);
        var unboundRes = resolver.Resolve(legitAccount);
        Assert.Null(unboundRes.Resolved);
        Assert.NotNull(unboundRes.ErrorMessage);
        Assert.Contains("--rebind-credentials", unboundRes.ErrorMessage);
        Assert.DoesNotContain(superSecret, unboundRes.ErrorMessage);

        // 2. --rebind-credentials via CliDispatcher: refused without TTY, refused in agent mode, succeeds with TTY without printing secret.
        var cfgPath = Path.Combine(dir, "accounts.json");
        File.WriteAllText(cfgPath, """
            {
              "accounts": [
                { "name": "personal", "provider": "gmail", "username": "Me@example.com" },
                { "name": "work", "provider": "custom", "username": "w@ex.com", "host": "imap.ex.com", "port": 993 }
              ]
            }
            """);

        var (noTtyCode, _, noTtyErr) = await Cli.RunAsync(
            ["--rebind-credentials", "--config", cfgPath],
            isInputRedirected: true, credentialStore: store);
        Assert.Equal(1, noTtyCode);
        Assert.Contains("Interactive terminal required", noTtyErr);
        Assert.Null(store.Get("personal")!.Binding);

        var (agentCode, _, agentErr) = await Cli.RunAsync(
            ["--rebind-credentials"],
            name => name == "OTTOZAMPE_AGENT" ? "1" : null, isInputRedirected: false, credentialStore: store);
        Assert.Equal(2, agentCode);
        Assert.Contains("not allowed in agent mode", agentErr, StringComparison.OrdinalIgnoreCase);

        // Wrong confirmation token or EOF aborts without rebinding.
        var (abortCode, abortOut, _) = await Cli.RunAsync(
            ["--rebind-credentials", "--config", cfgPath],
            isInputRedirected: false, credentialStore: store, stdin: "no\n");
        Assert.Equal(1, abortCode);
        Assert.Null(store.Get("personal")!.Binding);
        Assert.Contains("(unbound) -> imap.gmail.com|993|me@example.com", abortOut);
        Assert.Contains("REBIND 1", abortOut);

        var (okCode, okOut, okErr) = await Cli.RunAsync(
            ["--rebind-credentials", "--config", cfgPath],
            isInputRedirected: false, credentialStore: store, stdin: "REBIND 1\n");
        Assert.Equal(0, okCode);
        Assert.Equal("imap.gmail.com|993|me@example.com", store.Get("personal")!.Binding);
        Assert.Equal(superSecret, store.Get("personal")!.Password);
        Assert.Null(store.Get("work")); // Not stored -> skipped
        Assert.DoesNotContain(superSecret, okOut);
        Assert.DoesNotContain(superSecret, okErr);
        Assert.Contains("(unbound) -> imap.gmail.com|993|me@example.com", okOut);
        Assert.Contains("REBIND 1", okOut);
        Assert.Contains("imap.gmail.com|993|me@example.com", okOut);

        // Already matching bindings need no confirmation and exit 0.
        var (noopCode, noopOut, _) = await Cli.RunAsync(
            ["--rebind-credentials", "--config", cfgPath],
            isInputRedirected: false, credentialStore: store, stdin: "");
        Assert.Equal(0, noopCode);
        Assert.DoesNotContain("REBIND", noopOut);

        // Host change shows old -> new binding and requires REBIND 1.
        var evilCfgPath = Path.Combine(dir, "evil.json");
        File.WriteAllText(evilCfgPath, """
            {
              "accounts": [
                { "name": "personal", "provider": "custom", "username": "me@example.com", "host": "imap.evil.example", "port": 993 }
              ]
            }
            """);
        var (hostAbortCode, hostAbortOut, _) = await Cli.RunAsync(
            ["--rebind-credentials", "--config", evilCfgPath],
            isInputRedirected: false, credentialStore: store, stdin: "");
        Assert.Equal(1, hostAbortCode);
        Assert.Equal("imap.gmail.com|993|me@example.com", store.Get("personal")!.Binding);
        Assert.Contains("imap.gmail.com|993|me@example.com -> imap.evil.example|993|me@example.com", hostAbortOut);
        Assert.Contains("REBIND 1", hostAbortOut);

        // 3. Matching endpoint is accepted.
        var matchRes = resolver.Resolve(legitAccount);
        Assert.NotNull(matchRes.Resolved);
        Assert.Equal(superSecret, matchRes.Resolved!.Password);
        Assert.Equal(PasswordSource.CredentialManager, matchRes.Resolved.Source);

        // 4. Host, port, and username mismatches are each refused with mismatch field named and secret never printed.
        var hostRes = resolver.Resolve(wrongHostAccount);
        Assert.Null(hostRes.Resolved);
        Assert.Contains("host", hostRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(superSecret, hostRes.ErrorMessage!);

        var portRes = resolver.Resolve(wrongPortAccount);
        Assert.Null(portRes.Resolved);
        Assert.Contains("port", portRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(superSecret, portRes.ErrorMessage!);

        var userRes = resolver.Resolve(wrongUserAccount);
        Assert.Null(userRes.Resolved);
        Assert.Contains("username", userRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(superSecret, userRes.ErrorMessage!);

        // 5. Non-default config path detection.
        Assert.True(ConfigLoader.IsNonDefaultConfigPath(cfgPath));
        Assert.False(ConfigLoader.IsNonDefaultConfigPath("accounts.json"));
    }
}
