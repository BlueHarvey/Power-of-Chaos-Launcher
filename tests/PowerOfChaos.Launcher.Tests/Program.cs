using System.Text;
using PowerOfChaos.Launcher.Core;
using PowerOfChaos.Launcher.Core.Collections;
using PowerOfChaos.Launcher.Core.Discovery;
using PowerOfChaos.Launcher.Core.Launching;
using PowerOfChaos.Launcher.Core.Storage;

namespace PowerOfChaos.Launcher.Tests;

internal static class Program
{
    private static int passed;
    private static int skipped;

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--launch-path-probe"]) return 0; // Authored child only; never starts a game.
        if (args is ["--hold-display-lock", var lockPath])
        {
            using var ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Console.WriteLine("LOCKED");
            _ = await Console.In.ReadLineAsync();
            return 0;
        }
        using var fixtures = new FixtureScope();
        TestCollectionProfiles.Root = fixtures.Folder("session-profile-locks");
        try
        {
            await Run("new settings begin without game paths", async () =>
            {
                var settings = await new SettingsStore(fixtures.Folder("empty-settings")).LoadAsync();
                Equal(1, settings.SchemaVersion, "schema");
                Equal(0, settings.SearchRoots.Count, "search roots");
                Equal(0, settings.Installations.Count, "installations");
                Equal("wine", settings.WineExecutable, "default Wine command");
            });

            await Run("discovery keeps an unpacked Joey folder separate and reports it to the add dialog", async () =>
            {
                var root = fixtures.Folder("edited-joey-discovery");
                var edited = fixtures.GameAt(Path.Combine(root, "a-edited"), "joey");
                var original = fixtures.GameAt(Path.Combine(root, "b-original"), "joey");
                var cardTable = Path.Combine(edited.DiscoveryRoot, "data", "bin#");
                Directory.CreateDirectory(cardTable);
                Directory.CreateDirectory(Path.Combine(original.DiscoveryRoot, "data"));
                await File.WriteAllBytesAsync(Path.Combine(edited.DiscoveryRoot, "msacm32.dll"), [1]);
                await File.WriteAllBytesAsync(Path.Combine(cardTable, "card_id.bin"), [1]);
                var found = await new GameDiscovery().ScanAsync(root);
                Equal(original.ExecutablePath, found.Games.Single().ExecutablePath, "ordinary Joey discovery");
                Equal(edited.DiscoveryRoot, found.EditedJoeyFolders.Single(), "edited Joey found alongside regular games");
                var direct = await new GameDiscovery().ScanAsync(edited.DiscoveryRoot);
                Equal(0, direct.Games.Count, "edited path absent from the stock library");
                Equal(edited.DiscoveryRoot, direct.EditedJoeyFolders.Single(), "edited Joey found from its own folder");
            });

            await Run("settings survive store recreation with paths and preferences", async () =>
            {
                var directory = fixtures.Folder("persist-settings");
                var game = fixtures.Game("persistent-game", "kaiba");
                var expected = new LauncherSettings
                {
                    SearchRoots = [game.DiscoveryRoot],
                    Installations = [game],
                    MinimizeOnLaunch = false,
                    WineExecutable = "/opt/example runner/bin/wine"
                };
                await new SettingsStore(directory).SaveAsync(expected);
                var actual = await new SettingsStore(directory).LoadAsync();
                Equal(1, actual.SearchRoots.Count, "persisted root count");
                Equal(expected.SearchRoots[0], actual.SearchRoots[0], "persisted root");
                Equal(game, actual.Installations.Single(), "persisted installation");
                Equal(false, actual.MinimizeOnLaunch, "minimize preference");
                Equal(expected.WineExecutable, actual.WineExecutable, "Wine command with spaces");
                Require(!Directory.EnumerateFiles(directory, "*.tmp*").Any(), "Temporary settings file leaked.");
            });

            await Run("unpacked trilogy is discovered and uses its original working directory without altering its resources", async () =>
            {
                var root = fixtures.Folder("loose-trilogy");
                foreach (var game in GameCatalog.All)
                {
                    var fixture = fixtures.GameAt(root, game.Id);
                    File.Delete(fixture.DataPath);
                    File.Delete(fixture.VoicePath);
                    Directory.CreateDirectory(Path.Combine(root, "Data", game.Id[..1], "duel"));
                    Directory.CreateDirectory(Path.Combine(root, "Data", game.Id[..1], "title"));
                    foreach (var directory in new[] { "internal", "stream" })
                    {
                        var voice = Directory.CreateDirectory(Path.Combine(root, "Voice", game.Id, "english", directory));
                        await File.WriteAllBytesAsync(Path.Combine(voice.FullName, "sample.wav"), "RIFF\0\0\0\0WAVE"u8.ToArray());
                    }
                }
                var bin = Directory.CreateDirectory(Path.Combine(root, "Data", "bin#")).FullName;
                await File.WriteAllBytesAsync(Path.Combine(bin, "card_id.bin"), new byte[2351 * 2]);
                await File.WriteAllBytesAsync(Path.Combine(bin, "card_pack.bin"), new byte[2351 * 2]);
                await File.WriteAllBytesAsync(Path.Combine(bin, "card_prop.bin"), new byte[2351 * 4]);
                var result = await new GameDiscovery().ScanAsync(root, new DiscoveryOptions(MaxDepth: 0));
                Equal(3, result.Games.Count, "all titles in one folder");
                var store = new SettingsStore(fixtures.Folder("loose-settings"));
                await store.SaveAsync(new LauncherSettings { Installations = result.Games.ToList() });
                foreach (var game in (await store.LoadAsync()).Installations)
                {
                    Require(game.IsUnpacked, "unpacked layout was lost on reload");
                    Equal("en", game.VoiceLanguage, "voice language discovered per title");
                    var plan = LaunchPlan.Create(game, new LauncherSettings { SpeedyMode = true }, isWindows: true);
                    Equal(game.ExecutablePath, plan.FileName, "unpacked executable");
                    Equal(root, plan.WorkingDirectory, "unpacked working directory");
                    Equal("-speedy", plan.ArgumentList.Single(), "unpacked Speedy argument");
                }
                if (OperatingSystem.IsWindows())
                {
                    var native = Path.Combine(fixtures.Folder("unpacked-native-save"), "system.dat");
                    var currentPaths = new[] { native };
                    var service = new TemporaryCollectionService(fixtures.Folder("unpacked-save-owner"),
                        new CardCollectionReader(_ => currentPaths), () => false);
                    var game = result.Games[0];
                    var guard = service.UnpackedSaves;
                    await File.WriteAllBytesAsync(native, [1, 2, 3]);
                    ThrowsInvalidOperation(() => guard.Begin(game, result.Games));
                    Require((await File.ReadAllBytesAsync(native)).SequenceEqual(new byte[] { 1, 2, 3 }),
                        "Refusing existing progress changed the save.");
                    File.Delete(native);
                    var cancelled = guard.Begin(game, result.Games);
                    await File.WriteAllBytesAsync(native, [3, 2, 1]);
                    ThrowsInvalidOperation(() => guard.Recheck(cancelled, game, result.Games));
                    guard.Cancel(cancelled);
                    guard.RequirePackedSafe(result.Games);
                    File.Delete(native);
                    _ = guard.Begin(game, result.Games);
                    guard.RequirePackedSafe(result.Games); // An abandoned first attempt left no native save.
                    var firstSession = guard.Begin(game, result.Games);
                    await File.WriteAllBytesAsync(native, [4, 5, 6]);
                    ThrowsInvalidOperation(() => guard.RequirePackedSafe(result.Games));
                    guard.Complete(firstSession, result.Games);
                    var nextSession = guard.Begin(result.Games[1], result.Games);
                    guard.Recheck(nextSession, result.Games[1], result.Games);
                    await File.WriteAllBytesAsync(native, [7, 8, 9]);
                    guard.Complete(nextSession, result.Games);
                    ThrowsInvalidOperation(() => guard.RequirePackedSafe(result.Games));
                    await File.WriteAllBytesAsync(native, [9, 8, 7]);
                    ThrowsInvalidOperation(() => guard.Begin(game, result.Games));
                    Require((await File.ReadAllBytesAsync(native)).SequenceEqual(new byte[] { 9, 8, 7 }),
                        "Rejecting an external save change changed the save.");
                    await File.WriteAllBytesAsync(native, [7, 8, 9]);
                    var remapped = Path.Combine(fixtures.Folder("unpacked-remapped-save"), "system.dat");
                    File.Move(native, remapped);
                    currentPaths = [remapped];
                    ThrowsInvalidOperation(() => guard.RequirePackedSafe(result.Games));
                    File.Move(remapped, native);
                    currentPaths = [native];
                    _ = guard.Begin(game, result.Games);
                    File.Move(native, native + ".preserved");
                    currentPaths = [remapped];
                    await File.WriteAllBytesAsync(remapped, [8, 9, 10]);
                    ThrowsInvalidOperation(() => guard.RequirePackedSafe(result.Games));
                    File.Move(remapped, remapped + ".preserved");
                    guard.RequirePackedSafe(result.Games); // The user has preserved both uncertain files elsewhere.
                    await File.WriteAllBytesAsync(remapped, [10, 11, 12]);
                    guard.RequirePackedSafe(result.Games); // A fresh packed save is not blocked by the old marker.
                }
                File.Delete(Path.Combine(root, "Voice", "joey", "english", "stream", "sample.wav"));
                Equal(2, (await new GameDiscovery().ScanAsync(root)).Games.Count, "partial voice layout is not a complete game");
            });

            await Run("voice selection uses complete matching editions, retains ambiguous choices and falls back to the default", async () =>
            {
                var primary = fixtures.Game("voice-en", "joey") with { VoiceLanguage = "en" };
                var german = fixtures.Game("voice-de", "joey") with { VoiceLanguage = "de", VoiceLanguageIsExplicit = true };
                var secondGerman = fixtures.Game("voice-de-alt", "joey") with { VoiceLanguage = "de" };
                var otherTitle = fixtures.Game("voice-yugi-de", "yugi") with { VoiceLanguage = "de" };
                var store = new SettingsStore(fixtures.Folder("voices-settings"));
                var saved = new LauncherSettings { Installations = [primary, german, secondGerman, otherTitle] };
                await store.SaveAsync(saved);
                var sources = (await store.LoadAsync()).Installations;
                var matches = GameSources.ForLanguage(primary, sources, "de");
                Equal(2, matches.Count, "same-language choices stay available");
                Equal(german.ExecutablePath, matches[0].ExecutablePath, "matching edition path");
                var plan = LaunchPlan.Create(matches[0], new LauncherSettings(), isWindows: true);
                Equal(Path.GetDirectoryName(german.VoicePath), plan.WorkingDirectory, "selected edition supplies its own voices");
                Equal(primary, GameSources.ForLanguage(primary, sources, "ja").Single(), "missing language fallback");
                var rescanned = GameSources.Merge([], [german with { VoiceLanguage = "en", VoiceLanguageIsExplicit = false }], sources);
                Equal("de", rescanned.Single().VoiceLanguage, "rescan preserves manually labeled voices");
            });

            await Run("corrupt JSON is preserved and recovers to empty settings", async () =>
            {
                var directory = fixtures.Folder("corrupt-settings");
                var corrupt = "{ malformed launcher settings ]";
                await File.WriteAllTextAsync(Path.Combine(directory, "launcher-settings.json"), corrupt);
                var settings = await new SettingsStore(directory).LoadAsync();
                Equal(0, settings.Installations.Count, "recovered installations");
                Equal(0, settings.SearchRoots.Count, "recovered roots");
                var backups = Directory.EnumerateFiles(directory, "launcher-settings.corrupt-*.json").ToArray();
                Equal(1, backups.Length, "corrupt backup count");
                Equal(corrupt, await File.ReadAllTextAsync(backups[0]), "preserved malformed content");
            });

            await Run("null settings collections are sanitized", async () =>
            {
                var directory = fixtures.Folder("null-settings");
                await File.WriteAllTextAsync(Path.Combine(directory, "launcher-settings.json"),
                    "{\"SchemaVersion\":1,\"SearchRoots\":null,\"Installations\":null,\"WineExecutable\":null}");
                var settings = await new SettingsStore(directory).LoadAsync();
                Require(settings.SearchRoots is not null && settings.Installations is not null,
                    "Null collections escaped storage validation.");
                Require(!string.IsNullOrWhiteSpace(settings.WineExecutable), "Null Wine command escaped validation.");
            });

            await Run("unrelated and missing folders yield no game", async () =>
            {
                var directory = fixtures.Folder("unrelated");
                await File.WriteAllTextAsync(Path.Combine(directory, "notes.txt"), "Launcher-authored test note.");
                var discovery = new GameDiscovery();
                Equal(0, (await discovery.ScanAsync(directory)).Games.Count, "unrelated folder");
                var missing = await discovery.ScanAsync(Path.Combine(directory, "does-not-exist"));
                Equal(0, missing.Games.Count, "missing folder");
                Require(missing.Warnings.Count > 0, "Missing path needs a diagnostic.");
            });

            foreach (var id in new[] { "yugi", "kaiba", "joey" })
            {
                await Run($"recognizes {id} directly without executing its fixture", async () =>
                {
                    var game = fixtures.Game("direct-" + id, id);
                    var result = await new GameDiscovery().ScanAsync(game.DiscoveryRoot);
                    Equal(1, result.Games.Count, "direct game count");
                    Equal(id, result.Games[0].GameId, "direct game identity");
                    Equal(game.ExecutablePath, result.Games[0].ExecutablePath, "direct executable");
                });
            }

            await Run("one parent discovers all three games at depths two, three and six", async () =>
            {
                var root = fixtures.Folder("all-games");
                fixtures.GameAt(Nested(root, 2, "yugi"), "yugi");
                fixtures.GameAt(Nested(root, 3, "kaiba"), "kaiba");
                fixtures.GameAt(Nested(root, 6, "joey"), "joey");
                var result = await new GameDiscovery().ScanAsync(root);
                Equal(3, result.Games.Count, "nested game count");
                SetEqual(new[] { "yugi", "kaiba", "joey" }, result.Games.Select(g => g.GameId), "nested identities");
                Require(!result.LimitReached, "Small scan unexpectedly reached its budget.");
            });

            await Run("depth boundary includes six and excludes seven", async () =>
            {
                var root = fixtures.Folder("depth-boundary");
                fixtures.GameAt(Nested(root, 6, "within"), "yugi");
                fixtures.GameAt(Nested(root, 7, "beyond"), "kaiba");
                var result = await new GameDiscovery().ScanAsync(root, new DiscoveryOptions(MaxDepth: 6));
                SetEqual(new[] { "yugi" }, result.Games.Select(g => g.GameId), "depth-six boundary");
            });

            await Run("zero depth only examines the selected folder", async () =>
            {
                var root = fixtures.Folder("depth-zero");
                fixtures.GameAt(root, "yugi");
                fixtures.GameAt(Path.Combine(root, "child"), "joey");
                var result = await new GameDiscovery().ScanAsync(root, new DiscoveryOptions(MaxDepth: 0));
                SetEqual(new[] { "yugi" }, result.Games.Select(g => g.GameId), "zero-depth identities");
            });

            await Run("directory visit budget is enforced", async () =>
            {
                var root = fixtures.Folder("directory-budget");
                for (var i = 0; i < 8; i++) Directory.CreateDirectory(Path.Combine(root, "child-" + i));
                var result = await new GameDiscovery().ScanAsync(root, new DiscoveryOptions(MaxDirectories: 2));
                Require(result.LimitReached, "Scan did not report reaching the directory budget.");
                Require(result.DirectoriesVisited <= 2, "Scan exceeded its declared directory budget.");
            });

            await Run("cancellation stops discovery", async () =>
            {
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                await Throws<OperationCanceledException>(() => new GameDiscovery().ScanAsync(
                    fixtures.Folder("cancelled"), cancellationToken: cancellation.Token));
            });

            await Run("an executable path resolves its game directory", async () =>
            {
                var game = fixtures.Game("selected-exe", "joey");
                var result = await new GameDiscovery().ScanAsync(game.ExecutablePath);
                Equal(1, result.Games.Count, "selected executable result");
                Equal("joey", result.Games[0].GameId, "selected executable identity");
            });

            await Run("file names are matched case-insensitively", async () =>
            {
                var directory = fixtures.Folder("mixed-case");
                fixtures.WriteGameFiles(directory, "YUGI_PC.EXE", "DaTa.DaT", "vOiCe.DaT");
                var result = await new GameDiscovery().ScanAsync(directory);
                Equal("yugi", result.Games.Single().GameId, "mixed-case game");
                Require(File.Exists(result.Games[0].DataPath), "Discovered data path lost its actual file casing.");
            });

            await Run("multiple installations do not collapse by game title", async () =>
            {
                var root = fixtures.Folder("multiple-installations");
                fixtures.GameAt(Path.Combine(root, "first"), "yugi");
                fixtures.GameAt(Path.Combine(root, "second"), "yugi");
                var result = await new GameDiscovery().ScanAsync(root);
                Equal(2, result.Games.Count, "separate same-title installs");
                Equal(2, result.Games.Select(g => g.ExecutablePath).Distinct().Count(), "unique executable paths");
            });

            await Run("wrong filenames and renamed copy variants are not games", async () =>
            {
                var root = fixtures.Folder("wrong-names");
                fixtures.WriteGameFiles(root, "yugi_pc - Copy.exe");
                fixtures.WritePe(Path.Combine(root, "not-a-game.exe"));
                Equal(0, (await new GameDiscovery().ScanAsync(root)).Games.Count, "wrong executable names");
            });

            await Run("invalid PE files are rejected", async () =>
            {
                foreach (var kind in new[] { "plain-text", "truncated", "wrong-machine", "dll", "wrong-optional-magic", "missing-section-table" })
                {
                    var root = fixtures.Folder("invalid-pe-" + kind);
                    fixtures.WriteGameFiles(root, "yugi_pc.exe");
                    var exe = Path.Combine(root, "yugi_pc.exe");
                    switch (kind)
                    {
                        case "plain-text": await File.WriteAllTextAsync(exe, "Not an executable."); break;
                        case "truncated": await File.WriteAllBytesAsync(exe, new byte[32]); break;
                        case "wrong-machine": PatchUInt16(exe, 0x84, 0x8664); break;
                        case "dll": PatchUInt16(exe, 0x96, 0x2002); break;
                        case "wrong-optional-magic": PatchUInt16(exe, 0x98, 0x020B); break;
                        case "missing-section-table": using (var stream = new FileStream(exe, FileMode.Open, FileAccess.Write)) stream.SetLength(0x98 + 0xE0); break;
                    }
                    Equal(0, (await new GameDiscovery().ScanAsync(root)).Games.Count, "invalid PE: " + kind);
                }
            });

            await Run("missing or damaged companion archives are rejected", async () =>
            {
                foreach (var kind in new[] { "missing-data", "missing-voice", "bad-data-magic", "bad-voice-magic", "zero-entries", "truncated-directory", "excessive-count" })
                {
                    var root = fixtures.Folder("invalid-archive-" + kind);
                    fixtures.WriteGameFiles(root, "kaiba_pc.exe");
                    var data = Path.Combine(root, "data.dat");
                    var voice = Path.Combine(root, "Voice.dat");
                    switch (kind)
                    {
                        case "missing-data": File.Delete(data); break;
                        case "missing-voice": File.Delete(voice); break;
                        case "bad-data-magic": await File.WriteAllTextAsync(data, "Not a game archive."); break;
                        case "bad-voice-magic": await File.WriteAllTextAsync(voice, "Not a voice archive."); break;
                        case "zero-entries": PatchUInt32(data, 8, 0); break;
                        case "truncated-directory": using (var stream = new FileStream(data, FileMode.Open, FileAccess.Write)) stream.SetLength(12); break;
                        case "excessive-count": PatchUInt32(data, 8, 100001); break;
                    }
                    Equal(0, (await new GameDiscovery().ScanAsync(root)).Games.Count, "bad archive: " + kind);
                }
            });

            await Run("symbolic-link children cannot escape the chosen tree", async () =>
            {
                var root = fixtures.Folder("symlink-root");
                var outside = fixtures.Game("symlink-outside", "joey");
                var link = Path.Combine(root, "outside-link");
                try { Directory.CreateSymbolicLink(link, outside.DiscoveryRoot); }
                catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
                {
                    throw new SkipCheckException("Symbolic-link setup unavailable: " + exception.GetType().Name);
                }
                var result = await new GameDiscovery().ScanAsync(root);
                Equal(0, result.Games.Count, "outside symlink target");
                Require(result.SkippedDirectories > 0, "Skipped symlink should be reflected in the scan result.");
            });

            await Run("discovery does not modify files it examines", async () =>
            {
                var game = fixtures.Game("read-only-inspection", "yugi");
                var paths = new[] { game.ExecutablePath, game.DataPath, game.VoicePath };
                var before = paths.ToDictionary(p => p, File.ReadAllBytes);
                _ = await new GameDiscovery().ScanAsync(game.DiscoveryRoot);
                foreach (var path in paths) Require(before[path].SequenceEqual(await File.ReadAllBytesAsync(path)), "Inspection modified " + Path.GetFileName(path));
            });

            await SessionChecks.RunAll(fixtures.Root, Run);
            await SplashChecks.RunAll(fixtures.Root, Run);
            await LaunchPathChecks.RunAll(fixtures.Root, Run);
            await InteractionChecks.RunAll(fixtures.Root, Run);
            await AspectRatioChecks.RunAll(fixtures.Root, Run);
            await PortableDisplayCacheChecks.RunAll(fixtures.Root, Run);
            await HdCardChecks.RunAll(fixtures.Root, Run);
            await GameplayComponentChecks.RunAll(fixtures.Root, Run);
            await OpponentDeckChecks.RunAll(fixtures.Root, Run);
            await PortraitChecks.RunAll(fixtures.Root, Run);
            await PortraitThumbnailChecks.RunAll(fixtures.Root, Run);
            await CollectionChecks.RunAll(fixtures.Root, Run);
            await TemporaryUnlockCodecChecks.RunAll(fixtures.Root, Run);
            await TemporaryCollectionChecks.RunAll(fixtures.Root, Run);
            await TemporaryProfileIdentityChecks.RunAll(fixtures.Root, Run);
            await NativeCardArtworkChecks.RunAll(fixtures.Root, Run);
            await NativeCardNameChecks.RunAll(fixtures.Root, Run);
            await CardLanguagePreferenceChecks.RunAll(fixtures.Root, Run);
            await EditionAndDiagnosticsChecks.RunAll(fixtures.Root, Run);
            await LocalizationChecks.RunAll(fixtures.Root, Run);

            if (args.Contains("--installed-mods", StringComparer.Ordinal))
                await InteractionChecks.VerifyInstalledProfiles(Run);

            if (args.Contains("--installed", StringComparer.Ordinal))
            {
                await Run("read-only installed KONAMI discovery", async () =>
                {
                    var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "KONAMI");
                    Require(Directory.Exists(path), "Installed integration root not present: " + path);
                    var result = await new GameDiscovery().ScanAsync(path);
                    SetEqual(new[] { "yugi", "kaiba", "joey" }, result.Games.Select(g => g.GameId).Distinct(), "installed identities");
                    Equal(3, result.Games.Count, "installed game count");
                    await CollectionChecks.VerifyInstalled(fixtures.Root, result.Games);
                    await NativeCardArtworkChecks.VerifyInstalled(result.Games);
                    await NativeCardNameChecks.VerifyInstalled(result.Games);
                    foreach (var game in result.Games)
                    {
                        Require(File.Exists(game.ExecutablePath), "Installed result must point at existing file.");
                        var starter = NativeStarterCards.Read(game, default);
                        Equal(game.GameId == "joey" ? 43 : 41, starter.Deck.Values.Sum(card => card.Quantity),
                            game.GameId + " native starter deck size");
                    }
                    Console.WriteLine("Installed integration verified the native starter decks read-only. No game process was started.");
                });
            }

            Console.WriteLine($"PASS {passed} checks; {skipped} optional platform setup skips.");
            return 0;
        }
        catch (Exception exception)
        {
            fixtures.Preserve = true;
            Console.Error.WriteLine($"FAIL after {passed} checks: {exception}");
            Console.Error.WriteLine("Synthetic fixtures preserved at " + fixtures.Root);
            return 1;
        }
    }

    private static async Task Run(string name, Func<Task> action)
    {
        try { await action(); }
        catch (SkipCheckException exception)
        {
            skipped++;
            Console.WriteLine("SKIP " + name + ": " + exception.Message);
            return;
        }
        passed++;
        Console.WriteLine("PASS " + name);
    }

    internal sealed class SkipCheckException(string message) : Exception(message);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected {expected}, actual {actual}.");
    }

    private static void SetEqual(IEnumerable<string> expected, IEnumerable<string> actual, string message)
    {
        Require(new HashSet<string>(expected, StringComparer.Ordinal).SetEquals(actual), message);
    }

    private static async Task Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static void ThrowsInvalidOperation(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected the save guard to refuse this operation.");
    }

    private static string Nested(string root, int depth, string prefix)
    {
        var path = root;
        for (var i = 0; i < depth; i++) path = Path.Combine(path, prefix + "-" + i);
        return path;
    }

    private static void PatchUInt16(string path, long position, ushort value)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
        using var writer = new BinaryWriter(stream);
        stream.Position = position;
        writer.Write(value);
    }

    private static void PatchUInt32(string path, long position, uint value)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
        using var writer = new BinaryWriter(stream);
        stream.Position = position;
        writer.Write(value);
    }

    private sealed class FixtureScope : IDisposable
    {
        private readonly string fixtureBase;
        public string Root { get; }
        public bool Preserve { get; set; }

        public FixtureScope()
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PowerOfChaos.Launcher.Tests.csproj"))) directory = directory.Parent;
            if (directory is null) throw new InvalidOperationException("Cannot find tests project for ignored fixture storage.");
            fixtureBase = Path.GetFullPath(Environment.GetEnvironmentVariable("POC_LAUNCHER_TEST_ROOT")
                ?? Path.Combine(directory.FullName, ".local", "test-fixtures"));
            Root = Path.Combine(fixtureBase, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Folder(string name)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public GameInstallation Game(string name, string game) => GameAt(Folder(name), game);

        public GameInstallation GameAt(string folder, string game)
        {
            var executable = GameCatalog.Get(game).ExecutableName;
            WriteGameFiles(folder, executable);
            return new GameInstallation(game, Path.Combine(folder, executable), Path.Combine(folder, "data.dat"), Path.Combine(folder, "Voice.dat"), folder);
        }

        public void WriteGameFiles(string directory, string executable, string dataName = "data.dat", string voiceName = "Voice.dat")
        {
            Directory.CreateDirectory(directory);
            WritePe(Path.Combine(directory, executable));
            WriteArchive(Path.Combine(directory, dataName));
            WriteArchive(Path.Combine(directory, voiceName));
        }

        public void WritePe(string path)
        {
            // Synthetic inert structure only. No game code, executable section or original bytes.
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new BinaryWriter(stream);
            stream.SetLength(512);
            writer.Write((ushort)0x5A4D);
            stream.Position = 0x3C;
            writer.Write(0x80);
            stream.Position = 0x80;
            writer.Write(0x00004550);
            writer.Write((ushort)0x014C);
            writer.Write((ushort)1);
            stream.Position = 0x94;
            writer.Write((ushort)0x00E0);
            writer.Write((ushort)0x0002);
            writer.Write((ushort)0x010B);
        }

        private static void WriteArchive(string path)
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new BinaryWriter(stream);
            writer.Write(Encoding.ASCII.GetBytes("KCEJYUGI"));
            writer.Write(1u);
            stream.SetLength(12 + 268);
        }

        public void Dispose()
        {
            if (Preserve) return;
            var target = Path.GetFullPath(Root);
            var prefix = Path.GetFullPath(fixtureBase).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!target.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || !Guid.TryParseExact(Path.GetFileName(target), "N", out _))
                throw new InvalidOperationException("Refusing to remove an unverified fixture path.");
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        }
    }
}
