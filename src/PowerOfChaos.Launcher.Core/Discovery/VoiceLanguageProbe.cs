using System.Collections.Concurrent;
using PowerOfChaos.Launcher.Core.Storage;

namespace PowerOfChaos.Launcher.Core.Discovery;

/// <summary>Reads which voice language an installation carries from the names in its voice archive. Never reads audio.</summary>
public static class VoiceLanguageProbe
{
    // The inspected voice archives list about 120 resources; a larger directory is another layout.
    private const int MaximumVoiceEntries = 4096;
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Written, string? Language)> Cache = new(Paths);

    /// <summary>
    /// Returns the language when every voice resource of this game lies in one known language folder,
    /// as in <c>joey\german\internal\...</c>. An unreadable, mixed or unknown archive gives null.
    /// </summary>
    public static string? ReadPacked(string voiceArchive, string gameId, CancellationToken cancellationToken = default)
    {
        try
        {
            var names = GameArchive.ReadNames(voiceArchive, MaximumVoiceEntries, cancellationToken);
            if (names is null) return null;
            string? folder = null;
            foreach (var name in names)
            {
                var parts = name.Split('\\', '/');
                if (parts.Length < 3 || !parts[0].Equals(gameId, StringComparison.OrdinalIgnoreCase)) continue;
                if (folder is null) folder = parts[1];
                else if (!folder.Equals(parts[1], StringComparison.OrdinalIgnoreCase)) return null;
            }
            return folder is null ? null : UnpackedGameFiles.LanguageForVoiceFolder(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Fills a missing voice label, for example of an installation added before the launcher detected voices.
    /// A label the user chose, or one that discovery already found, is kept. Nothing is written.
    /// </summary>
    public static GameInstallation WithDetectedVoice(GameInstallation game, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (game.VoiceLanguage is not null) return game;
        try
        {
            if (game.IsUnpacked)
                return UnpackedGameFiles.TryRead(game, cancellationToken, out var folderLanguage) && folderLanguage is not null
                    ? game with { VoiceLanguage = folderLanguage } : game;
            var file = new FileInfo(game.VoicePath);
            if (!file.Exists) return game;
            if (!Cache.TryGetValue(game.VoicePath, out var known) || known.Length != file.Length
                || known.Written != file.LastWriteTimeUtc)
            {
                known = (file.Length, file.LastWriteTimeUtc, ReadPacked(game.VoicePath, game.GameId, cancellationToken));
                Cache[game.VoicePath] = known;
            }
            return known.Language is null ? game : game with { VoiceLanguage = known.Language };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return game;
        }
    }
}
