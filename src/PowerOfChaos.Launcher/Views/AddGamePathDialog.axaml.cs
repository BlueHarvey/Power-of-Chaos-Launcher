using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PowerOfChaos.Launcher.Core;
using PowerOfChaos.Launcher.Core.Collections;
using PowerOfChaos.Launcher.Core.Discovery;
using PowerOfChaos.Launcher.Core.Localization;

namespace PowerOfChaos.Launcher.Views;

public sealed record AddPathResult(string Root, DiscoveryResult Result, string? ModdedJoeyFolder = null,
    string? VoiceLanguage = null);

public partial class AddGamePathDialog : Window
{
    private CancellationTokenSource? _cancellation;
    private bool _scanning;
    private bool _closed;
    private AddPathResult? _pendingModdedJoey;
    private IDisposable? _resultBinding;
    private IDisposable? _cancelBinding;

    public AddGamePathDialog()
    {
        InitializeComponent();
        VoiceSelector.ItemsSource = new[] { LauncherText.Current.Translate("Detect automatically") }
            .Concat(CardLanguages.All.Select(language => language.DisplayName)).ToArray();
        VoiceSelector.SelectedIndex = 0;
        PathInput.TextChanged += (_, _) =>
        {
            if (_pendingModdedJoey is not null)
                ShowResult("The launcher checks for the game executable and its data archives.");
            ClearModdedJoeyChoice();
            ScanButton.IsEnabled = !_scanning && !string.IsNullOrWhiteSpace(PathInput.Text);
        };
        Closed += (_, _) =>
        {
            _closed = true; _cancellation?.Cancel();
            _resultBinding?.Dispose(); _cancelBinding?.Dispose();
        };
        Opened += (_, _) => PathInput.Focus();
        KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Escape) return;
            if (_scanning) _cancellation?.Cancel(); else Close(null);
            e.Handled = true;
        };
    }

    private async void Browse_Click(object? sender, RoutedEventArgs e)
    {
        if (_scanning) return;
        try
        {
            if (!StorageProvider.CanPickFolder) { ShowResult("Paste a folder path to continue."); return; }
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = LauncherText.Current.Translate("Choose a Power of Chaos game folder"), AllowMultiple = false });
            if (folders.Count > 0) PathInput.Text = folders[0].TryGetLocalPath();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { ShowResult("The folder picker could not open. Paste a folder path instead."); }
    }

    private async void Scan_Click(object? sender, RoutedEventArgs e)
    {
        if (_scanning || string.IsNullOrWhiteSpace(PathInput.Text)) return;
        ClearModdedJoeyChoice();
        var root = PathInput.Text.Trim().Trim('"');
        var voice = VoiceSelector.SelectedIndex > 0 ? CardLanguages.All[VoiceSelector.SelectedIndex - 1].Id : null;
        _scanning = true; _cancellation = new CancellationTokenSource();
        ScanButton.IsEnabled = false; PathInput.IsEnabled = false; ScanProgress.IsVisible = true;
        SetCancelText("Cancel scan"); ShowResult("Looking for Yugi, Kaiba and Joey…");
        try
        {
            var result = await new GameDiscovery().ScanAsync(root, cancellationToken: _cancellation.Token);
            if (_closed) return;
            if (result.Games.Count > 0)
            {
                var normalized = result.Games[0].DiscoveryRoot;
                Close(new AddPathResult(normalized, result, VoiceLanguage: voice));
                return;
            }
            if (result.EditedJoeyFolders.Count > 0)
            {
                if (!OperatingSystem.IsWindows())
                    ShowResult("Edited Joey found. Modded Joey is available on Windows.");
                else if (result.EditedJoeyFolders.Count > 1)
                    ShowResult("More than one edited Joey folder was found. Choose the exact game folder.");
                else
                {
                    var folder = result.EditedJoeyFolders[0];
                    _pendingModdedJoey = new AddPathResult(folder, result, folder);
                    AddModdedJoeyButton.IsVisible = true;
                    AddModdedJoeyButton.IsDefault = true;
                    ScanButton.IsVisible = false;
                    ScanButton.IsDefault = false;
                    ShowResult("Edited Joey found. Keep the data folder to use its cards, pictures, and mods.");
                }
                return;
            }
            ShowResult(result.LimitReached
                ? "game not found\nThe search limit was reached. Choose a folder closer to your installation."
                : "game not found\nChoose the game’s installation folder, or a parent folder containing it.");
        }
        catch (OperationCanceledException) { if (!_closed) ShowResult("Scan cancelled. Choose a folder when you’re ready."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!_closed) ShowResult("game not found\nCheck that the folder exists and can be opened.");
        }
        finally
        {
            _cancellation?.Dispose(); _cancellation = null; _scanning = false;
            if (!_closed)
            {
                PathInput.IsEnabled = true; ScanProgress.IsVisible = false;
                SetCancelText("Cancel"); ScanButton.IsEnabled = !string.IsNullOrWhiteSpace(PathInput.Text);
            }
        }
    }

    private void ClearModdedJoeyChoice()
    {
        _pendingModdedJoey = null;
        AddModdedJoeyButton.IsVisible = false;
        AddModdedJoeyButton.IsDefault = false;
        ScanButton.IsVisible = true;
        ScanButton.IsDefault = true;
    }

    private void AddModdedJoey_Click(object? sender, RoutedEventArgs e)
    {
        if (!_scanning && _pendingModdedJoey is { } result) Close(result);
    }

    private void ShowResult(string english)
    {
        _resultBinding?.Dispose();
        _resultBinding = ResultText.Bind(TextBlock.TextProperty,
            new Binding(nameof(LocalizedTextEntry.Value)) { Source = LauncherText.Current.Entry(english), Mode = BindingMode.OneWay });
    }

    private void SetCancelText(string english)
    {
        _cancelBinding?.Dispose();
        _cancelBinding = CancelButton.Bind(ContentControl.ContentProperty,
            new Binding(nameof(LocalizedTextEntry.Value)) { Source = LauncherText.Current.Entry(english), Mode = BindingMode.OneWay });
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        if (_scanning) _cancellation?.Cancel();
        else Close(null);
    }
}
