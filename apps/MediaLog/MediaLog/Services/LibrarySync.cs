using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using MediaLog.Models;

namespace MediaLog.Services;

/// <summary>
/// Three-way merge of two copies of the library (this device's and the shared sync file),
/// using the copy from the last sync as the common base. Changes made on either side since
/// then are kept: additions, edits, moves between lists and deletions. When the same item was
/// changed on both sides, this device's version wins. View settings stay per device.
/// </summary>
public static class LibrarySync
{
    public static Library Merge(Library local, Library remote, Library? baseline)
    {
        baseline ??= new Library();

        // Lists are identified by id, except year lists (one per year on every device) and
        // custom lists created separately on both devices with the same name.
        var remoteKeys = ListKeys(remote, local, baseline);
        var localKeys = ListKeys(local, null, null);
        var baseKeys = ListKeys(baseline, null, null);

        var merged = new Library
        {
            Version = Math.Max(local.Version, remote.Version),
            Settings = local.Settings,
        };

        // --- Types and consoles -------------------------------------------------------------
        var types = Merge3(
            local.Types.ToDictionary(t => t.Id, Json),
            remote.Types.ToDictionary(t => t.Id, Json),
            baseline.Types.ToDictionary(t => t.Id, Json));
        foreach (var id in Order(local.Types.Select(t => t.Id), remote.Types.Select(t => t.Id)))
        {
            if (types.TryGetValue(id, out var json))
                merged.Types.Add(JsonSerializer.Deserialize(json, LibraryJsonContext.Default.MediaTypeDef)!);
        }

        static string PlatformKey(PlatformDef p) => p.Name.Trim().ToLowerInvariant();
        var platforms = Merge3(
            DistinctBy(local.Platforms, PlatformKey).ToDictionary(PlatformKey, Json),
            DistinctBy(remote.Platforms, PlatformKey).ToDictionary(PlatformKey, Json),
            DistinctBy(baseline.Platforms, PlatformKey).ToDictionary(PlatformKey, Json));
        foreach (var key in Order(local.Platforms.Select(PlatformKey), remote.Platforms.Select(PlatformKey)))
        {
            if (platforms.TryGetValue(key, out var json))
                merged.Platforms.Add(JsonSerializer.Deserialize(json, LibraryJsonContext.Default.PlatformDef)!);
        }

        // --- Lists (their names) ------------------------------------------------------------
        var listNames = Merge3(
            ListRecords(local, localKeys), ListRecords(remote, remoteKeys), ListRecords(baseline, baseKeys));

        // --- Entries: content and the list they're in ---------------------------------------
        var entries = Merge3(
            EntryRecords(local, localKeys), EntryRecords(remote, remoteKeys), EntryRecords(baseline, baseKeys));

        var listOrder = Order(local.Lists.Select(l => localKeys[l]), remote.Lists.Select(l => remoteKeys[l])).ToList();
        var byKey = new Dictionary<string, MediaList>();
        MediaList ListFor(string key)
        {
            if (byKey.TryGetValue(key, out var list))
                return list;
            // A list deleted on one side but given new entries on the other comes back.
            var name = listNames.GetValueOrDefault(key) ?? AnyName(key, local, localKeys)
                       ?? AnyName(key, remote, remoteKeys) ?? AnyName(key, baseline, baseKeys) ?? "Restored list";
            list = new MediaList { Name = name };
            if (key.StartsWith("y:", StringComparison.Ordinal))
            {
                list.Year = int.Parse(key[2..], System.Globalization.CultureInfo.InvariantCulture);
                list.Name = key[2..];
            }
            // Keep this device's id for the list (or the other one's, for a new list).
            list.Id = local.Lists.FirstOrDefault(l => localKeys[l] == key)?.Id
                      ?? remote.Lists.FirstOrDefault(l => remoteKeys[l] == key)?.Id
                      ?? (Guid.TryParse(key, out var id) ? id : Guid.NewGuid());
            byKey[key] = list;
            return list;
        }
        foreach (var key in listOrder.Where(listNames.ContainsKey))
            ListFor(key);

        // Entries in a stable order: this device's order, then new ones from the other side.
        var entryOrder = Order(
            local.Lists.SelectMany(l => l.Entries).Select(e => e.Id),
            remote.Lists.SelectMany(l => l.Entries).Select(e => e.Id));
        var seen = new HashSet<string>();
        foreach (var id in entryOrder)
        {
            if (!entries.TryGetValue(id, out var record))
                continue;
            var (listKey, json) = Split(record);
            var entry = JsonSerializer.Deserialize(json, LibraryJsonContext.Default.MediaEntry)!;
            // The same thing logged separately on both devices (e.g. imported twice) is kept once.
            var identity = string.Join("\u001f", listKey, entry.Name.Trim().ToLowerInvariant(), entry.Kind,
                entry.CompletedOn.ToString("O"), entry.ToDo, entry.Platform?.ToLowerInvariant());
            if (!seen.Add(identity))
                continue;
            ListFor(listKey).Entries.Add(entry);
        }

        // Lists in order: known ones first, then any brought back for their entries.
        merged.Lists.AddRange(listOrder.Where(byKey.ContainsKey).Select(k => byKey[k]));
        merged.Lists.AddRange(byKey.Where(kv => !listOrder.Contains(kv.Key)).Select(kv => kv.Value));
        return merged;
    }

    /// <summary>Whether two libraries hold the same data (ignoring per-device view settings).</summary>
    public static bool SameContent(Library a, Library b) => Fingerprint(a) == Fingerprint(b);

    /// <summary>Short hash of the content (ignoring view settings), to tell whether two copies match.</summary>
    public static string Hash(Library library) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Fingerprint(library))));

    private static string Fingerprint(Library library)
    {
        var settings = library.Settings;
        library.Settings = new LibrarySettings();
        try
        {
            return JsonSerializer.Serialize(library, LibraryJsonContext.Default.Library);
        }
        finally
        {
            library.Settings = settings;
        }
    }

    /// <summary>Deep copy.</summary>
    public static Library Clone(Library library) =>
        JsonSerializer.Deserialize(JsonSerializer.Serialize(library, LibraryJsonContext.Default.Library),
            LibraryJsonContext.Default.Library)!;

    /// <summary>
    /// Reads a library from a sync file, tolerating data left behind after the JSON (some cloud
    /// file providers don't truncate a file when it's overwritten with shorter content).
    /// Returns <c>null</c> for an empty or unreadable file.
    /// </summary>
    public static Library? ParseLenient(byte[] data)
    {
        var span = data.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble))
            span = span[Encoding.UTF8.Preamble.Length..];
        if (span.Trim(" \n\r\t"u8).IsEmpty)
            return null;
        try
        {
            var reader = new Utf8JsonReader(span, new JsonReaderOptions { AllowMultipleValues = true });
            return JsonSerializer.Deserialize(ref reader, LibraryJsonContext.Default.Library);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ----------------------------------------------------------------------------------------

    /// <summary>
    /// Per-key three-way merge. A key changed on one side only takes that side's value (a
    /// deletion included); changed on both, this device (<paramref name="local"/>) wins —
    /// except that an edit beats a deletion, so nothing edited is lost.
    /// </summary>
    internal static Dictionary<TKey, string> Merge3<TKey>(
        IReadOnlyDictionary<TKey, string> local, IReadOnlyDictionary<TKey, string> remote,
        IReadOnlyDictionary<TKey, string> baseline) where TKey : notnull
    {
        var result = new Dictionary<TKey, string>();
        foreach (var key in local.Keys.Concat(remote.Keys).Distinct())
        {
            var l = local.GetValueOrDefault(key);
            var r = remote.GetValueOrDefault(key);
            var b = baseline.GetValueOrDefault(key);
            string? value;
            if (l == r)
                value = l;
            else if (b is null)
                value = l ?? r; // added on one side (or both: this device's version)
            else if (l == b)
                value = r is null ? null : r; // only the other side changed (null = deleted there)
            else if (r == b)
                value = l; // only this device changed (null = deleted here)
            else
                value = l ?? r; // both changed: this device wins, but an edit beats a deletion
            if (value is not null)
                result[key] = value;
        }
        return result;
    }

    private static Dictionary<MediaList, string> ListKeys(Library library, Library? local, Library? baseline)
    {
        var keys = new Dictionary<MediaList, string>(ReferenceEqualityComparer.Instance);
        var known = local is null
            ? new HashSet<Guid>()
            : local.Lists.Concat(baseline!.Lists).Select(l => l.Id).ToHashSet();
        foreach (var list in library.Lists)
        {
            if (list.Year is { } year)
            {
                keys[list] = "y:" + year.ToString(System.Globalization.CultureInfo.InvariantCulture);
                continue;
            }
            // A custom list this device has never seen, named like one of its own lists: the same list.
            var twin = local is null || known.Contains(list.Id)
                ? null
                : local.Lists.FirstOrDefault(l => l.Year is null
                      && string.Equals(l.Name.Trim(), list.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                      && library.Lists.All(x => x.Id != l.Id));
            keys[list] = (twin ?? list).Id.ToString();
        }
        return keys;
    }

    private static Dictionary<string, string> ListRecords(Library library, Dictionary<MediaList, string> keys)
    {
        var records = new Dictionary<string, string>();
        foreach (var list in library.Lists)
            records.TryAdd(keys[list], list.Year is null ? list.Name : keys[list]);
        return records;
    }

    private static Dictionary<Guid, string> EntryRecords(Library library, Dictionary<MediaList, string> keys)
    {
        var records = new Dictionary<Guid, string>();
        foreach (var list in library.Lists)
        {
            foreach (var entry in list.Entries)
                records.TryAdd(entry.Id, keys[list] + "\n" + JsonSerializer.Serialize(entry, LibraryJsonContext.Default.MediaEntry));
        }
        return records;
    }

    private static (string ListKey, string Json) Split(string record)
    {
        var i = record.IndexOf('\n');
        return (record[..i], record[(i + 1)..]);
    }

    private static string? AnyName(string key, Library library, Dictionary<MediaList, string> keys) =>
        library.Lists.FirstOrDefault(l => keys[l] == key)?.Name;

    private static IEnumerable<T> Order<T>(IEnumerable<T> first, IEnumerable<T> second) => first.Concat(second).Distinct();

    private static IEnumerable<T> DistinctBy<T>(IEnumerable<T> items, Func<T, string> key) =>
        items.GroupBy(key).Select(g => g.First());

    private static string Json(MediaTypeDef type) => JsonSerializer.Serialize(type, LibraryJsonContext.Default.MediaTypeDef);
    private static string Json(PlatformDef platform) => JsonSerializer.Serialize(platform, LibraryJsonContext.Default.PlatformDef);
}
