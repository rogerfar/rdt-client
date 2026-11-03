using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Services;

namespace RdtClient.Service.Test.Services;

public class TorBoxSlotRotationTest
{
    private static readonly DateTimeOffset Now = new(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);

    private static DbSettingsProvider Settings()
    {
        return new()
        {
            TorBoxSlotRotation = true,
            TorBoxRotationGraceMinutes = 10,
            TorBoxRotationStallMinutes = 20,
            TorBoxRotationExemptSpeed = 1024,
            TorBoxRotationExemptProgress = 80
        };
    }

    private static Torrent Active(Int32 slotMinutes, Int32? lastProgressMinutesAgo = null)
    {
        return new()
        {
            TorrentId = Guid.NewGuid(),
            Hash = Guid.NewGuid().ToString("N"),
            Type = DownloadType.Torrent,
            Added = Now.AddDays(-1),
            RdId = "123",
            RdAdded = Now.AddMinutes(-slotMinutes),
            RdStatus = TorrentStatus.Downloading,
            RdStatusRaw = "stalled (no seeds)",
            RdHost = "False",
            LastProgressAt = lastProgressMinutesAgo == null ? null : Now.AddMinutes(-lastProgressMinutesAgo.Value)
        };
    }

    private static Torrent Waiting(Int64 slotSeconds, Int32 queuedMinutesAgo)
    {
        return new()
        {
            TorrentId = Guid.NewGuid(),
            Hash = Guid.NewGuid().ToString("N"),
            Type = DownloadType.Torrent,
            Added = Now.AddDays(-2),
            RdId = Guid.NewGuid().ToString("N"),
            RdAdded = Now.AddMinutes(-queuedMinutesAgo),
            RdStatus = TorrentStatus.Processing,
            RdStatusRaw = "queued",
            SlotSeconds = slotSeconds
        };
    }

    [Fact]
    public void Observe_Speed_RecordsProgress()
    {
        var torrent = Active(5);
        torrent.RdSpeed = 10;

        TorBoxSlotRotation.Observe(torrent, 0, Settings(), Now);

        Assert.Equal(Now, torrent.LastProgressAt);
        Assert.Null(torrent.FastSeenAt);
    }

    [Fact]
    public void Observe_ProgressIncrease_RecordsProgress()
    {
        var torrent = Active(5);
        torrent.RdSpeed = 0;
        torrent.RdProgress = 3;

        TorBoxSlotRotation.Observe(torrent, 2, Settings(), Now);

        Assert.Equal(Now, torrent.LastProgressAt);
    }

    [Fact]
    public void Observe_NoSpeedNoProgress_KeepsLastProgress()
    {
        var torrent = Active(30, 25);
        torrent.RdSpeed = 0;
        torrent.RdProgress = 2;

        TorBoxSlotRotation.Observe(torrent, 2, Settings(), Now);

        Assert.Equal(Now.AddMinutes(-25), torrent.LastProgressAt);
    }

    [Fact]
    public void Observe_ExemptSpeed_MarksFastOnce()
    {
        var torrent = Active(5);
        torrent.RdSpeed = 1024 * 1024;
        torrent.FastSeenAt = null;

        TorBoxSlotRotation.Observe(torrent, 0, Settings(), Now);
        TorBoxSlotRotation.Observe(torrent, 0, Settings(), Now.AddMinutes(1));

        Assert.Equal(Now, torrent.FastSeenAt);
    }

    [Fact]
    public void Observe_Queued_DoesNothing()
    {
        var torrent = Waiting(0, 5);
        torrent.RdSpeed = 2 * 1024 * 1024;

        TorBoxSlotRotation.Observe(torrent, 0, Settings(), Now);

        Assert.Null(torrent.LastProgressAt);
        Assert.Null(torrent.FastSeenAt);
    }

    [Fact]
    public void SelectRotateOut_NoProgressWithinGrace_Keeps()
    {
        Assert.Null(TorBoxSlotRotation.SelectRotateOut([Active(9)], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void SelectRotateOut_NoProgressAfterGrace_Rotates()
    {
        var torrent = Active(11);

        Assert.Same(torrent, TorBoxSlotRotation.SelectRotateOut([torrent], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void SelectRotateOut_ProgressBeforeCurrentSlot_CountsAsNoProgress()
    {
        var torrent = Active(11, 60);

        Assert.Same(torrent, TorBoxSlotRotation.SelectRotateOut([torrent], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void SelectRotateOut_StalledWithinStallPeriod_Keeps()
    {
        Assert.Null(TorBoxSlotRotation.SelectRotateOut([Active(60, 19)], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void SelectRotateOut_StalledPastStallPeriod_Rotates()
    {
        var torrent = Active(60, 21);

        Assert.Same(torrent, TorBoxSlotRotation.SelectRotateOut([torrent], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void SelectRotateOut_ReachedExemptSpeed_Keeps()
    {
        var torrent = Active(200, 150);
        torrent.FastSeenAt = Now.AddMinutes(-190);

        Assert.Null(TorBoxSlotRotation.SelectRotateOut([torrent], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void SelectRotateOut_PrefersNoProgressThenLongestStalled()
    {
        var stalledLong = Active(120, 90);
        var stalledShort = Active(120, 30);
        var neverProgressed = Active(11);

        Assert.Same(neverProgressed, TorBoxSlotRotation.SelectRotateOut([stalledShort, stalledLong, neverProgressed], Settings(), DateTimeOffset.MinValue, Now));
        Assert.Same(stalledLong, TorBoxSlotRotation.SelectRotateOut([stalledShort, stalledLong], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void SelectRotateOut_ObservedOnlySinceRecently_CountsIdleFromThen()
    {
        var neverProgressed = Active(120);
        var stalled = Active(120, 90);

        Assert.Null(TorBoxSlotRotation.SelectRotateOut([neverProgressed, stalled], Settings(), Now.AddMinutes(-5), Now));
        Assert.Same(neverProgressed, TorBoxSlotRotation.SelectRotateOut([neverProgressed, stalled], Settings(), Now.AddMinutes(-11), Now));
        Assert.Same(stalled, TorBoxSlotRotation.SelectRotateOut([stalled], Settings(), Now.AddMinutes(-21), Now));
    }

    [Fact]
    public void SelectRotateOut_ReachedExemptProgress_Keeps()
    {
        var torrent = Active(200, 150);
        torrent.RdProgress = 99;

        Assert.Null(TorBoxSlotRotation.SelectRotateOut([torrent], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void SelectRotateOut_BelowExemptProgress_Rotates()
    {
        var torrent = Active(200, 150);
        torrent.RdProgress = 79;

        Assert.Same(torrent, TorBoxSlotRotation.SelectRotateOut([torrent], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void SelectRotateOut_ExemptProgressDisabled_Rotates()
    {
        var torrent = Active(200, 150);
        torrent.RdProgress = 99;
        var settings = Settings();
        settings.TorBoxRotationExemptProgress = 0;

        Assert.Same(torrent, TorBoxSlotRotation.SelectRotateOut([torrent], settings, DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void IsFailedInSlot_LifetimeEndedWhileDownloading_IsTrue()
    {
        var torrent = Active(300);
        torrent.Completed = Now;
        torrent.Error = "Torrent lifetime of 240 minutes reached";

        Assert.True(TorBoxSlotRotation.IsFailedInSlot(torrent));
        Assert.False(TorBoxSlotRotation.IsInSlot(torrent));
    }

    [Fact]
    public void IsFailedInSlot_FinishedOnProvider_IsFalse()
    {
        var torrent = Active(300);
        torrent.Completed = Now;
        torrent.Error = "Download failed";
        torrent.RdHost = "True";

        Assert.False(TorBoxSlotRotation.IsFailedInSlot(torrent));
    }

    [Fact]
    public void IsFailedInSlot_AlreadyDeletedOrQueued_IsFalse()
    {
        var deleted = Active(300);
        deleted.Completed = Now;
        deleted.Error = "Torrent lifetime of 240 minutes reached";
        deleted.RdStatusRaw = "deleted";

        var queued = Waiting(0, 5);
        queued.Completed = Now;
        queued.Error = "Torrent lifetime of 240 minutes reached";

        Assert.False(TorBoxSlotRotation.IsFailedInSlot(deleted));
        Assert.False(TorBoxSlotRotation.IsFailedInSlot(queued));
    }

    [Fact]
    public void IsFailedInSlot_NotFailed_IsFalse()
    {
        Assert.False(TorBoxSlotRotation.IsFailedInSlot(Active(300)));
    }

    [Fact]
    public void SelectRotateOut_FinishedOnProvider_Keeps()
    {
        var torrent = Active(60);
        torrent.RdHost = "True";

        Assert.Null(TorBoxSlotRotation.SelectRotateOut([torrent], Settings(), DateTimeOffset.MinValue, Now));
    }

    [Fact]
    public void OrderWaiting_LeastSlotTimeThenLongestWaiting()
    {
        var rotated = Waiting(1800, 300);
        var fresh = Waiting(0, 10);
        var freshOlder = Waiting(0, 60);
        var active = Active(5);

        var order = TorBoxSlotRotation.OrderWaiting([rotated, fresh, active, freshOlder]);

        Assert.Equal([freshOlder, fresh, rotated], order);
    }

    [Fact]
    public void MarkRotatedOut_BanksSlotTimeAndQueues()
    {
        var torrent = Active(25, 22);
        torrent.SlotSeconds = 600;

        TorBoxSlotRotation.MarkRotatedOut(torrent, "abc", Now);

        Assert.Equal(600 + 25 * 60, torrent.SlotSeconds);
        Assert.Equal(1, torrent.Rotations);
        Assert.Null(torrent.LastProgressAt);
        Assert.Equal("abc", torrent.RdId);
        Assert.Equal("queued", torrent.RdStatusRaw);
        Assert.True(TorBoxSlotRotation.IsWaiting(torrent));
        Assert.Equal(TimeSpan.FromSeconds(600 + 25 * 60), TorBoxSlotRotation.GetSlotTime(torrent, Now.AddHours(1)));
    }
}
