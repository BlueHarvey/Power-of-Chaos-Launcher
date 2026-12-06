using System.Diagnostics;
using PowerOfChaos.Launcher.Core.Discovery;

namespace PowerOfChaos.Launcher.Core.Launching;

public static class LaunchPlan
{
    public static ProcessStartInfo Create(GameInstallation installation, LauncherSettings settings, bool? isWindows = null)
        => CreatePrepared(installation, settings, installation.ExecutablePath, isWindows);

    internal static ProcessStartInfo CreatePrepared(GameInstallation installation, LauncherSettings settings,
        string preparedExecutablePath, bool? isWindows = null, IReadOnlyDictionary<string, string?>? inheritedEnvironment = null)
    {
        var definition = GameCatalog.All.FirstOrDefault(g => g.Id == installation.GameId)
            ?? throw new ArgumentException("Unknown game.", nameof(installation));
        var executable = Path.GetFullPath(installation.ExecutablePath);
        if (!string.Equals(Path.GetFileName(executable), definition.ExecutableName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The selected executable does not match this game.");
        if (!File.Exists(executable) || (installation.IsUnpacked
                ? !UnpackedGameFiles.TryRead(installation, default, out _)
                : !File.Exists(installation.DataPath) || !File.Exists(installation.VoicePath)))
            throw new FileNotFoundException("Game files are missing. Add or rescan the game path.");
        var preparedExecutable = Path.GetFullPath(preparedExecutablePath);
        var windows = isWindows ?? OperatingSystem.IsWindows();
        if (windows) ValidateWindowsPaths(preparedExecutable, Path.GetDirectoryName(executable)!);
        if (!File.Exists(preparedExecutable)
            || !string.Equals(Path.GetFileName(preparedExecutable), definition.ExecutableName, StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("The prepared game executable is missing or invalid.");
        var displayComponent = settings.RestoreOriginalAspectRatio || settings.HdCardArtwork || settings.PlayWindowed;
        if (installation.IsUnpacked && (displayComponent || !preparedExecutable.Equals(executable,
                windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new InvalidDataException("Unpacked games use their own executable and resources.");
        if (!displayComponent && HasDisplayProxy(Path.GetDirectoryName(preparedExecutable)!))
            throw new InvalidDataException("The selected launch directory contains display proxy DLLs. Choose the original installation, or enable Restore Original Aspect Ratio.");
        // A private launch copy may only have the gameplay component beside it when a mod asks for it.
        // The installation itself is the user's: a library of that name there is theirs and is left alone.
        var gameplayComponent = settings.NewCardRewards || settings.CustomOpponentDecks;
        if (!gameplayComponent && !preparedExecutable.Equals(executable, windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && Directory.EnumerateFiles(Path.GetDirectoryName(preparedExecutable)!)
                .Any(path => Path.GetFileName(path).Equals(GameplayComponents.Library.FileName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The private launch directory contains the gameplay component although no mod uses it. No game was started; tick New card rewards or clear the launcher's mod cache.");
        var result = new ProcessStartInfo
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false
        };
        if (inheritedEnvironment is not null)
        {
            result.Environment.Clear();
            foreach (var entry in inheritedEnvironment) result.Environment[entry.Key] = entry.Value;
        }
        if (displayComponent) ConfigureDisplayEnvironment(result, windows);
        if (gameplayComponent && !windows)
        {
            result.Environment.TryGetValue("WINEDLLOVERRIDES", out var inherited);
            result.Environment["WINEDLLOVERRIDES"] = WithGameplayOverride(inherited);
        }
        if (windows)
            result.FileName = preparedExecutable;
        else
        {
            if (string.IsNullOrWhiteSpace(settings.WineExecutable))
                throw new ArgumentException("Choose a Wine runner in preferences first.");
            result.FileName = settings.WineExecutable.Trim();
            result.ArgumentList.Add("start");
            result.ArgumentList.Add("/wait");
            result.ArgumentList.Add("/unix");
            result.ArgumentList.Add(preparedExecutable);
        }
        if (settings.SpeedyMode) result.ArgumentList.Add("-speedy");
        return result;
    }

    internal static bool HasDisplayProxy(string directory) => Directory.EnumerateFiles(directory)
        .Any(path => Path.GetFileName(path).Equals("ddraw.dll", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).Equals("winmm.dll", StringComparison.OrdinalIgnoreCase));

    internal static ProcessStartInfo CreateEditedJoey(GameInstallation installation, string executable, bool speedy)
    {
        var workingDirectory = Path.GetDirectoryName(installation.ExecutablePath)!;
        ValidateWindowsPaths(executable, workingDirectory);
        var preparedDirectory = Path.GetDirectoryName(executable)!;
        if (!string.Equals(executable, installation.ExecutablePath, StringComparison.OrdinalIgnoreCase)
            && (!File.Exists(Path.Combine(preparedDirectory, ExternalCardTools.LoaderFileName))
                || HasDisplayProxy(preparedDirectory)))
            throw new InvalidDataException("The private Modded Joey launch files are incomplete or contain an unexpected display component.");
        var result = new ProcessStartInfo { FileName = executable, WorkingDirectory = workingDirectory, UseShellExecute = false };
        if (speedy) result.ArgumentList.Add("-speedy");
        return result;
    }

    internal static void ValidateWindowsPaths(string executable, string workingDirectory)
    {
        // CreateProcess and legacy games do not share .NET's support for extended-length file paths.
        if (executable.Length >= 260 || workingDirectory.Length >= 260)
            throw new InvalidDataException("The game launch path is too long for Windows. Choose a shorter game folder or launcher data folder (POC_LAUNCHER_DATA_DIR), then try again.");
    }

    internal static void ConfigureDisplayEnvironment(ProcessStartInfo result, bool isWindows)
    {
        // Inherited config overrides can redirect writes; the configuration-tool flag skips wrapper hooks entirely.
        foreach (var key in result.Environment.Keys.Where(key => key.Equals("CNC_DDRAW_CONFIG_FILE", StringComparison.OrdinalIgnoreCase)
            || key.Equals("CNC_DDRAW_CONFIG_INIT", StringComparison.OrdinalIgnoreCase)).ToArray())
            result.Environment.Remove(key);
        if (!isWindows)
        {
            result.Environment.TryGetValue("WINEDLLOVERRIDES", out var inherited);
            result.Environment["WINEDLLOVERRIDES"] = WithNativeDisplayOverrides(inherited);
        }
    }

    internal static string WithNativeDisplayOverrides(string? inherited)
    {
        // Wine syntax: module[,module...]=native|builtin entries separated by semicolons.
        // Keep other modules in combined entries and replace our two modules with strict native loading.
        var retained = new List<string>();
        foreach (var entry in (inherited ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var equal = entry.IndexOf('=');
            if (equal < 0) { retained.Add(entry); continue; }
            var modules = entry[..equal].Split(',').Where(module => !IsDisplayModule(module)).ToArray();
            if (modules.Length > 0) retained.Add(string.Join(',', modules) + entry[equal..]);
        }
        // Wine tests *basename before basename for an absolute LoadLibrary path (as used by the bootstrap).
        retained.Add("winmm,ddraw,*winmm,*ddraw=n");
        return string.Join(';', retained);
    }

    internal static string WithGameplayOverride(string? inherited)
    {
        // The component beside the executable is a native library; the real one it forwards to is Wine's built-in,
        // which it loads by full path. "native, then builtin" serves both.
        var retained = new List<string>();
        foreach (var entry in (inherited ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var equal = entry.IndexOf('=');
            if (equal < 0) { retained.Add(entry); continue; }
            var modules = entry[..equal].Split(',').Where(module => ModuleName(module) != "msacm32").ToArray();
            if (modules.Length > 0) retained.Add(string.Join(',', modules) + entry[equal..]);
        }
        retained.Add("msacm32=n,b");
        return string.Join(';', retained);
    }

    private static bool IsDisplayModule(string module) => ModuleName(module) is "winmm" or "ddraw";

    private static string ModuleName(string module)
    {
        var name = module.Trim();
        var separator = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
        if (separator >= 0) name = name[(separator + 1)..];
        if (name.StartsWith('*')) name = name[1..];
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.ToLowerInvariant();
    }
}
