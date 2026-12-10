namespace PowerOfChaos.Launcher.Core;

public sealed record GameDefinition(string Id, string Title, string Character, string ExecutableName, string Accent, int Order);

public static class GameCatalog
{
    public static IReadOnlyList<GameDefinition> All { get; } = Array.AsReadOnly(new[]
    {
        new GameDefinition("yugi", "Yugi the Destiny", "Yugi", "yugi_pc.exe", "#C5AD70", 0),
        new GameDefinition("kaiba", "Kaiba the Revenge", "Kaiba", "kaiba_pc.exe", "#75B5CC", 1),
        new GameDefinition("joey", "Joey the Passion", "Joey", "joey_pc.exe", "#D19672", 2)
    });
    public static GameDefinition Get(string id) => All.First(g => g.Id == id);
}

public sealed record GameInstallation(string GameId, string ExecutablePath, string DataPath, string VoicePath, string DiscoveryRoot)
{
    public bool IsUnpacked { get; init; }
    public string? VoiceLanguage { get; init; }
    public bool VoiceLanguageIsExplicit { get; init; }
}
public sealed record DiscoveryOptions(int MaxDepth = 6, int MaxDirectories = 10000);
public sealed record DiscoveryResult(IReadOnlyList<GameInstallation> Games, int DirectoriesVisited, int SkippedDirectories, bool LimitReached, IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<string> EditedJoeyFolders { get; init; } = [];
}

public sealed record EditedJoeyOptions(bool SpeedyMode = false, bool SkipSplashScreens = false, bool SkipCharacterInteractions = false);

public sealed class LauncherSettings
{
    public int SchemaVersion { get; set; } = 1;
    public List<string> SearchRoots { get; set; } = [];
    public List<GameInstallation> Installations { get; set; } = [];
    public bool MinimizeOnLaunch { get; set; } = true;
    public bool SkipSplashScreens { get; set; }
    public bool SkipCharacterInteractions { get; set; }
    public bool SpeedyMode { get; set; }
    public bool PlayWindowed { get; set; }
    public bool RestoreOriginalAspectRatio { get; set; }
    public bool HdCardArtwork { get; set; }
    public string? HdCardImageDirectory { get; set; }
    public bool NewCardRewards { get; set; }
    public bool CustomOpponentDecks { get; set; }
    public string WineExecutable { get; set; } = "wine";
    public string? CollectionSavePath { get; set; }
    public string? CardEditorPath { get; set; }
    public string? ModdedJoeyDirectory { get; set; }
    public string? ModdedJoeySavePath { get; set; }
    public EditedJoeyOptions? ModdedJoeyMods { get; set; }
    public string CardLanguage { get; set; } = "en";
    /// <summary>The edition language Play asks for. Null follows the launcher language.</summary>
    public string? GameLanguage { get; set; }

    /// <summary>The voice language Play looks for among the registered editions of a game.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string PreferredGameLanguage => Collections.CardLanguages.Match(GameLanguage?.Trim()) ?? Collections.CardLanguages.Normalize(CardLanguage);

    public EditedJoeyOptions GetModdedJoeyMods() => ModdedJoeyMods ?? new(SpeedyMode, SkipSplashScreens, SkipCharacterInteractions);
}

public static class LauncherPaths
{
    public static string DataDirectory => Environment.GetEnvironmentVariable("POC_LAUNCHER_DATA_DIR") is { Length: > 0 } custom
        ? Path.GetFullPath(custom)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PowerOfChaosLauncher");
}
