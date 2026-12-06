using System.Security.Cryptography;
using System.Text.Json;
using PowerOfChaos.Launcher.Core.Storage;

namespace PowerOfChaos.Launcher.Core.Collections;

/// <summary>Records ownership of a save first created by an unpacked installation. Never writes game saves.</summary>
internal sealed class UnpackedSaveOwnership(TemporaryCollectionService shared, CardCollectionReader reader)
{
    private const string UnverifiedSave = "An existing shared save could belong to another edition. Use a separate Windows save location to play this unpacked game.";
    private const string OtherEdition = "The native save could belong to the unpacked edition. Use a separate Windows save location for this game.";
    private const string UnverifiedExit = "The unpacked game's save could not be verified. Its save files were left in place.";
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private string Marker => Path.Combine(shared.PlayerProfileJournalDirectory, "unpacked-save.json");

    internal sealed record Owner(string Layout, string? SavePath, string? Hash, bool Pending);
    internal sealed record Session(Owner? Previous, Owner Current);

    public Session Begin(GameInstallation game, IReadOnlyList<GameInstallation> games)
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("Unpacked games need Windows save validation.");
        var layout = GetLayoutIdentity(game);
        var saves = reader.ExistingNativeSavePaths(games);
        var previous = ResolveAbandonedMarker(saves);
        // A fresh launch must not be the one to decide whether someone else's existing save is compatible.
        if (previous is { } owner && owner.Layout != layout
            || (previous?.SavePath is { } path
                ? saves.Count != 1 || !Paths.Equals(saves[0], path) || HashSave(path) != previous.Hash
                : saves.Count != 0))
            throw new InvalidOperationException(UnverifiedSave);
        var current = (previous ?? new Owner(layout, null, null, true)) with { Pending = true };
        shared.EnsureNoGame();
        Write(current);
        return new(previous, current);
    }

    public void RequirePackedSafe(IReadOnlyList<GameInstallation> games)
    {
        if (Read() is null) return;
        var saves = reader.ExistingNativeSavePaths(games);
        if (ResolveAbandonedMarker(saves) is { } owner && (owner.Pending
            || !CardCollectionReader.SaveExists(owner.SavePath!)
            || saves.Contains(owner.SavePath!, Paths)
            || saves.Any(save => HashSave(save) == owner.Hash)))
            throw new InvalidOperationException(OtherEdition);
    }

    public void Recheck(Session session, GameInstallation game, IReadOnlyList<GameInstallation> games)
    {
        shared.EnsureNoGame();
        var saves = reader.ExistingNativeSavePaths(games);
        if (Read() != session.Current || GetLayoutIdentity(game) != session.Current.Layout
            || (session.Current.SavePath is { } path
                ? saves.Count != 1 || !Paths.Equals(saves[0], path) || HashSave(path) != session.Current.Hash
                : saves.Count != 0))
            throw new InvalidOperationException(UnverifiedSave);
    }

    public void Cancel(Session session)
    {
        if (Read() != session.Current) throw new InvalidDataException(UnverifiedExit);
        RestoreMarker(session.Previous);
    }

    public void Complete(Session session, IReadOnlyList<GameInstallation> games)
    {
        shared.EnsureNoGame();
        if (Read() != session.Current) throw new InvalidDataException(UnverifiedExit);
        var saves = reader.ExistingNativeSavePaths(games);
        if (saves.Count == 0 && session.Previous?.SavePath is null)
        {
            RestoreMarker(null);
            return;
        }
        if (saves.Count != 1 || (session.Previous?.SavePath is { } previous && !Paths.Equals(previous, saves[0])))
            throw new InvalidOperationException(UnverifiedExit);
        var save = saves[0];
        Write(session.Current with { SavePath = save, Hash = HashSave(save), Pending = false });
    }

    private static string GetLayoutIdentity(GameInstallation game)
    {
        var tables = GameArchive.Read(game.DataPath, [@"bin#\card_id.bin", @"bin#\card_pack.bin", @"bin#\card_prop.bin"],
            16 * 1024, default) ?? throw new InvalidDataException(UnverifiedSave);
        var directory = OperatingSystem.IsWindows() ? game.DataPath.ToUpperInvariant() : game.DataPath;
        var executables = GameCatalog.All.Select(title => Path.Combine(Path.GetDirectoryName(game.ExecutablePath)!, title.ExecutableName))
            .Where(File.Exists).Select(path => Path.GetFileName(path) + " " + HashFile(path, 16 * 1024 * 1024));
        return directory + "\n" + string.Join('\n',
            tables.Select(table => Convert.ToHexString(SHA256.HashData(table))).Concat(executables));
    }

    private static string HashSave(string path) => HashFile(path, 1024 * 1024);

    private static string HashFile(string path, int maximumBytes)
    {
        TemporaryCollectionService.RequireOrdinary(path);
        using var file = File.OpenRead(path);
        if (file.Length < 1 || file.Length > maximumBytes) throw new InvalidDataException(UnverifiedSave);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private Owner? Read()
    {
        TemporaryCollectionService.RequireOrdinary(Marker, mayNotExist: true);
        if (!File.Exists(Marker)) return null;
        using var file = File.OpenRead(Marker);
        if (file.Length > 65536) throw new InvalidDataException(UnverifiedExit);
        Owner? marker;
        try { marker = JsonSerializer.Deserialize<Owner>(file); }
        catch (JsonException error) { throw new InvalidDataException(UnverifiedExit, error); }
        if (marker is null || string.IsNullOrEmpty(marker.Layout) || (marker.SavePath is null
                ? !marker.Pending || marker.Hash is not null
                : !Path.IsPathFullyQualified(marker.SavePath)
                  || !string.Equals(Path.GetFileName(marker.SavePath), "system.dat", StringComparison.OrdinalIgnoreCase)
                  || marker.Hash is not { Length: 64 } || !marker.Hash.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException(UnverifiedExit);
        return marker;
    }

    private Owner? ResolveAbandonedMarker(IReadOnlyList<string> saves)
    {
        var owner = Read();
        if (owner is null) return null;
        var recordedFileExists = owner.SavePath is { } path && CardCollectionReader.SaveExists(path);
        // A session or an external move may have left the save at a different path.
        // Missing ownership is only safe to retire when all candidate paths are empty.
        if (saves.Count != 0 || recordedFileExists) return owner;
        RestoreMarker(null);
        return null;
    }

    private void Write(Owner value)
    {
        TemporaryCollectionService.RequireOrdinary(Marker, mayNotExist: true);
        Directory.CreateDirectory(shared.PlayerProfileJournalDirectory);
        shared.AtomicWrite(Marker, JsonSerializer.SerializeToUtf8Bytes(value));
    }

    private void RestoreMarker(Owner? value)
    {
        if (value is not null) Write(value);
        else
        {
            TemporaryCollectionService.RequireOrdinary(Marker);
            File.Delete(Marker);
        }
    }
}
