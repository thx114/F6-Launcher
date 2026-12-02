using HoYoShadeHub.Core.HoYoPlay;
using HoYoShadeHub.Extensions.Games;
using HoYoShadeHub.Extensions.ReShade;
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

    internal static ModDirectoryContext? Resolve(GameId game, bool rocket)
    {
        string owner = game.GameBiz.Value + "|" + game.Id;
        string? importer = ImporterFor(game);
        string? folder = ModDirectoryPolicy.BundledModsFolder(importer, rocket,
            AppConfig.GetModBrowserScanFolder(game, rocket), AppConfig.RocketConfigPath,
            AppConfig.GetXxmiInstance(game.GameBiz.Value), AppConfig.XxmiRoot, AppConfig.XxmiLauncherPath);
        return folder is null ? null : ModDirectoryPolicy.ResolveScanFolder(owner,
            rocket ? ModBackend.Rocket : ModBackend.Xxmi, folder, bundledMi: true);
    }

    internal static void Prepare(GameId game, string directory)
    {
        if (!IsActive(game)) return;
        string importer = ImporterFor(game) ?? throw new InvalidDataException("此游戏没有 F6 MI 核心。");
        string core = Path.Combine(directory, "MiCore", importer, "d3dx.ini");
        if (!File.Exists(core)) throw new FileNotFoundException("覆盖包缺少游戏的 MI 核心。", core);
        bool rocket = AppConfig.GetModBrowserUseRocket(game);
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
