using System.Globalization;
using System.Text;

namespace PowerOfChaos.Launcher.Core.Storage;

/// <summary>
/// A small local diagnostic log for bug reports: launcher messages and unexpected errors.
/// It stays in the launcher data folder, is never sent anywhere, and holds no game data or saves.
/// </summary>
public static class LauncherLog
{
    public const string FileName = "launcher.log";
    private const string PreviousFileName = "launcher.previous.log";
    private const long MaximumBytes = 512 * 1024;
    private const int MaximumEntryCharacters = 16 * 1024;
    private static readonly object Gate = new();

    public static string FilePath => Path.Combine(LauncherPaths.DataDirectory, FileName);

    public static void Write(string category, string message) => WriteTo(LauncherPaths.DataDirectory, category, message);

    public static void Write(string category, Exception exception) =>
        WriteTo(LauncherPaths.DataDirectory, category, exception?.ToString() ?? "Unknown error.");

    /// <summary>Logging never fails the caller: a log that cannot be written is skipped.</summary>
    internal static void WriteTo(string directory, string category, string message)
    {
        try
        {
            if (string.IsNullOrEmpty(message)) return;
            if (message.Length > MaximumEntryCharacters) message = message[..MaximumEntryCharacters] + " …";
            var line = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                + " [" + category + "] " + message.ReplaceLineEndings("\n    ") + "\n";
            lock (Gate)
            {
                Directory.CreateDirectory(directory);
                var file = Path.Combine(directory, FileName);
                var existing = new FileInfo(file);
                if ((existing.Attributes & FileAttributes.ReparsePoint) != 0 && existing.Exists) return;
                // One previous file is kept, so the log never grows past about twice the limit.
                if (existing.Exists && existing.Length > MaximumBytes)
                    File.Move(file, Path.Combine(directory, PreviousFileName), overwrite: true);
                using var output = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read);
                output.Write(Encoding.UTF8.GetBytes(line));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Security.SecurityException or ArgumentException)
        {
            // Diagnostics are optional. The launcher keeps working without them.
        }
    }
}
