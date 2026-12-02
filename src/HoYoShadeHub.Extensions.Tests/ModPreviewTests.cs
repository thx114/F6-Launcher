using HoYoShadeHub.Features.Xxmi;
using HoYoShadeHub.Extensions.Games;

namespace HoYoShadeHub.Extensions.Tests;

internal static class ModPreviewTests
{
    public static int Run(string? liveMod = null, string? liveConfig = null, string? liveBackend = null, string? liveCategory = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "mod-preview-" + Guid.NewGuid().ToString("N"));
        int passed = 0;
        void Check(bool result, string name)
        {
            if (!result) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
            passed++;
        }
        string Put(string relative)
        {
            string path = Path.GetFullPath(Path.Combine(root, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "fixture");
            return path;
        }
        try
        {
            Check(XxmiModManager.LocalPreview(null) is null, "missing mod path");
            Put("VodyanitsaHairADiffuse.png");
            Check(XxmiModManager.LocalPreview(root) is null, "material textures never become preview");
            string nested = Put("Summer Bikini/preview.png");
            Check(string.Equals(XxmiModManager.LocalPreview(root), nested, StringComparison.OrdinalIgnoreCase), "Rocket wrapper directory preview");
            string direct = Put("Preview.JPG");
            Check(string.Equals(XxmiModManager.LocalPreview(root), direct, StringComparison.OrdinalIgnoreCase), "root preview takes priority over nested PNG");
            File.Delete(direct);
            File.Delete(nested);
            string deeper = Put("Wrapper/Variant/Sub/preview.webp");
            Check(string.Equals(XxmiModManager.LocalPreview(root), deeper, StringComparison.OrdinalIgnoreCase), "three nested levels supported");
            string shallow = Put("Wrapper/preview.bmp");
            Check(string.Equals(XxmiModManager.LocalPreview(root), shallow, StringComparison.OrdinalIgnoreCase), "nearest preview wins");
            File.Delete(shallow);
            File.Delete(deeper);
            Put("Wrapper/Variant/Sub/TooDeep/preview.png");
            Check(XxmiModManager.LocalPreview(root) is null, "search depth bounded");

            string mod = Path.GetFullPath(Path.Combine(root, "Rocket/backing/Mods/SR/知更鸟•晴歌/Outfit #1 & Summer"));
            Directory.CreateDirectory(mod);
            Put("Rocket/backing/asset/角色头像/SR/风/知更鸟•晴歌.png");
            Check(XxmiModManager.LocalPreview(mod) is null, "a character portrait never becomes a mod preview");
            string own = Put("Rocket/backing/Mods/SR/知更鸟•晴歌/Outfit #1 & Summer/Wrapper/preview.webp");
            Check(XxmiModManager.LocalPreview(mod) == own, "mod shows its own preview");
            string ini = Put("Loose/mine.ini");
            Put("Loose/preview.png");
            Check(XxmiModManager.LocalPreview(ini) is null, "single INI never borrows a sibling preview");
            string pair = Put("Loose/mine.preview.png");
            Check(XxmiModManager.LocalPreview(ini) == pair, "single INI matches its named preview");
            foreach (var (importer, game) in new[] { ("GIMI", "YS"), ("SRMI", "SR"), ("ZZMI", "ZZZ") })
            {
                string rocket = Path.GetFullPath(Path.Combine(root, "Rocket", "backing", "Mods", game));
                string xxmi = Path.Combine(root, "XXMI", importer, "Mods");
                string config = Path.Combine(root, "Rocket/backing/config.ini");
                Directory.CreateDirectory(rocket);
                Directory.CreateDirectory(xxmi);
                Check(ModDirectoryPolicy.BundledModsFolder(importer, true, null, config, null, null, null) == rocket,
                    importer + " Rocket resolves independent of an installed core");
                Check(ModDirectoryPolicy.BundledModsFolder(importer, false, null, config, null, Path.Combine(root, "XXMI"), null) == xxmi,
                    importer + " XXMI resolves independent of an installed core");
                Check(ModDirectoryPolicy.BundledModsFolder(importer, true, mod, config, null, null, null) == mod,
                    importer + " custom scan root wins");
                foreach (var (backend, directory) in new[] { (ModBackend.Rocket, rocket), (ModBackend.Xxmi, xxmi) })
                {
                    string enabled = Path.Combine(directory, "category", "own mod", "entry.ini");
                    Directory.CreateDirectory(Path.GetDirectoryName(enabled)!);
                    File.WriteAllText(enabled, "[Constants]");
                    File.WriteAllText(Path.Combine(directory, "off DISABLED.ini"), "[Constants]");
                    var context = ModDirectoryPolicy.ResolveScanFolder(importer, backend, directory, bundledMi: true);
                    var session = new ModDirectorySession();
                    var lease = session.Bind(session.Select(importer, backend), context);
                    var entries = ModDirectoryPolicy.ListGrouped(session, lease);
                    Check(entries.Any(entry => entry.Enabled && entry.Name ==
                        (backend == ModBackend.Rocket ? "own mod" : "category")) && entries.Any(entry => !entry.Enabled &&
                        entry.DisplayName == "off.ini"), importer + " " + backend + " catalog and disabled INI");
                }
            }
            if (liveMod is not null) Console.WriteLine("LIVE_PREVIEW=" + XxmiModManager.LocalPreview(liveMod));
            Console.WriteLine($"Mod preview tests: PASS {passed}, FAIL 0");
            return 0;
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
