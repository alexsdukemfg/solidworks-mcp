using System.Runtime.InteropServices;
using SolidWorksMcpApp.Logging;

namespace SolidWorksMcpApp;

/// <summary>
/// The OLE message filter interface. Declared by hand because it is not projected by the .NET
/// COM interop assemblies.
/// </summary>
[ComImport]
[Guid("00000016-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IOleMessageFilter
{
    [PreserveSig]
    int HandleInComingCall(int callType, IntPtr callerThread, int tickCount, IntPtr interfaceInfo);

    [PreserveSig]
    int RetryRejectedCall(IntPtr calleeThread, int tickCount, int rejectType);

    [PreserveSig]
    int MessagePending(IntPtr calleeThread, int tickCount, int pendingType);
}

/// <summary>
/// Registers a COM message filter on the SolidWorks STA thread.
/// </summary>
/// <remarks>
/// SolidWorks is a single-threaded COM server that refuses inbound calls while it is busy with a
/// long operation such as a rebuild or an interference check. Without a message filter the CLR
/// surfaces that refusal to the caller immediately as RPC_E_CALL_REJECTED, so a tool call that
/// merely arrived at a bad moment fails outright. Registering a filter lets us answer "retry
/// later" instead, which is the documented way to automate SolidWorks reliably.
///
/// The filter is per-thread, so <see cref="Register"/> must be called on the STA thread that owns
/// the SolidWorks COM objects, and the returned handle must be disposed on that same thread.
/// </remarks>
internal sealed class ComMessageFilter : IOleMessageFilter, IDisposable
{
    private const int PendingMsgWaitDefProcess = 2;

    private readonly int _timeoutMs;
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
    private IOleMessageFilter? _previousFilter;
    private bool _disposed;

    private ComMessageFilter(int timeoutMs) => _timeoutMs = timeoutMs;

    /// <summary>
    /// Installs a message filter on the calling thread. Must be called from an STA thread; on any
    /// other apartment COM has nowhere to put the filter and this returns a no-op handle.
    /// </summary>
    /// <returns>A handle that restores the previously registered filter when disposed.</returns>
    public static IDisposable Register(int timeoutMs = ComRetryPolicy.DefaultTimeoutMs)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            ServerLogBuffer.Append(
                "WARN",
                "COM",
                "Skipped COM message filter registration because the calling thread is not STA. Calls rejected by a busy SolidWorks will fail instead of retrying.");
            return new NoOpRegistration();
        }

        var filter = new ComMessageFilter(timeoutMs);
        int hr = CoRegisterMessageFilter(filter, out IOleMessageFilter? previousFilter);
        if (hr < 0)
        {
            ServerLogBuffer.Append(
                "WARN",
                "COM",
                $"CoRegisterMessageFilter failed with HRESULT 0x{hr:X8}. Calls rejected by a busy SolidWorks will fail instead of retrying.");
            return new NoOpRegistration();
        }

        filter._previousFilter = previousFilter;

        ServerLogBuffer.Append(
            "INFO",
            "COM",
            $"COM message filter registered on the SolidWorks STA thread with a {timeoutMs} ms per-call retry budget.");
        return filter;
    }

    /// <summary>
    /// Called when another process calls into this one. The bridge only makes outbound calls, so
    /// inbound calls are simply accepted.
    /// </summary>
    public int HandleInComingCall(int callType, IntPtr callerThread, int tickCount, IntPtr interfaceInfo)
        => ComServerCall.IsHandled;

    /// <summary>
    /// Called when SolidWorks refuses one of our calls. This is the reason the filter exists.
    /// </summary>
    public int RetryRejectedCall(IntPtr calleeThread, int tickCount, int rejectType)
    {
        int decision = ComRetryPolicy.Decide(rejectType, tickCount, _timeoutMs);
        if (decision == ComRetryPolicy.CancelCall)
        {
            ServerLogBuffer.Append(
                "ERROR",
                "COM",
                $"Abandoning a COM call rejected by SolidWorks after {tickCount} ms (rejectType={rejectType}, budget={_timeoutMs} ms). SolidWorks is busy, hung, or waiting on a modal dialog.");
        }

        return decision;
    }

    /// <summary>
    /// Called while we are blocked waiting on SolidWorks and a message arrives. Keep waiting and
    /// let COM dispatch the message rather than cancelling the in-flight call.
    /// </summary>
    public int MessagePending(IntPtr calleeThread, int tickCount, int pendingType)
        => PendingMsgWaitDefProcess;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Message filters are per-thread, so restoring from anywhere else would leave this
        // thread's filter installed and overwrite an unrelated thread's instead.
        if (Environment.CurrentManagedThreadId == _ownerThreadId)
        {
            CoRegisterMessageFilter(_previousFilter, out _);
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoRegisterMessageFilter(
        IOleMessageFilter? newFilter,
        out IOleMessageFilter? oldFilter);

    private sealed class NoOpRegistration : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
