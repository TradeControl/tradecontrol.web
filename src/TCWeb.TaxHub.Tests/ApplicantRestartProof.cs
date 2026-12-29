using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TradeControl.Web.Tenancy;

internal sealed record ApplicantRestartTicket(string Token, string Cookie);

internal static class ApplicantRestartProof
{
    private const string ChildCommand = "--commercial-invitation-restart-child";
    private const string KeyDirectoryPrefix = "tc-applicant-restart-";

    public static async Task RunAsync(string database, string instance, Guid invitation)
    {
        var keys = Directory.CreateTempSubdirectory(KeyDirectoryPrefix);
        try
        {
            var ticket = await RunChildAsync("redeem", database, instance, keys, invitation.ToString("D"));
            _ = await RunChildAsync("verify", database, instance, keys, ticket);
        }
        finally
        {
            foreach (var file in keys.EnumerateFiles())
                file.Delete();
            keys.Delete();
        }
    }

    public static async Task<bool> TryRunChildAsync(string[] args)
    {
        if (args.FirstOrDefault() != ChildCommand)
            return false;
        if (args.Length != 5)
            throw new InvalidOperationException("Invalid applicant restart test arguments.");

        var keys = new DirectoryInfo(Path.GetFullPath(args[4]));
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!keys.Exists || !keys.Name.StartsWith(KeyDirectoryPrefix, StringComparison.Ordinal)
            || !string.Equals(keys.Parent?.FullName, tempRoot, comparison)
            || keys.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Use a disposable restart key directory in the local temporary directory.");

        var connection = SqlApplicantInvitationStoreTests.LocalConnection(args[2], args[3]);
        var store = new SqlApplicantInvitationStore(connection, "local", args[3]);
        var provider = DataProtectionProvider.Create(keys, options =>
        {
            options.SetApplicationName("TradeControl.Applicant.RestartProof");
            if (OperatingSystem.IsWindows())
                options.ProtectKeysWithDpapi();
        });
        var input = await Console.In.ReadToEndAsync();
        switch (args[1])
        {
            case "redeem":
                var ticket = await PlatformHostPipelineTests.RedeemForRestartAsync(store, provider, Guid.Parse(input));
                await Console.Out.WriteAsync(JsonSerializer.Serialize(ticket));
                break;
            case "verify":
                var previous = JsonSerializer.Deserialize<ApplicantRestartTicket>(input)
                    ?? throw new InvalidOperationException("The restart test did not receive a ticket.");
                await PlatformHostPipelineTests.VerifyAfterRestartAsync(store, provider, previous);
                break;
            default:
                throw new InvalidOperationException("Invalid applicant restart test phase.");
        }
        return true;
    }

    private static async Task<string> RunChildAsync(string phase, string database, string instance,
        DirectoryInfo keys, string input)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
                 {
                     typeof(ApplicantRestartProof).Assembly.Location, ChildCommand, phase, database, instance, keys.FullName
                 })
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Unable to start the restart test child.");
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            await child.StandardInput.WriteAsync(input);
            child.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await child.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }

        await errors;
        if (child.ExitCode != 0)
            throw new InvalidOperationException($"The applicant restart test failed during {phase} (exit {child.ExitCode}).");
        return await output;
    }
}
