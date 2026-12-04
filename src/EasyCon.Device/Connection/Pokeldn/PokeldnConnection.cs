using System.Diagnostics;

namespace EasyDevice.Connection.Pokeldn;

/// <summary>串行请求/ACK、状态轮询和停止释放共用一条工作循环，不在 UI 线程进行 I/O。</summary>
internal sealed class PokeldnConnection(string endpoint, IPokeldnTransport transport, bool orderedSerial = false) : IConnection
{
    private readonly object _gate = new();
    private sealed record PendingReport(byte[] Payload, byte[] Packed, long Submitted);
    private const int SerialQueueCapacity = 32;
    private const int SerialBudgetMilliseconds = 120;
    private static readonly PendingReport Neutral = Snapshot(new SwitchReport());
    private PendingReport _lastSubmitted = Neutral;
    private PendingReport? _lastSent;
    private long _lastSentAt;
    private long _statusReadAt;
    private bool _inFlight;
    private volatile bool _inputReady;
    private volatile string? _inputStatus;
    private string? _inputFault;
    private long _waitingSince;
    private readonly Queue<PendingReport?> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _cancel = new();
    private Task? _worker;
    private PokeldnStatus? _padStatus;
    private string? _lastError;
    private int _disconnected;
    private volatile Status _status = Status.Connecting;

    public override event BytesTransferedHandler BytesSent = delegate { };
    public override event StatusChangedHandler StatusChanged = delegate { };

    public override int ConnectTimeoutMilliseconds => transport.ConnectTimeoutMilliseconds;
    public override bool SupportsLegacyCommands => false;
    public override string FirmwareName => transport is PokeldnSerialTransport ? "pokeldn-pad (串口)" : "pokeldn-pad (本地服务)";
    public override string? FirmwareVersion => Volatile.Read(ref _padStatus)?.Version;
    public override bool? ConsoleConnected => Volatile.Read(ref _padStatus)?.Mounted;
    public override string? LastError => _lastError;
    public override bool InputReady => orderedSerial ? CurrentStatus == Status.Connected && _inputReady : base.InputReady;
    public override string? InputStatus => _inputStatus;
    public override bool ReportsDrained
    {
        get
        {
            lock (_gate)
            {
                if (_queue.Count != 0 || _inFlight || !_inputReady) return false;
                if (_lastSent == null) return true;
                if (_padStatus?.BlueRetro is { } status)
                    return _statusReadAt >= _lastSentAt && status.Drained;
                return Stopwatch.GetElapsedTime(_lastSentAt).TotalMilliseconds >= 30;
            }
        }
    }

    public override Status CurrentStatus
    {
        get => _status;
        protected set
        {
            if (_status == value)
                return;
            _status = value;
            StatusChanged(value);
        }
    }

    public override void Connect()
    {
        lock (_gate)
            _worker ??= Task.Run(Run);
    }

    public override void Write(params byte[] val)
        => throw new NotSupportedException("pokeldn-pad 不支持伊机控原生固件命令。");

    public override void WriteReport(SwitchReport report)
    {
        lock (_gate)
        {
            if (_disconnected != 0 || _cancel.IsCancellationRequested || CurrentStatus != Status.Connected)
                return;
            PendingReport snapshot = Snapshot(report);
            if (orderedSerial)
            {
                if (!_inputReady || snapshot.Packed.AsSpan().SequenceEqual(_lastSubmitted.Packed))
                    return;
                if (_queue.Count >= SerialQueueCapacity)
                {
                    _inputReady = false;
                    _inputFault = "电脑端发送队列已满";
                    _queue.Clear();
                    _wake.Set();
                    return;
                }

                _lastSubmitted = snapshot;
            }

            if (_queue.Count >= 256)
            {
                _lastError = "pokeldn 发送队列已满，请降低脚本按键频率。";
                _cancel.Cancel();
                return;
            }
            _queue.Enqueue(snapshot);
            _wake.Set();
        }
    }

    public override void ClearQueue()
    {
        lock (_gate)
        {
            _queue.Clear();
            _lastSubmitted = Neutral;
            if (_disconnected == 0 && !_cancel.IsCancellationRequested && CurrentStatus == Status.Connected)
            {
                // STOP 同时中止固件宏并释放所有按键；仅发中立报告会被正在播放的宏忽略。
                _queue.Enqueue(null);
                _wake.Set();
            }
        }
    }

    public override void Disconnect()
    {
        if (Interlocked.Exchange(ref _disconnected, 1) != 0)
            return;
        // 已连接时先收完正在进行的 ACK。中途取消 ReadLine 会丢掉半行，后续释放请求
        // 可能误用迟到的 ACK；连接/扫描尚未完成时则立即取消。
        if (CurrentStatus != Status.Connected)
            _cancel.Cancel();
        _wake.Set();
        lock (_gate)
            _queue.Clear();
        Task? worker = _worker;
        if (worker == null)
        {
            transport.Dispose();
            return;
        }
        if (!worker.Wait(3500))
        {
            _cancel.Cancel();
            if (!worker.Wait(2500))
                transport.Dispose();
        }
    }

    private void Run()
    {
        bool opened = false;
        try
        {
            CancellationToken token = _cancel.Token;
            _padStatus = transport.Connect(token);
            opened = true;
            Release(token);
            if (orderedSerial)
            {
                _padStatus = transport.GetStatus(token);
                _waitingSince = Stopwatch.GetTimestamp();
                _inputReady = _padStatus.InputReady && !_padStatus.Playing;
                UpdateSerialStatus(_padStatus, null);
            }
            token.ThrowIfCancellationRequested();
            CurrentStatus = Status.Connected;
            if (orderedSerial)
            {
                RunOrderedSerial(token);
                return;
            }

            Stopwatch poll = Stopwatch.StartNew();
            while (Volatile.Read(ref _disconnected) == 0 && !token.IsCancellationRequested)
            {
                // 队列锁不覆盖 I/O：慢 BLE 请求不能阻塞 UI/Reset，也不能在锁内回调宿主。
                // ClearQueue 丢弃排队项；已出队的一条结束后，下一条必为 STOP。
                bool hasWork;
                PendingReport? report;
                lock (_gate)
                    hasWork = _queue.TryDequeue(out report);
                if (hasWork)
                {
                    token.ThrowIfCancellationRequested();
                    if (report == null)
                        transport.Stop(token);
                    else
                        Send(report, token);
                }
                if (poll.ElapsedMilliseconds >= 1000)
                {
                    Volatile.Write(ref _padStatus, transport.GetStatus(token));
                    poll.Restart();
                }
                bool idle;
                lock (_gate)
                    idle = _queue.Count == 0;
                if (idle)
                    WaitHandle.WaitAny([_wake, token.WaitHandle], 100);
            }
        }
        catch (OperationCanceledException) when (_cancel.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _lastError = ex.Message;
        }
        finally
        {
            if (opened)
            {
                // 正常退出/停止时，UART 固件不会感知电脑关闭了端口，必须主动释放。
                using CancellationTokenSource release = new(TimeSpan.FromSeconds(2));
                try { transport.Stop(release.Token); }
                catch (Exception ex) { Debug.WriteLine(ex); }
                try { transport.SendReport(PokeldnProtocol.EncodeReport(new SwitchReport()), release.Token); }
                catch (Exception ex) { Debug.WriteLine(ex); }
                try { transport.Disconnect(release.Token); }
                catch (Exception ex) { Debug.WriteLine(ex); }
            }
            transport.Dispose();
            CurrentStatus = _lastError == null ? Status.Connecting : Status.Error;
        }
    }

    private void RunOrderedSerial(CancellationToken token)
    {
        Stopwatch poll = Stopwatch.StartNew();
        WaitHandle[] handles = [_wake, token.WaitHandle];
        while (Volatile.Read(ref _disconnected) == 0 && !token.IsCancellationRequested)
        {
            string? fault;
            lock (_gate)
            {
                fault = _inputFault;
                _inputFault = null;
            }

            if (fault != null)
                InterruptSerial(fault, token);

            if (poll.ElapsedMilliseconds >= 200)
            {
                PokeldnStatus previous = _padStatus!;
                PokeldnStatus current = transport.GetStatus(token);
                lock (_gate)
                {
                    Volatile.Write(ref _padStatus, current);
                    _statusReadAt = Stopwatch.GetTimestamp();
                }
                string? changed = GetHardwareInterruption(previous, current);
                if (_inputReady && (changed != null || !current.InputReady))
                    InterruptSerial(changed ?? "BlueRetro 已断开", token);
                else if (!_inputReady && current.InputReady && !current.Playing && changed == null)
                {
                    Release(token);
                    PokeldnStatus confirmed = transport.GetStatus(token);
                    Volatile.Write(ref _padStatus, confirmed);
                    lock (_gate)
                    {
                        if (_inputFault == null && confirmed.InputReady && !confirmed.Playing
                            && GetHardwareInterruption(current, confirmed) == null)
                            _inputReady = true;
                    }
                }
                else if (_inputReady && current.Playing)
                    InterruptSerial("检测到板载宏开始播放", token);

                UpdateSerialStatus(_padStatus!, null);
                poll.Restart();
            }

            bool expired = false;
            bool hasWork = false;
            PendingReport? report = null;
            int wait = 25;
            lock (_gate)
            {
                if (_queue.TryPeek(out report))
                {
                    if (report == null)
                        hasWork = true;
                    else if (_inputReady)
                    {
                        expired = Stopwatch.GetElapsedTime(report.Submitted).TotalMilliseconds >= SerialBudgetMilliseconds;
                        if (!expired)
                        {
                            // 延迟恢复后仍按原来的边沿间隔发送，避免把积压按键连发。
                            double hold = _lastSent == null ? 0 : Math.Min(30,
                                Stopwatch.GetElapsedTime(_lastSent.Submitted, report.Submitted).TotalMilliseconds);
                            double remaining = hold - Stopwatch.GetElapsedTime(_lastSentAt).TotalMilliseconds;
                            if (remaining <= 0) hasWork = true;
                            else wait = Math.Max(1, (int)Math.Ceiling(remaining));
                        }
                    }
                    if (hasWork)
                    {
                        _queue.Dequeue();
                        _inFlight = true;
                    }
                }
            }

            if (expired)
            {
                InterruptSerial("电脑端报告已超过 120 ms 时序预算", token);
                continue;
            }
            if (!hasWork)
            {
                WaitHandle.WaitAny(handles, wait);
                continue;
            }

            try
            {
                if (report == null)
                    Release(token);
                else
                {
                    Send(report, token, _padStatus?.BlueRetro);
                    lock (_gate)
                    {
                        _lastSentAt = Stopwatch.GetTimestamp();
                        _lastSent = report;
                    }
                }
            }
            catch (PokeldnRejectedException ex) when (report != null)
            {
                InterruptSerial(ex.Message, token);
            }
            finally
            {
                lock (_gate) _inFlight = false;
            }
        }
    }

    private static string? GetHardwareInterruption(PokeldnStatus previous, PokeldnStatus current)
    {
        if (previous.Boots != current.Boots)
            return "单片机已重启";
        if (previous.BlueRetro is not { } old || current.BlueRetro is not { } next)
            return null;
        if (old.Session != next.Session)
            return "BlueRetro 握手会话已更换";
        if (old.FaultGeneration == next.FaultGeneration)
            return null;
        return FaultText(next.Fault);
    }

    private void InterruptSerial(string reason, CancellationToken token)
    {
        lock (_gate)
        {
            _inputReady = false;
            _queue.Clear();
            _lastSubmitted = Neutral;
        }
        _waitingSince = Stopwatch.GetTimestamp();
        UpdateSerialStatus(_padStatus!, reason);
        Release(token);
    }

    private void UpdateSerialStatus(PokeldnStatus status, string? interruption)
    {
        string text;
        if (_inputReady)
            text = "手柄握手完成，可运行";
        else
        {
            int seconds = (int)Stopwatch.GetElapsedTime(_waitingSince).TotalSeconds;
            string phase = status.BlueRetro?.Phase switch
            {
                0 => "蓝牙初始化",
                1 => "等待回连",
                2 => "正在连接接收器",
                3 => "等待手柄握手",
                4 => "等待首个中立 HID 报告",
                5 => "等待串口中立确认",
                6 => "蓝牙连接恢复中",
                _ => "等待手柄握手"
            };
            string? fault = interruption ?? (status.BlueRetro is { Fault: > 0 } detail ? FaultText(detail.Fault) : null);
            if (fault != null) phase += $"，{fault}";
            text = seconds >= 10 ? $"单片机在线，本次回连超时（已等 {seconds} 秒，{phase}）"
                : $"单片机在线，等待 BlueRetro（已等 {seconds} 秒，{phase}）";
        }

        if (interruption != null || text != _inputStatus)
        {
            _inputStatus = text;
            NotifyInputStateChanged(interruption != null);
        }
    }

    private static string FaultText(byte fault) => fault switch
    {
        1 => "回连失败或超时",
        2 => "手柄握手超时",
        3 => "板载输入队列已满",
        4 => "板载输入报告已过时",
        5 => "HID 发送失败或超时",
        6 => "BlueRetro 已断开",
        _ => "板载输入报告执行失败"
    };

    private void Release(CancellationToken token)
    {
        transport.Stop(token);
        Send(Neutral, token);
        lock (_gate) _lastSent = null;
        NotifyInputReleased();
    }

    private static PendingReport Snapshot(SwitchReport report) =>
        new(PokeldnProtocol.EncodeReport(report), report.GetBytes(), Stopwatch.GetTimestamp());

    private void Send(PendingReport report, CancellationToken token, PokeldnBlueRetroStatus? guard = null)
    {
        transport.SendReport(guard == null ? report.Payload : PokeldnProtocol.GuardReport(report.Payload, guard), token);
        // 与 TTLSerialClient 保持同一事件契约；上层用打包后的中立报告确认释放。
        // pokeldn 额外等待固件/服务 ACK，但这仍不代表 NS 或游戏已确认输入。
        BytesSent(endpoint, report.Packed);
    }
}