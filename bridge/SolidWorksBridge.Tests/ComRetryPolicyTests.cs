using SolidWorksMcpApp;

namespace SolidWorksBridge.Tests;

public class ComRetryPolicyTests
{
    [Fact]
    public void Decide_OnRetryLater_RetriesWithAShortWaitWhileSolidWorksIsBrieflyBusy()
    {
        int decision = ComRetryPolicy.Decide(ComServerCall.RetryLater, elapsedMs: 0);

        Assert.Equal(100, decision);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(999, 100)]
    [InlineData(1_000, 250)]
    [InlineData(9_999, 250)]
    [InlineData(10_000, 1_000)]
    [InlineData(120_000, 1_000)]
    public void Decide_OnRetryLater_BacksOffAsTheWaitGrows(int elapsedMs, int expectedDelayMs)
    {
        int decision = ComRetryPolicy.Decide(ComServerCall.RetryLater, elapsedMs);

        Assert.Equal(expectedDelayMs, decision);
    }

    [Fact]
    public void Decide_OnRetryLater_KeepsRetryingPastTheSlowestMeasuredRealOperation()
    {
        // An interference check on a real assembly was measured at 107.8 seconds, so a call must
        // still be retrying well beyond that rather than being abandoned as hung.
        int decision = ComRetryPolicy.Decide(ComServerCall.RetryLater, elapsedMs: 150_000);

        Assert.NotEqual(ComRetryPolicy.CancelCall, decision);
    }

    [Fact]
    public void Decide_WhenTheRetryBudgetIsExhausted_CancelsTheCall()
    {
        int decision = ComRetryPolicy.Decide(
            ComServerCall.RetryLater,
            elapsedMs: ComRetryPolicy.DefaultTimeoutMs,
            timeoutMs: ComRetryPolicy.DefaultTimeoutMs);

        Assert.Equal(ComRetryPolicy.CancelCall, decision);
    }

    [Fact]
    public void Decide_PastTheRetryBudget_CancelsTheCall()
    {
        int decision = ComRetryPolicy.Decide(ComServerCall.RetryLater, elapsedMs: 5_000, timeoutMs: 1_000);

        Assert.Equal(ComRetryPolicy.CancelCall, decision);
    }

    [Fact]
    public void Decide_OnOutrightRejection_DoesNotRetry()
    {
        // SERVERCALL_REJECTED means SolidWorks will not take the call at all, so retrying would
        // only stall the caller for the full budget before failing anyway.
        int decision = ComRetryPolicy.Decide(ComServerCall.Rejected, elapsedMs: 0);

        Assert.Equal(ComRetryPolicy.CancelCall, decision);
    }

    [Fact]
    public void Decide_OnUnknownRejectType_DoesNotRetry()
    {
        int decision = ComRetryPolicy.Decide(rejectType: 99, elapsedMs: 0);

        Assert.Equal(ComRetryPolicy.CancelCall, decision);
    }

    [Fact]
    public void Decide_OnWrappedTickCount_TreatsTheCallAsFreshInsteadOfExpired()
    {
        int decision = ComRetryPolicy.Decide(ComServerCall.RetryLater, elapsedMs: -1);

        Assert.Equal(100, decision);
    }
}
