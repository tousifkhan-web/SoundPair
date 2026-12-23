using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using SoundPair;

internal static class Program
{
    private static int s_passed;
    private static int s_failed;

    public static async Task<int> Main()
    {
        Run("SampleDelayLine_ZeroDelayAndShiftAccuracy", TestSampleDelayLineDelayAccuracy);
        Run("SampleDelayLine_ClampsToMaxDelayAndHandlesOversizedReads", TestSampleDelayLineOversizedReadAndMaxClamp);
        Run("SampleDelayLine_CrossfadeAcrossSmallAndZeroReadsPerFrame", TestSampleDelayLineCrossfadeSmallAndZeroReads);
        Run("SampleDelayLine_ValidatesWaveFormat", TestSampleDelayLineFormatValidation);

        Run("CalibrationSession_NoPrematureClampAndUpperBound", TestCalibrationSessionMath);

        Run("DeviceProfileService_PreservesBracketsAndAvoidsSubstringCollisions", TestDeviceProfileService);
        Run("AppSettingsService_CreatesDirectoryAndResetsOnMissingFile", TestAppSettingsService);
        Run("EndpointVolumeJournal_PersistsAndRecoversPlayerSync", TestEndpointVolumeJournal);
        Run("AppLogger_RuntimeRotationAndTraceBuffering", TestAppLogger);

        await RunAsync("BrowserSyncServer_HttpMethodsHeadersAndStartStopStress", TestBrowserSyncServerAsync);
        await RunAsync("AudioEngineService_CalibrationDisposeNoUiSyncContextDeadlock", TestAudioEngineCalibrationNoDeadlockAsync);
        await RunAsync("MediaPlayerSyncService_ResetNoUiSyncContextDeadlock", TestMediaPlayerSyncNoDeadlockAsync);
        Run("MediaPlayerSyncService_Win32LookupAndSnapshotFindCurrentProcess", TestMediaPlayerSyncWin32Lookup);
        await RunAsync("MediaPlayerSyncService_ResetTimeoutPreservesStateAndSerializesStart", TestMediaPlayerSyncResetSafetyAsync);

        Console.WriteLine($"\nTest Summary: {s_passed} passed, {s_failed} failed.");
        return s_failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            s_passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            s_failed++;
            Console.Error.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static async Task RunAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            s_passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            s_failed++;
            Console.Error.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Assertion failed: {message}");
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!Equals(expected, actual))
            throw new InvalidOperationException($"Assertion failed ({message}): expected={expected}, actual={actual}");
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "SoundPairTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class CounterSampleProvider : ISampleProvider
    {
        private int _nextFrame = 1;
        public WaveFormat WaveFormat { get; }

        public CounterSampleProvider(int sampleRate = 1000, int channels = 2)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public int Read(Span<float> buffer)
        {
            int ch = WaveFormat.Channels;
            for (int i = 0; i < buffer.Length; i += ch)
            {
                float val = _nextFrame++;
                for (int c = 0; c < ch && (i + c) < buffer.Length; c++)
                {
                    buffer[i + c] = val;
                }
            }
            return buffer.Length;
        }
    }

    private sealed class ConstantSampleProvider : ISampleProvider
    {
        private readonly float _value;
        public WaveFormat WaveFormat { get; }

        public ConstantSampleProvider(float value, int sampleRate = 48000, int channels = 2)
        {
            _value = value;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public int Read(Span<float> buffer)
        {
            buffer.Fill(_value);
            return buffer.Length;
        }
    }

    private sealed class InvalidFormatSampleProvider : ISampleProvider
    {
        public WaveFormat WaveFormat { get; }
        public InvalidFormatSampleProvider(int sampleRate, int channels)
            => WaveFormat = new WaveFormat(sampleRate, 16, channels);
        public int Read(float[] buffer, int offset, int count) => 0;
        public int Read(Span<float> buffer) => 0;
    }

    private static void TestSampleDelayLineDelayAccuracy()
    {
        // 1000 Hz stereo -> 1 ms == 1 frame (2 floats)
        var src = new CounterSampleProvider(sampleRate: 1000, channels: 2);
        var delay = new SampleDelayLine(src, initialDelayMs: 5, maxDelayMs: 1000);
        AssertEqual(5, delay.DelayMs, "initial DelayMs");

        float[] buf = new float[20]; // 10 frames
        int read = delay.Read(buf, 0, buf.Length);
        AssertEqual(20, read, "read count");

        // First 5 frames (10 floats) must be 0 (silence padding from initial delay)
        for (int i = 0; i < 10; i++) AssertEqual(0f, buf[i], $"initial silence at {i}");
        // Frame 5..9 should contain frames 1..5
        AssertEqual(1f, buf[10], "first delayed L");
        AssertEqual(1f, buf[11], "first delayed R");
        AssertEqual(5f, buf[18], "fifth delayed L");
    }

    private static void TestSampleDelayLineOversizedReadAndMaxClamp()
    {
        var src = new CounterSampleProvider(sampleRate: 1000, channels: 2);
        var delay = new SampleDelayLine(src, initialDelayMs: 0, maxDelayMs: 600);
        delay.DelayMs = 2500;
        AssertEqual(600, delay.DelayMs, "clamped to maxDelayMs=600");

        // Read 12,000 samples (6,000 frames > ring capacity ~4696 frames) in one call
        float[] huge = new float[12000];
        int read = delay.Read(huge, 0, huge.Length);
        AssertEqual(12000, read, "oversized read length");

        // After 600 frames of silence, sample index 1200 must equal frame 1 (not overwritten!)
        AssertEqual(0f, huge[1198], "frame 599 still delayed silence");
        AssertEqual(1f, huge[1200], "frame 600 starts at frame 1 without ring wrap corruption");
        AssertEqual(5400f, huge[11998], "last frame matches frame 5400");
    }

    private static void TestSampleDelayLineCrossfadeSmallAndZeroReads()
    {
        var src = new CounterSampleProvider(sampleRate: 1000, channels: 2);
        var delay = new SampleDelayLine(src, initialDelayMs: 0, maxDelayMs: 1000);

        // Prime ring buffer with 20 frames
        float[] prime = new float[40];
        delay.Read(prime, 0, prime.Length);

        delay.DelayMs = 10; // trigger crossfade from 0ms to 10ms

        // Zero-length read must NOT skip crossfade
        float[] empty = Array.Empty<float>();
        AssertEqual(0, delay.Read(empty, 0, 0), "zero read");

        // Small 4-frame (8-float) read must apply symmetric L/R crossfade across frames, NOT jump immediately
        float[] small = new float[8];
        delay.Read(small, 0, small.Length);
        Assert(Math.Abs(small[0] - small[1]) < 1e-5f, $"L/R symmetric fade at frame 0: {small[0]} vs {small[1]}");
        // Undelayed frame would be 21, 10ms delayed frame is 11 -> crossfaded frame 0 (1/256) should be very close to 21
        Assert(small[0] > 20.5f && small[0] < 21.0f, $"expected early crossfade near 21, got {small[0]}");
    }

    private static void TestSampleDelayLineFormatValidation()
    {
        bool threw = false;
        try
        {
            _ = new SampleDelayLine(new InvalidFormatSampleProvider(0, 2));
        }
        catch (ArgumentOutOfRangeException)
        {
            threw = true;
        }
        Assert(threw, "SampleRate=0 should throw ArgumentOutOfRangeException");
    }

    private static void TestCalibrationSessionMath()
    {
        var session = new CalibrationSession { ActiveSlot = 0 };
        session.RecordedRawTaps.Add(160.0);
        session.NudgeOffsetMs = 50;
        // 160 - 200 + 50 = 10 (must NOT clamp negative before adding +50!)
        int eff = session.CalculateEffectiveLatency(0, null, compensateHumanReaction: true);
        AssertEqual(10, eff, "no premature clamp before nudge");

        session.NudgeOffsetMs = 5000;
        int clamped = session.CalculateEffectiveLatency(0, null, compensateHumanReaction: true);
        AssertEqual(CalibrationSession.MaxLatencyMs, clamped, "upper clamp at 3000ms");
    }

    private static void TestDeviceProfileService()
    {
        string dir = CreateTempDir();
        try
        {
            AssertEqual("DELL U2723QE [HDMI] (Audio)", DeviceProfileService.GetPureDeviceName("DELL U2723QE [HDMI] (Audio)"), "Preserve brackets in friendly name");
            AssertEqual("Headphones [BT]", DeviceProfileService.GetPureDeviceName("[0] Headphones [BT]"), "Strip numeric combo prefix only");

            // Case-duplicate keys in JSON should load cleanly
            string jsonPath = Path.Combine(dir, "device_profiles.json");
            File.WriteAllText(jsonPath, "{\"Headphones\":150,\"headphones\":165}");

            var svc = new DeviceProfileService(dir);
            AssertEqual(165, svc.GetSavedProfileLatency("Headphones"), "Case-duplicate load succeeds");

            // Distinct USB devices sharing substring must not collide or clear each other
            svc.SaveDeviceProfile("[0] Speakers (USB Audio)", 40);
            svc.SaveDeviceProfile("[1] Speakers (USB Audio 2)", 180);
            svc.SaveDeviceDelay("Speakers (USB Audio 2)", 25);

            AssertEqual(40, svc.GetSavedProfileLatency("Speakers (USB Audio)"), "Exact profile USB Audio");
            AssertEqual(180, svc.GetSavedProfileLatency("Speakers (USB Audio 2)"), "Exact profile USB Audio 2");
            AssertEqual(null, svc.GetSavedDeviceDelay("Speakers (USB Audio)"), "No cross-device delay leak");
            AssertEqual(25, svc.GetSavedDeviceDelay("Speakers (USB Audio 2)"), "Saved delay USB Audio 2");

            // USB port-prefix alias should match cleanly
            AssertEqual(40, svc.GetSavedProfileLatency("2- Speakers (USB Audio)"), "USB port-prefix alias match");

            svc.ClearDeviceProfile("Speakers (USB Audio)");
            AssertEqual(null, svc.GetSavedProfileLatency("Speakers (USB Audio)"), "Cleared USB Audio");
            AssertEqual(180, svc.GetSavedProfileLatency("Speakers (USB Audio 2)"), "Clearing USB Audio must NOT delete USB Audio 2");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestAppSettingsService()
    {
        string dir = Path.Combine(CreateTempDir(), "nested", "cfg");
        try
        {
            var svc = new AppSettingsService(dir);
            Assert(!svc.DisableMmcssPriority && svc.AutoIsolateStalledWireless, "Defaults");

            Assert(svc.Update(true, false), "Save into nonexistent nested directory succeeds");
            var reloaded = new AppSettingsService(dir);
            Assert(reloaded.DisableMmcssPriority && !reloaded.AutoIsolateStalledWireless, "Persisted values");

            File.Delete(Path.Combine(dir, "soundpair_settings.json"));
            reloaded.Load();
            Assert(!reloaded.DisableMmcssPriority && reloaded.AutoIsolateStalledWireless, "Resets to defaults when file deleted");
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(dir)!)!, true); } catch { }
        }
    }

    private static void TestEndpointVolumeJournal()
    {
        string dir = CreateTempDir();
        try
        {
            var journal = new EndpointVolumeJournal(dir);
            journal.RecordDefaultDeviceChange("dev-orig-1", true);
            journal.RecordSyncedPlayer(4321, "VLC", 200, viaHttp: true);

            bool called = false;
            var recoveredJournal = new EndpointVolumeJournal(dir);
            recoveredJournal.RecoverIfDirty(id =>
            {
                called = id == "dev-orig-1";
                return true;
            }, out var recoveredPlayer);

            Assert(called, "Original default device restored");
            Assert(recoveredPlayer != null && recoveredPlayer.Pid == 4321 && recoveredPlayer.PlayerType == "VLC" && recoveredPlayer.OffsetMs == 200, "Player sync recovered");
            Assert(!File.Exists(Path.Combine(dir, "endpoint_journal.json")), "Journal deleted after recovery");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestAppLogger()
    {
        string dir = CreateTempDir();
        try
        {
            AppLogger.Initialize(dir);
            Trace.Write("hello-");
            Trace.WriteLine("world");
            AppLogger.Shutdown();

            string logPath = Path.Combine(dir, "soundpair.log");
            string content = File.ReadAllText(logPath);
            Assert(content.Contains("hello-world", StringComparison.Ordinal), "Buffered Trace.Write fragments into single line");

            // Runtime rotation > 2 MB
            AppLogger.Initialize(dir);
            string bigChunk = new string('X', 20000);
            for (int i = 0; i < 120; i++)
            {
                AppLogger.Log(bigChunk);
            }
            AppLogger.Shutdown();

            string prevPath = Path.Combine(dir, "soundpair.prev.log");
            Assert(File.Exists(prevPath), "Runtime log rotation created soundpair.prev.log");
            Assert(new FileInfo(logPath).Length < 2 * 1024 * 1024, "Active soundpair.log rotated below 2 MB");
        }
        finally
        {
            AppLogger.Shutdown();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static async Task TestBrowserSyncServerAsync()
    {
        int port = GetFreeTcpPort();
        using var server = new BrowserSyncServer();
        server.CurrentOffsetMs = 175;
        server.IsStreaming = true;
        server.ActivePlayerStatus = "VLC (-175 ms)";
        server.Start(port);
        Assert(server.IsRunning, $"Server failed to listen on port {server.Port}");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        using (var getRes = await http.GetAsync($"http://127.0.0.1:{server.Port}/offset"))
        {
            AssertEqual(HttpStatusCode.OK, getRes.StatusCode, "GET /offset status");
            string json = await getRes.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            AssertEqual(175, doc.RootElement.GetProperty("offsetMs").GetInt32(), "offsetMs");
            Assert(doc.RootElement.GetProperty("isStreaming").GetBoolean(), "isStreaming");
        }

        using (var headReq = new HttpRequestMessage(HttpMethod.Head, $"http://127.0.0.1:{server.Port}/status"))
        using (var headRes = await http.SendAsync(headReq))
        {
            AssertEqual(HttpStatusCode.OK, headRes.StatusCode, "HEAD /status succeeds");
        }

        using (var optReq = new HttpRequestMessage(HttpMethod.Options, $"http://127.0.0.1:{server.Port}/offset"))
        using (var optRes = await http.SendAsync(optReq))
        {
            AssertEqual(HttpStatusCode.NoContent, optRes.StatusCode, "OPTIONS returns 204");
            Assert(optRes.Headers.Contains("Access-Control-Allow-Private-Network"), "PNA header present");
        }

        using (var postRes = await http.PostAsync($"http://127.0.0.1:{server.Port}/offset", new StringContent("")))
        {
            AssertEqual(HttpStatusCode.MethodNotAllowed, postRes.StatusCode, "POST rejected with 405");
        }

        // Concurrent Start/Stop stress
        for (int i = 0; i < 20; i++)
        {
            server.Stop();
            server.Start(port);
        }
        server.Dispose();
        server.Start(port);
        Assert(!server.IsRunning, "Start after Dispose must remain stopped");
    }

    private sealed class BlockingUiSyncContext : SynchronizationContext
    {
        private readonly Thread _uiThread = Thread.CurrentThread;
        private readonly ConcurrentQueue<(SendOrPostCallback d, object? s)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public void Drain()
        {
            while (_queue.TryDequeue(out var item))
            {
                item.d(item.s);
            }
        }
    }

    private static async Task TestAudioEngineCalibrationNoDeadlockAsync()
    {
        var prevCtx = SynchronizationContext.Current;
        var uiCtx = new BlockingUiSyncContext();
        SynchronizationContext.SetSynchronizationContext(uiCtx);
        try
        {
            string dir = CreateTempDir();
            try
            {
                var journal = new EndpointVolumeJournal(dir);
                using var engine = new AudioEngineService(journal);

                string summary = engine.GetDiagnosticSummary();
                Assert(summary.Contains("Cap(gaps=0", StringComparison.Ordinal), "Diagnostic summary should include capture health");
                AssertEqual(35, AudioEngineService.GetBasePaddingMs(true), "Wireless target queue padding");

                // Invoke StartCalibrationAudioAsync on the UI SynchronizationContext, then synchronously Dispose()
                // on the same thread without pumping uiCtx -> must NOT deadlock!
                Task startTask = engine.StartCalibrationAudioAsync(0, null, null, null, null);
                var sw = Stopwatch.StartNew();
                engine.Dispose();
                sw.Stop();
                Assert(sw.ElapsedMilliseconds < 900, $"Dispose deadlocked on UI SyncContext ({sw.ElapsedMilliseconds}ms)");
                await startTask;
                uiCtx.Drain();
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }
    }

    private static async Task TestMediaPlayerSyncNoDeadlockAsync()
    {
        var prevCtx = SynchronizationContext.Current;
        var uiCtx = new BlockingUiSyncContext();
        SynchronizationContext.SetSynchronizationContext(uiCtx);
        try
        {
            using var svc = new MediaPlayerSyncService();
            Task<string> syncTask = svc.TrySyncActivePlayersAsync(100, force: false, waitForLock: true);
            var sw = Stopwatch.StartNew();
            bool finished = svc.ResetSyncedPlayerDelayAsync(1500).Wait(900);
            sw.Stop();
            Assert(finished, $"ResetSyncedPlayerDelayAsync deadlocked on UI SyncContext ({sw.ElapsedMilliseconds}ms)");
            await syncTask;
            uiCtx.Drain();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }
    }

    private static void TestMediaPlayerSyncWin32Lookup()
    {
        using var svc = new MediaPlayerSyncService();
        uint pid = (uint)Environment.ProcessId;
        using var self = Process.GetCurrentProcess();
        string expectedStem = self.ProcessName;

        Assert(svc.TryQueryExecutableStemForTest(pid, out string queriedStem), "QueryFullProcessImageNameW failed on current process");
        AssertEqual(expectedStem, queriedStem, "QueryFullProcessImageNameW stem");

        Assert(svc.TryFindProcessInSnapshotForTest(pid, out string snapshotStem), "CreateToolhelp32Snapshot failed to locate current process");
        AssertEqual(expectedStem, snapshotStem, "CreateToolhelp32Snapshot stem");
    }

    private static async Task TestMediaPlayerSyncResetSafetyAsync()
    {
        using var svc = new MediaPlayerSyncService();
        int clearedCount = 0;
        svc.OnPlayerSyncCleared += () => Interlocked.Increment(ref clearedCount);

        bool lockAcquired = await svc.AcquireSyncLockForTestAsync(1000);
        Assert(lockAcquired, "Test should acquire sync lock");
        try
        {
            svc.SeedSyncedStateForTest(Environment.ProcessId, "VLC", 150, viaHttp: true);

            // Reset timeout while another sync holds _syncLock must NOT drop tracked state prematurely
            await svc.ResetSyncedPlayerDelayAsync(lockTimeoutMs: 40);
            Assert(svc.HasSyncedTrackingForTest, "Reset lock timeout must preserve synced tracking");
            AssertEqual(0, Volatile.Read(ref clearedCount), "Reset lock timeout must not fire OnPlayerSyncCleared");
        }
        finally
        {
            svc.ReleaseSyncLockForTest();
        }

        // Verify chained Reset -> Start serialization: Hold lock briefly while queueing Reset then Start(waitForLock: true)
        lockAcquired = await svc.AcquireSyncLockForTestAsync(1000);
        Assert(lockAcquired, "Test should re-acquire sync lock");
        Task resetTask;
        Task<string> syncTask;
        try
        {
            svc.SeedSyncedStateForTest(Environment.ProcessId, "VLC", 150, viaHttp: true);
            resetTask = svc.ResetSyncedPlayerDelayAsync(lockTimeoutMs: 1000);
            syncTask = svc.TrySyncActivePlayersAsync(150, force: false, waitForLock: true);
            await Task.Delay(25);
        }
        finally
        {
            svc.ReleaseSyncLockForTest();
        }

        await resetTask;
        Assert(!svc.HasSyncedTrackingForTest, "Completed Reset must clear tracked state");
        AssertEqual(1, Volatile.Read(ref clearedCount), "Completed Reset must notify clear once");
        string syncStatus = await syncTask;
        Assert(!string.IsNullOrEmpty(syncStatus), "Serialized Start completed cleanly after Reset");
    }
}
