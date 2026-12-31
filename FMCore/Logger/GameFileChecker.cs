using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FMCore.Downloads;
using FMCore.Installer;
using FMCore.Launch;

namespace FMCore.Logger;

public sealed class GameFileChecker
{
    private readonly string _versionId;
    private readonly string _root;
    private readonly string _architecture;

    public string? GameDirectory { get; init; }

    public GameFileChecker(
        string versionId,
        string minecraftRoot,
        Architecture? targetArchitecture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(versionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(minecraftRoot);

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("当前文件检查只支持 Windows。");

        _versionId = versionId;
        _root = PathSafety.RequireDirectoryPath(minecraftRoot);
        _architecture = (targetArchitecture ?? RuntimeInformation.OSArchitecture) switch
        {
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new NotSupportedException("只支持 x86、x64 或 arm64 目标架构。")
        };
    }

    public Task<GameFileCheckResult> CheckAsync(
        Action<GameFileCheckProgress>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run(
            () => CheckCoreAsync(onProgress, cancellationToken),
            cancellationToken);
    }

    private async Task<GameFileCheckResult> CheckCoreAsync(
        Action<GameFileCheckProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        void Report(int count, int total, string? path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onProgress?.Invoke(new GameFileCheckProgress(count, total, path));
            cancellationToken.ThrowIfCancellationRequested();
        }

        Report(0, 0, null);

        // 使用已有本地解析器，不访问 Maven 或其他在线服务。
        // 已在后台任务中。两份清单使用同一组版本声明，不重复遍历所有游戏实例。
        var profile = new LaunchProfile(_versionId, _root, cancellationToken, forCheckOnly: true);
        var binaries = GameFileDownloadPlanner.Read(_versionId, _root, _architecture, cancellationToken, profile);
        var metadata = ResourceDownloadPlanner.ReadMetadata(_versionId, _root, cancellationToken, profile);

        // 现有资源清单首项固定为资源索引。
        DownloadRequest index = metadata[0];
        ResourceDownloadPlanner.ValidateIndexSize(index);

        int checkedFiles = 0;
        int verifiedFiles = 0;
        int knownFiles = checked(binaries.Count + metadata.Count);
        bool indexVerified = false;
        List<GameFileIssue> issues = [];

        // 每次仅有少量文件流在读。以清单顺序交付进度和问题，调用方不必处理并发回调。
        async Task CheckBatchAsync(int count, Func<int, CheckTarget> targetAt)
        {
            if (count == 0) return;
            var results = new (string? Path, GameFileIssue? Issue)[count];
            var next = 0;
            var options = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
            };

            await Parallel.ForAsync(0, count, options, async (i, token) =>
            {
                var file = targetAt(i);
                var issue = await InspectFileAsync(file.Name, file.Path, file.Size, file.Sha1,
                    file.Generated, token).ConfigureAwait(false);
                lock (results)
                {
                    token.ThrowIfCancellationRequested();
                    results[i] = (file.Path, issue);
                    while (next < count && results[next].Path is { } path)
                    {
                        var problem = results[next++].Issue;
                        // 基础文件清单紧跟客户端和依赖库的第一项是资源索引。
                        if (checkedFiles == binaries.Count) indexVerified = problem == null;
                        if (problem == null) verifiedFiles++;
                        else issues.Add(problem);
                        Report(++checkedFiles, knownFiles, path);
                    }
                }
            }).ConfigureAwait(false);
        }

        await CheckBatchAsync(knownFiles, i =>
        {
            if (i < binaries.Count)
            {
                var file = binaries[i];
                return new(file.Name, file.FilePath, file.DeclaredSize, file.DeclaredSha1, file.IsLocallyGenerated);
            }
            var request = metadata[i - binaries.Count];
            return new(i == binaries.Count ? "assetIndex" : "logging", request.FilePath, request.Size, request.Sha1);
        }).ConfigureAwait(false);

        bool objectsEnumerated = false;
        if (indexVerified)
        {
            // 解析器会再次校验它实际读取的索引字节。
            // 不从缺失或校验失败的索引推断资源文件清单。
            var assets = await ResourceDownloadPlanner.ReadAssetObjectsAsync(
                index, _root, cancellationToken,
                gameDirectory: GameDirectory ?? profile.Version.Directory).ConfigureAwait(false);

            objectsEnumerated = true;
            knownFiles = checked(knownFiles + assets.Requests.Count + assets.Mappings.Count);

            await CheckBatchAsync(assets.Requests.Count + assets.Mappings.Count, i =>
            {
                bool mapping = i >= assets.Requests.Count;
                var request = mapping ? assets.Mappings[i - assets.Requests.Count].Request : assets.Requests[i];
                return new(mapping ? "assetMapping" : "assetObject", request.FilePath, request.Size, request.Sha1);
            }).ConfigureAwait(false);
        }

        Report(checkedFiles, knownFiles, null);

        return new GameFileCheckResult(
            checkedFiles, verifiedFiles, objectsEnumerated,
            Array.AsReadOnly(issues.ToArray()));
    }

    private readonly record struct CheckTarget(string Name, string Path, long? Size, string? Sha1, bool Generated = false);

    internal static async Task<GameFileIssue?> InspectFileAsync(
        string name,
        string path,
        long? expectedSize,
        string? expectedSha1,
        bool generated,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        GameFileIssue Issue(GameFileIssueKind kind, string message) =>
            new(name, path, kind, message, generated);

        FileStream stream;
        try
        {
            stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            return Issue(GameFileIssueKind.Missing,
                generated ? "本地生成文件缺失，请重新运行对应加载器安装器。" : "文件缺失。");
        }
        catch (DirectoryNotFoundException)
        {
            return Issue(GameFileIssueKind.Missing,
                generated ? "本地生成文件缺失，请重新运行对应加载器安装器。" : "文件所在目录缺失。");
        }

        await using (stream)
        {
            if (expectedSize is long size && stream.Length != size)
                return Issue(GameFileIssueKind.SizeMismatch,
                    $"预期 {size} 字节，实际 {stream.Length} 字节。");

            if (!string.IsNullOrWhiteSpace(expectedSha1))
            {
                byte[] hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
                string actualSha1 = Convert.ToHexString(hash).ToLowerInvariant();
                if (!actualSha1.Equals(expectedSha1, StringComparison.OrdinalIgnoreCase))
                    return Issue(GameFileIssueKind.Sha1Mismatch,
                        $"SHA-1 不符。预期 {expectedSha1}，实际 {actualSha1}。");
            }

            List<string> missing = [];
            if (expectedSize is null)
                missing.Add("size");
            if (string.IsNullOrWhiteSpace(expectedSha1))
                missing.Add("sha1");

            if (missing.Count != 0)
                return Issue(GameFileIssueKind.MetadataMissing,
                    $"缺少 {string.Join("、", missing)} 声明，无法离线确认文件内容。");

            return null;
        }
    }
}
