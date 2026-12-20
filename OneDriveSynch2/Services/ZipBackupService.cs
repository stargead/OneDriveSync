using System.Globalization;
using System.Text.RegularExpressions;
using ICSharpCode.SharpZipLib.Zip;
using Microsoft.Graph;
using Microsoft.Graph.Drives.Item.Items.Item.CreateUploadSession;
using Microsoft.Graph.Models;
using Microsoft.Graph.Models.ODataErrors;
using OneDriveSynch2.Models;
using Spectre.Console;

namespace OneDriveSynch2.Services;

/// <summary>
/// Zip mode: every <see cref="SyncOptions.ZipIntervalMinutes"/>, packs the whole local folder into
/// one AES-256 password-protected zip, uploads it to the OneDrive folder, then deletes the oldest
/// backups beyond <see cref="SyncOptions.ZipMaxFiles"/>. One-way: nothing is ever downloaded.
/// </summary>
public sealed class ZipBackupService
{
    private const string TimestampFormat = "yyyyMMdd_HHmmss";

    // Graph requires upload slices to be a multiple of 320 KiB; this is 10 MiB.
    private const int UploadSliceSize = 32 * 320 * 1024;

    // After a failed backup, try again sooner than a full interval.
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(10);

    private readonly record struct Backup(string Id, string Name, DateTime Timestamp);

    private readonly record struct ZipResult(int FileCount, int SkippedCount);

    private readonly GraphServiceClient _graph;
    private readonly SyncOptions _options;
    private readonly Regex _backupName;
    private readonly string _tempDir;

    private string? _driveId;
    private string _remoteRoot = "/";

    public ZipBackupService(GraphServiceClient graph, SyncOptions options)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _backupName = new Regex(
            $@"^{Regex.Escape(options.ZipFilePrefix)}_(\d{{8}}_\d{{6}})\.zip$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        _tempDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OneDriveSync",
            "zip-tmp");
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _driveId = await GetDriveIdAsync(cancellationToken).ConfigureAwait(false);
        _remoteRoot = _options.NormalizedZipOneDrivePath();
        var interval = TimeSpan.FromMinutes(_options.ZipIntervalMinutes);

        AnsiConsole.MarkupLine(
            $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [green]Zip backup active[/] every {FormatInterval(interval)}: " +
            $"{_options.LocalPath.EscapeMarkup()} -> {_remoteRoot.EscapeMarkup()}, keeping the newest {_options.ZipMaxFiles}");

        if (_options.ZipBackupsInsideSyncFolder())
        {
            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Warning:[/] Zip:OneDrivePath {_remoteRoot.EscapeMarkup()} is inside " +
                $"Sync:OneDrivePath {_options.NormalizedOneDrivePath().EscapeMarkup()}. If file mode also runs, it downloads the " +
                "backups into the local folder and every new backup then contains all the earlier ones.");
        }

        try
        {
            var delay = await GetInitialDelayAsync(interval, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                if (delay > TimeSpan.Zero)
                {
                    AnsiConsole.MarkupLine(
                        $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [grey]Next backup at {DateTime.Now + delay:dd-MM-yyyy HH:mm:ss}[/]");
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                var started = DateTime.Now;
                try
                {
                    await BackupOnceAsync(started, cancellationToken).ConfigureAwait(false);
                    delay = started + interval - DateTime.Now; // Start-to-start, so backups do not drift.
                    if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    delay = interval < RetryDelay ? interval : RetryDelay;
                    AnsiConsole.MarkupLine(
                        $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Zip backup failed:[/] {ex.Message.EscapeMarkup()} — retrying in {FormatInterval(delay)}");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }

    /// <summary>
    /// Picks up the schedule from the newest backup already on OneDrive, so restarting the app
    /// does not add a backup on every start.
    /// </summary>
    private async Task<TimeSpan> GetInitialDelayAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        List<Backup> backups;
        try
        {
            backups = await ListBackupsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Could not list existing backups:[/] {ex.Message.EscapeMarkup()} — backing up now.");
            return TimeSpan.Zero;
        }

        if (backups.Count == 0) return TimeSpan.Zero;

        var latest = backups[^1];
        AnsiConsole.MarkupLine(
            $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [grey]Latest backup on OneDrive: {latest.Name.EscapeMarkup()} ({backups.Count} in total)[/]");

        var due = latest.Timestamp + interval - DateTime.Now;
        if (due < TimeSpan.Zero) return TimeSpan.Zero;
        return due > interval ? interval : due; // A backup "from the future" (clock change) waits one interval at most.
    }

    private async Task BackupOnceAsync(DateTime started, CancellationToken cancellationToken)
    {
        var name = $"{_options.ZipFilePrefix}_{started.ToString(TimestampFormat, CultureInfo.InvariantCulture)}.zip";
        Directory.CreateDirectory(_tempDir);
        var tempPath = Path.Combine(_tempDir, $"{name}.{Guid.NewGuid():N}.tmp");

        // DeleteOnClose: the temporary zip goes away however this method exits.
        await using var zipFile = new FileStream(
            tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 81920, FileOptions.DeleteOnClose);

        AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [grey]Creating {name.EscapeMarkup()}...[/]");
        var result = WriteZip(zipFile, cancellationToken);

        if (result.FileCount == 0)
        {
            // Most likely an unmounted or wiped folder. Uploading empty backups would, after
            // MaxFiles intervals, rotate every real backup out of OneDrive.
            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Backup skipped[/] — no files found in {_options.LocalPath.EscapeMarkup()}.");
            return;
        }

        zipFile.Position = 0;
        AnsiConsole.MarkupLine(
            $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [grey]Uploading {name.EscapeMarkup()} ({FormatSize(zipFile.Length)}, {result.FileCount} file(s))...[/]");
        await UploadAsync(zipFile, CombineRemote(_remoteRoot, name), cancellationToken).ConfigureAwait(false);

        var skipped = result.SkippedCount > 0 ? $" [yellow]{result.SkippedCount} skipped[/]" : string.Empty;
        AnsiConsole.MarkupLine(
            $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [green]Backup uploaded[/] {name.EscapeMarkup()} ({FormatSize(zipFile.Length)}, {result.FileCount} file(s)){skipped}");

        // Separate from the backup itself: a failed cleanup must not trigger a retry backup.
        try
        {
            await DeleteOldBackupsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Could not delete old backups:[/] {ex.Message.EscapeMarkup()} — will retry after the next backup.");
        }
    }

    // ---- Zip --------------------------------------------------------------

    /// <summary>
    /// Writes every file under the local folder (minus excluded paths) into an AES-256 encrypted
    /// zip. Files or folders that cannot be read are skipped with a warning.
    /// </summary>
    private ZipResult WriteZip(Stream output, CancellationToken cancellationToken)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_options.LocalPath));
        // The temp folder sits inside the local folder when that is e.g. the home directory:
        // never zip the zip being written.
        var skipRoots = _options.ExcludePathList.Append(_tempDir).ToList();
        var buffer = new byte[81920];
        var fileCount = 0;
        var skippedCount = 0;

        using var zip = new ZipOutputStream(output) { IsStreamOwner = false, Password = _options.ZipPassword };
        zip.SetLevel(6);

        var pendingDirs = new Stack<string>();
        pendingDirs.Push(root);
        while (pendingDirs.TryPop(out var dir))
        {
            cancellationToken.ThrowIfCancellationRequested();

            FileInfo[] files;
            DirectoryInfo[] subdirs;
            try
            {
                var dirInfo = new DirectoryInfo(dir);
                files = dirInfo.GetFiles();
                subdirs = dirInfo.GetDirectories();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skippedCount++;
                AnsiConsole.MarkupLine(
                    $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Zip skipped folder[/] {Path.GetRelativePath(root, dir).EscapeMarkup()}: {ex.Message.EscapeMarkup()}");
                continue;
            }

            foreach (var subdir in subdirs)
            {
                // Directory links are not followed: they can loop back into the tree.
                if (!IsUnderAny(subdir.FullName, skipRoots) && (subdir.Attributes & FileAttributes.ReparsePoint) == 0)
                    pendingDirs.Push(subdir.FullName);
            }

            foreach (var file in files)
            {
                if (IsUnderAny(file.FullName, skipRoots)) continue;
                var relative = Path.GetRelativePath(root, file.FullName);

                // Open before PutNextEntry so an unreadable file leaves no half-written entry.
                FileStream source;
                try
                {
                    source = new FileStream(
                        file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skippedCount++;
                    AnsiConsole.MarkupLine(
                        $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Zip skipped[/] {relative.EscapeMarkup()}: {ex.Message.EscapeMarkup()}");
                    continue;
                }

                using (source)
                {
                    var length = source.Length;
                    zip.PutNextEntry(new ZipEntry(ZipEntry.CleanName(relative))
                    {
                        DateTime = file.LastWriteTime,
                        Size = length,
                        AESKeySize = 256,
                    });
                    CopyExactly(source, zip, length, buffer, relative, cancellationToken);
                    zip.CloseEntry();
                }

                fileCount++;
            }
        }

        zip.Finish();
        return new ZipResult(fileCount, skippedCount);
    }

    /// <summary>
    /// Copies the first <paramref name="length"/> bytes: a file still being appended to (a log,
    /// say) is captured as it was when opened, and the entry size stays correct.
    /// </summary>
    private static void CopyExactly(
        Stream source, Stream destination, long length, byte[] buffer, string name, CancellationToken cancellationToken)
    {
        var remaining = length;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0)
                throw new IOException($"'{name}' got shorter while it was being zipped.");
            destination.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    // ---- OneDrive ---------------------------------------------------------

    private async Task UploadAsync(Stream content, string remotePath, CancellationToken cancellationToken)
    {
        var body = new CreateUploadSessionPostRequestBody
        {
            Item = new DriveItemUploadableProperties
            {
                AdditionalData = new Dictionary<string, object>
                {
                    ["@microsoft.graph.conflictBehavior"] = "replace",
                },
            },
        };

        var session = await _graph.Drives[_driveId].Root
            .ItemWithPath(remotePath)
            .CreateUploadSession
            .PostAsync(body, cancellationToken: cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("OneDrive did not open an upload session.");

        var uploadTask = new LargeFileUploadTask<DriveItem>(session, content, UploadSliceSize, _graph.RequestAdapter);
        var result = await uploadTask.UploadAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.UploadSucceeded)
            throw new IOException($"Upload of {remotePath} did not complete.");
    }

    private async Task DeleteOldBackupsAsync(CancellationToken cancellationToken)
    {
        var backups = await ListBackupsAsync(cancellationToken).ConfigureAwait(false);
        var excess = backups.Count - _options.ZipMaxFiles;
        for (var i = 0; i < excess; i++)
        {
            await _graph.Drives[_driveId].Items[backups[i].Id]
                .DeleteAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Deleted old backup[/] {backups[i].Name.EscapeMarkup()}");
        }
    }

    /// <summary>
    /// The backups in the OneDrive folder, oldest first. Only files named like this service's
    /// backups count, so anything else in the folder is never deleted.
    /// </summary>
    private async Task<List<Backup>> ListBackupsAsync(CancellationToken cancellationToken)
    {
        var backups = new List<Backup>();
        var folder = await TryGetRemoteItemAsync(_remoteRoot, cancellationToken).ConfigureAwait(false);
        if (folder?.Id is null) return backups; // Folder not created yet.

        var children = _graph.Drives[_driveId].Items[folder.Id].Children;
        var page = await children.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        while (page?.Value is not null)
        {
            foreach (var item in page.Value)
            {
                if (item.File is null || item.Id is null || item.Name is null) continue;

                var match = _backupName.Match(item.Name);
                if (match.Success && DateTime.TryParseExact(
                        match.Groups[1].Value, TimestampFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var timestamp))
                {
                    backups.Add(new Backup(item.Id, item.Name, timestamp));
                }
            }

            if (string.IsNullOrEmpty(page.OdataNextLink)) break;
            page = await children.WithUrl(page.OdataNextLink)
                .GetAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        backups.Sort((a, b) =>
        {
            var byTime = a.Timestamp.CompareTo(b.Timestamp);
            return byTime != 0 ? byTime : string.CompareOrdinal(a.Name, b.Name);
        });
        return backups;
    }

    private async Task<DriveItem?> TryGetRemoteItemAsync(string remotePath, CancellationToken cancellationToken)
    {
        try
        {
            if (remotePath == "/")
            {
                return await _graph.Drives[_driveId].Root
                    .GetAsync(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }

            return await _graph.Drives[_driveId].Root
                .ItemWithPath(remotePath)
                .GetAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ODataError ex) when (ex.ResponseStatusCode == 404)
        {
            return null;
        }
    }

    private async Task<string> GetDriveIdAsync(CancellationToken cancellationToken)
    {
        var drive = await _graph.Me.Drive
            .GetAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (drive?.Id is null)
            throw new InvalidOperationException("Could not resolve the signed-in user's OneDrive.");

        return drive.Id;
    }

    // ---- Helpers ----------------------------------------------------------

    /// <summary>True if <paramref name="path"/> is one of <paramref name="roots"/> or inside one.</summary>
    private static bool IsUnderAny(string path, IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                (path.Length == root.Length || path[root.Length] == Path.DirectorySeparatorChar))
                return true;
        }
        return false;
    }

    private static string CombineRemote(string root, string name) =>
        root == "/" ? $"/{name}" : $"{root.TrimEnd('/')}/{name}";

    private static string FormatInterval(TimeSpan interval)
    {
        var hours = (int)interval.TotalHours;
        if (hours == 0) return $"{interval.Minutes}m";
        return interval.Minutes == 0 ? $"{hours}h" : $"{hours}h {interval.Minutes}m";
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.##} {units[unit]}";
    }
}
