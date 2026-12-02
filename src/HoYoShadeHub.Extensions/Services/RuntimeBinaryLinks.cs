namespace HoYoShadeHub.Extensions.Services;

/// <summary>Deduplicate managed binaries without keeping a second library that outlives its installations.</summary>
public static class RuntimeBinaryLinks
{
    public static IReadOnlyList<string> Consolidate(IEnumerable<string?> roots, CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots.Where(path => !string.IsNullOrWhiteSpace(path))
                     .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path!)))
                     .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            try
            {
                var pending = new Stack<string>();
                if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) continue;
                pending.Push(root);
                while (pending.TryPop(out string? directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                    {
                        FileAttributes attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        string name = Path.GetFileName(path);
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (!OptiScalerRuntimePayload.IsExcludedDirectory(name)
                                && !name.Equals("Mods", StringComparison.OrdinalIgnoreCase)) pending.Push(path);
                        }
                        else if (HysxFileLink.IsRuntimeBinary(name) && !HysxFileLink.IsNeuralRuntime(name)
                                 && !OptiScalerRuntimePayload.IsExcludedFile(name)) files.TryAdd(path, new FileInfo(path).Length);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { errors.Add(root + ": " + ex.Message); }
        }

        // Only hash files with an actual same-size candidate. Partition by volume root, not filename.
        foreach (var group in files.GroupBy(f => (Path.GetPathRoot(f.Key)!.ToUpperInvariant(), f.Value)).Where(g => g.Count() > 1))
        {
            var canonicalByHash = new Dictionary<string, (string Path, (uint Volume, ulong Index) Id, DateTime Modified)>(StringComparer.Ordinal);
            var seen = new HashSet<((uint Volume, ulong Index) Id, DateTime Modified)>();
            foreach (var file in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var input = File.Open(file.Key, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (input.Length != file.Value) continue;
                    var id = HysxFileLink.ReadIdentity(input.SafeFileHandle);
                    DateTime modified = File.GetLastWriteTimeUtc(input.SafeFileHandle);
                    if (seen.Contains((id, modified))) continue;
                    string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
                    // MoveFileEx cannot replace a target with this reader still open, even with FileShare.Delete.
                    input.Dispose();
                    if (!canonicalByHash.TryGetValue(hash, out var source))
                        canonicalByHash.Add(hash, (file.Key, id, modified));
                    else
                    {
                        using var reference = File.Open(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                        if (HysxFileLink.ReadIdentity(reference.SafeFileHandle) != source.Id
                            || File.GetLastWriteTimeUtc(reference.SafeFileHandle) != source.Modified)
                            throw new IOException("硬链接来源在校验期间变化：" + source.Path);
                        HysxFileLink.LinkRequired(source.Path, file.Key);
                    }
                    // A separate duplicate may have other names still pointing to its old ID.
                    if (source.Path is null) seen.Add((id, modified));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { errors.Add(file.Key + ": " + ex.Message); }
            }
        }
        return errors;
    }
}
