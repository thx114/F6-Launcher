using HoYoShadeHub.Extensions.Games;
using HoYoShadeHub.Extensions.ReShade;

namespace HoYoShadeHub.Extensions.Services;

public static class F6PortableMods
{
    public static void Bind(IniDocument ini, string game, string? exe, string build, string library, string? rocketConfig)
    {
        PackageTree.ValidateGame(game);
        const string marker = "${F6_MODS}";
        string? importer = game.Split('_')[0] switch { "hk4e" => "GIMI", "hkrpg" => "SRMI", "nap" => "ZZMI", _ => null };
        bool azur = game.StartsWith("custom_", StringComparison.Ordinal) && string.Equals(Path.GetFileName(exe), "AzurPromilia.exe", StringComparison.OrdinalIgnoreCase);
        if (importer is null && !azur) throw new InvalidDataException("不能将四游戏预设用于此游戏。");
        ModBackend backend = importer == "ZZMI" ? ModBackend.Xxmi : ModBackend.Rocket;
        string parent = Directory.GetParent(library)?.FullName ?? throw new InvalidDataException("无效的 Mods 安装根。");
        string managed = PackageTree.ResolveRelative(parent, "F6-Mods/" + game);
        var rocketMods = new Lazy<string?>(() => backend == ModBackend.Rocket ? ResolveRocketMods(game, exe, importer, rocketConfig) : null);
        string? mods = null;
        string profile = OptiScalerProfiles.ProfilePath(build, game);
        if (File.Exists(profile))
        {
            var previous = IniDocument.Load(profile);
            foreach (string? candidate in new[] { previous.GetValue("F6MI", "ModsRoot")?.Trim(), previous.GetValue("GIMI", "ScanRoot")?.Trim(), previous.GetValue("GIMI", "ModsRoot")?.Trim() })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                try
                {
                    string scan = ModDirectoryPolicy.ResolveScanFolder(game, backend, candidate).ModsDirectory;
                    if (SamePath(scan, managed) || (!IsOtherGameDirectory(scan, importer) &&
                        (SamePath(scan, rocketMods.Value) || IsImporterMods(game, importer, scan))))
                    {
                        mods = scan;
                        break;
                    }
                }
                catch (Exception ex) when (IsInvalidDirectory(ex)) { }
            }
        }
        mods ??= rocketMods.Value;
        if (mods is null)
        {
            Directory.CreateDirectory(managed);
            mods = ModDirectoryPolicy.ResolveScanFolder(game, backend, managed).ModsDirectory;
        }
        string selected = ini.GetValue("GIMI", "Ini") ?? "";
        var installed = new List<string>();
        foreach (string item in selected.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!item.StartsWith(marker + "/", StringComparison.Ordinal)) throw new InvalidDataException("Mods 配置不是接收机相对路径。");
            string path = PackageTree.ResolveRelative(mods, item[(marker.Length + 1)..]);
            if (File.Exists(path) || Directory.Exists(path)) installed.Add(path);
        }
        ini.SetValue("GIMI", "Ini", string.Join('|', installed));
        foreach (string field in new[] { "ModsRoot", "ScanRoot", "NamespaceRoot" })
            if (ini.GetValue("GIMI", field)?.Trim() == marker) ini.SetValue("GIMI", field, mods);
        if (importer is not null)
        {
            ini.SetValue("F6MI", "ModsRoot", mods);
            if (ini.GetValue("GIMI", "HostRoot")?.Trim() == "${F6_CORE}")
                ini.SetValue("GIMI", "HostRoot", PackageTree.ResolveRelative(build, "MiCore/" + importer + "/d3dx.ini"));
        }
    }

    private static string? ResolveRocketMods(string game, string? exe, string? importer, string? rocketConfig)
    {
        if (string.IsNullOrWhiteSpace(exe)) return null;
        try
        {
            string? config = RocketIntegration.FindConfigPath(rocketConfig);
            if (config is null) return null;
            string? name = importer is null ? "蓝色星原" : RocketIntegration.GameNameFor(game, null);
            string mods = ModDirectoryPolicy.ResolveRocket(game, config, name, exe).ModsDirectory;
            return IsOtherGameDirectory(mods, importer) ? null
                : ModDirectoryPolicy.ResolveScanFolder(game, ModBackend.Rocket, mods).ModsDirectory;
        }
        catch (Exception ex) when (IsInvalidDirectory(ex)) { return null; }
    }

    private static bool IsImporterMods(string game, string? importer, string directory)
    {
        string? instance = Path.GetDirectoryName(directory);
        return importer is not null && instance is not null && SamePath(Path.GetFileName(directory), "Mods") &&
            IsImporterInstance(Path.GetFileName(instance), importer) &&
            SamePath(ModDirectoryPolicy.ResolveXxmi(game, instance).ModsDirectory, directory);
    }

    private static bool IsOtherGameDirectory(string directory, string? importer)
    {
        for (DirectoryInfo? part = new(directory); part is not null; part = part.Parent)
        {
            if (SamePath(part.Name, "F6-Mods")) return true;
            foreach (var (otherImporter, rocketFolder) in Importers)
            {
                if (otherImporter == importer) continue;
                if (IsImporterInstance(part.Name, otherImporter) ||
                    (SamePath(part.Name, rocketFolder) && SamePath(part.Parent?.Name, "Mods"))) return true;
            }
        }
        return false;
    }

    private static readonly (string Importer, string RocketFolder)[] Importers = [("GIMI", "YS"), ("SRMI", "SR"), ("ZZMI", "ZZZ")];

    private static bool IsImporterInstance(string name, string importer) => SamePath(name, importer) ||
        name.StartsWith(importer + "-", StringComparison.OrdinalIgnoreCase);

    private static bool SamePath(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool IsInvalidDirectory(Exception ex) => ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException;
}
