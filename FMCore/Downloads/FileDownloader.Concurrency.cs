using System.Net;

namespace FMCore.Downloads;

public static partial class FileDownloader
{
    public const int MaximumConcurrency = 128;
    private const int DefaultConcurrency = 32;
    private static readonly ConcurrencyGate FileSlots = new();
    private static readonly ConcurrencyGate NetworkSlots = new();
    private static readonly object TuningLock = new();
    private static int _configuredConcurrency = DefaultConcurrency;
    private static int _currentConcurrency = DefaultConcurrency;
    private static long _sampleStart, _windowBytes, _nextIncrease, _nextDecrease;
    private static int _writes, _slowWrites;
    private static double _previousRate, _cpuMilliseconds;

    /// <summary>进程内文件和 HTTP 请求各自的并发上限。0 为自动，1–128 为手动，默认 32。</summary>
    public static int NetworkConcurrency
    {
        get => Volatile.Read(ref _configuredConcurrency);
        set
        {
            if (value is < 0 or > MaximumConcurrency)
                throw new ArgumentOutOfRangeException(nameof(value), "下载并发应为 0（自动）或 1–128。");
            lock (TuningLock)
            {
                if (_configuredConcurrency == value) return;
                Volatile.Write(ref _configuredConcurrency, value);
                SetLimit(value == 0 ? InitialConcurrency : value);
                _nextIncrease = _nextDecrease = 0;
                StartWindow(Environment.TickCount64, 0);
            }
        }
    }

    /// <summary>当前实际采用的上限。降低上限时，在途文件和请求自然结束。</summary>
    public static int CurrentNetworkConcurrency => Volatile.Read(ref _currentConcurrency);
    private static int InitialConcurrency => Math.Clamp(Environment.ProcessorCount, 4, 24);

    // 整合包需要单独处理每个文件的备用来源和错误，仍与内置批量下载共用文件并发限制。
    public static Task ForEachDownloadAsync(int count, int maxConcurrency,
        Func<int, CancellationToken, ValueTask> download, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrency);
        ArgumentNullException.ThrowIfNull(download);
        ResetAfterIdle();
        return Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(maxConcurrency, MaximumConcurrency),
            CancellationToken = cancellationToken
        }, async (index, token) =>
        {
            await FileSlots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                await download(index, token).ConfigureAwait(false);
            }
            finally { FileSlots.Release(); }
        });
    }

    // 上一轮的网络状况不代表新任务。批次之间短暂停顿时保留已经找到的并发数。
    private static void ResetAfterIdle()
    {
        if (NetworkConcurrency != 0 || Environment.TickCount64 - Volatile.Read(ref _sampleStart) < 15000) return;
        lock (TuningLock)
        {
            long now = Environment.TickCount64;
            if (_configuredConcurrency != 0 || now - _sampleStart < 15000 || !FileSlots.Idle || !NetworkSlots.Idle) return;
            SetLimit(InitialConcurrency);
            StartWindow(now, 0);
        }
    }

    private static void SetLimit(int limit)
    {
        FileSlots.Resize(limit);
        NetworkSlots.Resize(limit);
        Volatile.Write(ref _currentConcurrency, limit);
    }

    private static void StartWindow(long now, double rate)
    {
        Volatile.Write(ref _sampleStart, now);
        _cpuMilliseconds = Environment.CpuUsage.TotalTime.TotalMilliseconds;
        _windowBytes = 0;
        _writes = _slowWrites = 0;
        _previousRate = rate;
    }

    // 只统计真实的网络写入。缓存命中不会抬高测速结果，空闲时无需后台定时器。
    private static void ObserveWrite(int bytes, long started)
    {
        if (NetworkConcurrency != 0) return;
        long now = Environment.TickCount64;
        lock (TuningLock)
        {
            if (_configuredConcurrency != 0) return;
            _windowBytes += bytes;
            _writes++;
            if (now - started >= 80) _slowWrites++;
            var elapsed = now - _sampleStart;
            if (elapsed < 1000) return;

            double rate = (double)_windowBytes / elapsed;
            double cpu = (Environment.CpuUsage.TotalTime.TotalMilliseconds - _cpuMilliseconds)
                / (elapsed * Environment.ProcessorCount);
            int current = _currentConcurrency;
            if (elapsed > 15000)
            {
                // 空闲后的首次写入不参与速率比较。
                StartWindow(now, 0);
                return;
            }

            bool busy = cpu >= .85 || (_slowWrites >= 3 && _slowWrites * 5 >= _writes);
            bool saturated = FileSlots.Saturated || NetworkSlots.Saturated;
            if (now >= _nextDecrease && (busy || (saturated && _previousRate > 0 && rate < _previousRate * .72)))
            {
                SetLimit(Math.Max(1, current * 3 / 4));
                _nextIncrease = now + 3000;
                _nextDecrease = now + 1500;
                rate = 0;
            }
            else if (!busy && saturated && now >= _nextIncrease && current < MaximumConcurrency)
            {
                // 吞吐在增长时每秒增加约一半。进入平台期后降低试探频率。
                if (_previousRate == 0 || rate > _previousRate * 1.05)
                    SetLimit(Math.Min(MaximumConcurrency, current + Math.Clamp(current / 2, 1, 32)));
                else
                    _nextIncrease = now + 4000;
            }
            StartWindow(now, saturated ? rate : 0);
        }
    }

    private static void ObserveFailure(Exception error)
    {
        if (NetworkConcurrency != 0 || !IsTransientDownloadError(error)) return;
        lock (TuningLock)
        {
            long now = Environment.TickCount64;
            if (_configuredConcurrency != 0 || now < _nextDecrease) return;
            SetLimit(Math.Max(1, _currentConcurrency / 2));
            _nextDecrease = now + 1500;
            _nextIncrease = now + (error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } ? 8000 : 4000);
            StartWindow(now, 0);
        }
    }

    // 缩容只取回空位，已借出的名额在归还时抵扣。等待者由 SemaphoreSlim 处理排队和取消。
    private sealed class ConcurrencyGate
    {
        private readonly SemaphoreSlim _slots = new(DefaultConcurrency, MaximumConcurrency);
        private int _limit = DefaultConcurrency, _retiring;
        public bool Idle => _slots.CurrentCount == _limit;
        public bool Saturated => _slots.CurrentCount <= _limit / 4;
        public Task WaitAsync(CancellationToken token) => _slots.WaitAsync(token);

        public void Release()
        {
            lock (this)
            {
                if (_retiring > 0) _retiring--;
                else _slots.Release();
            }
        }

        public void Resize(int limit)
        {
            lock (this)
            {
                _retiring += _limit - limit;
                _limit = limit;
                while (_retiring > 0 && _slots.Wait(0)) _retiring--;
                if (_retiring < 0)
                {
                    _slots.Release(-_retiring);
                    _retiring = 0;
                }
            }
        }
    }
}
