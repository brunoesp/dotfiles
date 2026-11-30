using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaLog.Models;
using MediaLog.Services;

namespace MediaLog.ViewModels;

/// <summary>
/// Sync between devices through one shared file in a cloud-synced folder (Google Drive,
/// OneDrive, Dropbox…): each device merges its library with the file and writes the result back.
/// </summary>
public partial class MainViewModel
{
    private SyncStateStore? _syncStore;
    private SyncSettings _syncSettings = new();
    private ISyncFile? _syncFile;
    private DispatcherTimer? _syncDebounce;
    private DispatcherTimer? _syncPoll;
    private bool _syncing;
    private bool _syncAgain;
    private bool _applyingSync;
    private string? _lastRemoteHash;

    /// <summary>Sync needs a file system for its state (not available in the browser version).</summary>
    public bool IsSyncAvailable => _syncStore is not null;

    /// <summary>A sync file is set up on this device (it may still need to be reopened).</summary>
    public bool IsSyncConfigured => _syncSettings.Bookmark is not null;

    /// <summary>Bookmark the view reopens at startup to reconnect to the sync file.</summary>
    public string? SyncBookmark => _syncSettings.Bookmark;

    [ObservableProperty]
    public partial bool IsSyncOpen { get; set; }

    [ObservableProperty]
    public partial string SyncStatus { get; set; } = "";

    /// <summary>Short text under the Sync button in the side panel.</summary>
    [ObservableProperty]
    public partial string SyncSummary { get; set; } = "Off";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncNowCommand))]
    public partial bool IsSyncBusy { get; set; }

    public string SyncFileName => _syncSettings.FileName ?? _syncFile?.Name ?? "";

    private void InitSync(SyncStateStore? store)
    {
        _syncStore = store;
        if (store is null)
            return;
        _syncSettings = store.LoadSettings();
        UpdateSyncText();
        InitLan();
        _syncDebounce = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, (_, _) =>
        {
            _syncDebounce!.Stop();
            _ = SyncNowAsync();
        });
        // Picks up changes made on the other device while the app stays open.
        _syncPoll = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => _ = SyncNowAsync(quiet: true));
        _syncPoll.Start();
    }

    [RelayCommand]
    private void OpenSync()
    {
        IsPaneOpen = false;
        UpdateSyncText();
        IsSyncOpen = true;
    }

    [RelayCommand]
    private void CloseSync() => IsSyncOpen = false;

    /// <summary>
    /// Starts syncing with a file the user picked (a new, empty one or the one the other device
    /// created). The first sync merges both libraries, so nothing on either side is lost.
    /// </summary>
    public async Task ConnectSyncFileAsync(ISyncFile file, string? bookmark)
    {
        if (_syncStore is null)
            return;
        _syncFile = file;
        _syncSettings.Bookmark = bookmark;
        _syncSettings.FileName = file.Name;
        _syncSettings.LastSync = null;
        _syncStore.SaveSettings(_syncSettings);
        _syncStore.SaveBase(null); // a different file: start over with a plain union
        _lastRemoteHash = null;
        NotifySyncSetup();
        await SyncNowAsync();
        _syncPoll?.Start();
    }

    /// <summary>Reconnects at startup to the sync file chosen earlier.</summary>
    public async Task ResumeSyncAsync(ISyncFile? file)
    {
        if (_syncStore is null || !IsSyncConfigured)
            return;
        if (file is null)
        {
            SyncStatus = "Can't open the sync file anymore. Choose it again.";
            SyncSummary = "Needs attention";
            return;
        }
        _syncFile = file;
        await SyncNowAsync(quiet: true);
        _syncPoll?.Start();
    }

    [RelayCommand]
    private void StopSync()
    {
        _syncFile = null;
        _syncPoll?.Stop();
        _syncDebounce?.Stop();
        _syncSettings.Bookmark = null;
        _syncSettings.FileName = null;
        _syncSettings.LastSync = null;
        _syncStore?.SaveSettings(_syncSettings);
        _syncStore?.SaveBase(null);
        NotifySyncSetup();
    }

    private void NotifySyncSetup()
    {
        OnPropertyChanged(nameof(IsSyncConfigured));
        OnPropertyChanged(nameof(SyncBookmark));
        OnPropertyChanged(nameof(SyncFileName));
        UpdateSyncText();
    }

    private bool CanSyncNow() => !IsSyncBusy;

    [RelayCommand(CanExecute = nameof(CanSyncNow))]
    private Task SyncNow() => SyncNowAsync();

    /// <summary>The app came back to the foreground (or is about to leave it): sync now.</summary>
    public void OnAppActivityChanged()
    {
        _ = SyncNowAsync(quiet: true);
    }

    /// <summary>Called after every local save: sync a few seconds later (changes are batched).</summary>
    private void ScheduleSync()
    {
        if ((_syncFile is null && !HasPairedDevices) || _applyingSync || _syncDebounce is null)
            return;
        _syncDebounce.Stop();
        _syncDebounce.Start();
    }

    /// <summary>
    /// Reads the sync file, merges it with this library (three-way, against the library as of
    /// the last sync), shows the result and writes it back when the file is behind.
    /// </summary>
    public async Task SyncNowAsync(bool quiet = false)
    {
        if (_syncStore is not { } store || (_syncFile is null && !HasPairedDevices))
            return;
        if (_syncing)
        {
            _syncAgain = true;
            return;
        }
        _syncing = true;
        IsSyncBusy = true;
        try
        {
            do
            {
                _syncAgain = false;
                if (_syncFile is { } file)
                    await SyncOnceAsync(file, store, quiet);
                await SyncDevicesAsync();
            }
            while (_syncAgain);
        }
        finally
        {
            _syncing = false;
            IsSyncBusy = false;
        }
    }

    private async Task SyncOnceAsync(ISyncFile file, SyncStateStore store, bool quiet)
    {
        if (!quiet)
            SyncStatus = "Syncing…";
        byte[] data;
        try
        {
            data = await Task.Run(file.ReadAsync);
        }
        catch (Exception ex)
        {
            SyncStatus = "Couldn't read the sync file: " + ex.Message;
            SyncSummary = "Offline";
            return;
        }

        var remote = LibrarySync.ParseLenient(data);
        if (remote is null && data.Any(b => !char.IsWhiteSpace((char)b)))
        {
            // Never overwrite something that isn't ours.
            SyncStatus = $"“{file.Name}” isn't a MediaLog sync file. Choose another file.";
            SyncSummary = "Needs attention";
            return;
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        var baseline = store.LoadBase();
        // Nothing new on either side: skip the merge.
        if (hash == _lastRemoteHash && baseline is not null && LibrarySync.SameContent(baseline, _library))
        {
            MarkSynced(store);
            return;
        }

        // Editing an entry, managing types or refreshing info hold on to entries: wait for them.
        if (Editor is not null || IsTypeManagerOpen || IsRefreshing)
        {
            SyncStatus = "Will sync when you're done editing.";
            _syncDebounce?.Start();
            return;
        }

        var merged = remote is null ? LibrarySync.Clone(_library) : LibrarySync.Merge(_library, remote, baseline);
        var changedHere = !LibrarySync.SameContent(merged, _library);
        if (changedHere)
            ApplySyncedLibrary(merged);

        if (remote is null || !LibrarySync.SameContent(merged, remote))
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_library, LibraryJsonContext.Default.Library));
            try
            {
                await Task.Run(() => file.WriteAsync(bytes));
                hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            }
            catch (Exception ex)
            {
                SyncStatus = "Couldn't write the sync file: " + ex.Message;
                SyncSummary = "Offline";
                return; // the base stays as it was: the next sync merges again
            }
        }

        store.SaveBase(LibrarySync.Clone(_library));
        _lastRemoteHash = hash;
        MarkSynced(store);
        if (changedHere)
            ShowStatus("Synced changes from your other device.");
    }

    private void MarkSynced(SyncStateStore store)
    {
        _syncSettings.LastSync = DateTimeOffset.Now;
        store.SaveSettings(_syncSettings);
        UpdateSyncText();
    }

    private void UpdateSyncText()
    {
        if (!IsSyncConfigured)
        {
            SyncSummary = _syncSettings.LanEnabled ? "Wi‑Fi sync on" : "Off";
            SyncStatus = "";
            return;
        }
        var when = _syncSettings.LastSync is { } last
            ? last.Date == DateTimeOffset.Now.Date ? $"today {last:HH:mm}" : $"{last:d MMM HH:mm}"
            : "not yet";
        SyncSummary = $"Last synced {when}";
        SyncStatus = $"Last synced {when}.";
    }

    /// <summary>Replaces the library contents with the merged copy and rebuilds the screen.</summary>
    private void ApplySyncedLibrary(Library merged)
    {
        _applyingSync = true;
        try
        {
            var selectedId = SelectedNav?.Model?.Id;
            var selectedYear = SelectedNav?.Model?.Year;
            var targetId = TargetList?.Model?.Id;
            var targetYear = TargetList?.Model?.Year;

            _library.Version = merged.Version;
            _library.Types = merged.Types;
            _library.Platforms = merged.Platforms;
            _library.Lists = merged.Lists;
            if (_library.Types.Count == 0)
                _library.Types.AddRange(MediaTypeDef.Defaults());
            if (_library.Platforms.Count == 0)
                _library.Platforms.AddRange(Services.Platforms.Defaults());

            DetailEntry = null;
            DismissUndo();
            RebuildTypes();
            RebuildPlatforms();

            var wasSelectedList = SelectedNav is { Model: not null };
            if (wasSelectedList)
                SelectedNav = Master; // its list view model is about to be replaced
            foreach (var vm in UserLists.ToList())
            {
                UserLists.Remove(vm);
                NavItems.Remove(vm);
            }
            foreach (var list in _library.Lists)
                AddListViewModel(list);

            ListViewModel? Find(Guid? id, int? year) =>
                UserLists.FirstOrDefault(l => year is not null ? l.Model!.Year == year : l.Model!.Id == id);
            TargetList = Find(targetId, targetYear) ?? CurrentYearList ?? UserLists.FirstOrDefault();
            if (wasSelectedList)
                SelectedNav = Find(selectedId, selectedYear) ?? CurrentYearList;
            Persist();
            Refresh();
        }
        finally
        {
            _applyingSync = false;
        }
    }
}
