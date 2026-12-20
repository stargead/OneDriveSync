using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OneDriveSynch2.Models;

public sealed class SnapshotEntry
{
    /// <summary>OneDrive item ID.</summary>
    public string Id { get; set; } = "";

    /// <summary>Path relative to the configured OneDrive root, using '/' separators.</summary>
    public string RelativePath { get; set; } = "";

    public DateTimeOffset LastModified { get; set; }

    /// <summary>
    /// Whether the file existed locally when this entry was recorded. Lets the startup scan
    /// tell a file deleted locally while the app was stopped (true) from one that was never
    /// synced down, e.g. because it sat in an excluded folder (false). Snapshots written
    /// before this flag existed load it as false.
    /// </summary>
    public bool LocalPresent { get; set; }
}

/// <summary>
/// Persisted state used by the OneDrive poller to detect creates, updates, moves
/// and deletes between polling cycles. Only <see cref="ByPath"/> is serialized;
/// <see cref="ById"/> is reconstructed from it on load.
/// </summary>
public sealed class OneDriveSnapshot
{
    /// <summary>Keyed by relative path (relative to the OneDrive root), case-insensitive.</summary>
    [JsonInclude]
    public Dictionary<string, SnapshotEntry> ByPath { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Keyed by OneDrive item ID. Not serialized; rebuilt on load.</summary>
    [JsonIgnore]
    public Dictionary<string, SnapshotEntry> ById { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Snapshot file for a local+remote folder pair (one file per pair).</summary>
    public static string GetPath(SyncOptions options)
    {
        var key = $"{options.LocalPath}|{options.NormalizedOneDrivePath()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var hashStr = Convert.ToHexString(hash)[..8];
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OneDriveSync");
        return Path.Combine(dir, $"snapshot-{hashStr}.json");
    }

    public static async Task<OneDriveSnapshot> LoadAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return new OneDriveSnapshot();

        try
        {
            await using var stream = File.OpenRead(path);
            var snapshot = await JsonSerializer
                .DeserializeAsync<OneDriveSnapshot>(stream, JsonOptions, ct)
                .ConfigureAwait(false) ?? new OneDriveSnapshot();

            snapshot.RebuildById();
            return snapshot;
        }
        catch
        {
            return new OneDriveSnapshot();
        }
    }

    public async Task SaveAsync(string path, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is not null) Directory.CreateDirectory(dir);

        var tmp = path + ".tmp";
        await using (var stream = File.Create(tmp))
            await JsonSerializer.SerializeAsync(stream, this, JsonOptions, ct).ConfigureAwait(false);

        File.Move(tmp, path, overwrite: true);
    }

    private void RebuildById()
    {
        ById = new Dictionary<string, SnapshotEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in ByPath.Values)
        {
            if (!string.IsNullOrEmpty(entry.Id))
                ById[entry.Id] = entry;
        }
    }
}
