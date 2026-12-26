# MediaLog – notes for Claude

A cross-platform app (Avalonia 12) for logging the media I finish: movies, series, anime, books,
games, albums… in year lists and custom lists, with covers and info looked up online. The features
are described in `README.md`. Read it before changing anything visible.

## Layout

- `MediaLog/` is the shared app (all UI and logic). `MediaLog.Desktop`, `.Android`, `.iOS` and
  `.Browser` are thin platform heads.
- `MediaLog/Models` holds what gets saved (`Library`, `MediaList`, `MediaEntry`, `MediaTypeDef`,
  `PlatformDef`). It's serialized with the System.Text.Json source generator
  (`LibraryJsonContext` in `Services/LibraryStore.cs`): camelCase, enums as strings. Add new
  properties as optional (nullable or with a default) so existing libraries still load.
- `MediaLog/ViewModels/MainViewModel*.cs` is the main view model, split into partial files:
  `.cs` (core), `.Sync.cs` (cloud-file sync) and `.LanSync.cs` (Wi-Fi sync). Every change to
  the library goes through `Persist()`, which saves and schedules a sync.
- `MediaLog/Services`:
  - `MetadataService` handles title suggestions and metadata. Sources by type: IMDb's
    suggestion endpoint, Wikidata/Wikipedia, TVmaze, AniList/Jikan, Open Library/Google Books,
    iTunes, Steam and libretro.
  - `ImageSearchService` searches for covers.
  - `Wikimedia` throttles and caches Wikimedia requests.
  - `LibrarySync` does a three-way merge against a stored base.
  - `SyncState` holds the device's sync settings and the cloud-file transport.
  - `LanSync` handles UDP discovery, pairing and AES-GCM messages over TCP.
- `MediaLog/Views/MainView.axaml(.cs)` holds almost all of the UI, including the overlay
  dialogs. Bindings are compiled (`x:DataType`).

## Conventions

- .NET 10, C# with CommunityToolkit.Mvvm 8.4 **partial properties**
  (`[ObservableProperty] public partial string Foo { get; set; }`) and `[RelayCommand]`.
- Package versions live in `Directory.Packages.props` (central package management).
- Online sources must be free and keyless. Never put personal info (email, usernames) in the
  User-Agent or in requests.
- Don't commit personal data. That includes my exported library or Notion import files.
- UI: vivid type colors, compact single-line add bar, and it must work on a phone (narrow
  layout below 720 px, touch scrolling, on-screen keyboard).

## Build and run

```
dotnet run --project MediaLog.Desktop                      # desktop app
dotnet build MediaLog.Browser                              # needs: dotnet workload install wasm-tools
dotnet build MediaLog.Android -c Release                   # needs: dotnet workload install android
                                                           # (+ Android SDK and JDK 17/21)
```

The signed APK is written to `MediaLog.Android/bin/Release/net10.0-android/com.medialog.app-Signed.apk`.
iOS needs a Mac.

Windows single-file exe:

```
dotnet publish MediaLog.Desktop -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish/win
```

## Testing

There is no test project yet. Changes have been checked with a small console app that uses
Avalonia.Headless. It drives `MainViewModel` directly (add, edit and delete entries, then
check lists and counts). It renders `MainView` to PNG at phone width (400 px) and desktop
width. It runs two view models with separate data folders to exercise sync. When doing it
that way, pump the dispatcher (`Dispatcher.UIThread.RunJobs()`) while awaiting async work.
Network calls must run off the UI thread (`Task.Run`), or they deadlock.

The app's data lives in `%LOCALAPPDATA%\MediaLog\` on Windows and `~/.local/share/MediaLog/`
on Linux: `library.json`, `sync.json` and `sync-base*.json`.
