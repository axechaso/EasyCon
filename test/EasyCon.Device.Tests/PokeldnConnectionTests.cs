using EasyDevice;
using EasyDevice.Connection;
using EasyDevice.Connection.Pokeldn;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace EasyCon.Device.Tests;

[TestFixture]
public class PokeldnConnectionTests
{
    [Test]
    public void RealDeviceLoop_SendsButtonsAndSticks_AndResetReleasesEverything()
    {
        FakeTransport transport = new();
        TestSwitch device = new(new PokeldnSerialClient("test", transport));
        try
        {
            Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0000088080808000")));
            Assert.That(SpinWait.SpinUntil(() => device.InputReady, 2000), Is.True);
            device.Down(ECKeyUtil.Button(SwitchButton.A));
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0400088080808000")));
            device.LeftDirection(DirectionKey.Up, true);
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0400088000808000")));
            device.Reset();
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0000088080808000")));
            device.LeftDirection(DirectionKey.Right, true);
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("000008FF80808000")));
        }
        finally
        {
            device.Disconnect();
        }
        Assert.That(transport.Stops, Is.GreaterThanOrEqualTo(3));
        Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0000088080808000")));
        Assert.That(transport.Disconnected, Is.True);
    }

    [Test]
    public void SerialSubmission_PreservesSameKeyEdgesAndCompleteCombination()
    {
        FakeTransport transport = new();
        TestSwitch device = new(new PokeldnSerialClient("test", transport));
        Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
        try
        {
            transport.TakeReport();
            Assert.That(SpinWait.SpinUntil(() => device.InputReady, 2000), Is.True);
            ECKey key = ECKeyUtil.Button(SwitchButton.A);
            device.Down(key);
            device.Up(key);
            device.ApplyReport(new SwitchReport { Button = (ushort)(SwitchButton.A | SwitchButton.B), HAT = 2 });
            device.ApplyReport(new SwitchReport());
            device.ApplyReport(new SwitchReport());
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0400088080808000")));
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0000088080808000")));
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0600028080808000")));
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0000088080808000")));
            Assert.That(transport.Reports.TryTake(out _, 70), Is.False);
        }
        finally { device.Disconnect(); }
    }

    [Test]
    public void SerialReadiness_RequiresNeutralAckAndRejectsAReplacementSession()
    {
        FakeTransport transport = new()
        {
            PadStatus = new(true, false, "1.3.0", new(4, 0, false, false, 5, 0))
        };
        TestSwitch device = new(new PokeldnSerialClient("test", transport));
        using ManualResetEventSlim lost = new(false);
        device.InputStateChanged += interrupted => { if (interrupted) lost.Set(); };
        Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
        try
        {
            Assert.That(device.IsConnected(), Is.True);
            Assert.That(device.InputReady, Is.False);
            device.Down(ECKeyUtil.Button(SwitchButton.A));
            Assert.That(transport.Reports.TryTake(out _, 70), Is.False);
            transport.PadStatus = new(true, false, "1.3.0", new(5, 0, true, true, 5, 0));
            Assert.That(SpinWait.SpinUntil(() => device.InputReady, 2000), Is.True);
            Assert.That(transport.Reports.TryTake(out _, 70), Is.False, "Extended STOP needs no duplicate neutral report");
            device.Down(ECKeyUtil.Button(SwitchButton.B));
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0200088080808000050000000000")));

            transport.PadStatus = new(true, false, "1.3.0", new(5, 6, true, true, 6, 1));
            Assert.That(lost.Wait(2000), Is.True, "Session replacement must interrupt even if mounted never appeared false");
            Assert.That(SpinWait.SpinUntil(() => device.InputReady, 2000), Is.True);
            Assert.That(transport.Reports.TryTake(out _, 70), Is.False);
            device.Down(ECKeyUtil.Button(SwitchButton.A));
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0400088080808000060001000000")));
        }
        finally { device.Disconnect(); }
    }

    [Test]
    public void SerialBacklog_FailsAndReleasesWithoutSendingExpiredReport()
    {
        FakeTransport transport = new();
        TestSwitch device = new(new PokeldnSerialClient("test", transport));
        Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
        using ManualResetEventSlim lost = new(false);
        device.InputStateChanged += interrupted => { if (interrupted) lost.Set(); };
        try
        {
            transport.TakeReport();
            Assert.That(SpinWait.SpinUntil(() => device.InputReady, 2000), Is.True);
            transport.BlockWrites = true;
            device.Down(ECKeyUtil.Button(SwitchButton.A));
            Assert.That(transport.WriteEntered.Wait(2000), Is.True);
            device.Down(ECKeyUtil.Button(SwitchButton.B));
            Thread.Sleep(150);
            transport.AllowWrite.Set();
            Assert.That(lost.Wait(2000), Is.True);
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0400088080808000")));
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0000088080808000")));
        }
        finally
        {
            transport.AllowWrite.Set();
            device.Disconnect();
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ResetConfirmation_WaitsForTransportAck_AndUsesPackedReportEvent(bool serialEntry)
    {
        FakeTransport transport = new();
        IConnection connection = serialEntry ? new PokeldnSerialClient("test", transport) : new PokeldnConnection("test", transport);
        TestSwitch device = new(connection);
        try
        {
            Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
            transport.TakeReport();
            Assert.That(SpinWait.SpinUntil(() => device.InputReady, 2000), Is.True);
            transport.BlockWrites = true;
            Task<bool> confirmed = device.ResetAndWaitForWriteAsync(TimeSpan.FromSeconds(3));
            Assert.That(transport.WriteEntered.Wait(2000), Is.True);
            Assert.That(confirmed.IsCompleted, Is.False, "Enqueuing a neutral report must not claim it was written");
            transport.AllowWrite.Set();
            Assert.That(await confirmed, Is.True);
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0000088080808000")));
        }
        finally
        {
            transport.AllowWrite.Set();
            device.Disconnect();
        }
    }

    [Test]
    public void LegacyCommands_AreRejectedWithoutWritingToPad()
    {
        FakeTransport transport = new();
        TestSwitch device = new(new PokeldnConnection("test", transport));
        try
        {
            Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
            transport.TakeReport();
            Assert.Multiple(() =>
            {
                Assert.That(device.SupportsLegacyCommands, Is.False);
                Assert.That(device.FirmwareVersion, Is.EqualTo("1.3.0"));
                Assert.That(device.ConsoleConnected, Is.True);
                Assert.That(device.GetVersion(), Is.EqualTo(-1));
                Assert.That(device.Flash([]), Is.False);
                Assert.That(device.SaveAmiibo(0, []), Is.False);
                Assert.That(device.ChangeAmiiboIndex(0), Is.False);
                Assert.That(device.RemoteStart(), Is.False);
                Assert.That(device.RemoteStop(), Is.False);
                Assert.That(device.UnPair(), Is.False);
                Assert.That(device.TriggerLED(), Is.False);
                Assert.That(device.ChangeControllerColor(new byte[12]), Is.False);
                Assert.That(device.ChangeControllerMode(0), Is.False);
                Assert.That(transport.Reports.Count, Is.Zero);
            });
        }
        finally { device.Disconnect(); }
    }

    [Test]
    public void IdleDisconnect_IsDetectedByStatusPolling()
    {
        FakeTransport transport = new();
        TestSwitch device = new(new PokeldnConnection("test", transport));
        try
        {
            Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
            transport.FailStatus = true;
            Assert.That(SpinWait.SpinUntil(() => !device.IsConnected(), 3000), Is.True);
            Assert.That(device.LastConnectionError, Does.Contain("unplugged"));
        }
        finally { device.Disconnect(); }
    }

    [Test]
    public void AutoDetection_KeepsLegacyBaudsBeforePokeldn()
    {
        ProbeSwitch legacy = new(115200);
        ProbeSwitch pad = new(921600);
        try
        {
            Assert.That(legacy.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
            Assert.That(legacy.Bauds, Is.EqualTo(new[] { 115200 }));
            Assert.That(pad.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
            Assert.That(pad.Bauds, Is.EqualTo(new[] { 115200, 9600, 921600 }));
        }
        finally
        {
            legacy.Disconnect();
            pad.Disconnect();
        }
    }

    [Test]
    public void ResetDuringSlowWrite_DiscardsQueuedReportsWithoutBlockingCaller()
    {
        FakeTransport transport = new();
        PokeldnConnection connection = new("test", transport);
        connection.Connect();
        try
        {
            Assert.That(SpinWait.SpinUntil(() => connection.CurrentStatus == Status.Connected, 2000), Is.True);
            transport.TakeReport();
            transport.BlockWrites = true;
            connection.WriteReport(new SwitchReport { Button = (ushort)SwitchButton.A });
            Assert.That(transport.WriteEntered.Wait(2000), Is.True);
            connection.WriteReport(new SwitchReport { Button = (ushort)SwitchButton.B });
            Task reset = Task.Run(connection.ClearQueue);
            Assert.That(reset.Wait(500), Is.True, "Reset must not wait for a BLE write");
            connection.WriteReport(new SwitchReport());
            transport.BlockWrites = false;
            transport.AllowWrite.Set();
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0400088080808000")));
            Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0000088080808000")));
            Assert.That(transport.Reports.Count, Is.Zero, "Queued B must have been discarded");
            Assert.That(transport.Stops, Is.GreaterThanOrEqualTo(2));
        }
        finally
        {
            transport.AllowWrite.Set();
            connection.Disconnect();
        }
    }

    [Test]
    public void DisconnectWhileHoldingA_ReleasesBeforeClosing_AndIsIdempotent()
    {
        FakeTransport transport = new();
        TestSwitch device = new(new PokeldnConnection("test", transport));
        Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
        transport.TakeReport();
        device.Down(ECKeyUtil.Button(SwitchButton.A));
        transport.TakeReport();
        device.Disconnect();
        device.Disconnect();
        Assert.That(transport.TakeReport(), Is.EqualTo(Convert.FromHexString("0000088080808000")));
        Assert.That(transport.Disconnected, Is.True);
    }

    [Test]
    public void LegacyOutput_RemainsSevenBitPacked()
    {
        ProbeConnection connection = new(true);
        TestSwitch device = new(connection);
        try
        {
            Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
            SwitchReport report = new() { Button = (ushort)SwitchButton.HOME, HAT = 7, LX = 0, LY = 255, RX = 42, RY = 128 };
            device.ApplyReport(report);
            Assert.That(connection.Writes.TryTake(out byte[]? actual, 2000), Is.True);
            Assert.That(actual, Is.EqualTo(report.GetBytes()));
        }
        finally { device.Disconnect(); }
    }

    [TestCase("")]
    [TestCase(" ")]
    [TestCase("tcp://localhost")]
    [TestCase("tcp://localhost:0")]
    public void InvalidEndpoint_DoesNotAttemptHardware(string endpoint)
    {
        NintendoSwitch device = new();
        Assert.That(device.TryConnect(endpoint), Is.EqualTo(NintendoSwitch.ConnectResult.InvalidArgument));
    }

    private sealed class TestSwitch(IConnection connection) : NintendoSwitch
    {
        protected override IConnection CreateConnection(string connStr, int baudrate) => connection;
        protected override IConnection CreatePokeldnConnection(string connStr) => connection;
    }

    private sealed class ProbeSwitch(int acceptedBaud) : NintendoSwitch
    {
        public List<int> Bauds { get; } = [];
        protected override IConnection CreatePokeldnConnection(string connStr) => CreateConnection(connStr, PokeldnSerialClient.DefaultBaudRate);
        protected override IConnection CreateConnection(string connStr, int baudrate)
        {
            Bauds.Add(baudrate);
            return new ProbeConnection(baudrate == acceptedBaud);
        }
    }

    private sealed class ProbeConnection(bool success) : IConnection
    {
        public BlockingCollection<byte[]> Writes { get; } = new();
        public override event StatusChangedHandler StatusChanged = delegate { };
        public override Status CurrentStatus { get; protected set; }
        public override void Connect()
        {
            CurrentStatus = success ? Status.Connected : Status.Error;
            StatusChanged(CurrentStatus);
        }
        public override void Disconnect() => CurrentStatus = Status.Connecting;
        public override void Write(params byte[] val) => Writes.Add(val);
        public override void ClearQueue() { }
    }

    [Test]
    public void SerialWait_MissingResponsesAndRefusedStopKeepTheSameComAndElapsedWait()
    {
        TestWaitClock clock = new();
        FakeTransport transport = new()
        {
            PadStatus = new(false, false, "1.3.0", new(3, 0, false, false, 7, 0)),
            StopRefusals = 2,
            StatusTimeouts = 2
        };
        using ManualResetEventSlim interrupted = new(false);
        PokeldnConnection connection = new("test", transport, orderedSerial: true, waitClock: clock);
        connection.InputStateChanged += fault => { if (fault) interrupted.Set(); };
        connection.Connect();
        try
        {
            Assert.That(SpinWait.SpinUntil(() => connection.CurrentStatus == Status.Connected, 2000), Is.True);
            clock.AdvanceSeconds(73);
            Assert.That(SpinWait.SpinUntil(() => connection.InputStatus?.Contains("已等 73 秒") == true, 3000), Is.True);
            clock.AdvanceSeconds(49);
            Assert.That(SpinWait.SpinUntil(() => connection.InputStatus?.Contains("回连超过 120 秒") == true, 3000), Is.True);
            Assert.That(connection.InputReady, Is.False);
            Assert.That(interrupted.IsSet, Is.False);
            transport.PadStatus = new(true, false, "1.3.0", new(5, 0, true, false, 8, 0));
            Assert.That(SpinWait.SpinUntil(() => connection.InputStatus?.Contains("串口中立") == true, 3000), Is.True);
            Assert.That(connection.InputReady, Is.False);
            transport.PadStatus = transport.PadStatus with { BlueRetro = new(5, 0, true, true, 8, 0) };
            Assert.That(SpinWait.SpinUntil(() => connection.InputReady, 3000), Is.True);
            Assert.That(transport.Connects, Is.EqualTo(1));
            Assert.That(transport.Reports.Count, Is.Zero);
        }
        finally { connection.Disconnect(); }
    }

    [Test]
    public void GuardRefusal_InterruptsOnceAndNeverReplaysTheUnacknowledgedReport()
    {
        FakeTransport transport = new() { PadStatus = new(true, false, "1.3.0", new(5, 0, true, true, 7, 0)) };
        PokeldnConnection connection = new("test", transport, orderedSerial: true);
        using ManualResetEventSlim interrupted = new(false);
        int losses = 0;
        connection.InputStateChanged += fault =>
        {
            if (fault)
            {
                Interlocked.Increment(ref losses);
                interrupted.Set();
            }
        };
        connection.Connect();
        try
        {
            Assert.That(SpinWait.SpinUntil(() => connection.InputReady, 3000), Is.True);
            transport.StatusOnRefusal = transport.PadStatus with { BlueRetro = new(5, 6, true, true, 8, 1) };
            transport.ReportRefusals = 1;
            connection.WriteReport(new SwitchReport { HAT = 2 });
            Assert.That(interrupted.Wait(3000), Is.True);
            Assert.That(SpinWait.SpinUntil(() => connection.InputReady, 3000), Is.True);
            Assert.That(connection.CurrentStatus, Is.EqualTo(Status.Connected));
            Assert.That(losses, Is.EqualTo(1));
            Assert.That(transport.Reports.Count, Is.Zero);
            connection.StartInputTrace();
            foreach (byte hat in new byte[] { 2, 8, 6, 8 })
            {
                connection.WriteReport(new SwitchReport { HAT = hat });
                Assert.That(transport.TakeReport()[2], Is.EqualTo(hat));
            }
            Assert.That(SpinWait.SpinUntil(() => connection.ReportsDrained, 3000), Is.True);
            Assert.That(connection.EndInputTrace(), Does.Contain("右 1/1，左 1/1"));
        }
        finally { connection.Disconnect(); }
    }

    [TestCase(30)]
    [TestCase(50)]
    public void OrderedSerial_SendsEveryAEdgeWithNonzeroAckAndStatusDelays(int edgeIntervalMilliseconds)
    {
        FakeTransport transport = new()
        {
            PadStatus = new(true, false, "1.3.0", new(5, 0, true, true, 7, 0),
                Boots: 1, Counters: new(0, 0, 0, 0, 0), AKeyCounters: new(0, 0)),
            AckDelayMilliseconds = 18,
            StatusDelayMilliseconds = 9
        };
        TestSwitch device = new(new PokeldnSerialClient("test", transport));
        try
        {
            Assert.That(device.TryConnect("fake"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
            Assert.That(SpinWait.SpinUntil(() => device.InputReady, 2000), Is.True);
            device.StartInputTrace();
            ECKey a = ECKeyUtil.Button(SwitchButton.A);
            Stopwatch schedule = Stopwatch.StartNew();
            for (int edge = 0; edge < 200; edge++)
            {
                TimeSpan due = TimeSpan.FromMilliseconds(edge * edgeIntervalMilliseconds);
                while (schedule.Elapsed < due)
                    Thread.Sleep(1);
                if (edge % 2 == 0) device.Down(a);
                else device.Up(a);
                Assert.That(device.InputReady, Is.True, $"Input interrupted after submitting edge {edge}");
            }

            Assert.That(SpinWait.SpinUntil(() => device.ReportsDrained, 3000), Is.True);
            byte[][] reports = transport.Reports.ToArray();
            Assert.That(reports.Select(report => report[0]),
                Is.EqualTo(Enumerable.Range(0, 200).Select(edge => edge % 2 == 0 ? (byte)SwitchButton.A : (byte)0)));
            string? summary = device.EndInputTrace();
            Assert.That(summary, Does.Contain("串口 ACK 200 条（A 100/100"));
            Assert.That(summary, Does.Contain("板端 HID 完成：右 0/0，左 0/0，发送失败 0，A 100/100"));
            Assert.That(summary, Does.Not.Contain("计数差异"));
        }
        finally { device.Disconnect(); }
    }

    private sealed class TestWaitClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public void AdvanceSeconds(int seconds) => Interlocked.Add(ref _now, seconds);
    }

    private sealed class FakeTransport : IPokeldnTransport
    {
        public BlockingCollection<byte[]> Reports { get; } = new();
        public int Stops { get; private set; }
        public bool Disconnected { get; private set; }
        public volatile bool FailStatus;
        public volatile bool BlockWrites;
        public int AckDelayMilliseconds;
        public int StatusDelayMilliseconds;
        private bool _aDown;
        public ManualResetEventSlim WriteEntered { get; } = new(false);
        public ManualResetEventSlim AllowWrite { get; } = new(false);
        public int ConnectTimeoutMilliseconds => 2000;
        public volatile PokeldnStatus PadStatus = new(true, false, "1.3.0");
        public int StopRefusals;
        public int StatusTimeouts;
        public int ReportRefusals;
        public PokeldnStatus? StatusOnRefusal;
        public int Connects { get; private set; }
        public PokeldnStatus Connect(CancellationToken token)
        {
            Connects++;
            return PadStatus;
        }
        public PokeldnStatus GetStatus(CancellationToken token)
        {
            SimulateSerialDelay(StatusDelayMilliseconds);
            if (FailStatus) throw new IOException("unplugged");
            if (Interlocked.Decrement(ref StatusTimeouts) >= 0) throw new TimeoutException("status timeout");
            return PadStatus;
        }
        public void SendReport(byte[] report, CancellationToken token)
        {
            if (Interlocked.Decrement(ref ReportRefusals) >= 0)
            {
                if (StatusOnRefusal != null) PadStatus = StatusOnRefusal;
                throw new PokeldnRejectedException(-2);
            }
            if (BlockWrites)
            {
                WriteEntered.Set();
                AllowWrite.Wait(token);
            }
            SimulateSerialDelay(AckDelayMilliseconds);
            if (PadStatus.AKeyCounters is { } counters)
            {
                bool aDown = (report[0] & (byte)SwitchButton.A) != 0;
                PadStatus = PadStatus with
                {
                    AKeyCounters = new(counters.Down + (aDown && !_aDown ? 1u : 0u),
                        counters.Up + (!aDown && _aDown ? 1u : 0u))
                };
                _aDown = aDown;
            }
            Reports.Add(report);
        }
        private static void SimulateSerialDelay(int milliseconds)
        {
            if (milliseconds == 0) return;
            // A Windows scheduler tick can round an 18 ms sleep beyond the 30 ms input period.
            Stopwatch delay = Stopwatch.StartNew();
            while (delay.ElapsedMilliseconds < milliseconds)
                Thread.SpinWait(64);
        }

        public void Stop(CancellationToken token)
        {
            if (Interlocked.Decrement(ref StopRefusals) >= 0) throw new PokeldnRejectedException(-2);
            Stops++;
        }
        public void Disconnect(CancellationToken token) => Disconnected = true;
        public void Dispose() { }
        public byte[] TakeReport()
        {
            Assert.That(Reports.TryTake(out byte[]? report, 2000), Is.True, "No report reached the transport");
            return report!;
        }
    }
}