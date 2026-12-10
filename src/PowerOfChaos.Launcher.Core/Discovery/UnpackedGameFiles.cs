using PowerOfChaos.Launcher.Core.Collections;

namespace PowerOfChaos.Launcher.Core.Discovery;

internal static class UnpackedGameFiles
{
    private const int MaximumVoiceFolders = 32;
    private static readonly (string Folder, string Language)[] VoiceNames =
    [
        ("english", "en"), ("german", "de"), ("french", "fr"),
        ("italian", "it"), ("spanish", "es"), ("japanese", "ja")
    ];

    public static bool TryRead(GameInstallation game, CancellationToken token, out string? language)
    {
        language = null;
        var root = Path.GetDirectoryName(game.ExecutablePath)!;
        if (!SamePath(Path.GetDirectoryName(game.DataPath), root) || !SamePath(Path.GetDirectoryName(game.VoicePath), root)
            || !Path.GetFileName(game.DataPath).Equals("data", StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(game.VoicePath).Equals("voice", StringComparison.OrdinalIgnoreCase)
            || !OrdinaryFile(game.ExecutablePath)) return false;
        var bin = Path.Combine(game.DataPath, "bin#");
        var title = Path.Combine(game.DataPath, game.GameId[..1]);
        var voice = Path.Combine(game.VoicePath, game.GameId);
        if (!OrdinaryDirectory(bin) || !OrdinaryDirectory(Path.Combine(title, "duel"))
            || !OrdinaryDirectory(Path.Combine(title, "title")) || !OrdinaryDirectory(voice)) return false;
        var ids = Path.Combine(bin, "card_id.bin");
        var pack = Path.Combine(bin, "card_pack.bin");
        var properties = Path.Combine(bin, "card_prop.bin");
        if (!OrdinaryFile(ids) || !OrdinaryFile(pack) || !OrdinaryFile(properties)) return false;
        var size = new FileInfo(ids).Length;
        if (size < CollectionSave.CardSlots * sizeof(ushort) || size > 8192 || size % 2 != 0
            || new FileInfo(pack).Length != size || new FileInfo(properties).Length != size * 2) return false;

        var folders = new List<string>();
        var visited = 0;
        foreach (var folder in new DirectoryInfo(voice).EnumerateDirectories())
        {
            token.ThrowIfCancellationRequested();
            if (++visited > MaximumVoiceFolders) return false;
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (HasWave(Path.Combine(folder.FullName, "internal"), token)
                && HasWave(Path.Combine(folder.FullName, "stream"), token)) folders.Add(folder.Name);
        }
        if (folders.Count == 1) language = LanguageForVoiceFolder(folders[0]);
        return folders.Count > 0;
    }

    /// <summary>The launcher language for one of the games' own voice folder names, or null for another name.</summary>
    internal static string? LanguageForVoiceFolder(string folder) =>
        VoiceNames.FirstOrDefault(pair => pair.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)).Language;

    public static bool OrdinaryFile(string path) => File.Exists(path) && OrdinaryPath(path);
    public static bool OrdinaryDirectory(string path) => Directory.Exists(path) && OrdinaryPath(path);

    private static bool HasWave(string directory, CancellationToken token)
    {
        if (!OrdinaryDirectory(directory)) return false;
        Span<byte> header = stackalloc byte[12];
        foreach (var path in Directory.EnumerateFiles(directory).Take(256))
        {
            token.ThrowIfCancellationRequested();
            if (!Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase) || !OrdinaryFile(path)) continue;
            using var input = File.OpenRead(path);
            if (input.Length < header.Length) continue;
            input.ReadExactly(header);
            if (header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8)) return true;
        }
        return false;
    }

    private static bool OrdinaryPath(string path)
    {
        for (var part = Path.GetFullPath(path); part is not null; part = Path.GetDirectoryName(part))
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint)) return false;
        return true;
    }

    private static bool SamePath(string? left, string? right) => string.Equals(left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
