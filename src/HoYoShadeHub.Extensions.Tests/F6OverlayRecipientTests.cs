using System.IO.Compression;
using System.Text.Json;
using HoYoShadeHub.Extensions.Games;
using HoYoShadeHub.Extensions.ReShade;
using HoYoShadeHub.Extensions.Services;

namespace HoYoShadeHub.Extensions.Tests;

internal static class F6OverlayRecipientTests
{
    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "f6-overlay-recipient-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await TestRepeatImportPreservesActiveOwnerAsync(Path.Combine(root, "repeat-owner"));
            TestPortableModsFallbackAndOwnership(Path.Combine(root, "portable-mods"));
            await TestAzurStoreMissingAndAmbiguityAsync(Path.Combine(root, "azur-store"));
        }
        finally
        {
            HysxUtil.TryDeleteDirectory(root);
        }
    }

    private static async Task TestRepeatImportPreservesActiveOwnerAsync(string root)
    {
        string zip = Path.Combine(root, "overlay.zip");
        Directory.CreateDirectory(root);
        CreateF6OverlayZip(zip, templateMarker: "TemplateIni=1");

        string opti = Path.Combine(root, "OptiScaler");
        string shade = Path.Combine(root, "HoYoShade");
        string modules = Path.Combine(root, "Modules");
        string cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(shade);

        var installer = new LocalPackageInstaller(opti, Path.Combine(shade, "reshade-shaders", "Addons"), modules,
            shadeRoot: shade, cacheRoot: cache, launcherVersion: "1.5.0", gameStorePath: null);

        // First import initializes F6/v5.3/OptiScaler.ini
        var first = await installer.InstallAsync(zip, LocalPackageKind.Overlay);
        Check(first.GamePackReplaced, "First import should place gamepacks");
        string build = Path.Combine(opti, "F6", "v5.3");
        string mainIni = Path.Combine(build, "OptiScaler.ini");
        Check(File.Exists(mainIni), "First import must initialize main OptiScaler.ini");
        Check(File.ReadAllText(mainIni).Contains("TemplateIni=1", StringComparison.Ordinal), "Initialized main INI should come from template");

        // Activate hkrpg_bilibili with distinct user-configured profile
        string ownerKey = "hkrpg_bilibili";
        string ownerProfile = OptiScalerProfiles.ProfilePath(build, ownerKey);
        string ownerContent = "[Custom]\r\nOwnerMarker=hkrpg_active\r\n";
        Check(OptiScalerProfiles.TryWriteProfile(build, ownerKey, ownerContent), "Failed to write owner profile");
        Check(OptiScalerProfiles.Activate(build, ownerKey), "Failed to activate owner profile");
        Check(OptiScalerProfiles.RuntimeOwner(build) == ownerKey, "Owner should be hkrpg_bilibili");

        byte[] mainBefore = File.ReadAllBytes(mainIni);
        byte[] profileBefore = File.ReadAllBytes(ownerProfile);
        byte[] baselineBefore = File.ReadAllBytes(Path.Combine(build, OptiScalerProfiles.RuntimeBaselineFileName));

        // Re-import overlay with a DIFFERENT template marker and cancel confirmation (do not run game actions)
        string zip2 = Path.Combine(root, "overlay-v2.zip");
        CreateF6OverlayZip(zip2, templateMarker: "TemplateIni=2_MUST_NOT_OVERWRITE");
        var second = await installer.InstallAsync(zip2, LocalPackageKind.Overlay);
        Check(second.GamePackReplaced, "Second import should succeed");

        Check(File.ReadAllBytes(mainIni).SequenceEqual(mainBefore), "Repeat import polluted active main OptiScaler.ini");
        Check(File.ReadAllBytes(ownerProfile).SequenceEqual(profileBefore), "Repeat import modified owner profile");
        Check(File.ReadAllBytes(Path.Combine(build, OptiScalerProfiles.RuntimeBaselineFileName)).SequenceEqual(baselineBefore),
            "Repeat import modified runtime baseline");
        Check(OptiScalerProfiles.RuntimeOwner(build) == ownerKey, "Repeat import changed runtime owner");
        var collected = OptiScalerProfiles.CollectRuntimeChangesChecked(build);
        Check(collected.Status == OptiScalerProfiles.CollectionStatus.Unchanged && collected.Owner == ownerKey,
            $"Expected Unchanged for {ownerKey}, got {collected.Status}/{collected.Owner}");
    }

    private static void TestPortableModsFallbackAndOwnership(string root)
    {
        string library = Path.Combine(root, "OptiScaler");
        string build = Path.Combine(library, "F6", "v5.3");
        Directory.CreateDirectory(Path.Combine(build, "MiCore", "SRMI"));
        File.WriteAllText(Path.Combine(build, "MiCore", "SRMI", "d3dx.ini"), "; srmi core");
        Directory.CreateDirectory(Path.Combine(build, "MiCore", "ZZMI"));
        File.WriteAllText(Path.Combine(build, "MiCore", "ZZMI", "d3dx.ini"), "; zzmi core");

        string starRailExe = Path.Combine(root, "Games", "StarRail.exe");
        string zzzExe = Path.Combine(root, "Games", "ZenlessZoneZero.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(starRailExe)!);
        File.WriteAllText(starRailExe, "placeholder");
        File.WriteAllText(zzzExe, "placeholder");

        string expectedSrManaged = Path.Combine(root, "F6-Mods", "hkrpg_bilibili");
        string otherGameManaged = Path.Combine(root, "F6-Mods", "hk4e_cn");
        string randomOtherMods = Path.Combine(root, "RandomOther", "Mods");
        string coreDir = Path.Combine(root, "InvalidCore");
        Directory.CreateDirectory(otherGameManaged);
        Directory.CreateDirectory(randomOtherMods);
        Directory.CreateDirectory(coreDir);
        File.WriteAllText(Path.Combine(coreDir, "d3dx.ini"), "; core");

        string srProfile = OptiScalerProfiles.ProfilePath(build, "hkrpg_bilibili");
        Directory.CreateDirectory(Path.GetDirectoryName(srProfile)!);

        // Case 1: Invalid Core directory + another game's F6-Mods + arbitrary Mods -> must NOT throw or reuse; must fall back to F6-Mods/hkrpg_bilibili
        File.WriteAllText(srProfile,
            $"[F6MI]\r\nModsRoot={coreDir}\r\n[GIMI]\r\nScanRoot={otherGameManaged}\r\nModsRoot={randomOtherMods}\r\n");
        var ini1 = CreatePortableTemplate();
        F6PortableMods.Bind(ini1, "hkrpg_bilibili", starRailExe, build, library, Path.Combine(root, "missing-rocket.ini"));
        Check(SamePath(ini1.GetValue("F6MI", "ModsRoot"), expectedSrManaged),
            "Expected fallback to F6-Mods/hkrpg_bilibili, got: " + ini1.GetValue("F6MI", "ModsRoot"));
        Check(SamePath(ini1.GetValue("GIMI", "ModsRoot"), expectedSrManaged), "GIMI/ModsRoot should match managed dir");
        Check(SamePath(ini1.GetValue("GIMI", "ScanRoot"), expectedSrManaged), "GIMI/ScanRoot should match managed dir");
        Check(SamePath(ini1.GetValue("GIMI", "NamespaceRoot"), expectedSrManaged), "GIMI/NamespaceRoot should match managed dir");

        // Case 2: Valid ZZMI/Mods reused for nap_cn, while GIMI/Mods is rejected for nap_cn
        string xxmiRoot = Path.Combine(root, "XXMI");
        string zzmiInstance = Path.Combine(xxmiRoot, "ZZMI");
        string zzmiMods = Path.Combine(zzmiInstance, "Mods");
        Directory.CreateDirectory(zzmiMods);
        File.WriteAllText(Path.Combine(zzmiInstance, "d3dx.ini"), "; zzmi");

        string gimiInstance = Path.Combine(xxmiRoot, "GIMI");
        string gimiMods = Path.Combine(gimiInstance, "Mods");
        Directory.CreateDirectory(gimiMods);
        File.WriteAllText(Path.Combine(gimiInstance, "d3dx.ini"), "; gimi");

        string napProfile = OptiScalerProfiles.ProfilePath(build, "nap_cn");
        File.WriteAllText(napProfile, $"[F6MI]\r\nModsRoot={gimiMods}\r\n[GIMI]\r\nScanRoot={zzmiMods}\r\n");
        var ini2 = CreatePortableTemplate();
        F6PortableMods.Bind(ini2, "nap_cn", zzzExe, build, library, null);
        Check(SamePath(ini2.GetValue("F6MI", "ModsRoot"), zzmiMods),
            "Expected valid ZZMI/Mods to be reused after rejecting GIMI/Mods, got: " + ini2.GetValue("F6MI", "ModsRoot"));

        // Case 3: Previous profile pointing to same game's own F6-Mods/<game> is reused
        File.WriteAllText(srProfile, $"[F6MI]\r\nModsRoot={expectedSrManaged}\r\n");
        var ini3 = CreatePortableTemplate();
        F6PortableMods.Bind(ini3, "hkrpg_bilibili", starRailExe, build, library, null);
        Check(SamePath(ini3.GetValue("F6MI", "ModsRoot"), expectedSrManaged), "Own F6-Mods dir should be reused");
    }

    private static async Task TestAzurStoreMissingAndAmbiguityAsync(string root)
    {
        Directory.CreateDirectory(root);
        string zip = Path.Combine(root, "overlay.zip");
        CreateF6OverlayZip(zip, templateMarker: "TemplateIni=1");

        // Case A: null gameStorePath -> skips Azur, imports other 3 games
        await VerifyAzurSkippedAsync(Path.Combine(root, "null-store"), zip, storePath: null);

        // Case B: nonexistent gameStorePath -> skips Azur, imports other 3 games
        await VerifyAzurSkippedAsync(Path.Combine(root, "missing-store"), zip, storePath: Path.Combine(root, "does-not-exist.json"));

        // Case C: empty store -> skips Azur, imports other 3 games
        string emptyStorePath = Path.Combine(root, "empty-games.json");
        Check(new GameEntryStore().Save(emptyStorePath, out _), "Failed to save empty store");
        await VerifyAzurSkippedAsync(Path.Combine(root, "empty-store"), zip, storePath: emptyStorePath);

        // Case D: two matching AzurPromilia.exe -> rejected BEFORE writing to destinations
        string ambigRoot = Path.Combine(root, "ambiguous");
        string exe1 = Path.Combine(ambigRoot, "A", "AzurPromilia.exe");
        string exe2 = Path.Combine(ambigRoot, "B", "AzurPromilia.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(exe2)!);
        File.WriteAllText(exe1, "p1");
        File.WriteAllText(exe2, "p2");
        string ambigStorePath = Path.Combine(ambigRoot, "games.json");
        var ambigStore = new GameEntryStore();
        ambigStore.Games.Add(new GameEntryRecord { Id = GameEntry.MakeExeId(exe1), IsCustom = true, ExePath = exe1 });
        ambigStore.Games.Add(new GameEntryRecord { Id = GameEntry.MakeExeId(exe2), IsCustom = true, ExePath = exe2 });
        Check(ambigStore.Save(ambigStorePath, out _), "Failed to save ambiguous store");
        await VerifyAzurRejectedBeforeWriteAsync(Path.Combine(ambigRoot, "install"), zip, ambigStorePath);

        // Case E: duplicate CustomBizValue ID -> rejected BEFORE writing to destinations
        string dupRoot = Path.Combine(root, "duplicate-id");
        string dupExe = Path.Combine(dupRoot, "C", "AzurPromilia.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(dupExe)!);
        File.WriteAllText(dupExe, "p3");
        string dupStorePath = Path.Combine(dupRoot, "games.json");
        var dupStore = new GameEntryStore();
        string dupId = GameEntry.MakeExeId(dupExe);
        dupStore.Games.Add(new GameEntryRecord { Id = dupId, IsCustom = true, ExePath = dupExe });
        dupStore.Games.Add(new GameEntryRecord { Id = dupId, IsCustom = true, ExePath = Path.Combine(dupRoot, "other.exe") });
        Check(dupStore.Save(dupStorePath, out _), "Failed to save duplicate-id store");
        await VerifyAzurRejectedBeforeWriteAsync(Path.Combine(dupRoot, "install"), zip, dupStorePath);

        // Case F: single valid AzurPromilia.exe -> rebinds selector to CustomBizValue
        string okRoot = Path.Combine(root, "single-azur");
        string okExe = Path.Combine(okRoot, "Azur", "AzurPromilia.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(okExe)!);
        File.WriteAllText(okExe, "ok");
        string okStorePath = Path.Combine(okRoot, "games.json");
        var okEntry = new GameEntry(GameEntry.MakeExeId(okExe), "Azur") { ExePath = okExe, IsCustom = true };
        var okStore = new GameEntryStore();
        okStore.Games.Add(new GameEntryRecord { Id = okEntry.Id, IsCustom = true, ExePath = okExe });
        Check(okStore.Save(okStorePath, out _), "Failed to save single-azur store");
        string okOpti = Path.Combine(okRoot, "OptiScaler");
        string okShade = Path.Combine(okRoot, "HoYoShade");
        string okCache = Path.Combine(okRoot, "cache");
        Directory.CreateDirectory(okShade);
        var okInstaller = new LocalPackageInstaller(okOpti, Path.Combine(okShade, "reshade-shaders", "Addons"), Path.Combine(okRoot, "Modules"),
            shadeRoot: okShade, cacheRoot: okCache, launcherVersion: "1.5.0", gameStorePath: okStorePath);
        var okResult = await okInstaller.InstallAsync(zip, LocalPackageKind.Overlay);
        Check(okResult.GamePackGameHints?.Contains(okEntry.CustomBizValue) == true, "Single Azur should rebind to CustomBizValue");
        Check(okResult.GamePackGameHints?.Count == 4, "All 4 gamepacks should be placed");
    }

    private static async Task VerifyAzurSkippedAsync(string root, string zip, string? storePath)
    {
        string opti = Path.Combine(root, "OptiScaler");
        string shade = Path.Combine(root, "HoYoShade");
        string cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(shade);
        var installer = new LocalPackageInstaller(opti, Path.Combine(shade, "reshade-shaders", "Addons"), Path.Combine(root, "Modules"),
            shadeRoot: shade, cacheRoot: cache, launcherVersion: "1.5.0", gameStorePath: storePath);
        var result = await installer.InstallAsync(zip, LocalPackageKind.Overlay);
        Check(result.GamePackReplaced, "Other 3 games should be placed when Azur is skipped");
        Check(result.GamePackGameHints is { Count: 3 } &&
              result.GamePackGameHints.Contains("hk4e") &&
              result.GamePackGameHints.Contains("hkrpg") &&
              result.GamePackGameHints.Contains("nap"),
            "Expected exactly hk4e, hkrpg, nap when Azur is skipped");
        Check(result.Details.Any(d => d.Contains("未定位蓝色星原", StringComparison.Ordinal)),
            "Expected detail noting Azur was skipped");
    }

    private static async Task VerifyAzurRejectedBeforeWriteAsync(string root, string zip, string storePath)
    {
        string opti = Path.Combine(root, "OptiScaler");
        string shade = Path.Combine(root, "HoYoShade");
        string cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(shade);
        var installer = new LocalPackageInstaller(opti, Path.Combine(shade, "reshade-shaders", "Addons"), Path.Combine(root, "Modules"),
            shadeRoot: shade, cacheRoot: cache, launcherVersion: "1.5.0", gameStorePath: storePath);
        bool rejected = false;
        try
        {
            await installer.InstallAsync(zip, LocalPackageKind.Overlay);
        }
        catch (InvalidDataException)
        {
            rejected = true;
        }
        Check(rejected, "Ambiguous or duplicate Azur registration must throw InvalidDataException");
        Check(!Directory.Exists(Path.Combine(opti, "F6", "v5.3")) && !Directory.Exists(Path.Combine(cache, "games")),
            "Rejected Azur import must not write to install destinations");
    }

    private static IniDocument CreatePortableTemplate() => IniDocument.LoadFromText(
        "[GIMI]\r\nIni=\r\nModsRoot=${F6_MODS}\r\nScanRoot=${F6_MODS}\r\nNamespaceRoot=${F6_MODS}\r\nHostRoot=${F6_CORE}\r\n[F6MI]\r\nModsRoot=${F6_MODS}\r\n");

    private static void CreateF6OverlayZip(string path, string templateMarker)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var payloadFiles = new Dictionary<string, string>
        {
            ["OptiScaler/F6/v5.3/OptiScaler.dll"] = "optiscaler-dll-fixture",
            ["OptiScaler/F6/v5.3/F6Mod.asi"] = "f6mod-asi-fixture",
            ["OptiScaler/F6/v5.3/MiCore/GIMI/d3dx.ini"] = "; gimi",
            ["OptiScaler/F6/v5.3/MiCore/SRMI/d3dx.ini"] = "; srmi",
            ["OptiScaler/F6/v5.3/MiCore/ZZMI/d3dx.ini"] = "; zzmi",
            ["OptiScaler/F6/v5.3/OptiScaler.ini"] = "[Plugins]\r\nPath=auto\r\n" + templateMarker + "\r\n",
            ["GamePack/V4/auto.json"] = "{\"actions\":[]}",
            ["GamePack/V4/hk4e/auto.json"] = "{\"actions\":[]}",
            ["GamePack/hkrpg/auto.json"] = "{\"actions\":[]}",
            ["GamePack/nap/auto.json"] = "{\"actions\":[]}",
        };
        var manifestFiles = payloadFiles.Select(pair =>
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(pair.Value);
            return new { path = pair.Key, size = bytes.Length, sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) };
        }).ToArray();
        var entries = new Dictionary<string, string>(payloadFiles)
        {
            ["filelist.json"] = JsonSerializer.Serialize(new
            {
                hysxOverlay = 1,
                name = "F6 v5.3 test overlay",
                version = "test",
                requiresBundledMi = true,
                requiresF6ModAsi = true,
                minLauncherVersion = "1.5.0",
                optiscaler = new { sourceId = "F6", version = "v5.3", select = false },
                targets = new[] { new { from = "OptiScaler", to = "optiscaler" } },
                gamePacks = new[]
                {
                    new { game = "exe:AzurPromilia.exe", path = "GamePack/V4" },
                    new { game = "hk4e", path = "GamePack/V4/hk4e" },
                    new { game = "hkrpg", path = "GamePack/hkrpg" },
                    new { game = "nap", path = "GamePack/nap" },
                },
                files = manifestFiles,
            }),
        };
        foreach ((string name, string content) in entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
        }
    }

    private static bool SamePath(string? a, string? b)
        => string.Equals(a?.Trim().TrimEnd('\\', '/'), b?.Trim().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
