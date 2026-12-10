using System.Security.Cryptography;
using System.Text.Json;

namespace PowerOfChaos.Launcher.Core.Collections;

public sealed record PlayerProfile(string Id, string Name)
{
    public bool IsBase => Id == PlayerProfiles.BaseId;
}

public sealed record PlayerProfileSelection(string ActiveId, IReadOnlyList<PlayerProfile> Profiles)
{
    public PlayerProfile Active => Profiles.Single(profile => profile.Id == ActiveId);
}

internal sealed record ModdedSaveSetup(string Folder, IReadOnlyList<string> Targets);

/// <summary>Owns launcher profiles and preserves the stock shared save during an alternate profile's session.</summary>
public sealed class PlayerProfiles
{
    public const int MaximumProfiles = 5;
    public const string BaseId = "player";
    // Keep the legacy directory and journal path so existing Modded Joey saves and playtime carry forward.
    internal const string ModdedId = "modded";
    public const int MaximumNameLength = 32;
    private const int MaximumMetadataBytes = 16384;
    // Eight registry candidates plus the working directory, with an inside/parent path and virtual copy each,
    // plus the registered common directory and its virtual copy.
    private const int MaximumModdedSetupTargets = 38;
    internal const string SessionNotKeptMessage =
        "The last session of this profile left no readable save. The profile keeps its earlier progress and the regular collection was restored. An unreadable save, if there was one, was kept in the profile’s folder.";
    private const string ModdedSaveReviewMessage =
        "The regular collection was restored. The last Modded Joey save needs review before it can be used again.";
    internal const string ModdedSetupIncomplete =
        "Modded Joey did not create a registered save. Reach the main menu and quit the game normally to finish setup.";
    private readonly string _dataDirectory;
    private readonly string _profileDirectory;
    private readonly string _journalDirectory;
    private readonly CardCollectionReader _collections;
    private readonly TemporaryCollectionService _shared;
    private readonly Func<GameInstallation, CancellationToken, NativeStarterCards> _readStarter;
    private string CatalogPath => Path.Combine(_profileDirectory, "profiles.json");
    private string JournalPath => Path.Combine(_journalDirectory, "session.json");
    private string ModdedFolderPath => Path.Combine(Folder(ModdedId), "installation.json");
    private string ModdedReviewPath => Path.Combine(Folder(ModdedId), "save-review.json");

    public PlayerProfiles(TemporaryCollectionService shared, string? dataDirectory = null, CardCollectionReader? collections = null)
        : this(shared, dataDirectory, collections, NativeStarterCards.Read) { }

    internal PlayerProfiles(TemporaryCollectionService shared, string? dataDirectory, CardCollectionReader? collections,
        Func<GameInstallation, CancellationToken, NativeStarterCards> readStarter)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory ?? LauncherPaths.DataDirectory);
        _profileDirectory = Path.Combine(_dataDirectory, "profiles");
        _journalDirectory = shared.PlayerProfileJournalDirectory;
        _shared = shared;
        _collections = collections ?? new CardCollectionReader();
        _readStarter = readStarter;
    }

    public PlayerProfileSelection Read()
    {
        var state = ReadMetadataIfPresent<PlayerProfileSelection>(CatalogPath);
        if (state is null) return new(BaseId, [new(BaseId, "Player")]);
        var entries = state.Profiles;
        if (entries is null || entries.Count is < 1 or > MaximumProfiles || entries.Any(p => p is null || !ValidId(p.Id) || p.Id == ModdedId
                || p.Name is not { Length: > 0 and <= MaximumNameLength } || p.Name != p.Name.Trim() || p.Name.Any(char.IsControl))
            || entries.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != entries.Count
            || entries.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count
            || !entries.Any(p => p.Id == state.ActiveId))
            throw new InvalidDataException("The profile list could not be read.");
        return state;
    }

    public void Create(string name)
    {
        using var gate = OpenForChange();
        var state = Read();
        if (state.Profiles.Count >= MaximumProfiles) throw new InvalidOperationException("You can have up to five profiles.");
        RequireTemporaryOff();
        var profile = new PlayerProfile(Guid.NewGuid().ToString("N"), ValidateName(name, state));
        WriteMetadata(CatalogPath, new PlayerProfileSelection(profile.Id, [.. state.Profiles, profile]));
    }

    /// <summary>
    /// Brings back the original profile after it was deleted. The games' shared save was never removed,
    /// so it shows the progress of that save again; its launcher playtime starts at zero.
    /// </summary>
    public void RestoreBase()
    {
        using var gate = OpenForChange();
        var state = Read();
        if (state.Profiles.Any(profile => profile.IsBase)) return;
        if (state.Profiles.Count >= MaximumProfiles) throw new InvalidOperationException("You can have up to five profiles.");
        RequireTemporaryOff();
        var name = "Player";
        for (var number = 2; state.Profiles.Any(profile => profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); number++)
            name = "Player " + number;
        WriteMetadata(CatalogPath, state with { Profiles = [new(BaseId, name), .. state.Profiles] });
    }

    public void Select(string id)
    {
        using var gate = OpenForChange();
        var state = Read();
        if (state.ActiveId == id) return;
        if (!state.Profiles.Any(p => p.Id == id)) throw new InvalidOperationException("This profile no longer exists.");
        RequireTemporaryOff();
        WriteMetadata(CatalogPath, state with { ActiveId = id });
    }

    public void Rename(string id, string name)
    {
        using var gate = OpenForChange();
        var state = Read();
        if (!state.Profiles.Any(p => p.Id == id)) throw new InvalidOperationException("This profile no longer exists.");
        var updated = ValidateName(name, state, id);
        WriteMetadata(CatalogPath, state with
        {
            Profiles = state.Profiles.Select(p => p.Id == id ? p with { Name = updated } : p).ToArray()
        });
    }

    public void Delete(string id)
    {
        using var gate = OpenForChange();
        var state = Read();
        if (!state.Profiles.Any(p => p.Id == id)) throw new InvalidOperationException("This profile no longer exists.");
        RequireTemporaryOff();
        var remaining = state.Profiles.Where(p => p.Id != id).ToArray();
        if (remaining.Length == 0) throw new InvalidOperationException("Keep at least one regular profile.");
        var paths = id switch
        {
            BaseId => new[] { PlaytimePath(id) },
            _ => new[] { SavePath(id), PlaytimePath(id) }
        };
        foreach (var path in paths) TemporaryCollectionService.RequireOrdinary(path, mayNotExist: true);
        var fallback = remaining.FirstOrDefault(p => p.IsBase) ?? remaining[0];
        WriteMetadata(CatalogPath, new PlayerProfileSelection(state.ActiveId == id ? fallback.Id : state.ActiveId, remaining));
        foreach (var path in paths)
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    public Task<CollectionSnapshot> ReadCollectionAsync(string profileId, IReadOnlyList<GameInstallation> games,
        string? manualSave, CancellationToken token = default)
    {
        var mounted = ReadJournal();
        if (profileId == BaseId)
            return _collections.ReadAsync(games, mounted is not null && (manualSave is null || PathsEqual(manualSave, mounted.Target))
                ? BackupPath(mounted) : manualSave, token);
        var path = SavePath(profileId);
        if (mounted is { Phase: "playing" } && mounted.ProfileSave == path) path = mounted.Target;
        return File.Exists(path) ? _collections.ReadAsync(games, path, token) : _collections.ReadUnplayedAsync(games, token);
    }

    public Task ResetCardsAsync(string profileId, GameInstallation game, IReadOnlyList<GameInstallation> games,
        string? manualSave = null, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        using var gate = OpenForChange();
        if (!Read().Profiles.Any(p => p.Id == profileId)) throw new InvalidOperationException("This profile no longer exists.");
        if (game.IsUnpacked) throw new InvalidOperationException("Card resets are unavailable for unpacked games.");
        RequireTemporaryOff();
        _shared.UnpackedSaves.RequirePackedSafe(games);
        var target = _collections.ResolveActiveSave(games);
        if (profileId == BaseId && !string.IsNullOrWhiteSpace(manualSave) && !PathsEqual(Path.GetFullPath(manualSave), target))
            throw new InvalidOperationException("Choose the games' active shared save in Collection before resetting cards.");
        var starter = _readStarter(game, cancellationToken);
        var save = profileId == BaseId ? target : SavePath(profileId);
        using var previous = File.Exists(save) ? TemporaryCollectionService.OpenTarget(save) : null;
        byte[] reset;
        if (previous is null)
        {
            using var legacy = TemporaryCollectionService.OpenTarget(target);
            reset = CollectionSave.CreateFresh(TemporaryCollectionService.ReadSave(legacy), starter);
        }
        else reset = CollectionSave.ResetCards(TemporaryCollectionService.ReadSave(previous), starter);
        cancellationToken.ThrowIfCancellationRequested();
        _shared.EnsureNoGame();
        EnsureParent(save);
        _shared.AtomicWrite(save, reset);
    }, cancellationToken);

    internal string PlaytimePath(string id) => id == BaseId
        ? Path.Combine(_dataDirectory, "playtime.json") : Path.Combine(Folder(id), "playtime.json");

    public void CheckModdedFolder(string folder)
    {
        if (ReadModded() is { } bound) RequireBoundModdedFolder(bound, folder);
    }

    public bool ModdedJoeySaveNeedsReview => File.Exists(ModdedReviewPath);

    public void CheckModdedSavePath(string path, IReadOnlyList<GameInstallation> games) =>
        _ = _collections.FindModdedSave(games, path);

    public void RetryModdedJoeySave(string folder)
    {
        using var gate = OpenForChange();
        RequireTemporaryOff();
        if (ReadMetadataIfPresent<ModdedSaveIssue>(ModdedReviewPath) is not { } issue) return;
        var bound = ReadModded() ?? throw new InvalidDataException("The Modded profile’s Joey folder could not be verified.");
        RequireBoundModdedFolder(bound, folder);
        if (!Guid.TryParseExact(issue.Generation, "N", out var generation))
            throw new InvalidDataException("The profile recovery data could not be verified.");
        var archive = Path.Combine(Folder(ModdedId), $"reviewed-{generation:N}.json");
        TemporaryCollectionService.RequireOrdinary(archive, mayNotExist: true);
        File.Move(ModdedReviewPath, archive);
    }

    private static void RequireBoundModdedFolder(ModdedInstallation bound, string folder)
    {
        if (!PathsEqual(bound.Folder, folder))
            throw new InvalidOperationException("Your Modded Joey save belongs to another Joey folder. Select that folder to keep using it.");
    }

    /// <summary>Returns the verified setup paths when Joey must initialize a save. Call under the shared game lease.</summary>
    internal ModdedSaveSetup? PrepareModdedJoey(GameInstallation game, IReadOnlyList<GameInstallation> games, string? selectedSave = null)
    {
        var folder = Path.GetDirectoryName(game.ExecutablePath)!;
        var bound = CheckModdedSaveBinding(folder);
        if (_collections.FindModdedSave(games, selectedSave) is { } nativeSave)
        {
            if (bound?.SetupTargets is { } pending) FinishModdedSetup(bound, nativeSave, pending);
            else if (bound is null) WriteMetadata(ModdedFolderPath, new ModdedInstallation(folder, "Modded", Active: false));
            return null;
        }
        if (File.Exists(SavePath(ModdedId)))
            throw new InvalidOperationException("Modded Joey's registered save is missing. Its existing launcher save was preserved.");
        var targets = _collections.ModdedSaveSetupTargets(game);
        if (bound?.SetupTargets is { } pendingTargets)
        {
            if (targets.Except(pendingTargets, StringComparer.OrdinalIgnoreCase).Any())
                throw new InvalidOperationException("Modded Joey's save location changed during first-run setup.");
            targets = pendingTargets;
        }
        if (targets.Count is < 1 or > MaximumModdedSetupTargets)
            throw new InvalidDataException("The Modded profile’s Joey folder could not be verified.");
        var binding = bound ?? new ModdedInstallation(folder, "Modded", Active: false);
        _ = EncodeMetadata(binding with { SetupTargets = targets });
        // Keep the save/playtime folder binding, but only persist setup targets after the process starts.
        if (bound is null) WriteMetadata(ModdedFolderPath, binding);
        return new(folder, targets);
    }

    internal void ConfirmModdedSetup(GameInstallation game, ModdedSaveSetup setup)
    {
        if (_collections.ModdedSaveSetupTargets(game).Except(setup.Targets, StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidOperationException("Modded Joey's save location changed during first-run setup.");
        _shared.EnsureNoGame();
    }

    internal void MarkModdedSetupStarted(ModdedSaveSetup setup)
    {
        var bound = ReadSetupBinding(setup);
        if (bound.SetupTargets is null)
        {
            WriteMetadata(ModdedFolderPath, bound with { SetupTargets = setup.Targets });
        }
    }

    internal string? CompleteModdedJoeySetup(ModdedSaveSetup setup, IReadOnlyList<GameInstallation> games)
    {
        var bound = ReadSetupBinding(setup);
        // The launcher observed this process exit. Resolve its save now, without leaving a marker
        // that could attribute a file created later by another game to this session.
        if (bound.SetupTargets is not null)
        {
            bound = bound with { SetupTargets = null };
            WriteMetadata(ModdedFolderPath, bound);
        }
        var nativeSave = _collections.FindModdedSave(games);
        if (nativeSave is null) return ModdedSetupIncomplete;
        FinishModdedSetup(bound, nativeSave, setup.Targets);
        return null;
    }

    private ModdedInstallation ReadSetupBinding(ModdedSaveSetup setup)
    {
        var bound = ReadModded() ?? throw new InvalidDataException("The Modded profile’s Joey folder could not be verified.");
        RequireBoundModdedFolder(bound, setup.Folder);
        return bound;
    }

    private void FinishModdedSetup(ModdedInstallation bound, string nativeSave, IReadOnlyList<string> targets)
    {
        if (!targets.Any(path => PathsEqual(path, nativeSave)))
            throw new InvalidOperationException("Modded Joey's save location changed during first-run setup.");
        _shared.EnsureNoGame();
        using var live = TemporaryCollectionService.OpenTarget(nativeSave);
        var save = SavePath(ModdedId);
        if (PathsEqual(nativeSave, save)) throw new InvalidDataException("The profile file and shared save must be separate.");
        var initial = TemporaryCollectionService.ReadSave(live);
        if (File.Exists(save))
        {
            // A restart after the private copy was committed can finish the metadata update without replacing it.
            using var previous = TemporaryCollectionService.OpenTarget(save);
            if (!CollectionSave.SameProfileIdentity(initial, TemporaryCollectionService.ReadSave(previous)))
                throw new InvalidDataException("The shared save identity changed after this profile was created.");
        }
        else
        {
            EnsureParent(save);
            _shared.AtomicWrite(save, initial, overwrite: false);
        }
        if (bound.SetupTargets is not null) WriteMetadata(ModdedFolderPath, bound with { SetupTargets = null });
    }

    private ModdedInstallation? CheckModdedSaveBinding(string folder)
    {
        RequireTemporaryOff();
        if (ReadMetadataIfPresent<ModdedSaveIssue>(ModdedReviewPath) is not null)
            throw new InvalidOperationException(ModdedSaveReviewMessage);
        if (ReadModded() is { } bound)
        {
            RequireBoundModdedFolder(bound, folder);
            return bound;
        }
        if (File.Exists(SavePath(ModdedId)) || File.Exists(PlaytimePath(ModdedId)))
            throw new InvalidDataException("The previous Modded save still exists without a verified Joey folder.");
        return null;
    }

    private ModdedInstallation? ReadModded()
    {
        var profile = ReadMetadataIfPresent<ModdedInstallation>(ModdedFolderPath);
        if (profile is not null && (profile.Folder is null || !Path.IsPathFullyQualified(profile.Folder)
            || profile.Name is not { Length: > 0 and <= MaximumNameLength } || profile.Name.Any(char.IsControl)
            || profile.SetupTargets is { } targets && (targets.Count is < 1 or > MaximumModdedSetupTargets || targets.Any(path =>
                string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)
                || !string.Equals(Path.GetFileName(path), "system.dat", StringComparison.OrdinalIgnoreCase)))))
            throw new InvalidDataException("The Modded profile’s Joey folder could not be verified.");
        return profile;
    }

    /// <summary>Call after acquiring the shared game lease, before invoking the runner.</summary>
    internal void Mount(string profileId, GameInstallation game, IReadOnlyList<GameInstallation> games, CancellationToken token,
        string? selectedModdedSave = null)
    {
        Recover(games);
        string? moddedTarget = null;
        if (profileId == ModdedId)
        {
            if (game.GameId != "joey") throw new InvalidOperationException("The Modded Joey save can only be used with Joey.");
            var folder = Path.GetDirectoryName(game.ExecutablePath)!;
            var bound = CheckModdedSaveBinding(folder);
            if (bound?.SetupTargets is not null) throw new InvalidOperationException(ModdedSetupIncomplete);
            moddedTarget = _collections.FindModdedSave(games, selectedModdedSave) ?? throw new InvalidOperationException(ModdedSetupIncomplete);
            if (bound is null) WriteMetadata(ModdedFolderPath, new ModdedInstallation(folder, "Modded", Active: false));
        }
        else if (!Read().Profiles.Any(p => p.Id == profileId)) throw new InvalidOperationException("This profile no longer exists.");
        if (profileId == BaseId) return;
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("Separate game profiles are currently supported on Windows.");
        RequireTemporaryOff();
        var target = moddedTarget ?? _collections.ResolveActiveSave(games);
        var save = SavePath(profileId);
        if (PathsEqual(target, save)) throw new InvalidDataException("The profile file and shared save must be separate.");
        using var live = TemporaryCollectionService.OpenTarget(target);
        var original = TemporaryCollectionService.ReadSave(live);
        byte[] selected;
        if (File.Exists(save))
        {
            using var privateSave = TemporaryCollectionService.OpenTarget(save);
            selected = TemporaryCollectionService.ReadSave(privateSave);
            if (!CollectionSave.SameProfileIdentity(original, selected))
                throw new InvalidDataException("The shared save identity changed after this profile was created.");
        }
        else if (moddedTarget is not null && selectedModdedSave is not null) selected = original;
        else selected = CollectionSave.CreateFresh(original, _readStarter(game, token));
        token.ThrowIfCancellationRequested();
        _shared.EnsureNoGame();
        var journal = new MountJournal(Guid.NewGuid().ToString("N"), "mounting", target, save, Hash(original), Hash(selected),
            UsesNativeModdedTarget: moddedTarget is not null);
        var backup = BackupPath(journal);
        EnsureParent(backup);
        _shared.AtomicWrite(backup, original);
        WriteMetadata(JournalPath, journal);
        _shared.AtomicWrite(target, selected);
        WriteMetadata(JournalPath, journal with { Phase = "playing" });
    }

    public void RecoverIfNeeded(IReadOnlyList<GameInstallation> games)
    {
        if (ReadJournal() is null) return;
        using var gate = _shared.OpenGate();
        if (Recover(games) is { } warning) throw new InvalidDataException(warning);
    }

    /// <summary>Call with the shared lease held, after an observed exit or on a failed preparation.</summary>
    internal string? Recover(IReadOnlyList<GameInstallation> games)
    {
        var journal = ReadJournal();
        if (journal is null) return null;
        _shared.EnsureNoGame();
        var modded = PathsEqual(journal.ProfileSave, SavePath(ModdedId));
        // An interrupted older launch must recover the exact target it selected under the previous rules.
        var targetVerified = modded && journal.UsesNativeModdedTarget ? _collections.IsModdedRecoveryTarget(games, journal.Target)
            : _collections.IsRecoveryTarget(games, journal.Target);
        if (!targetVerified)
            throw new InvalidOperationException("The active shared save changed while a profile was in use.");
        using var backup = TemporaryCollectionService.OpenTarget(BackupPath(journal));
        var original = TemporaryCollectionService.ReadSave(backup);
        if (Hash(original) != journal.OriginalHash) throw new InvalidDataException("The original save backup could not be verified.");
        using var live = OpenRecoveryTarget(journal.Target);
        if (live?.Length > 1024 * 1024) throw new InvalidDataException("The active profile save could not be preserved.");
        byte[]? current = null;
        if (live is not null)
        {
            current = new byte[(int)live.Length];
            live.ReadExactly(current);
        }
        if (journal.Phase == "mounting" && current is not null && Hash(current) != journal.InitialHash && Hash(current) != journal.OriginalHash)
            throw new InvalidDataException("The active profile save changed during recovery.");
        var sessionNotKept = false;
        if (journal.Phase == "playing")
        {
            var preserved = current is not null && PreserveProfile(journal, original, current);
            if (modded && !preserved) WriteMetadata(ModdedReviewPath, new ModdedSaveIssue(journal.Generation));
            // A regular profile falls back to its previous save; say so rather than lose the session without a word.
            sessionNotKept = !modded && !preserved;
            WriteMetadata(JournalPath, journal with { Phase = "restoring" });
        }
        _shared.EnsureNoGame();
        if (current is null || !current.AsSpan().SequenceEqual(original)) _shared.AtomicWrite(journal.Target, original);
        File.Delete(JournalPath);
        if (modded && ReadMetadataIfPresent<ModdedSaveIssue>(ModdedReviewPath) is not null) return ModdedSaveReviewMessage;
        return sessionNotKept ? SessionNotKeptMessage : null;
    }

    private static FileStream? OpenRecoveryTarget(string path)
    {
        try { return TemporaryCollectionService.OpenTarget(path); }
        catch (FileNotFoundException) { return null; }
    }

    private bool PreserveProfile(MountJournal journal, byte[] original, byte[] current)
    {
        var captured = journal.ProfileSave;
        try
        {
            if (!CollectionSave.SameProfileIdentity(original, current))
                throw new InvalidDataException("The profile's save identity changed.");
        }
        catch (InvalidDataException)
        {
            // Keep the last usable private save and preserve these bytes for recovery.
            captured = Path.Combine(Path.GetDirectoryName(captured)!, "unreadable-" + journal.Generation + ".dat");
        }
        EnsureParent(captured);
        _shared.AtomicWrite(captured, current);
        return captured == journal.ProfileSave;
    }

    private MountJournal? ReadJournal()
    {
        var journal = ReadMetadataIfPresent<MountJournal>(JournalPath);
        if (journal is null) return null;
        if (!Guid.TryParseExact(journal.Generation, "N", out _) || journal.Phase is not ("mounting" or "playing" or "restoring")
            || !ValidProfileSave(journal.ProfileSave) || !IsHash(journal.OriginalHash) || !IsHash(journal.InitialHash)
            || !PathsEqual(journal.Target, TemporaryCollectionService.ValidateTargetPath(journal.Target))
            || PathsEqual(journal.Target, journal.ProfileSave))
            throw new InvalidDataException("The profile recovery data could not be verified.");
        return journal;
    }

    private bool ValidProfileSave(string? path)
    {
        if (path is null || !Path.IsPathFullyQualified(path)) return false;
        var id = Path.GetFileName(Path.GetDirectoryName(path));
        return id is not null && id != BaseId && ValidId(id) && PathsEqual(path, SavePath(id));
    }

    private FileStream OpenForChange()
    {
        var gate = _shared.OpenGate();
        try
        {
            _shared.EnsureNoGame();
            if (ReadJournal() is not null) throw new InvalidOperationException("Finish profile recovery before changing profiles.");
            return gate;
        }
        catch { gate.Dispose(); throw; }
    }

    private void RequireTemporaryOff()
    {
        var state = _shared.ReadStateAsync().GetAwaiter().GetResult();
        if (state.Enabled || state.RecoveryRequired)
            throw new InvalidOperationException("Turn off Temporary all cards before changing profiles or resetting cards.");
    }

    private static T? ReadMetadataIfPresent<T>(string path) where T : class
    {
        try
        {
            TemporaryCollectionService.RequireOrdinary(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > MaximumMetadataBytes) throw new InvalidDataException("Invalid profile metadata.");
            return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("Invalid profile metadata.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException error) { throw new InvalidDataException("Invalid profile metadata.", error); }
    }

    private void WriteMetadata<T>(string path, T value)
    {
        var bytes = EncodeMetadata(value);
        EnsureParent(path);
        _shared.AtomicWrite(path, bytes);
    }

    private static byte[] EncodeMetadata<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > MaximumMetadataBytes) throw new InvalidDataException("Invalid profile metadata.");
        return bytes;
    }

    private static void EnsureParent(string path)
    {
        TemporaryCollectionService.RequireOrdinary(path, mayNotExist: true);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        TemporaryCollectionService.RequireOrdinary(path, mayNotExist: true);
    }

    private string Folder(string id) => ValidId(id)
        ? Path.Combine(_profileDirectory, id) : throw new ArgumentException("Invalid profile identifier.");
    private string SavePath(string id) => Path.Combine(Folder(id), "system.dat");
    private string BackupPath(MountJournal journal) => Path.Combine(_journalDirectory, journal.Generation, "system.dat");
    private static bool ValidId(string id) => id is BaseId or ModdedId || Guid.TryParseExact(id, "N", out _);
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool PathsEqual(string? first, string? second) => string.Equals(first, second,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static string ValidateName(string name, PlayerProfileSelection state, string? except = null)
    {
        var normalized = name.Trim();
        if (normalized.Length is 0 or > MaximumNameLength || normalized.Any(char.IsControl))
            throw new ArgumentException("Enter a profile name between 1 and 32 characters.");
        if (state.Profiles.Any(p => p.Id != except && p.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("A profile with that name already exists.");
        return normalized;
    }

    private sealed record MountJournal(string Generation, string Phase, string Target, string ProfileSave, string OriginalHash,
        string InitialHash, bool UsesNativeModdedTarget = false);
    private sealed record ModdedSaveIssue(string Generation);
    private sealed record ModdedInstallation(string Folder, string Name, bool Active, IReadOnlyList<string>? SetupTargets = null);
}
