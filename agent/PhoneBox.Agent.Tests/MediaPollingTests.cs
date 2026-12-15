using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

// Now Playing on macOS and Linux is read by starting a tool (nowplaying-cli, playerctl, osascript); it is read every
// second only while a panel or a rule asks for it.
public sealed class MediaPollingTests
{
    [Fact]
    public void ReadsEverySecondOnlyWhileSomethingAskedRecently()
    {
        const long asked = 100_000;
        Assert.False(MediaMonitor.IsIdle(asked, asked));
        Assert.False(MediaMonitor.IsIdle(asked, asked + MediaMonitor.WantedForMs - 1));
        Assert.True(MediaMonitor.IsIdle(asked, asked + MediaMonitor.WantedForMs));
        Assert.True(MediaMonitor.IdlePoll > MediaMonitor.ActivePoll);
    }

    [Fact]
    public void AControlReadsAgainWhenTheLastReadingIsOldEvenIfSomethingJustAsked()
    {
        const long read = 100_000;
        Assert.False(MediaMonitor.IsStale(read, read + MediaMonitor.FreshForMs));
        Assert.True(MediaMonitor.IsStale(read, read + MediaMonitor.FreshForMs + 1));
        Assert.True(MediaMonitor.IsStale(long.MinValue / 2, read)); // never read yet
        Assert.True(MediaMonitor.FreshForMs < MediaMonitor.IdlePoll.TotalMilliseconds);
    }

    [Fact]
    public void TheFirstRequestAfterAQuietSpellReadsAtOnce()
    {
        var monitor = new MediaMonitor(NullLogger<MediaMonitor>.Instance);
        Assert.False(monitor.ReadingDue);
        monitor.Snapshot(); // nobody had asked before: the panel must not wait out the idle interval
        Assert.True(monitor.ReadingDue);
        monitor.Snapshot(); // asked again at once: still one reading due, and the wake does not overflow
        Assert.True(monitor.ReadingDue);
    }

    [Fact]
    public void ThePanelsStateFrameDoesNotAskForReadings()
    {
        // #523: every panel on screen gets the state frame each second; it takes the last reading with Peek,
        // so only a widget that shows the media (GET /api/media) or a rule keeps the reader at ActivePoll
        var monitor = new MediaMonitor(NullLogger<MediaMonitor>.Instance);
        for (var i = 0; i < 3; i++) Assert.Null(monitor.Peek());
        Assert.False(monitor.ReadingDue);
        monitor.Snapshot();
        Assert.True(monitor.ReadingDue);
    }

    [Fact]
    public async Task SnapshotWakesIdleMonitorForExactlyOneReading()
    {
        var playing = true;
        var reads = 0;
        using var polled = new SemaphoreSlim(0);
        var monitor = new MediaMonitor(NullLogger<MediaMonitor>.Instance)
        {
            ActivePollInterval = TimeSpan.FromSeconds(30),
            IdlePollInterval = TimeSpan.FromSeconds(30),
            ReadPlatform = () =>
            {
                Interlocked.Increment(ref reads);
                var snap = new MediaSnapshot("Spotify", "Track", "Artist", "Album", Volatile.Read(ref playing), 10_000, 120_000, 0, true);
                polled.Release();
                return (snap, "");
            },
        };

        await monitor.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await polled.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, Volatile.Read(ref reads));

            Volatile.Write(ref playing, false);
            monitor.Snapshot(); // wakes from idle for one reading
            monitor.Snapshot(); // already active: no extra wake or reading

            Assert.True(await polled.WaitAsync(TimeSpan.FromSeconds(5)));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
            while (monitor.Peek()?.Playing != false && DateTimeOffset.UtcNow < deadline) await Task.Delay(5);
            Assert.False(monitor.Peek()?.Playing);

            Assert.False(await polled.WaitAsync(TimeSpan.FromMilliseconds(150)));
            Assert.Equal(2, Volatile.Read(ref reads));
        }
        finally
        {
            await monitor.StopAsync(CancellationToken.None);
        }
    }

    private sealed class FakeFollow : IChangeWatch
    {
        public volatile bool Ended;
        public Action? Changed;
        public bool Running => !Ended;
        public void Dispose() => Ended = true;
    }

    [Fact]
    public async Task WhileAFollowerRunsAWatchedPlayerIsReadOnItsChangesNotEverySecond()
    {
        var reads = 0;
        using var polled = new SemaphoreSlim(0);
        var follow = new FakeFollow();
        var monitor = new MediaMonitor(NullLogger<MediaMonitor>.Instance)
        {
            ActivePollInterval = TimeSpan.FromMilliseconds(100),
            IdlePollInterval = TimeSpan.FromSeconds(30),
            ReadPlatform = () =>
            {
                Interlocked.Increment(ref reads);
                polled.Release();
                return (new MediaSnapshot("Spotify", "Track", "Artist", "Album", true, 10_000, 120_000, 0, true), "");
            },
            StartFollow = changed => { follow.Changed = changed; return follow; },
        };
        await monitor.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await polled.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Null(follow.Changed); // nobody asks: no follower
            monitor.Snapshot(); // a widget shows the media
            Assert.True(await polled.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(() => follow.Changed is not null, TimeSpan.FromSeconds(5)));
            monitor.Snapshot();
            Assert.False(await polled.WaitAsync(TimeSpan.FromMilliseconds(500))); // not every ActivePollInterval

            follow.Changed!(); // the next track
            Assert.True(await polled.WaitAsync(TimeSpan.FromSeconds(5)));

            follow.Ended = true; // playerctl ended: back to reading at ActivePollInterval
            follow.Changed!();
            Assert.True(await polled.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await polled.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await monitor.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    // instance, status, title, artist, album, position (µs), length, art, player name, kde:pid; one second apart
    [InlineData("p\tPlaying\tA\tX\tY\t10000000\t180000000\t\tp\t", "p\tPlaying\tA\tX\tY\t11000000\t180000000\t\tp\t", false)] // playback
    [InlineData("p\tPaused\tA\tX\tY\t10000000\t180000000\t\tp\t", "p\tPaused\tA\tX\tY\t10000000\t180000000\t\tp\t", false)]
    [InlineData("p\tPlaying\tA\tX\tY\t10000000\t180000000\t\tp\t", "p\tPaused\tA\tX\tY\t10200000\t180000000\t\tp\t", true)] // paused
    [InlineData("p\tPlaying\tA\tX\tY\t10000000\t180000000\t\tp\t", "p\tPlaying\tB\tX\tY\t0\t200000000\t\tp\t", true)] // next track
    [InlineData("p\tPlaying\tA\tX\tY\t10000000\t180000000\t\tp\t", "p\tPlaying\tA\tX\tY\t60000000\t180000000\t\tp\t", true)] // a seek
    [InlineData("p\tPlaying\tA\tX\tY\t10000000\t180000000\t\tp\t", "q\tPlaying\tA\tX\tY\t10000000\t180000000\t\tq\t", true)] // another player
    [InlineData("p\tPlaying\tA\tX\tY\t10000000\t180000000\t\tp\t", "", true)] // no player left
    [InlineData(null, "p\tPlaying\tA\tX\tY\t10000000\t180000000\t\tp\t", true)]
    // a stream without a length (Firefox's own player stays at 0): no position to keep right
    [InlineData("p\tPlaying\tA\tX\tY\t0\t\t\tp\t", "p\tPlaying\tA\tX\tY\t0\t\t\tp\t", false)]
    public void OnlyAFollowLineThatSaysSomethingNewWakesTheReader(string? before, string line, bool changed) =>
        Assert.Equal(changed, MediaMonitor.FollowLineChanged(before, 100_000, line, 101_000));

    [Fact]
    public void AReadingKeptWhileFollowingIsCarriedForwardSoThePanelsBarDoesNotJumpBack()
    {
        var freq = System.Diagnostics.Stopwatch.Frequency;
        var read = 1_000 * freq;
        var playing = new MediaSnapshot("Spotify", "Track", "Artist", "Album", true, 10_000, 120_000, 0, true) { SampledAt = read };

        var later = MediaMonitor.AsOfNow(playing, read + 8 * freq)!; // 8 s old: the panel would count only 5 of them
        Assert.Equal(18_000, later.PosMs);
        Assert.Equal(read + 8 * freq, later.SampledAt);

        Assert.Same(playing, MediaMonitor.AsOfNow(playing, read + freq / 2)); // fresh: as read
        Assert.Equal(120_000, MediaMonitor.AsOfNow(playing, read + 200 * freq)!.PosMs); // not past the end
        var paused = playing with { Playing = false };
        Assert.Same(paused, MediaMonitor.AsOfNow(paused, read + 8 * freq));
        var faster = playing with { PlaybackRate = 2 };
        Assert.Equal(26_000, MediaMonitor.AsOfNow(faster, read + 8 * freq)!.PosMs);
        var live = playing with { DurMs = 0 }; // no length: the panel shows no position
        Assert.Same(live, MediaMonitor.AsOfNow(live, read + 8 * freq));
    }

    [Fact]
    public void APlayerThatStallsWhileItSaysItPlaysWakesTheReaderOnceItIsThreeSecondsOff()
    {
        const string woke = "p\tPlaying\tA\tX\tY\t10000000\t180000000\t\tp\t";
        const string stuck = "p\tPlaying\tA\tX\tY\t10000000\t180000000\t\tp\t";
        Assert.False(MediaMonitor.FollowLineChanged(woke, 100_000, stuck, 102_000));
        Assert.True(MediaMonitor.FollowLineChanged(woke, 100_000, stuck, 103_500));
    }
}
