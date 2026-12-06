using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PowerOfChaos.Launcher.Core;
using PowerOfChaos.Launcher.Core.Collections;
using PowerOfChaos.Launcher.Core.Localization;

namespace PowerOfChaos.Launcher.Views;

internal sealed class GameSourceDialog : Window
{
    public GameSourceDialog(IReadOnlyList<GameInstallation> sources)
    {
        var text = LauncherText.Current;
        Title = text.Translate("Multiple sources found");
        Width = 660;
        Height = 400;
        MinWidth = 470;
        MinHeight = 300;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var heading = new StackPanel { Spacing = 6 };
        heading.Children.Add(new TextBlock { Text = Title, Classes = { "sectionTitle" } });
        heading.Children.Add(new TextBlock
        {
            Text = GameCatalog.Get(sources[0].GameId).Title, Classes = { "quiet" }, TextWrapping = TextWrapping.Wrap
        });
        var paths = new ListBox
        {
            ItemsSource = sources,
            ItemTemplate = new FuncDataTemplate<GameInstallation>((source, _) => new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = Path.GetDirectoryName(source!.ExecutablePath), TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = source.VoiceLanguage is { } language
                        ? CardLanguages.Get(language).DisplayName : text.Translate("Voice language unknown"), Classes = { "quiet" } }
                }
            })
        };
        var cancel = new Button { Content = text.Translate("Cancel"), Classes = { "secondary" } };
        var choose = new Button { Content = text.Translate("Use this source"), Classes = { "primary" }, IsDefault = true, IsEnabled = false };
        cancel.Click += (_, _) => Close(null);
        choose.Click += (_, _) => { if (paths.SelectedItem is GameInstallation source) Close(source); };
        paths.SelectionChanged += (_, _) => choose.IsEnabled = paths.SelectedItem is GameInstallation;
        KeyDown += (_, args) => { if (args.Key == Key.Escape) Close(null); };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10, Children = { cancel, choose } };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 14, Margin = new Thickness(24) };
        Grid.SetRow(paths, 1);
        Grid.SetRow(actions, 2);
        grid.Children.Add(heading);
        grid.Children.Add(paths);
        grid.Children.Add(actions);
        Content = grid;
    }

    public static async Task<IReadOnlyList<GameInstallation>?> ChooseDefaultsAsync(Window owner,
        IEnumerable<GameInstallation> discovered, IEnumerable<GameInstallation> previous)
    {
        var defaults = new List<GameInstallation>();
        var paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var group in discovered.GroupBy(game => game.GameId))
        {
            var choices = group.DistinctBy(game => game.ExecutablePath, paths).ToArray();
            var existing = previous.FirstOrDefault(game => game.GameId == group.Key);
            var selected = choices.FirstOrDefault(game => paths.Equals(game.ExecutablePath, existing?.ExecutablePath));
            if (selected is null)
                selected = choices.Length == 1 ? choices[0] : await new GameSourceDialog(choices).ShowDialog<GameInstallation?>(owner);
            if (selected is null) return null;
            defaults.Add(selected);
        }
        return defaults;
    }
}
