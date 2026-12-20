using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Graph.Models.ODataErrors;
using OneDriveSynch2.Models;
using OneDriveSynch2.Services;
using Spectre.Console;

// Exit codes: 0=ok, 1=config error, 2=auth error, 3=permission denied,
// 4=dir not found, 5=unexpected, 130=cancelled.
const string version = "2.1";
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
    AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [grey]Shutdown requested — stopping watchers...[/]");
};

if (args.Contains("-h") || args.Contains("--help"))
{
    PrintHelp();
    return 0;
}

AnsiConsole.Write(new FigletText("OneDriveSynch2").Color(Color.Blue));

SyncOptions options;
try
{
    options = BuildOptions(args);
    options.Validate();
}
catch (DirectoryNotFoundException ex)
{
    AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Error:[/] {ex.Message.EscapeMarkup()}");
    return 4;
}
catch (Exception ex)
{
    AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Configuration error:[/] {ex.Message.EscapeMarkup()}");
    return 1;
}

var authService = new AuthService(options);
Microsoft.Graph.GraphServiceClient graph;
try
{
    graph = await authService.CreateClientAsync(cts.Token).ConfigureAwait(false);
}
catch (OperationCanceledException)
{
    return 130;
}
catch (AuthenticationFailedException ex)
{
    AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss}  [red]Authentication failed:[/] {ex.Message.EscapeMarkup()}");
    return 2;
}
catch (Exception ex)
{
    AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Authentication error:[/] {ex.Message.EscapeMarkup()}");
    return 2;
}

AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [grey]Mode: {options.Mode.ToString().ToLowerInvariant()}[/]");

try
{
    if (options.Mode == SyncMode.Zip)
        await new ZipBackupService(graph, options).RunAsync(cts.Token).ConfigureAwait(false);
    else
        await RunFileModeAsync(graph, options, cts.Token).ConfigureAwait(false);
    return 0;
}
catch (OperationCanceledException)
{
    AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [grey]Stopped.[/]");
    return 130;
}
catch (UnauthorizedAccessException ex)
{
    AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Permission denied:[/] {ex.Message.EscapeMarkup()}");
    return 3;
}
catch (ODataError ex)
{
    AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Graph error:[/] {ex.Message.EscapeMarkup()}");
    return 5;
}
catch (Exception ex)
{
    AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Unexpected error:[/] {ex.Message.EscapeMarkup()}");
    return 5;
}

static async Task RunFileModeAsync(
    Microsoft.Graph.GraphServiceClient graph, SyncOptions options, CancellationToken cancellationToken)
{
    // Loaded once, before either service starts, so both see the state left by the previous run:
    // the poller diffs OneDrive against it, the local watcher's startup scan diffs the local folder.
    var startupSnapshot = await OneDriveSnapshot.LoadAsync(OneDriveSnapshot.GetPath(options), cancellationToken)
        .ConfigureAwait(false);

    using var syncLock = new SyncLock();
    await using var localWatcher = new LocalWatcherService(graph, options, syncLock, startupSnapshot);
    await using var oneDrivePoller = new OneDrivePollerService(graph, options, syncLock, startupSnapshot);

    await Task.WhenAll(
        localWatcher.RunAsync(cancellationToken),
        oneDrivePoller.RunAsync(cancellationToken)).ConfigureAwait(false);
}

static SyncOptions BuildOptions(string[] args)
{
    var baseDir = AppContext.BaseDirectory;

    var config = new ConfigurationBuilder()
        .SetBasePath(baseDir)
        .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
        .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false)
        .AddEnvironmentVariables(prefix: "ONEDRIVESYNCH2_")
        .Build();

    var parsed = ParseArgs(args);

    var clientId = parsed.GetValueOrDefault("clientid") ?? config["AzureAd:ClientId"] ?? "";
    var tenant = parsed.GetValueOrDefault("tenant") ?? config["AzureAd:TenantId"] ?? "consumers";
    var localPath = parsed.GetValueOrDefault("local") ?? config["Sync:LocalPath"] ?? "";
    var remotePath = parsed.GetValueOrDefault("remote") ?? config["Sync:OneDrivePath"] ?? "";

    var intervalRaw = parsed.GetValueOrDefault("interval") ?? config["Sync:OneDrivePollIntervalSeconds"];
    var interval = 60;
    if (!string.IsNullOrWhiteSpace(intervalRaw) && int.TryParse(intervalRaw, out var parsedInterval))
        interval = parsedInterval;

    var excludePath = parsed.GetValueOrDefault("exclude") ?? config["Sync:ExcludePath"] ?? string.Empty;

    // The mode comes from the command line only: file mode unless --mode zip is passed.
    var modeRaw = parsed.GetValueOrDefault("mode") ?? "file";
    var mode = modeRaw.Trim().ToLowerInvariant() switch
    {
        "file" => SyncMode.File,
        "zip" => SyncMode.Zip,
        _ => throw new InvalidOperationException($"Unknown mode '{modeRaw}'. Use --mode file or --mode zip."),
    };

    return new SyncOptions
    {
        ClientId = clientId,
        TenantId = string.IsNullOrWhiteSpace(tenant) ? "consumers" : tenant,
        LocalPath = localPath,
        OneDrivePath = remotePath,
        OneDrivePollIntervalSeconds = interval,
        ExcludePath = excludePath,
        Mode = mode,
        ZipOneDrivePath = parsed.GetValueOrDefault("zip-remote") ?? config["Zip:OneDrivePath"] ?? string.Empty,
        ZipIntervalMinutes = ParseInt(
            parsed.GetValueOrDefault("zip-interval") ?? config["Zip:IntervalMinutes"], 120, "Zip:IntervalMinutes"),
        ZipMaxFiles = ParseInt(
            parsed.GetValueOrDefault("zip-max") ?? config["Zip:MaxFiles"], 30, "Zip:MaxFiles"),
        ZipPassword = config["Zip:Password"] ?? string.Empty,
        ZipFilePrefix = string.IsNullOrWhiteSpace(config["Zip:FilePrefix"]) ? "backup" : config["Zip:FilePrefix"]!.Trim(),
    };
}

static int ParseInt(string? raw, int fallback, string name)
{
    if (string.IsNullOrWhiteSpace(raw)) return fallback;
    if (int.TryParse(raw, out var value)) return value;
    throw new InvalidOperationException($"{name} must be a whole number, got '{raw}'.");
}

static Dictionary<string, string> ParseArgs(string[] args)
{
    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["--local"] = "local",
        ["--remote"] = "remote",
        ["--clientid"] = "clientid",
        ["--tenant"] = "tenant",
        ["--interval"] = "interval",
        ["--exclude"] = "exclude",
        ["--mode"] = "mode",
        ["--zip-remote"] = "zip-remote",
        ["--zip-interval"] = "zip-interval",
        ["--zip-max"] = "zip-max",
    };

    for (var i = 0; i < args.Length; i++)
    {
        if (aliases.TryGetValue(args[i], out var key) && i + 1 < args.Length)
        {
            map[key] = args[++i];
        }
    }

    return map;
}

static void PrintHelp()
{
    AnsiConsole.WriteLine("OneDriveSynch2 2.0.0 — OneDrive folder sync or zip backup.");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("Usage: onedrivesynch2 [options]");
    AnsiConsole.WriteLine();
    AnsiConsole.WriteLine("Options:");
    AnsiConsole.WriteLine("  --mode <file|zip>    file: bidirectional file-by-file sync (default).");
    AnsiConsole.WriteLine("                       zip:  periodic password-protected zip backup of the");
    AnsiConsole.WriteLine("                             local folder (password: Zip:Password in appsettings).");
    AnsiConsole.WriteLine("  --local <path>       Local folder to sync / back up.");
    AnsiConsole.WriteLine("  --remote <path>      OneDrive folder (drive-root relative).");
    AnsiConsole.WriteLine("  --clientid <guid>    Azure AD application (client) ID.");
    AnsiConsole.WriteLine("  --tenant <id>        Azure AD tenant (default: consumers).");
    AnsiConsole.WriteLine("  --interval <sec>     File mode: OneDrive poll interval in seconds (default: 60).");
    AnsiConsole.WriteLine("  --exclude <paths>    Comma-separated local paths to exclude.");
    AnsiConsole.WriteLine("  --zip-remote <path>  Zip mode: OneDrive folder for the backups (default: --remote).");
    AnsiConsole.WriteLine("  --zip-interval <min> Zip mode: minutes between backups (default: 120).");
    AnsiConsole.WriteLine("  --zip-max <n>        Zip mode: backups to keep on OneDrive (default: 30).");
    AnsiConsole.WriteLine("  -h, --help           Show this help.");
}
