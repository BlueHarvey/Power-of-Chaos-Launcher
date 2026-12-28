using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using PowerOfChaos.Launcher.Core.Collections;
using PowerOfChaos.Launcher.Core.Storage;

namespace PowerOfChaos.Launcher.Core.Launching;

internal sealed record EditedJoeyLoader(byte[] Bytes, string Sha256);

/// <summary>Launches user-provided tools and validates a separate Joey installation without changing its files.</summary>
public static class ExternalCardTools
{
    internal const string LoaderFileName = "msacm32.dll";

    public static ProcessStartInfo EditorPlan(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || GameCatalog.All.Any(game => game.ExecutableName.Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Choose the card editor’s Windows executable.");
        using var executable = ReadPe(path, isDll: false);
        var fullPath = Path.GetFullPath(path);
        return new ProcessStartInfo { FileName = fullPath, WorkingDirectory = Path.GetDirectoryName(fullPath)!, UseShellExecute = false };
    }

    public static Task<GameInstallation> InspectJoeyAsync(string folder, IReadOnlyList<GameInstallation> stockGames,
        CancellationToken cancellationToken = default) => Task.Run(() => InspectJoey(folder, stockGames, cancellationToken), cancellationToken);

    internal static GameInstallation InspectJoey(string folder, IReadOnlyList<GameInstallation> stockGames, CancellationToken token,
        SplashProfile? supportedBuild = null)
    {
        if (!Path.IsPathFullyQualified(folder)) throw new InvalidDataException("Choose the edited Joey folder.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (stockGames.Any(game => Overlaps(root, Path.GetDirectoryName(game.ExecutablePath)!)))
            throw new InvalidOperationException("Choose a separate edited Joey folder outside the installed games.");
        var executable = Path.Combine(root, GameCatalog.Get("joey").ExecutableName);
        var (data, voice) = FindArchives(root, token);
        using (var file = ReadPe(executable, isDll: false, x86: true))
        {
            var build = supportedBuild ?? GameModProfiles.Profiles.First(profile => profile.GameId == "joey");
            if (file.Length != build.Length || !Convert.ToHexString(SHA256.HashData(file))
                    .Equals(build.OriginalHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("This Joey executable is unsupported by the Modded Joey integration.");
        }
        // The loader is supplied by the user and loaded by the game from this same folder.
        using (ReadPe(Path.Combine(root, LoaderFileName), isDll: true, x86: true)) { }
        TemporaryCollectionService.RequireOrdinary(data);
        TemporaryCollectionService.RequireOrdinary(voice);
        if (!File.Exists(voice)) throw new InvalidDataException("The edited Joey folder needs its original voice.dat file.");
        var original = GameArchive.Read(data, [@"bin#\card_id.bin"], 8192, token);
        var bin = Path.Combine(root, "data", "bin#");
        var idsPath = Path.Combine(bin, "card_id.bin");
        TemporaryCollectionService.RequireOrdinary(idsPath);
        using var edited = File.OpenRead(idsPath);
        var originalLength = CollectionSave.CardSlots * sizeof(ushort);
        if (original is null || original[0].Length != originalLength || edited.Length < originalLength
            || edited.Length > 4096 * sizeof(ushort) || edited.Length % sizeof(ushort) != 0)
            throw new InvalidDataException("The edited Joey card table has an unsupported size.");
        var ids = new byte[(int)edited.Length];
        edited.ReadExactly(ids);
        if (!ids.AsSpan(0, originalLength).SequenceEqual(original[0]))
            throw new InvalidDataException("Keep Joey’s original card slots in order and add custom cards after them.");
        var seen = new HashSet<ushort>();
        for (var offset = 0; offset < ids.Length; offset += sizeof(ushort))
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(ids.AsSpan(offset));
            var added = seen.Add(id);
            if (offset >= originalLength && (!added || id > 4095))
                throw new InvalidDataException("Each custom card needs an unused ID between 0 and 4095.");
        }
        var slots = ids.Length / sizeof(ushort);
        VerifyTableSize(Path.Combine(bin, "card_pack.bin"), slots * sizeof(ushort));
        VerifyTableSize(Path.Combine(bin, "card_prop.bin"), slots * sizeof(uint));
        token.ThrowIfCancellationRequested();
        return new GameInstallation("joey", executable, data, voice, root);
    }

    // These loaders use relative paths for mods and patches, so reuse the selected working directory.
    // A different loader can still run directly from the user's installation.
    internal static async Task<EditedJoeyLoader?> ReadEditedJoeyLoaderAsync(GameInstallation game, CancellationToken token)
    {
        var source = Path.Combine(Path.GetDirectoryName(game.ExecutablePath)!, LoaderFileName);
        using var stream = ReadPe(source, isDll: true, x86: true);
        if (stream.Length is not (182784 or 290304 or 297472)) return null;
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        return (bytes.Length, sha256) is
            (182784, "B61A1AF11F5C30878A84CBCA89495E57BE9F7CB42CFD11D9C2A1ED0895698031") or // Toolset v1.3.0
            (290304, "85BF3031DE6B7E48B533C0FED67A2814DDA0037F377694098401FB3B3023423A") or // Toolset v1.3.2
            (297472, "0E8A81EAD9568407C04465B5EB11561EFBA1C8FB217886FDF59D3486AF628438")    // inspected expanded pool
            ? new EditedJoeyLoader(bytes, sha256) : null;
    }

    // Moving the executable changes Windows' DLL search order. Preserve other application-local DLLs by launching directly.
    internal static bool HasOtherLaunchDlls(string directory) => Directory.EnumerateFiles(directory)
        .Any(path => Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)
            && !Path.GetFileName(path).Equals(LoaderFileName, StringComparison.OrdinalIgnoreCase));

    public static bool MatchesJoeyFolder(GameInstallation game, string? editedFolder) =>
        game.GameId == "joey" && editedFolder is not null && string.Equals(
            Path.GetDirectoryName(Path.GetFullPath(game.ExecutablePath)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(editedFolder)),
            StringComparison.OrdinalIgnoreCase);

    internal static bool HasEditedJoeyLayout(GameInstallation game)
    {
        if (game.GameId != "joey") return false;
        var folder = Path.GetDirectoryName(Path.GetFullPath(game.ExecutablePath))!;
        if (!File.Exists(Path.Combine(folder, LoaderFileName))) return false;
        var unpacked = Path.Combine(folder, "data");
        var bin = Path.Combine(unpacked, "bin#");
        foreach (var directory in new[] { unpacked, bin })
        {
            if (!Directory.Exists(directory)) return false;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return true;
        }
        return File.Exists(Path.Combine(bin, "card_id.bin"));
    }

    private static (string Data, string Voice) FindArchives(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        TemporaryCollectionService.RequireOrdinary(directory);
        var archives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var enumerated = 0;
        // The game ships Voice.dat; preserve the actual spelling on case-sensitive file systems.
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            token.ThrowIfCancellationRequested();
            if (++enumerated > 20000)
                throw new InvalidDataException("The edited Joey folder contains too many entries.");
            var name = Path.GetFileName(entry);
            if (!name.Equals("data.dat", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("voice.dat", StringComparison.OrdinalIgnoreCase)) continue;
            TemporaryCollectionService.RequireOrdinary(entry);
            if (!archives.TryAdd(name, entry))
                throw new InvalidDataException("The edited Joey folder contains archive filenames that differ only by letter case.");
        }
        return (archives.GetValueOrDefault("data.dat", Path.Combine(directory, "data.dat")),
            archives.GetValueOrDefault("voice.dat", Path.Combine(directory, "voice.dat")));
    }

    private static bool Overlaps(string first, string second) =>
        IsWithin(first, second) || IsWithin(second, first);

    private static bool IsWithin(string root, string candidate)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void VerifyTableSize(string path, int expectedLength)
    {
        TemporaryCollectionService.RequireOrdinary(path);
        using var table = File.OpenRead(path);
        if (table.Length != expectedLength)
            throw new InvalidDataException("The edited Joey card tables contain different numbers of entries.");
    }

    private static FileStream ReadPe(string path, bool isDll, bool x86 = false)
    {
        TemporaryCollectionService.RequireOrdinary(path);
        var file = File.OpenRead(path);
        try
        {
            using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
            var header = pe.PEHeaders.CoffHeader;
            if (pe.PEHeaders.PEHeader is null || !header.Characteristics.HasFlag(Characteristics.ExecutableImage)
                || header.Characteristics.HasFlag(Characteristics.Dll) != isDll || x86 && header.Machine != Machine.I386)
                throw new InvalidDataException("An executable or loader file has an unsupported Windows format.");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }
}
