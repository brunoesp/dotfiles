using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaLog.Services;

namespace MediaLog.ViewModels;

/// <summary>A device in the Wi-Fi sync list: paired and/or currently on the network.</summary>
public sealed partial class LanDeviceViewModel(Guid id, Action<LanDeviceViewModel> pair, Action<LanDeviceViewModel> forget)
    : ObservableObject
{
    public Guid Id { get; } = id;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPair))]
    public partial bool IsPaired { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPair))]
    public partial bool IsNearby { get; set; }

    [ObservableProperty]
    public partial string Status { get; set; } = "";

    public bool CanPair => IsNearby && !IsPaired;

    [RelayCommand]
    private void Pair() => pair(this);

    [RelayCommand]
    private void Forget() => forget(this);
}

/// <summary>
/// Wi-Fi sync: paired MediaLog apps on the same network merge their libraries directly
/// (same three-way merge as the sync file, with one common base per paired device).
/// </summary>
public partial class MainViewModel
{
    private LanSyncService? _lan;

    public ObservableCollection<LanDeviceViewModel> LanDevices { get; } = [];

    public bool HasPairedDevices => _syncSettings.Devices.Count > 0;

    public bool IsLanEnabled
    {
        get => _syncSettings.LanEnabled;
        set
        {
            if (value == _syncSettings.LanEnabled || _syncStore is null)
                return;
            _syncSettings.LanEnabled = value;
            _syncStore.SaveSettings(_syncSettings);
            OnPropertyChanged();
            UpdateSyncText();
            if (value)
                StartLan();
            else
                StopLan();
        }
    }

    [ObservableProperty]
    public partial string LanStatus { get; set; } = "";

    /// <summary>Another device asked to pair: the code to type there.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShowingPairCode))]
    public partial string? IncomingPairCode { get; set; }

    [ObservableProperty]
    public partial string IncomingPairName { get; set; } = "";

    public bool IsShowingPairCode => IncomingPairCode is not null;

    private Guid? _incomingPairId;

    /// <summary>Pairing with this device: waiting for the user to type its code.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnteringPairCode))]
    public partial LanDeviceViewModel? PairingDevice { get; set; }

    public bool IsEnteringPairCode => PairingDevice is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmPairCommand))]
    public partial string PairCodeInput { get; set; } = "";

    private void InitLan()
    {
        if (_syncSettings.DeviceId is null)
        {
            _syncSettings.DeviceId = Guid.NewGuid();
            _syncStore!.SaveSettings(_syncSettings);
        }
        RebuildLanDevices();
        if (_syncSettings.LanEnabled)
            StartLan();
    }

    private void StartLan()
    {
        if (_lan is not null || _syncSettings.DeviceId is not { } id)
            return;
        var lan = new LanSyncService(id, App.DeviceName)
        {
            KeyFor = device => _syncSettings.Devices.FirstOrDefault(d => d.Id == device) is { } paired
                ? Convert.FromBase64String(paired.Key)
                : null,
            PairingRequested = (device, name, code) => Dispatcher.UIThread.Post(() =>
            {
                _incomingPairId = device;
                IncomingPairName = name;
                IncomingPairCode = code;
                IsSyncOpen = true;
            }),
            PairingCodeFor = device => device == _incomingPairId ? IncomingPairCode : null,
            Paired = device => Dispatcher.UIThread.Post(() =>
            {
                IncomingPairCode = null;
                _incomingPairId = null;
                AddPairedDevice(device);
            }),
            SyncRequested = (device, message) => Dispatcher.UIThread.InvokeAsync(() => HandleSyncRequest(device, message)).GetTask(),
        };
        lan.PeersChanged += () => Dispatcher.UIThread.Post(() =>
        {
            RebuildLanDevices();
            // A paired device just showed up: sync with it.
            if (lan.Peers.Any(p => _syncSettings.Devices.Any(d => d.Id == p.Id)))
                ScheduleSync();
        });
        lan.Start();
        _lan = lan;
        LanStatus = lan.Error is { } error
            ? "Wi-Fi sync couldn't start: " + error
            : $"Visible on your network as “{App.DeviceName}”. Open MediaLog on the other device and turn on Wi-Fi sync there too.";
        RebuildLanDevices();
    }

    private void StopLan()
    {
        _lan?.Dispose();
        _lan = null;
        LanStatus = "";
        IncomingPairCode = null;
        PairingDevice = null;
        RebuildLanDevices();
    }

    /// <summary>Paired devices first (nearby or not), then other MediaLog apps on the network.</summary>
    private void RebuildLanDevices()
    {
        var peers = _lan?.Peers ?? [];
        LanDevices.Clear();
        foreach (var paired in _syncSettings.Devices)
        {
            var nearby = peers.Any(p => p.Id == paired.Id);
            LanDevices.Add(new LanDeviceViewModel(paired.Id, PairWith, ForgetDevice)
            {
                Name = paired.Name,
                IsPaired = true,
                IsNearby = nearby,
                Status = (nearby ? "On the network" : "Not on the network now")
                         + (paired.LastSync is { } last ? $" · synced {FormatWhen(last)}" : ""),
            });
        }
        foreach (var peer in peers.Where(p => _syncSettings.Devices.All(d => d.Id != p.Id)))
        {
            LanDevices.Add(new LanDeviceViewModel(peer.Id, PairWith, ForgetDevice)
            {
                Name = peer.Name, IsNearby = true, Status = "Not paired",
            });
        }
        OnPropertyChanged(nameof(HasPairedDevices));
    }

    private static string FormatWhen(DateTimeOffset when) =>
        when.Date == DateTimeOffset.Now.Date ? $"today {when:HH:mm}" : $"{when:d MMM HH:mm}";

    // --- Pairing -----------------------------------------------------------------------------

    private async void PairWith(LanDeviceViewModel device)
    {
        if (_lan?.Peers.FirstOrDefault(p => p.Id == device.Id) is not { } peer)
            return;
        try
        {
            LanStatus = $"Asking “{device.Name}”…";
            if (await _lan.StartPairingAsync(peer))
            {
                PairCodeInput = "";
                PairingDevice = device;
                LanStatus = $"Type the code shown on “{device.Name}”.";
            }
            else
            {
                LanStatus = $"“{device.Name}” didn't answer.";
            }
        }
        catch (Exception ex)
        {
            LanStatus = $"Couldn't reach “{device.Name}”: {ex.Message}";
        }
    }

    private bool CanConfirmPair() => PairCodeInput.Count(char.IsDigit) == 6;

    [RelayCommand(CanExecute = nameof(CanConfirmPair))]
    private async Task ConfirmPair()
    {
        if (PairingDevice is not { } device || _lan?.Peers.FirstOrDefault(p => p.Id == device.Id) is not { } peer)
            return;
        try
        {
            if (await _lan.FinishPairingAsync(peer, PairCodeInput) is { } paired)
            {
                PairingDevice = null;
                AddPairedDevice(paired);
            }
            else
            {
                LanStatus = "Wrong code. Check the code on the other device.";
            }
        }
        catch (Exception ex)
        {
            LanStatus = "Pairing failed: " + ex.Message;
        }
    }

    [RelayCommand]
    private void CancelPair()
    {
        PairingDevice = null;
        LanStatus = "";
    }

    [RelayCommand]
    private void DismissPairCode()
    {
        IncomingPairCode = null;
        _incomingPairId = null;
    }

    private void AddPairedDevice(PairedDevice device)
    {
        _syncSettings.Devices.RemoveAll(d => d.Id == device.Id);
        _syncSettings.Devices.Add(device);
        _syncStore?.SaveSettings(_syncSettings);
        _syncStore?.SaveBase(null, device.Id); // first sync: plain union of both libraries
        LanStatus = $"Paired with “{device.Name}”.";
        RebuildLanDevices();
        _ = SyncNowAsync(quiet: true);
    }

    private void ForgetDevice(LanDeviceViewModel device)
    {
        _syncSettings.Devices.RemoveAll(d => d.Id == device.Id);
        _syncStore?.SaveSettings(_syncSettings);
        _syncStore?.SaveBase(null, device.Id);
        RebuildLanDevices();
    }

    // --- Syncing -----------------------------------------------------------------------------

    private bool IsBusyEditing => Editor is not null || IsTypeManagerOpen || IsRefreshing;

    /// <summary>Syncs with every paired device currently on the network.</summary>
    private async Task SyncDevicesAsync()
    {
        if (_lan is null || _syncStore is not { } store)
            return;
        foreach (var peer in _lan.Peers)
        {
            if (_syncSettings.Devices.FirstOrDefault(d => d.Id == peer.Id) is not { } device)
                continue;
            if (IsBusyEditing)
            {
                _syncDebounce?.Start();
                return;
            }
            try
            {
                using var session = await _lan.ConnectAsync(peer, Convert.FromBase64String(device.Key));
                var reply = await session.SendAsync(new LanMessage { Type = "sync", Hash = LibrarySync.Hash(_library) });
                if (reply.Type == "send")
                {
                    var json = JsonSerializer.Serialize(_library, LibraryJsonContext.Default.Library);
                    reply = await session.SendAsync(new LanMessage { Type = "sync", Library = json });
                }
                if (reply.Type == "merged" && reply.Library is not null && LibraryStore.Parse(reply.Library) is { } theirs)
                {
                    // They merged our copy into theirs; add anything changed here meanwhile.
                    if (!IsBusyEditing)
                    {
                        var merged = LibrarySync.Merge(_library, theirs, store.LoadBase(device.Id));
                        if (!LibrarySync.SameContent(merged, _library))
                        {
                            ApplySyncedLibrary(merged);
                            ShowStatus($"Synced changes from {device.Name}.");
                        }
                    }
                    store.SaveBase(theirs, device.Id);
                }
                if (reply.Type is "same" or "merged")
                    MarkDeviceSynced(device);
                else if (reply.Type == "busy")
                    _syncDebounce?.Start(); // they're editing: try again shortly
            }
            catch (Exception ex)
            {
                LanStatus = $"Couldn't sync with “{device.Name}”: {ex.Message}";
            }
        }
    }

    /// <summary>A paired device sends its library (or just its hash first).</summary>
    private LanMessage HandleSyncRequest(Guid deviceId, LanMessage message)
    {
        if (_syncStore is not { } store || _syncSettings.Devices.FirstOrDefault(d => d.Id == deviceId) is not { } device)
            return new LanMessage { Type = "not-paired" };
        if (message.Library is null)
        {
            if (message.Hash == LibrarySync.Hash(_library))
            {
                store.SaveBase(LibrarySync.Clone(_library), device.Id);
                MarkDeviceSynced(device);
                return new LanMessage { Type = "same" };
            }
            return new LanMessage { Type = "send" };
        }
        if (IsBusyEditing)
            return new LanMessage { Type = "busy" };
        if (LibraryStore.Parse(message.Library) is not { } theirs)
            return new LanMessage { Type = "error" };

        var merged = LibrarySync.Merge(_library, theirs, store.LoadBase(device.Id));
        if (!LibrarySync.SameContent(merged, _library))
        {
            ApplySyncedLibrary(merged);
            ShowStatus($"Synced changes from {device.Name}.");
        }
        var copy = LibrarySync.Clone(_library);
        store.SaveBase(copy, device.Id);
        MarkDeviceSynced(device);
        return new LanMessage { Type = "merged", Library = JsonSerializer.Serialize(copy, LibraryJsonContext.Default.Library) };
    }

    private void MarkDeviceSynced(PairedDevice device)
    {
        device.LastSync = DateTimeOffset.Now;
        _syncStore?.SaveSettings(_syncSettings);
        RebuildLanDevices();
    }
}
