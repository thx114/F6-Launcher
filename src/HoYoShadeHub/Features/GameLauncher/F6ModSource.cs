using HoYoShadeHub.Core.HoYoPlay;
using HoYoShadeHub.Extensions.Games;
using HoYoShadeHub.Extensions.ReShade;
using HoYoShadeHub.Extensions.Services;
using HoYoShadeHub.Features.Xxmi;
using System;
using System.IO;

namespace HoYoShadeHub.Features.GameLauncher;

internal static class F6ModSource
{
    internal const string BuildId = "F6/v5.3";

    internal static string? ImporterFor(GameId game)
    {
        string? importer = XxmiLocator.ImporterFor(game.GameBiz.Value);
        return importer is "GIMI" or "SRMI" or "ZZMI" ? importer : null;
    }

    internal static bool IsActive(GameId? game) => game is not null && ImporterFor(game) is not null && AppConfig.GetUseOptiScalerLaunchOption(game) &&
        AppConfig.ResolveSelectedOptiBuild(game)?.Id == BuildId && AppConfig.IsOptiScalerBuildEnabled(BuildId);

    private static OptiScalerBuild? SelectedF6(GameId game) =>
        AppConfig.GetUseOptiScalerLaunchOption(game) && AppConfig.ResolveSelectedOptiBuild(game) is { } build
        && (build.Id.StartsWith("F6/", StringComparison.OrdinalIgnoreCase) ||
            build.Id.Equals("local/F6-ASI", StringComparison.OrdinalIgnoreCase))
        && AppConfig.IsOptiScalerBuildEnabled(build.Id) ? build : null;

    internal static bool UsesF6Scan(GameId game) => SelectedF6(game) is not null;

    private static string BuildDirectory(GameId game) =>
        SelectedF6(game)?.DllPath is { } dll && Path.GetDirectoryName(dll) is { Length: > 0 } directory
            ? directory : throw new InvalidOperationException("当前游戏没有启用可用的 F6 构建。");

    private static IniDocument? ReadGameConfig(GameId game)
    {
        string directory = BuildDirectory(game);
        string key = game.GameBiz.Value;
        string profile = OptiScalerProfiles.ProfilePath(directory, key);
        if (File.Exists(profile)) return IniDocument.Load(profile);
        if (OptiScalerProfiles.RuntimeOwner(directory) != key) return null;
        string main = Path.Combine(directory, OptiScalerRuntime.ConfigFileName);
        return File.Exists(main) ? IniDocument.Load(main) : null;
    }

    internal static ModDirectoryContext? Resolve(GameId game, bool rocket)
    {
        string owner = game.GameBiz.Value + "|" + game.Id;
        string? folder = ReadGameConfig(game)?.GetValue("F6MI", "ModsRoot")?.Trim();
        return string.IsNullOrEmpty(folder) ? null : ModDirectoryPolicy.ResolveScanFolder(owner,
            rocket ? ModBackend.Rocket : ModBackend.Xxmi, folder, bundledMi: true);
    }

    internal static void SetScanFolder(GameId game, bool rocket, string? folder)
    {
        string directory = BuildDirectory(game);
        string key = game.GameBiz.Value;
        if (!OptiScalerProfiles.TryPrepareProfileForRead(directory, key))
            throw new IOException("无法准备当前游戏的 F6 配置，扫描目录未修改。");

        string profile = OptiScalerProfiles.ProfilePath(directory, key);
        string before = File.ReadAllText(profile);
        var ini = IniDocument.LoadFromText(before);
        ini.SetValue("F6MI", "Source", rocket ? "Rocket" : "XXMI");
        ini.SetValue("F6MI", "ModsRoot", folder ?? string.Empty);
        string updated = string.Join("\r\n", ini.Lines);
        bool written = OptiScalerProfiles.RuntimeOwner(directory) == key
            ? OptiScalerProfiles.TryUpdateActiveProfile(directory, key, current => current == before
                ? updated : throw new IOException("F6 配置已被修改。"))
            : OptiScalerProfiles.TryWriteProfile(directory, key, updated, before);
        if (!written) throw new IOException("当前游戏的 F6 配置写入失败，请刷新后重试。");
    }

    internal static void Prepare(GameId game, string directory)
    {
        if (!IsActive(game)) return;
        string importer = ImporterFor(game) ?? throw new InvalidDataException("此游戏没有 F6 MI 核心。");
        string core = Path.Combine(directory, "MiCore", importer, "d3dx.ini");
        if (!File.Exists(core)) throw new FileNotFoundException("覆盖包缺少游戏的 MI 核心。", core);
        var settings = ReadGameConfig(game);
        string? source = settings?.GetValue("F6MI", "Source")?.Trim();
        bool rocket = string.Equals(source, "Rocket", StringComparison.OrdinalIgnoreCase);
        string mods = string.Empty;
        try { mods = Resolve(game, rocket)?.ModsDirectory ?? string.Empty; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        { System.Diagnostics.Trace.TraceWarning("F6 Mods: {0}", e.Message); }
        string path = Path.Combine(directory, "OptiScaler.ini");
        var ini = IniDocument.Load(path);
        ini.SetValue("HoYoShade", "RocketMode", "false");
        ini.SetValue("F6MI", "BundledCore", "true");
        ini.SetValue("F6MI", "Source", rocket ? "Rocket" : "XXMI");
        ini.SetValue("F6MI", "ModsRoot", mods);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { ini.Save(temp); File.Move(temp, path, true); }
        finally { File.Delete(temp); }
    }
}
