using PowerOfChaos.Launcher.Core.Collections;
using PowerOfChaos.Launcher.Core.Discovery;
using PowerOfChaos.Launcher.Core.Storage;

namespace PowerOfChaos.Launcher.Core.Launching;

/// <summary>
/// The games' own language option. Each of the three executables lists -Leng, -Lger, -Lfra, -Lita, -Lspa and -Ljpn
/// beside -speedy, and their data carries the text tables of all six languages. The launcher passes the option
/// the same way it passes -speedy: as a launch argument. Nothing is patched and no file is changed.
/// </summary>
public static class GameLanguageOption
{
    // The largest inspected data archive lists about 3,600 resources.
    private const int MaximumArchiveEntries = 20000;
    private static readonly string[] TextTables = ["card_name", "card_desc", "dlg_text"];

    /// <summary>
    /// Returns the option for a language whose text tables this installation carries. Null leaves the game in
    /// its own language: for an unknown language, another data layout, or files that cannot be read just now.
    /// </summary>
    public static string? For(GameInstallation installation, string? language, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (CardLanguages.Match(language?.Trim()) is not { } selected) return null;
        var code = CardLanguages.Get(selected).ResourceCode;
        try
        {
            if (installation.IsUnpacked)
                return TextTables.All(table => UnpackedGameFiles.OrdinaryFile(Path.Combine(installation.DataPath, "bin#", table + code + ".bin")))
                    ? "-L" + code : null;
            var names = GameArchive.ReadNames(installation.DataPath, MaximumArchiveEntries, cancellationToken);
            if (names is null) return null;
            var present = new HashSet<string>(names.Select(name => name.Replace('/', '\\')), StringComparer.OrdinalIgnoreCase);
            return TextTables.All(table => present.Contains(@"bin#\" + table + code + ".bin")) ? "-L" + code : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
