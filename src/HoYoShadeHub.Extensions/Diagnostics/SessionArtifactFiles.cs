using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HoYoShadeHub.Extensions.Services;

namespace HoYoShadeHub.Extensions.Diagnostics;

/// <summary>会话日志的时间边界，以及已写完转储的单份归档。</summary>
public static class SessionArtifactFiles
{
    public static bool IsCurrent(string path, DateTime startedUtc, DateTime nowUtc)
    {
        var info = new FileInfo(path);
        return info.Exists && info.LastWriteTimeUtc > startedUtc && info.LastWriteTimeUtc <= nowUtc;
    }

    /// <summary>
    /// 日志复制以实际打开的文件句柄时间为准；旧文件不创建目标，也不回退到其他文件。
    /// 配置快照传 null，不要求配置在本局改过。提交使用临时文件，失败不留下半份快照。
    /// </summary>
    public static (long Written, bool Tail) CopySnapshot(string source, string target, long maxBytes,
        DateTime? requiredAfterUtc = null)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (requiredAfterUtc is { } startedUtc)
        {
            DateTime modifiedUtc = File.GetLastWriteTimeUtc(input.SafeFileHandle);
            if (modifiedUtc <= startedUtc || modifiedUtc > DateTime.UtcNow) return (0, false);
        }
        // 固定本次读取长度，避免高频追踪追加速度超过复制速度时无界增长。
        long length = input.Length;
        bool tail = length > maxBytes;
        if (tail)
        {
            input.Seek(-maxBytes, SeekOrigin.End);
            while (input.Position < length)
            {
                int value = input.ReadByte();
                if (value < 0 || value == '\n') break;
            }
        }
        long remaining = length - input.Position;
        long written = 0;
        string staged = target + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[128 * 1024];
                while (remaining > 0)
                {
                    int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (read == 0) break;
                    output.Write(buffer, 0, read);
                    remaining -= read;
                    written += read;
                }
            }
            File.Move(staged, target, overwrite: true);
            return (written, tail);
        }
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }

    /// <summary>
    /// 写入中的转储不能移动。持有禁止写入的读句柄，同卷移动不复制大文件；
    /// 跨卷则先写临时文件并验证 SHA256，提交后才移除源。已有目标永不覆盖。
    /// </summary>
    public static void ArchiveCompletedDump(string source, string target) => ArchiveCompletedArtifact(source, target);

    public static void ArchiveCompletedArtifact(string source, string target, DateTime? requiredAfterUtc = null,
        DateTime? requiredBeforeUtc = null)
    {
        string sourceFull = Path.GetFullPath(source);
        string targetFull = Path.GetFullPath(target);
        if (sourceFull.Equals(targetFull, StringComparison.OrdinalIgnoreCase))
            throw new IOException("转储源与归档目标不能相同。");
        if ((File.GetAttributes(sourceFull) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("转储源不能是重解析点：" + sourceFull);
        using var input = new FileStream(sourceFull, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length == 0) throw new IOException("转储尚未写完：" + sourceFull);
        if (requiredAfterUtc is not null || requiredBeforeUtc is not null)
        {
            DateTime modified = File.GetLastWriteTimeUtc(input.SafeFileHandle);
            if ((requiredAfterUtc is { } start && (modified <= start || modified > DateTime.UtcNow))
                || (requiredBeforeUtc is { } cutoff && modified >= cutoff))
                throw new IOException("诊断文件超出本次归档时间范围：" + sourceFull);
        }
        string targetDirectory = Path.GetDirectoryName(targetFull)!;
        for (DirectoryInfo? parent = new(targetDirectory); parent is not null; parent = parent.Parent)
            if (parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("会话归档路径不能经过重解析点：" + parent.FullName);
        Directory.CreateDirectory(targetDirectory);
        if (HysxFileLink.SameVolume(sourceFull, targetFull))
        {
            File.Move(sourceFull, targetFull); // 不覆盖；同卷重命名保持原文件身份。
            return;
        }
        string staged = targetFull + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                input.CopyTo(output);
            input.Position = 0;
            using (var check = File.OpenRead(staged))
            {
                if (!SHA256.HashData(input).AsSpan().SequenceEqual(SHA256.HashData(check)))
                    throw new IOException("转储归档 SHA256 校验失败，保留源文件。");
            }
            File.SetLastWriteTimeUtc(staged, File.GetLastWriteTimeUtc(sourceFull));
            File.Move(staged, targetFull);
            File.Delete(sourceFull);
        }
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }

    private static readonly string[] DiagnosticDirectories = ["current-output-captures", "nr-scene-captures", "diagnostics", "GenshinCapture"];
    private static readonly Regex TaggedDiagnostic = new(@"^(?:\.nr-present-trace-|guide-pair-|OptiScaler_crash_)(?<pid>\d+)(?:[-_.]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TaggedCapture = new(@"(?:^|-)pid(?<pid>\d+)(?:-|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsRuntimeLog(string path)
    {
        string name = Path.GetFileName(path);
        return name.Equals("F7.log", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("OptiScaler", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase));
    }

    public static IEnumerable<string> FindRuntimeArtifacts(string root, int? pid, bool allowUntagged = false)
    {
        if (pid is <= 0 || !IsPlainDirectory(root)) yield break;

        bool Owned(Match match) => match.Success && int.TryParse(match.Groups["pid"].Value, out int owner) && (pid is null || owner == pid);
        bool OwnsFile(string file, bool diagnosticDirectory)
        {
            string name = Path.GetFileName(file);
            if (HysxFileLink.IsRuntimeBinary(name)) return false;
            Match tagged = TaggedDiagnostic.Match(name);
            if (tagged.Success) return Owned(tagged);
            return allowUntagged && ((diagnosticDirectory && IsDiagnosticPayload(name))
                || IsRuntimeLog(name)
                || name.StartsWith("nr-present-capture", StringComparison.OrdinalIgnoreCase)
                || Path.GetExtension(name).ToLowerInvariant() is ".dmp" or ".mdmp");
        }
        foreach (string file in Directory.EnumerateFiles(root))
            if (OwnsFile(file, false) && IsPlainFile(file)) yield return file;

        foreach (string name in DiagnosticDirectories)
        {
            string subdirectory = Path.Combine(root, name);
            if (!IsPlainDirectory(subdirectory)) continue;
            foreach (string file in Directory.EnumerateFiles(subdirectory))
                if (OwnsFile(file, true) && IsPlainFile(file)) yield return file;
            foreach (string capture in Directory.EnumerateDirectories(subdirectory))
            {
                Match tagged = TaggedCapture.Match(Path.GetFileName(capture));
                if ((tagged.Success ? !Owned(tagged) : !allowUntagged) || !IsPlainDirectory(capture)) continue;
                foreach (string file in Directory.EnumerateFiles(capture, "*", new EnumerationOptions
                         { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    if (IsDiagnosticPayload(file)) yield return file;
            }
        }
    }

    private static bool IsPlainDirectory(string path) => Directory.Exists(path)
        && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static bool IsPlainFile(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static bool IsDiagnosticPayload(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".bin" or ".raw" or ".dds" or ".png" or ".jpg" or ".exr" or ".bmp" or ".json" or ".jsonl"
        or ".csv" or ".txt" or ".log" or ".dmp" or ".mdmp";

    public static bool DeleteCompletedArtifact(string path, DateTime cutoffUtc)
    {
        if (!IsPlainFile(path) || HysxFileLink.IsRuntimeBinary(path)) return false;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (File.GetLastWriteTimeUtc(input.SafeFileHandle) >= cutoffUtc) return false;
        File.Delete(path);
        return true;
    }
}
