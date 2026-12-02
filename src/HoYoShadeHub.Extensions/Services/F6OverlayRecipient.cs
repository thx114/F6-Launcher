using HoYoShadeHub.Extensions.Games;
using HoYoShadeHub.Extensions.ReShade;

namespace HoYoShadeHub.Extensions.Services;

internal static class F6OverlayRecipient
{
    private const string Selector = "exe:AzurPromilia.exe";
    private const string PluginHash = "A9B1C01727FA72763BEF8F604E44EC165CE1C98272DE00719572B766A11CF28F";
    internal static readonly string BuildMainIni = Path.Combine("F6", "v5.3", "OptiScaler.ini");

    internal static bool ResolveAzur(OverlayManifest manifest, string? storePath)
    {
        var selector = manifest.GamePacks.SingleOrDefault(pack => pack.Game == Selector);
        if (selector is null) return false;
        var records = string.IsNullOrWhiteSpace(storePath)
            ? [] : GameEntryStore.Load(storePath).Games.Where(record => record.IsCustom).ToArray();
        var matches = records.Where(record => Path.IsPathFullyQualified(record.ExePath ?? "") &&
            string.Equals(Path.GetFileName(record.ExePath), "AzurPromilia.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(record.ExePath)).ToArray();
        if (matches.Length == 0) { manifest.GamePacks.Remove(selector); return true; }
        if (matches.Length != 1) throw new InvalidDataException("找到多个蓝原安装，请在启动器的游戏列表中只保留要配置的那一项。");
        string key = new GameEntry(matches[0].Id, "").CustomBizValue;
        if (records.Count(record => new GameEntry(record.Id, "").CustomBizValue == key) != 1)
            throw new InvalidDataException("自定义游戏登记的标识有重复。");
        selector.Game = key;
        return false;
    }

    internal static async Task PrepareMfgAsync(OverlayManifest manifest, string payload, string library, CancellationToken token)
    {
        if (manifest.BundledMfg != "1.7.2" || !manifest.RequiresBundledMi || !manifest.RequiresF6ModAsi ||
            manifest.OptiScaler is not { SourceId: "F6", Version: "v5.3" } || string.IsNullOrWhiteSpace(library))
            throw new InvalidDataException("覆盖包要求了不支持的 MFG 或 F6 构建。");
        const string relative = "F6/v5.3/plugins/MFGUnlocker.asi";
        string plugin = PackageTree.ResolveRelative(library, relative);
        await VerifyAsync(PackageTree.ResolveRelative(payload, "OptiScaler/" + relative), token);
        string main = PackageTree.ResolveRelative(payload, Path.Combine("OptiScaler", BuildMainIni));
        var ini = IniDocument.Load(main);
        ini.SetValue("Plugins", "Path", Path.GetDirectoryName(plugin)!);
        ini.SetValue("Plugins", "LoadAsiPlugins", "true");
        ini.Save(main);
    }

    private static async Task VerifyAsync(string path, CancellationToken token)
    {
        if (!HysxUtil.IsHashEqual(await HysxUtil.ComputeSha256Async(path, token), PluginHash))
            throw new InvalidDataException("随包 MFGUnlocker.asi 与 v1.7.2 指纹不符，已停止安装。");
    }
}
