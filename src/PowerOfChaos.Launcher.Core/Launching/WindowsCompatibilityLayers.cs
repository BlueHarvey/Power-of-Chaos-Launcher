using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PowerOfChaos.Launcher.Core.Launching;

/// <summary>
/// Carries the Windows compatibility settings of an installed game over to the launcher's private launch copy.
/// Windows keeps those settings by executable path, so a copy in the launcher's cache would start without them.
/// </summary>
internal static class WindowsCompatibilityLayers
{
    internal const string Variable = "__COMPAT_LAYER";
    private const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";

    /// <summary>The layers Windows stores for this executable, or null. Reads the registry only.</summary>
    [SupportedOSPlatform("windows")]
    internal static string? Read(string installedExecutable)
    {
        try
        {
            return Normalize(ReadValue(RegistryHive.CurrentUser, installedExecutable)
                ?? ReadValue(RegistryHive.LocalMachine, installedExecutable));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps plain layer names such as WINXPSP3 or 256COLOR. The stored marker characters are dropped, and so is
    /// "run as administrator": the launcher starts the copy with its own rights, as it always has.
    /// </summary>
    internal static string? Normalize(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored) || stored.Length > 512) return null;
        var layers = stored.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(layer => layer.Length is > 1 and <= 64 && layer.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')
                && !layer.Equals("RUNASADMIN", StringComparison.OrdinalIgnoreCase)
                && !layer.Equals("RUNASHIGHEST", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return layers.Length == 0 ? null : string.Join(' ', layers);
    }

    /// <summary>
    /// Adds the installed game's layers to a launch of another copy of it. Layers the launcher itself inherited
    /// stay in front; Windows 11 commonly passes one of its own down to every program a user starts.
    /// </summary>
    internal static void Apply(ProcessStartInfo plan, string installedExecutable, Func<string, string?> read)
    {
        if (string.Equals(Path.GetFullPath(plan.FileName), Path.GetFullPath(installedExecutable), StringComparison.OrdinalIgnoreCase)) return;
        if (read(installedExecutable) is not { Length: > 0 } layers) return;
        plan.Environment.TryGetValue(Variable, out var inherited);
        var present = (inherited ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var added = layers.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(layer => !present.Contains(layer, StringComparer.OrdinalIgnoreCase));
        plan.Environment[Variable] = string.Join(' ', present.Concat(added));
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadValue(RegistryHive hive, string executable)
    {
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(LayersKey, writable: false);
        return key?.GetValue(Path.GetFullPath(executable), null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }
}
