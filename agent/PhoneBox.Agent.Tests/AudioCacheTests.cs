using Xunit;

namespace PhoneBox.Agent.Tests;

/// <summary>The volume cache behind /api/state (macOS / Linux AudioControl) with a fake reader.</summary>
public class AudioCacheTests
{
    [Fact]
    public void SnapshotReturnsAtOnceAndFillsInTheBackground()
    {
        using var gate = new ManualResetEventSlim(false);
        var audio = new AudioControl(() => { gate.Wait(TimeSpan.FromSeconds(10)); return new AudioSnapshot(42, false); });

        Assert.Null(audio.Snapshot()); // nothing read yet, and the call did not wait for the reader
        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Assert.Equal(42, audio.Snapshot()?.Volume);
    }

    [Theory]
    [InlineData(true, true, 2)]   // macOS, read in-process: refreshed after 900 ms
    [InlineData(true, false, 1)]  // macOS, read by starting osascript: kept for 10 s, not re-read every second
    [InlineData(true, null, 1)]   // macOS, no reading at all (osascript said "missing value"): tried again after 10 s
    [InlineData(false, null, 2)]  // Linux, no sink for a moment: retried after 900 ms as before
    public void OnMacOnlyAControllableOutputIsReadEverySecond(bool mac, bool? canControl, int expectedReads)
    {
        var reads = 0;
        var audio = new AudioControl(() =>
        {
            Interlocked.Increment(ref reads);
            return canControl is { } can ? new AudioSnapshot(42, false, can) : null;
        }, slowReadsForUncontrollable: mac);

        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 1 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Thread.Sleep(1100); // past the 900 ms of a controllable output, well inside the 10 s of the other kind
        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => !audio.Refreshing, TimeSpan.FromSeconds(10)));

        Assert.Equal(expectedReads, Volatile.Read(ref reads));
    }

    [Theory]
    [InlineData(0, 10_000)]
    [InlineData(1, 10_000)]
    [InlineData(2, 20_000)]
    [InlineData(5, 160_000)]
    [InlineData(6, 300_000)]  // capped at 5 minutes
    [InlineData(1000, 300_000)]
    public void AnEmptyReadingWaitsTwiceAsLongEachTime(int failures, long expectedMs) =>
        Assert.Equal(expectedMs, AudioControl.FailedReadMaxAgeMs(failures));

    [Fact]
    public void ChoosingAnotherOutputReadsItAtOnce()
    {
        var reads = 0;
        uint output = 1;
        var audio = new AudioControl(() => { Interlocked.Increment(ref reads); return null; },
            slowReadsForUncontrollable: true, outputId: () => output);

        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 1 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
        audio.Snapshot(); // empty, so kept for 10 s: no second read
        Assert.True(SpinWait.SpinUntil(() => !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Assert.Equal(1, Volatile.Read(ref reads));

        output = 2; // e.g. from the display's speakers to headphones
        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 2 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void ChoosingAnotherOutputDoesNotWaitForAReadOfTheOldOne()
    {
        using var release = new ManualResetEventSlim(false);
        var reads = 0;
        uint output = 1;
        var audio = new AudioControl(() =>
        {
            if (Interlocked.Increment(ref reads) == 1) release.Wait(TimeSpan.FromSeconds(10)); // the old output's read is slow
            return null;
        }, slowReadsForUncontrollable: true, outputId: () => output);

        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 1, TimeSpan.FromSeconds(10)));
        output = 2;
        audio.Snapshot(); // the new output is read now, while the old read is still blocked
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 2, TimeSpan.FromSeconds(5)));

        release.Set();
        Assert.True(SpinWait.SpinUntil(() => !audio.Refreshing, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void AnOlderBackgroundReadCannotReplaceANewerCurrentReading()
    {
        using var started = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var audio = new AudioControl(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                // the background read starts first and is slow: it saw the old volume
                started.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return new AudioSnapshot(20, false);
            }
            return new AudioSnapshot(60, false); // a control action reads later and sees the new volume
        });

        audio.Snapshot();
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(60, audio.Current()?.Volume);

        release.Set();
        Assert.True(SpinWait.SpinUntil(() => !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Assert.Equal(60, audio.Snapshot()?.Volume);
        Assert.Equal(60, audio.Current()?.Volume); // still fresh, and still the newer reading
    }

    private sealed class FakeWatch : IChangeWatch
    {
        public volatile bool Ended;
        public Action? Changed;
        public bool Running => !Ended;
        public void Dispose() => Ended = true;
    }

    [Fact]
    public void WithAWatcherTheVolumeIsReadAgainOnlyWhenItReportsAChange()
    {
        var reads = 0; var starts = 0;
        var watch = new FakeWatch();
        using var audio = new AudioControl(() => { Interlocked.Increment(ref reads); return new AudioSnapshot(42, false); },
            startWatch: changed => { Interlocked.Increment(ref starts); watch.Changed = changed; return watch; });

        audio.Snapshot(); // starts the watcher and reads once
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 1 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Thread.Sleep(1100); // past the 900 ms that reads every second without a watcher
        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Assert.Equal(1, Volatile.Read(ref reads));

        watch.Changed!(); // the volume keys, another app, another output
        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 2 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
        audio.Snapshot(); // one change, one read
        Assert.True(SpinWait.SpinUntil(() => !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.Equal(1, Volatile.Read(ref starts));
    }

    [Fact]
    public void AWatcherThatEndsOrCannotStartLeavesTheVolumeReadEverySecond()
    {
        var reads = 0; var starts = 0;
        var watch = new FakeWatch();
        using var audio = new AudioControl(() => { Interlocked.Increment(ref reads); return new AudioSnapshot(42, false); },
            startWatch: _ => Interlocked.Increment(ref starts) == 1 ? watch : null);

        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 1 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
        watch.Ended = true; // the sound server restarted
        Thread.Sleep(1100);
        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 2 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Assert.False(audio.WatchRunning);
        Thread.Sleep(1100);
        audio.Snapshot(); // still read every second, and the watcher is not restarted at every frame
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 3 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Assert.Equal(1, Volatile.Read(ref starts));
    }

    [Fact]
    public void WithAWatcherAFailedReadingIsStillRetriedEverySecond()
    {
        var reads = 0;
        var watch = new FakeWatch();
        using var audio = new AudioControl(() => Interlocked.Increment(ref reads) == 1 ? null : new AudioSnapshot(42, false),
            startWatch: _ => watch);

        audio.Snapshot(); // wpctl timed out under load: nothing read
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 1 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Thread.Sleep(1100);
        audio.Snapshot();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 2 && !audio.Refreshing, TimeSpan.FromSeconds(10)));
        Assert.Equal(42, audio.Snapshot()?.Volume);
    }

    [Fact]
    public void DisposingStopsTheWatcher()
    {
        var watch = new FakeWatch();
        var audio = new AudioControl(() => new AudioSnapshot(42, false), startWatch: _ => watch);
        audio.Snapshot();
        Assert.True(audio.WatchRunning);
        audio.Dispose();
        Assert.True(watch.Ended);
        Assert.False(audio.WatchRunning);
        audio.Snapshot(); // a panel still asking while the agent stops does not start another one
        Assert.False(audio.WatchRunning);
    }

    [Theory]
    [InlineData("    \"type\": \"PipeWire:Interface:Node\",", true)]
    [InlineData("    \"type\": \"PipeWire:Interface:Metadata\",", true)] // a new default output
    [InlineData("    \"type\": \"PipeWire:Interface:Device\",", true)]
    [InlineData("    \"type\": \"PipeWire:Interface:Client\",", false)] // every wpctl started anywhere
    [InlineData("    \"type\": \"PipeWire:Interface:Port\",", false)]
    [InlineData("        \"factory.type.name\": \"PipeWire:Interface:Node\",", false)]
    [InlineData("            \"type\": \"\",", false)]
    public void PwDumpReportsOutputsAndTheDefaultButNotClients(string line, bool change) =>
        Assert.Equal(change, AudioControl.IsPwDumpChange(line));

    [Theory]
    [InlineData("Event 'change' on sink #52", true)]
    [InlineData("Event 'new' on sink #13998", true)]
    [InlineData("Event 'change' on server #4294967295", true)] // a new default output
    [InlineData("Event 'new' on client #13992", false)]
    [InlineData("Event 'change' on sink-input #70", false)]
    [InlineData("Event 'new' on source #13998", false)]
    public void PactlReportsOutputsAndTheServerButNotClients(string line, bool change) =>
        Assert.Equal(change, AudioControl.IsPactlChange(line));
}
