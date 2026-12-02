using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using NuGet.Versioning;

namespace HoYoShadeHub.Extensions.Services;

/// <summary>覆盖包里一条运行时 dll 的声明</summary>
public sealed class OverlayManifestDll
{
    /// <summary>dll 家族：dlssnr / streamline / dlss / dlssd / dlssg（见 <see cref="Dlls.DllComponentCatalog.Families"/>）</summary>
    [JsonPropertyName("family")] public string? Family { get; set; }

    /// <summary>文件名（就在 Addons 目录里）或相对 HoYoShade 根的路径</summary>
    [JsonPropertyName("file")] public string? File { get; set; }

    /// <summary>清单里写的版本 —— 以它为准，PE 读不出来的也能归档</summary>
    [JsonPropertyName("version")] public string? Version { get; set; }

    [JsonPropertyName("note")] public string? Note { get; set; }
}

/// <summary>覆盖包里一个插件（addon）的声明</summary>
public sealed class OverlayManifestAddon
{
    [JsonPropertyName("file")] public string? File { get; set; }

    /// <summary>界面上显示的名字</summary>
    [JsonPropertyName("name")] public string? Name { get; set; }

    [JsonPropertyName("version")] public string? Version { get; set; }
}

/// <summary>
/// 「包里的哪个目录盖到哪儿」：<c>to</c> 取 shade / optiscaler / modules / skip。
/// 不写的话按默认来（HoYoShade → shade，OptiScaler → optiscaler）。
/// </summary>
public sealed class OverlayManifestTarget
{
    [JsonPropertyName("from")] public string? From { get; set; }

    [JsonPropertyName("to")] public string? To { get; set; }
}

/// <summary>单个覆盖包中某一款游戏的独立 GamePack 目录</summary>
public sealed class OverlayManifestGamePack
{
    [JsonPropertyName("game")] public string? Game { get; set; }

    [JsonPropertyName("path")] public string? Path { get; set; }
}

/// <summary>文件清单里的一条（装之前给用户看清单、也便于校验包完不完整）</summary>
public sealed class OverlayManifestFile
{
    [JsonPropertyName("path")] public string? Path { get; set; }

    [JsonPropertyName("size")] public long? Size { get; set; }

    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
}

/// <summary>覆盖包里的 OptiScaler 构建声明</summary>
public sealed class OverlayManifestOptiScaler
{
    /// <summary>库内来源 id（<c>&lt;来源&gt;/&lt;版本&gt;</c> 的前半段）</summary>
    [JsonPropertyName("sourceId")] public string? SourceId { get; set; }

    [JsonPropertyName("version")] public string? Version { get; set; }

    /// <summary>装完要不要把它设成「当前启用」（默认 true）</summary>
    [JsonPropertyName("select")] public bool? Select { get; set; }
}

/// <summary>
/// 覆盖包顶层的 <c>filelist.json</c>：**一键覆盖包的唯一权威清单**。
///
/// <para>
/// 有了它，启动器就不用靠目录结构猜：装到哪儿、带的是哪些 dll / OptiScaler 构建 / 插件、
/// 分别是什么版本，全写在里面。没有它也能装（退回按目录结构识别），但会被当成不认识的包。
/// </para>
///
/// <code>
/// {
///   "hysxOverlay": 1,
///   "name": "星穹铁道 6 倍覆盖包",
///   "version": "1.1",
///   "gamePacks": [
///     { "game": "nap", "path": "GamePack/nap" },
///     { "game": "hkrpg", "path": "GamePack/hkrpg" }
///   ],
///   "note": "DLSS5 + OptiScaler MFG Ada",
///   "targets": [ { "from": "HoYoShade", "to": "shade" },
///                { "from": "OptiScaler", "to": "optiscaler" } ],
///   "dlls": [ { "family": "dlssnr", "file": "nvngx_dlssnr.dll", "version": "310.9.1.0" } ],
///   "optiscaler": { "sourceId": "mfg-ada", "version": "mfg-ada-0.1.5" },
///   "addons": [ { "file": "renodx-dlss5.addon64", "name": "DLSS 5 神经渲染" } ],
///   "files": [ { "path": "HoYoShade/ReShade64.dll", "size": 5592064 } ]
/// }
/// </code>
/// </summary>
public sealed class OverlayManifest
{
    /// <summary>清单文件名（覆盖包顶层）</summary>
    public const string FileName = "filelist.json";

    /// <summary>目标代号：HoYoShade 框架根</summary>
    public const string TargetShade = "shade";

    /// <summary>目标代号：OptiScaler 本地库根</summary>
    public const string TargetOptiScaler = "optiscaler";

    /// <summary>目标代号：模块根</summary>
    public const string TargetModules = "modules";

    /// <summary>目标代号：不装，忽略这个目录</summary>
    public const string TargetSkip = "skip";

    private static readonly JsonSerializerOptions _options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>清单格式版本；写 <c>hysxOverlay</c> 或 <c>schema</c> 都认</summary>
    [JsonPropertyName("hysxOverlay")] public int Schema { get; set; }

    [JsonPropertyName("schema")] public int SchemaAlt { get; set; }

    [JsonPropertyName("name")] public string? Name { get; set; }

    [JsonPropertyName("version")] public string? Version { get; set; }

    /// <summary>给哪个游戏配的（hkrpg / hk4e / nap / bh3 …），只用于提示</summary>
    [JsonPropertyName("game")] public string? Game { get; set; }

    /// <summary>多游戏覆盖包各自投放的 GamePack；旧版单游戏包继续使用 <see cref="Game"/>。</summary>
    [JsonPropertyName("gamePacks")] public List<OverlayManifestGamePack> GamePacks { get; set; } = [];

    [JsonPropertyName("note")] public string? Note { get; set; }

    [JsonPropertyName("requiresBundledMi")] public bool RequiresBundledMi { get; set; }

    [JsonPropertyName("requiresF6ModAsi")] public bool RequiresF6ModAsi { get; set; }

    [JsonPropertyName("bundledMfg")] public string? BundledMfg { get; set; }

    [JsonPropertyName("minLauncherVersion")] public string? MinLauncherVersion { get; set; }

    [JsonPropertyName("targets")] public List<OverlayManifestTarget> Targets { get; set; } = [];

    [JsonPropertyName("dlls")] public List<OverlayManifestDll> Dlls { get; set; } = [];

    [JsonPropertyName("addons")] public List<OverlayManifestAddon> Addons { get; set; } = [];

    [JsonPropertyName("optiscaler")] public OverlayManifestOptiScaler? OptiScaler { get; set; }

    [JsonPropertyName("files")] public List<OverlayManifestFile> Files { get; set; } = [];

    /// <summary>版本号取 <c>hysxOverlay</c>，没写就看 <c>schema</c></summary>
    public int EffectiveSchema => Schema > 0 ? Schema : SchemaAlt;

    public bool IsValid => EffectiveSchema > 0;

    public void ValidateLauncherVersion(string? launcherVersion)
    {
        if (MinLauncherVersion is null) return;
        if (!NuGetVersion.TryParse(MinLauncherVersion, out var required))
            throw new InvalidDataException("覆盖包指定的最低启动器版本无效。");
        if (!NuGetVersion.TryParse(launcherVersion, out var current) || current.CompareTo(required) < 0)
            throw new InvalidDataException($"覆盖包需要启动器 {required} 或更新版本，当前版本为 {launcherVersion ?? "未知"}。");
    }

    public void ValidatePaths(string packageRoot)
    {
        if (RequiresF6ModAsi && !RequiresBundledMi)
            throw new InvalidDataException("F6Mod.asi requires the bundled MI runtime.");
        if (RequiresBundledMi)
        {
            if (OptiScaler is not { SourceId: "F6", Version: "v5.3" })
                throw new InvalidDataException("The bundled MI overlay must identify the F6/v5.3 build.");
            const string runtime = "OptiScaler/F6/v5.3/";
            const string core = runtime + "MiCore/";
            var bundledFiles = Files.Where(file => file.Path?.StartsWith(core, StringComparison.OrdinalIgnoreCase) == true ||
                string.Equals(file.Path, runtime + "OptiScaler.dll", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(file.Path, runtime + "F6Mod.asi", StringComparison.OrdinalIgnoreCase)).ToList();
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in bundledFiles)
            {
                string path = PackageTree.ResolveRelative(packageRoot, file.Path!);
                if (!listed.Add(file.Path!) || !File.Exists(path))
                    throw new InvalidDataException("Duplicate or missing bundled MI file: " + file.Path);
                using var input = File.OpenRead(path);
                if (file.Size != input.Length || !string.Equals(file.Sha256, Convert.ToHexString(SHA256.HashData(input)), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Bundled MI payload failed verification: " + file.Path);
            }
            foreach (string required in new[] { "OptiScaler.dll", "MiCore/GIMI/d3dx.ini", "MiCore/SRMI/d3dx.ini", "MiCore/ZZMI/d3dx.ini" })
            {
                string relative = runtime + required;
                if (!listed.Contains(relative))
                    throw new InvalidDataException("Missing bundled MI payload: " + relative);
            }
            if (RequiresF6ModAsi && !listed.Contains(runtime + "F6Mod.asi"))
                throw new InvalidDataException("Missing bundled MI payload: " + runtime + "F6Mod.asi");
            var actualCore = Directory.EnumerateFiles(PackageTree.ResolveRelative(packageRoot, core.TrimEnd('/')), "*", SearchOption.AllDirectories);
            foreach (string file in actualCore)
                if (!listed.Contains(Path.GetRelativePath(packageRoot, file).Replace('\\', '/')))
                    throw new InvalidDataException("Unlisted file in bundled MI directory: " + file);
        }
        if (Game is not null) PackageTree.ValidateGame(Game);
        if (GamePacks.Count > 0 && !string.IsNullOrWhiteSpace(Game))
            throw new InvalidDataException("Overlay manifest cannot combine game and gamePacks.");
        var games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (OverlayManifestGamePack gamePack in GamePacks)
        {
            if (string.IsNullOrWhiteSpace(gamePack.Game))
                throw new InvalidDataException("GamePack target requires a game id.");
            PackageTree.ValidateGame(gamePack.Game);
            if (!games.Add(gamePack.Game))
                throw new InvalidDataException("Duplicate GamePack game target: " + gamePack.Game);
            if (string.IsNullOrWhiteSpace(gamePack.Path)
                || !gamePack.Path.Replace('\\', '/').StartsWith("GamePack/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("GamePack target path must be under GamePack/.");
            PackageTree.ResolveRelative(packageRoot, gamePack.Path ?? string.Empty);
        }
        foreach (OverlayManifestTarget target in Targets)
            PackageTree.ResolveRelative(packageRoot, target.From ?? string.Empty);
        foreach (OverlayManifestDll dll in Dlls)
            if (!string.IsNullOrWhiteSpace(dll.File)) PackageTree.ResolveRelative(packageRoot, dll.File);
        foreach (OverlayManifestAddon addon in Addons)
            if (!string.IsNullOrWhiteSpace(addon.File)) PackageTree.ResolveRelative(packageRoot, addon.File);
        foreach (OverlayManifestFile file in Files)
            if (!string.IsNullOrWhiteSpace(file.Path)) PackageTree.ResolveRelative(packageRoot, file.Path);
    }

    public IReadOnlyList<OverlayManifestGamePack> GetGamePacks()
    {
        if (GamePacks.Count > 0) return GamePacks;
        return string.IsNullOrWhiteSpace(Game)
            ? []
            : [new OverlayManifestGamePack { Game = Game, Path = "GamePack" }];
    }

    /// <summary>界面上的名字：没写 name 就用版本号 / 「覆盖包」</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "覆盖包" : Name.Trim();

    /// <summary>读覆盖包目录里的清单；没有 / 读不动 / 不是覆盖包清单 → null</summary>
    public static OverlayManifest? Load(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        try
        {
            string path = Path.Combine(directory, FileName);
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>解析清单：不是我们的清单（没写版本号）就当没有</summary>
    public static OverlayManifest? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            OverlayManifest? manifest = JsonSerializer.Deserialize<OverlayManifest>(json, _options);
            return manifest is { IsValid: true } ? manifest : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
