using System.Runtime.InteropServices;
using SolidWorksMcpApp;

namespace SolidWorksBridge.Tests;

public class ComMessageFilterTests
{
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoRegisterMessageFilter(
        IOleMessageFilter? newFilter,
        out IOleMessageFilter? oldFilter);

    [Fact]
    public void Register_OnStaThread_ActuallyInstallsTheFilterWithCom()
    {
        object? installedFilter = null;

        RunOnStaThread(() =>
        {
            using var registration = ComMessageFilter.Register();

            // Displace whatever is registered so COM hands the current filter back, which is the
            // only way to confirm the registration reached COM rather than just constructing an
            // object. Put ours straight back so Dispose still restores the right thing.
            CoRegisterMessageFilter(null, out IOleMessageFilter? current);
            installedFilter = current;
            CoRegisterMessageFilter(current, out _);
        });

        Assert.IsType<ComMessageFilter>(installedFilter);
    }

    [Fact]
    public void Register_OnStaThread_RestoresThePreviousFilterOnDispose()
    {
        bool filterClearedAfterDispose = false;

        RunOnStaThread(() =>
        {
            // No filter is registered on a fresh STA thread, so disposing should leave it that
            // way rather than leaving ours installed on a thread that has moved on.
            ComMessageFilter.Register().Dispose();

            CoRegisterMessageFilter(null, out IOleMessageFilter? current);
            filterClearedAfterDispose = current is null;
        });

        Assert.True(filterClearedAfterDispose);
    }

    [Fact]
    public void Register_OffStaThread_DegradesToANoOpInsteadOfThrowing()
    {
        // The dispatcher owns an STA thread, but nothing stops another caller from reaching this
        // on a pool thread; it must not take the process down.
        Assert.Equal(ApartmentState.MTA, Thread.CurrentThread.GetApartmentState());

        var exception = Record.Exception(() => ComMessageFilter.Register().Dispose());

        Assert.Null(exception);
    }

    [Fact]
    public void RetryRejectedCall_WhileSolidWorksIsBusy_TellsComToRetryRatherThanFail()
    {
        int decision = OnStaFilter(filter => filter.RetryRejectedCall(
            calleeThread: IntPtr.Zero,
            tickCount: 0,
            rejectType: ComServerCall.RetryLater));

        Assert.NotEqual(ComRetryPolicy.CancelCall, decision);
        Assert.Equal(100, decision);
    }

    [Fact]
    public void RetryRejectedCall_PastTheRetryBudget_GivesUpSoAHungSolidWorksStillSurfacesAnError()
    {
        int decision = OnStaFilter(
            filter => filter.RetryRejectedCall(
                calleeThread: IntPtr.Zero,
                tickCount: 5_000,
                rejectType: ComServerCall.RetryLater),
            timeoutMs: 1_000);

        Assert.Equal(ComRetryPolicy.CancelCall, decision);
    }

    [Fact]
    public void HandleInComingCall_AcceptsInboundCalls()
    {
        int decision = OnStaFilter(filter => filter.HandleInComingCall(
            callType: 0,
            callerThread: IntPtr.Zero,
            tickCount: 0,
            interfaceInfo: IntPtr.Zero));

        Assert.Equal(ComServerCall.IsHandled, decision);
    }

    [Fact]
    public void MessagePending_KeepsWaitingInsteadOfCancellingTheInFlightCall()
    {
        const int pendingMsgWaitDefProcess = 2;

        int decision = OnStaFilter(filter => filter.MessagePending(
            calleeThread: IntPtr.Zero,
            tickCount: 0,
            pendingType: 0));

        Assert.Equal(pendingMsgWaitDefProcess, decision);
    }

    // The three methods do not share a signature, so each slot is invoked through a delegate
    // matching the method that belongs there.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int HandleInComingCallSlot(IntPtr self, int callType, IntPtr callerThread, int tickCount, IntPtr interfaceInfo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RetryOrPendingSlot(IntPtr self, IntPtr threadHandle, int tickCount, int typeArgument);

    // COM dispatches purely by vtable slot, so declaring the three methods in the wrong order in
    // IOleMessageFilter would compile, register, and still pass every test that calls the managed
    // object directly -- while SolidWorks silently invoked the wrong method. These two cases walk
    // the CCW's real vtable the way COM does. For the arguments used here each method yields a
    // distinct result (HandleInComingCall 0, RetryRejectedCall 100, MessagePending 2), so a
    // swapped declaration surfaces as a wrong return value instead of passing quietly.
    [Fact]
    public void RegisteredFilter_DispatchesVtableSlot3ToHandleInComingCall()
    {
        int actual = OnFilterVtable(slotIndex: 3, (pointer, slot) =>
            Marshal.GetDelegateForFunctionPointer<HandleInComingCallSlot>(slot)(
                pointer,
                callType: 0,
                callerThread: IntPtr.Zero,
                tickCount: 0,
                interfaceInfo: IntPtr.Zero));

        Assert.Equal(ComServerCall.IsHandled, actual);
    }

    [Theory]
    [InlineData(4, 100)]
    [InlineData(5, 2)]
    public void RegisteredFilter_DispatchesTheRemainingVtableSlotsToTheExpectedMethods(int slotIndex, int expected)
    {
        int actual = OnFilterVtable(slotIndex, (pointer, slot) =>
            Marshal.GetDelegateForFunctionPointer<RetryOrPendingSlot>(slot)(
                pointer,
                threadHandle: IntPtr.Zero,
                tickCount: 0,
                typeArgument: ComServerCall.RetryLater));

        Assert.Equal(expected, actual);
    }

    private static int OnFilterVtable(int slotIndex, Func<IntPtr, IntPtr, int> invoke)
    {
        int actual = 0;

        RunOnStaThread(() =>
        {
            using var registration = ComMessageFilter.Register();

            IntPtr filterPointer = Marshal.GetComInterfaceForObject(
                registration,
                typeof(IOleMessageFilter));
            try
            {
                // A COM object's first field is its vtable pointer, and slots 0-2 are IUnknown's
                // QueryInterface/AddRef/Release, so IMessageFilter's own methods start at slot 3.
                IntPtr vtable = Marshal.ReadIntPtr(filterPointer);
                IntPtr slot = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);

                actual = invoke(filterPointer, slot);
            }
            finally
            {
                Marshal.Release(filterPointer);
            }
        });

        return actual;
    }

    private static int OnStaFilter(Func<IOleMessageFilter, int> act, int? timeoutMs = null)
    {
        int result = 0;

        RunOnStaThread(() =>
        {
            using var registration = timeoutMs.HasValue
                ? ComMessageFilter.Register(timeoutMs.Value)
                : ComMessageFilter.Register();

            result = act((IOleMessageFilter)registration);
        });

        return result;
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The STA test thread did not finish in time.");

        if (failure != null)
        {
            throw new Xunit.Sdk.XunitException($"The STA test thread threw: {failure}");
        }
    }
}
