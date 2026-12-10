using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Helpers;

public class ExtractionProgressTrackerTest
{
    [Fact]
    public void Percentage_StartsAtZero()
    {
        var tracker = new ExtractionProgressTracker(100);

        Assert.Equal(0, tracker.Percentage);
    }

    [Fact]
    public void Report_SingleEntry_ReportsPercentageOfEntry()
    {
        var tracker = new ExtractionProgressTracker(200);

        tracker.Report(new("a.bin", 50, 200));
        Assert.Equal(25, tracker.Percentage);

        tracker.Report(new("a.bin", 200, 200));
        Assert.Equal(100, tracker.Percentage);
    }

    [Fact]
    public void Report_MultipleEntries_AggregatesAcrossEntries()
    {
        // Two entries of 100 and 300 bytes. Each entry reports its own 0-100% which must not leak into the overall value.
        var tracker = new ExtractionProgressTracker(400);

        tracker.Report(new("a.bin", 100, 100));
        Assert.Equal(25, tracker.Percentage);

        tracker.Report(new("b.bin", 150, 300));
        Assert.Equal(62, tracker.Percentage);

        tracker.Report(new("b.bin", 300, 300));
        Assert.Equal(100, tracker.Percentage);
    }

    [Fact]
    public void Report_NewEntryStartingAtZero_DoesNotMoveBackwards()
    {
        var tracker = new ExtractionProgressTracker(200);

        tracker.Report(new("a.bin", 100, 100));
        tracker.Report(new("b.bin", 0, 100));

        Assert.Equal(50, tracker.Percentage);
    }

    [Fact]
    public void Report_LowerValueThanBefore_DoesNotDecrease()
    {
        var tracker = new ExtractionProgressTracker(100);

        tracker.Report(new("a.bin", 80, 100));
        tracker.Report(new("a.bin", 10, 100));

        Assert.Equal(80, tracker.Percentage);
    }

    [Fact]
    public void Report_MoreBytesThanTotal_ClampsTo100()
    {
        var tracker = new ExtractionProgressTracker(100);

        tracker.Report(new("a.bin", 500, 100));

        Assert.Equal(100, tracker.Percentage);
    }

    [Fact]
    public void Report_UnknownEntryTotal_StillWorks()
    {
        var tracker = new ExtractionProgressTracker(100);

        tracker.Report(new("a.bin", 40, null));

        Assert.Equal(40, tracker.Percentage);
    }

    [Fact]
    public void Report_ZeroTotalBytes_StaysAtZeroWithoutThrowing()
    {
        var tracker = new ExtractionProgressTracker(0);

        tracker.Report(new("a.bin", 10, null));

        Assert.Equal(0, tracker.Percentage);
    }

    [Fact]
    public void Report_NegativeBytes_IsTreatedAsZero()
    {
        var tracker = new ExtractionProgressTracker(100);

        tracker.Report(new("a.bin", -5, 100));

        Assert.Equal(0, tracker.Percentage);
    }

    [Fact]
    public void Changed_OnlyFiresWhenPercentageIncreases()
    {
        var tracker = new ExtractionProgressTracker(100);
        var values = new List<Int32>();

        tracker.Changed += values.Add;

        tracker.Report(new("a.bin", 10, 100));
        tracker.Report(new("a.bin", 10, 100));
        tracker.Report(new("a.bin", 5, 100));
        tracker.Report(new("a.bin", 30, 100));

        Assert.Equal([10, 30], values);
    }

    [Fact]
    public void Complete_SetsPercentageTo100AndRaisesChanged()
    {
        var tracker = new ExtractionProgressTracker(100);
        var values = new List<Int32>();

        tracker.Changed += values.Add;

        tracker.Report(new("a.bin", 20, 100));
        tracker.Complete();

        Assert.Equal(100, tracker.Percentage);
        Assert.Equal([20, 100], values);
    }

    [Fact]
    public void Complete_WithoutSubscribers_DoesNotThrow()
    {
        var tracker = new ExtractionProgressTracker(100);

        tracker.Complete();

        Assert.Equal(100, tracker.Percentage);
    }

    [Fact]
    public void Report_WithoutSubscribers_DoesNotThrow()
    {
        var tracker = new ExtractionProgressTracker(100);

        tracker.Report(new("a.bin", 50, 100));

        Assert.Equal(50, tracker.Percentage);
    }

    [Fact]
    public void Report_Concurrent_StaysWithinBoundsAndEndsAtTotal()
    {
        var tracker = new ExtractionProgressTracker(1000);

        Parallel.For(1, 1001, i => tracker.Report(new("a.bin", i, 1000)));

        Assert.Equal(100, tracker.Percentage);
    }

    [Fact]
    public void Report_ThrowingHandler_Propagates()
    {
        // UnpackClient relies on this to cancel an extraction from within the progress callback.
        var tracker = new ExtractionProgressTracker(100);

        tracker.Changed += _ => throw new OperationCanceledException();

        Assert.Throws<OperationCanceledException>(() => tracker.Report(new("a.bin", 10, 100)));
    }
}
