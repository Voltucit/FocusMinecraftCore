using System.Net.Http;
using System.Security.Cryptography;
using FMCore.Installer;

namespace FMCore.Downloads;

public static partial class FileDownloader
{
    // 复用连接；每次操作通过自己的取消令牌控制超时。
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxConnectionsPerServer = MaximumConcurrency,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan
    };

    private static string? _userAgent;

    /// <summary>
    /// 所有下载请求统一携带的 User-Agent；留空则不发送（默认）。
    /// 由使用方在开始下载前设置一次，例如镜像站要求标识启动器名称与版本时。
    /// </summary>
    public static string? UserAgent
    {
        get => _userAgent;
        set => _userAgent = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static async Task<DownloadResult> DownloadOnceAsync(
        DownloadRequest request,
        string url,
        Action<DownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();



        string filePath = request.FilePath;
        string directory = Path.GetDirectoryName(filePath)!;
        string expectedSha1 = request.Sha1;

        string temporaryPath = Path.Combine(
            directory,
            $".fmcore-{Guid.NewGuid():N}.part");

        CancellationToken token = cancellationToken;

        bool temporaryCreated = false;
        Exception? failure = null;

        try
        {
            if (File.Exists(filePath))
            {
                string? existingSha1 =
                    await TryVerifyExistingAsync(
                        request,
                        token).ConfigureAwait(false);

                if (existingSha1 is not null)
                {
                    onProgress?.Invoke(new DownloadProgress(
                        filePath,
                        request.Size,
                        request.Size)
                    {
                        AlreadyPresent = true
                    });

                    token.ThrowIfCancellationRequested();

                    return new DownloadResult(
                        filePath,
                        request.Size,
                        existingSha1,
                        AlreadyPresent: true);
                }
            }

            onProgress?.Invoke(new DownloadProgress(
                filePath, 0, request.Size));

            try
            {
                string? segmentedSha1 = await TryDownloadSegmentsAsync(request, url, temporaryPath, onProgress,
                    () => temporaryCreated = true, token).ConfigureAwait(false);
                if (segmentedSha1 != null)
                {
                    token.ThrowIfCancellationRequested();
                    var segmentedResult = await CommitAsync(request, temporaryPath, request.Size, segmentedSha1, token).ConfigureAwait(false);
                    temporaryCreated = false;
                    return segmentedResult;
                }
            }
            catch (RangeUnavailableException)
            {
                // Range 被忽略或中途失效时关闭全部分段，再退回同一来源的普通 GET。
                if (temporaryCreated) { File.Delete(temporaryPath); temporaryCreated = false; }
                onProgress?.Invoke(new DownloadProgress(filePath, 0, request.Size));
            }

            using HttpRequestMessage message = new(HttpMethod.Get, url);

            using var lease = await OpenResponseAsync(request, message, token).ConfigureAwait(false);
            HttpResponseMessage response = lease.Response;

            EnsureSuccessfulResponse(response);

            if (response.Content.Headers.ContentLength
                    is long contentLength
                && contentLength != request.Size)
            {
                throw new SourceContentException(
                    $"服务器返回的文件大小不匹配。" +
                    $"预期 {request.Size}，实际 {contentLength}。");
            }

            await using Stream source =
                await response.Content.ReadAsStreamAsync(token)
                    .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);

            long received = 0;
            string actualSha1;

            await using (FileStream output = new(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.Asynchronous
                    | FileOptions.SequentialScan))
            {
                temporaryCreated = true;

                using IncrementalHash hasher =
                    IncrementalHash.CreateHash(
                        HashAlgorithmName.SHA1);

                byte[] buffer = new byte[64 * 1024];

                while (true)
                {
                    int read = await ReadNetworkAsync(source, buffer.AsMemory(), request, token).ConfigureAwait(false);

                    if (read == 0)
                        break;

                    if (read > request.Size - received)
                        throw new SourceContentException(
                            "下载内容超过清单声明的大小。");

                    var writeStarted = Environment.TickCount64;
                    await output.WriteAsync(
                        buffer.AsMemory(0, read),
                        token).ConfigureAwait(false);

                    ObserveWrite(read, writeStarted);
                    hasher.AppendData(buffer, 0, read);
                    received += read;

                    onProgress?.Invoke(new DownloadProgress(
                        filePath,
                        received,
                        request.Size));
                }

                if (received != request.Size)
                    throw new SourceContentException(
                        $"下载文件大小不匹配。" +
                        $"预期 {request.Size}，实际 {received}。");

                actualSha1 = Convert.ToHexString(
                    hasher.GetHashAndReset()).ToLowerInvariant();

                if (actualSha1 != expectedSha1)
                    throw new SourceContentException(
                        "下载文件的 SHA-1 校验失败。");

                await output.FlushAsync(token)
                    .ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();

            DownloadResult result = await CommitAsync(
                request,
                temporaryPath,
                received,
                actualSha1,
                token).ConfigureAwait(false);

            temporaryCreated = false;

            return result;
        }

        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            if (temporaryCreated)
            {
                try
                {
                    // 仅删除本次成功创建的这一个临时文件。
                    File.Delete(temporaryPath);
                }
                catch (Exception cleanupError)
                {
                    if (failure is not null)
                    {
                        throw new AggregateException(
                            "下载失败，且临时文件清理失败。",
                            failure,
                            cleanupError);
                    }

                    throw new IOException(
                        "下载临时文件清理失败。",
                        cleanupError);
                }
            }
        }
    }

    private static async Task<string> VerifyExistingAsync(
        string filePath,
        long expectedSize,
        string expectedSha1,
        CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous
                | FileOptions.SequentialScan);

        if (stream.Length != expectedSize)
            throw new InvalidDataException(
                $"已有目标文件大小不匹配，保留原文件：{filePath}");

        byte[] hash = await SHA1.HashDataAsync(
            stream,
            cancellationToken).ConfigureAwait(false);

        string actualSha1 =
            Convert.ToHexString(hash).ToLowerInvariant();

        if (actualSha1 != expectedSha1)
            throw new InvalidDataException(
                $"已有目标文件 SHA-1 不匹配，保留原文件：{filePath}");

        return actualSha1;
    }
}
