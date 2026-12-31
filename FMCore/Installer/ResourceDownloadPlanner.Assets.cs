using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FMCore.Downloads;
using FMCore.Versions;

namespace FMCore.Installer;

internal sealed record AssetDownloadPlan(
    string ObjectsDirectory,
    IReadOnlyList<DownloadRequest> Requests,
    IReadOnlyList<AssetMapping> Mappings,
    IReadOnlyList<string> MappingDirectories);

internal sealed record AssetMapping(string SourcePath, DownloadRequest Request);

internal static partial class ResourceDownloadPlanner
{
    internal const int MaximumIndexBytes = 16 * 1024 * 1024;

    internal static void ValidateIndexSize(
        DownloadRequest indexRequest)
    {
        ArgumentNullException.ThrowIfNull(indexRequest);

        if (indexRequest.Size <= 0
            || indexRequest.Size > MaximumIndexBytes)
        {
            throw new InvalidDataException(
                "资源索引大小必须大于 0，且不能超过 16 MiB。");
        }
    }

    internal static Task<AssetDownloadPlan> ReadAssetObjectsAsync(
        DownloadRequest indexRequest,
        string minecraftRoot,
        CancellationToken cancellationToken = default,
        string? gameDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(indexRequest);
        ArgumentException.ThrowIfNullOrWhiteSpace(minecraftRoot);

        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run(
            () => ReadAssetObjectsCoreAsync(
                indexRequest,
                minecraftRoot,
                gameDirectory ?? minecraftRoot,
                cancellationToken),
            cancellationToken);
    }

    private static async Task<AssetDownloadPlan>
        ReadAssetObjectsCoreAsync(
            DownloadRequest indexRequest,
            string minecraftRoot,
            string gameDirectory,
            CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DownloadRequest request =
            FileDownloader.NormalizeRequest(indexRequest);

        ValidateIndexSize(request);

        string assetsRoot = PathSafety.RequireDirectoryPath(
            Path.Combine(minecraftRoot, "assets"));

        if (!PathSafety.IsWithin(request.FilePath, assetsRoot))
        {
            throw new InvalidDataException(
                "资源索引不属于指定的 assets 目录。");
        }

        string objectsDirectory = PathSafety.RequireDirectoryPath(
            Path.Combine(assetsRoot, "objects"));

        if (!PathSafety.IsWithin(objectsDirectory, assetsRoot))
        {
            throw new InvalidDataException(
                "资源对象目录越出了 assets 目录。");
        }

        await using FileStream stream = new(
            request.FilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous
                | FileOptions.SequentialScan);

        if (stream.Length != request.Size)
        {
            throw new InvalidDataException(
                "资源索引大小与版本声明不一致。");
        }

        byte[] bytes = new byte[(int)request.Size];

        await stream.ReadExactlyAsync(
            bytes.AsMemory(),
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        string actualSha1 = Convert.ToHexString(
            SHA1.HashData(bytes)).ToLowerInvariant();

        if (actualSha1 != request.Sha1)
        {
            throw new InvalidDataException(
                "资源索引 SHA-1 与版本声明不一致。");
        }

        // JSON 解析跳过可选的 UTF-8 BOM，
        // 上面的哈希校验仍然使用全部原始字节。
        int offset = bytes.Length >= 3
            && bytes[0] == 0xEF
            && bytes[1] == 0xBB
            && bytes[2] == 0xBF
                ? 3
                : 0;

        JsonObject index =
            JsonNode.Parse(bytes.AsSpan(offset)) as JsonObject
            ?? throw new InvalidDataException(
                "资源索引的最外层必须是 JSON 对象。");

        AssetLayout layout = AssetLayout.Read(index, minecraftRoot,
            Path.GetFileNameWithoutExtension(request.FilePath), gameDirectory);

        if (index["objects"] is not JsonObject entries)
        {
            throw new InvalidDataException(
                "资源索引的 objects 必须是 JSON 对象。");
        }

        Dictionary<string, DownloadRequest> requests =
            new(StringComparer.Ordinal);

        Dictionary<string, AssetMapping> mappings = new(PathSafety.Comparer);
        // 仅在本次索引解析内复用 00..ff 目录。写入仍通过下载器重新解析目标。
        Dictionary<string, string> buckets = new(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.Value is not JsonObject file)
            {
                throw new InvalidDataException(
                    $"资源 {entry.Key} 的声明必须是对象。");
            }

            string hash = MinecraftVersionReader.ReadRequiredString(
                file,
                "hash",
                $"资源 {entry.Key} 缺少有效的 hash。");

            if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
            {
                throw new InvalidDataException(
                    $"资源 {entry.Key} 的 hash 格式错误。");
            }

            hash = hash.ToLowerInvariant();

            if (file["size"] is not JsonValue sizeValue
                || !sizeValue.TryGetValue<long>(out long size)
                || size < 0)
            {
                throw new InvalidDataException(
                    $"资源 {entry.Key} 的 size 必须是非负整数。");
            }

            if (!requests.TryGetValue(hash, out DownloadRequest? source))
            {
                string prefix = hash[..2];
                if (!buckets.TryGetValue(prefix, out var bucket))
                {
                    bucket = Path.Combine(objectsDirectory, prefix);
                    var info = new DirectoryInfo(bucket);
                    // objectsDirectory 已解析，两位前缀不能包含分隔符。链接或文件冲突交回通用检查。
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                        bucket = PathSafety.RequireDirectoryPath(bucket);
                    if (!PathSafety.IsWithin(bucket, objectsDirectory))
                        throw new InvalidDataException("资源对象目录越出了目标目录。");
                    buckets.Add(prefix, bucket);
                }
                // 文件名是已验证的十六进制哈希。逐个检查叶节点，链接和目录走下载器的完整路径检查。
                source = new DownloadRequest
                {
                    Url = $"https://resources.download.minecraft.net/{prefix}/{hash}",
                    FilePath = Path.Combine(bucket, hash),
                    Size = size,
                    Sha1 = hash
                };
                var attributes = new FileInfo(source.FilePath).Attributes;
                if (attributes != (FileAttributes)(-1)
                    && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    source = FileDownloader.NormalizeRequest(source);
                // 用最终解析出的目标判断边界，不为每个对象重复遍历同一条目录链。
                if (!PathSafety.IsWithin(source.FilePath, objectsDirectory)
                    || PathSafety.Comparer.Equals(source.FilePath, objectsDirectory))
                    throw new InvalidDataException("资源对象路径越出了目标目录。");
                requests.Add(hash, source);
            }
            else if (source.Size != size)
            {
                throw new InvalidDataException($"同一资源哈希声明了不同大小：{hash}");
            }

            // 一个哈希可以有多个逻辑名称；对象去重不应丢失任何映射。
            foreach (string directory in layout.MappingDirectories)
            {
                string target = AssetLayout.ResolveWithin(directory, entry.Key);
                if (mappings.TryGetValue(target, out AssetMapping? previous))
                {
                    if (previous.Request.Sha1 != hash)
                        throw new InvalidDataException($"资源映射目标冲突：{entry.Key}");
                    continue;
                }
                mappings.Add(target, new AssetMapping(source.FilePath,
                    FileDownloader.NormalizeRequest(new DownloadRequest
                    {
                        Url = source.Url, FilePath = target, Size = size, Sha1 = hash
                    })));
            }
        }

        foreach (string target in mappings.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (string? parent = Path.GetDirectoryName(target);
                 parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (mappings.ContainsKey(parent))
                    throw new InvalidDataException($"资源映射文件与父目录冲突：{parent}");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        return new AssetDownloadPlan(
            objectsDirectory,
            Array.AsReadOnly(requests.Values.ToArray()),
            Array.AsReadOnly(mappings.Values.ToArray()),
            layout.MappingDirectories);
    }

}
