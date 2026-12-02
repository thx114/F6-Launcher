using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using HoYoShadeHub.Core.HoYoPlay;
using HoYoShadeHub.Extensions.Dlls;
using HoYoShadeHub.Extensions.Games;
using HoYoShadeHub.Extensions.ReShade;
using HoYoShadeHub.Extensions.Services;

const string buildId = "F6/v5.3";
const string pluginHash = "A9B1C01727FA72763BEF8F604E44EC165CE1C98272DE00719572B766A11CF28F";
const string expectedOverlayHash = "59CF19145055E3CE91E9811111E862AE67E7C01CBA93591C589C57811F32079B";
const string v4Hash = "094D2B0E28EEB65A4250F99EEE8230B1BC9BEFCB459331E569DDB76B26BCC6CB";
string root = Path.GetFullPath(args[0]);
string overlay = Path.GetFullPath(args[1]);
string receiptPath = Path.GetFullPath(args[2]);
bool legacy = args.ElementAtOrDefault(3) == "legacy";
Require(Hash(overlay) == expectedOverlayHash, "Unexpected overlay ZIP");
string cache = Path.Combine(root, "cache");
string opti = Path.Combine(root, "OptiScaler");
string shade = Path.Combine(root, "HoYoShade");
string modules = Path.Combine(root, "Modules");
string gameStorePath = GameEntryStore.GetDefaultPath(root);
string build = Path.Combine(opti, "F6", "v5.3");
string plugin = Path.Combine(build, "plugins", "MFGUnlocker.asi");
Require(!File.Exists(gameStorePath) && !Directory.Exists(cache) && !Directory.Exists(opti) && !Directory.Exists(modules), "Receiver is not clean");
Environment.SetEnvironmentVariable("HYSHADE_PORTABLE_LOCAL", "1");
Environment.SetEnvironmentVariable("HYSX_ROCKET_CONFIG", Path.Combine(root, "no-rocket-config.ini"));
Environment.SetEnvironmentVariable("TEMP", Path.Combine(root, ".cache", "temp"));
Environment.SetEnvironmentVariable("TMP", Environment.GetEnvironmentVariable("TEMP"));
Directory.CreateDirectory(Environment.GetEnvironmentVariable("TEMP")!);
Directory.CreateDirectory(shade);
File.WriteAllText(Path.Combine(root, "config.ini"), "UserDataFolder=" + root + Environment.NewLine);

GameEntry CreateEntry(string directory, string executable, string? biz = null)
{
    string location = Path.Combine(root, "Games", directory, executable);
    Directory.CreateDirectory(Path.GetDirectoryName(location)!);
    File.WriteAllText(location, "Non-executable fixture placeholder; never launched.");
    return new GameEntry(biz is null ? GameEntry.MakeExeId(location) : GameEntry.MakeBizId(biz), directory)
    {
        ExePath = location,
        IsCustom = biz is null,
    };
}

var azur = CreateEntry("蓝原路径 " + Path.GetFileName(root), "AzurPromilia.exe");
var store = new GameEntryStore();
store.Games.Add(new GameEntryRecord { Id = azur.Id, IsCustom = true, ExePath = azur.ExePath });
Require(store.Save(gameStorePath, out string? storeError), "Cannot save fixture registry: " + storeError);

if (legacy)
{
    try
    {
        await InstallLegacy();
        throw new Exception("Old Full accepted corrected overlay");
    }
    catch (InvalidDataException exception)
    {
        Require(exception.Message.Contains("exe:AzurPromilia.exe", StringComparison.Ordinal), "Old rejection is not about selector: " + exception);
        Require(!Directory.Exists(build) && !Directory.Exists(Path.Combine(cache, "games")) && !Directory.Exists(modules), "Old Full wrote install destinations");
        WriteReceipt(new { legacy, rejectedSelector = exception.Message, destinationsUnchanged = true });
    }
    return;
}

string app = AppContext.BaseDirectory;
var assembly = Assembly.LoadFrom(Path.Combine(app, "F6Launcher.dll"));
var cfg = assembly.GetType("HoYoShadeHub.AppConfig", throwOnError: true)!;
object? GetConfig(string name) => cfg.GetProperty(name, BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
Require((bool)GetConfig("IsPortable")! && (bool)GetConfig("IsPortableLocal")!, "Launcher did not enter local portable mode");
Require(Equals(GetConfig("UserDataFolder"), root) && Equals(GetConfig("CacheRoot"), cache) && Equals(GetConfig("OptiScalerRootPath"), opti), "Launcher paths escaped the isolated receiver");
Require(Equals(Path.GetDirectoryName((string)GetConfig("ConfigPath")!), root), "Configuration escaped isolated receiver");
Require(Equals(Path.GetDirectoryName((string)GetConfig("CacheFolder")!), root), "Application cache escaped isolated receiver");

var runner = assembly.GetType("HoYoShadeHub.Features.Plugins.LauncherActionRunner", throwOnError: true)!;
var actionContext = assembly.GetType("HoYoShadeHub.Features.Plugins.LauncherActionContext", throwOnError: true)!;
var games = new[]
{
    ("hk4e_cn", CreateEntry("原神", "YuanShen.exe", "hk4e_cn"), "GIMI"),
    ("hkrpg_bilibili", CreateEntry("崩铁", "StarRail.exe", "hkrpg_bilibili"), "SRMI"),
    ("nap_cn", CreateEntry("绝区零", "ZenlessZoneZero.exe", "nap_cn"), "ZZMI"),
    (azur.CustomBizValue, azur, (string?)null),
};

var rounds = new List<object>();
var edgeChecks = new Dictionary<string, object>();
for (int round = 1; round <= 2; round++)
{
    byte[]? mainBeforeRepeat = null;
    byte[]? ownerProfileBeforeRepeat = null;
    byte[]? baselineBeforeRepeat = null;
    string? presetBeforeRepeat = null;
    string? followBeforeRepeat = null;
    const string ownerGame = "hkrpg_bilibili";
    if (round == 2)
    {
        // Activate hkrpg_bilibili as current runtime owner with a distinct marker, then re-import and verify cancelled confirmation leaves everything untouched.
        string ownerProfilePath = OptiScalerProfiles.ProfilePath(build, ownerGame);
        string updatedOwner = File.ReadAllText(ownerProfilePath) + "\r\n; owner-preserved-across-repeat-import\r\n";
        Require(OptiScalerProfiles.TryWriteProfile(build, ownerGame, updatedOwner), "Cannot seed owner profile before repeat import");
        Require(OptiScalerProfiles.Activate(build, ownerGame), "Cannot activate owner before repeat import");
        Require(OptiScalerProfiles.RuntimeOwner(build) == ownerGame, "Expected hkrpg_bilibili as runtime owner");
        mainBeforeRepeat = File.ReadAllBytes(Path.Combine(build, "OptiScaler.ini"));
        ownerProfileBeforeRepeat = File.ReadAllBytes(ownerProfilePath);
        baselineBeforeRepeat = File.ReadAllBytes(Path.Combine(build, OptiScalerProfiles.RuntimeBaselineFileName));
        var getValue = cfg.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == "GetValue" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2)
            .MakeGenericMethod(typeof(string));
        presetBeforeRepeat = (string?)getValue.Invoke(null, [string.Empty, $"opti_preset_{ownerGame}_{buildId}"]);
        followBeforeRepeat = (string?)getValue.Invoke(null, [string.Empty, $"opti_preset_follow_{ownerGame}"]);
    }

    var installer = new LocalPackageInstaller(opti, Path.Combine(shade, "reshade-shaders", "Addons"), modules,
        shadeRoot: shade, cacheRoot: cache, launcherVersion: "1.5.0", gameStorePath: gameStorePath);
    var result = await installer.InstallAsync(overlay, LocalPackageKind.Overlay);
    Require(result.GamePackReplaced && result.GamePackGameHints?.Contains(azur.CustomBizValue) == true, "Azur selector did not rebind: " + result.Summary);
    Require(Hash(plugin) == pluginHash, "Offline MFG ASI missing or wrong");
    AssertPlugins(IniDocument.Load(Path.Combine(build, "OptiScaler.ini")));

    if (round == 2)
    {
        // Simulate user cancelling confirmation: main INI, owner, baseline, original profile, and preset selection must remain byte-identical.
        string ownerProfilePath = OptiScalerProfiles.ProfilePath(build, ownerGame);
        Require(File.ReadAllBytes(Path.Combine(build, "OptiScaler.ini")).SequenceEqual(mainBeforeRepeat!), "Repeat import polluted active main OptiScaler.ini");
        Require(File.ReadAllBytes(ownerProfilePath).SequenceEqual(ownerProfileBeforeRepeat!), "Repeat import modified owner profile");
        Require(File.ReadAllBytes(Path.Combine(build, OptiScalerProfiles.RuntimeBaselineFileName)).SequenceEqual(baselineBeforeRepeat!), "Repeat import modified runtime baseline");
        Require(OptiScalerProfiles.RuntimeOwner(build) == ownerGame, "Repeat import changed runtime owner");
        var collected = OptiScalerProfiles.CollectRuntimeChangesChecked(build);
        Require(collected.Status == OptiScalerProfiles.CollectionStatus.Unchanged && collected.Owner == ownerGame,
            $"Repeat import broke owner collection state: {collected.Status}/{collected.Owner}");
        var getValue = cfg.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == "GetValue" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2)
            .MakeGenericMethod(typeof(string));
        Require((string?)getValue.Invoke(null, [string.Empty, $"opti_preset_{ownerGame}_{buildId}"]) == presetBeforeRepeat, "Repeat import changed preset selection");
        Require((string?)getValue.Invoke(null, [string.Empty, $"opti_preset_follow_{ownerGame}"]) == followBeforeRepeat, "Repeat import changed follow selection");
        Console.WriteLine($"PASS repeat-import cancel-confirm preserved owner {ownerGame}");
        edgeChecks["repeatImportCancelConfirm"] = new { ownerGame, mainUnchanged = true, profileUnchanged = true, baselineUnchanged = true, selectionUnchanged = true };

        // Seed invalid legacy Mods candidates (Core dir + another game's F6-Mods) in hkrpg_bilibili profile to verify safe fallback during round 2.
        string badCore = Path.Combine(root, "BadLegacyCore");
        Directory.CreateDirectory(badCore);
        File.WriteAllText(Path.Combine(badCore, "d3dx.ini"), "; invalid core dir");
        string crossGameMods = Path.Combine(root, "F6-Mods", "hk4e_cn");
        var seededIni = IniDocument.Load(ownerProfilePath);
        seededIni.SetValue("F6MI", "ModsRoot", badCore);
        seededIni.SetValue("GIMI", "ScanRoot", crossGameMods);
        seededIni.Save(ownerProfilePath);
        Require(OptiScalerProfiles.Activate(build, ownerGame), "Cannot re-activate seeded legacy-mods profile");
    }

    Console.WriteLine($"PASS receiver {Path.GetFileName(root)} install {round} {azur.CustomBizValue}");
    var gameResults = new List<object>();
    foreach (var (gameKey, entry, importer) in games)
    {
        GameId game = entry.IsCustom
            ? new GameId { Id = entry.CustomBizValue, GameBiz = entry.CustomBiz }
            : GameId.FromGameBiz(gameKey)!;
        int migrated = PackPendingMigration.PlaceMatching(cache, gameKey);
        Require(round == 1 ? migrated == 1 : migrated == 0, $"Unexpected pending migration count for {gameKey} on round {round}: {migrated}");
        string pack = GameAddonPack.PackDirectory(cache, gameKey);
        var steps = PackAutoActionFile.Load(pack).Single().Steps;
        var context = Activator.CreateInstance(actionContext)!;
        actionContext.GetProperty("GameId")!.SetValue(context, game);
        actionContext.GetProperty("GameBiz")!.SetValue(context, game.GameBiz);
        actionContext.GetProperty("Entry")!.SetValue(context, entry);
        actionContext.GetProperty("PackRoot")!.SetValue(context, pack);
        var actions = new List<string>();
        foreach (var step in steps)
        {
            string? method = step.Action switch
            {
                "import_opt_config_with_asi" => "ImportOptConfigWithAsi",
                "set_opt_build" => "SetOptiScalerBuild",
                "set_opt_config" => "SetOptConfig",
                "set_opt_nr" => "SetOptNrAsync",
                _ => null,
            };
            if (method is null) continue;
            object? output = runner.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [step, context]);
            string summary = output is Task<string> asynchronous ? await asynchronous : (string)output!;
            Require(!string.IsNullOrWhiteSpace(summary) && !summary.StartsWith('✗'), $"{gameKey} {step.Action}: {summary}");
            actions.Add(summary);
        }
        Require(actions.Count == 5, $"Unexpected executed action count for {gameKey}");

        string profilePath = OptiScalerProfiles.ProfilePath(build, gameKey);
        var profile = IniDocument.Load(profilePath);
        AssertPlugins(profile);
        string mods = Path.Combine(root, "F6-Mods", gameKey);
        Require(Directory.Exists(mods), $"Missing receiver Mods root {mods}");
        Require(profile.GetValue("GIMI", "Ini") == "", "Unexpected enabled receiver mod");
        if (importer is not null)
        {
            Require(PathValue(profile.GetValue("F6MI", "ModsRoot")) == PathValue(mods), $"Incorrect F6MI Mods root {gameKey}");
            Require(File.Exists(Path.Combine(build, "MiCore", importer, "d3dx.ini")), $"Bundled core missing {gameKey}");
        }
        Require(!File.ReadAllText(profilePath).Contains("${F6_", StringComparison.Ordinal), "Unbound placeholder in installed profile");

        bool useV4 = gameKey == "hk4e_cn" || entry.IsCustom;
        string runtime = NrRuntimeLibrary.OptiDirectory(cache, gameKey, buildId);
        string actualNr = Path.Combine(runtime, NrRuntimeLibrary.FileName);
        string sourceNr = useV4
            ? NrRuntimeLibrary.VersionFile(cache, "原神v4_预设A_1080p5000")
            : Path.Combine(build, NrRuntimeLibrary.FileName);
        Require(HysxFileLink.AreHardLinked(actualNr, sourceNr), $"NR is not hardware cache hard link for {gameKey}");
        string actualNrHash = Hash(actualNr);
        Require(actualNrHash == (useV4 ? v4Hash : Hash(sourceNr)), $"NR hash mismatch for {gameKey}");
        Require(HysxFileLink.AreHardLinked(Path.Combine(runtime, "OptiScaler.dll"), Path.Combine(build, "OptiScaler.dll")), "OptiScaler cache identity mismatch");
        Require(HysxFileLink.AreHardLinked(Path.Combine(runtime, "F6Mod.asi"), Path.Combine(build, "F6Mod.asi")), "F6Mod load cache identity mismatch");
        AssertPlugins(IniDocument.Load(Path.Combine(runtime, "OptiScaler.ini")));
        Console.WriteLine($"PASS {gameKey} profile and {(useV4 ? "V4" : "build default")} NR {actualNrHash}");
        gameResults.Add(new { gameKey, exe = entry.ExePath, importer, profilePath, mods, runtime, nr = actualNrHash, useV4, actions });
    }
    rounds.Add(new { round, installerSummary = result.Summary, hints = result.GamePackGameHints, games = gameResults });
}

// Isolated edge cases on real overlay ZIP: no Azur, null gameStorePath, ambiguous Azur, duplicate Azur ID.
if (args.ElementAtOrDefault(3) == "接收端甲")
{
    edgeChecks["noAzurEmptyStore"] = await VerifySkippedAzurEdge(Path.Combine(root, "edge-no-azur"), createEmptyStore: true);
    edgeChecks["noAzurNullStorePath"] = await VerifySkippedAzurEdge(Path.Combine(root, "edge-null-store"), createEmptyStore: false);
    edgeChecks["ambiguousAzur"] = await VerifyRejectedAzurEdge(Path.Combine(root, "edge-ambiguous"), duplicateId: false);
    edgeChecks["duplicateAzurId"] = await VerifyRejectedAzurEdge(Path.Combine(root, "edge-duplicate-id"), duplicateId: true);
}

WriteReceipt(new
{
    root, overlay, overlayHash = expectedOverlayHash, azurExe = azur.ExePath, azurKey = azur.CustomBizValue,
    f6Launcher = Hash(assembly.Location), extensions = Hash(typeof(LocalPackageInstaller).Assembly.Location),
    pluginHash, buildDll = Hash(Path.Combine(build, "OptiScaler.dll")), buildAsi = Hash(Path.Combine(build, "F6Mod.asi")), rounds, edgeChecks,
});

async Task<object> VerifySkippedAzurEdge(string subRoot, bool createEmptyStore)
{
    string eOpti = Path.Combine(subRoot, "OptiScaler");
    string eShade = Path.Combine(subRoot, "HoYoShade");
    string eModules = Path.Combine(subRoot, "Modules");
    string eCache = Path.Combine(subRoot, "cache");
    Directory.CreateDirectory(eShade);
    string? eStore = null;
    if (createEmptyStore)
    {
        eStore = GameEntryStore.GetDefaultPath(subRoot);
        Require(new GameEntryStore().Save(eStore, out string? err), "Cannot save empty edge store: " + err);
    }
    var eInstaller = new LocalPackageInstaller(eOpti, Path.Combine(eShade, "reshade-shaders", "Addons"), eModules,
        shadeRoot: eShade, cacheRoot: eCache, launcherVersion: "1.5.0", gameStorePath: eStore);
    var eResult = await eInstaller.InstallAsync(overlay, LocalPackageKind.Overlay);
    Require(eResult.GamePackReplaced && eResult.GamePackGameHints?.Count == 3, "Expected 3 games when Azur skipped");
    Require(eResult.GamePackGameHints.Contains("hk4e") && eResult.GamePackGameHints.Contains("hkrpg") && eResult.GamePackGameHints.Contains("nap"),
        "Missing official game hints when Azur skipped");
    Require(Hash(Path.Combine(eOpti, "F6", "v5.3", "plugins", "MFGUnlocker.asi")) == pluginHash, "MFG hash mismatch in no-Azur edge");
    Console.WriteLine($"PASS edge {(createEmptyStore ? "empty-store" : "null-store")} skipped Azur and placed 3 games");
    return new { hints = eResult.GamePackGameHints, skippedDetail = eResult.Details.FirstOrDefault(d => d.Contains("未定位蓝色星原")) };
}

async Task<object> VerifyRejectedAzurEdge(string subRoot, bool duplicateId)
{
    string eOpti = Path.Combine(subRoot, "OptiScaler");
    string eShade = Path.Combine(subRoot, "HoYoShade");
    string eModules = Path.Combine(subRoot, "Modules");
    string eCache = Path.Combine(subRoot, "cache");
    Directory.CreateDirectory(eShade);
    string eStorePath = GameEntryStore.GetDefaultPath(subRoot);
    var eStore = new GameEntryStore();
    string exe1 = Path.Combine(subRoot, "Games", "A", "AzurPromilia.exe");
    Directory.CreateDirectory(Path.GetDirectoryName(exe1)!);
    File.WriteAllText(exe1, "placeholder");
    if (duplicateId)
    {
        string id = GameEntry.MakeExeId(exe1);
        eStore.Games.Add(new GameEntryRecord { Id = id, IsCustom = true, ExePath = exe1 });
        eStore.Games.Add(new GameEntryRecord { Id = id, IsCustom = true, ExePath = Path.Combine(subRoot, "Games", "B", "Other.exe") });
    }
    else
    {
        string exe2 = Path.Combine(subRoot, "Games", "B", "AzurPromilia.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe2)!);
        File.WriteAllText(exe2, "placeholder");
        eStore.Games.Add(new GameEntryRecord { Id = GameEntry.MakeExeId(exe1), IsCustom = true, ExePath = exe1 });
        eStore.Games.Add(new GameEntryRecord { Id = GameEntry.MakeExeId(exe2), IsCustom = true, ExePath = exe2 });
    }
    Require(eStore.Save(eStorePath, out string? err), "Cannot save rejected edge store: " + err);
    var eInstaller = new LocalPackageInstaller(eOpti, Path.Combine(eShade, "reshade-shaders", "Addons"), eModules,
        shadeRoot: eShade, cacheRoot: eCache, launcherVersion: "1.5.0", gameStorePath: eStorePath);
    string reason;
    try
    {
        await eInstaller.InstallAsync(overlay, LocalPackageKind.Overlay);
        throw new Exception("Expected Azur edge rejection");
    }
    catch (InvalidDataException ex)
    {
        reason = ex.Message;
    }
    Require(!Directory.Exists(Path.Combine(eOpti, "F6", "v5.3")) && !Directory.Exists(Path.Combine(eCache, "games")) && !Directory.Exists(eModules),
        "Rejected Azur edge wrote install destinations");
    Console.WriteLine($"PASS edge {(duplicateId ? "duplicate-id" : "ambiguous-azur")} rejected pre-write: {reason}");
    return new { rejected = reason, destinationsUnchanged = true };
}

Task<LocalPackageInstallResult> InstallLegacy()
{
    var type = typeof(LocalPackageInstaller);
    var constructor = type.GetConstructors().Single();
    object?[] options = [opti, Path.Combine(shade, "reshade-shaders", "Addons"), modules, null, shade, null, cache, "1.5.0"];
    Require(constructor.GetParameters().Length == options.Length, "Legacy Full installer is not legacy");
    var installer = (LocalPackageInstaller)constructor.Invoke(options);
    return installer.InstallAsync(overlay, LocalPackageKind.Overlay);
}

void AssertPlugins(IniDocument document)
{
    Require(PathValue(document.GetValue("Plugins", "Path")) == PathValue(Path.GetDirectoryName(plugin)), "MFG path is not recipient build/plugins");
    Require(string.Equals(document.GetValue("Plugins", "LoadAsiPlugins")?.Trim(), "true", StringComparison.OrdinalIgnoreCase), "ASI is disabled");
}

void WriteReceipt(object receipt) => File.WriteAllText(receiptPath, JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }));
static string? PathValue(string? value) => value?.Trim().TrimEnd('\\').ToUpperInvariant();
static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
