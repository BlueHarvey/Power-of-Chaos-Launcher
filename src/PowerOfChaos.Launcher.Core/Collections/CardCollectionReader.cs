using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;
using PowerOfChaos.Launcher.Core.Storage;

namespace PowerOfChaos.Launcher.Core.Collections;

/// <summary>Reads one shared collection and the installed games' own card pools.</summary>
public sealed class CardCollectionReader
{
    private const string CommonFolder = "Yu-Gi-Oh! Power of Chaos Common";
    private const string NativeSystemKey = @"KONAMI\Yu-Gi-Oh! Power Of Chaos\system";
    internal const string ConflictingModdedSaveFolders =
        "Modded Joey found different Windows shared save folders. Resolve the Windows save locations before playing.\n{0}";
    private readonly Func<IReadOnlyList<GameInstallation>, IEnumerable<string>> _findSaves;
    private readonly Func<string, IReadOnlyList<string>>? _readModdedDirectories;
    private readonly Func<string, string?>? _moddedVirtualPath;
    private readonly Func<bool> _moddedCanVirtualize = () => true;
    private readonly bool _usesWindowsSaveRegistration;

    public CardCollectionReader(Func<IReadOnlyList<GameInstallation>, IEnumerable<string>>? findSaves = null)
    {
        _findSaves = findSaves ?? FindSaves;
        if (findSaves is null && OperatingSystem.IsWindows())
        {
            _usesWindowsSaveRegistration = true;
            _readModdedDirectories = ReadModdedDirectories;
            _moddedVirtualPath = VirtualizedPath;
            _moddedCanVirtualize = UsesLegacyRegistryVirtualization;
        }
    }

    internal CardCollectionReader(Func<IReadOnlyList<GameInstallation>, IEnumerable<string>> findSaves,
        Func<string, IReadOnlyList<string>> readModdedDirectories, Func<string, string?> moddedVirtualPath,
        Func<bool>? moddedCanVirtualize = null) : this(findSaves)
    {
        _readModdedDirectories = readModdedDirectories;
        _moddedVirtualPath = moddedVirtualPath;
        if (moddedCanVirtualize is not null) _moddedCanVirtualize = moddedCanVirtualize;
    }

    public Task<CollectionSnapshot> ReadAsync(IReadOnlyList<GameInstallation> installations,
        string? selectedSave = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installations);
        cancellationToken.ThrowIfCancellationRequested();
        var games = SupportedGames(installations);
        return Task.Run(() => Read(games, selectedSave, false, cancellationToken), cancellationToken);
    }

    internal Task<CollectionSnapshot> ReadUnplayedAsync(IReadOnlyList<GameInstallation> games, CancellationToken token)
        => Task.Run(() => Read(SupportedGames(games), null, true, token), token);

    private static GameInstallation[] SupportedGames(IReadOnlyList<GameInstallation> installations)
        => installations.Where(i => GameCatalog.All.Any(g => g.Id == i.GameId)).DistinctBy(i => i.GameId).Take(3).ToArray();

    internal string ResolveActiveSave(IReadOnlyList<GameInstallation> games)
    {
        var candidates = SaveCandidates(games).Where(File.Exists).ToArray();
        if (candidates.Length != 1)
            throw new InvalidOperationException("The games' active shared save must be found unambiguously. Play once on the original profile first.");
        return TemporaryCollectionService.ValidateTargetPath(candidates[0]);
    }

    internal string? FindModdedSave(IReadOnlyList<GameInstallation> games, string? selectedSave = null)
    {
        var active = _readModdedDirectories is null ? ResolveActiveSave(games)
            : FindRegisteredModdedSave(_readModdedDirectories("CommonDir"), ModdedVirtualPath, SaveExists);
        if (selectedSave is not null)
        {
            var selection = TemporaryCollectionService.ValidateTargetPath(selectedSave);
            if (active is null)
                throw new InvalidOperationException("Joey has no active shared save yet. Use automatic save location to set up a new save.");
            if (!SavePaths.Equals(active, selection))
                throw new InvalidOperationException(string.Format("Choose the save that Joey uses. Its active save is {0}", active));
        }
        return active;
    }

    internal static string? FindRegisteredModdedSave(IReadOnlyList<string> configuredDirectories,
        Func<string, string?> virtualizedPath, Func<string, bool> fileExists)
    {
        var directory = SingleModdedDirectory(configuredDirectories);
        if (directory is null) return null;

        var available = ModdedSavePaths(directory, virtualizedPath).Where(fileExists).ToArray();
        if (available.Length > 1)
            throw new InvalidOperationException("Modded Joey found both a shared save and a Windows VirtualStore copy. Keep a backup and resolve which save the game uses.");
        return available.SingleOrDefault();
    }

    internal IReadOnlyList<string> ModdedSaveSetupTargets(GameInstallation game)
    {
        if (_readModdedDirectories is null) throw new InvalidOperationException("Modded Joey could not check the Windows save settings.");
        var registered = SingleModdedDirectory(_readModdedDirectories("CommonDir"));
        var folders = new List<string>();
        if (registered is not null) folders.Add(registered);
        // Joey reads its native 32-bit system key. A CommonDir found in another registry view
        // may be ignored, so protect the native fallback even if a registered path is missing.
        var workingDirectory = Path.GetDirectoryName(game.ExecutablePath)!;
        foreach (var install in _readModdedDirectories("InstallDirJ").Append(workingDirectory))
        {
            folders.Add(Path.Combine(install, CommonFolder));
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(install));
            if (parent is not null) folders.Add(Path.Combine(parent, CommonFolder));
        }
        var targets = folders.SelectMany(folder => ModdedSavePaths(folder, ModdedVirtualPath))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (targets.Any(SaveExists))
            throw new InvalidOperationException("Modded Joey found an existing save outside its registered save location. First-run setup left it untouched.");
        return targets;
    }

    private static string? SingleModdedDirectory(IReadOnlyList<string> configuredDirectories)
    {
        var configured = configuredDirectories.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (configured.Length > 1)
            throw new InvalidOperationException(string.Format(ConflictingModdedSaveFolders, string.Join('\n', configured)));
        return configured.SingleOrDefault();
    }

    private static IEnumerable<string> ModdedSavePaths(string directory, Func<string, string?> virtualizedPath)
    {
        var original = TemporaryCollectionService.ValidateTargetPath(Path.Combine(directory, "system.dat"));
        yield return original;
        if (virtualizedPath(original) is { } virtualized && !SavePaths.Equals(virtualized, original))
            yield return TemporaryCollectionService.ValidateTargetPath(virtualized);
    }

    private string? ModdedVirtualPath(string path) => _moddedCanVirtualize() ? _moddedVirtualPath!(path) : null;

    internal static bool SaveExists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                throw new InvalidDataException("A Modded Joey save location points to a directory.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal bool IsRecoveryTarget(IReadOnlyList<GameInstallation> games, string target)
    {
        var candidates = SaveCandidates(games).ToArray();
        var existing = candidates.Where(File.Exists).ToArray();
        if (existing.Length != 0)
            return existing.Length == 1 && MatchesRecoveryTarget(existing[0], target);
        return candidates.Any(path => MatchesRecoveryTarget(path, target));
    }

    internal bool IsModdedRecoveryTarget(IReadOnlyList<GameInstallation> games, string target)
    {
        if (_readModdedDirectories is null) return IsRecoveryTarget(games, target);
        var configured = _readModdedDirectories("CommonDir");
        var active = FindRegisteredModdedSave(configured, ModdedVirtualPath, SaveExists);
        if (active is not null) return SavePaths.Equals(active, target);
        var directory = SingleModdedDirectory(configured);
        return directory is not null && ModdedSavePaths(directory, ModdedVirtualPath).Contains(target, SavePaths);
    }

    private static bool MatchesRecoveryTarget(string candidate, string target) => SavePaths.Equals(candidate, target)
        || OperatingSystem.IsWindows() && SavePaths.Equals(VirtualizedPath(candidate), target);

    private static StringComparer SavePaths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private IEnumerable<string> SaveCandidates(IReadOnlyList<GameInstallation> games)
        => _findSaves(games).Take(128).Select(Path.GetFullPath).Distinct(SavePaths);

    internal IReadOnlyList<string> ExistingNativeSavePaths(IReadOnlyList<GameInstallation> games)
    {
        var candidates = _usesWindowsSaveRegistration && OperatingSystem.IsWindows()
            ? UnpackedSaveCandidates(games) : SaveCandidates(games);
        return candidates.Distinct(SavePaths).Where(SaveExists).ToArray();
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> UnpackedSaveCandidates(IReadOnlyList<GameInstallation> games)
    {
        IReadOnlyList<string> ReadDirectories(string value) => ReadCommonDirectories(
            (hive, view, key) => ReadRegistryDirectory(hive, view, key, value, allowUnavailable: false),
            Environment.Is64BitOperatingSystem, includeShadowed: true);

        var common = ReadDirectories("CommonDir");
        var installs = new[] { "InstallDir", "InstallDirY", "InstallDirK", "InstallDirJ" }.SelectMany(ReadDirectories)
            .Concat(games.Select(game => Path.GetDirectoryName(game.ExecutablePath)!)).Distinct(SavePaths);
        var fallbacks = installs.SelectMany(folder =>
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder));
            return parent is null ? [folder] : new[] { folder, parent };
        }).SelectMany(folder => new[] { Path.Combine(folder, "system.dat"), Path.Combine(folder, CommonFolder, "system.dat") });
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var all = FindSaves(games, [], programFiles, path => path)
            .Concat(common.Select(folder => Path.Combine(folder, "system.dat"))).Concat(fallbacks);
        if (programFiles.Length != 0) all = all.Append(Path.Combine(programFiles, CommonFolder, "system.dat"));
        foreach (var path in all)
        {
            var absolute = Path.GetFullPath(path);
            yield return absolute;
            if (VirtualizedPath(absolute) is { } virtualPath) yield return virtualPath;
        }
    }

    private CollectionSnapshot Read(GameInstallation[] games, string? selectedSave, bool empty, CancellationToken token)
    {
        var rows = GameCatalog.All.Select(g => new GameCollectionProgress(g.Id,
            CollectionSnapshot.TotalFor(g.Id), null, games.Any(i => i.GameId == g.Id) ? "Collection unavailable" : "Game not added")).ToArray();
        CollectionSnapshot Unavailable(string message, string? path = null) => new(rows, null, message, path);
        if (games.Length == 0) return Unavailable("Add a game folder to see your collection.");
        string? save = selectedSave;
        try
        {
            token.ThrowIfCancellationRequested();
            var quantities = new byte[CollectionSave.CardSlots];
            if (!empty)
            {
                if (string.IsNullOrWhiteSpace(save))
                {
                    var candidates = _findSaves(games).Take(128).Where(File.Exists)
                        .Select(Path.GetFullPath).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
                    if (candidates.Length != 1) return Unavailable(candidates.Length == 0
                        ? "No collection save found. Choose your system.dat to show owned cards."
                        : "More than one collection save was found. Choose the system.dat you use.");
                    save = candidates[0];
                }
                RequireOrdinaryFile(save);
                var encoded = new byte[CollectionSave.EncodedLength];
                // Let an active game finish or replace its file. The checksum rejects a torn read.
                using var input = new FileStream(save, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (input.Length != CollectionSave.EncodedLength)
                    return Unavailable("This collection save format is not supported.", save);
                input.ReadExactly(encoded);
                if (input.Length != CollectionSave.EncodedLength) throw new InvalidDataException("Save changed during reading.");
                quantities = CollectionSave.ReadQuantities(encoded);
            }
            var unique = new HashSet<ushort>();
            byte[]? sharedIds = null;
            var readable = 0;
            foreach (var game in games)
            {
                token.ThrowIfCancellationRequested();
                var row = Array.FindIndex(rows, r => r.GameId == game.GameId);
                try
                {
                    RequireOrdinaryFile(game.DataPath);
                    var resources = GameArchive.Read(game.DataPath, [@"bin#\card_pack.bin", @"bin#\card_id.bin"], 4096, token);
                    if (resources is null || resources.Any(r => r.Length != CollectionSave.CardSlots * 2))
                        throw new InvalidDataException("Unsupported card tables.");
                    if (sharedIds is not null && !sharedIds.AsSpan().SequenceEqual(resources[1]))
                        return Unavailable("The games use different card layouts. Their shared collection cannot be compared safely.", save);
                    var mask = game.GameId switch { "yugi" => 1, "kaiba" => 3, _ => 7 };
                    var pool = new HashSet<ushort>();
                    var owned = new HashSet<ushort>();
                    var cards = new List<CollectionCard>();
                    for (var index = 0; index < CollectionSave.CardSlots; index++)
                    {
                        var flags = BinaryPrimitives.ReadUInt16LittleEndian(resources[0].AsSpan(index * 2));
                        if ((flags & mask) == 0) continue;
                        var id = BinaryPrimitives.ReadUInt16LittleEndian(resources[1].AsSpan(index * 2));
                        if (id == ushort.MaxValue || !pool.Add(id)) throw new InvalidDataException("Invalid card identities.");
                        if (quantities[index] > 0) owned.Add(id);
                        var origin = (flags & 1) != 0 ? "yugi" : (flags & 2) != 0 ? "kaiba" : "joey";
                        cards.Add(new CollectionCard(index, id, quantities[index], origin));
                    }
                    if (pool.Count != rows[row].TotalCards) throw new InvalidDataException("Unsupported card pool.");
                    sharedIds = resources[1];
                    unique.UnionWith(owned);
                    rows[row] = rows[row] with { OwnedCards = owned.Count, Message = "Shared collection",
                        Cards = cards.OrderBy(card => card.CardId).ToArray() };
                    readable++;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
                {
                    rows[row] = rows[row] with { Message = "Card data unavailable or unsupported" };
                }
            }
            if (readable == 0) return Unavailable("The games' card data could not be read. Check their locations.", save);
            if (unique.Count > CollectionSnapshot.MaximumUniqueCards)
                return Unavailable("The combined card pool is not supported.", save);
            return new(rows, unique.Count, readable == 3
                ? "One shared collection. Duplicate cards count once."
                : "Unique cards from the readable games. Add all three games for the complete total.", save);
        }
        catch (FileNotFoundException) { return Unavailable("The selected collection save was not found. Choose system.dat again.", save); }
        catch (DirectoryNotFoundException) { return Unavailable("The collection save folder was not found.", save); }
        catch (InvalidDataException) { return Unavailable("This save is damaged or uses an unsupported format. No cards were counted.", save); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return Unavailable("The collection save could not be read. Refresh after the game finishes saving.", save);
        }
    }

    private static void RequireOrdinaryFile(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("An absolute file path is required.");
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked collection paths are not supported.");
    }

    private static IEnumerable<string> FindSaves(IReadOnlyList<GameInstallation> installations)
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows redirects a legacy game's registry and Program Files writes only while it runs without
            // administrator rights. A launcher started as administrator starts the game the same way, and that
            // game reads the machine-wide values and the real files instead.
            var virtualized = UsesLegacyVirtualizationOrDefault();
            return FindSaves(installations, ReadCommonDirectories(virtualized),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                virtualized ? VirtualizedOrOriginal : path => path);
        }
        return FindSaves(installations, [], null, path => path);
    }

    internal static IEnumerable<string> FindSaves(IReadOnlyList<GameInstallation> installations,
        IReadOnlyList<string> configuredDirectories, string? programFiles, Func<string, string> resolvePath)
    {
        // CommonDir is the game's configured shared save, not just another guessed search location.
        // A missing configured save must not silently select an unrelated old installation's save.
        if (configuredDirectories.Count > 0)
        {
            foreach (var directory in configuredDirectories)
                yield return resolvePath(Path.Combine(directory, "system.dat"));
            yield break;
        }
        if (!string.IsNullOrEmpty(programFiles))
            yield return resolvePath(Path.Combine(programFiles, "KONAMI", CommonFolder, "system.dat"));
        foreach (var installation in installations)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installation.DiscoveryRoot));
            var comparer = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var current = Path.GetDirectoryName(installation.ExecutablePath);
            for (var depth = 0; current is not null && depth < 8; depth++, current = Path.GetDirectoryName(current))
            {
                if (!current.Equals(root, comparer) && !current.StartsWith(root + Path.DirectorySeparatorChar, comparer)) break;
                yield return resolvePath(Path.Combine(current, "system.dat"));
                yield return resolvePath(Path.Combine(current, CommonFolder, "system.dat"));
                if (current.Equals(root, comparer)) break;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string VirtualizedOrOriginal(string path)
    {
        var virtualized = VirtualizedPath(path);
        return File.Exists(virtualized) ? virtualized : path;
    }

    [SupportedOSPlatform("windows")]
    private static string? VirtualizedPath(string path) => Path.GetPathRoot(path) is { Length: > 0 } root
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VirtualStore", path[root.Length..])
        : null;

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> ReadCommonDirectories(bool virtualized) =>
        ReadCommonDirectories((hive, view, path) => ReadRegistryDirectory(hive, view, path, "CommonDir", allowUnavailable: true),
            Environment.Is64BitOperatingSystem, virtualized: virtualized);

    [SupportedOSPlatform("windows")]
    private static bool UsesLegacyVirtualizationOrDefault()
    {
        try { return UsesLegacyRegistryVirtualization(); }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException) { return true; }
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> ReadModdedDirectories(string valueName)
    {
        object? ReadValue(RegistryHive hive, RegistryView view, string path) =>
            ReadRegistryDirectory(hive, view, path, valueName, allowUnavailable: false);
        return valueName == "CommonDir"
            ? ReadJoeyCommonDirectories(ReadValue, Environment.Is64BitOperatingSystem, UsesLegacyRegistryVirtualization())
            : ReadCommonDirectories(ReadValue, Environment.Is64BitOperatingSystem);
    }

    [SupportedOSPlatform("windows")]
    internal static IReadOnlyList<string> ReadJoeyCommonDirectories(
        Func<RegistryHive, RegistryView, string, object?> readValue, bool is64BitOperatingSystem, bool virtualized)
    {
        // The verified 32-bit Joey executable opens HKLM's system subkey, never the root key
        // or a separate HKCU setting. When legacy virtualization applies, its per-user copy takes precedence.
        var virtualKey = @"SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\"
            + (is64BitOperatingSystem ? @"WOW6432Node\" : "") + NativeSystemKey;
        var directory = (virtualized ? readValue(RegistryHive.CurrentUser, RegistryView.Registry64, virtualKey) : null)
            ?? readValue(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\" + NativeSystemKey);
        return directory is string path ? [path] : [];
    }

    [SupportedOSPlatform("windows")]
    private static bool UsesLegacyRegistryVirtualization()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!Environment.UserInteractive || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return false;
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var policy = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", writable: false);
        return !Equals(policy?.GetValue("EnableLUA"), 0) && !Equals(policy?.GetValue("EnableVirtualization"), 0);
    }

    [SupportedOSPlatform("windows")]
    internal static IReadOnlyList<string> ReadCommonDirectories(
        Func<RegistryHive, RegistryView, string, object?> readValue, bool is64BitOperatingSystem, bool includeShadowed = false,
        bool virtualized = true)
    {
        var result = new List<string>();
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        foreach (var suffix in new[] { "", @"\system" })
        {
            const string gameKey = @"KONAMI\Yu-Gi-Oh! Power Of Chaos";
            var key = @"SOFTWARE\" + gameKey + suffix;
            var virtualKey = @"SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\"
                + (is64BitOperatingSystem && view == RegistryView.Registry32 ? @"WOW6432Node\" : "") + gameKey + suffix;
            // Legacy 32-bit games see the per-user virtual value before the machine value.
            // Inspect the explicit physical VirtualStore path in the 64-bit view to avoid redirection.
            // Without legacy virtualization the game never sees the per-user copy, so neither may the launcher.
            var virtualValue = virtualized ? readValue(RegistryHive.CurrentUser, RegistryView.Registry64, virtualKey) : null;
            AddDirectory(virtualValue);
            if (includeShadowed || virtualValue is null) AddDirectory(readValue(RegistryHive.LocalMachine, view, key));
            AddDirectory(readValue(RegistryHive.CurrentUser, view, key));
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        void AddDirectory(object? value)
        {
            if (value is string directory && Path.IsPathFullyQualified(directory)) result.Add(directory);
        }
    }

    [SupportedOSPlatform("windows")]
    private static object? ReadRegistryDirectory(RegistryHive hive, RegistryView view, string path, string valueName, bool allowUnavailable)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(path, writable: false);
            var value = key?.GetValue(valueName, null,
                allowUnavailable ? RegistryValueOptions.None : RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (!allowUnavailable && value is not null && (value is not string directory || !Path.IsPathFullyQualified(directory)))
                throw new InvalidDataException("Modded Joey found an invalid Windows save or installation folder.");
            return value;
        }
        catch (Exception ex) when (allowUnavailable && ex is (SecurityException or UnauthorizedAccessException or IOException)) { return null; }
        catch (SecurityException ex) { throw new UnauthorizedAccessException("Modded Joey could not read the Windows save settings.", ex); }
    }
}
