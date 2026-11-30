using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using MediaLog.Models;

namespace MediaLog.Services;

/// <summary>This device's sync settings (not synced themselves).</summary>
public sealed class SyncSettings
{
    /// <summary>Storage bookmark of the shared sync file (a path on desktop, a content URI on Android).</summary>
    public string? Bookmark { get; set; }

    /// <summary>File name, for display.</summary>
    public string? FileName { get; set; }

    public DateTimeOffset? LastSync { get; set; }

    /// <summary>This device's id for Wi-Fi sync.</summary>
    public Guid? DeviceId { get; set; }

    /// <summary>Wi-Fi sync is on (the app listens on the local network).</summary>
    public bool LanEnabled { get; set; }

    /// <summary>Devices paired for Wi-Fi sync.</summary>
    public System.Collections.Generic.List<PairedDevice> Devices { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SyncSettings))]
internal partial class SyncJsonContext : JsonSerializerContext;

/// <summary>
/// Keeps, next to the library file, the sync settings and the library as of the last sync
/// (the common base of the three-way merge in <see cref="LibrarySync"/>).
/// </summary>
public sealed class SyncStateStore
{
    private readonly string _settingsPath;
    private readonly string _basePath;

    public SyncStateStore(string folder)
    {
        _settingsPath = Path.Combine(folder, "sync.json");
        _basePath = Path.Combine(folder, "sync-base.json");
    }

    /// <summary>Next to the default library file.</summary>
    public static SyncStateStore Default() =>
        new(Path.GetDirectoryName(new FileLibraryStorage().FilePath)!);

    public SyncSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
                return JsonSerializer.Deserialize(File.ReadAllText(_settingsPath), SyncJsonContext.Default.SyncSettings) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return new SyncSettings();
    }

    public void SaveSettings(SyncSettings settings) =>
        Write(_settingsPath, JsonSerializer.Serialize(settings, SyncJsonContext.Default.SyncSettings));

    private string BasePath(Guid? device) =>
        device is { } id ? Path.Combine(Path.GetDirectoryName(_basePath)!, $"sync-base-{id:N}.json") : _basePath;

    /// <summary>The library as of the last sync with the sync file, or with a paired device.</summary>
    public Library? LoadBase(Guid? device = null)
    {
        try
        {
            var path = BasePath(device);
            return File.Exists(path) ? LibraryStore.Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void SaveBase(Library? library, Guid? device = null)
    {
        if (library is null)
        {
            try { File.Delete(BasePath(device)); } catch (IOException) { }
            return;
        }
        Write(BasePath(device), JsonSerializer.Serialize(library, LibraryJsonContext.Default.Library));
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>The shared file both devices read and write (in a cloud-synced folder).</summary>
public interface ISyncFile
{
    string Name { get; }

    /// <summary>The file's bytes (empty for a new file).</summary>
    Task<byte[]> ReadAsync();

    Task WriteAsync(byte[] data);
}

/// <summary>A sync file picked with the system file picker (works with cloud providers on Android).</summary>
public sealed class StorageSyncFile(IStorageFile file) : ISyncFile
{
    public string Name => file.Name;

    public async Task<byte[]> ReadAsync()
    {
        await using var stream = await file.OpenReadAsync();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    public async Task WriteAsync(byte[] data)
    {
        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek)
            stream.SetLength(0);
        await stream.WriteAsync(data);
        if (stream.CanSeek)
            stream.SetLength(data.Length); // in case the provider didn't truncate
        await stream.FlushAsync();
    }
}

/// <summary>A sync file at a plain path (tests, desktop).</summary>
public sealed class PathSyncFile(string path) : ISyncFile
{
    public string Name => Path.GetFileName(path);

    public async Task<byte[]> ReadAsync() => File.Exists(path) ? await File.ReadAllBytesAsync(path) : [];

    public Task WriteAsync(byte[] data) => File.WriteAllBytesAsync(path, data);
}
