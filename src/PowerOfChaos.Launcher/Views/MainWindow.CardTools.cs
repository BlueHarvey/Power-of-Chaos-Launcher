using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PowerOfChaos.Launcher.Core.Launching;

namespace PowerOfChaos.Launcher.Views;

public partial class MainWindow
{
    private const string ToolsetRelease = "https://github.com/bitemydusto/YGO-PoC-Toolset/releases/tag/v1.3.2";

    private bool CardToolsAvailable => OperatingSystem.IsWindows() && _settingsReady && _profilesReadable
        && !_savingMod && !_pendingLaunch && !_busy && !_closed && !_sessions.AnyRunning;

    private void RefreshCardToolsControls()
    {
        var enabled = CardToolsAvailable;
        var editor = _settings.CardEditorPath;
        var joey = _settings.ModdedJoeyDirectory;
        var save = _settings.ModdedJoeySavePath;
        ChooseCardEditorButton.IsEnabled = enabled;
        OpenCardEditorButton.IsEnabled = enabled && editor is not null;
        ChooseModdedJoeyButton.IsEnabled = enabled;
        CardEditorPath.FilePath = editor;
        CardEditorPath.Content = editor;
        CardEditorPath.IsVisible = editor is not null;
        ModdedJoeyPath.FilePath = joey;
        ModdedJoeyPath.Content = joey;
        ModdedJoeyPath.IsVisible = joey is not null;
        ModdedJoeyGame.IsVisible = joey is not null;
        ModdedJoeyOptionsPanel.IsVisible = joey is not null;
        ModdedJoeyOptionsPanel.IsEnabled = enabled;
        ModdedJoeySavePathButton.FilePath = save;
        ModdedJoeySavePathButton.Content = save;
        ModdedJoeySavePathButton.IsVisible = save is not null;
        ClearModdedJoeySaveButton.IsVisible = save is not null;
        RetryModdedJoeySaveButton.IsVisible = _profiles.ModdedJoeySaveNeedsReview;
        OpenModdedJoeyOptions.IsEnabled = enabled;
        var mods = _settings.GetModdedJoeyMods();
        ModdedJoeySpeedy.IsChecked = mods.SpeedyMode;
        ModdedJoeySkipSplash.IsChecked = mods.SkipSplashScreens;
        ModdedJoeySkipInteractions.IsChecked = mods.SkipCharacterInteractions;
        PlayModdedJoeyButton.IsEnabled = enabled && joey is not null && !_temporaryState.Enabled && !_temporaryState.RecoveryRequired;
    }

    private void OpenModdedJoeyOptions_Click(object? sender, RoutedEventArgs args)
    {
        ShowPage("mods");
        Dispatcher.UIThread.Post(() => ModdedJoeyOptionsPanel.BringIntoView(), DispatcherPriority.Loaded);
    }

    private async void RetryModdedJoeySave_Click(object? sender, RoutedEventArgs args)
    {
        if (!CardToolsAvailable || _settings.ModdedJoeyDirectory is not { } folder) return;
        var dialog = new ConfirmDialog("Retry Modded Joey save?",
            "The launcher will use your last usable Modded Joey save, or start fresh if there is none. Existing recovery copies will stay saved.",
            "Retry Modded Joey save");
        if (!await dialog.ShowDialog<bool>(this) || !CardToolsAvailable || folder != _settings.ModdedJoeyDirectory) return;
        try
        {
            _profiles.RetryModdedJoeySave(folder);
            RefreshCardToolsControls();
            Notice("Ready to retry Modded Joey.");
        }
        catch (Exception error) when (IsProfileError(error)) { if (!_closed) Notice(error.Message); }
    }

    private async void ChooseModdedJoeySave_Click(object? sender, RoutedEventArgs args)
    {
        if (!CardToolsAvailable || _settings.ModdedJoeyDirectory is not { } folder) return;
        try
        {
            if (!StorageProvider.CanOpen) { Notice("The file picker could not open."); return; }
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Texts.Translate("Choose Modded Joey save"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(Texts.Translate("Power of Chaos save")) { Patterns = ["system.dat"] }]
            });
            if (folder == _settings.ModdedJoeyDirectory && files.FirstOrDefault()?.TryGetLocalPath() is { } file)
                await SaveModdedJoeySavePathAsync(Path.GetFullPath(file));
        }
        catch (Exception error) when (IsProfileError(error)) { if (!_closed) Notice(error.Message); }
    }

    private async void ClearModdedJoeySave_Click(object? sender, RoutedEventArgs args) =>
        await SaveModdedJoeySavePathAsync(null);

    private async Task SaveModdedJoeySavePathAsync(string? path)
    {
        if (!CardToolsAvailable || _settings.ModdedJoeyDirectory is null) return;
        if (path is not null) _profiles.CheckModdedSavePath(path, _settings.Installations);
        var previous = _settings.ModdedJoeySavePath;
        _settings.ModdedJoeySavePath = path;
        _savingMod = true;
        RefreshModControls();
        try
        {
            if (!await SaveSettingsAsync()) _settings.ModdedJoeySavePath = previous;
        }
        finally
        {
            _savingMod = false;
            if (!_closed)
            {
                RefreshModControls();
                if (_closeWhenIdle && !_sessions.AnyRunning && !_pendingLaunch) Close();
            }
        }
    }

    private async void ModdedJoeyOptions_Click(object? sender, RoutedEventArgs args)
    {
        if (!CardToolsAvailable || _settings.ModdedJoeyDirectory is null) return;
        var oldOptions = _settings.ModdedJoeyMods;
        _settings.ModdedJoeyMods = new(ModdedJoeySpeedy.IsChecked == true, ModdedJoeySkipSplash.IsChecked == true,
            ModdedJoeySkipInteractions.IsChecked == true);
        _savingMod = true;
        RefreshModControls();
        try
        {
            if (!await SaveSettingsAsync()) _settings.ModdedJoeyMods = oldOptions;
        }
        finally
        {
            _savingMod = false;
            if (!_closed)
            {
                RefreshModControls();
                if (_closeWhenIdle && !_sessions.AnyRunning && !_pendingLaunch) Close();
            }
        }
    }

    private async void ChooseCardEditor_Click(object? sender, RoutedEventArgs args)
    {
        if (!CardToolsAvailable) return;
        try
        {
            if (!StorageProvider.CanOpen) { Notice("The file picker could not open."); return; }
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Texts.Translate("Choose the card editor’s Windows executable."),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(Texts.Translate("Windows application")) { Patterns = ["*.exe"] }]
            });
            if (!CardToolsAvailable || files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
            var plan = ExternalCardTools.EditorPlan(path);
            await SaveCardToolPathAsync(plan.FileName, editor: true);
        }
        catch (Exception error) when (IsProfileError(error)) { if (!_closed) Notice(error.Message); }
    }

    private void OpenCardEditor_Click(object? sender, RoutedEventArgs args)
    {
        if (!CardToolsAvailable) return;
        try
        {
            using var process = Process.Start(ExternalCardTools.EditorPlan(_settings.CardEditorPath));
            if (process is null) throw new InvalidOperationException("The card editor could not be opened.");
        }
        catch (Exception error) when (IsProfileError(error) || error is System.ComponentModel.Win32Exception)
        {
            NoticeFormat("The card editor could not be opened. {0}", error.Message);
        }
    }

    private async void ChooseModdedJoey_Click(object? sender, RoutedEventArgs args)
    {
        if (!CardToolsAvailable) return;
        try
        {
            if (!StorageProvider.CanPickFolder) { Notice("The folder picker is not available on this system."); return; }
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Texts.Translate("Choose edited Joey folder"), AllowMultiple = false
            });
            if (!CardToolsAvailable || folders.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
            await SaveCardToolPathAsync(path, editor: false);
        }
        catch (Exception error) when (IsProfileError(error)) { if (!_closed) Notice(error.Message); }
    }

    private async Task<bool> SaveCardToolPathAsync(string path, bool editor)
    {
        if (!CardToolsAvailable) return false;
        _savingMod = true;
        var previousPath = editor ? _settings.CardEditorPath : _settings.ModdedJoeyDirectory;
        var previousMods = _settings.ModdedJoeyMods;
        var previousSave = _settings.ModdedJoeySavePath;
        var previousInstallations = _settings.Installations;
        RefreshModControls();
        try
        {
            if (editor) _settings.CardEditorPath = path;
            else
            {
                // An exact Joey folder may have been added before its loose card data was in place.
                var regularGames = previousInstallations.Where(game => !ExternalCardTools.MatchesJoeyFolder(game, path)).ToList();
                var edited = await ExternalCardTools.InspectJoeyAsync(path, regularGames);
                if (_closed) return false;
                _profiles.CheckModdedFolder(edited.DiscoveryRoot);
                _settings.ModdedJoeyDirectory = edited.DiscoveryRoot;
                if (!string.Equals(previousPath, edited.DiscoveryRoot, PathComparison)) _settings.ModdedJoeySavePath = null;
                _settings.ModdedJoeyMods ??= _settings.GetModdedJoeyMods();
                _settings.Installations = regularGames;
            }

            if (!await SaveSettingsAsync())
            {
                if (editor) _settings.CardEditorPath = previousPath;
                else
                {
                    _settings.ModdedJoeyDirectory = previousPath;
                    _settings.ModdedJoeyMods = previousMods;
                    _settings.ModdedJoeySavePath = previousSave;
                    _settings.Installations = previousInstallations;
                }
                return false;
            }
            if (_closed) return false;
            if (!editor)
            {
                if (previousInstallations.Count != _settings.Installations.Count)
                {
                    RenderLibrary();
                    RenderLocations();
                }
                await RefreshSessionsAsync();
            }
            if (!_closed) Notice(editor ? "Card editor path saved." : "Edited Joey folder saved. Use Play Modded Joey in Games.");
            return true;
        }
        catch (Exception error) when (IsProfileError(error))
        {
            if (!_closed) Notice(error.Message);
            return false;
        }
        finally
        {
            _savingMod = false;
            if (!_closed)
            {
                RefreshModControls();
                if (_closeWhenIdle && !_sessions.AnyRunning && !_pendingLaunch) Close();
            }
        }
    }

    private async void CardToolsHelp_Click(object? sender, RoutedEventArgs args)
    {
        var help = new Window
        {
            Title = Texts.Translate("Card editor and Modded Joey help"),
            Width = 540, Height = 530, MinWidth = 400, MinHeight = 320,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var release = new Button { Content = Texts.Translate("Toolset release"), Classes = { "secondary" } };
        var close = new Button { Content = Texts.Translate("Close"), Classes = { "primary" } };
        release.Click += (_, _) =>
        {
            try { using var process = Process.Start(new ProcessStartInfo(ToolsetRelease) { UseShellExecute = true }); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            { Notice("The Toolset release page could not be opened."); }
        };
        close.Click += (_, _) => help.Close();
        help.Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 14,
                Children =
                {
                    new TextBlock { Text = Texts.Translate("Card editor and Modded Joey (experimental)"), FontSize = 21,
                        FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    HelpText("Choose your own editor executable in Mods. Open Card Editor starts it. Use the editor’s folder picker to open and save your unpacked card library."),
                    HelpText("Prepare a separate copy of the supported Joey the Passion game with your Toolset loader and edited data. Keep the original card slots in order and append new cards. Choose that folder in Mods."),
                    HelpText("Keep the unpacked data folder beside joey_pc.exe. You can also choose the game folder in Add Game path and select Add as Modded Joey."),
                    HelpText("Open the edited game’s unpacked data folder in the editor and mark new cards as available in Joey before saving."),
                    HelpText("In Games, use Play Modded Joey. If Joey needs to create its save, reach the main menu and quit normally to finish setup. A stock game is optional."),
                    HelpText("Use Choose Modded Joey save to confirm the system.dat Joey uses. The launcher checks your choice against Windows and keeps any other save files in place."),
                    HelpText("The Toolset manages custom cards. Saving quantities for newly added cards is experimental."),
                    HelpText("The startup skips require a compatible loader. Use Joey’s in-game options to change its display mode."),
                    HelpText("HD card artwork, New card rewards, Custom opponent decks and Temporary all cards use the original card pool."),
                    new WrapPanel { Children = { release, close } }
                }
            }
        };
        await help.ShowDialog(this);
    }

    private static TextBlock HelpText(string message) => new()
    {
        Text = Texts.Translate(message), TextWrapping = TextWrapping.Wrap, Classes = { "quiet" }, LineHeight = 22
    };
}
