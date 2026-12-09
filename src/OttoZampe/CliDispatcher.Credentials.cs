using OttoZampe;

public static partial class CliDispatcher
{
    private static int RunSetPassword(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (string.IsNullOrWhiteSpace(cli.SetPasswordAccount))
        {
            ctx.Ui.WriteError("Account name cannot be empty.");
            return 1;
        }

        if (!resolver.IsStoreAvailable)
        {
            var envVar = ConfigLoader.PasswordEnvVarName(cli.SetPasswordAccount);
            ctx.Ui.WriteError($"Windows Credential Manager is only available on Windows. Set environment variable {envVar} instead.");
            return 1;
        }

        if (!TryLoadAccounts(cli.ConfigPath, ctx.Ui, out var configuredAccounts))
            return 1;

        var matched = FindAccount(configuredAccounts, cli.SetPasswordAccount);
        if (matched is null)
        {
            ctx.Ui.WriteError($"Account '{cli.SetPasswordAccount}' not found in '{cli.ConfigPath}'.");
            return 1;
        }

        if (ctx.InputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required to read password without echo.");
            return 1;
        }

        ctx.Ui.WritePasswordPrompt(matched.Name);
        var rawPassword = PasswordResolver.ReadPasswordHidden(() => Console.ReadKey(intercept: true), ctx.OutWriter);

        try
        {
            resolver.StorePassword(matched, rawPassword);
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError($"Failed to store credential: {ex.Message}", ex);
            return 1;
        }

        ctx.Ui.WriteSuccess($"Stored credential for '{PasswordResolver.NormalizeAccountName(matched.Name)}' (bound to {PasswordResolver.ComputeBinding(matched)}).");
        return 0;
    }

    private static int RunDeletePassword(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (string.IsNullOrWhiteSpace(cli.DeletePasswordAccount))
        {
            ctx.Ui.WriteError("Account name cannot be empty.");
            return 1;
        }

        if (!resolver.IsStoreAvailable)
        {
            ctx.Ui.WriteError("Windows Credential Manager is only available on Windows.");
            return 1;
        }

        if (ctx.InputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required to delete stored credential.");
            return 1;
        }

        try
        {
            var normalized = PasswordResolver.NormalizeAccountName(cli.DeletePasswordAccount);
            var deleted = resolver.DeletePassword(normalized);
            if (deleted)
                ctx.Ui.WriteSuccess($"Deleted stored credential for '{normalized}'.");
            else
                ctx.Ui.WriteInfo($"No stored credential found for '{normalized}'.");
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError($"Failed to delete credential: {ex.Message}", ex);
            return 1;
        }
    }

    private static int RunListPasswords(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (!TryLoadAccounts(cli.ConfigPath, ctx.Ui, out var configuredAccounts))
            return 1;

        if (!resolver.IsStoreAvailable)
            ctx.Ui.WriteWarning("Windows Credential Manager is not available on this OS.");

        try
        {
            var entries = configuredAccounts
                .Select(account => (account.Name, resolver.HasStoredPassword(account.Name)))
                .ToList();
            ctx.Ui.WritePasswordList(entries);
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError($"Failed to query credentials: {ex.Message}", ex);
            return 1;
        }
    }

    private static int RunRebindCredentials(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (!resolver.IsStoreAvailable)
        {
            ctx.Ui.WriteError("Windows Credential Manager is only available on Windows.");
            return 1;
        }

        if (ctx.InputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required to rebind stored credentials.");
            return 1;
        }

        if (!TryLoadAccounts(cli.ConfigPath, ctx.Ui, out var configuredAccounts))
            return 1;

        try
        {
            var pendingRebinds = new List<(AccountConfig Account, string Normalized, string? OldBinding, string NewBinding)>();
            foreach (var account in configuredAccounts)
            {
                var normalized = PasswordResolver.NormalizeAccountName(account.Name);
                var (hasCredential, storedBinding, targetBinding) = resolver.InspectBinding(account);
                if (!hasCredential)
                {
                    ctx.Ui.WriteInfo($"No stored credential found for '{normalized}'; skipped.");
                    continue;
                }
                if (string.Equals(storedBinding, targetBinding, StringComparison.Ordinal))
                {
                    ctx.Ui.WriteInfo($"Credential for '{normalized}' is already bound to {targetBinding}; unchanged.");
                    continue;
                }
                pendingRebinds.Add((account, normalized, storedBinding, targetBinding));
            }

            if (pendingRebinds.Count == 0)
            {
                ctx.Ui.WriteInfo("No credentials need rebinding.");
                return 0;
            }

            ctx.Ui.WriteRebindPreview(pendingRebinds.Select(r => (r.Normalized, r.OldBinding, r.NewBinding)).ToList());
            var expectedToken = $"REBIND {pendingRebinds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            if (!ConfirmTyped(ctx.Ui, ctx.InReader, expectedToken))
                return 1;

            foreach (var (account, normalized, _, _) in pendingRebinds)
            {
                var (_, binding) = resolver.RebindCredential(account);
                ctx.Ui.WriteSuccess($"Rebound credential for '{normalized}' to {binding}.");
            }
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError($"Failed to rebind credentials: {ex.Message}", ex);
            return 1;
        }
    }
}
