# Plan: an Avalonia desktop app alongside the WPF one

> **Decision, 2026-10-27: the WPF app is deprecated.** All desktop work now happens in `src/PostFree.Avalonia`.
> `src/PostFree.Desktop` is out of `PostFree.slnx` and no longer has to build. It stays as a porting reference, and its
> `ViewModels/`, `Shortcuts/` and `AppSettings.cs` remain the linked view-model source until they move into the Avalonia project
> after the view port. Where this document says "both apps" (parity in both, CI builds both, WPF keeps shipping), read
> "the Avalonia app". It ships as **PostFree** (`PostFree.exe`, display name "PostFree"), and its installer takes over the WPF app's
> `AppId`, so it upgrades a WPF install in place. The app-data folder is `ApplicationData/PostFree/`; the first start
> renames the earlier `PostFree.Avalonia` folder, so existing settings carry over.
> Tests run once at the end of the port, not per phase.

Goal: add `src/PostFree.Avalonia`, a second desktop app with the same features and look that
runs on Windows, macOS and Linux. The WPF app (`src/PostFree.Desktop`) stays the shipping Windows
client but is feature-frozen (tag `wpf-feature-freeze`): it only gets bug fixes and the
behaviour-preserving refactors this plan needs (Phase 0). Both apps open the same workspaces and talk to the same server.
Both keep the same performance budget: no UI-thread step over ~50 ms, Dispatcher work only through
`InvokeAsync`/`Post`.

Whether one app is ever retired is a later decision. It is not part of this plan.

## Approach

- **Shared:** `PostFree.Core` (already UI-free), the on-disk workspace format, the server protocol,
  and the view-models.
- **Per app:** views, theme dictionaries, window/dock shell, editor hosting, packaging.
- **How the view-models are shared:** `PostFree.Avalonia` compiles the WPF app's view-model files
  as linked source (`<Compile Include="..\PostFree.Desktop\ViewModels\**\*.cs" />`). Each app
  supplies its own `Ui.cs` (dispatcher, timers, clipboard, dialogs, file pickers). That keeps
  behaviour, bug fixes and features in one place.
- **Rejected: copying the view-models.** About 8k lines would drift, and every fix would be made
  twice. A separate shared view-model library is also unnecessary: linked files plus one `Ui`
  seam do the same job without a new assembly.
- **Rule while both apps exist:** a feature is done when it works in both apps. View-model and
  Core changes land once; views land in both. CI builds and tests both apps on every PR.

## Where we start

| | |
|---|---|
| WPF desktop code | 124 files, ~15.9k lines; 38 XAML files (views, 9 secondary windows, 7 theme dictionaries) |
| View-models | `ViewModels/` uses CommunityToolkit.Mvvm and mostly plain .NET. WPF leaks in: `Clipboard` (15 uses), `Application.Current` (12), `Dispatcher`/`DispatcherTimer`/`DispatcherPriority` (17), `MessageBox` (3), `SaveFileDialog` (1), `Brush`/`Color` (8), `Keyboard`/`ModifierKeys` (7), AvalonEdit `TextDocument` (5), modal `ShowDialog` (18) |
| Shortcuts | `Shortcuts/` is a string table (`"Ctrl+S"`) shared as-is; only the string-to-`Key` parse in `Shortcuts.Global.cs` is per app |
| Third-party UI | WPF-UI 4.3 (FluentWindow, TitleBar, SymbolIcon, Snackbar, theme manager, ~270 `ui:` control uses), AvalonEdit (code editor, folding, search panel, XSHD highlighting), AvalonDock (dock shell, layout persistence) |
| XAML features | 248 `DynamicResource`, 102 `DataTrigger`, 109 `ContextMenu`, 54 key/input bindings, 31 `Popup`, 27 `DependencyProperty`, 29 `ItemContainerStyle`, 115 `DataGrid` lines in 9 files, one `Adorner` (`UrlBox`), one `FrameworkElementFactory` (`TabIcon`), one `GroupStyle` (`UnsavedChangesView`) |
| Good news | Big lists are already flat virtualized `ListBox`es (sidebar rows, JSON tree rows, console, history), not `TreeView`s; these port directly and keep their performance. No P/Invoke or `HwndSource` anywhere |

## Running side by side

Both apps can be installed and run on the same machine at the same time.

| Concern | Decision |
|---|---|
| Identity | Exe `PostFree.Avalonia`, display name "PostFree (Avalonia)" during the parallel period, its own installer `AppId` so it doesn't upgrade or uninstall the WPF app |
| App-level files | `ApplicationData/PostFree.Avalonia/` for `settings.json`, `layout.json`, `session.bin` and `perf.log`. WPF keeps `ApplicationData/PostFree/`. Window placement, splits and the dock layout are app-specific; server sign-in is per app. Recent workspaces, server URL and git identity are not shared, which is acceptable |
| Workspace files | Shared by design: same git repo, same JSON format through `WorkspaceStore`, same `.postfree/` (secrets, cookies, history, drafts). Secrets saved by WPF use DPAPI, which the Avalonia app on Windows reads through the same `LocalState` code |
| Same workspace open in both apps | Nothing prevents it today, even with two WPF windows. Drafts and `session.json` are last-writer-wins, both apps auto-commit (git `index.lock` races), and both run scheduled monitors. Add a workspace lock in Core: `.postfree/open.lock` held open with `FileShare.None` while a workspace is open. A second app or instance gets "open in another window" and does not open it. Both apps get the lock through shared Core code (Phase 0) |

## Library map

Target: Avalonia 12 (current stable major; 12.1.4, October 2026), net10.0. Versions and licenses checked on NuGet in
October 2026. Everything below is MIT except where noted; nothing in the shipped app is paid.

| Need | WPF app | Avalonia app | Version | Notes |
|---|---|---|---|---|
| Framework | WPF | `Avalonia`, `Avalonia.Desktop` | 12.1.4 | 12.0 dropped .NET Framework/netstandard; .NET 10 is the recommended target |
| Theme + controls | WPF-UI theme and `ui:` controls | FluentAvaloniaUI (`FluentAvaloniaTheme` replaces the built-in `FluentTheme`) | 3.1.0 | WinUI 3 styles for every built-in control (Button, TextBox, ComboBox, ListBox, Menu, ToggleSwitch, AutoCompleteBox, DataGrid, notification cards) plus `FAInfoBar`, `FAProgressRing`, `FANumberBox`, `FAContentDialog`, `FATaskDialog`, `FAMenuFlyout`. Uses WinUI resource keys, as WPF-UI does: 45 of the 60 WPF-UI keys our XAML references exist under the same name. The other 15 are WPF-UI keyed styles (`DefaultUiButtonStyle`, …) that become selector styles, plus `ApplicationBackgroundBrush` → `SolidBackgroundFillColorBaseBrush` |
| Window + title bar with menu | WPF-UI `FluentWindow` + `TitleBar` | built-in `Window`, `ExtendClientAreaToDecorationsHint="True"`, own 34 px title-bar row holding the `Menu` | built in | Avalonia 12 replaced `TitleBar`/`CaptionButtons` with `WindowDrawnDecorations` and fixed the hint on Windows (drop old margin workarounds). macOS keeps native traffic lights; leave their inset free |
| macOS menu | – | built-in `NativeMenu` (window menu + `Application` app menu) | built in | Built from the same command table as the in-window menu; the in-window menu is hidden on macOS |
| Icons | WPF-UI `SymbolIcon` (`Send24`) | FluentIcons.Avalonia (`<ic:SymbolIcon Symbol="Send" />`, `FluentIcon` + `IconSize` for exact sizes) | 2.1.344 | Same fluentui-system-icons set. All 116 symbols the WPF app uses exist once the size suffix is dropped (checked against `FluentIcons.Common.Icon`, 2,938 names). A test checks that every symbol name in the XAML resolves |
| Light/dark + accent | `ApplicationThemeManager`, `SystemThemeWatcher`, `ApplicationAccentColorManager` | `FluentAvaloniaTheme.PreferSystemTheme`, `PreferUserAccentColor`; explicit choice via `Application.RequestedThemeVariant` | (FA) | `Colors.Light/Dark` become `ThemeDictionaries` instead of swapped dictionaries |
| Snackbar | WPF-UI `Snackbar` | built-in `WindowNotificationManager` | built in | FA styles the cards |
| Dialogs | `MessageBox`, WPF-UI message box, modal `ShowDialog` | `FAContentDialog` behind `Ui.ConfirmAsync`; secondary windows via `Window.ShowDialog<T>` (async) | (FA) | |
| Code editor | AvalonEdit 6.3 | `Avalonia.AvaloniaEdit` | 12.0.0 | Same object model (`TextDocument`, `FoldingManager`, `SearchPanel`, XSHD). View-models that use `TextDocument` stay shared by aliasing the namespace per app (`global using TextDocument = …`). Repo active (commits October 2026); the long-line rendering cap (PR #607) is merged but not in a release yet |
| Docking | AvalonDock + VS2013 theme | `Dock.Avalonia`, `Dock.Model.Mvvm`, `Dock.Avalonia.Themes.Fluent`, `Dock.Serializer.SystemTextJson` | 12.1.0.12 | Released October 2026, needs Avalonia ≥ 12.1.4. `Dock.Model.Mvvm` builds on CommunityToolkit.Mvvm. Model-first docking; layout saved as JSON |
| Data grid | WPF `DataGrid` | `Avalonia.Controls.DataGrid` | 12.1.2 | Comes in through FluentAvaloniaUI, which also ships its style; no extra theme include. `TreeDataGrid` is now commercial (Avalonia Pro tier): don't use |
| Response preview: HTML | none (markup in Pretty) | `Avalonia.HtmlRenderer` (`TheArtOfDev.HtmlRenderer.Avalonia`) | 12.0.0 | MIT (its HtmlRenderer core: BSD-3-Clause). Managed HTML/CSS renderer, no script. `Views/HtmlPreview.cs` drives its `HtmlContainer` directly: parse and layout on the pool, paint of the visible part only, images downloaded by us |
| Response preview: PDF | none | `PDFtoImage` (PDFium via `bblanchon.PDFium.*`, Apache-2.0) | 5.2.1 | MIT. The last release on SkiaSharp 3 (5.3+ needs SkiaSharp 4, which Avalonia 12 doesn't use). Native PDFium for win-x86/x64/arm64, osx-x64/arm64, linux-x64/arm64; publishes checked for win-x64, osx-arm64, linux-x64 |
| `DataTrigger` | WPF triggers | built in: style classes, converters, pseudo-classes (see rules below) | built in | `Xaml.Behaviors.Avalonia` 12.0.7 only if a view really needs `DataTriggerBehavior`. The old id `Avalonia.Xaml.Behaviors` stops at 11.3 |
| MVVM | CommunityToolkit.Mvvm | same package | 8.4.2 | |
| Dispatcher | `System.Windows.Threading.Dispatcher` | `Avalonia.Threading.Dispatcher.UIThread` (`InvokeAsync`, `Post`, `DispatcherTimer`) | built in | Behind `Ui.cs` in both apps; check each `Background`/`ApplicationIdle` priority. In 12, `InvokeAsync` flows the execution context |
| Clipboard | `Clipboard` (static, sync) | `TopLevel.Clipboard` (async; `TryGetTextAsync`/`SetTextAsync` extensions in 12) | built in | Behind `Ui.cs` |
| File dialogs | `Microsoft.Win32` file dialogs | `TopLevel.StorageProvider` (async) | built in | Behind `Ui.cs` |
| Fonts | Segoe UI, Cascadia Mono | JetBrains Mono 2.304 (NL and ligature families) as `avares://` assets, the default for the interface and code; OS UI font (Segoe UI, system, `Avalonia.Fonts.Inter` on Linux) as fallback | 12.1.4 | JetBrains Mono and Inter are OFL fonts |
| Headless UI tests | – | `Avalonia.Headless` + `Avalonia.Skia`, driven by our own runner (`HeadlessUnitTestSession`) | 12.1.4 | See Phase 6 |
| UI inspector | – | none | – | `Avalonia.Diagnostics` was removed in 12; its replacement (Developer Tools) is in Avalonia's paid Plus tier (€299/seat/year). Not needed: we have the `--perf` log |
| Packaging | Inno Setup (`installer/`) | Windows: same `.iss`; macOS: `dotnet publish` + script (`Info.plist`, `codesign`, `xcrun notarytool`, `hdiutil`); Linux: `appimagetool` + tarball | tools only | No packaging package in the app. `appimagetool` is MIT; the macOS steps use Xcode command-line tools |

Runners-up (one line each):

| Candidate | Why it lost |
|---|---|
| Built-in `FluentTheme` (Avalonia.Themes.Fluent) | Fluent, but not WinUI 3 styling or WinUI resource keys, and no InfoBar/NumberBox/ContentDialog; FA covers all three |
| FA `FAAppWindow` | WinUI caption buttons, splash screen and taskbar progress, but only on Windows; on macOS/Linux it is a plain `Window`. The built-in hint gives one code path everywhere |
| Semi.Avalonia 12.1 / Ursa 2.2, SukiUI 7, ShadUI, Material.Avalonia, Actipro (free themes, paid Pro) | Not the WinUI/Fluent look |
| FA `FASymbolIcon` | 442 WinUI symbols; covers 43 of the 116 the app uses |
| IconPacks.Avalonia 2.0, Material.Icons.Avalonia 3.0 | Other icon sets; FluentIcons is the exact set WPF-UI uses |
| NP.Avalonia.UniDock 1.0.51 | Last release February 2023 (Avalonia 11 era) |
| AvaloniaEdit.TextMate 12.0.0 | TextMate grammars; not needed, the XSHD files are shared with WPF |
| DialogHost.Avalonia 0.12.3, MessageBox.Avalonia 12.1.0 | FA already has `FAContentDialog`/`FATaskDialog` |
| Notification.Avalonia 2.2.0 | Still on Avalonia 11; the built-in manager is enough |
| Avalonia.Headless.XUnit 12.1.4 | Pins `xunit.v3.extensibility.core` 3.2.x; the repo is on xunit.v3 4.x, and our runner already exists |
| Verify.Avalonia 1.4.1 | Headless screenshot snapshots; add only if side-by-side screenshot review becomes a test |
| PupNet Deploy 1.10.0 (AGPL-3.0 build tool; output not affected) | AppImage/Flatpak/deb/rpm/Windows setup, no macOS; Inno already covers Windows. Add if deb/rpm/Flatpak are wanted |
| Avalonia Parcel (paid Plus tier) | Packaging that Apple's tools and `appimagetool` do for free |
| Avalonia XPF (commercial) | Runs the WPF app itself cross-platform; paid, and a different plan |

### Design fidelity

The Avalonia app must look like the WPF app, not like a generic Avalonia app.

| Aspect | WPF app | Avalonia app |
|---|---|---|
| Control styles | WPF-UI (WinUI 3 look) | FluentAvaloniaTheme (WinUI 3 look). Same brush keys, so views keep `{DynamicResource TextFillColorSecondaryBrush}` etc. unchanged |
| Palettes | `Colors.Light.xaml` / `Colors.Dark.xaml` swapped by `ThemeResources` | Same keys under `ThemeDictionaries` (`Light`, `Dark`) in one dictionary; switching is `RequestedThemeVariant` |
| Accent | System colorization colour | `PreferUserAccentColor="True"` (Windows, macOS; on Linux only some desktops report one), otherwise the default WinUI accent |
| Backdrop | Mica (`WindowBackdropType="Mica"`) | `TransparencyLevelHint` per OS + transparent window background. Windows: `Mica, None` (Windows 11 Mica, Windows 10 solid, as WPF-UI does); macOS: `AcrylicBlur, None` (vibrancy); Linux: `None`, solid `SolidBackgroundFillColorBaseBrush`. Panes keep their own solid layer brushes, so text contrast does not depend on the backdrop |
| Title bar | 34 px WPF-UI `TitleBar`, logo, menu, caption buttons | 34 px row in the extended client area: logo + `Menu`; caption buttons drawn by Avalonia on Windows/Linux, native traffic lights on macOS (menu moves to `NativeMenu`) |
| Icons | Fluent System Icons, regular, 16 / 14 / 48 px (`IconSize*` tokens) | Same set and variant; sizes from the same tokens |
| Typography | WPF-UI's Segoe UI family, 13 px compact (`ControlContentThemeFontSize`); Cascadia Mono | Bundled JetBrains Mono NL for the interface (`ContentControlThemeFontFamily`) and code (`MonoFont`), same on every OS; chain chosen font → bundled → OS UI font (`Fonts.Chain`); Preferences font pickers and a Ligatures toggle (JetBrains Mono family). Same sizes from the density dictionaries |
| Tokens + density | `Tokens.xaml`, `Density.Compact/Comfortable.xaml` | Copied with the same keys. FA reads the same WinUI size keys (`ControlContentThemeFontSize`, `TextControlThemeMinHeight`, `TextControlThemePadding`, `ListViewItemMinHeight`, `TreeViewItemMinHeight`), so density swaps one merged dictionary as in WPF. WPF-UI keyed `BasedOn` styles become selector styles |
| Shared styles | `MethodBadge`, `IconButton`, text styles in `Controls.xaml` | Ported as control themes (`IconButtonTheme`, `CaptionTextTheme`, …; first as style classes, which cost a style instance on every control of the type) |
| Check | – | Side-by-side screenshots per view on Windows in light and dark, compact and comfortable (Risks)

## XAML translation rules

The Avalonia views are written fresh from the WPF ones. Apply these rules mechanically, one view at a time:

- `Visibility` + `BoolToVis`/`InverseBoolToVis` → `IsVisible="{Binding X}"` / `{Binding !X}`. `Hidden` (keeps layout) → `Opacity="0"`.
- `DataTrigger` (102) → a state class on a themed control (`Classes.error="{Binding HasError}"` + a nested `^.error` style in its control theme) or a direct binding with a converter. Use `DataTriggerBehavior` (`Xaml.Behaviors.Avalonia`) only where neither fits.
- Property triggers / `IsMouseOver` → pseudo-class selectors (`:pointerover`, `:selected`, `:focus`).
- `ItemContainerStyle` → `<ListBox.Styles><Style Selector="ListBoxItem">…`.
- `RelativeSource AncestorType` → `$parent[Type]`; `ElementName` → `#name`.
- `DependencyProperty` / attached properties → `StyledProperty` / `AttachedProperty`; change callbacks via `Changed.AddClassHandler` in a static constructor.
- `FrameworkElementFactory` (`TabIcon`) → `FuncDataTemplate`.
- `InputBindings`/`KeyBinding` → `Window.KeyBindings`, built from the shared `Shortcuts/` table. Ctrl maps to `PlatformHotkeyConfiguration.CommandModifiers`, so macOS gets Cmd. Shortcuts are user-rebindable (Preferences → Keyboard, `Preferences.KeyOverrides`): bind gestures, menu gestures and tooltips with `{views:Keys {x:Static sc:AppShortcuts.X}}` (or `ShortcutKeys.Bind` / `ShortcutKeys.Matches` in code) instead of literal keys, so a rebind applies live; entries handled by a control or a key pattern are `Fixed`.
- `GroupStyle` (`UnsavedChangesView`) → flatten groups into header rows in the view-model (shared, so WPF can use the same rows).
- `Adorner` in `UrlBox` → Avalonia `AdornerLayer`, or an overlay in the same `Panel`.
- `po:Freeze` → drop.
- Compiled bindings (the default in Avalonia 12; `x:DataType` on every view). Binding mistakes become build errors, and compiled bindings are faster than reflection bindings.
- WPF-UI controls: `ui:Button`/`ui:TextBox`/`ui:ListView`/`ui:ToggleSwitch` → the built-in control (FA styles it); `ui:InfoBar` → `FAInfoBar`; `ui:ProgressRing` → `FAProgressRing`; `ui:SymbolIcon Symbol="Send24"` → `ic:SymbolIcon Symbol="Send"`; `Appearance="Primary"` → `Classes="accent"`.

## Phases

Each phase ends with both apps building and their tests green. The WPF app keeps shipping throughout.

### Phase 0: the shared seam (in the WPF app, behaviour-preserving)

1. Add `Ui.cs` to the WPF app: `Post`, `InvokeAsync`, `StartTimer`, `CopyTextAsync`, `ConfirmAsync`, `PickSaveFileAsync`, `PickFolderAsync`. Route every `Application.Current`, `Dispatcher*`, `Clipboard`, `MessageBox` and file-dialog call in `ViewModels/` through it.
2. Make the 18 modal `ShowDialog` call sites async (`Task<bool?>`). Avalonia's `ShowDialog` is async only.
3. Move `Brush`/`Color` values out of view-models (`RealtimeSession`, `ResponseViewModel.Tree`) into converters or theme keys; view-models expose enums/strings.
4. Move the `Keyboard.Modifiers` reads out of view-models; views pass a flag.
5. Move the app-data folder name into one constant per app (`AppSettings`, `DockShell` layout path, `ServerSession`, `Perf`).
6. Workspace lock in Core (see "Running side by side"), with a Core test.
7. Guard the `ServerSession` DPAPI calls with `OperatingSystem.IsWindows()`. `LocalState` already does; `ServerSession` would throw `PlatformNotSupportedException` elsewhere.

Exit: `grep "System.Windows" ViewModels/` hits only the AvalonEdit `TextDocument` alias, and the WPF app behaves exactly as before.

### Phase 1: the Avalonia project

- `src/PostFree.Avalonia` (net10.0; Avalonia 12.1, FluentAvaloniaUI, FluentIcons.Avalonia, Avalonia.AvaloniaEdit, Dock.Avalonia + Fluent theme + System.Text.Json serializer; DataGrid comes through FluentAvaloniaUI) in `PostFree.slnx`. It links `ViewModels/**`, `Shortcuts/**` (minus the key parser) and `AppSettings.cs` from the WPF project, and has its own `Ui.cs`. Package versions go in `Directory.Packages.props`.
- Theme: `FluentAvaloniaTheme`, then port `Tokens.xaml`, the density dictionaries, `Colors.Light/Dark` as `ThemeDictionaries`, shared styles (`MethodBadge`, `IconButton`, text styles), and the logo (`Assets/Logo.xaml`; the DrawingImage syntax is the same).
- Fonts: JetBrains Mono ships as `avares://` assets, one folder per family so the default NL family loads only its five files; installed families are listed on the pool, once, when Preferences opens.
- `Perf.cs` equivalent: `TopLevel.RequestAnimationFrame` instead of `CompositionTarget.Rendering`, the same stall watchdog (a background thread timing `Dispatcher.UIThread.Post` round-trips), and the same `--perf` log format so numbers compare directly with WPF.

### Phase 2: shell

`MainWindow` (title bar, menu, toolbar, status bar), a Dock.Avalonia layout matching `DockShell` (sidebar, request documents, response, console) with save/restore, quick open, command palette, cheat sheet, welcome view. This is the riskiest phase: build it first and run it against the large perf workspace before porting anything else.

### Phase 3: editors

`CodeEditor` / `EditorSupport` / `ResponseFolding` on AvaloniaEdit: XSHD highlighting with theme-aware colours, folding, the find bar, current-line and selection brushes, large-response handling. Check that the 50 ms budget holds when a multi-MB JSON response loads, including a single-line minified one: the long-line rendering cap in AvaloniaEdit is merged but unreleased after 12.0.0, so take the first release that has it or keep the WPF app's own guard.

### Phase 4: views

Port in dependency order, one focused PR per group:

1. `KeyValueGrid`, `AuthEditor`, `UrlBox`, `TabIcon`
2. `RequestView`, `ResponseView` (JSON tree rows, headers/cookies grids, tests, console), `ResponseHistoryView`
3. `SidebarView`, `EnvironmentsView`, `FolderView`, `UnsavedChangesView`
4. `WebSocketView`, `GrpcView`

### Phase 5: secondary windows and platform work

- Windows: collection runner, cookies, history, mock server, monitors, server sign-in, server workspaces, sync conflict.
- Secrets off Windows: `LocalState` stores secrets in plain text there today (marked with a `NOTE`) and `ServerSession` uses DPAPI. Add one `SecretProtector` in Core: DPAPI on Windows (unchanged, so both apps read each other's secrets), Keychain on macOS (`security` CLI or Security.framework), libsecret on Linux (`secret-tool`). If no keyring is available, refuse to save rather than write plain text.
- Native libraries: confirm LibGit2Sharp's bundled binaries load on `osx-arm64`, `osx-x64` and `linux-x64` (gRPC and Jint are managed code).

### Phase 6: tests, CI, packaging

- Tests: the existing `PostFree.Desktop.Tests` stay as they are. Add `tests/PostFree.Avalonia.Tests` on `Avalonia.Headless` + `Avalonia.Skia` (`HeadlessUnitTestSession`, not `Avalonia.Headless.XUnit`, which pins xunit.v3 extensibility 3.x) that runs the same view-model scenarios (link the shared test bodies; each project keeps its own `Sta.cs`-style runner) plus Avalonia-specific view tests. CI runs it on Windows, macOS and Linux.
- Packaging:
  - Windows: reuse `installer/PostFree.iss` with `/D` overrides for `AppName`, `AppExe`, `AppId` and `PublishDir`; `installer/build.ps1` gets an `-App Wpf|Avalonia` switch. Both installers can be installed together.
  - macOS: `dotnet publish -r osx-arm64` / `osx-x64`, a script that builds the `.app` bundle (Info.plist, `.icns` built from `art/png`), `codesign`, `xcrun notarytool`, `hdiutil` for the `.dmg`. Needs a paid Apple Developer ID.
  - Linux: `appimagetool` AppImage plus a tarball, each with a `.desktop` file and the PNG icons from `art/png`.
  - `art/render.ps1` stays a Windows-only dev tool (it uses WPF to rasterize); add `.icns` output to it.

## Parity checklist

The Avalonia app is "at parity" when every row passes on Windows, macOS and Linux:

- [ ] Every entry in the `Shortcuts/` registry, every menu item and every command-palette command
- [ ] Shell: dock layout save/restore, quick open, cheat sheet, welcome view, status bar, density and light/dark switching
- [ ] Request/response: HTTP, GraphQL, WebSocket, gRPC; auth editors; JSON tree, filter, folding, find; response history and compare
- [ ] Sidebar: tree operations, drag/drop, environments, history, monitors
- [ ] Windows: runner, cookies, git history, mocks, monitors, server sign-in/workspaces, sync conflicts
- [ ] Interop: a workspace edited in either app opens cleanly in the other; secrets and cookies carry over on Windows
- [ ] Perf: cold start no slower than WPF; the stall watchdog reports nothing over 50 ms on the perf workspace for open, filter, expand all, send, large response and sync

## Features added in the Avalonia app only

- **Plugin system, foundation done.** Contract and Core layer are in; shell integration is next. Plan and status: [`plugin-system.md`](plugin-system.md).
- **SQL client (Databases), done.** PostgreSQL (Npgsql) and SQLite (Microsoft.Data.Sqlite) behind `ISqlEngine` in `PostFree.Core/Sql`. Connections, groups and saved queries are workspace files under `databases/`, written through `WorkspaceStore` (`WorkspaceStore.Databases.cs`, pinned by `SqlStorageTests`). Remote changes and deletes there go through `ApplyRemote*` to `DatabasesViewModel.ApplyRemote`. The view-models are in `ViewModels/Databases`, the views in `Views/Databases`; the results grid is the drawn `SqlGrid`. `bodong.Avalonia.PropertyGrid` shows the connection dialog's Advanced settings, Preferences > SQL and object properties. The publish is single-file and not trimmed, so the grid's reflection needs no annotations. Shortcuts are in `Shortcuts.Sql.cs`, tests in `DatabasesTests` and the Core `Sql*` / `*EngineTests` (the PostgreSQL ones use Testcontainers and skip without Docker).
  - Open: database tabs are not restored with the session.
  - Open: no per-cell screen-reader peers in `SqlGrid`.
  - Open: MySQL / SQL Server would each be one more `ISqlEngine`.
- **Message brokers (RabbitMQ), done.** The management plugin's pages over its HTTP API (`RabbitApi` in `PostFree.Core/Brokers`, plain `HttpClient`), with AMQP 0-9-1 (`RabbitAmqp`, RabbitMQ.Client) for the live tail, publisher confirms and the firehose. Lists are `RabbitTableSpec`s (`RabbitTables`: columns asked with `columns=`, server-side paging for queues / exchanges / connections / channels) drawn by `SqlGrid` through `BrokerTableViewModel` (diffed by key; unchanged pages don't repaint). Brokers are workspace files under `brokers/` (`WorkspaceStore.Brokers.cs`, pinned by `BrokerStorageTests`); passwords in local state. View-models in `ViewModels/Brokers` (`BrokerTabBase` polls only while its view is attached, skips while minimized, backs off when unreachable), views in `Views/Brokers`, every form is one `BrokerFormDialog`. Charts: `RabbitCharts.Group` puts series on shared axes with fixed colour slots (`ChartSeries1..8Brush` in `Colors.axaml`), drawn by `BrokerTimeChart` (nice scale, hover readout); node usage bars from `RabbitCharts.NodeUsage`; the **Topology** page is `RabbitTopology` (layered layout in Core, three reads at once) drawn by `BrokerTopologyMap` (drag a node: `Positions` by node key, saved per broker and virtual host in local state by `BrokerTabViewModel.SaveTopologyLayout`). Health panel: `RabbitHealth` (checks via `RabbitApi.HealthReadsAsync`, read beside the overview at most every 15 s and assessed off the UI thread; every queue (5,000: ~170 ms on the broker), 500 connections sorted by state). Lists: `BrokerTableViewModel` gives `ISqlGridSource.Cue` (state dots, depth bars, consumer warning, trend sparklines; worked out per changed page, only for the columns that can have one) and `MenuItems` (right-click), plus `FilterActions` (bulk over `RabbitApi.MatchingAsync`). Queue trends come with the page once a minute and are reused by key between (with them a 500-queue page costs the broker 134 → 250 ms, so they aren't read every refresh). Shortcuts in `Shortcuts.Brokers.cs`; tests in `BrokersTests` and the Core `Rabbit*` / `BrokerStorageTests` (the broker ones use Testcontainers `rabbitmq:4-management` with the shovel and federation plugins, and skip without Docker). Measured: a page of 500 of 5,000 queues is fetched and projected off the UI thread in about 100 ms (projection 4 ms, 0.5 MB, `RabbitPerfTests`); applying it on the UI thread takes under 1 ms, and 1 s polling showed no UI stall over 50 ms.
  - Open: no broker groups (a flat `brokers/` folder); the `DbGroup` layout is the upgrade if a workspace holds many brokers.
- **Script library, done.** `scripts/` holds `.js` modules and `.sql` scripts in folders (`WorkspaceStore.Scripts.cs`: list, write, move, delete; plain UTF-8 LF files, `Mutated` for realtime). `require('scripts/…')` resolves in `ScriptLibraries.LibraryScript` (inside scripts/, links checked by `ScriptFiles.Resolve`) and runs CommonJS-style in the same engine, once per run. View-models in `ViewModels/Scripts` (`ScriptLibraryViewModel`: the pane's tree, writes on the pool one at a time, then a re-read; `ScriptFileTabViewModel`: a module's editor), views in `Views/Scripts`; a `.sql` script opens in a `SqlQueryTabViewModel` whose `SavedQuery.Path` is the library file. Tests: Core `ScriptLibraryTests`, app `ScriptLibraryPaneTests`.
- **Ansible builder, done.** `ansible/` holds plain Ansible: playbooks, YAML inventories, roles (`WorkspaceStore.Ansible.cs`, text through the atomic write). The model in `PostFree.Core/Ansible` is the YAML mapping itself (`AnsibleMap` entries keep unknown keys, their order and node styles; typed accessors for what the forms edit; new keys go in by rank), written by our own block emitter (`AnsibleYaml`), pinned by `AnsibleTests`. Module schemas are the embedded `modules.json` (`ModuleCatalog`, fuzzy search over `FuzzyMatch`); `AnsibleValidator` and `AnsibleVariables` give the problems list and `{{ ` completion. Runs go through `IAnsibleRunner`: `AnsibleShellRunner` runs `AnsibleCommandLine.Build`'s POSIX script (secrets on stdin into a private temp dir, never in argv) via `LocalAnsibleRunner` (`sh -c`) or `WslAnsibleRunner` (`wsl.exe -e sh -c` with the script base64-encoded); `SshAnsibleRunner` runs the same script on a saved host through an `IAnsibleControlHost` (`SshControlHost`: pooled `RunAsync`, SFTP upload into a `mktemp -d` folder, the script base64-encoded with its stdin, TERM to the process group on cancel, the folder removed in `finally`). Hosts come in through `IAnsibleInventorySource` (`InfraInventorySource`, `SavedHostsInventorySource`; the latter also as one-line JSON in `AnsibleRunRequest.InventoryJson`, passed on stdin like the secrets). Tests: Core `AnsibleSshTests` (fake control host). Output is parsed line by line from the default callback (`AnsibleRunResult`). View-models in `ViewModels/Ansible`, views in `Views/Ansible` (the task form's inputs are built per type by `AnsibleParamTemplate`, YAML highlighting is `YamlSyntax`). Measured on a 1,000-task playbook (208 KB): rendering the preview 5 ms and validating 8 ms per edit on the UI thread (after a 150 ms pause), parsing 35 ms on the pool. Tests: Core `AnsibleTests` (round trips, format, catalog, validation, command line and a stand-in `ansible-playbook` run through `sh`, output parsing, export), app `AnsibleBuilderTests`.
  - Open: comments inside a file, anchors and aliases don't survive a rewrite (YamlDotNet's representation model drops them).
  - Open: INI inventories and `group_vars/` / `host_vars/` aren't edited; Ansible tabs aren't restored with their unsaved edits.
  - Moving: drag and drop in `ScriptsPaneView` (in-process `DataFormat`, as the Databases pane) or **Move to folder…**, both through `ScriptLibraryViewModel.MoveAsync`; `require('` completes `CompletionContext.Modules` (the pane's module names, snapshotted when the popup opens).
  - Open: the grid keeps its selection by row index, so a refresh that reorders a page (a sort on a changing rate) moves the selection.
- **Terminal, done.** `PostFree.Core/Terminal`: `TerminalEmulator` (VT500-style parser, UTF-8 split anywhere, xterm modes and replies) over `TerminalBuffer` (screen + scrollback as one ring of `TerminalRow`s; a row's `Version` is the dirty tracker), `TerminalInput` (key, paste, mouse and focus encoding), `TerminalSession` (reads and parses on its own thread under `Sync`, one writer for input) over `ITerminalConnection` (read / write / resize / `Completion`; `LocalPty`: ConPTY on Windows, `posix_openpt` + `posix_spawn` elsewhere; `Ssh/SshShellConnection`: an SSH shell channel). Tabs are `TerminalTabViewModel`s opened with `WorkspaceViewModel.OpenTerminal(name, size => connection)`; the view is the drawn `Views/Terminal/TerminalView` (a visual per row with cached glyph runs, rebuilt only when its row's version moves, one update per animation frame). Colours are the `Terminal*` keys in `Colors.axaml`, settings `AppSettings.Terminal`, keys `Shortcuts.Terminal.cs`, tests `TerminalTests` (Core, with the parser benchmark) and `TerminalTabTests`. Measured: 4.3 MB of mixed output parses at ~80 MB/s with 2 KB allocated; 5 MB through a tab took 11 frames, the worst 7.5 ms.
  - Open: no reflow on resize; no IME composition window; the POSIX pty is built but not yet run on macOS / Linux CI.

- **Remote hosts (SSH), foundation done.** SSH.NET behind `SshConnections` in `PostFree.Core/Ssh` (one per workspace, `WorkspaceViewModel.Hosts.Connections`): one pooled `SshClient` per host (`ConnectAsync` → `SshLease`, kept 5 min idle, reopened when the `SshTarget` changes or the connection drops), jump hosts as pooled hosts with a local forward over the hop (direct-tcpip), `OpenSftpAsync`, `RunAsync` / `SshExec.StreamAsync`, `StartTunnelAsync` (local, remote, dynamic), `TestAsync`, `ProbeAsync`. Host keys: `KnownHosts` (`.postfree/known_hosts`, OpenSSH format), unknown or changed keys go to `ConfirmHostKey` (a dialog through `Ui`). Hosts are workspace files under `hosts/` (`WorkspaceStore.Hosts.cs`, pinned by the Core `HostsTests`); secrets, favourites and recents in local state. View-models in `ViewModels/Hosts`, views in `Views/Hosts`. Other features plug in with `HostActions.Register` (menu entries and double-click on a host; ids `terminal`, `files`, `rdp`). Remote desktop from a host: `HostsViewModel.Rdp.cs` (`RdpHost.Settings` in Core maps the host file, jump hosts go through a local tunnel owned by the session tab; app test `HostRemoteDesktopTests`, Core `RdpHostTests`). Shortcuts in `Shortcuts.Hosts.cs`; pane test in the Avalonia `HostsTests`. Organizing lives in `HostsViewModel.Organize.cs` (placing keeps every other `Seq`, so a move rewrites few files; test `HostsOrganizeTests`). The pane's rows are a `RowList` updated by the run that differs, and a favourite or a recent rebuilds only the sections, so folder rows keep their containers and the selection; `HostsPerfTests` (explicit) times its UI-thread steps with 3,000 hosts.
  - Open: no ssh-agent (SSH.NET has no agent client); `~/.ssh/known_hosts` isn't read; ssh_config `Include` / `Match` are skipped.
- **SSH terminal, files and commands, done.** `HostsViewModel.RegisterSshActions` (run by its constructor) adds **Open terminal** and **Files (SFTP)**. Terminal: `Core/Ssh/SshShellConnection` (an `ITerminalConnection` over a `ShellStream` on the pooled lease; window-change on resize; exit status and signals read from the channel's internal requests by reflection, a dropped connection gives `EndMessage`). Files: `IRemoteFiles` (`SftpRemoteFiles`, one SFTP session per tab), `RemotePath` / `RemotePermissions`, `TransferQueue` (3 at a time, cancel, retry, conflict answer with "for all", `.part` downloads), `SftpTabViewModel` (listings cached per folder, rows built on the pool) and `Views/Hosts/SftpView`. Editing: `RemoteFileTabViewModel` (size cap, binary check, `RemoteText.WriteAtomicAsync`, the stamp check, the diff through `DiffViewModel`). Snippets: `HostSnippet` files under `hosts/snippets/` (loaded with the host tree), `SnippetVariables`, `HostsViewModel.Snippets.cs`. Broadcast: `Core/Ssh/Broadcast` and `BroadcastTabViewModel`. Tests: Core `SshShellTests`, `SftpTests` (with `MemoryRemoteFiles`, linked into the Avalonia tests), `SnippetsTests`; Avalonia `RemoteHostsTabsTests`. User guide: `ssh-sessions.md`.
  - Open: the live-server test (`HostsTests.Live_server_trust_exec_pool_and_tunnel`) is explicit and needs a server from the environment.
- **Server management and remote logs, done.** `PostFree.Core/ServerOps`: `IRemoteExec` (run, stream and list with standard input; `SshRemoteExec` over the pooled connection), `Sudo` (`sudo -S` with the stored password on stdin, else `sudo -n`), parsers in `LinuxStats` (facts, `/proc` samples and rates, df, ip, health), `Services` (systemctl JSON or table, docker), `Processes` (ps with `/proc/[pid]/stat` ticks, tree, ss) and `RemoteLogs` (commands, journal JSON, level and time detection, `RemoteLogBuffer`: capped, merged by time). View-models in `ViewModels/Ops` (`ServerTabViewModel` per host, live only while its view is attached; `RemoteLogsTabViewModel`, streams parsed on the pool and applied through `UiBatch`), views in `Views/Ops` (`HighlightText` for search matches). Host actions `server` and `logs` (`WorkspaceViewModel.RegisterServerActions`, at app start); `WorkspaceViewModel.RemoteExecOverride` scripts hosts in tests. Keys `Shortcuts.ServerOps.cs`; tests `ServerOpsTests` (Core, plus an explicit live test) and `ServerOpsTabTests`.
  - Open: Linux only (Windows over PowerShell is the noted upgrade path); journal sources bring every field; times without a zone are read as local time.

- **Remote desktop (RDP), done.** Entry point `WorkspaceViewModel.OpenRemoteDesktopAsync(RdpSettings, password)` (`ViewModels/Rdp`): Windows opens an `RdpTabViewModel`, macOS/Linux start the external client (`RdpLauncher` in `PostFree.Core/Rdp`: Windows App via `open`, FreeRDP with the password on stdin, Remmina; `.rdp` files from `RdpFile`, no password, in `.postfree/temp/rdp`). Recents and saved passwords are local state (`WorkspaceViewModel.Rdp.cs`). On Windows `Views/Rdp/RdpActiveX` hosts mstscax (newest `MsRdpClient*NotSafeForScripting`) in atl.dll's `AtlAxWin`, on a session thread of its own (STA + message loop: the control's first Connect is ~200 ms of synchronous work), through built-in COM interop (IDispatch interfaces by DISPID, one vtable interface; the publish isn't trimmed, so it works single-file). `RdpSessionHost` (a `NativeControlHost`) re-parents the window into the tab and back to a parking window, so tab switches and rebuilt views keep the session; `RdpView` hides it while the tab is hidden or a dialog / the palette is open (airspace). `NativeControlHost` needs `app.manifest` (Windows 10 `supportedOS`). Tests: Core `RdpTests`, `RdpSessionTests` (the real control, Windows only).
  - Open: floating a session tab is untested; in-window layers other than dialogs and the palette (the auto-hidden console flyout, dock drop targets) draw under the session.

## Rough sizing (one developer)

| Phase | Weeks |
|---|---|
| 0 shared seam, workspace lock | 1–1.5 |
| 1 project, theme, perf | 1 |
| 2 shell + docking | 1.5–2 |
| 3 editors | 1 |
| 4 views | 2–3 |
| 5 windows, secrets | 1.5 |
| 6 tests, CI, packaging | 1.5 |
| **Total to parity** | **~9.5–11.5** |

After parity, every new feature costs extra view work in the second app (the view-model work is shared). Expect roughly +30–50% on UI-heavy features.

## Risks

| Risk | Mitigation |
|---|---|
| The two apps drift (a feature lands in one view only) | Feature is done only when both views have it; CI builds both; the parity checklist is re-run before each release |
| Linked view-model files break one app (a WPF type sneaks back into `ViewModels/`) | The Avalonia build fails immediately because it has no WPF references; keep it in CI from Phase 1 |
| Both apps edit one workspace at the same time | Workspace lock (Phase 0) |
| Dock.Avalonia behaves differently from AvalonDock (floating windows, drag targets, persistence) | Phase 2 comes first and is tested on its own; if it falls short, fall back to a fixed split layout with `GridSplitter`s and no floating panels |
| `Dock.Avalonia.Themes.Fluent` is built against the built-in Fluent theme, not FA | Check the dock tabs and splitters under `FluentAvaloniaTheme` in the Phase 2 spike; restyle with the same WinUI brush keys if they look off |
| FluentAvaloniaUI is essentially a one-maintainer project, and Avalonia majors break it (FA 3.0 shipped in June 2026, ten weeks after Avalonia 12.0) | Views use built-in controls that FA only styles; FA-only controls are few (`FAInfoBar`, `FAProgressRing`, `FANumberBox`, `FAContentDialog`). Pin Avalonia to the version FA supports; fallback is the built-in `FluentTheme` plus our palette keys |
| Avalonia tooling drifts to paid tiers (Developer Tools, Parcel, TreeDataGrid) | Use none of them; the plan relies only on MIT packages and free OS tools |
| 102 `DataTrigger`s make the XAML port slow and error-prone | Mechanical rules above; compiled bindings catch broken paths at build time |
| Text rendering and DPI look different (Skia vs DirectWrite) | Same font assets on every OS; review screenshots of the two apps side by side per view |
| Secrets on macOS/Linux | No release on those platforms until `SecretProtector` is done (Phase 5) |
