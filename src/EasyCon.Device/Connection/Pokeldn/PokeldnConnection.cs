using System.Diagnostics;

namespace EasyDevice.Connection.Pokeldn;

/// <summary>串行请求/ACK、状态轮询和停止释放共用一条工作循环，不在 UI 线程进行 I/O。</summary>
internal sealed class PokeldnConnection(string endpoint, IPokeldnTransport transport, bool orderedSerial = false, TimeProvider? waitClock = null) : IConnection
{
    private readonly object _gate = new();
    private readonly TimeProvider _waitClock = waitClock ?? TimeProvider.System;
    private sealed record PendingReport(byte[] Payload, byte[] Packed, long Submitted);
    private const int SerialQueueCapacity = 32;
    private const int SerialBudgetMilliseconds = 120;
    private const int BlueRetroWaitSeconds = 120;
    private static readonly PendingReport Neutral = Snapshot(new SwitchReport());
    private PendingReport _lastSubmitted = Neutral;
    private PendingReport? _lastSent;
    private long _lastAckAt;
    private long _statusReadAt;
    private bool _inFlight;
    private volatile bool _inputReady;
    private volatile string? _inputStatus;
    private string? _inputFault;
    private long _waitingSince;
    private string? _serialIssue;
    private SerialTrace? _trace;

    private sealed class SerialTrace(PokeldnStatus baseline)
    {
        public PokeldnStatus Baseline { get; } = baseline;
        public int Sent;
        public int RightDown;
        public int RightUp;
        public int LeftDown;
        public int LeftUp;
        public int ADown;
        public int AUp;
        public byte Hat = 8;
        public bool ADownState;
        public double MaxAckMilliseconds;
        public string? FirstFault;
        public int? FirstDivergence;
        public int? FirstADivergence;
        public int FirstFaultAfterAck;

        public void ObserveDrainedStatus(PokeldnStatus current)
        {
            if (current.BlueRetro?.Drained != true || Baseline.Boots != current.Boots)
                return;
            if (FirstDivergence == null && Baseline.Counters is { } before && current.Counters is { } after
                && (unchecked(after.RightDown - before.RightDown) != RightDown
                    || unchecked(after.RightUp - before.RightUp) != RightUp
                    || unchecked(after.LeftDown - before.LeftDown) != LeftDown
                    || unchecked(after.LeftUp - before.LeftUp) != LeftUp))
                FirstDivergence = Sent;
            if (FirstADivergence == null && Baseline.AKeyCounters is { } aBefore && current.AKeyCounters is { } aAfter
                && (unchecked(aAfter.Down - aBefore.Down) != ADown || unchecked(aAfter.Up - aBefore.Up) != AUp))
                FirstADivergence = Sent;
        }

        public void Acknowledge(byte hat, ushort buttons, double ackMilliseconds)
        {
            Sent++;
            MaxAckMilliseconds = Math.Max(MaxAckMilliseconds, ackMilliseconds);
            if (Hat is >= 1 and <= 3 && hat is not (>= 1 and <= 3)) RightUp++;
            if (Hat is not (>= 1 and <= 3) && hat is >= 1 and <= 3) RightDown++;
            if (Hat is >= 5 and <= 7 && hat is not (>= 5 and <= 7)) LeftUp++;
            if (Hat is not (>= 5 and <= 7) && hat is >= 5 and <= 7) LeftDown++;
            bool aDown = (buttons & (ushort)SwitchButton.A) != 0;
            if (aDown && !ADownState) ADown++;
            if (!aDown && ADownState) AUp++;
            ADownState = aDown;
            Hat = hat;
        }

        public string Summary(PokeldnStatus current)
        {
            string text = $"联机核对：串口 ACK {Sent} 条（A {ADown}/{AUp}，右 {RightDown}/{RightUp}，左 {LeftDown}/{LeftUp}，按下/松开；最长 ACK {MaxAckMilliseconds:F1} ms）";
            if (Baseline.Counters is { } before && current.Counters is { } after && Baseline.Boots == current.Boots)
                text += $"；板端 HID 完成：右 {unchecked(after.RightDown - before.RightDown)}/{unchecked(after.RightUp - before.RightUp)}，左 {unchecked(after.LeftDown - before.LeftDown)}/{unchecked(after.LeftUp - before.LeftUp)}，发送失败 {unchecked(after.Failed - before.Failed)}";
            else
                text += "；无同次开机的 HID 计数";
            if (Baseline.AKeyCounters is { } aBefore && current.AKeyCounters is { } aAfter && Baseline.Boots == current.Boots)
                text += $"，A {unchecked(aAfter.Down - aBefore.Down)}/{unchecked(aAfter.Up - aBefore.Up)}";
            if (FirstADivergence is { } aDivergence)
                text += $"；首次发现 A 计数差异：ACK #{aDivergence} 后";
            if (FirstDivergence is { } divergence)
                text += $"；首次发现方向计数差异：ACK #{divergence} 后";
            if (FirstFault != null) text += $"；首个异常在 ACK #{FirstFaultAfterAck} 后：{FirstFault}";
            return text;
        }
    }

    public override void StartInputTrace()
    {
        lock (_gate)
        {
            if (orderedSerial && _padStatus is { } status)
                _trace = new(status);
        }
    }

    public override string? EndInputTrace()
    {
        lock (_gate)
        {
            SerialTrace? trace = _trace;
            _trace = null;
            return trace != null && _padStatus is { } status ? trace.Summary(status) : null;
        }
    }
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
                    return _statusReadAt >= _lastAckAt && status.Drained;
                return Stopwatch.GetElapsedTime(_lastAckAt).TotalMilliseconds >= 30;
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
            if (orderedSerial)
            {
                _waitingSince = _waitClock.GetTimestamp();
                UpdateSerialStatus(_padStatus, null);
                token.ThrowIfCancellationRequested();
                CurrentStatus = Status.Connected;
                RunOrderedSerial(token);
                return;
            }

            Release(token);
            token.ThrowIfCancellationRequested();
            CurrentStatus = Status.Connected;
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
                try { if (!orderedSerial || _padStatus?.BlueRetro == null) transport.SendReport(Neutral.Payload, release.Token); }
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
        bool sawExtendedStatus = _padStatus!.BlueRetro != null;
        bool releasePending = true;
        bool stopAcknowledged = false;
        bool pollImmediately = true;
        while (Volatile.Read(ref _disconnected) == 0 && !token.IsCancellationRequested)
        {
            try
            {
                string? fault;
                lock (_gate)
                {
                    fault = _inputFault;
                    _inputFault = null;
                }

                if (fault != null)
                {
                    InterruptSerial(fault, force: true);
                    releasePending = true;
                    stopAcknowledged = false;
                }

                if (pollImmediately || poll.ElapsedMilliseconds >= 200)
                {
                    pollImmediately = false;
                    PokeldnStatus previous = _padStatus!;
                    PokeldnStatus current = transport.GetStatus(token);
                    if (sawExtendedStatus && current.BlueRetro == null)
                        throw new PokeldnProtocolException("缺少已协商的 BlueRetro 状态扩展");
                    sawExtendedStatus |= current.BlueRetro != null;
                    lock (_gate)
                    {
                        Volatile.Write(ref _padStatus, current);
                        _statusReadAt = Stopwatch.GetTimestamp();
                        if (_inputReady && !releasePending) _trace?.ObserveDrainedStatus(current);
                    }
                    string? changed = GetHardwareInterruption(previous, current);
                    if (_inputReady && (changed != null || !current.InputReady || current.Playing))
                    {
                        InterruptSerial(changed ?? (current.Playing ? "检测到板载宏开始播放" : "BlueRetro 已断开"));
                        releasePending = true;
                        stopAcknowledged = false;
                    }
                    else if (changed != null)
                    {
                        releasePending = true;
                        stopAcknowledged = false;
                    }

                    _serialIssue = null;
                    if (releasePending && !stopAcknowledged)
                    {
                        // STATUS fences a late ACK from a timed-out command before another command is sent.
                        transport.Stop(token);
                        if (current.BlueRetro == null) Send(Neutral, token);
                        stopAcknowledged = true;
                        pollImmediately = true;
                    }
                    else if (releasePending && current.InputReady && !current.Playing
                        && (current.BlueRetro?.Drained ?? true))
                    {
                        lock (_gate)
                        {
                            if (_inputFault == null)
                            {
                                releasePending = false;
                                _inputReady = true;
                                _lastSent = null;
                            }
                        }
                        if (!releasePending) NotifyInputReleased();
                    }
                    UpdateSerialStatus(current, null);
                    poll.Restart();
                }

                bool expired = false;
                bool hasWork = false;
                PendingReport? report = null;
                lock (_gate)
                {
                    if (_queue.TryPeek(out report) && !releasePending)
                    {
                        if (report == null)
                            hasWork = true;
                        else if (_inputReady)
                        {
                            expired = Stopwatch.GetElapsedTime(report.Submitted).TotalMilliseconds >= SerialBudgetMilliseconds;
                            // Submission already reflects the script's timing. Reapplying the gap after
                            // each acknowledgement turns UART round trips and status polls into cumulative lag.
                            hasWork = !expired;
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
                    InterruptSerial("电脑端报告已超过 120 ms 时序预算");
                    releasePending = true;
                    stopAcknowledged = false;
                    continue;
                }
                if (!hasWork)
                {
                    if (!pollImmediately) WaitHandle.WaitAny(handles, 25);
                    continue;
                }
                if (report == null)
                {
                    pollImmediately = true;
                    releasePending = true;
                    stopAcknowledged = false;
                    continue;
                }

                long writeStarted = Stopwatch.GetTimestamp();
                Send(report, token, _padStatus?.BlueRetro);
                lock (_gate)
                {
                    _lastAckAt = Stopwatch.GetTimestamp();
                    _lastSent = report;
                    _trace?.Acknowledge(report.Payload[2], (ushort)(report.Payload[0] | (report.Payload[1] << 8)), Stopwatch.GetElapsedTime(writeStarted, _lastAckAt).TotalMilliseconds);
                }
            }
            catch (Exception ex) when (ex is TimeoutException or PokeldnProtocolException or PokeldnRejectedException)
            {
                _serialIssue = ex.Message;
                InterruptSerial(ex.Message);
                releasePending = true;
                stopAcknowledged = false;
                poll.Restart();
                WaitHandle.WaitAny(handles, 200);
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

    private void InterruptSerial(string reason, bool force = false)
    {
        bool interrupted;
        lock (_gate)
        {
            interrupted = _inputReady || force;
            if (interrupted && _trace is { FirstFault: null } trace)
            {
                trace.FirstFault = reason;
                trace.FirstFaultAfterAck = trace.Sent;
            }
            _inputReady = false;
            _queue.Clear();
            _lastSubmitted = Neutral;
        }
        if (interrupted)
            _waitingSince = _waitClock.GetTimestamp();
        UpdateSerialStatus(_padStatus!, interrupted ? reason : null);
    }

    private void UpdateSerialStatus(PokeldnStatus status, string? interruption)
    {
        string text;
        if (_inputReady)
            text = "手柄握手完成，可运行";
        else
        {
            int seconds = (int)_waitClock.GetElapsedTime(_waitingSince).TotalSeconds;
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
            if (_serialIssue != null && _serialIssue != fault) phase += $"，串口响应待恢复";
            text = seconds >= BlueRetroWaitSeconds ? $"单片机在线，回连超过 120 秒，仍在监听（已等 {seconds} 秒，{phase}）"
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