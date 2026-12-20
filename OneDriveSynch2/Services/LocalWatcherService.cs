using System.Threading.Channels;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Graph.Models.ODataErrors;
using OneDriveSynch2.Models;
using Spectre.Console;

namespace OneDriveSynch2.Services;

/// <summary>
/// Watches the local folder tree and propagates changes to OneDrive. File-system
/// events are debounced and funnelled through a <see cref="Channel{T}"/>, then
/// processed one at a time under the shared <see cref="SyncLock"/>.
/// </summary>
public sealed class LocalWatcherService : IAsyncDisposable
{
    private const long SimpleUploadMaxBytes = 4 * 1024 * 1024;
    private const int LockedFileMaxRetries = 5;
    private static readonly TimeSpan LockedFileRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(500);

    // Timestamp comparisons tolerate small clock/metadata skew between local and remote.
    private static readonly TimeSpan TimestampTolerance = TimeSpan.FromSeconds(2);

    private enum LocalEventType { Created, Changed, Renamed, Deleted, DeletedWhileStopped }

    /// <param name="Expected">
    /// For <see cref="LocalEventType.DeletedWhileStopped"/>: the OneDrive item as last synced.
    /// The remote copy is only deleted if it still matches.
    /// </param>
    private readonly record struct LocalFileEvent(
        LocalEventType Type, string Path, string? OldPath = null, SnapshotEntry? Expected = null);

    private readonly GraphServiceClient _graph;
    private readonly SyncOptions _options;
    private readonly SyncLock _syncLock;
    private readonly OneDriveSnapshot _startupSnapshot;

    private readonly Channel<LocalFileEvent> _channel =
        System.Threading.Channels.Channel.CreateUnbounded<LocalFileEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

    private readonly Lock _debounceGate = new();
    private readonly Dictionary<string, CancellationTokenSource> _debounceTimers =
        new(StringComparer.OrdinalIgnoreCase);

    private FileSystemWatcher? _watcher;
    private string? _driveId;
    private string _remoteRoot = "/";

    /// <param name="startupSnapshot">
    /// The OneDrive snapshot persisted by the previous run: the last known synced state, used by
    /// the startup scan to find local changes made while the app was not running.
    /// </param>
    public LocalWatcherService(
        GraphServiceClient graph, SyncOptions options, SyncLock syncLock, OneDriveSnapshot startupSnapshot)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _syncLock = syncLock ?? throw new ArgumentNullException(nameof(syncLock));
        _startupSnapshot = startupSnapshot ?? throw new ArgumentNullException(nameof(startupSnapshot));
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _driveId = await GetDriveIdAsync(cancellationToken).ConfigureAwait(false);
        _remoteRoot = _options.NormalizedOneDrivePath();

        _watcher = new FileSystemWatcher(_options.LocalPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                           NotifyFilters.LastWrite | NotifyFilters.Size,
        };

        _watcher.Created += OnCreated;
        _watcher.Changed += OnChanged;
        _watcher.Renamed += OnRenamed;
        _watcher.Deleted += OnDeleted;
        _watcher.Error += OnError;
        _watcher.EnableRaisingEvents = true;

        AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [green]Local watcher active[/] on {_options.LocalPath.EscapeMarkup()}");

        // Scan after the watcher is live so nothing changed during the scan slips through.
        // A file queued by both is harmless: uploads compare timestamps first.
        EnqueueStartupScan();

        try
        {
            await foreach (var evt in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                using (await _syncLock.AcquireAsync(cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        await ProcessEventAsync(evt, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AnsiConsole.MarkupLine(
                            $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Local sync failed[/] {evt.Path.EscapeMarkup()}: {ex.Message.EscapeMarkup()}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown.
        }
    }

    private Task ProcessEventAsync(LocalFileEvent evt, CancellationToken cancellationToken) => evt.Type switch
    {
        LocalEventType.Created or LocalEventType.Changed => ProcessUploadAsync(evt.Path, cancellationToken),
        LocalEventType.Renamed => ProcessRenameAsync(evt.OldPath!, evt.Path, cancellationToken),
        LocalEventType.Deleted => ProcessDeleteAsync(evt.Path, cancellationToken),
        LocalEventType.DeletedWhileStopped => ProcessDeletedWhileStoppedAsync(evt.Path, evt.Expected!, cancellationToken),
        _ => Task.CompletedTask,
    };

    // ---- Startup scan -----------------------------------------------------

    /// <summary>
    /// Catches up on local changes made while the app was not running, which the
    /// <see cref="FileSystemWatcher"/> never saw. Compares the local tree with the snapshot of the
    /// last sync and queues: an upload check for every file that is new or whose timestamp no
    /// longer matches, and a remote delete for every file that was synced but is now missing.
    /// </summary>
    private void EnqueueStartupScan()
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_options.LocalPath));
        var unreadableDirs = new List<string>();
        var localFileCount = 0;
        var toCheck = 0;

        var pendingDirs = new Stack<string>();
        pendingDirs.Push(root);
        while (pendingDirs.TryPop(out var dir))
        {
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
                // Remember it: files we cannot see must not be mistaken for deleted ones.
                unreadableDirs.Add(dir);
                AnsiConsole.MarkupLine(
                    $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Startup scan skipped[/] {Relative(dir).EscapeMarkup()}: {ex.Message.EscapeMarkup()}");
                continue;
            }

            foreach (var subdir in subdirs)
            {
                // Directory links are not followed: they can loop back into the tree.
                if (!IsExcluded(subdir.FullName) && (subdir.Attributes & FileAttributes.ReparsePoint) == 0)
                    pendingDirs.Push(subdir.FullName);
            }

            foreach (var file in files)
            {
                if (IsExcluded(file.FullName)) continue;
                localFileCount++;

                if (_startupSnapshot.ByPath.TryGetValue(Relative(file.FullName), out var entry) &&
                    (file.LastWriteTimeUtc - entry.LastModified.UtcDateTime).Duration() <= TimestampTolerance)
                    continue; // Unchanged since the last sync; any OneDrive-side change is the poller's job.

                _channel.Writer.TryWrite(new LocalFileEvent(LocalEventType.Changed, file.FullName));
                toCheck++;
            }
        }

        var missing = new List<(string LocalPath, SnapshotEntry Entry)>();
        foreach (var entry in _startupSnapshot.ByPath.Values)
        {
            if (!entry.LocalPresent) continue; // Never synced down, so not a local delete.

            var localPath = Path.Combine(root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (IsExcluded(localPath) || IsUnderAny(localPath, unreadableDirs) || File.Exists(localPath))
                continue;

            missing.Add((localPath, entry));
        }

        if (missing.Count > 0 && localFileCount == 0)
        {
            // An empty folder more likely means an unmounted drive or a wiped disk than a
            // deliberate "delete everything", so refuse to mirror that to OneDrive.
            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Local folder is empty[/] but {missing.Count} file(s) were synced before — not deleting them from OneDrive. Delete them on OneDrive yourself if that is intended.");
            missing.Clear();
        }

        foreach (var (localPath, entry) in missing)
            _channel.Writer.TryWrite(new LocalFileEvent(LocalEventType.DeletedWhileStopped, localPath, Expected: entry));

        AnsiConsole.MarkupLine(
            $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [grey]Startup scan: {localFileCount} local file(s), {toCheck} new or changed, {missing.Count} deleted while stopped.[/]");
    }

    // ---- Event handlers ---------------------------------------------------

    private void OnCreated(object sender, FileSystemEventArgs e)
    {
        if (!IsExcluded(e.FullPath))
            Debounce(new LocalFileEvent(LocalEventType.Created, e.FullPath));
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (!IsExcluded(e.FullPath))
            Debounce(new LocalFileEvent(LocalEventType.Changed, e.FullPath));
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        // Renames are not debounced — they carry both old and new paths and must
        // be applied as a single PATCH/move.
        CancelDebounce(e.OldFullPath);
        CancelDebounce(e.FullPath);
        if (!IsExcluded(e.OldFullPath) && !IsExcluded(e.FullPath))
            _channel.Writer.TryWrite(new LocalFileEvent(LocalEventType.Renamed, e.FullPath, e.OldFullPath));
    }

    private void OnDeleted(object sender, FileSystemEventArgs e)
    {
        CancelDebounce(e.FullPath);
        if (!IsExcluded(e.FullPath))
            _channel.Writer.TryWrite(new LocalFileEvent(LocalEventType.Deleted, e.FullPath));
    }

    private void OnError(object sender, ErrorEventArgs e) =>
        AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Local watcher error:[/] {e.GetException().Message.EscapeMarkup()}");

    /// <summary>
    /// Coalesces rapid Created/Changed events on the same path into a single enqueue
    /// after a quiet period, so a file being written incrementally is only synced once.
    /// </summary>
    private void Debounce(LocalFileEvent evt)
    {
        CancellationTokenSource cts;
        lock (_debounceGate)
        {
            if (_debounceTimers.TryGetValue(evt.Path, out var existing))
            {
                existing.Cancel();
                existing.Dispose();
            }

            cts = new CancellationTokenSource();
            _debounceTimers[evt.Path] = cts;
        }

        _ = Task.Delay(DebounceInterval, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;

            lock (_debounceGate)
            {
                if (_debounceTimers.TryGetValue(evt.Path, out var current) && current == cts)
                    _debounceTimers.Remove(evt.Path);
            }

            _channel.Writer.TryWrite(evt);
            cts.Dispose();
        }, TaskScheduler.Default);
    }

    private void CancelDebounce(string path)
    {
        lock (_debounceGate)
        {
            if (_debounceTimers.Remove(path, out var existing))
            {
                existing.Cancel();
                existing.Dispose();
            }
        }
    }

    // ---- Processing -------------------------------------------------------

    private async Task ProcessUploadAsync(string localPath, CancellationToken cancellationToken)
    {
        if (Directory.Exists(localPath))
            return; // Directories are created implicitly when their files upload.

        if (!File.Exists(localPath))
            return; // Removed between the event and processing.

        if (!await WaitForUnlockedAsync(localPath, cancellationToken).ConfigureAwait(false))
        {
            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Skipped (locked)[/] {Relative(localPath).EscapeMarkup()} after {LockedFileMaxRetries} retries.");
            return;
        }

        var info = new FileInfo(localPath);
        if (!info.Exists) return;

        var remotePath = RemotePathFor(localPath);
        var remoteItem = await TryGetRemoteItemAsync(remotePath, cancellationToken).ConfigureAwait(false);

        if (remoteItem is not null)
        {
            var remoteModified = remoteItem.LastModifiedDateTime?.UtcDateTime;
            if (remoteModified is null)
            {
                await UploadAsync(localPath, remotePath, info, cancellationToken).ConfigureAwait(false);
                return;
            }

            var diff = info.LastWriteTimeUtc - remoteModified.Value;
            if (diff > TimestampTolerance)
            {
                await UploadAsync(localPath, remotePath, info, cancellationToken).ConfigureAwait(false);
            }
            else if (diff < -TimestampTolerance)
            {
                AnsiConsole.MarkupLine(
                    $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]CONFLICT[/] {Relative(localPath).EscapeMarkup()} — OneDrive copy is newer; not uploading.");
            }
            // else: within tolerance -> identical, skip.
        }
        else
        {
            await UploadAsync(localPath, remotePath, info, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ProcessRenameAsync(string oldPath, string newPath, CancellationToken cancellationToken)
    {
        // FileSystemWatcher fires Renamed for directories too; for a directory rename the
        // child items move with it server-side once the parent moves, so the same PATCH
        // logic applies whether the path is a file or a folder.
        var oldRemotePath = RemotePathFor(oldPath);
        var oldItem = await TryGetRemoteItemAsync(oldRemotePath, cancellationToken).ConfigureAwait(false);

        if (oldItem is null)
        {
            // Nothing to move on the remote — treat the destination as a fresh create.
            await ProcessUploadAsync(newPath, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (IsInsideLocalRoot(newPath))
        {
            var newRelative = Relative(newPath);
            var newName = Path.GetFileName(newPath);
            var newRemoteParent = RemoteParentPath(newRelative);

            var patch = new DriveItem
            {
                Name = newName,
                ParentReference = new ItemReference
                {
                    Path = $"/drives/{_driveId}/root:{newRemoteParent}",
                },
            };

            await _graph.Drives[_driveId].Items[oldItem.Id!]
                .PatchAsync(patch, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [cyan]Moved[/] {Relative(oldPath).EscapeMarkup()} -> {newRelative.EscapeMarkup()}");
        }
        else
        {
            await _graph.Drives[_driveId].Items[oldItem.Id!]
                .DeleteAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Deleted remote[/] {Relative(oldPath).EscapeMarkup()} (moved outside watched folder).");
        }
    }

    private async Task ProcessDeleteAsync(string localPath, CancellationToken cancellationToken)
    {
        var remotePath = RemotePathFor(localPath);
        var item = await TryGetRemoteItemAsync(remotePath, cancellationToken).ConfigureAwait(false);
        if (item is null) return; // Already gone.

        await _graph.Drives[_driveId].Items[item.Id!]
            .DeleteAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        AnsiConsole.MarkupLine($"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Deleted remote[/] {Relative(localPath).EscapeMarkup()}");
    }

    private async Task ProcessDeletedWhileStoppedAsync(
        string localPath, SnapshotEntry expected, CancellationToken cancellationToken)
    {
        // Recreated since the scan (or restored by the poller): it is no longer a delete.
        if (File.Exists(localPath) || Directory.Exists(localPath))
            return;

        var item = await TryGetRemoteItemAsync(RemotePathFor(localPath), cancellationToken).ConfigureAwait(false);
        if (item is null) return; // Already gone, or moved on OneDrive.

        var remoteModified = item.LastModifiedDateTime ?? DateTimeOffset.MinValue;
        if (!string.Equals(item.Id, expected.Id, StringComparison.OrdinalIgnoreCase) ||
            (remoteModified - expected.LastModified).Duration() > TimestampTolerance)
        {
            // Edited (or replaced) on OneDrive after the last sync: the edit wins over the
            // local delete, and the poller will download it again.
            AnsiConsole.MarkupLine(
                $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [yellow]Kept remote[/] {Relative(localPath).EscapeMarkup()} — deleted locally while stopped, but changed on OneDrive since.");
            return;
        }

        await _graph.Drives[_driveId].Items[item.Id!]
            .DeleteAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        AnsiConsole.MarkupLine(
            $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [red]Deleted remote[/] {Relative(localPath).EscapeMarkup()} (deleted locally while stopped)");
    }

    // ---- Upload helpers ---------------------------------------------------

    /// <param name="info">The local file as it was checked before the upload.</param>
    private async Task UploadAsync(string localPath, string remotePath, FileInfo info, CancellationToken cancellationToken)
    {
        var size = info.Length;
        var localWriteTimeUtc = info.LastWriteTimeUtc;

        DriveItem? uploaded;
        await using (var stream = new FileStream(
            localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 81920, useAsync: true))
        {
            if (size <= SimpleUploadMaxBytes)
            {
                uploaded = await _graph.Drives[_driveId]
                    .Root
                    .ItemWithPath(remotePath)
                    .Content
                    .PutAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                uploaded = await LargeUploadAsync(remotePath, stream, cancellationToken).ConfigureAwait(false);
            }
        }

        AnsiConsole.MarkupLine(
            $"{DateTime.Now:dd-MM-yyyy HH:mm:ss} [green]Uploaded[/] {Relative(localPath).EscapeMarkup()} ({FormatSize(size)})");

        uploaded ??= await TryGetRemoteItemAsync(remotePath, cancellationToken).ConfigureAwait(false);
        AlignLocalTimestamp(localPath, localWriteTimeUtc, size, uploaded?.LastModifiedDateTime);
    }

    /// <summary>
    /// OneDrive stamps an uploaded item with the upload time, which is later than the local file's
    /// write time, so the poller would see the remote copy as newer and download the file we just
    /// uploaded. Giving the local file OneDrive's timestamp (as <c>DownloadAsync</c> does after a
    /// download) keeps a synced file's timestamp identical on both sides.
    /// </summary>
    private static void AlignLocalTimestamp(
        string localPath, DateTime uploadedWriteTimeUtc, long uploadedSize, DateTimeOffset? remoteModified)
    {
        if (remoteModified is null) return;

        try
        {
            // Written again during the upload: keep its new timestamp so that change gets uploaded too.
            var current = new FileInfo(localPath);
            if (!current.Exists || current.LastWriteTimeUtc != uploadedWriteTimeUtc || current.Length != uploadedSize)
                return;

            File.SetLastWriteTimeUtc(localPath, remoteModified.Value.UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort (e.g. the file is open elsewhere): the poller then re-downloads it once,
            // as it did before this alignment existed.
        }
    }

    private async Task<DriveItem?> LargeUploadAsync(string remotePath, Stream stream, CancellationToken cancellationToken)
    {
        var uploadProps = new Microsoft.Graph.Drives.Item.Items.Item.CreateUploadSession.CreateUploadSessionPostRequestBody
        {
            Item = new DriveItemUploadableProperties
            {
                AdditionalData = new Dictionary<string, object>
                {
                    ["@microsoft.graph.conflictBehavior"] = "replace",
                },
            },
        };

        var uploadSession = await _graph.Drives[_driveId]
            .Root
            .ItemWithPath(remotePath)
            .CreateUploadSession
            .PostAsync(uploadProps, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        const int maxSliceSize = 5 * 320 * 1024; // ~1.5 MiB, multiple of 320 KiB.
        var uploadTask = new LargeFileUploadTask<DriveItem>(
            uploadSession, stream, maxSliceSize, _graph.RequestAdapter);

        var result = await uploadTask.UploadAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ItemResponse; // May be null; the caller then looks the item up.
    }

    // ---- Graph helpers ----------------------------------------------------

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

    // ---- Locked-file handling --------------------------------------------

    private async Task<bool> WaitForUnlockedAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < LockedFileMaxRetries; attempt++)
        {
            if (!IsFileLocked(path)) return true;
            await Task.Delay(LockedFileRetryDelay, cancellationToken).ConfigureAwait(false);
        }

        return !IsFileLocked(path);
    }

    private static bool IsFileLocked(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    // ---- Path helpers -----------------------------------------------------

    private bool IsExcluded(string path) => IsUnderAny(path, _options.ExcludePathList);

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

    private string Relative(string localPath) =>
        ToRemoteRelative(Path.GetRelativePath(_options.LocalPath, localPath));

    private string RemotePathFor(string localPath) =>
        CombineRemote(_remoteRoot, Relative(localPath));

    private bool IsInsideLocalRoot(string localPath)
    {
        var relative = Path.GetRelativePath(_options.LocalPath, localPath);
        return !relative.StartsWith("..", StringComparison.Ordinal) &&
               !Path.IsPathRooted(relative);
    }

    /// <summary>Remote parent folder (absolute, drive-root relative) for a given relative path.</summary>
    private string RemoteParentPath(string relativePath)
    {
        var remoteParentRelative = ToRemoteRelative(
            Path.GetDirectoryName(relativePath) ?? string.Empty);
        return CombineRemote(_remoteRoot, remoteParentRelative);
    }

    private static string ToRemoteRelative(string relativePath) =>
        relativePath.Replace(Path.DirectorySeparatorChar, '/').Replace('\\', '/');

    private static string CombineRemote(string root, string relative)
    {
        var left = root.TrimEnd('/');
        var right = relative.Trim('/');
        return string.IsNullOrEmpty(right) ? (left.Length == 0 ? "/" : left) : $"{left}/{right}";
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.##} {units[unit]}";
    }

    public ValueTask DisposeAsync()
    {
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnCreated;
            _watcher.Changed -= OnChanged;
            _watcher.Renamed -= OnRenamed;
            _watcher.Deleted -= OnDeleted;
            _watcher.Error -= OnError;
            _watcher.Dispose();
            _watcher = null;
        }

        _channel.Writer.TryComplete();

        lock (_debounceGate)
        {
            foreach (var cts in _debounceTimers.Values)
            {
                cts.Cancel();
                cts.Dispose();
            }
            _debounceTimers.Clear();
        }

        return ValueTask.CompletedTask;
    }
}
