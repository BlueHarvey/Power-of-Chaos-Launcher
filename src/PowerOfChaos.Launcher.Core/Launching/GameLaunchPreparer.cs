using System.Security.Cryptography;
using System.Text;

namespace PowerOfChaos.Launcher.Core.Launching;

public interface IGameLaunchPreparer
{
    Task<string> PrepareExecutableAsync(GameInstallation installation, GameModOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>Builds verified private launch copies. Installed executables and assets are read-only.</summary>
public sealed class GameLaunchPreparer : IGameLaunchPreparer
{
    private readonly string _dataDirectory;
    private readonly IReadOnlyList<SplashProfile> _profiles;
    private readonly OriginalAspectRatioPreparer _displayPreparer;
    private readonly OriginalAspectRatioPreparer _hdCardPreparer;
    private readonly string? _gameplayDirectory;
    private readonly DisplayComponent? _gameplayLibrary;
    private static readonly SemaphoreSlim CacheGate = new(1, 1);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public GameLaunchPreparer(string? dataDirectory = null, string? componentDirectory = null)
        : this(dataDirectory, GameModProfiles.Profiles, componentDirectory) { }
    internal GameLaunchPreparer(string? dataDirectory, IReadOnlyList<SplashProfile> profiles,
        string? componentDirectory = null, IReadOnlyList<DisplayComponent>? components = null,
        WindowsDisplayCacheLocation? displayCache = null, string? hdComponentDirectory = null,
        IReadOnlyList<DisplayComponent>? hdComponents = null, string? gameplayComponentDirectory = null,
        DisplayComponent? gameplayLibrary = null)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory ?? LauncherPaths.DataDirectory);
        _profiles = profiles;
        _gameplayDirectory = gameplayComponentDirectory;
        _gameplayLibrary = gameplayLibrary;
        _displayPreparer = new OriginalAspectRatioPreparer(_dataDirectory, componentDirectory, components, displayCache);
        _hdCardPreparer = new OriginalAspectRatioPreparer(_dataDirectory, hdComponentDirectory, hdComponents, displayCache,
            DisplayVariant.HdCardArtwork);
    }

    public Task<string> PrepareExecutableAsync(GameInstallation installation, bool skipSplashScreens,
        CancellationToken cancellationToken = default) =>
        PrepareExecutableAsync(installation, new GameModOptions(SkipSplashScreens: skipSplashScreens), cancellationToken);

    public async Task<string> PrepareExecutableAsync(GameInstallation installation, GameModOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        var originalPath = Path.GetFullPath(installation.ExecutablePath);
        if (!options.AnyEnabled) return originalPath;
        var definition = GameCatalog.All.FirstOrDefault(game => game.Id == installation.GameId)
            ?? throw new ArgumentException("Unknown game.");
        if (!string.Equals(Path.GetFileName(originalPath), definition.ExecutableName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The selected executable does not match this game.");
        var editedLoader = options.EditedLoader;
        // The edited ACM loader covers Joey's imports, but the display wrapper's AVI library needs more exports.
        if (editedLoader is not null && (installation.GameId != "joey" || options.UsesGameplayComponent || options.UsesDisplayComponent))
            throw new InvalidDataException("The edited Joey loader cannot share this mod configuration.");
        var binaryOptions = options.BinaryOptions;
        var profile = options.BinaryModsEnabled
            ? _profiles.SingleOrDefault(item => item.GameId == installation.GameId && item.Options == binaryOptions)
            : _profiles.FirstOrDefault(item => item.GameId == installation.GameId);
        if (profile is null)
            throw new InvalidDataException("The selected mods are not supported for this game version. Untick the mods to launch normally.");
        if (!options.BinaryModsEnabled) profile = profile with { Changes = [], ModifiedHash = profile.OriginalHash };
        await CacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RefuseLinks(originalPath);
            // The source is bounded and hash checked on EVERY launch, even when a cache already exists.
            var original = await ReadBoundedAsync(originalPath, profile.Length, cancellationToken).ConfigureAwait(false);
            var modified = SkipSplashPatch.Apply(original, profile);
            cancellationToken.ThrowIfCancellationRequested();
            // The gameplay component is read and checked against its pin before anything is written.
            // The decks the user ticked for this game become deck files; each is checked against the game's own cards.
            IReadOnlyList<KeyValuePair<string, byte[]>> deckFiles = options.CustomOpponentDecks
                ? await Decks.OpponentDeckLaunch.BuildAsync(installation,
                    await new Decks.OpponentDeckStore(_dataDirectory).LoadAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false)
                : [];
            var gameplay = options.UsesGameplayComponent
                ? await GameplayLaunchFiles.ReadAsync(_gameplayDirectory, _gameplayLibrary, options, deckFiles, cancellationToken).ConfigureAwait(false)
                : null;
            // HD card artwork carries its own provider build, which also keeps the 4:3 picture.
            if (options.HdCardArtwork)
                return await _hdCardPreparer.PrepareAsync(installation, options, profile, modified, cancellationToken, gameplay)
                    .ConfigureAwait(false);
            if (options.RestoreOriginalAspectRatio || options.PlayWindowed)
                return await _displayPreparer.PrepareAsync(installation, options, profile, modified, cancellationToken, gameplay)
                    .ConfigureAwait(false);
            // Keep a full SHA256 identity without nesting the verbose selection and both full hashes.
            // .NET can write paths which Windows CreateProcess cannot open (including the old v2 cache).
            var identity = string.Join('\n', profile.GameId, options.CacheKey, profile.OriginalHash, profile.ModifiedHash);
            // A launch with the gameplay component never shares a directory with one without it.
            if (gameplay is not null) identity += "\ngameplay\n" + gameplay.Identity;
            if (editedLoader is not null) identity += "\nedited-joey\n" + originalPath + "\n" + editedLoader.Sha256;
            var bucket = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
            var directory = Path.Combine(_dataDirectory, "mod-cache", "v3", profile.GameId, bucket);
            var outputPath = Path.Combine(directory, definition.ExecutableName);
            if (OperatingSystem.IsWindows()) LaunchPlan.ValidateWindowsPaths(outputPath, Path.GetDirectoryName(originalPath)!);
            var installDirectory = Path.GetDirectoryName(originalPath)!;
            if (editedLoader is not null) OriginalAspectRatioPreparer.RefuseOverlap(directory, installDirectory);
            if (directory.Equals(installDirectory, PathComparison)
                || directory.StartsWith(Path.TrimEndingDirectorySeparator(installDirectory) + Path.DirectorySeparatorChar, PathComparison))
                throw new InvalidDataException("The mod cache must be outside the game installation. Choose a separate launcher data directory.");
            gameplay?.RequireReachableFrom(directory);
            RefuseLinks(directory);
            Directory.CreateDirectory(directory);
            RefuseLinks(directory);
            RefuseLinks(outputPath);
            var lockPath = Path.Combine(directory, ".prepare.lock");
            RefuseLinks(lockPath);
            // Cross-process ownership prevents concurrent launchers replacing a cache under preparation.
            await using var ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            // The lock file's time records the last use, so that copies nobody starts any more can be removed.
            // It is bookkeeping only: where the time cannot be set, the launch goes on and this copy merely looks older.
            try { File.SetLastWriteTimeUtc(ownership.SafeFileHandle, DateTime.UtcNow); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            PruneUnusedCopies(Path.GetDirectoryName(directory)!, directory);
            // The gameplay files go in first: an executable is only ever published beside a complete, checked set.
            if (gameplay is not null)
                foreach (var file in gameplay.Files)
                    await PublishAsync(directory, file.Key, file.Value, cancellationToken).ConfigureAwait(false);
            if (editedLoader is not null)
                await PublishAsync(directory, ExternalCardTools.LoaderFileName, editedLoader.Bytes, cancellationToken).ConfigureAwait(false);
            if (File.Exists(outputPath) && new FileInfo(outputPath).Length == profile.Length)
            {
                var cached = await ReadBoundedAsync(outputPath, profile.Length, cancellationToken).ConfigureAwait(false);
                if (SkipSplashPatch.MatchesHash(cached, profile.ModifiedHash)) return outputPath;
            }
            await PublishAsync(directory, definition.ExecutableName, modified, cancellationToken, verifyExisting: false).ConfigureAwait(false);
            // A final read checks the file selected for launch, rather than trusting only the write buffer.
            var result = await ReadBoundedAsync(outputPath, profile.Length, cancellationToken).ConfigureAwait(false);
            if (!SkipSplashPatch.MatchesHash(result, profile.ModifiedHash))
                throw new InvalidDataException("The private mod cache failed verification. No game was started.");
            return outputPath;
        }
        finally { CacheGate.Release(); }
    }

    /// <summary>
    /// Removes this game's private launch copies that were last used more than a month ago. Each mod selection
    /// and each set of opponent decks has its own copy, so without this the cache only ever grows.
    /// Only folders this preparer made are touched, and one that is in use or holds anything unexpected is left alone.
    /// </summary>
    internal static void PruneUnusedCopies(string gameCache, string current, TimeSpan? unusedFor = null)
    {
        try
        {
            var threshold = DateTime.UtcNow - (unusedFor ?? TimeSpan.FromDays(30));
            foreach (var bucket in new DirectoryInfo(gameCache).EnumerateDirectories().Take(1024))
            {
                if (bucket.FullName.Equals(current, PathComparison) || bucket.Name.Length != 64
                    || !bucket.Name.All(character => char.IsAsciiHexDigitLower(character))
                    || (bucket.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var marker = new FileInfo(Path.Combine(bucket.FullName, ".prepare.lock"));
                if (!marker.Exists || marker.LastWriteTimeUtc > threshold) continue;
                try
                {
                    if (bucket.EnumerateDirectories().Any()) continue;
                    var files = bucket.GetFiles();
                    if (files.Length > 256 || files.Any(file => (file.Attributes & FileAttributes.ReparsePoint) != 0)) continue;
                    // Another launcher preparing or using this copy holds its lock; then it stays.
                    using (new FileStream(marker.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        foreach (var file in files.Where(file => !file.Name.Equals(marker.Name, StringComparison.OrdinalIgnoreCase)))
                            file.Delete();
                    marker.Delete();
                    bucket.Delete();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Puts one file with exactly these bytes into a private cache directory, keeping an identical file as it is.</summary>
    private static async Task PublishAsync(string directory, string name, byte[] content, CancellationToken cancellationToken,
        bool verifyExisting = true)
    {
        var path = Path.Combine(directory, name);
        RefuseLinks(path);
        if (verifyExisting && await HasContentAsync(path, content, cancellationToken).ConfigureAwait(false)) return;
        var temporary = Path.Combine(directory, ".preparing-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            RefuseLinks(directory);
            RefuseLinks(path);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        if (verifyExisting && !await HasContentAsync(path, content, cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("The private mod cache failed verification. No game was started.");
    }

    private static async Task<bool> HasContentAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != content.Length) return false;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (stream.Length != content.Length) return false;
        var present = new byte[content.Length];
        await stream.ReadExactlyAsync(present, cancellationToken).ConfigureAwait(false);
        return present.AsSpan().SequenceEqual(content);
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, int length, CancellationToken cancellationToken)
    {
        if (length is < 256 or > 16 * 1024 * 1024) throw new InvalidDataException("Unsupported executable size.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (stream.Length != length) throw new InvalidDataException("The selected mods do not support this executable version. Untick the mods to launch normally.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (stream.Length != length) throw new InvalidDataException("The executable changed during verification.");
        return bytes;
    }

    private static void RefuseLinks(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked paths are not supported for mod launch copies. Select the real game and data folders.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
