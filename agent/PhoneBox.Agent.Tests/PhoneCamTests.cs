using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The phone camera bridge (plan §9 T2a): the 4-byte big-endian length + JPEG framing (5 MB cap, partial-frame
/// EOF), the bounded drop-to-latest queue, the off/waiting/connecting/live/error state machine with its 5 s
/// stall watchdog and PhoneMic-style backoff, the measured frame age in the snapshot, and the stop sequence's
/// hook order — all against a fake phone streaming MJPEG on localhost. No device, no adb, no ffmpeg: those land
/// with T2b.
/// </summary>
public sealed class PhoneCamTests
{
    /// <summary>A real, decodable 32x24 testsrc2 JPEG frame (generated once with ffmpeg, verified with ffprobe):
    /// the fake phone's frames are real MJPEG, not stubs. The tests never decode it — framing, queueing, watchdog
    /// and stop order are what they check.</summary>
    private static readonly byte[] RealJpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAgAAAQABAAD//gAQTGF2YzYzLjI0LjEwMAD/2wBDAAgoKC8oLzc3Nzc3N0E8QUNDQ0FBQUFDQ0NISEhVVVVISEhDQ0hIUFBVVVxfXFdXVVdfX2RkZHh4c3OMjJGsrM//xAB0AAADAQAAAAAAAAAAAAAAAAAEBgUHAQEBAQEAAAAAAAAAAAAAAAAGBAUCEAABAwIEBwEBAQAAAAAAAAABEQACITEDQRIiUROBcUIy8CPBoREAAQIFAgcBAAAAAAAAAAAAAREAAgOBIUFxMhIzMaGxkfBS/8AAEQgAGAAgAwEiAAIRAAMRAP/aAAwDAQACEQMRAD8Ay7eZER75U6luEMbHiSAcltFE4qiI5ME/SNydJTil2wAjl6ErfRmmpU7p1eLOmmabiy2BuivcjljjudqoeyD6jzTfhyC0NxY0PDJs2Hi4tdJ/wf1jzKcqI2kGRQ+KlQrNw68wHcSQaeSGqNHFNjMKkn2f0i6Z6uQwgwmHBxQFNaNcl7n7JkxY0vc/ZMmLPYo+Z3NNfJa4LuuHIF3XDXFwHYX/AP/Z");

    private static PhoneCamOptions On() => new() { Enabled = true };
    private static PhoneCamOptions Off() => new() { Enabled = false };

    /// <summary>One frame on the wire: the 4-byte big-endian length, then the JPEG bytes (plan §3).</summary>
    private static byte[] Framed(byte[] jpeg)
    {
        var b = new byte[4 + jpeg.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)jpeg.Length);
        jpeg.CopyTo(b, 4);
        return b;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("the camera never reached the state the test waits for");
    }

    // ------------------------------------------------------------ the framing (plan §3, findings 19)

    [Fact]
    public async Task WholeFramesRoundTripThroughTheParser()
    {
        // three real JPEG frames back to back, as the phone streams them
        var bytes = Framed(RealJpeg).Concat(Framed(RealJpeg)).Concat(Framed(RealJpeg)).ToArray();
        var stream = new MemoryStream(bytes);
        for (var i = 0; i < 3; i++)
        {
            var read = await PhoneCamFraming.ReadAsync(stream, long.MaxValue, CancellationToken.None);
            Assert.Equal(PhoneCamRead.Frame, read.Result);
            Assert.Equal(RealJpeg, read.Frame);
        }
        var end = await PhoneCamFraming.ReadAsync(stream, long.MaxValue, CancellationToken.None);
        Assert.Equal(PhoneCamRead.EndOfStream, end.Result);
    }

    [Fact]
    public async Task AFramePastTheFiveMegabyteCapEndsTheConnection()
    {
        var header = new byte[4];
        // a length past the cap is malformed: the connection is dropped, not buffered (finding 19)
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(PhoneCamFraming.MaxFrameBytes + 1));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => PhoneCamFraming.ReadAsync(new MemoryStream(header), long.MaxValue, CancellationToken.None));
        Assert.Contains("cap", ex.Message);
        // a zero length is malformed too
        BinaryPrimitives.WriteUInt32BigEndian(header, 0);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => PhoneCamFraming.ReadAsync(new MemoryStream(header), long.MaxValue, CancellationToken.None));
        // exactly the cap is still a frame: it only ends here, at EOF, as a partial
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)PhoneCamFraming.MaxFrameBytes);
        var atCap = await PhoneCamFraming.ReadAsync(new MemoryStream(header), long.MaxValue, CancellationToken.None);
        Assert.Equal(PhoneCamRead.PartialFrame, atCap.Result);
    }

    [Fact]
    public async Task APartialFrameAtEndOfStreamIsDroppedNotAnError()
    {
        // a whole frame, then a frame cut off after its length and 8 payload bytes, then EOF (finding 19)
        var bytes = Framed(RealJpeg).Concat(Framed(RealJpeg).Take(12)).ToArray();
        var stream = new MemoryStream(bytes);
        var first = await PhoneCamFraming.ReadAsync(stream, long.MaxValue, CancellationToken.None);
        Assert.Equal(PhoneCamRead.Frame, first.Result);
        var partial = await PhoneCamFraming.ReadAsync(stream, long.MaxValue, CancellationToken.None);
        Assert.Equal(PhoneCamRead.PartialFrame, partial.Result);
        Assert.Equal(8, partial.PartialBytes);
        Assert.Null(partial.Frame);
        Assert.Equal(PhoneCamRead.EndOfStream,
            (await PhoneCamFraming.ReadAsync(stream, long.MaxValue, CancellationToken.None)).Result);
        // a length header cut off is a partial frame too, and a stream that ends before one is just an end
        var cutHeader = await PhoneCamFraming.ReadAsync(new MemoryStream(new byte[] { 0, 1 }), long.MaxValue, CancellationToken.None);
        Assert.Equal(PhoneCamRead.PartialFrame, cutHeader.Result);
        Assert.Equal(2, cutHeader.PartialBytes);
        Assert.Equal(PhoneCamRead.EndOfStream,
            (await PhoneCamFraming.ReadAsync(new MemoryStream(), long.MaxValue, CancellationToken.None)).Result);
    }

    [Fact]
    public async Task ASilentStreamTripsTheWatchdogDeadline()
    {
        // a connection that accepts and never sends: the deadline turns the silence into an error (finding 9)
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new TcpClient();
        var accepted = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var silent = await accepted; // held open for the test's duration, sending nothing
        var ex = await Assert.ThrowsAsync<IOException>(() => PhoneCamFraming.ReadAsync(
            client.GetStream(), Environment.TickCount64 + 300, CancellationToken.None));
        Assert.Contains("no complete camera frame", ex.Message);
    }

    // ------------------------------------------------------------ the queue (finding 20)

    [Fact]
    public void TheQueueKeepsTheNewestFramesAndCountsTheDropped()
    {
        var cam = new PhoneCam(Off, null, NullLogger<PhoneCam>.Instance);
        for (var i = 1; i <= 10; i++) cam.Enqueue(new byte[] { (byte)i });
        Assert.Equal(PhoneCam.QueueCapacity, cam.QueueDepth);
        Assert.Equal(10, cam.Frames);
        Assert.Equal(10 - PhoneCam.QueueCapacity, cam.DroppedFrames);
        // drop-to-latest: the sink sees the newest frames, in order
        var seen = new List<int>();
        while (cam.TryDequeueFrame(out var frame)) seen.Add(frame![0]);
        Assert.Equal(Enumerable.Range(10 - PhoneCam.QueueCapacity + 1, PhoneCam.QueueCapacity), seen);
        Assert.Equal(0, cam.QueueDepth);
    }

    // ------------------------------------------------------------ the state machine and its loops

    [Fact]
    public void TheStatesAreNamedAsThePhoneMicNamesThem()
    {
        var cam = new PhoneCam(Off, null, NullLogger<PhoneCam>.Instance);
        Assert.Equal("Off", cam.StateText);
        cam.SetStateForTest("waiting");
        Assert.Equal("No camera", cam.StateText);
        cam.SetStateForTest("connecting");
        Assert.Equal("Connecting…", cam.StateText);
        cam.SetStateForTest("error");
        Assert.Equal("Error", cam.StateText);
        cam.SetStateForTest("live");
        Assert.Equal("Live", cam.StateText);
    }

    [Fact]
    public void TheRetryBackoffMirrorsPhoneMics()
    {
        Assert.Equal(50, PhoneCam.RetryDelayMs(0));
        Assert.Equal(100, PhoneCam.RetryDelayMs(1));
        Assert.Equal(100, PhoneCam.RetryDelayMs(6));
        Assert.Equal(5000, PhoneCam.RetryDelayMs(40));
        Assert.Equal(0, PhoneCam.NextFailures(5, PhoneCam.MinLiveMs)); // streamed long enough: a fresh loss
        Assert.Equal(6, PhoneCam.NextFailures(5, 300));                // one frame then a stall: still failing
        Assert.Equal(1, PhoneCam.NextFailures(0, -1));                 // never streamed
    }

    [Fact]
    public void TheForwardPortIsAFreeLoopbackPort()
    {
        // the USB forward's PC-side port (finding 13): a free loopback port, never the phone's 38999
        var port = UsbLink.FreeLoopbackPort();
        Assert.InRange(port, 1024, ushort.MaxValue);
        var probe = new TcpListener(IPAddress.Loopback, port);
        probe.Start(); // it is really free
        probe.Stop();
    }

    [Fact]
    public async Task TheCameraGoesLiveOnTheFakeStreamAndReportsFrameAge()
    {
        await using var phone = new FakePhone((index, stream, ct) => StreamFrames(100, stream, ct));
        using var cts = new CancellationTokenSource();
        var cam = new PhoneCam(On, phone.Source, NullLogger<PhoneCam>.Instance);
        await cam.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => cam.State == "live");
            Assert.Equal("Live", cam.StateText);
            // the measured frame age (finding 20): the newest complete frame arrived just now
            Assert.NotNull(cam.FrameAgeMs);
            Assert.InRange(cam.FrameAgeMs!.Value, 0, 1500);
            Assert.True(cam.Frames >= 1);
            var snapshot = JsonSerializer.SerializeToElement(cam.Snapshot());
            Assert.Equal("live", snapshot.GetProperty("state").GetString());
            Assert.True(snapshot.GetProperty("frameAgeMs").ValueKind != JsonValueKind.Null);
            Assert.True(snapshot.GetProperty("frames").GetInt32() >= 1);
        }
        finally
        {
            await cam.StopAsync(CancellationToken.None);
            cts.Dispose();
        }
    }

    [Fact]
    public async Task ASilentStreamFlipsToErrorAndTheBackoffRetries()
    {
        // the phone streams one frame and then goes silent — screen off, camera taken by another app (finding 9)
        await using var phone = new FakePhone(OneFrameThenSilence);
        using var cts = new CancellationTokenSource();
        var cam = new PhoneCam(On, phone.Source, NullLogger<PhoneCam>.Instance, stallTimeoutMs: 300);
        await cam.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => cam.State == "live");
            // no complete frame for the stall window → error
            await WaitUntilAsync(() => cam.State == "error");
            Assert.Contains("no complete camera frame", cam.Problem ?? "");
            // PhoneMic-style backoff retries: the next connection streams and the camera is live again
            await WaitUntilAsync(() => cam.State == "live" && phone.Connections >= 2);
            Assert.Equal(1, cam.Reconnects);
            Assert.True(cam.LastRecoveryMs >= 0);
        }
        finally
        {
            await cam.StopAsync(CancellationToken.None);
            cts.Dispose();
        }
    }

    [Fact]
    public async Task AFrameOverTheCapDropsTheConnectionAndErrors()
    {
        await using var phone = new FakePhone((index, stream, ct) =>
        {
            // a length past the 5 MB cap: the connection is dropped, not buffered (finding 19)
            var header = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(PhoneCamFraming.MaxFrameBytes + 1));
            return stream.WriteAsync(header, ct).AsTask();
        });
        using var cts = new CancellationTokenSource();
        var cam = new PhoneCam(On, phone.Source, NullLogger<PhoneCam>.Instance);
        await cam.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => cam.State == "error");
            Assert.Contains("cap", cam.Problem ?? "");
            Assert.Equal(0, cam.Frames); // nothing malformed made it into the queue
            Assert.True(phone.Connections >= 1);
        }
        finally
        {
            await cam.StopAsync(CancellationToken.None);
            cts.Dispose();
        }
    }

    [Fact]
    public async Task APartialFrameAtTheEndIsDroppedAndTheSessionEndsCleanly()
    {
        await using var phone = new FakePhone((index, stream, ct) =>
        {
            // one whole frame, then a frame cut off after 8 of its bytes, then EOF (finding 19)
            var bytes = Framed(RealJpeg).Concat(Framed(RealJpeg).Take(12)).ToArray();
            return stream.WriteAsync(bytes, ct).AsTask();
        });
        using var cts = new CancellationTokenSource();
        var cam = new PhoneCam(On, phone.Source, NullLogger<PhoneCam>.Instance);
        await cam.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => cam.Frames >= 1);
            // the partial was dropped and the session ended cleanly — no error, the loop simply retries
            Assert.Contains(cam.State, new[] { "connecting", "live" });
            Assert.Null(cam.Problem);
        }
        finally
        {
            await cam.StopAsync(CancellationToken.None);
            cts.Dispose();
        }
    }

    [Fact]
    public async Task EnabledWithoutASourceWaits()
    {
        using var cts = new CancellationTokenSource();
        var cam = new PhoneCam(On, null, NullLogger<PhoneCam>.Instance);
        await cam.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => cam.State == "waiting");
            Assert.Equal("No camera", cam.StateText);
            Assert.Contains("source", cam.Problem ?? "");
        }
        finally
        {
            await cam.StopAsync(CancellationToken.None);
            cts.Dispose();
        }
    }

    [Fact]
    public async Task WithTheSwitchOffNothingConnects()
    {
        await using var phone = new FakePhone((index, stream, ct) => StreamFrames(100, stream, ct));
        var connects = 0;
        Func<CancellationToken, Task<Stream>> source = ct => { Interlocked.Increment(ref connects); return phone.Source(ct); };
        using var cts = new CancellationTokenSource();
        var cam = new PhoneCam(Off, source, NullLogger<PhoneCam>.Instance);
        await cam.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => cam.State == "off");
            await Task.Delay(1500); // one config poll has passed: still nothing
            Assert.Equal("off", cam.State);
            Assert.Equal(0, connects);
            Assert.Equal(0, phone.Connections);
        }
        finally
        {
            await cam.StopAsync(CancellationToken.None);
            cts.Dispose();
        }
    }

    // ------------------------------------------------------------ the stop sequence (plan §4, finding 10)

    [Fact]
    public async Task TheStopSequenceCallsTheHooksInOrderAndEndsOff()
    {
        var cam = new RecordingCam(Off, null);
        await cam.StopSequenceAsync();
        Assert.Equal(new[] { "close-socket", "kill-writer", "remove-forward", "close-writer" }, cam.Order);
        Assert.Equal("off", cam.State);
    }

    [Fact]
    public async Task TurningTheCameraOffRunsTheStopSequence()
    {
        await using var phone = new FakePhone((index, stream, ct) => StreamFrames(600, stream, ct));
        using var cts = new CancellationTokenSource();
        var enabled = true;
        var cam = new RecordingCam(() => enabled ? On() : Off(), phone.Source);
        await cam.StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => cam.State == "live");
            enabled = false;
            await WaitUntilAsync(() => cam.State == "off");
        }
        finally
        {
            await cam.StopAsync(CancellationToken.None);
            cts.Dispose();
        }
        // every tear down ran the four hooks in the plan's fixed order: close socket → kill writer → remove
        // forward → close writer (finding 10)
        Assert.NotEmpty(cam.Order);
        for (var i = 0; i < cam.Order.Count; i += 4)
            Assert.Equal(new[] { "close-socket", "kill-writer", "remove-forward", "close-writer" }, cam.Order.Skip(i).Take(4));
        Assert.Equal("off", cam.State);
    }

    /// <summary>A camera that records the stop sequence's hook calls, in the order they happen.</summary>
    private sealed class RecordingCam : PhoneCam
    {
        public List<string> Order { get; } = [];

        public RecordingCam(Func<PhoneCamOptions> config, Func<CancellationToken, Task<Stream>>? source)
            : base(config, source, NullLogger<PhoneCam>.Instance) { }

        protected override Task CloseCameraSocketAsync(CancellationToken ct)
        {
            Order.Add("close-socket");
            return base.CloseCameraSocketAsync(ct);
        }

        protected override void SignalCameraWriterKill() => Order.Add("kill-writer");

        protected override Task RemoveCameraForwardAsync(CancellationToken ct)
        {
            Order.Add("remove-forward");
            return Task.CompletedTask;
        }

        protected override void CloseCameraWriter() => Order.Add("close-writer");
    }

    // ------------------------------------------------------------ the Linux sink's pieces (plan §9 T2b)

    [Fact]
    public void TheLinuxSinkArgumentsMatchThePlan()
    {
        // ffmpeg's sink command, mirroring the spike's bridge.py writer (T1): concatenated MJPEG in on stdin,
        // raw frames out to the v4l2loopback device — in the §5.2 pix_fmt constant, the same one bridge.py uses
        Assert.Equal("yuv420p", PhoneCamLinux.PixFmt);
        Assert.Equal(
            ["-hide_banner", "-loglevel", "error", "-f", "mjpeg", "-i", "pipe:0", "-f", "v4l2", "-pix_fmt", "yuv420p", "/dev/video9"],
            PhoneCamLinux.SinkArguments("/dev/video9"));
    }

    [Fact]
    public async Task LanModeWithoutAPhoneAddressFailsWithAClearError()
    {
        if (!OperatingSystem.IsLinux()) return; // elsewhere the sink's own platform guard answers first
        // the settings are checked before anything is spawned or forwarded (T2b): the error names the missing
        // setting, and no adb, ffmpeg or device is touched on the way
        var dir = Directory.CreateTempSubdirectory("phonebox-cam-");
        try
        {
            var configPath = Path.Combine(dir.FullName, "config.json");
            File.WriteAllText(configPath, """{"phoneCam":{"enabled":true,"sourceMode":"lan"}}""");
            var cam = new PhoneCamLinux(() => new PhoneCamOptions { Enabled = true }, new ConfigStore(configPath), NullLogger<PhoneCam>.Instance, null);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => cam.ConnectSourceAsync(CancellationToken.None));
            Assert.Contains("lan", ex.Message);
            Assert.Contains("address", ex.Message);
        }
        finally { dir.Delete(recursive: true); }
    }

    // ------------------------------------------------------------ the fake phone

    /// <summary>Streams <paramref name="count"/> real JPEG frames at ~30 fps, then ends the connection.</summary>
    private static async Task StreamFrames(int count, Stream stream, CancellationToken ct)
    {
        for (var i = 0; i < count; i++)
        {
            await stream.WriteAsync(Framed(RealJpeg), ct);
            await Task.Delay(30, ct);
        }
    }

    /// <summary>The first connection streams one frame and then goes silent; later ones stream properly.</summary>
    private static async Task OneFrameThenSilence(int index, Stream stream, CancellationToken ct)
    {
        if (index != 0) { await StreamFrames(200, stream, ct); return; }
        await stream.WriteAsync(Framed(RealJpeg), ct);
        try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
    }

    /// <summary>A fake phone camera streamer: a loopback TCP listener that writes framed JPEG frames per the
    /// script it is given, one script run per connection (index 0 is the first).</summary>
    private sealed class FakePhone : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<int, Stream, CancellationToken, Task> _script;
        private readonly Task _serve;
        private int _connections;

        public FakePhone(Func<int, Stream, CancellationToken, Task> script)
        {
            _script = script;
            _listener.Start();
            _serve = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                    catch (OperationCanceledException) { break; }
                    catch (SocketException) { break; }
                    var index = _connections++;
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try { await _script(index, client.GetStream(), _cts.Token); }
                            catch { } // the agent hung up, or the test ended: nothing to do
                        }
                    });
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Connections => Volatile.Read(ref _connections);

        /// <summary>The source seam the camera connects through.</summary>
        public Func<CancellationToken, Task<Stream>> Source => async ct =>
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, Port, ct);
            // ownsSocket: closing the stream the agent gets also closes the connection, as the stop sequence expects
            return new NetworkStream(client.Client, ownsSocket: true);
        };

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _serve; } catch { }
            _cts.Dispose();
        }
    }
}
