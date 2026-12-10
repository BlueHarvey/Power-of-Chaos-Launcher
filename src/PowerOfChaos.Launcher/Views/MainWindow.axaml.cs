using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PowerOfChaos.Launcher.Core;
using PowerOfChaos.Launcher.Core.Artwork;
using PowerOfChaos.Launcher.Core.Collections;
using PowerOfChaos.Launcher.Core.Decks;
using PowerOfChaos.Launcher.Core.Discovery;
using PowerOfChaos.Launcher.Core.Launching;
using PowerOfChaos.Launcher.Core.Localization;
using PowerOfChaos.Launcher.Core.Storage;
using PowerOfChaos.Launcher.ViewModels;

namespace PowerOfChaos.Launcher.Views;

public partial class MainWindow : Window
{
    private readonly SettingsStore _store = new();
    private readonly GameDiscovery _discovery = new();
    private readonly GameSessionService _sessions;
    private readonly TemporaryCollectionService _temporaryCollections;
    private TemporaryCollectionState _temporaryState = new(false, true, null, "Checking temporary collection…");
    private readonly GamePortraitLoader _portraits = new();
    private readonly NativeCardArtworkReader _cardArtwork = new();
    private readonly NativeCardNameReader _cardNames = new();
    private readonly ObservableCollection<CollectionGameViewModel> _collectionRows = [];
    private readonly Dictionary<string, CancellationTokenSource> _galleryLoads = [];
    private readonly HashSet<string> _galleryAttempted = [];
    private readonly ObservableCollection<GameCardViewModel> _cards = [];
    private readonly Dictionary<GameCardViewModel, PortraitPixels> _portraitSources = [];
    private LauncherSettings _settings = new();
    private CancellationTokenSource? _scanCancellation;
    private CancellationTokenSource? _portraitCancellation;
    private CancellationTokenSource _portraitResizeCancellation = new();
    private CancellationTokenSource? _collectionCancellation;
    private bool _busy;
    private bool _closeWhenIdle;
    private bool _closed;
    private bool _pendingLaunch;
    private bool _settingsReady;
    private bool _savingMod;
    private bool _renderingCardLanguage;
    private bool _renderingGameLanguage;
    private bool _choosingSource;
    private string _page = "library";
    private Func<string>? _noticeText;
    private string _copyCaption = "Copy";
    private string _collectionStatusEnglish = "Add a game folder to see your collection.";
    private string? _collectionSaveName;
    private static LauncherText Texts => LauncherText.Current;
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public MainWindow() : this(new TemporaryCollectionService()) { }

    public MainWindow(TemporaryCollectionService temporaryCollections, CardCollectionReader? collections = null)
    {
        ArgumentNullException.ThrowIfNull(temporaryCollections);
        _temporaryCollections = temporaryCollections;
        _profiles = new PlayerProfiles(temporaryCollections, collections: collections);
        _sessions = new GameSessionService(temporaryCollections: temporaryCollections, profiles: _profiles);
        InitializeComponent();
        AppVersionCaption.Text = Texts.Format("Version {0}", ReleasePackageProbe.Version);
        AboutVersionCaption.Text = AppVersionCaption.Text;
        CardLanguageSelector.ItemsSource = CardLanguages.All;
        GameCards.ItemsSource = _cards;
        foreach (var game in GameCatalog.All)
        {
            var row = new CollectionGameViewModel(new(game.Id, CollectionSnapshot.TotalFor(game.Id), null, "Game not added"));
            row.PropertyChanged += CollectionRowChanged;
            _collectionRows.Add(row);
        }
        CollectionGames.ItemsSource = _collectionRows;
        Texts.LanguageChanged += LanguageChanged;
        _sessions.SessionsChanged += SessionsChanged;
        Opened += async (_, _) => await InitializeAsync();
        ScalingChanged += (_, _) => RefreshPortraitThumbnails();
        Activated += async (_, _) =>
        {
            if (_settingsReady && !_closed && !_savingMod)
            {
                ReadProfiles();
                await RefreshTemporaryCollectionAsync();
                await RefreshSessionsAsync();
                await RefreshCollectionAsync();
                await RefreshProfileStatsAsync();
            }
        };
        Closing += (_, e) =>
        {
            if (_pendingLaunch || _savingMod || GameCatalog.All.Any(g => _sessions.IsRunning(g.Id)))
            {
                e.Cancel = true;
                _closeWhenIdle = true;
                WindowState = WindowState.Minimized;
                Notice(_savingMod ? "The launcher will close after saving your settings." : "The launcher will close when the current game session ends.");
            }
        };
        Closed += async (_, _) =>
        {
            _closed = true;
            Texts.LanguageChanged -= LanguageChanged;
            _scanCancellation?.Cancel();
            _portraitCancellation?.Cancel();
            _portraitCancellation?.Dispose();
            _portraitResizeCancellation.Cancel();
            _portraitResizeCancellation.Dispose();
            _portraitSources.Clear();
            _collectionCancellation?.Cancel();
            _collectionCancellation?.Dispose();
            ResetGalleryArtwork();
            foreach (var row in _collectionRows)
            {
                row.PropertyChanged -= CollectionRowChanged;
                row.Dispose();
            }
            foreach (var card in _cards) card.Dispose();
            _sessions.SessionsChanged -= SessionsChanged;
            await _sessions.DisposeAsync();
        };
    }

    private async Task InitializeAsync()
    {
        try
        {
            var loaded = await _store.LoadAsync();
            if (_closed) return;
            _settings = loaded;
            Texts.SetLanguage(_settings.CardLanguage);
            RenderGameLanguageSelector();
            CollectionSaveInput.Text = _settings.CollectionSavePath;
            ReadProfiles();
            try { _profiles.RecoverIfNeeded(_settings.Installations); }
            catch (Exception error) when (IsProfileError(error)) { Notice(error.Message); }
            await RefreshTemporaryCollectionAsync();
            if (_closed) return;
            await RefreshOpponentDecksAsync();
            if (_closed) return;
            RenderLibrary();
            RenderLocations();
            await RefreshSessionsAsync();
            if (_closed) return;
            if (_store.LastWarning is { } settingsWarning) Notice(settingsWarning);
            else if (_sessions.LastWarning is { } playtimeWarning) Notice(playtimeWarning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Notice("Settings could not be loaded. You can add your game folder again.");
        }
        finally
        {
            _settingsReady = true;
            if (!_closed) RefreshModControls();
        }
    }

    private void RenderLibrary()
    {
        ResetGalleryArtwork();
        _portraitCancellation?.Cancel();
        _portraitCancellation?.Dispose();
        _portraitCancellation = new CancellationTokenSource();
        _portraitResizeCancellation.Cancel();
        _portraitResizeCancellation.Dispose();
        _portraitResizeCancellation = new CancellationTokenSource();
        _portraitSources.Clear();
        var selectedGameId = (GameCards.SelectedItem as GameCardViewModel)?.Installation.GameId;
        var retired = _cards.ToArray();
        _cards.Clear();
        foreach (var card in retired) card.Dispose();
        foreach (var game in GameCatalog.All)
        {
            var installed = _settings.Installations.FirstOrDefault(i => i.GameId == game.Id);
            if (installed is not null)
            {
                var card = new GameCardViewModel(installed);
                card.SetLaunchPending(LaunchBlocked);
                _cards.Add(card);
            }
        }
        GameCards.SelectedItem = _cards.FirstOrDefault(card => card.Installation.GameId == selectedGameId)
            ?? _cards.FirstOrDefault();
        LibraryEmpty.IsVisible = _cards.Count == 0;
        InstalledLibrary.IsVisible = _cards.Count > 0;
        GameCount.Text = Texts.Format("{0} of 3 games installed", _cards.Count);
        RescanMenu.IsEnabled = !_busy && _settings.SearchRoots.Count > 0;
        RescanButton.IsEnabled = RescanMenu.IsEnabled;
        foreach (var card in _cards) _ = LoadPortraitAsync(card, _portraitCancellation.Token);
        foreach (var card in _cards) _ = LoadBuildStatusAsync(card, _portraitCancellation.Token);
        _ = RefreshCollectionAsync();
    }

    private async Task LoadPortraitAsync(GameCardViewModel card, CancellationToken cancellationToken)
    {
        try
        {
            var pixels = await _portraits.LoadAsync(card.Installation, cancellationToken).ConfigureAwait(false);
            if (pixels is null || cancellationToken.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_closed && !cancellationToken.IsCancellationRequested && _cards.Contains(card))
                {
                    _portraitSources[card] = pixels;
                    _ = UpdatePortraitThumbnailAsync(card, pixels, _portraitResizeCancellation.Token);
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or InvalidOperationException or NotSupportedException)
        {
            // Artwork is optional: retain a usable game row when it cannot be loaded.
        }
    }

    private async Task LoadBuildStatusAsync(GameCardViewModel card, CancellationToken cancellationToken)
    {
        try
        {
            var status = await GameBuildSupport.CheckAsync(card.Installation, cancellationToken);
            if (!_closed && !cancellationToken.IsCancellationRequested && _cards.Contains(card)) card.SetBuildStatus(status);
        }
        catch (OperationCanceledException) { }
    }

    private void RefreshPortraitThumbnails()
    {
        if (_closed) return;
        _portraitResizeCancellation.Cancel();
        _portraitResizeCancellation.Dispose();
        _portraitResizeCancellation = new CancellationTokenSource();
        foreach (var (card, pixels) in _portraitSources)
            _ = UpdatePortraitThumbnailAsync(card, pixels, _portraitResizeCancellation.Token);
    }

    private async Task UpdatePortraitThumbnailAsync(GameCardViewModel card, PortraitPixels pixels,
        CancellationToken cancellationToken)
    {
        // Prepare the actual display-pixel footprint off the UI thread, including fractional monitor scaling.
        var scale = double.IsFinite(RenderScaling) && RenderScaling > 0 ? Math.Min(RenderScaling, 8) : 1;
        var width = (int)Math.Ceiling(280 * scale);
        var height = (int)Math.Ceiling(209 * scale);
        try
        {
            var thumbnail = await Task.Run(() => PortraitThumbnail.Create(pixels, width, height, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_closed && !cancellationToken.IsCancellationRequested && _cards.Contains(card)
                    && _portraitSources.TryGetValue(card, out var current) && ReferenceEquals(current, pixels))
                    card.SetPortrait(thumbnail);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Keep optional artwork failures from disabling a game row.
        }
    }

    private void RenderLocations()
    {
        LocationRows.Children.Clear();
        if (_settings.SearchRoots.Count == 0)
        {
            var empty = new TextBlock { Classes = { "quiet" }, Margin = new Avalonia.Thickness(0, 14) };
            empty.Bind(TextBlock.TextProperty, new Binding("Value") { Source = Texts.Entry("no game path added") });
            LocationRows.Children.Add(empty);
            return;
        }
        foreach (var root in _settings.SearchRoots)
        {
            var remove = new Button { Classes = { "secondary" }, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
            remove.Bind(ContentControl.ContentProperty, new Binding("Value") { Source = Texts.Entry("Remove") });
            var path = new CopyPathButton { FilePath = root, Content = root, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16 };
            Grid.SetColumn(remove, 1);
            grid.Children.Add(path); grid.Children.Add(remove);
            var content = new StackPanel { Spacing = 12, Children = { grid } };
            foreach (var game in _settings.Installations.Where(game => string.Equals(game.DiscoveryRoot, root, PathComparison)))
                content.Children.Add(EditionRow(game));
            LocationRows.Children.Add(new Border { Classes = { "panel" }, Padding = new Avalonia.Thickness(18), Child = content });
            remove.Click += async (_, _) => await RemoveLocationAsync(root);
        }
    }

    /// <summary>One registered edition of a game with the voice language Play matches it by.</summary>
    private Control EditionRow(GameInstallation game)
    {
        var title = GameCatalog.Get(game.GameId).Title;
        var detected = new TextBlock { Classes = { "caption" }, FontSize = 11, TextWrapping = TextWrapping.Wrap,
            IsVisible = !game.VoiceLanguageIsExplicit, Text = DetectedVoiceText(game.VoiceLanguage) };
        // Another language edition is often another executable revision; say here whether the mods apply to it.
        var support = new TextBlock { Classes = { "caption" }, FontSize = 11, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var names = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = Path.GetDirectoryName(game.ExecutablePath), Classes = { "caption" }, FontSize = 11,
                    TextWrapping = TextWrapping.Wrap },
                detected, support
            } };
        _ = FillBuildSupportAsync(game, support);
        var selector = new ComboBox
        {
            MinWidth = 190, VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = new[] { Texts.Translate("Detect automatically") }
                .Concat(CardLanguages.All.Select(language => language.DisplayName)).ToArray(),
            SelectedIndex = game.VoiceLanguageIsExplicit
                ? CardLanguages.All.ToList().FindIndex(language => language.Id == game.VoiceLanguage) + 1 : 0,
            IsEnabled = _settingsReady && !_savingMod && !_busy && !_pendingLaunch && !_sessions.AnyRunning
        };
        Avalonia.Automation.AutomationProperties.SetName(selector, Texts.Translate("Voice language") + " · " + title);
        selector.SelectionChanged += async (_, _) => await SetVoiceLanguageAsync(game, selector.SelectedIndex);
        var label = new TextBlock { Text = Texts.Translate("Voice language"), Classes = { "caption" }, FontSize = 11 };
        var choice = new StackPanel { Spacing = 4, Children = { label, selector } };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16 };
        Grid.SetColumn(choice, 1);
        row.Children.Add(names); row.Children.Add(choice);
        // An edition added before voices were detected is read now, without changing the saved settings.
        if (!game.VoiceLanguageIsExplicit && game.VoiceLanguage is null) _ = FillDetectedVoiceAsync(game, detected);
        return row;
    }

    private static string DetectedVoiceText(string? language) => language is null
        ? Texts.Translate("Voice language unknown")
        : Texts.Format("Detected voices: {0}", CardLanguages.Get(language).DisplayName);

    private async Task FillBuildSupportAsync(GameInstallation game, TextBlock caption)
    {
        var status = await GameBuildSupport.CheckAsync(game);
        if (_closed || GameCardViewModel.BuildNoteFor(status) is not { } note) return;
        caption.Text = Texts.Translate(note);
        caption.IsVisible = true;
    }

    private async Task FillDetectedVoiceAsync(GameInstallation game, TextBlock caption)
    {
        var labeled = await Task.Run(() => VoiceLanguageProbe.WithDetectedVoice(game));
        if (!_closed && labeled.VoiceLanguage is not null) caption.Text = DetectedVoiceText(labeled.VoiceLanguage);
    }

    private async Task SetVoiceLanguageAsync(GameInstallation game, int selectedIndex)
    {
        if (_closed || selectedIndex < 0) return;
        var index = _settings.Installations.FindIndex(candidate =>
            string.Equals(candidate.ExecutablePath, game.ExecutablePath, PathComparison));
        if (index < 0) { RenderLocations(); return; }
        var current = _settings.Installations[index];
        var updated = selectedIndex == 0
            ? current with { VoiceLanguage = current.VoiceLanguageIsExplicit ? null : current.VoiceLanguage, VoiceLanguageIsExplicit = false }
            : current with { VoiceLanguage = CardLanguages.All[selectedIndex - 1].Id, VoiceLanguageIsExplicit = true };
        if (updated == current) return;
        if (!_settingsReady || _savingMod || _busy || _pendingLaunch || _sessions.AnyRunning)
        {
            RenderLocations();
            return;
        }
        _savingMod = true;
        RefreshModControls();
        try
        {
            if (selectedIndex == 0) updated = await Task.Run(() => VoiceLanguageProbe.WithDetectedVoice(updated));
            if (_closed) return;
            _settings.Installations[index] = updated;
            if (await SaveSettingsAsync()) Notice("Voice language saved.");
            else _settings.Installations[index] = current;
        }
        finally
        {
            EndSaving();
            if (!_closed) RenderLocations();
        }
    }

    private async Task RemoveLocationAsync(string root)
    {
        if (!_settingsReady || _savingMod || _busy || _pendingLaunch || _closed) return;
        if (CollectionProfileBindsLocations()) return;
        if (GameCatalog.All.Any(g => _sessions.IsRunning(g.Id))) { Notice("Game locations can be changed after the current session ends."); return; }
        var confirm = new ConfirmDialog("Remove this game location?", "This removes the folder and its games from this launcher. Your installed files stay where they are.", "Remove location");
        var confirmed = await confirm.ShowDialog<bool>(this);
        if (_closed || !confirmed) return;
        await RefreshTemporaryCollectionAsync();
        if (_closed || _savingMod || _pendingLaunch || _busy || CollectionProfileBindsLocations()) return;
        if (_sessions.AnyRunning) { Notice("Game locations can be changed after the current session ends."); return; }
        _settings.SearchRoots.RemoveAll(p => string.Equals(p, root, PathComparison));
        _settings.Installations.RemoveAll(g => string.Equals(g.DiscoveryRoot, root, PathComparison));
        var saved = await SaveSettingsAsync();
        RenderLibrary(); RenderLocations(); await RefreshSessionsAsync();
        if (saved) Notice("Location removed from the launcher.");
    }

    private async void AddPath_Click(object? sender, RoutedEventArgs e)
    {
        if (!_settingsReady || _savingMod || _busy || _pendingLaunch || _closed) return;
        if (CollectionProfileBindsLocations()) return;
        var result = await new AddGamePathDialog().ShowDialog<AddPathResult?>(this);
        if (result is null || _closed) return;
        await RefreshTemporaryCollectionAsync();
        if (_closed || _savingMod || _pendingLaunch || _busy || CollectionProfileBindsLocations()) return;
        if (result.ModdedJoeyFolder is { } editedFolder)
        {
            if (await SaveCardToolPathAsync(editedFolder, editor: false) && !_closed) ShowPage("library");
            return;
        }
        var previousInstallations = _settings.Installations;
        var scanned = result.Result.Games.GroupBy(game => game.GameId).SelectMany(group =>
            group.Count() == 1 && result.VoiceLanguage is { } voice
                ? new[] { group.Single() with { VoiceLanguage = voice, VoiceLanguageIsExplicit = true } } : group.AsEnumerable()).ToArray();
        var affectedTitles = scanned.Select(game => game.GameId).ToHashSet();
        var choices = GameSources.Merge([], scanned.Concat(previousInstallations.Where(game => affectedTitles.Contains(game.GameId))),
            previousInstallations);
        var defaults = await GameSourceDialog.ChooseDefaultsAsync(this, choices, []);
        if (defaults is null || _closed || _savingMod || _pendingLaunch || _busy || _sessions.AnyRunning) return;
        var preferred = defaults.Select(game => result.VoiceLanguage is { } voice
            && scanned.Any(candidate => string.Equals(candidate.ExecutablePath, game.ExecutablePath, PathComparison))
            ? game with { VoiceLanguage = voice, VoiceLanguageIsExplicit = true } : game).ToArray();
        var previousRoots = _settings.SearchRoots;
        _settings.Installations = GameSources.Merge(preferred, choices.Concat(previousInstallations), previousInstallations);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        _settings.SearchRoots = _settings.SearchRoots.Append(result.Root)
            .Select(Path.TrimEndingDirectorySeparator).Distinct(comparer).ToList();
        var saved = await SaveSettingsAsync();
        if (!saved)
        {
            _settings.Installations = previousInstallations;
            _settings.SearchRoots = previousRoots;
            return;
        }
        RenderLibrary(); RenderLocations(); await RefreshSessionsAsync();
        ShowPage("library");
        var count = result.Result.Games.Select(i => i.GameId).Distinct().Count();
        NoticeRendered(() => Texts.Format(count == 1 ? "{0} game found." : "{0} games found.", count)
            + Texts.Translate(ScanFootnote(result.Result))
            + (result.Result.EditedJoeyFolders.Count > 0 && OperatingSystem.IsWindows()
                ? " " + Texts.Translate("Edited Joey also found. Select its exact folder to add it as Modded Joey.") : ""));
    }

    private async void Rescan_Click(object? sender, RoutedEventArgs e)
    {
        if (!_settingsReady || _savingMod || _busy || _pendingLaunch || _closed || _settings.SearchRoots.Count == 0) return;
        if (CollectionProfileBindsLocations()) return;
        if (GameCatalog.All.Any(g => _sessions.IsRunning(g.Id))) { Notice("Rescan is available after the current game session ends."); return; }
        _busy = true;
        RefreshModControls();
        _scanCancellation = new CancellationTokenSource();
        CancelRescanButton.IsVisible = true;
        RescanMenu.IsEnabled = RescanButton.IsEnabled = false;
        Notice("Scanning your game folders…");
        try
        {
            var found = new List<GameInstallation>();
            var skipped = 0; var limited = false;
            foreach (var root in _settings.SearchRoots)
            {
                var result = await _discovery.ScanAsync(root, cancellationToken: _scanCancellation.Token);
                if (_closed) return;
                found.AddRange(result.Games); skipped += result.SkippedDirectories; limited |= result.LimitReached;
            }
            await RefreshTemporaryCollectionAsync();
            if (_closed || CollectionProfileBindsLocations()) return;
            var previous = _settings.Installations;
            var discovered = GameSources.Merge([], found, previous);
            var defaults = await GameSourceDialog.ChooseDefaultsAsync(this, discovered, previous);
            if (_closed || defaults is null || _scanCancellation.IsCancellationRequested) return;
            _settings.Installations = GameSources.Merge(defaults, discovered, previous);
            var saved = await SaveSettingsAsync();
            if (!saved) _settings.Installations = previous;
            RenderLibrary(); RenderLocations(); await RefreshSessionsAsync();
            var count = _cards.Count;
            NoticeRendered(() => (found.Count == 0 ? Texts.Translate("game not found")
                : Texts.Format(count == 1 ? "Rescan complete · {0} game available." : "Rescan complete · {0} games available.", count)
                  + Texts.Translate(limited ? " A search limit was reached; choose a folder closer to the games."
                    : skipped > 0 ? " Some protected folders could not be read." : ""))
                + (saved ? "" : Texts.Translate(" Settings could not be saved for next time.")));
        }
        catch (OperationCanceledException) { Notice("Scan cancelled. Your previous game locations were kept."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { Notice("The folders could not be scanned. Check the locations and try again."); }
        finally
        {
            _busy = false; _scanCancellation?.Dispose(); _scanCancellation = null;
            if (!_closed)
            {
                CancelRescanButton.IsVisible = false;
                RescanMenu.IsEnabled = RescanButton.IsEnabled = _settings.SearchRoots.Count > 0;
                RefreshModControls();
            }
        }
    }

    private static string ScanFootnote(DiscoveryResult result) => result.LimitReached
        ? " A search limit was reached; add a closer folder if a game is missing."
        : result.SkippedDirectories > 0 ? " Some protected folders were skipped." : "";
    private void CancelRescan_Click(object? sender, RoutedEventArgs e) => _scanCancellation?.Cancel();

    private async void PlayGame_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GameInstallation shown } || LaunchBlocked || _choosingSource) return;
        _choosingSource = true;
        try
        {
            var registered = _settings.Installations.ToArray();
            var language = _settings.PreferredGameLanguage;
            var fixedLanguage = _settings.GameLanguage is not null;
            // An installation added before voices were detected has no label yet; its voice archive names it.
            var labeled = await Task.Run(() => registered.Select(game => VoiceLanguageProbe.WithDetectedVoice(game)).ToArray());
            if (_closed || LaunchBlocked) return;
            var primary = labeled.FirstOrDefault(game => string.Equals(game.ExecutablePath, shown.ExecutablePath, PathComparison)) ?? shown;
            var sources = GameSources.ForLanguage(primary, labeled, language);
            var selected = sources.Count == 1 ? sources[0]
                : await new GameSourceDialog(sources).ShowDialog<GameInstallation?>(this);
            if (selected is null) return;
            // Only someone who asked for a voice language is told that another one plays:
            // a fixed game language, or several registered editions of this title.
            var asked = fixedLanguage || labeled.Count(game => game.GameId == primary.GameId) > 1;
            await LaunchGameAsync(selected, asked && selected.VoiceLanguage is { } voice && voice != language);
        }
        finally { _choosingSource = false; }
    }

    private async void PlayModdedJoey_Click(object? sender, RoutedEventArgs e)
    {
        if (PlayModdedJoeyButton.IsEnabled) await LaunchGameAsync(null);
    }

    private async Task LaunchGameAsync(GameInstallation? installation, bool voiceFallback = false)
    {
        if (LaunchBlocked || _busy || _closed || _sessions.AnyRunning) return;
        var title = installation is null ? Texts.Translate("Modded Joey") : GameCatalog.Get(installation.GameId).Title;
        _pendingLaunch = true;
        RefreshModControls();
        NoticeFormat("Starting {0}…", title);
        try
        {
            await RefreshTemporaryCollectionAsync();
            if (_closed) return;
            if (_temporaryState.RecoveryRequired) { Notice(_temporaryState.Message); return; }
            var result = installation is null ? await _sessions.LaunchModdedJoeyAsync(_settings)
                : await _sessions.LaunchAsync(installation, _settings, hdWindow: GetHdWindowPlacement());
            ReadProfiles();
            if (!result.Success) { Notice(result.Error ?? "The game could not be started."); return; }
            LauncherLog.Write("launch", title + (string.IsNullOrEmpty(result.Options) ? " started without options" : " started with " + result.Options));
            await RefreshSessionsAsync();
            var hasWarning = ShowSessionWarning();
            if (!hasWarning)
            {
                if (result.Notice is { } notice) Notice(notice);
                else if (voiceFallback)
                    Notice("The selected voice language was unavailable. The game is using its installed voices.");
                else NoticeFormat("{0} is running. Playtime tracking is active.", title);
            }
            if (_settings.MinimizeOnLaunch && !hasWarning && !voiceFallback && result.Notice is null) WindowState = WindowState.Minimized;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Notice("The game could not be started. Check its location and your Wine runner preference, if applicable.");
        }
        finally
        {
            _pendingLaunch = false;
            if (!_closed)
            {
                RefreshModControls();
                if (_closeWhenIdle && !GameCatalog.All.Any(g => _sessions.IsRunning(g.Id)) && !ShowSessionWarning()) Close();
            }
        }
    }

    private HdWindowPlacement? GetHdWindowPlacement()
    {
        // The Windows wrapper initially centers on the primary display unless its INI supplies a position.
        if (!OperatingSystem.IsWindows() || !_settings.HdCardArtwork || !_settings.PlayWindowed
            || (Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen) return null;
        var area = screen.WorkingArea;
        return HdWindowPlacement.Fit(area.X, area.Y, area.Width, area.Height, screen.Scaling);
    }

    private void SessionsChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(async () =>
    {
        if (_closed) return;
        try
        {
            ReadProfiles();
            await RefreshTemporaryCollectionAsync();
            await RefreshSessionsAsync();
            await RefreshCollectionAsync();
            await RefreshProfileStatsAsync();
            if (ShowSessionWarning()) return;
            if (_closeWhenIdle && !GameCatalog.All.Any(g => _sessions.IsRunning(g.Id))) Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { Notice("Playtime could not be refreshed. Check that the launcher data folder is writable."); }
    });

    private bool ShowSessionWarning()
    {
        if (_closed || _sessions.LastWarning is not { } warning) return false;
        Notice(warning);
        _closeWhenIdle = false;
        if (!GameCatalog.All.Any(g => _sessions.IsRunning(g.Id)) && WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
            Activate();
        }
        return true;
    }

    private async Task RefreshSessionsAsync()
    {
        var selection = _profileSelection;
        var profile = selection.ActiveId;
        var totals = await _sessions.GetPlaytimeSecondsAsync(profile);
        var moddedTime = _settings.ModdedJoeyDirectory is null ? 0 : await _sessions.GetModdedJoeyPlaytimeSecondsAsync();
        if (_closed || !ReferenceEquals(selection, _profileSelection)) return;
        ModdedJoeyPlaytime.Text = Texts.Format("Playtime: {0}", FormatProfileTime(moddedTime));
        foreach (var card in _cards)
        {
            var running = !_sessions.IsModdedJoeyRunning && _sessions.IsRunning(card.Installation.GameId);
            card.Refresh(totals.GetValueOrDefault(card.Installation.GameId), running, _sessions.AnyRunning && !running);
            card.SetLaunchPending(LaunchBlocked);
        }
    }

    private void RefreshModControls()
    {
        SkipSplashScreensCheckBox.IsChecked = _settings.SkipSplashScreens;
        SkipSplashScreensCheckBox.IsEnabled = _settingsReady && !_savingMod && !_pendingLaunch && !_busy;
        SkipCharacterInteractionsCheckBox.IsChecked = _settings.SkipCharacterInteractions;
        SkipCharacterInteractionsCheckBox.IsEnabled = SkipSplashScreensCheckBox.IsEnabled;
        SpeedyModeCheckBox.IsChecked = _settings.SpeedyMode;
        SpeedyModeCheckBox.IsEnabled = SkipSplashScreensCheckBox.IsEnabled;
        PlayWindowedCheckBox.IsChecked = _settings.PlayWindowed;
        PlayWindowedCheckBox.IsEnabled = SkipSplashScreensCheckBox.IsEnabled;
        OriginalAspectRatioCheckBox.IsChecked = _settings.RestoreOriginalAspectRatio;
        OriginalAspectRatioCheckBox.IsEnabled = SkipSplashScreensCheckBox.IsEnabled;
        var hdComponent = HdCardArtworkSupport.ComponentPresent();
        var hdImages = HdCardImages.Locate(_settings.HdCardImageDirectory);
        HdCardArtworkCheckBox.IsChecked = _settings.HdCardArtwork;
        // A ticked mod can always be unticked, also when its component has gone missing.
        HdCardArtworkCheckBox.IsEnabled = SkipSplashScreensCheckBox.IsEnabled && (hdComponent || _settings.HdCardArtwork);
        HdCardArtworkFolderButton.IsEnabled = SkipSplashScreensCheckBox.IsEnabled;
        HdCardArtworkStatus.IsVisible = !hdComponent || hdImages is null;
        HdCardArtworkStatus.Text = !hdComponent ? Texts.Translate("The HD component is not installed beside this launcher.")
            : Texts.Translate("No image folder chosen yet. Download the HD card artwork from the launcher's Releases page, extract it and choose its images folder.");
        HdCardArtworkPath.FilePath = hdImages;
        HdCardArtworkPath.IsVisible = hdImages is not null;
        RefreshHdArtworkPathLabel();
        var gameplayComponent = GameplaySupport.ComponentPresent();
        NewCardRewardsCheckBox.IsChecked = _settings.NewCardRewards;
        NewCardRewardsCheckBox.IsEnabled = SkipSplashScreensCheckBox.IsEnabled && (gameplayComponent || _settings.NewCardRewards);
        // With every card owned there is nothing new to give; say so rather than let the switch look broken.
        NewCardRewardsStatus.IsVisible = !gameplayComponent || _temporaryState.Enabled;
        NewCardRewardsStatus.Text = !gameplayComponent ? Texts.Translate("The gameplay component is not installed beside this launcher.")
            : Texts.Translate("Temporary all cards is on: every card counts as owned, so the game picks rewards as usual.");
        CustomOpponentDecksCheckBox.IsChecked = _settings.CustomOpponentDecks;
        CustomOpponentDecksCheckBox.IsEnabled = SkipSplashScreensCheckBox.IsEnabled && (gameplayComponent || _settings.CustomOpponentDecks);
        // The decks can be looked at and built without the component; only using them in a game needs it.
        OpponentDecksButton.IsEnabled = SkipSplashScreensCheckBox.IsEnabled && _settings.Installations.Count > 0;
        CustomOpponentDecksStatus.Text = !gameplayComponent ? Texts.Translate("The gameplay component is not installed beside this launcher.")
            : _opponentDecksInUse.Length == 0 ? Texts.Translate("None of your decks is in use, so the opponent plays the game's own decks.")
            : Texts.Format("Decks in use: {0}", _opponentDecksInUse);
        _renderingCardLanguage = true;
        try { CardLanguageSelector.SelectedItem = CardLanguages.Get(_settings.CardLanguage); }
        finally { _renderingCardLanguage = false; }
        CardLanguageSelector.IsEnabled = SkipSplashScreensCheckBox.IsEnabled;
        GameLanguageSelector.IsEnabled = SkipSplashScreensCheckBox.IsEnabled && !_sessions.AnyRunning;
        TemporaryAllCardsCheckBox.IsChecked = _temporaryState.Enabled;
        TemporaryAllCardsCheckBox.IsEnabled = SkipSplashScreensCheckBox.IsEnabled && !_sessions.AnyRunning
            && !_temporaryState.RecoveryRequired && _profileSelection.Active.IsBase && OperatingSystem.IsWindows();
        RestoreCollectionButton.IsVisible = _temporaryState.RecoveryRequired;
        RestoreCollectionButton.IsEnabled = SkipSplashScreensCheckBox.IsEnabled && !_sessions.AnyRunning;
        RenderTemporaryCollectionStatus();
        RefreshProfileControls();
        RefreshCardToolsControls();
        foreach (var card in _cards) card.SetLaunchPending(LaunchBlocked);
    }

    private bool LaunchBlocked => !_settingsReady || !_profilesReadable || _savingMod || _pendingLaunch || _temporaryState.RecoveryRequired;

    private bool CollectionProfileBindsLocations()
    {
        if (!_temporaryState.Enabled && !_temporaryState.RecoveryRequired) return false;
        Notice("Turn off Temporary all cards and restore your collection before changing game locations.");
        return true;
    }

    private async Task RefreshTemporaryCollectionAsync()
    {
        try { _temporaryState = await _temporaryCollections.ReadStateAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.SecurityException)
        {
            _temporaryState = new(false, true, null, "Temporary collection recovery is required before playing.");
        }
        if (!_closed) RefreshModControls();
    }

    private void RenderTemporaryCollectionStatus()
    {
        TemporaryCollectionStatus.Text = Texts.Translate(OperatingSystem.IsWindows()
            ? _profileSelection.Active.IsBase || _temporaryState.RecoveryRequired
                ? _temporaryState.Message : "Temporary all cards is available on the original profile."
            : "Temporary all cards is available on Windows only.");
        TemporaryCollectionBackups.FilePath = _temporaryCollections.VaultDirectory;
        TemporaryCollectionBackups.Content = Texts.Format("Backups: {0}", _temporaryCollections.VaultDirectory);
    }

    private void RefreshHdArtworkPathLabel()
        => HdCardArtworkPath.Content = HdCardArtworkPath.FilePath is { } path ? Texts.Format("Image folder: {0}", path) : null;

    private async void TemporaryAllCards_Click(object? sender, RoutedEventArgs e)
        => await ChangeTemporaryCollectionAsync(TemporaryAllCardsCheckBox.IsChecked == true);

    private async void RestoreCollection_Click(object? sender, RoutedEventArgs e)
        => await ChangeTemporaryCollectionAsync(false);

    private async Task ChangeTemporaryCollectionAsync(bool enabled)
    {
        if (enabled && !_profileSelection.Active.IsBase) return;
        if (!_settingsReady || _savingMod || _pendingLaunch || _busy || _closed || _sessions.AnyRunning)
        {
            if (!_closed) RefreshModControls();
            return;
        }
        _savingMod = true;
        RefreshModControls();
        Notice(enabled ? "Preparing a backed-up temporary collection…" : "Restoring your original collection…");
        try
        {
            _temporaryState = await _temporaryCollections.SetEnabledAsync(enabled, _settings.Installations.ToArray());
            if (!_closed) Notice(_temporaryState.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        {
            NoticeFormat("Temporary collection could not be changed: {0}", new LocalizedTextArgument(ex.Message));
        }
        finally
        {
            await RefreshTemporaryCollectionAsync();
            _savingMod = false;
            if (!_closed)
            {
                RefreshModControls();
                await RefreshCollectionAsync();
                if (_closeWhenIdle && !_sessions.AnyRunning && !_pendingLaunch) Close();
            }
        }
    }

    private async void CardLanguage_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_renderingCardLanguage || !_settingsReady || _savingMod || _pendingLaunch || _busy || _closed
            || CardLanguageSelector.SelectedItem is not CardLanguage selected) return;
        var previous = _settings.CardLanguage;
        if (previous == selected.Id) return;
        _settings.CardLanguage = selected.Id;
        _savingMod = true;
        RefreshModControls();
        try
        {
            if (!await SaveSettingsAsync())
            {
                _settings.CardLanguage = previous;
                Notice("The language could not be saved. Your previous selection was kept.");
            }
            if (_closed) return;
            Texts.SetLanguage(_settings.CardLanguage);
            // Even rollback can retire an in-flight load while the tentative language was selected.
            ResetGalleryArtwork();
            foreach (var row in _collectionRows.Where(row => row.IsExpanded)) StartGalleryLoad(row);
        }
        finally { EndSaving(); }
    }

    private void RenderGameLanguageSelector()
    {
        _renderingGameLanguage = true;
        try
        {
            GameLanguageSelector.ItemsSource = new[] { Texts.Translate("Same as the launcher language") }
                .Concat(CardLanguages.All.Select(language => language.DisplayName)).ToArray();
            GameLanguageSelector.SelectedIndex = CardLanguages.All.ToList()
                .FindIndex(language => language.Id == _settings.GameLanguage) + 1;
        }
        finally { _renderingGameLanguage = false; }
    }

    private async void GameLanguage_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_renderingGameLanguage || GameLanguageSelector.SelectedIndex < 0 || _closed) return;
        var selected = GameLanguageSelector.SelectedIndex == 0 ? null : CardLanguages.All[GameLanguageSelector.SelectedIndex - 1].Id;
        var previous = _settings.GameLanguage;
        if (previous == selected) return;
        if (!_settingsReady || _savingMod || _pendingLaunch || _busy || _sessions.AnyRunning)
        {
            RenderGameLanguageSelector();
            return;
        }
        _settings.GameLanguage = selected;
        _savingMod = true;
        RefreshModControls();
        try
        {
            if (!await SaveSettingsAsync())
            {
                _settings.GameLanguage = previous;
                Notice("The language could not be saved. Your previous selection was kept.");
                if (!_closed) RenderGameLanguageSelector();
            }
        }
        finally { EndSaving(); }
    }

    /// <summary>Ends an exclusive settings change: controls come back, and a close requested meanwhile goes ahead.</summary>
    private void EndSaving()
    {
        _savingMod = false;
        if (_closed) return;
        RefreshModControls();
        if (_closeWhenIdle && !_sessions.AnyRunning && !_pendingLaunch) Close();
    }

    private enum ModSelection { SkipSplashScreens, SkipCharacterInteractions, SpeedyMode, PlayWindowed, OriginalAspectRatio, HdCardArtwork, NewCardRewards, CustomOpponentDecks }

    private async void SkipSplashScreens_Click(object? sender, RoutedEventArgs e) => await SaveModSelectionAsync(ModSelection.SkipSplashScreens);

    private async void SkipCharacterInteractions_Click(object? sender, RoutedEventArgs e) => await SaveModSelectionAsync(ModSelection.SkipCharacterInteractions);

    private async void SpeedyMode_Click(object? sender, RoutedEventArgs e) => await SaveModSelectionAsync(ModSelection.SpeedyMode);

    private async void PlayWindowed_Click(object? sender, RoutedEventArgs e) => await SaveModSelectionAsync(ModSelection.PlayWindowed);

    private async void OriginalAspectRatio_Click(object? sender, RoutedEventArgs e) => await SaveModSelectionAsync(ModSelection.OriginalAspectRatio);

    private async void HdCardArtwork_Click(object? sender, RoutedEventArgs e) => await SaveModSelectionAsync(ModSelection.HdCardArtwork);

    private async void NewCardRewards_Click(object? sender, RoutedEventArgs e) => await SaveModSelectionAsync(ModSelection.NewCardRewards);

    private async void CustomOpponentDecks_Click(object? sender, RoutedEventArgs e) => await SaveModSelectionAsync(ModSelection.CustomOpponentDecks);

    /// <summary>Game titles with the number of the user's decks in use, for the games that have any. Empty when none is in use.</summary>
    private string _opponentDecksInUse = "";

    private async Task RefreshOpponentDecksAsync()
    {
        var summary = "";
        try
        {
            var decks = await new OpponentDeckStore().LoadAsync();
            summary = string.Join(" · ", GameCatalog.All
                .Select(game => (game.Title, Count: decks.Count(deck => deck.Enabled && deck.GameId == game.Id)))
                .Where(item => item.Count > 0).Select(item => item.Title + " " + item.Count.ToString(Texts.Culture)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        _opponentDecksInUse = summary;
        if (!_closed) RefreshModControls();
    }

    private async void OpponentDecks_Click(object? sender, RoutedEventArgs e)
    {
        if (!_settingsReady || _savingMod || _pendingLaunch || _busy || _closed || _settings.Installations.Count == 0) return;
        var window = new OpponentDecksWindow(_settings.Installations.ToArray(), _settings.CardLanguage, new OpponentDeckStore());
        await window.ShowDialog(this);
        if (!_closed) await RefreshOpponentDecksAsync();
    }

    private async void HdCardArtworkFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (!_settingsReady || _savingMod || _pendingLaunch || _busy || _closed) return;
        try
        {
            if (!StorageProvider.CanPickFolder) { Notice("The folder picker is not available on this system."); return; }
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Texts.Translate("Choose the HD card image folder"), AllowMultiple = false
            });
            if (_closed || folders.Count == 0 || folders[0].TryGetLocalPath() is not { } chosen) return;
            if (_savingMod || _pendingLaunch || _busy) return;
            var located = HdCardImages.Locate(chosen);
            if (located is null)
            {
                Notice("That folder has no HD card pictures. Choose the images folder from the extracted HD card artwork download.");
                return;
            }
            var previous = _settings.HdCardImageDirectory;
            _settings.HdCardImageDirectory = located;
            _savingMod = true;
            RefreshModControls();
            try
            {
                if (await SaveSettingsAsync()) NoticeFormat("HD card image folder saved: {0} pictures found.", HdCardImages.Count(located));
                else _settings.HdCardImageDirectory = previous;
            }
            finally { EndSaving(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!_closed) Notice("The folder picker could not open.");
        }
    }

    private bool GetModSelection(ModSelection mod) => mod switch
    {
        ModSelection.SkipSplashScreens => _settings.SkipSplashScreens,
        ModSelection.SkipCharacterInteractions => _settings.SkipCharacterInteractions,
        ModSelection.SpeedyMode => _settings.SpeedyMode,
        ModSelection.PlayWindowed => _settings.PlayWindowed,
        ModSelection.OriginalAspectRatio => _settings.RestoreOriginalAspectRatio,
        ModSelection.HdCardArtwork => _settings.HdCardArtwork,
        ModSelection.NewCardRewards => _settings.NewCardRewards,
        ModSelection.CustomOpponentDecks => _settings.CustomOpponentDecks,
        _ => throw new ArgumentOutOfRangeException(nameof(mod))
    };

    private void SetModSelection(ModSelection mod, bool selected)
    {
        switch (mod)
        {
            case ModSelection.SkipSplashScreens: _settings.SkipSplashScreens = selected; break;
            case ModSelection.SkipCharacterInteractions: _settings.SkipCharacterInteractions = selected; break;
            case ModSelection.SpeedyMode: _settings.SpeedyMode = selected; break;
            case ModSelection.PlayWindowed: _settings.PlayWindowed = selected; break;
            case ModSelection.OriginalAspectRatio: _settings.RestoreOriginalAspectRatio = selected; break;
            case ModSelection.HdCardArtwork: _settings.HdCardArtwork = selected; break;
            case ModSelection.NewCardRewards: _settings.NewCardRewards = selected; break;
            case ModSelection.CustomOpponentDecks: _settings.CustomOpponentDecks = selected; break;
            default: throw new ArgumentOutOfRangeException(nameof(mod));
        }
    }

    private async Task SaveModSelectionAsync(ModSelection mod)
    {
        if (!_settingsReady || _savingMod || _pendingLaunch || _busy || _closed)
        {
            if (!_closed) RefreshModControls();
            return;
        }
        var (checkbox, name) = mod switch
        {
            ModSelection.SkipSplashScreens => (SkipSplashScreensCheckBox, "Skip Splash Screens"),
            ModSelection.SkipCharacterInteractions => (SkipCharacterInteractionsCheckBox, "Skip character interactions"),
            ModSelection.SpeedyMode => (SpeedyModeCheckBox, "Speedy mode"),
            ModSelection.PlayWindowed => (PlayWindowedCheckBox, "Play Windowed"),
            ModSelection.OriginalAspectRatio => (OriginalAspectRatioCheckBox, "Original aspect ratio"),
            ModSelection.HdCardArtwork => (HdCardArtworkCheckBox, "HD card artwork"),
            ModSelection.NewCardRewards => (NewCardRewardsCheckBox, "New card rewards"),
            ModSelection.CustomOpponentDecks => (CustomOpponentDecksCheckBox, "Custom opponent decks"),
            _ => throw new ArgumentOutOfRangeException(nameof(mod))
        };
        var previous = GetModSelection(mod);
        var selected = checkbox.IsChecked == true;
        if (mod == ModSelection.HdCardArtwork && selected && HdCardImages.Locate(_settings.HdCardImageDirectory) is null)
        {
            RefreshModControls();
            Notice("Choose the HD card image folder first.");
            return;
        }
        SetModSelection(mod, selected);
        _savingMod = true;
        RefreshModControls();
        try
        {
            if (await SaveSettingsAsync())
                NoticeFormat(selected ? "{0} enabled for all three games on their next launch."
                    : "{0} disabled for all three games on their next launch.", new LocalizedTextArgument(name));
            else
            {
                SetModSelection(mod, previous);
                Notice("The mod setting could not be saved. Your previous selection was kept.");
            }
        }
        finally { EndSaving(); }
    }

    private async Task<bool> SaveSettingsAsync()
    {
        try { await _store.SaveAsync(_settings); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notice("Your settings are available now, but could not be saved for next time."); return false; }
    }

    private async void Preferences_Click(object? sender, RoutedEventArgs e)
    {
        if (!_settingsReady || _savingMod || _busy || _pendingLaunch || _closed) return;
        var result = await new PreferencesDialog(_settings).ShowDialog<PreferencesResult?>(this);
        if (result is null || _closed) return;
        _settings.MinimizeOnLaunch = result.MinimizeOnLaunch;
        _settings.WineExecutable = result.WineExecutable;
        if (await SaveSettingsAsync()) Notice("Preferences saved.");
    }

    private void Notice(string message)
    {
        LauncherLog.Write("notice", message);
        NoticeRendered(() => Texts.Translate(message));
    }

    private void NoticeFormat(string template, params object?[] args)
    {
        // The log keeps the English wording whatever language the launcher shows.
        LauncherLog.Write("notice", template + (args.Length == 0 ? "" : " | " + string.Join(" | ",
            args.Select(value => value is LocalizedTextArgument argument ? argument.English : value?.ToString()))));
        NoticeRendered(() => Texts.Format(template, args));
    }

    /// <summary>Called for an error no handler expected. Its details are already in the launcher log.</summary>
    internal void ReportUnexpectedError()
    {
        if (_closed) return;
        NoticeRendered(() => Texts.Format("An unexpected error occurred. The details were saved to {0}", LauncherLog.FilePath));
    }

    private void NoticeRendered(Func<string> render)
    {
        if (_closed) return;
        _noticeText = render;
        StatusText.Text = render();
        StatusText.ClearSelection();
        SetCopyCaption("Copy");
        StatusBanner.IsVisible = true;
    }

    private void SetCopyCaption(string english)
    {
        _copyCaption = english;
        CopyStatusButton.Content = Texts.Translate(english);
    }

    private void SetCollectionStatus(string english)
    {
        _collectionStatusEnglish = english;
        CollectionStatus.Text = Texts.Translate(english);
    }

    private void LanguageChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateLocalizedText);
            return;
        }
        UpdateLocalizedText();
    }

    private void UpdateLocalizedText()
    {
        if (_closed) return;
        UpdatePageHeading();
        AppVersionCaption.Text = Texts.Format("Version {0}", ReleasePackageProbe.Version);
        AboutVersionCaption.Text = AppVersionCaption.Text;
        GameCount.Text = Texts.Format("{0} of 3 games installed", _cards.Count);
        if (_noticeText is not null)
        {
            StatusText.Text = _noticeText();
            StatusText.ClearSelection();
        }
        SetCopyCaption(_copyCaption);
        RenderTemporaryCollectionStatus();
        RefreshHdArtworkPathLabel();
        CollectionStatus.Text = Texts.Translate(_collectionStatusEnglish);
        CollectionSaveSource.Content = _collectionSaveName ?? Texts.Translate("Automatic location");
        RenderGameLanguageSelector();
        RenderLocations();
        if (_settingsReady && _profilesReadable) _ = RefreshSessionsAsync();
        _ = RefreshProfileStatsAsync();
    }

    private async void CopyStatus_Click(object? sender, RoutedEventArgs e)
    {
        var message = StatusText.Text;
        if (_closed || string.IsNullOrEmpty(message)) return;
        var copied = await ClipboardText.TryCopyAsync(this, message);
        if (!_closed && StatusText.Text == message) SetCopyCaption(copied ? "Copied" : "Select text");
    }
    private async void Library_Click(object? sender, RoutedEventArgs e)
    {
        ShowPage("library");
        if (_settingsReady && _profilesReadable && !_closed) await RefreshSessionsAsync();
    }
    private async void Mods_Click(object? sender, RoutedEventArgs e)
    {
        ShowPage("mods");
        if (_settingsReady && !_closed && !_savingMod) await RefreshTemporaryCollectionAsync();
    }
    private async void Collection_Click(object? sender, RoutedEventArgs e)
    {
        ShowPage("collection");
        await RefreshCollectionAsync();
    }
    private async void RefreshCollection_Click(object? sender, RoutedEventArgs e)
    {
        ResetGalleryArtwork();
        await RefreshCollectionAsync();
    }

    private async Task RefreshCollectionAsync()
    {
        if (_closed) return;
        _collectionCancellation?.Cancel();
        _collectionCancellation?.Dispose();
        var cancellation = _collectionCancellation = new CancellationTokenSource();
        RefreshCollectionButton.IsEnabled = false;
        try
        {
            var snapshot = await _profiles.ReadCollectionAsync(_profileSelection.ActiveId, _settings.Installations.ToArray(),
                DisplayedCollectionSave, cancellation.Token);
            if (_closed || cancellation.IsCancellationRequested) return;
            foreach (var row in _collectionRows)
            {
                if (row.UpdateProgress(snapshot.Games.Single(p => p.GameId == row.Progress.GameId)))
                {
                    CancelGalleryLoad(row.Progress.GameId);
                    _galleryAttempted.Remove(row.Progress.GameId);
                }
                if (row.IsExpanded && !_galleryAttempted.Contains(row.Progress.GameId)) StartGalleryLoad(row);
            }
            UniqueCardCount.Text = $"{snapshot.UniqueCards?.ToString() ?? "—"}/{CollectionSnapshot.MaximumUniqueCards}";
            UniqueCollectionProgress.IsVisible = snapshot.UniqueCards.HasValue;
            UniqueCollectionProgress.Value = snapshot.UniqueCards ?? 0;
            SetCollectionStatus(snapshot.Message);
            _collectionSaveName = snapshot.SavePath is null ? null : Path.GetFileName(snapshot.SavePath);
            CollectionSaveSource.FilePath = snapshot.SavePath;
            CollectionSaveSource.Content = _collectionSaveName ?? Texts.Translate("Automatic location");
            foreach (var card in _cards)
                card.SetCollection(snapshot.Games.Single(p => p.GameId == card.Installation.GameId));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsProfileError(error)) { if (!_closed) SetCollectionStatus(error.Message); }
        finally
        {
            if (!_closed && ReferenceEquals(_collectionCancellation, cancellation))
                RefreshCollectionButton.IsEnabled = true;
        }
    }

    private void CollectionRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed || e.PropertyName != nameof(CollectionGameViewModel.IsExpanded)
            || sender is not CollectionGameViewModel row) return;
        if (row.IsExpanded) StartGalleryLoad(row);
        else
        {
            CancelGalleryLoad(row.Progress.GameId);
            _galleryAttempted.Remove(row.Progress.GameId);
            row.ClearArtwork();
            row.ClearNames();
            row.SetGalleryStatus("Expand to view your original card images.");
        }
    }

    private void CancelGalleryLoad(string gameId)
    {
        if (!_galleryLoads.Remove(gameId, out var cancellation)) return;
        cancellation.Cancel();
        cancellation.Dispose();
    }

    private void ResetGalleryArtwork()
    {
        foreach (var gameId in _galleryLoads.Keys.ToArray()) CancelGalleryLoad(gameId);
        _galleryAttempted.Clear();
        foreach (var row in _collectionRows)
        {
            row.ClearArtwork();
            row.ClearNames();
        }
    }

    private void StartGalleryLoad(CollectionGameViewModel row)
    {
        CancelGalleryLoad(row.Progress.GameId);
        if (_closed || !row.IsExpanded) return;
        _galleryAttempted.Add(row.Progress.GameId);
        var installation = _settings.Installations.FirstOrDefault(i => i.GameId == row.Progress.GameId);
        if (installation is null || !row.HasCards)
        {
            row.SetGalleryStatus(row.HasCount ? "No cards are available for this game." : "Choose a readable collection save to see owned and missing cards.");
            return;
        }
        var cancellation = new CancellationTokenSource();
        _galleryLoads.Add(row.Progress.GameId, cancellation);
        row.SetGalleryStatus("Loading original card images…");
        _ = LoadGalleryAsync(row, installation, row.ArtworkVersion, cancellation);
    }

    private async Task LoadGalleryAsync(CollectionGameViewModel row, GameInstallation installation, int version,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var language = CardLanguages.Normalize(_settings.CardLanguage);
        bool Current() => !_closed && !token.IsCancellationRequested && row.IsExpanded && row.ArtworkVersion == version
            && language == _settings.CardLanguage
            && _galleryLoads.TryGetValue(installation.GameId, out var active) && ReferenceEquals(active, cancellation);
        try
        {
            var slots = row.Cards.Select(card => card.Slot).ToArray();
            NativeCardNameBatch? names = null;
            try { names = await _cardNames.LoadAsync(installation, slots, language, token); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
            {
                // Names are optional; one unsupported text table must not hide cards or ownership.
            }
            if (!Current()) return;
            row.SetNames(names?.Names ?? new Dictionary<int, string>());
            var batch = await _cardArtwork.LoadAsync(installation, slots, token);
            for (var start = 0; start < batch.Images.Count; start += 32)
            {
                if (!Current()) return;
                foreach (var image in batch.Images.Skip(start).Take(32)) row.SetArtwork(image);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            if (Current())
            {
                var status = batch.Images.Count == batch.RequestedCount
                    ? "Original card size. Hover for the card's name and game; clicking keeps it small."
                    : "Some original card images are unavailable. Ownership counts are still shown.";
                if (names is null || names.Names.Count < slots.Length)
                    status += " Some names are unavailable in this language; those cards show their ID.";
                row.SetGalleryStatus(status);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        {
            if (Current()) row.SetGalleryStatus("Original card images could not be read. Check this game's location.");
        }
        finally
        {
            if (_galleryLoads.TryGetValue(installation.GameId, out var active) && ReferenceEquals(active, cancellation))
            {
                _galleryLoads.Remove(installation.GameId);
                cancellation.Dispose();
            }
        }
    }

    private async void BrowseCollectionSave_Click(object? sender, RoutedEventArgs e)
    {
        if (!_settingsReady || _savingMod || _pendingLaunch || _closed) return;
        try
        {
            if (!StorageProvider.CanOpen) { SetCollectionStatus("Paste the path to system.dat and select Use path."); return; }
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Texts.Translate("Choose your collection save"), AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(Texts.Translate("Power of Chaos save")) { Patterns = ["system.dat", "*.dat"] }]
            });
            if (_closed || files.Count == 0) return;
            if (files[0].TryGetLocalPath() is { } path) await SelectCollectionSaveAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!_closed) SetCollectionStatus("The file picker could not open. Paste the path to system.dat instead.");
        }
    }

    private async void UseCollectionSave_Click(object? sender, RoutedEventArgs e)
        => await SelectCollectionSaveAsync(CollectionSaveInput.Text?.Trim().Trim('"'));
    private async void AutomaticCollectionSave_Click(object? sender, RoutedEventArgs e)
        => await SelectCollectionSaveAsync(null);

    private async Task SelectCollectionSaveAsync(string? path)
    {
        if (!_settingsReady || _savingMod || _busy || _pendingLaunch || _closed) return;
        if (!string.IsNullOrWhiteSpace(path) &&
            (path.Length > 32768 || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path)))
        {
            SetCollectionStatus("Enter the full path to system.dat.");
            return;
        }
        _savingMod = true;
        RefreshModControls();
        try
        {
            _settings.CollectionSavePath = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
            CollectionSaveInput.Text = _settings.CollectionSavePath;
            await SaveSettingsAsync();
            if (!_closed) await RefreshCollectionAsync();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            if (!_closed) SetCollectionStatus("This save path is not valid.");
        }
        finally { EndSaving(); }
    }
    private void Locations_Click(object? sender, RoutedEventArgs e) { RenderLocations(); ShowPage("locations"); }
    private void About_Click(object? sender, RoutedEventArgs e) => ShowPage("about");

    private void ShowPage(string page)
    {
        _page = page;
        LibraryView.IsVisible = page == "library"; ModsView.IsVisible = page == "mods";
        CollectionView.IsVisible = page == "collection"; LocationsView.IsVisible = page == "locations"; AboutView.IsVisible = page == "about";
        ProfileView.IsVisible = page == "profile";
        LibraryNav.Classes.Set("active", page == "library"); ModsNav.Classes.Set("active", page == "mods");
        CollectionNav.Classes.Set("active", page == "collection"); LocationsNav.Classes.Set("active", page == "locations");
        ProfileNav.Classes.Set("active", page == "profile");
        UpdatePageHeading();
    }

    private void UpdatePageHeading()
    {
        var (title, subtitle) = _page switch
        {
            "mods" => ("Mods", ""),
            "collection" => ("Collection", "Your cards across all three games."),
            "locations" => ("Game locations", "Manage the folders searched for games."),
            "about" => ("About", "Power of Chaos Launcher"),
            "profile" => ("Profile", "Manage your profiles and see how much you’ve played."),
            _ => ("Games", "Your installed Power of Chaos games.")
        };
        PageTitle.Text = Texts.Translate(title);
        PageSubtitle.Text = Texts.Translate(subtitle);
        PageSubtitle.IsVisible = _page != "mods";
    }
}
