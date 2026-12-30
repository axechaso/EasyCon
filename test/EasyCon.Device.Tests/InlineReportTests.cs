using EasyDevice;
using EasyDevice.Connection;
using System.Collections.Concurrent;

namespace EasyCon.Device.Tests;

[TestFixture]
public class InlineReportTests
{
    [Test]
    public void WireFormatMatchesEveryButtonMask()
    {
        Random rng = new(1229);
        for (int i = 0; i <= ushort.MaxValue; i++)
        {
            SwitchReport report = new()
            {
                Button = (ushort)i,
                HAT = (byte)(i % 9),
                LX = (byte)rng.Next(256),
                LY = (byte)rng.Next(256),
                RX = (byte)rng.Next(256),
                RY = (byte)rng.Next(256)
            };
            if (!TTLSerialClient.EncodeReport(report).AsSpan().SequenceEqual(report.GetBytes()))
                Assert.Fail($"Packet mismatch for mask {i}");
        }
    }

    private sealed class Sink(bool inline) : IConnection
    {
        public readonly ConcurrentQueue<(int Thread, byte[] Data)> Output = new();
        public override Status CurrentStatus { get; protected set; }
        public override event StatusChangedHandler StatusChanged = delegate { };
        public override event BytesTransferedHandler BytesSent = delegate { };
        internal override bool InlineReports => inline;
        public override void Connect()
        {
            CurrentStatus = Status.Connected;
            StatusChanged(CurrentStatus);
        }
        public override void Disconnect() => CurrentStatus = Status.Connecting;
        public override void Write(params byte[] val)
        {
            Output.Enqueue((Environment.CurrentManagedThreadId, val));
            BytesSent("test", val);
        }
        public override void ClearQueue() { }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ReportsFollowTheSelectedPathAndRelease(bool inline)
    {
        Sink sink = new(inline);
        NintendoSwitch device = new([new SerialConnectionProvider([new SerialProtocol(115200, (_, _) => sink)])]);
        try
        {
            Assert.That(device.TryConnect("test"), Is.EqualTo(NintendoSwitch.ConnectResult.Success));
            ECKey key = ECKeyUtil.Button(SwitchButton.A);
            int caller = Environment.CurrentManagedThreadId;
            device.Down(key);
            Assert.That(SpinWait.SpinUntil(() => sink.Output.Count >= 1, 1000), Is.True);
            device.Up(key);
            Assert.That(SpinWait.SpinUntil(() => sink.Output.Count >= 2, 1000), Is.True);
            var rows = sink.Output.ToArray();
            Assert.That(rows[0].Thread == caller, Is.EqualTo(inline));
            Assert.That(Convert.ToHexString(rows[0].Data), Is.EqualTo("0001010804020180"));
            Assert.That(Convert.ToHexString(rows[1].Data), Is.EqualTo("0000010804020180"));
            Assert.That(await device.ResetAndWaitForWriteAsync(TimeSpan.FromSeconds(1), CancellationToken.None), Is.True);
            Assert.That(sink.Output.Last().Data, Is.EqualTo(rows[1].Data));
        }
        finally { device.Disconnect(); }
    }
}