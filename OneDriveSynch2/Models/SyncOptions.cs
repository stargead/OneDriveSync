namespace OneDriveSynch2.Models;

/// <summary>How the local folder is mirrored to OneDrive.</summary>
public enum SyncMode
{
    /// <summary>Bidirectional, file-by-file sync (local watcher + OneDrive poller).</summary>
    File,

    /// <summary>Periodic password-protected zip backups of the whole local folder.</summary>
    Zip,
}

/// <summary>
/// Resolved configuration for a sync session. Values are merged from
/// <c>appsettings.json</c>, environment variables and command-line arguments,
/// with CLI taking precedence.
/// </summary>
public sealed class SyncOptions
{
    /// <summary>Azure AD application (client) ID of the user's app registration.</summary>
    public required string ClientId { get; init; }

    /// <summary>
    /// Azure AD tenant. Use <c>consumers</c> for personal accounts,
    /// <c>common</c> for personal + work/school, or a specific tenant GUID/domain.
    /// </summary>
    public string TenantId { get; init; } = "consumers";

    /// <summary>Absolute path to the local folder to keep in sync.</summary>
    public required string LocalPath { get; init; }

    /// <summary>Destination folder path in OneDrive, relative to the drive root.</summary>
    public required string OneDrivePath { get; init; }

    /// <summary>Seconds between OneDrive polling cycles.</summary>
    public int OneDrivePollIntervalSeconds { get; init; } = 60;

    /// <summary>
    /// Comma-separated list of local paths to exclude from sync.
    /// Each entry may be absolute or relative to <see cref="LocalPath"/>.
    /// Files inside these paths (and their sub-directories) are ignored by both watchers.
    /// </summary>
    public string ExcludePath { get; init; } = string.Empty;

    /// <summary>Sync mode. Chosen with <c>--mode</c> on the command line only; defaults to file.</summary>
    public SyncMode Mode { get; init; } = SyncMode.File;

    /// <summary>
    /// Zip mode: OneDrive folder (drive-root relative) the backups go to. When empty,
    /// <see cref="OneDrivePath"/> is used.
    /// </summary>
    public string ZipOneDrivePath { get; init; } = string.Empty;

    /// <summary>Zip mode: minutes between backups.</summary>
    public int ZipIntervalMinutes { get; init; } = 120;

    /// <summary>Zip mode: how many backups to keep in the OneDrive folder; older ones are deleted.</summary>
    public int ZipMaxFiles { get; init; } = 30;

    /// <summary>Zip mode: password the backups are encrypted with (AES-256). Required in zip mode.</summary>
    public string ZipPassword { get; init; } = string.Empty;

    /// <summary>
    /// Zip mode: backup file names are <c>{prefix}_yyyyMMdd_HHmmss.zip</c>. Only files matching this
    /// pattern are counted and deleted, so other files in the OneDrive folder are left alone.
    /// </summary>
    public string ZipFilePrefix { get; init; } = "backup";

    /// <summary>Parsed, absolute-normalised exclude paths derived from <see cref="ExcludePath"/>.</summary>
    public IReadOnlyList<string> ExcludePathList =>
        string.IsNullOrWhiteSpace(ExcludePath)
            ? Array.Empty<string>()
            : ExcludePath
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => Path.IsPathRooted(p) ? p : Path.GetFullPath(p, LocalPath))
                .ToList();

    /// <summary>Microsoft Graph scopes required for file sync.</summary>
    public static readonly string[] Scopes = { "Files.ReadWrite", "User.Read", "offline_access" };

    /// <summary>
    /// Validates the resolved options, throwing a descriptive exception when
    /// required values are missing or invalid.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId) ||
            ClientId == "00000000-0000-0000-0000-000000000000")
        {
            throw new InvalidOperationException(
                "Azure AD ClientId is not configured. Set AzureAd:ClientId in appsettings.json.");
        }

        if (string.IsNullOrWhiteSpace(LocalPath))
        {
            throw new InvalidOperationException(
                "LocalPath is not configured. Pass --local or set Sync:LocalPath in appsettings.json.");
        }

        if (!Directory.Exists(LocalPath))
        {
            throw new DirectoryNotFoundException($"Local folder does not exist: '{LocalPath}'.");
        }

        if (Mode == SyncMode.File && string.IsNullOrWhiteSpace(OneDrivePath))
        {
            throw new InvalidOperationException(
                "OneDrivePath is not configured. Pass --remote or set Sync:OneDrivePath in appsettings.json.");
        }

        if (OneDrivePollIntervalSeconds <= 0)
        {
            throw new InvalidOperationException(
                "OneDrivePollIntervalSeconds must be greater than zero.");
        }

        if (Mode == SyncMode.Zip)
            ValidateZip();
    }

    private void ValidateZip()
    {
        if (string.IsNullOrEmpty(ZipPassword))
        {
            throw new InvalidOperationException(
                "Zip mode needs a password. Set Zip:Password in appsettings.json (or appsettings.Local.json), " +
                "or the ONEDRIVESYNCH2_Zip__Password environment variable.");
        }

        if (string.IsNullOrWhiteSpace(ZipOneDrivePath) && string.IsNullOrWhiteSpace(OneDrivePath))
        {
            throw new InvalidOperationException(
                "Zip mode needs a OneDrive folder. Set Zip:OneDrivePath (or Sync:OneDrivePath), or pass --zip-remote.");
        }

        if (ZipIntervalMinutes <= 0)
            throw new InvalidOperationException("Zip:IntervalMinutes must be greater than zero.");

        if (ZipMaxFiles <= 0)
            throw new InvalidOperationException("Zip:MaxFiles must be greater than zero.");

        // Characters Windows and OneDrive reject in file names.
        var invalid = Path.GetInvalidFileNameChars().Concat("\"*:<>?/\\|");
        if (string.IsNullOrWhiteSpace(ZipFilePrefix) || ZipFilePrefix.IndexOfAny(invalid.ToArray()) >= 0)
        {
            throw new InvalidOperationException(
                $"Zip:FilePrefix '{ZipFilePrefix}' is not a valid file name prefix.");
        }
    }

    /// <summary>
    /// Normalizes the OneDrive path to a leading-slash, no-trailing-slash form,
    /// e.g. <c>Documents/Backup/</c> -> <c>/Documents/Backup</c>.
    /// </summary>
    public string NormalizedOneDrivePath() => NormalizeRemotePath(OneDrivePath);

    /// <summary>
    /// Zip mode's destination folder, normalized like <see cref="NormalizedOneDrivePath"/>:
    /// <see cref="ZipOneDrivePath"/>, or <see cref="OneDrivePath"/> when that is empty.
    /// </summary>
    public string NormalizedZipOneDrivePath() =>
        NormalizeRemotePath(string.IsNullOrWhiteSpace(ZipOneDrivePath) ? OneDrivePath : ZipOneDrivePath);

    /// <summary>
    /// True when <see cref="ZipOneDrivePath"/> is set to <see cref="OneDrivePath"/> or a folder
    /// inside it. If file mode also runs on that folder, it downloads the backups into the local
    /// folder, and every later backup then contains all the earlier ones.
    /// </summary>
    public bool ZipBackupsInsideSyncFolder()
    {
        if (string.IsNullOrWhiteSpace(ZipOneDrivePath) || string.IsNullOrWhiteSpace(OneDrivePath))
            return false;

        var sync = NormalizedOneDrivePath();
        var zip = NormalizedZipOneDrivePath();
        return sync == "/" ||
               string.Equals(zip, sync, StringComparison.OrdinalIgnoreCase) ||
               zip.StartsWith(sync + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRemotePath(string path)
    {
        var trimmed = path.Replace('\\', '/').Trim();
        trimmed = "/" + trimmed.Trim('/');
        return trimmed == "/" ? "/" : trimmed.TrimEnd('/');
    }
}
