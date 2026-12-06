using PowerOfChaos.Launcher.Core.Collections;

namespace PowerOfChaos.Launcher.Core.Discovery;

public static class GameSources
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static IReadOnlyList<GameInstallation> ForLanguage(GameInstallation primary,
        IEnumerable<GameInstallation> sources, string language)
    {
        var selectedLanguage = CardLanguages.Match(language);
        var matches = sources.Where(source => source.GameId == primary.GameId
            && selectedLanguage is not null && source.VoiceLanguage == selectedLanguage)
            .DistinctBy(source => source.ExecutablePath, Paths).ToArray();
        return matches.Length == 0 ? [primary] : matches;
    }

    public static List<GameInstallation> Merge(IEnumerable<GameInstallation> preferred,
        IEnumerable<GameInstallation> discovered, IEnumerable<GameInstallation> previous)
    {
        var labels = previous.Where(game => game.VoiceLanguage is not null)
            .GroupBy(game => game.ExecutablePath, Paths)
            .ToDictionary(group => group.Key, group => group.First(), Paths);
        return preferred.Concat(discovered).DistinctBy(game => game.ExecutablePath, Paths)
            .Select(game => !game.VoiceLanguageIsExplicit && labels.TryGetValue(game.ExecutablePath, out var old)
                         && (old.VoiceLanguageIsExplicit || game.VoiceLanguage is null)
                ? game with { VoiceLanguage = old.VoiceLanguage, VoiceLanguageIsExplicit = old.VoiceLanguageIsExplicit }
                : game).ToList();
    }
}
