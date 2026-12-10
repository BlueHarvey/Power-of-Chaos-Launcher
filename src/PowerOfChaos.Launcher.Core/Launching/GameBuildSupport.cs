namespace PowerOfChaos.Launcher.Core.Launching;

public enum GameBuildStatus
{
    /// <summary>The executable is one of the exact revisions the launcher's mods were made for.</summary>
    Supported,
    /// <summary>Another revision or language edition: it launches as installed, and mods that prepare the game refuse it.</summary>
    Unsupported,
    /// <summary>Loose Data and Voice folders: the game uses its own files and the launcher adds none.</summary>
    Unpacked,
    /// <summary>The executable could not be read just now, so nothing is claimed either way.</summary>
    Unknown
}

/// <summary>Tells before Play whether the launcher's mods apply to an installation. Reads the executable only.</summary>
public static class GameBuildSupport
{
    public static Task<GameBuildStatus> CheckAsync(GameInstallation installation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installation);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => Check(installation, GameModProfiles.Profiles, cancellationToken), cancellationToken);
    }

    internal static GameBuildStatus Check(GameInstallation installation, IReadOnlyList<SplashProfile> profiles,
        CancellationToken cancellationToken)
    {
        if (installation.IsUnpacked) return GameBuildStatus.Unpacked;
        var profile = profiles.FirstOrDefault(item => item.GameId == installation.GameId);
        if (profile is null) return GameBuildStatus.Unsupported;
        try
        {
            using var input = new FileStream(installation.ExecutablePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            // Every supported revision has one exact length; anything else is another build without hashing it.
            if (input.Length != profile.Length) return GameBuildStatus.Unsupported;
            var executable = new byte[profile.Length];
            input.ReadExactly(executable);
            cancellationToken.ThrowIfCancellationRequested();
            return SkipSplashPatch.MatchesHash(executable, profile.OriginalHash)
                ? GameBuildStatus.Supported : GameBuildStatus.Unsupported;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return GameBuildStatus.Unknown;
        }
    }
}
