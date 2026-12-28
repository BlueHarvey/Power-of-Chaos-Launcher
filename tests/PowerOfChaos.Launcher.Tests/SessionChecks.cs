using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PowerOfChaos.Launcher.Core;
using PowerOfChaos.Launcher.Core.Launching;
using PowerOfChaos.Launcher.Core.Collections;
using PowerOfChaos.Launcher.Core.Storage;
using PowerOfChaos.Launcher.TestFixtures;

namespace PowerOfChaos.Launcher.Tests;

internal static class SessionChecks
{
    public static async Task RunAll(string fixtures, Func<string, Func<Task>, Task> run)
    {
        var game = Installation(fixtures, "fake process game; spaces", "yugi");

        await run("native launch plans preserve paths and never use a command shell", () =>
        {
            var plan = LaunchPlan.Create(game, new LauncherSettings(), isWindows: true);
            Check(plan.FileName == game.ExecutablePath, "Native executable path changed.");
            Check(plan.WorkingDirectory == Path.GetDirectoryName(game.ExecutablePath), "Native working directory changed.");
            Check(!plan.UseShellExecute && plan.ArgumentList.Count == 0, "Native launch unexpectedly invokes a shell or adds arguments.");
            return Task.CompletedTask;
        });

        await run("Wine plans keep runner and executable as separate arguments", () =>
        {
            var settings = new LauncherSettings { WineExecutable = "/opt/runner with spaces/wine" };
            var plan = LaunchPlan.Create(game, settings, isWindows: false);
            Check(plan.FileName == settings.WineExecutable, "Wine runner was split or replaced.");
            Check(!plan.UseShellExecute, "Wine launch unexpectedly uses a shell.");
            Check(plan.ArgumentList.SequenceEqual(new[] { "start", "/wait", "/unix", game.ExecutablePath }),
                "Wine executable path must remain a single argument after /unix.");
            return Task.CompletedTask;
        });

        await run("launch rejects missing files and mismatched game executables", () =>
        {
            Expect<FileNotFoundException>(() => LaunchPlan.Create(game with { DataPath = game.DataPath + ".missing" }, new LauncherSettings()));
            Expect<ArgumentException>(() => LaunchPlan.Create(game with { GameId = "kaiba" }, new LauncherSettings()));
            Expect<ArgumentException>(() => LaunchPlan.Create(game with { GameId = "unknown" }, new LauncherSettings()));
            return Task.CompletedTask;
        });

        await run("fake process sessions measure time, prevent overlap, and persist totals", async () =>
        {
            var folder = Path.Combine(fixtures, "fake-session-state");
            var clock = new ManualClock();
            var runner = new FakeRunner();
            await using (var service = new GameSessionService(folder, runner, clock, TimeSpan.FromHours(1), temporaryCollections: TestCollectionProfiles.Create()))
            {
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                service.SessionsChanged += (_, _) => { if (!service.AnyRunning) finished.TrySetResult(); };
                var result = await service.LaunchAsync(game, new LauncherSettings());
                Check(result.Success && runner.Starts == 1, "Injected fake process was not started exactly once.");
                Check(service.IsRunning("yugi"), "Session must be marked running.");
                var overlap = await service.LaunchAsync(game, new LauncherSettings());
                Check(!overlap.Success && runner.Starts == 1, "Overlapping session launched another process.");
                clock.Advance(TimeSpan.FromSeconds(97));
                var runningTotals = await service.GetPlaytimeSecondsAsync();
                Check(runningTotals["yugi"] == 97, "Elapsed monotonic time was not reflected in live totals.");
                runner.Process.Complete();
                await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(!service.AnyRunning, "Completed fake process remains active.");
                Check((await service.GetPlaytimeSecondsAsync())["yugi"] == 97, "Final total changed unexpectedly.");
            }
            await using var reloaded = new GameSessionService(folder, new FakeRunner(), clock, temporaryCollections: TestCollectionProfiles.Create());
            Check((await reloaded.GetPlaytimeSecondsAsync())["yugi"] == 97, "Total did not survive service recreation.");
        });

        await run("restart recovery retains checkpoint but excludes unknown offline time", async () =>
        {
            var folder = Path.Combine(fixtures, "restart-session-state");
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "playtime.json"), JsonSerializer.Serialize(new
            {
                Totals = new Dictionary<string, long> { ["kaiba"] = 42 },
                ActiveGameId = "kaiba",
                LastCheckpointUtc = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)
            }));
            var runner = new FakeRunner();
            await using var service = new GameSessionService(folder, runner, new ManualClock(), temporaryCollections: TestCollectionProfiles.Create());
            Check((await service.GetPlaytimeSecondsAsync())["kaiba"] == 42, "Offline interval was incorrectly counted.");
            Check(!service.AnyRunning && runner.Starts == 0, "Recovery unexpectedly starts a game or invents an active session.");
        });

        await run("storage failure prevents starting a process", async () =>
        {
            var blockedDirectory = Path.Combine(fixtures, "blocked-session-directory");
            await File.WriteAllTextAsync(blockedDirectory, "This is a file, not a directory.");
            var runner = new FakeRunner();
            await using var service = new GameSessionService(blockedDirectory, runner, temporaryCollections: TestCollectionProfiles.Create());
            var result = await service.LaunchAsync(game, new LauncherSettings());
            Check(!result.Success && runner.Starts == 0 && !service.AnyRunning, "Untracked process started after storage failure.");
        });

        await run("disposing tracking records elapsed time without completing the fake game", async () =>
        {
            var folder = Path.Combine(fixtures, "disposed-session-state");
            var runner = new FakeRunner();
            var clock = new ManualClock();
            var service = new GameSessionService(folder, runner, clock, TimeSpan.FromHours(1), temporaryCollections: TestCollectionProfiles.Create());
            Check((await service.LaunchAsync(game, new LauncherSettings())).Success, "Fake process did not start.");
            clock.Advance(TimeSpan.FromSeconds(13));
            await service.DisposeAsync();
            Check(runner.Process.Disposed, "Tracking process handle was not released.");
            Check(!runner.Process.Completed, "Tracking disposal must not terminate a game.");
            await using var reloaded = new GameSessionService(folder, new FakeRunner(), clock, temporaryCollections: TestCollectionProfiles.Create());
            Check((await reloaded.GetPlaytimeSecondsAsync())["yugi"] == 13, "Disposal lost elapsed playtime.");
        });

        await run("malformed playtime survives display and is preserved before a new session", async () =>
        {
            var folder = Path.Combine(fixtures, "corrupt-playtime");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "playtime.json");
            await File.WriteAllTextAsync(path, "not JSON");
            var runner = new FakeRunner();
            await using var service = new GameSessionService(folder, runner, temporaryCollections: TestCollectionProfiles.Create());
            Check((await service.GetPlaytimeSecondsAsync()).Count == 0, "Malformed state did not reset totals.");
            Check(File.ReadAllText(path) == "not JSON", "Reading malformed playtime changed the original file.");
            Check(runner.Starts == 0, "Reading corrupt playtime started a process.");
            Check((await service.LaunchAsync(game, new LauncherSettings())).Success, "A recoverable malformed file blocked launch.");
            Check(Directory.EnumerateFiles(folder, "playtime.json.corrupt-*").Any(file => File.ReadAllText(file) == "not JSON"),
                "Starting a fresh counter did not preserve the malformed file.");
            runner.Process.Complete();
        });

        if (OperatingSystem.IsWindows()) await run("temporarily inaccessible playtime cannot be replaced", async () =>
        {
            var folder = Path.Combine(fixtures, "busy-playtime");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "playtime.json");
            const string existing = """{"Totals":{"yugi":400,"kaiba":100,"joey":200}}""";
            await File.WriteAllTextAsync(path, existing);
            var runner = new FakeRunner();
            await using var service = new GameSessionService(folder, runner, temporaryCollections: TestCollectionProfiles.Create());
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Check(!(await service.LaunchAsync(game, new LauncherSettings())).Success && runner.Starts == 0,
                    "The launcher started a game with a blocked playtime file.");
            }
            Check(File.ReadAllText(path) == existing, "An inaccessible counter was replaced.");
            Check((await service.GetPlaytimeSecondsAsync()).Values.Sum() == 700, "Recorded time was lost.");
        });

        if (OperatingSystem.IsWindows()) await run("named profiles isolate cards and playtime and recover a mounted save", async () =>
        {
            var root = Path.Combine(fixtures, "named-player-profiles");
            var installed = Installation(root, "game", "yugi");
            File.Delete(installed.DataPath);
            CollectionFixtures.WriteArchive(installed.DataPath);
            var live = Path.Combine(root, "system.dat");
            var yugiSlot = CollectionFixtures.Slot(1);
            var inheritedSlot = CollectionFixtures.Slot(200);
            var baseSave = CollectionFixtures.Save([(yugiSlot, (byte)3), (inheritedSlot, (byte)2)]);
            await File.WriteAllBytesAsync(live, baseSave);
            var reader = new CardCollectionReader(_ => [live]);
            var shared = new TemporaryCollectionService(Path.Combine(root, "lease"), reader, () => false);
            var playerData = Path.Combine(root, "data");
            Directory.CreateDirectory(playerData);
            await File.WriteAllTextAsync(Path.Combine(playerData, "playtime.json"), """{"Totals":{"yugi":120}}""");
            var starter = new NativeStarterCards([yugiSlot], new Dictionary<int, (byte, byte)> { [yugiSlot] = (1, 1) });
            var profiles = new PlayerProfiles(shared, playerData, reader, (_, _) => starter);
            Check(profiles.Read().Active.Name == "Player", "Existing progress did not become Player.");
            profiles.Create("Runner");
            var runnerId = profiles.Read().ActiveId;
            profiles.Rename(runnerId, "Speedrunner");
            Check(profiles.Read().Active.Name == "Speedrunner", "Rename was not saved.");
            Expect<ArgumentException>(() => profiles.Create(" speedrunner "));
            var process = new FakeRunner();
            var clock = new ManualClock();
            await using (var service = new GameSessionService(playerData, process, clock, TimeSpan.FromHours(1),
                temporaryCollections: shared, profiles: profiles))
            {
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                service.SessionsChanged += (_, _) => { if (!service.AnyRunning) finished.TrySetResult(); };
                Check((await service.GetPlaytimeSecondsAsync(PlayerProfiles.BaseId))["yugi"] == 120
                    && (await service.GetPlaytimeSecondsAsync()).Count == 0, "The new profile inherited Player's playtime.");
                Check((await service.LaunchAsync(installed, new LauncherSettings())).Success, "Profile launch failed.");
                Check(CollectionSave.ReadQuantities(File.ReadAllBytes(live))[yugiSlot] == 1
                    && CollectionSave.ReadQuantities(File.ReadAllBytes(live))[inheritedSlot] == 0, "Mounted seed copied earned cards.");
                Expect<InvalidOperationException>(() => profiles.Select(PlayerProfiles.BaseId));
                var earned = CollectionFixtures.Save([(yugiSlot, (byte)4), (inheritedSlot, (byte)1)]);
                await File.WriteAllBytesAsync(live, earned);
                clock.Advance(TimeSpan.FromSeconds(240));
                process.Process.Complete();
                await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(File.ReadAllBytes(live).SequenceEqual(baseSave), "Player's original file was not restored byte-for-byte.");
                Check((await service.GetPlaytimeSecondsAsync())["yugi"] == 240
                    && (await service.GetPlaytimeSecondsAsync(PlayerProfiles.BaseId))["yugi"] == 120, "Playtime crossed profiles.");
            }
            await profiles.ResetCardsAsync(runnerId, installed, [installed]);
            using (shared.OpenGate())
            {
                profiles.Mount(runnerId, installed, [installed], default);
                var reset = CollectionSave.ReadQuantities(File.ReadAllBytes(live));
                Check(reset[yugiSlot] == 1 && reset[inheritedSlot] == 1, "The reset did not preserve the other game's card.");
            }
            profiles.RecoverIfNeeded([installed]);
            Check(File.ReadAllBytes(live).SequenceEqual(baseSave), "Crash recovery did not restore Player's file.");
            using (shared.OpenGate()) profiles.Mount(runnerId, installed, [installed], default);
            var retainedSave = File.ReadAllBytes(Path.Combine(playerData, "profiles", runnerId, "system.dat"));
            File.Delete(live);
            profiles.RecoverIfNeeded([installed]);
            Check(File.ReadAllBytes(live).SequenceEqual(baseSave)
                && retainedSave.SequenceEqual(File.ReadAllBytes(Path.Combine(playerData, "profiles", runnerId, "system.dat"))),
                "Recovering a deleted mounted file lost the original or last private save.");
            var unrelatedSave = Path.Combine(root, "unrelated-system.dat");
            File.WriteAllBytes(unrelatedSave, baseSave);
            try
            {
                await profiles.ResetCardsAsync(PlayerProfiles.BaseId, installed, [installed], unrelatedSave);
                throw new Exception("An unrelated manual save allowed a reset of a different file.");
            }
            catch (InvalidOperationException) { }
            Check(File.ReadAllBytes(live).SequenceEqual(baseSave), "A rejected reset altered the automatic save.");
            profiles.Create("Third");
            profiles.Create("Fourth");
            profiles.Create("Fifth");
            Expect<InvalidOperationException>(() => profiles.Create("Sixth"));
            profiles.Select(runnerId);
            profiles.Delete(runnerId);
            Check(profiles.Read().ActiveId == PlayerProfiles.BaseId
                && !File.Exists(profiles.PlaytimePath(runnerId)) && File.ReadAllBytes(live).SequenceEqual(baseSave),
                "Deleting an alternate profile affected original progress or retained its playtime.");
            profiles.Delete(PlayerProfiles.BaseId);
            var remaining = profiles.Read();
            Check(!remaining.Profiles.Any(profile => profile.IsBase)
                && remaining.Active.Name == "Third" && !File.Exists(profiles.PlaytimePath(PlayerProfiles.BaseId))
                && File.ReadAllBytes(live).SequenceEqual(baseSave), "Deleting the original launcher profile changed the external game save.");
            foreach (var profile in remaining.Profiles.Skip(1)) profiles.Delete(profile.Id);
            Expect<InvalidOperationException>(() => profiles.Delete(remaining.ActiveId));
        });

        await run("External card tools use the chosen editors and require expanded Joey tables to preserve stock slots", async () =>
        {
            var root = Path.Combine(fixtures, "external-card-tools");
            var image = SplashChecks.SyntheticImage();
            var stock = await SplashChecks.Installation(Path.Combine(root, "stock"), "joey", image);
            var edited = await SplashChecks.Installation(Path.Combine(root, "edited"), "joey", image);
            var folder = Path.GetDirectoryName(edited.ExecutablePath)!;
            var editor = Path.Combine(root, "Card editor.exe");
            await File.WriteAllBytesAsync(editor, image);
            var editorPlan = ExternalCardTools.EditorPlan(editor);
            Check(editorPlan.FileName == editor && editorPlan.WorkingDirectory == root
                && editorPlan.ArgumentList.Count == 0 && !editorPlan.UseShellExecute, "The editor launch changed the chosen app or folder.");
            Expect<InvalidDataException>(() => ExternalCardTools.EditorPlan(edited.ExecutablePath));
            Expect<InvalidOperationException>(() => ExternalCardTools.InspectJoey(Path.GetDirectoryName(stock.ExecutablePath)!, [stock], default));
            var library = image.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(library.AsSpan(0x96), 0x2002);
            await File.WriteAllBytesAsync(Path.Combine(folder, "msacm32.dll"), library);
            File.Delete(edited.DataPath);
            var tables = CollectionFixtures.CardTables();
            CollectionFixtures.WriteArchive(edited.DataPath, tables);
            var originalIds = tables.Single(entry => entry.Name == @"bin#\card_id.bin").Data;
            var expanded = originalIds.Concat(new byte[] { 255, 15 }).ToArray();
            var loose = Path.Combine(folder, "data", "bin#");
            Directory.CreateDirectory(loose);
            var idsPath = Path.Combine(loose, "card_id.bin");
            await File.WriteAllBytesAsync(idsPath, expanded);
            await File.WriteAllBytesAsync(Path.Combine(loose, "card_pack.bin"), new byte[expanded.Length]);
            await File.WriteAllBytesAsync(Path.Combine(loose, "card_prop.bin"), new byte[expanded.Length * 2]);
            var digest = Convert.ToHexString(SHA256.HashData(image));
            var supported = new SplashProfile("joey", image.Length, digest, digest, []);
            var inspected = ExternalCardTools.InspectJoey(folder, [stock], default, supported);
            Check(inspected.ExecutablePath == edited.ExecutablePath && inspected.DataPath == edited.DataPath
                && inspected.VoicePath == edited.VoicePath, "The editor-compatible game folder or its archive spelling changed.");
            var dataPath = Path.Combine(folder, "DaTa.DaT");
            var voicePath = Path.Combine(folder, "vOiCe.DaT");
            foreach (var (before, after) in new[] { (edited.DataPath, dataPath), (edited.VoicePath, voicePath) })
            {
                // An intermediate name also exercises case changes on Windows file systems.
                File.Move(before, before + ".renaming");
                File.Move(before + ".renaming", after);
            }
            var dataBytes = await File.ReadAllBytesAsync(dataPath);
            var voiceBytes = await File.ReadAllBytesAsync(voicePath);
            inspected = ExternalCardTools.InspectJoey(folder, [stock], default, supported);
            Check(inspected.DataPath == dataPath && inspected.VoicePath == voicePath
                && dataBytes.SequenceEqual(await File.ReadAllBytesAsync(dataPath))
                && voiceBytes.SequenceEqual(await File.ReadAllBytesAsync(voicePath)),
                "Archive lookup did not preserve the selected filenames and contents.");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Expect<OperationCanceledException>(() => ExternalCardTools.InspectJoey(folder, [stock], cancelled.Token, supported));
            if (!File.Exists(Path.Combine(folder, "voice.dat")))
            {
                var duplicate = Path.Combine(folder, "VOICE.DAT");
                await File.WriteAllBytesAsync(duplicate, voiceBytes);
                Expect<InvalidDataException>(() => ExternalCardTools.InspectJoey(folder, [stock], default, supported));
                File.Delete(duplicate);
            }
            var nested = Directory.CreateDirectory(Path.Combine(folder, "nested")).FullName;
            var nestedData = Path.Combine(nested, "data.dat");
            File.Move(dataPath, nestedData);
            Expect<FileNotFoundException>(() => ExternalCardTools.InspectJoey(folder, [stock], default, supported));
            File.Move(nestedData, dataPath);
            if (!OperatingSystem.IsWindows())
            {
                var outsideVoice = Path.Combine(root, "outside-voice.dat");
                File.Move(voicePath, outsideVoice);
                File.CreateSymbolicLink(voicePath, outsideVoice);
                Expect<InvalidDataException>(() => ExternalCardTools.InspectJoey(folder, [stock], default, supported));
                File.Delete(voicePath);
                File.Move(outsideVoice, voicePath);
            }
            expanded[0] ^= 1;
            await File.WriteAllBytesAsync(idsPath, expanded);
            Expect<InvalidDataException>(() => ExternalCardTools.InspectJoey(folder, [stock], default, supported));
        });

        await run("Modded Joey refuses ambiguous registered save locations before considering files", async () =>
        {
            var root = Path.Combine(fixtures, "registered");
            var registered = Path.Combine(root, "live");
            var stale = Path.Combine(root, "stale");
            var shadow = Path.Combine(root, "shadow");
            foreach (var path in new[] { registered, stale, shadow }) Directory.CreateDirectory(path);
            var liveSave = Path.Combine(registered, "system.dat");
            var shadowSave = Path.Combine(shadow, "system.dat");
            await File.WriteAllBytesAsync(Path.Combine(stale, "system.dat"), [1]);
            var virtualize = (string _) => shadowSave;
            Expect<InvalidOperationException>(() => CardCollectionReader.FindRegisteredModdedSave([registered, stale], virtualize, File.Exists));
            Check(CardCollectionReader.FindRegisteredModdedSave([], virtualize, File.Exists) is null
                && CardCollectionReader.FindRegisteredModdedSave([registered], virtualize, File.Exists) is null, "Missing save setup was treated as a conflict.");
            await File.WriteAllBytesAsync(shadowSave, [1]);
            Check(CardCollectionReader.FindRegisteredModdedSave([registered, registered + Path.DirectorySeparatorChar],
                virtualize, File.Exists) == shadowSave, "A single virtual save should be selected.");
            await File.WriteAllBytesAsync(liveSave, [1]);
            Expect<InvalidOperationException>(() => CardCollectionReader.FindRegisteredModdedSave([registered], virtualize, File.Exists));
            Check(CardCollectionReader.FindRegisteredModdedSave([registered], _ => null, File.Exists) == liveSave,
                "A single physical save should be selected.");
        });

        await run("edited Joey options preserve legacy preferences and can be changed independently", async () =>
        {
            var root = Path.Combine(fixtures, "edited-settings");
            var store = new SettingsStore(root);
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "launcher-settings.json"), JsonSerializer.Serialize(new
            {
                ModdedJoeyDirectory = root, SpeedyMode = true, SkipSplashScreens = true, RestoreOriginalAspectRatio = true
            }));
            var current = await store.LoadAsync();
            Check(current.ModdedJoeyMods == new EditedJoeyOptions(true, true, false), "Legacy edited Joey options were lost.");
            current.ModdedJoeyMods = new(false, false, true);
            var regularSave = Path.Combine(root, "stock", "system.dat");
            var moddedSave = Path.Combine(root, "modded", "system.dat");
            current.CollectionSavePath = regularSave;
            current.ModdedJoeySavePath = moddedSave;
            await store.SaveAsync(current);
            current = await store.LoadAsync();
            Check(current.SpeedyMode && current.SkipSplashScreens && current.RestoreOriginalAspectRatio
                && current.ModdedJoeyMods == new EditedJoeyOptions(false, false, true), "Stock and edited Joey options leaked into each other.");
            Check(current.CollectionSavePath == regularSave && current.ModdedJoeySavePath == moddedSave,
                "The explicit Modded Joey save path was lost or affected the collection setting.");
            current.ModdedJoeySavePath = Path.Combine(root, "deck.ydc");
            await store.SaveAsync(current);
            Check((await store.LoadAsync()).ModdedJoeySavePath is null, "A path to a different file type was retained.");
        });

        if (OperatingSystem.IsWindows()) await run("Modded Joey cannot select a VirtualStore save when virtualization is disabled", async () =>
        {
            var root = Path.Combine(fixtures, "joey-without-virtualization");
            var activeDirectory = Path.Combine(root, "native");
            var physical = Path.Combine(activeDirectory, "system.dat");
            var shadow = Path.Combine(root, "virtual", "system.dat");
            Directory.CreateDirectory(activeDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(shadow)!);
            var previous = CollectionFixtures.Save([(CollectionFixtures.Slot(1), (byte)3)]);
            await File.WriteAllBytesAsync(shadow, previous);
            var reader = new CardCollectionReader(_ => [shadow], key => key == "CommonDir" ? [activeDirectory] : [],
                path => path == physical ? shadow : null, moddedCanVirtualize: () => false);
            Check(reader.FindModdedSave([]) is null, "Automatic lookup accepted an inactive VirtualStore copy.");
            Expect<InvalidOperationException>(() => reader.FindModdedSave([], shadow));
            Check(!reader.IsModdedRecoveryTarget([], shadow), "A new journal could target the inactive VirtualStore copy.");
            await File.WriteAllBytesAsync(physical, previous);
            Check(reader.FindModdedSave([], physical) == physical, "A valid physical save conflicted with an inactive shadow.");
            Check(previous.SequenceEqual(await File.ReadAllBytesAsync(shadow)), "The inactive save was changed.");
        });

        if (OperatingSystem.IsWindows()) await run("v0.4.4 interrupted Modded Joey session recovers its original save and playtime", async () =>
        {
            var root = Path.Combine(fixtures, "joey-legacy-journal");
            var game = Installation(root, "edited", "joey");
            var data = Path.Combine(root, "profiles-data");
            var legacyTarget = Path.Combine(root, "legacy", "system.dat");
            var privateDirectory = Path.Combine(data, "profiles", PlayerProfiles.ModdedId);
            var privateSave = Path.Combine(privateDirectory, "system.dat");
            var reader = new CardCollectionReader(_ => [legacyTarget], _ => [], _ => null);
            var shared = new TemporaryCollectionService(Path.Combine(root, "lease"), reader, () => false);
            var profiles = new PlayerProfiles(shared, data, reader);
            var generation = Guid.NewGuid().ToString("N");
            var backup = Path.Combine(shared.PlayerProfileJournalDirectory, generation, "system.dat");
            var session = Path.Combine(shared.PlayerProfileJournalDirectory, "session.json");
            foreach (var path in new[] { legacyTarget, privateSave, backup }) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var original = CollectionFixtures.Save([(CollectionFixtures.Slot(1), (byte)2)]);
            var initial = CollectionSave.CreateUnlocked(original, [CollectionFixtures.Slot(110)]);
            var earned = CollectionSave.CreateUnlocked(initial, [CollectionFixtures.Slot(200)]);
            await File.WriteAllBytesAsync(backup, original);
            await File.WriteAllBytesAsync(privateSave, initial);
            await File.WriteAllBytesAsync(legacyTarget, earned);
            await File.WriteAllTextAsync(session, JsonSerializer.Serialize(new
            {
                Generation = generation,
                Phase = "playing",
                Target = legacyTarget,
                ProfileSave = privateSave,
                OriginalHash = Convert.ToHexString(SHA256.HashData(original)),
                InitialHash = Convert.ToHexString(SHA256.HashData(initial))
            }));
            await File.WriteAllTextAsync(Path.Combine(privateDirectory, "playtime.json"), """{"Totals":{"joey":75}}""");
            await File.WriteAllTextAsync(Path.Combine(data, "playtime.json"), """{"Totals":{"joey":120}}""");

            Check(!reader.IsModdedRecoveryTarget([game], legacyTarget) && reader.IsRecoveryTarget([game], legacyTarget),
                "The upgrade fixture should require the older recovery rule.");
            profiles.RecoverIfNeeded([game]);
            Check(!File.Exists(session) && original.SequenceEqual(await File.ReadAllBytesAsync(legacyTarget))
                && earned.SequenceEqual(await File.ReadAllBytesAsync(privateSave)),
                "Upgrade recovery lost Modded Joey progress or left the original save mounted.");
            await using var sessions = new GameSessionService(data, new FakeRunner(), temporaryCollections: shared, profiles: profiles);
            Check(await sessions.GetModdedJoeyPlaytimeSecondsAsync() == 75
                && (await sessions.GetPlaytimeSecondsAsync())["joey"] == 120,
                "Upgrade recovery changed recorded playtime.");
        });

        if (OperatingSystem.IsWindows())
        foreach (var scenario in new[] { "clean", "virtual", "restart", "conflict", "existing-private", "failed-start", "empty-exit", "save-appeared" })
        await run($"Modded Joey first-run save setup with no stock installations ({scenario})", async () =>
        {
            var root = Path.Combine(fixtures, "joey-setup-" + scenario);
            var edited = Installation(root, "edited", "joey");
            var folder = Path.GetDirectoryName(edited.ExecutablePath)!;
            var data = Path.Combine(root, "profiles-data");
            var privateDirectory = Path.Combine(data, "profiles", PlayerProfiles.ModdedId);
            var privateSave = Path.Combine(privateDirectory, "system.dat");
            var registered = Path.Combine(root, "Yu-Gi-Oh! Power of Chaos Common");
            var physical = Path.Combine(registered, "system.dat");
            var shadow = Path.Combine(root, "virtual", "system.dat");
            var live = scenario == "virtual" ? shadow : physical;
            var slot = CollectionFixtures.Slot(1);
            var initial = CollectionFixtures.Save([(slot, (byte)2)]);
            Directory.CreateDirectory(Path.GetDirectoryName(live)!);
            IReadOnlyList<string> registrations = scenario == "virtual" ? [registered] : [];
            var registryReads = 0;
            var reader = new CardCollectionReader(_ => registrations.Select(directory =>
                Path.Combine(directory, "system.dat") == physical && File.Exists(shadow) ? shadow : Path.Combine(directory, "system.dat")),
                key =>
                {
                    if (key != "CommonDir") return [];
                    if (scenario == "save-appeared" && ++registryReads == 3) File.WriteAllBytes(live, initial);
                    return registrations;
                }, path => path == physical ? shadow : null);
            var lease = new TemporaryCollectionService(Path.Combine(root, "lease"), reader, () => false);
            var starter = new NativeStarterCards([slot], new Dictionary<int, (byte, byte)> { [slot] = (1, 1) });
            var profiles = new PlayerProfiles(lease, data, reader, (_, _) => scenario is "failed-start" or "empty-exit" ? starter
                : throw new InvalidOperationException("The game should supply the initial save."));
            var clock = new ManualClock();
            var settings = new LauncherSettings { ModdedJoeyDirectory = folder, ModdedJoeyMods = new(true, true, true) };
            var runner = new FakeRunner(failStart: scenario == "failed-start");
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Directory.CreateDirectory(data);
            var playerTime = """{"Totals":{"yugi":42}}""";
            var playerTimePath = Path.Combine(data, "playtime.json");
            await File.WriteAllTextAsync(playerTimePath, playerTime);
            var priorSeconds = 0;
            if (scenario is "restart" or "existing-private")
            {
                priorSeconds = 11;
                Directory.CreateDirectory(privateDirectory);
                await File.WriteAllTextAsync(Path.Combine(privateDirectory, "installation.json"),
                    JsonSerializer.Serialize(new { Folder = folder, Name = "Modded", Active = false }));
                await File.WriteAllTextAsync(Path.Combine(privateDirectory, "playtime.json"), """{"Totals":{"joey":11}}""");
            }
            if (scenario == "existing-private") await File.WriteAllBytesAsync(privateSave, initial);

            await using (var sessions = MakeSessions(runner))
            {
                sessions.SessionsChanged += (_, _) => { if (!sessions.AnyRunning) finished.TrySetResult(); };
                if (scenario == "existing-private")
                {
                    var blocked = await sessions.LaunchModdedJoeyAsync(settings);
                    Check(!blocked.Success && runner.Starts == 0 && blocked.Error?.Contains("existing launcher save was preserved") == true,
                        "A missing registered save restarted setup despite an existing private save.");
                    Check(initial.SequenceEqual(await File.ReadAllBytesAsync(privateSave))
                        && await sessions.GetModdedJoeyPlaytimeSecondsAsync() == priorSeconds, "A blocked launch changed saved progress.");
                    return;
                }
                if (scenario == "conflict")
                {
                    // An unregistered native fallback can already contain someone's game data.
                    await File.WriteAllBytesAsync(physical, initial);
                    var blocked = await sessions.LaunchModdedJoeyAsync(settings);
                    Check(!blocked.Success && runner.Starts == 0 && blocked.Error?.Contains("existing save outside") == true,
                        "First-run setup ignored an existing unregistered save.");
                    registrations = [Path.Combine(root, "stale-registration")];
                    blocked = await sessions.LaunchModdedJoeyAsync(settings);
                    Check(!blocked.Success && runner.Starts == 0 && blocked.Error?.Contains("existing save outside") == true,
                        "A stale registration hid a native fallback save from the first-run guard.");
                    registrations = [registered, Path.Combine(root, "other")];
                    blocked = await sessions.LaunchModdedJoeyAsync(settings);
                    Check(!blocked.Success && runner.Starts == 0 && blocked.Error?.Contains("different Windows shared save folders") == true
                        && blocked.Error.Contains(registrations[0], StringComparison.Ordinal) && blocked.Error.Contains(registrations[1], StringComparison.Ordinal),
                        "First-run setup attempted to resolve a genuine storage conflict.");
                    Check(initial.SequenceEqual(await File.ReadAllBytesAsync(physical)) && !File.Exists(privateSave),
                        "An ambiguous launch modified a save.");
                    return;
                }
                if (scenario == "save-appeared")
                {
                    var blocked = await sessions.LaunchModdedJoeyAsync(settings);
                    Check(!blocked.Success && runner.Starts == 0 && initial.SequenceEqual(await File.ReadAllBytesAsync(live)),
                        "A save created after preflight was used to start setup.");
                    return;
                }
                if (scenario is "failed-start" or "empty-exit")
                {
                    var attempt = await sessions.LaunchModdedJoeyAsync(settings);
                    if (scenario == "empty-exit")
                    {
                        Check(attempt.Success, attempt.Error ?? "The empty-exit process did not start.");
                        clock.Advance(TimeSpan.FromSeconds(37));
                        runner.Process.Complete();
                        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        Check(sessions.LastWarning == PlayerProfiles.ModdedSetupIncomplete
                            && await sessions.GetModdedJoeyPlaytimeSecondsAsync() == 37 && !File.Exists(privateSave),
                            "An exit without a save lost the time or retained unverified progress.");
                    }
                    else Check(!attempt.Success && runner.Starts == 1 && !sessions.AnyRunning && !File.Exists(privateSave),
                        "A failed process was recorded as a setup session.");
                    await File.WriteAllBytesAsync(live, initial);
                    registrations = [registered];
                    settings.ModdedJoeyMods = new();
                    var laterRunner = new FakeRunner();
                    await using var later = MakeSessions(laterRunner);
                    var laterFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    later.SessionsChanged += (_, _) => { if (!later.AnyRunning) laterFinished.TrySetResult(); };
                    var laterResult = await later.LaunchModdedJoeyAsync(settings);
                    Check(laterResult.Success && laterResult.Notice is null
                        && CollectionSave.ReadQuantities(await File.ReadAllBytesAsync(live))[slot] == 1,
                        "A save created after the failed or empty modded session was imported as setup progress.");
                    laterRunner.Process.Complete();
                    await laterFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(initial.SequenceEqual(await File.ReadAllBytesAsync(live))
                        && File.ReadAllText(playerTimePath) == playerTime, "The later session did not preserve the existing save and playtime.");
                    return;
                }
                var started = await sessions.LaunchModdedJoeyAsync(settings);
                Check(started.Success && started.Notice?.Contains("startup skips can apply on the next launch") == true,
                    started.Error ?? "Setup did not explain when the requested startup skips can apply.");
                Check(runner.Plan?.FileName == edited.ExecutablePath && runner.Plan.WorkingDirectory == folder
                    && runner.Plan.ArgumentList.SequenceEqual(new[] { "-speedy" }), "Setup did not use native Joey in its edited folder.");
                Check(!File.Exists(privateSave) && !File.Exists(Path.Combine(lease.VaultDirectory + "-player-profiles", "session.json")),
                    "First-run setup unexpectedly mounted a save.");
                Check(!File.Exists(live), "The launcher created a save that Joey should generate.");
                await File.WriteAllBytesAsync(live, initial); // Synthetic native save and registration.
                registrations = [registered];
                clock.Advance(TimeSpan.FromSeconds(37));
                if (scenario != "restart")
                {
                    runner.Process.Complete();
                    await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(initial.SequenceEqual(await File.ReadAllBytesAsync(privateSave)), "First-run progress was not retained.");
                }
            }
            runner.Process.Complete();
            Check(initial.SequenceEqual(await File.ReadAllBytesAsync(live)), "First-run capture altered Joey's native save.");

            var resumed = new FakeRunner();
            await using var next = MakeSessions(resumed);
            var nextFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            next.SessionsChanged += (_, _) => { if (!next.AnyRunning) nextFinished.TrySetResult(); };
            Check(await next.GetModdedJoeyPlaytimeSecondsAsync() == priorSeconds + 37, "Setup lost existing or first-run playtime.");
            settings.ModdedJoeyMods = new();
            var nextStart = await next.LaunchModdedJoeyAsync(settings);
            Check(nextStart.Success && nextStart.Notice is null, nextStart.Error ?? "Setup did not complete on retry.");
            Check(initial.SequenceEqual(await File.ReadAllBytesAsync(live)), "The next session did not use cards from the first run.");
            var progressed = CollectionSave.CreateUnlocked(initial, [CollectionFixtures.Slot(200)]);
            await File.WriteAllBytesAsync(live, progressed);
            clock.Advance(TimeSpan.FromSeconds(63));
            resumed.Process.Complete();
            await nextFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(initial.SequenceEqual(await File.ReadAllBytesAsync(live)) && progressed.SequenceEqual(await File.ReadAllBytesAsync(privateSave)),
                "The next session failed to preserve native and managed saves independently.");
            Check(await next.GetModdedJoeyPlaytimeSecondsAsync() == priorSeconds + 100
                && await File.ReadAllTextAsync(playerTimePath) == playerTime, "Modded playtime mixed with Player playtime.");

            GameSessionService MakeSessions(FakeRunner runGame) => new(data, runGame, clock, TimeSpan.FromHours(1),
                temporaryCollections: lease, profiles: profiles)
            {
                InspectEditedJoeyAsync = (_, stockGames, _) =>
                {
                    Check(stockGames.Count == 0, "Test should have only the edited game configured.");
                    return Task.FromResult(edited);
                }
            };
        });

        if (OperatingSystem.IsWindows())
        foreach (var scenario in new[] { "compatible", "unknown-loader", "own-display", "selected-save" })
        await run($"Modded Joey uses the edited folder and isolated saves and time ({scenario})", async () =>
        {
            var root = Path.Combine(fixtures, "modded-" + scenario);
            var stock = Installation(root, "stock", "joey");
            var fixture = await AspectRatioChecks.Fixture.Create(Path.Combine(root, "edited"), "joey");
            var edited = fixture.Game;
            var folder = Path.GetDirectoryName(edited.ExecutablePath)!;
            var sourceLoader = Path.Combine(folder, ExternalCardTools.LoaderFileName);
            var loaderBytes = SplashChecks.SyntheticImage();
            BinaryPrimitives.WriteUInt16LittleEndian(loaderBytes.AsSpan(0x96, 2), 0x2002);
            // An unrecognized loader can have the exact same file length as the official Toolset v1.3.2.
            if (scenario == "unknown-loader") Array.Resize(ref loaderBytes, 290304);
            await File.WriteAllBytesAsync(sourceLoader, loaderBytes);
            if (scenario == "own-display") await File.WriteAllBytesAsync(Path.Combine(folder, "ddraw.dll"), loaderBytes);
            var loader = new EditedJoeyLoader(loaderBytes, Convert.ToHexString(SHA256.HashData(loaderBytes)));
            var live = Path.Combine(root, "system.dat");
            var stale = Path.Combine(root, "unrelated-save", "system.dat");
            var data = Path.Combine(root, "profiles-data");
            Directory.CreateDirectory(data);
            var baseSlot = CollectionFixtures.Slot(1);
            var rewardSlot = CollectionFixtures.Slot(200);
            var original = CollectionFixtures.Save([(baseSlot, (byte)2)]);
            await File.WriteAllBytesAsync(live, original);
            await File.WriteAllTextAsync(Path.Combine(data, "playtime.json"), """{"Totals":{"joey":120}}""");
            var explicitSelection = scenario == "selected-save";
            var staleContents = CollectionFixtures.Save([(baseSlot, (byte)4)]);
            if (explicitSelection)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
                await File.WriteAllBytesAsync(stale, staleContents);
            }
            var reader = explicitSelection
                ? new CardCollectionReader(_ => [live, stale], key => key == "CommonDir" ? [root] : [], _ => null)
                : new CardCollectionReader(_ => [live]);
            var lease = new TemporaryCollectionService(Path.Combine(root, "lease"), reader, () => false);
            var starter = new NativeStarterCards([baseSlot], new Dictionary<int, (byte, byte)> { [baseSlot] = (1, 1) });
            var profiles = new PlayerProfiles(lease, data, reader, (_, _) => starter);
            for (var number = 1; number < PlayerProfiles.MaximumProfiles; number++) profiles.Create("Regular " + number);
            profiles.Select(PlayerProfiles.BaseId);
            var legacy = scenario == "unknown-loader";
            var moddedFolder = Path.Combine(data, "profiles", PlayerProfiles.ModdedId);
            var initialSave = explicitSelection ? original : CollectionSave.CreateFresh(original, starter);
            if (legacy)
            {
                Directory.CreateDirectory(moddedFolder);
                await File.WriteAllTextAsync(Path.Combine(moddedFolder, "installation.json"),
                    JsonSerializer.Serialize(new { Folder = folder, Name = "Old custom name", Active = true }));
                await File.WriteAllTextAsync(Path.Combine(moddedFolder, "playtime.json"), """{"Totals":{"joey":30}}""");
                initialSave = CollectionSave.CreateUnlocked(initialSave, [CollectionFixtures.Slot(2)]);
                await File.WriteAllBytesAsync(Path.Combine(moddedFolder, "system.dat"), initialSave);
            }
            var catalog = await File.ReadAllBytesAsync(Path.Combine(data, "profiles", "profiles.json"));
            var runner = new FakeRunner();
            var clock = new ManualClock();
            var settings = new LauncherSettings { Installations = [stock], ModdedJoeyDirectory = folder,
                ModdedJoeyMods = new(true, true, true), RestoreOriginalAspectRatio = true,
                PlayWindowed = true, HdCardArtwork = true, NewCardRewards = true, CustomOpponentDecks = true };
            await using (var sessions = new GameSessionService(data, runner, clock, TimeSpan.FromHours(1),
                preparer: fixture.Preparer, temporaryCollections: lease, profiles: profiles)
            {
                InspectEditedJoeyAsync = (_, _, _) => Task.FromResult(edited),
                ReadEditedJoeyLoaderAsync = scenario != "unknown-loader" ? (_, _) => Task.FromResult<EditedJoeyLoader?>(loader)
                    : ExternalCardTools.ReadEditedJoeyLoaderAsync
            })
            {
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                sessions.SessionsChanged += (_, _) => { if (!sessions.AnyRunning) finished.TrySetResult(); };
                Check(!(await sessions.LaunchAsync(edited, settings)).Success, "The normal route accepted the edited folder.");
                if (explicitSelection)
                {
                    settings.ModdedJoeySavePath = stale;
                    var refused = await sessions.LaunchModdedJoeyAsync(settings);
                    Check(!refused.Success && refused.Error?.Contains(live) == true && runner.Starts == 0,
                        "An unrelated save was accepted or the error omitted Joey's active path.");
                    Check(original.SequenceEqual(await File.ReadAllBytesAsync(live))
                        && staleContents.SequenceEqual(await File.ReadAllBytesAsync(stale)),
                        "Rejecting an unrelated save modified either save.");
                    settings.ModdedJoeySavePath = live;
                    profiles.CheckModdedSavePath(live, settings.Installations);
                }
                var result = await sessions.LaunchModdedJoeyAsync(settings);
                Check(result.Success, result.Error ?? "Modded Joey did not start.");
                var plan = runner.Plan ?? throw new InvalidOperationException("No launch plan.");
                Check(plan.WorkingDirectory == folder && plan.ArgumentList.SequenceEqual(new[] { "-speedy" }),
                    "The edited working directory or Speedy option was lost.");
                if (scenario is "compatible" or "selected-save")
                {
                    var prepared = Path.GetDirectoryName(plan.FileName)!;
                    Check(prepared != folder && result.Notice is null, "The supported launcher mods were skipped.");
                    Check(loaderBytes.SequenceEqual(await File.ReadAllBytesAsync(Path.Combine(prepared, ExternalCardTools.LoaderFileName))),
                        "The private launch replaced the user's card loader.");
                    Check(!LaunchPlan.HasDisplayProxy(prepared), "A display component can load incompatible AVI imports again.");
                    Check(SkipSplashPatch.MatchesHash(await File.ReadAllBytesAsync(plan.FileName),
                        fixture.ExpectedHash(new(SkipSplashScreens: true, SkipCharacterInteractions: true))),
                        "The combined startup mods did not reach the private executable.");
                    Check(!File.Exists(Path.Combine(prepared, GameplayComponents.SettingsFileName))
                        && !File.Exists(Path.Combine(prepared, HdCardArtworkComponents.SettingsFileName)), "A stock-pool component leaked into the launch.");
                }
                else Check(plan.FileName == edited.ExecutablePath
                    && result.Notice?.Contains(scenario == "own-display" ? "own DLL setup" : "Speedy mode only") == true,
                    "Direct launch lost the user's DLL setup or the fallback wasn't explained.");
                Check(sessions.IsModdedJoeyRunning && profiles.Read().ActiveId == PlayerProfiles.BaseId
                    && profiles.Read().Profiles.Count == PlayerProfiles.MaximumProfiles, "Launching Modded Joey affected regular profiles.");
                Check(initialSave.SequenceEqual(await File.ReadAllBytesAsync(live)), "Modded Joey did not use its own saved collection.");
                var updated = CollectionSave.CreateUnlocked(await File.ReadAllBytesAsync(live), [rewardSlot]);
                await File.WriteAllBytesAsync(live, updated);
                clock.Advance(TimeSpan.FromSeconds(240));
                runner.Process.Complete();
                await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(original.SequenceEqual(await File.ReadAllBytesAsync(live)), "The regular game save did not restore exactly.");
                if (explicitSelection)
                    Check(staleContents.SequenceEqual(await File.ReadAllBytesAsync(stale)), "A stale save was changed.");
                Check(updated.SequenceEqual(await File.ReadAllBytesAsync(Path.Combine(data, "profiles", PlayerProfiles.ModdedId, "system.dat"))),
                    "The Modded save did not retain the edited session's cards.");
                Check(await sessions.GetModdedJoeyPlaytimeSecondsAsync() == (legacy ? 270 : 240)
                    && (await sessions.GetPlaytimeSecondsAsync())["joey"] == 120, "Modded playtime crossed profiles.");
                Check(catalog.SequenceEqual(await File.ReadAllBytesAsync(Path.Combine(data, "profiles", "profiles.json"))),
                    "Creating Modded changed the stock profile catalog.");
                Check(fixture.Original.SequenceEqual(await File.ReadAllBytesAsync(edited.ExecutablePath))
                    && loaderBytes.SequenceEqual(await File.ReadAllBytesAsync(sourceLoader)), "Edited game input was changed.");
            }
            var stockRunner = new FakeRunner();
            await using var restarted = new GameSessionService(data, stockRunner, profiles: profiles, temporaryCollections: lease);
            Check((await restarted.GetPlaytimeSecondsAsync())["joey"] == 120
                && await restarted.GetModdedJoeyPlaytimeSecondsAsync() == (legacy ? 270 : 240),
                "Restarting with Player selected lost Modded playtime or included it in Player's time.");
            Expect<InvalidOperationException>(() => profiles.Select(PlayerProfiles.ModdedId));
            Expect<InvalidOperationException>(() => profiles.CheckModdedFolder(Path.GetDirectoryName(stock.ExecutablePath)!));
            if (explicitSelection) return;
            Check((await restarted.LaunchAsync(stock, new LauncherSettings { ModdedJoeyMods = settings.ModdedJoeyMods })).Success
                && stockRunner.Plan?.FileName == stock.ExecutablePath && stockRunner.Plan.ArgumentList.Count == 0
                && original.SequenceEqual(await File.ReadAllBytesAsync(live)), "Stock Joey needed a profile switch or received Modded settings or cards.");
            stockRunner.Process.Complete();
        });

        if (OperatingSystem.IsWindows()) await run("Unreadable or missing Modded Joey output restores stock, preserves evidence, and blocks automatic remount", async () =>
        {
            foreach (var missing in new[] { false, true })
            {
                var root = Path.Combine(fixtures, missing ? "modded-missing" : "modded-unreadable");
                var game = Installation(root, "edited", "joey");
                var live = Path.Combine(root, "system.dat");
                var data = Path.Combine(root, "profiles-data");
                var slot = CollectionFixtures.Slot(1);
                var original = CollectionFixtures.Save([(slot, (byte)2)]);
                await File.WriteAllBytesAsync(live, original);
                var reader = new CardCollectionReader(_ => [live]);
                var lease = new TemporaryCollectionService(Path.Combine(root, "lease"), reader, () => false);
                var starter = new NativeStarterCards([slot], new Dictionary<int, (byte, byte)> { [slot] = (1, 1) });
                var profiles = new PlayerProfiles(lease, data, reader, (_, _) => starter);
                var privateDirectory = Path.Combine(data, "profiles", PlayerProfiles.ModdedId);
                var privateSave = Path.Combine(privateDirectory, "system.dat");
                using (lease.OpenGate())
                {
                    profiles.Mount(PlayerProfiles.ModdedId, game, [game], default);
                    Check(profiles.Recover([game]) is null, "An ordinary Modded save triggered a warning.");
                    var previous = await File.ReadAllBytesAsync(privateSave);
                    profiles.Mount(PlayerProfiles.ModdedId, game, [game], default);
                    byte[] unsupported = [0x19, 0x20, 0x26];
                    if (missing) File.Delete(live);
                    else await File.WriteAllBytesAsync(live, unsupported);

                    Check(profiles.Recover([game])?.Contains("needs review", StringComparison.Ordinal) == true,
                        "An unusable Modded save silently fell back to an old save.");
                    Check(original.SequenceEqual(await File.ReadAllBytesAsync(live)), "The regular save was not restored.");
                    Check(previous.SequenceEqual(await File.ReadAllBytesAsync(privateSave)), "The last usable Modded save was replaced.");
                    if (!missing)
                    {
                        var archive = Directory.EnumerateFiles(privateDirectory, "unreadable-*.dat").Single();
                        Check(unsupported.SequenceEqual(await File.ReadAllBytesAsync(archive)), "Unexpected output was not preserved.");
                    }
                    var reopened = new PlayerProfiles(lease, data, reader, (_, _) => starter);
                    Expect<InvalidOperationException>(() => reopened.Mount(PlayerProfiles.ModdedId, game, [game], default));
                    reopened.Mount(PlayerProfiles.BaseId, game, [game], default);
                }
                Expect<InvalidOperationException>(() => profiles.Delete(PlayerProfiles.ModdedId));
                Check(File.Exists(privateSave) && File.Exists(Path.Combine(privateDirectory, "save-review.json")),
                    "Regular profile actions can discard Modded Joey recovery data.");
                var beforeRetry = await File.ReadAllBytesAsync(privateSave);
                Expect<InvalidOperationException>(() => profiles.RetryModdedJoeySave(Path.Combine(root, "other")));
                Check(profiles.ModdedJoeySaveNeedsReview, "Another edited folder cleared the recovery block.");
                profiles.RetryModdedJoeySave(game.DiscoveryRoot);
                Check(!profiles.ModdedJoeySaveNeedsReview && Directory.EnumerateFiles(privateDirectory, "reviewed-*.json").Count() == 1
                    && beforeRetry.SequenceEqual(await File.ReadAllBytesAsync(privateSave))
                    && original.SequenceEqual(await File.ReadAllBytesAsync(live)), "Retry changed save bytes or lost recovery evidence.");
                using (lease.OpenGate())
                {
                    profiles.Mount(PlayerProfiles.ModdedId, game, [game], default);
                    Check(beforeRetry.SequenceEqual(await File.ReadAllBytesAsync(live)), "Retry did not mount the last usable Modded Joey save.");
                    Check(profiles.Recover([game]) is null, "Retry still reported a save problem.");
                }
            }
        });

        await run("all launch modes hold the shared collection lease until their fake session ends", async () =>
        {
            var folder = Path.Combine(fixtures, "shared-profile-session");
            var profiles = new TemporaryCollectionService(Path.Combine(folder, "profiles"), hasRunningGames: () => false);
            var firstRunner = new FakeRunner();
            var secondRunner = new FakeRunner();
            var first = new GameSessionService(Path.Combine(folder, "first"), firstRunner, temporaryCollections: profiles);
            await using var second = new GameSessionService(Path.Combine(folder, "second"), secondRunner, temporaryCollections: profiles);
            try
            {
                Check((await first.LaunchAsync(game, new LauncherSettings())).Success, "First synthetic session failed.");
                var blocked = await second.LaunchAsync(game, new LauncherSettings());
                Check(!blocked.Success && secondRunner.Starts == 0, "Another launcher bypassed the shared session lease.");
                try { await profiles.SetEnabledAsync(false, [game]); throw new Exception("A live session allowed a profile transition."); }
                catch (InvalidOperationException) { }
                firstRunner.Process.Complete();
                await first.DisposeAsync();
                Check((await second.LaunchAsync(game, new LauncherSettings())).Success, "Completed session retained its lease.");
                secondRunner.Process.Complete();
            }
            finally { await first.DisposeAsync(); }
        });

        await run("tracking cancellation never restores temporary cards underneath a still-running fake game", async () =>
        {
            var folder = Path.Combine(fixtures, "temporary-session-disposal");
            var temporaryGame = Installation(folder, "game", "yugi");
            File.Delete(temporaryGame.DataPath);
            CollectionFixtures.WriteArchive(temporaryGame.DataPath);
            var save = Path.Combine(folder, "system.dat");
            var original = CollectionFixtures.Save([(CollectionFixtures.Slot(1), (byte)2)]);
            await File.WriteAllBytesAsync(save, original);
            var runner = new FakeRunner();
            var profiles = new TemporaryCollectionService(Path.Combine(folder, "vault"), new CardCollectionReader(_ => [save]),
                () => runner.Starts > 0 && !runner.Process.Completed);
            await profiles.SetEnabledAsync(true, [temporaryGame]);
            var unlocked = await File.ReadAllBytesAsync(save);
            var session = new GameSessionService(Path.Combine(folder, "tracking"), runner, temporaryCollections: profiles);
            Check((await session.LaunchAsync(temporaryGame, new LauncherSettings())).Success, "Temporary synthetic session failed.");
            await session.DisposeAsync();
            Check(!runner.Process.Completed && (await profiles.ReadStateAsync()).Enabled, "Tracking cancellation ended the game or temporary profile.");
            Check((await File.ReadAllBytesAsync(save)).SequenceEqual(unlocked), "Tracking cancellation restored a save under a live game.");
            try { await profiles.SetEnabledAsync(false, [temporaryGame]); throw new Exception("OS game guard was bypassed after tracking disposal."); }
            catch (InvalidOperationException) { }
            runner.Process.Complete();
            await profiles.SetEnabledAsync(false, [temporaryGame]);
            Check((await File.ReadAllBytesAsync(save)).SequenceEqual(original), "Original was not restored after the actual fake exit.");
        });
    }

    private static GameInstallation Installation(string fixtures, string name, string id)
    {
        var folder = Path.Combine(fixtures, name);
        Directory.CreateDirectory(folder);
        var executable = Path.Combine(folder, GameCatalog.Get(id).ExecutableName);
        var data = Path.Combine(folder, "data.dat");
        var voice = Path.Combine(folder, "Voice.dat");
        // These are inert marker files for launch-plan tests with a fake process runner only.
        foreach (var path in new[] { executable, data, voice }) File.WriteAllText(path, "Launcher test marker; never execute.");
        return new(id, executable, data, voice, folder);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private sealed class FakeRunner(bool failStart = false) : IGameProcessRunner
    {
        public int Starts { get; private set; }
        public ProcessStartInfo? Plan { get; private set; }
        public FakeProcess Process { get; } = new();
        public IGameProcess Start(ProcessStartInfo startInfo)
        {
            Starts++;
            if (failStart) throw new System.ComponentModel.Win32Exception("Synthetic process start failure.");
            Plan = startInfo;
            return Process;
        }
    }

    private sealed class FakeProcess : IGameProcess
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Completed => completion.Task.IsCompleted;
        public bool Disposed { get; private set; }
        public void Complete() => completion.TrySetResult();
        public Task WaitForExitAsync(CancellationToken cancellationToken) => completion.Task.WaitAsync(cancellationToken);
        public void Dispose() => Disposed = true;
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref ticks, elapsed.Ticks);
    }
}
