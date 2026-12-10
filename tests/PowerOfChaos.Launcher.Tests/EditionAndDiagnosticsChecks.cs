using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32;
using PowerOfChaos.Launcher.Core;
using PowerOfChaos.Launcher.Core.Collections;
using PowerOfChaos.Launcher.Core.Discovery;
using PowerOfChaos.Launcher.Core.Launching;
using PowerOfChaos.Launcher.Core.Localization;
using PowerOfChaos.Launcher.Core.Storage;
using PowerOfChaos.Launcher.TestFixtures;

namespace PowerOfChaos.Launcher.Tests;

/// <summary>Language editions, build support, launch-copy housekeeping and diagnostics. Synthetic files only.</summary>
internal static class EditionAndDiagnosticsChecks
{
    public static async Task RunAll(string root, Func<string, Func<Task>, Task> run)
    {
        await run("packed voice archives name their language; mixed, foreign and unknown ones stay unlabelled", async () =>
        {
            var folder = Path.Combine(root, "voice-detect");
            var german = Edition(Path.Combine(folder, "german"), "joey", @"joey\german");
            Require(VoiceLanguageProbe.ReadPacked(german.VoicePath, "joey") == "de", "A German voice archive was not recognized.");
            Require(VoiceLanguageProbe.ReadPacked(german.VoicePath, "kaiba") is null, "Another game's voices labelled this game.");
            var mixed = Edition(Path.Combine(folder, "mixed"), "joey", @"joey\german", @"joey\english");
            var unknown = Edition(Path.Combine(folder, "unknown"), "joey", @"joey\klingon");
            Require(VoiceLanguageProbe.ReadPacked(mixed.VoicePath, "joey") is null
                && VoiceLanguageProbe.ReadPacked(unknown.VoicePath, "joey") is null
                && VoiceLanguageProbe.ReadPacked(german.DataPath, "joey") is null
                && VoiceLanguageProbe.ReadPacked(Path.Combine(folder, "absent.dat"), "joey") is null,
                "An ambiguous, unknown, unrelated or missing archive received a voice language.");

            var found = (await new GameDiscovery().ScanAsync(Path.Combine(folder, "german"))).Games.Single();
            Require(found is { VoiceLanguage: "de", VoiceLanguageIsExplicit: false }, "Discovery did not detect the packed voice language.");
            var english = Edition(Path.Combine(folder, "english"), "joey", @"joey\english");
            // An installation saved by an earlier launcher has no label; it is read without being changed on disk.
            var labelled = VoiceLanguageProbe.WithDetectedVoice(english);
            Require(english.VoiceLanguage is null && labelled.VoiceLanguage == "en" && !labelled.VoiceLanguageIsExplicit,
                "An unlabelled installation was not detected lazily.");
            var chosen = english with { VoiceLanguage = "fr", VoiceLanguageIsExplicit = true };
            Require(VoiceLanguageProbe.WithDetectedVoice(chosen) == chosen, "Detection replaced the language the user chose.");
            var sources = GameSources.ForLanguage(found, [found, labelled], "en");
            Require(sources.Single().ExecutablePath == english.ExecutablePath, "Play did not select the edition with matching voices.");
            Require(GameSources.ForLanguage(found, [found, labelled], "ja").Single() == found, "A missing language did not fall back to the default edition.");
        });

        await run("the games' own language option is passed only for a language the installation carries", async () =>
        {
            var folder = Path.Combine(root, "language-option");
            var tables = new List<(string Name, byte[] Data)>();
            foreach (var code in new[] { "eng", "ger" })
                foreach (var table in new[] { "card_name", "card_desc", "dlg_text" })
                    tables.Add((@"bin#\" + table + code + ".bin", [1]));
            tables.Add((@"bin#\card_namefra.bin", [1]));
            var game = Edition(Path.Combine(folder, "packed"), "kaiba", @"kaiba\german");
            File.Delete(game.DataPath);
            CollectionFixtures.WriteArchive(game.DataPath, tables);
            Require(GameLanguageOption.For(game, "en") == "-Leng" && GameLanguageOption.For(game, " DE ") == "-Lger",
                "A language whose text tables are present did not get the game's own option.");
            foreach (var absent in new string?[] { "fr", "ja", "klingon", "", null })
                Require(GameLanguageOption.For(game, absent) is null, "An incomplete, missing or unknown language got an option: " + absent);
            Require(GameLanguageOption.For(game with { DataPath = game.VoicePath }, "en") is null
                && GameLanguageOption.For(game with { DataPath = Path.Combine(folder, "absent.dat") }, "en") is null,
                "Another or missing archive produced a language option.");

            var loose = Path.Combine(folder, "unpacked", "data", "bin#");
            Directory.CreateDirectory(loose);
            foreach (var table in new[] { "card_name", "card_desc", "dlg_text" }) File.WriteAllBytes(Path.Combine(loose, table + "spa.bin"), [1]);
            File.WriteAllBytes(Path.Combine(loose, "card_nameita.bin"), [1]);
            var unpacked = game with { IsUnpacked = true, DataPath = Path.Combine(folder, "unpacked", "data") };
            Require(GameLanguageOption.For(unpacked, "es") == "-Lspa" && GameLanguageOption.For(unpacked, "it") is null,
                "Loose language tables were not recognized as the archive ones are.");

            async Task<(string Options, string? Reported)> StartedWith(LauncherSettings settings)
            {
                var runner = new CapturingRunner();
                await using var service = new GameSessionService(Path.Combine(folder, "data-" + Guid.NewGuid().ToString("N")), runner,
                    temporaryCollections: TestCollectionProfiles.Create());
                var result = await service.LaunchAsync(game, settings);
                Require(result.Success, "The fake launch failed: " + result.Error);
                return (string.Join(' ', runner.Plan!.ArgumentList.Where(argument => argument.StartsWith('-'))), result.Options);
            }
            Require(await StartedWith(new LauncherSettings { CardLanguage = "en", SpeedyMode = true }) == ("-speedy -Leng", "-speedy -Leng"),
                "The launcher language did not reach the game beside its other options.");
            Require(await StartedWith(new LauncherSettings { CardLanguage = "en", GameLanguage = "de" }) == ("-Lger", "-Lger"),
                "A fixed game language did not take precedence over the launcher language.");
            Require(await StartedWith(new LauncherSettings { CardLanguage = "fr" }) == ("", ""),
                "A language the installation lacks changed how the game starts.");
        });

        await run("the game language is saved and validated, and follows the launcher language when unset", async () =>
        {
            var directory = Path.Combine(root, "game-language");
            var store = new SettingsStore(directory);
            Require(new LauncherSettings { CardLanguage = "de" }.PreferredGameLanguage == "de", "An unset game language did not follow the launcher.");
            await store.SaveAsync(new LauncherSettings { CardLanguage = "de", GameLanguage = " JA " });
            var saved = await File.ReadAllTextAsync(Path.Combine(directory, "launcher-settings.json"));
            Require(!saved.Contains("PreferredGameLanguage", StringComparison.Ordinal), "A derived value was written to the settings.");
            var loaded = await new SettingsStore(directory).LoadAsync();
            Require(loaded is { CardLanguage: "de", GameLanguage: "ja", PreferredGameLanguage: "ja" }, "The game language was not kept.");
            foreach (var invalid in new string?[] { null, "", "klingon", "../ja" })
            {
                await store.SaveAsync(new LauncherSettings { CardLanguage = "it", GameLanguage = invalid });
                loaded = await store.LoadAsync();
                Require(loaded.GameLanguage is null && loaded.PreferredGameLanguage == "it", "An invalid game language was kept.");
            }
        });

        await run("a launcher run as administrator ignores the per-user registry copy the game cannot see", () =>
        {
            if (!OperatingSystem.IsWindows()) throw new Program.SkipCheckException("Windows registry fixture requires Windows.");
            const string machine = @"SOFTWARE\KONAMI\Yu-Gi-Oh! Power Of Chaos\system";
            const string virtualKey = @"SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\WOW6432Node\KONAMI\Yu-Gi-Oh! Power Of Chaos\system";
            var perUser = Path.Combine(root, "registry", "per-user");
            var machineWide = Path.Combine(root, "registry", "machine");
            var values = new Dictionary<(RegistryHive, RegistryView, string), object>
            {
                [(RegistryHive.LocalMachine, RegistryView.Registry32, machine)] = machineWide,
                [(RegistryHive.CurrentUser, RegistryView.Registry64, virtualKey)] = perUser
            };
            object? ReadValue(RegistryHive hive, RegistryView view, string key)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                return values.GetValueOrDefault((hive, view, key));
            }
            var ordinary = CardCollectionReader.ReadCommonDirectories(ReadValue, is64BitOperatingSystem: true);
            var elevated = CardCollectionReader.ReadCommonDirectories(ReadValue, is64BitOperatingSystem: true, virtualized: false);
            Require(ordinary.SequenceEqual([perUser]), "A game without administrator rights must see its per-user save folder.");
            Require(elevated.SequenceEqual([machineWide]), "An elevated game was given the per-user save folder it never reads.");
            return Task.CompletedTask;
        });

        await run("Windows compatibility settings of the installed game reach only its private launch copy", () =>
        {
            Require(WindowsCompatibilityLayers.Normalize("~ WINXPSP3 RUNASADMIN 256COLOR") == "WINXPSP3 256COLOR"
                && WindowsCompatibilityLayers.Normalize("$ ~ HIGHDPIAWARE highdpiaware") == "HIGHDPIAWARE"
                && WindowsCompatibilityLayers.Normalize("~ RUNASADMIN") is null
                && WindowsCompatibilityLayers.Normalize("WINXPSP3 bad;name \"quoted\"") == "WINXPSP3"
                && WindowsCompatibilityLayers.Normalize(null) is null && WindowsCompatibilityLayers.Normalize("  ") is null
                && WindowsCompatibilityLayers.Normalize(new string('A', 600)) is null,
                "Stored compatibility settings were not reduced to plain, non-elevating layer names.");
            var installed = Path.Combine(root, "compat", "game", "joey_pc.exe");
            var copy = Path.Combine(root, "compat", "cache", "joey_pc.exe");
            var asked = new List<string>();
            string? Read(string executable) { asked.Add(executable); return "WINXPSP3"; }
            var privateLaunch = new ProcessStartInfo { FileName = copy, UseShellExecute = false };
            // The process running these checks may itself carry a compatibility setting; start from none.
            privateLaunch.Environment.Remove(WindowsCompatibilityLayers.Variable);
            WindowsCompatibilityLayers.Apply(privateLaunch, installed, Read);
            Require(privateLaunch.Environment[WindowsCompatibilityLayers.Variable] == "WINXPSP3" && asked.SequenceEqual([installed]),
                "The private copy did not receive the installed game's settings.");
            var direct = new ProcessStartInfo { FileName = installed, UseShellExecute = false };
            direct.Environment.Remove(WindowsCompatibilityLayers.Variable);
            WindowsCompatibilityLayers.Apply(direct, installed, Read);
            Require(!direct.Environment.ContainsKey(WindowsCompatibilityLayers.Variable), "Windows applies an installed game's own settings itself.");
            var inherited = new ProcessStartInfo { FileName = copy, UseShellExecute = false };
            inherited.Environment[WindowsCompatibilityLayers.Variable] = "DetectorsAppHealth winxpsp3";
            WindowsCompatibilityLayers.Apply(inherited, installed, _ => "WINXPSP3 256COLOR");
            Require(inherited.Environment[WindowsCompatibilityLayers.Variable] == "DetectorsAppHealth winxpsp3 256COLOR",
                "An inherited setting was replaced or a layer was repeated.");
            WindowsCompatibilityLayers.Apply(inherited, installed, _ => null);
            Require(inherited.Environment[WindowsCompatibilityLayers.Variable] == "DetectorsAppHealth winxpsp3 256COLOR",
                "A game without stored settings changed the launch.");
            return Task.CompletedTask;
        });

        await run("only a launch copy without a display component inherits the installed game's compatibility settings", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new Program.SkipCheckException("Compatibility settings exist on Windows only.");
            var folder = Path.Combine(root, "compat-session");
            var game = await SplashChecks.Installation(folder, "yugi", SplashChecks.SyntheticImage());
            var copy = Path.Combine(folder, "copy", "yugi_pc.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(game.ExecutablePath, copy);
            async Task<string> LayersFor(LauncherSettings settings, string data)
            {
                var runner = new CapturingRunner();
                await using var service = new GameSessionService(Path.Combine(folder, data), runner, preparer: new FixedPreparer(copy),
                    temporaryCollections: TestCollectionProfiles.Create()) { ReadCompatibilityLayers = _ => "WINXPSP3" };
                var result = await service.LaunchAsync(game, settings);
                Require(result.Success && runner.Plan?.FileName == copy, "The fake launch did not use the private copy: " + result.Error);
                return runner.Plan!.Environment.TryGetValue(WindowsCompatibilityLayers.Variable, out var layers) ? layers ?? "" : "";
            }
            Require((await LayersFor(new LauncherSettings { SkipSplashScreens = true }, "plain")).Split(' ').Contains("WINXPSP3"),
                "A plain private copy lost the installed game's compatibility settings.");
            foreach (var display in new[]
            {
                new LauncherSettings { SkipSplashScreens = true, PlayWindowed = true },
                new LauncherSettings { RestoreOriginalAspectRatio = true },
                new LauncherSettings { HdCardArtwork = true, HdCardImageDirectory = folder }
            })
                Require(!(await LayersFor(display, "display-" + Guid.NewGuid().ToString("N"))).Split(' ').Contains("WINXPSP3"),
                    "A display component received compatibility settings meant for the game's own display code.");
        });

        await run("build support is known before Play for supported, other, unpacked and unreadable installations", async () =>
        {
            var folder = Path.Combine(root, "build-support");
            var image = SplashChecks.SyntheticImage();
            var game = await SplashChecks.Installation(folder, "yugi", image);
            var profile = Profile(image);
            Require(GameBuildSupport.Check(game, [profile], default) == GameBuildStatus.Supported, "The exact revision was not recognized.");
            Require(GameBuildSupport.Check(game, [], default) == GameBuildStatus.Unsupported, "A game without a profile was called supported.");
            Require(GameBuildSupport.Check(game with { IsUnpacked = true }, [profile], default) == GameBuildStatus.Unpacked, "An unpacked layout was not named.");
            var other = image.ToArray(); other[^1] ^= 1;
            await File.WriteAllBytesAsync(game.ExecutablePath, other);
            Require(GameBuildSupport.Check(game, [profile], default) == GameBuildStatus.Unsupported, "Another revision of equal length was called supported.");
            await File.WriteAllBytesAsync(game.ExecutablePath, image.Concat(new byte[] { 0 }).ToArray());
            Require(GameBuildSupport.Check(game, [profile], default) == GameBuildStatus.Unsupported, "Another length was called supported.");
            Require(other.Length == image.Length && image.SequenceEqual(SplashChecks.SyntheticImage()), "The check changed its input.");
            File.Delete(game.ExecutablePath);
            Require(GameBuildSupport.Check(game, [profile], default) == GameBuildStatus.Unknown, "A missing executable produced a claim.");
        });

        await run("launch copies unused for a month are removed; the current, recent, locked and foreign folders stay", async () =>
        {
            var cache = Path.Combine(root, "prune", "mod-cache", "v3", "yugi");
            string Bucket(char fill, bool lockFile = true, int ageDays = 0)
            {
                var path = Path.Combine(cache, new string(fill, 64));
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "yugi_pc.exe"), "Synthetic launch copy.");
                if (!lockFile) return path;
                var marker = Path.Combine(path, ".prepare.lock");
                File.WriteAllBytes(marker, []);
                File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-ageDays));
                return path;
            }
            var current = Bucket('a', ageDays: 90);
            var old = Bucket('b', ageDays: 40);
            var recent = Bucket('c', ageDays: 3);
            var unmarked = Bucket('d', lockFile: false);
            var nested = Bucket('e', ageDays: 40);
            Directory.CreateDirectory(Path.Combine(nested, "screenshots"));
            var inUse = Bucket('f', ageDays: 40);
            var foreign = Path.Combine(cache, "my notes");
            Directory.CreateDirectory(foreign);
            File.WriteAllText(Path.Combine(foreign, ".prepare.lock"), "Not a launch copy.");
            File.SetLastWriteTimeUtc(Path.Combine(foreign, ".prepare.lock"), DateTime.UtcNow.AddDays(-400));
            using (new FileStream(Path.Combine(inUse, ".prepare.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                GameLaunchPreparer.PruneUnusedCopies(cache, current);
            Require(!Directory.Exists(old), "An unused launch copy was kept.");
            foreach (var kept in new[] { current, recent, unmarked, nested, foreign })
                Require(Directory.Exists(kept) && Directory.EnumerateFileSystemEntries(kept).Any(), "A folder that must stay was removed: " + Path.GetFileName(kept));
            if (OperatingSystem.IsWindows()) Require(File.Exists(Path.Combine(inUse, "yugi_pc.exe")), "A copy another launcher holds was removed.");
            GameLaunchPreparer.PruneUnusedCopies(Path.Combine(cache, "absent"), current);

            // Preparing a copy records its use, so a copy that is still started regularly is never the old one.
            var image = SplashChecks.SyntheticImage();
            var game = await SplashChecks.Installation(Path.Combine(root, "prune", "install"), "yugi", image);
            var prepared = await new GameLaunchPreparer(Path.Combine(root, "prune", "data"), [Profile(image)]).PrepareExecutableAsync(game, true);
            var used = Path.Combine(Path.GetDirectoryName(prepared)!, ".prepare.lock");
            File.SetLastWriteTimeUtc(used, DateTime.UtcNow.AddDays(-200));
            _ = await new GameLaunchPreparer(Path.Combine(root, "prune", "data"), [Profile(image)]).PrepareExecutableAsync(game, true);
            Require(DateTime.UtcNow - File.GetLastWriteTimeUtc(used) < TimeSpan.FromMinutes(5) && File.Exists(prepared),
                "Using a launch copy did not refresh its last-use time.");
        });

        await run("the launcher log appends readable entries, stays bounded and never fails its caller", () =>
        {
            var directory = Path.Combine(root, "launcher-log");
            LauncherLog.WriteTo(directory, "notice", "First line\r\nsecond line");
            LauncherLog.WriteTo(directory, "error", new string('x', 40_000));
            LauncherLog.WriteTo(directory, "notice", "");
            var file = Path.Combine(directory, LauncherLog.FileName);
            var lines = File.ReadAllLines(file);
            Require(lines.Length == 3 && lines[0].EndsWith("[notice] First line", StringComparison.Ordinal) && lines[1] == "    second line"
                && lines[2].Contains("[error] xxx", StringComparison.Ordinal) && lines[2].Length < 17_000, "Log entries are not readable or bounded.");
            for (var index = 0; index < 40; index++) LauncherLog.WriteTo(directory, "fill", new string('y', 16_000));
            Require(File.Exists(Path.Combine(directory, "launcher.previous.log")) && new FileInfo(file).Length < 600 * 1024
                && Directory.GetFiles(directory).Length == 2, "The log grew without bound or left extra files.");
            var blocked = Path.Combine(root, "launcher-log-blocked");
            File.WriteAllText(blocked, "This is a file, not a directory.");
            LauncherLog.WriteTo(blocked, "notice", "A log that cannot be written is skipped.");
            Require(File.ReadAllText(blocked) == "This is a file, not a directory.", "A failed log write changed another file.");
            return Task.CompletedTask;
        });

        await run("details appended to launcher messages are translated together with them", () =>
        {
            var text = LauncherText.Current;
            try
            {
                foreach (var language in CardLanguages.All.Where(language => language.Id != "en"))
                {
                    text.SetLanguage(language.Id);
                    const string detail = "The profile list could not be read.";
                    foreach (var template in new[]
                    {
                        "Profile recovery is pending. Close all games and reopen the launcher. {0}",
                        "Modded Joey’s new save could not be adopted. The game’s save was left in place. {0}"
                    })
                    {
                        var english = template.Replace("{0}", detail, StringComparison.Ordinal);
                        var translated = text.Translate(english);
                        Require(translated == text.Format(template, new LocalizedTextArgument(detail)) && translated != english
                            && !translated.Contains(detail, StringComparison.Ordinal), $"A detail stayed English in {language.Id}.");
                    }
                    var incomplete = "Joey the Passion: installation is incomplete; game and voice resources must be beside the executable.";
                    Require(text.Translate(incomplete) != incomplete && text.Translate(incomplete).Contains("Joey the Passion", StringComparison.Ordinal),
                        $"The discovery warning stayed English in {language.Id}.");
                    Require(text.Translate(PlayerProfiles.SessionNotKeptMessage) != PlayerProfiles.SessionNotKeptMessage,
                        $"The lost-session notice stayed English in {language.Id}.");
                }
            }
            finally { text.SetLanguage("en"); }
            return Task.CompletedTask;
        });

        await run("game files are found whatever the letter case of their names", () =>
        {
            var folder = Path.Combine(root, "name-case");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "Voice.dat"), "Synthetic archive marker.");
            Require(File.Exists(ExternalCardTools.ResolveName(folder, "voice.dat")), "The game's own spelling of Voice.dat was not found.");
            Require(ExternalCardTools.ResolveName(folder, "data.dat") == Path.Combine(folder, "data.dat"), "A missing file changed its expected path.");
            File.WriteAllText(Path.Combine(folder, "VOICE.dat"), "Second spelling.");
            if (Directory.GetFiles(folder).Length == 2)
                Expect<InvalidDataException>(() => ExternalCardTools.ResolveName(folder, "voice.dat"));
            return Task.CompletedTask;
        });
    }

    /// <summary>A synthetic packed installation whose voice archive lists resources under the given folders.</summary>
    private static GameInstallation Edition(string folder, string gameId, params string[] voiceFolders)
    {
        Directory.CreateDirectory(folder);
        var executable = Path.Combine(folder, GameCatalog.Get(gameId).ExecutableName);
        var data = Path.Combine(folder, "data.dat");
        var voice = Path.Combine(folder, "Voice.dat");
        File.WriteAllBytes(executable, SplashChecks.SyntheticImage());
        CollectionFixtures.WriteArchive(data);
        var entries = new List<(string Name, byte[] Data)>();
        foreach (var voiceFolder in voiceFolders)
        {
            entries.Add((voiceFolder + @"\dummy.txt", [1]));
            entries.Add((voiceFolder + @"\internal\synthetic_a.wav", [2]));
            entries.Add((voiceFolder + @"\stream\synthetic_b.wav", [3]));
        }
        CollectionFixtures.WriteArchive(voice, entries);
        return new GameInstallation(gameId, executable, data, voice, folder);
    }

    private static SplashProfile Profile(byte[] image, string id = "yugi")
    {
        var modified = image.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(modified.AsSpan(0x210, 4), 476);
        BinaryPrimitives.WriteUInt32LittleEndian(modified.AsSpan(0x220, 4), 1);
        return new(id, image.Length, Hash(image), Hash(modified),
            [new ScalarChange(0x1010, 0x210, 4294967292, 476), new ScalarChange(0x1020, 0x220, 0, 1)]);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class FixedPreparer(string path) : IGameLaunchPreparer
    {
        public Task<string> PrepareExecutableAsync(GameInstallation installation, GameModOptions options,
            CancellationToken cancellationToken = default) => Task.FromResult(path);
    }

    /// <summary>Records the launch plan. Its process never exits; disposing the session ends the tracking.</summary>
    private sealed class CapturingRunner : IGameProcessRunner
    {
        internal ProcessStartInfo? Plan { get; private set; }
        public IGameProcess Start(ProcessStartInfo startInfo) { Plan = startInfo; return new IdleProcess(); }

        private sealed class IdleProcess : IGameProcess
        {
            public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
            public void Dispose() { }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
