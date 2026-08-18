namespace SolidWorksMcpApp;

/// <summary>
/// Reject-type values COM passes to <c>IMessageFilter.RetryRejectedCall</c>.
/// </summary>
internal static class ComServerCall
{
    public const int IsHandled = 0;
    public const int Rejected = 1;
    public const int RetryLater = 2;
}

/// <summary>
/// Decides how long to wait before retrying a COM call that SolidWorks refused because it was
/// busy. Kept separate from the COM plumbing in <see cref="ComMessageFilter"/> so the backoff
/// schedule can be unit tested without a live SolidWorks session.
/// </summary>
internal static class ComRetryPolicy
{
    /// <summary>Returned to COM to abandon the call, which surfaces as RPC_E_CALL_REJECTED.</summary>
    public const int CancelCall = -1;

    /// <summary>
    /// How long a single call may stay in retry before it is treated as a hung SolidWorks rather
    /// than a busy one. Interference checks on real assemblies have been measured at over one
    /// minute, so this has to be generous or the bridge would cancel legitimate work.
    /// </summary>
    public const int DefaultTimeoutMs = 10 * 60 * 1000;

    /// <summary>
    /// Maps the reject reason and how long the call has already been retrying to a COM retry
    /// instruction. A return of 0-99 means retry immediately, 100 or more means wait that many
    /// milliseconds and then retry, and <see cref="CancelCall"/> means give up.
    /// </summary>
    /// <param name="rejectType">The <see cref="ComServerCall"/> value COM supplied.</param>
    /// <param name="elapsedMs">Milliseconds elapsed since the call was first made.</param>
    /// <param name="timeoutMs">Retry budget for a single call.</param>
    public static int Decide(int rejectType, int elapsedMs, int timeoutMs = DefaultTimeoutMs)
    {
        // SERVERCALL_REJECTED means SolidWorks is refusing outright rather than asking us to come
        // back later, so retrying cannot help. Anything that is not a known reject type is
        // likewise not something to spin on.
        if (rejectType != ComServerCall.RetryLater)
        {
            return CancelCall;
        }

        // A negative elapsed time would mean the tick counter wrapped; treat it as a fresh call
        // rather than letting it slip past the timeout check below.
        if (elapsedMs < 0)
        {
            elapsedMs = 0;
        }

        if (elapsedMs >= timeoutMs)
        {
            return CancelCall;
        }

        // Back off as the wait grows: quick retries while SolidWorks is briefly busy between
        // operations, slower polling once it is clearly inside something long like a rebuild or
        // an interference check.
        if (elapsedMs < 1_000)
        {
            return 100;
        }

        if (elapsedMs < 10_000)
        {
            return 250;
        }

        return 1_000;
    }
}
