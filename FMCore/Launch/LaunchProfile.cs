using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FMCore.Java;
using FMCore.Versions;

namespace FMCore.Launch;

// 只在同一个 MinecraftLauncher 的检查和下一次启动间传递。缓存声明，不缓存账号、命令行或文件校验结果。
internal sealed class LaunchProfile
{
    private readonly Dictionary<string, byte[]> _digests = new(StringComparer.Ordinal);
    private readonly List<MinecraftVersion> _versions = [];
    private readonly Dictionary<string, JsonObject> _documents = new(StringComparer.Ordinal);

    internal MinecraftVersion Version => Chain[0];
    internal IReadOnlyList<MinecraftVersion> Chain { get; }
    internal bool Modern { get; }
    internal JavaInfo? Java { get; set; }
    internal (string MainClass, string Template, string VersionType)? LegacyArguments { get; set; }
    internal ModernArgumentTemplates? Arguments { get; set; }
    internal IReadOnlyList<JsonObject>? Libraries { get; set; }

    internal JsonObject Document(MinecraftVersion version) => _documents[version.Directory];
    internal MinecraftVersion Find(string id) => MinecraftVersionReader.FindUnique(id, _versions);

    internal LaunchProfile(string id, string root, CancellationToken token, bool forCheckOnly = false)
    {
        var reader = new MinecraftVersionReader();
        foreach (var directory in reader.GetVersionDirectories(root))
        {
            token.ThrowIfCancellationRequested();
            var path = MinecraftVersionReader.GetJsonPath(directory);
            var text = File.ReadAllText(path);
            var data = MinecraftVersionReader.ParseJson(text, path);
            _versions.Add(MinecraftVersionReader.ParseVersion(directory, data));
            if (!forCheckOnly) _digests.Add(directory, Digest(text));
            if (_versions[^1].Id == id) _documents.TryAdd(directory, data);
        }

        Chain = LibraryResolver.GetValidatedChain(Find(id), root, _versions);
        // 无关版本只保留元数据，避免把整个 versions 目录的 JSON 常驻内存。
        foreach (var item in Chain.Skip(1))
        {
            token.ThrowIfCancellationRequested();
            var path = MinecraftVersionReader.GetJsonPath(item.Directory);
            var text = File.ReadAllText(path);
            if (!forCheckOnly && !_digests[item.Directory].AsSpan().SequenceEqual(Digest(text)))
                throw new IOException($"检查期间父版本文件已更改，请重试：{path}");
            _documents.Add(item.Directory, MinecraftVersionReader.ParseJson(text, path));
        }
        Modern = Chain.Any(item => Document(item).ContainsKey("arguments"));
    }

    // 重新枚举可发现新增的同名版本。比较内容可识别时间戳和长度都没变的修改。
    internal bool Matches(string root, CancellationToken token)
    {
        var directories = new MinecraftVersionReader().GetVersionDirectories(root);
        if (directories.Length != _digests.Count) return false;
        foreach (var directory in directories)
        {
            token.ThrowIfCancellationRequested();
            if (!_digests.TryGetValue(directory, out var digest)) return false;
            var text = File.ReadAllText(MinecraftVersionReader.GetJsonPath(directory));
            if (!digest.AsSpan().SequenceEqual(Digest(text))) return false;
        }
        return true;
    }

    private static byte[] Digest(string text) =>
        SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()));
}
