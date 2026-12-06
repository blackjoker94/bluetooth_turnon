using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;

namespace bluetooth_turnon
{
    /// <summary>
    /// Thread-safe adapter to await Windows Runtime IAsyncOperation and IAsyncAction.
    /// Handles synchronous completion, error states, and cancellations without deadlocking.
    /// </summary>
    internal static class WinRtAsyncExtensions
    {
        public static Task<T> AsTask<T>(this IAsyncOperation<T> asyncOp, CancellationToken ct = default)
        {
            if (asyncOp == null) throw new ArgumentNullException(nameof(asyncOp));

            if (TryCompleteSynchronously(asyncOp, () => asyncOp.GetResults(), ct, disposeOnCancel: true, out var fastTask))
                return fastTask;

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ctr = RegisterCancellation(asyncOp, tcs, ct);

            try
            {
                asyncOp.Completed = (info, status) =>
                {
                    HandleCompletedStatus(
                        status,
                        () => info.GetResults(),
                        () => info.ErrorCode,
                        tcs,
                        ctr,
                        ct,
                        disposeResult: true);
                };
            }
            catch
            {
                try { ctr.Dispose(); } catch { }
                throw;
            }
            return tcs.Task;
        }

        public static Task AsTask(this IAsyncAction asyncAction, CancellationToken ct = default)
        {
            if (asyncAction == null) throw new ArgumentNullException(nameof(asyncAction));

            if (TryCompleteSynchronously(
                asyncAction,
                () => { asyncAction.GetResults(); return true; },
                ct,
                disposeOnCancel: false,
                out var fastTask))
            {
                return fastTask;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ctr = RegisterCancellation(asyncAction, tcs, ct);

            try
            {
                asyncAction.Completed = (info, status) =>
                {
                    HandleCompletedStatus(
                        status,
                        () => { info.GetResults(); return true; },
                        () => info.ErrorCode,
                        tcs,
                        ctr,
                        ct,
                        disposeResult: false);
                };
            }
            catch
            {
                try { ctr.Dispose(); } catch { }
                throw;
            }
            return tcs.Task;
        }

        private static bool TryCompleteSynchronously<T>(
            IAsyncInfo asyncInfo,
            Func<T> getResults,
            CancellationToken ct,
            bool disposeOnCancel,
            out Task<T> task)
        {
            switch (asyncInfo.Status)
            {
                case AsyncStatus.Completed:
                    var completedTcs = new TaskCompletionSource<T>();
                    CompleteFromGetResults(completedTcs, getResults, ct, disposeOnCancel);
                    task = completedTcs.Task;
                    return true;

                case AsyncStatus.Error:
                    var errorTcs = new TaskCompletionSource<T>();
                    if (ct.IsCancellationRequested)
                    {
                        TrySetCanceled(errorTcs, ct);
                    }
                    else
                    {
                        errorTcs.TrySetException(GetSafeErrorCode(asyncInfo));
                    }
                    task = errorTcs.Task;
                    return true;

                case AsyncStatus.Canceled:
                    var canceledTcs = new TaskCompletionSource<T>();
                    TrySetCanceled(canceledTcs, ct);
                    task = canceledTcs.Task;
                    return true;

                default:
                    task = null;
                    return false;
            }
        }

        private static CancellationTokenRegistration RegisterCancellation<T>(
            IAsyncInfo asyncInfo,
            TaskCompletionSource<T> tcs,
            CancellationToken ct)
        {
            if (!ct.CanBeCanceled)
                return default;

            CancellationTokenRegistration ctr = default;
            ctr = ct.Register(() =>
            {
                try { asyncInfo.Cancel(); } catch { }
                // Allow WinRT 500ms to invoke Completed gracefully; fallback to ensure caller is unblocked if WinRT hangs
                Task.Delay(500).ContinueWith(_ =>
                {
                    try { ctr.Dispose(); } catch { }
                    TrySetCanceled(tcs, ct);
                }, TaskScheduler.Default);
            });

            tcs.Task.ContinueWith(_ =>
            {
                try { ctr.Dispose(); } catch { }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            return ctr;
        }

        private static void HandleCompletedStatus<T>(
            AsyncStatus status,
            Func<T> getResults,
            Func<Exception> getErrorCode,
            TaskCompletionSource<T> tcs,
            CancellationTokenRegistration ctr,
            CancellationToken ct,
            bool disposeResult)
        {
            try { ctr.Dispose(); } catch { }
            switch (status)
            {
                case AsyncStatus.Completed:
                    CompleteFromGetResults(tcs, getResults, ct, disposeResult);
                    break;
                case AsyncStatus.Canceled:
                    TrySetCanceled(tcs, ct);
                    break;
                case AsyncStatus.Error:
                    if (ct.IsCancellationRequested)
                    {
                        TrySetCanceled(tcs, ct);
                    }
                    else
                    {
                        Exception err = null;
                        try { err = getErrorCode(); } catch { }
                        tcs.TrySetException(err ?? new Exception("WinRT error."));
                    }
                    break;
            }
        }

        private static void CompleteFromGetResults<T>(
            TaskCompletionSource<T> tcs,
            Func<T> getResults,
            CancellationToken ct,
            bool disposeResult)
        {
            T res;
            try
            {
                res = getResults();
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    TrySetCanceled(tcs, ct);
                }
                else
                {
                    tcs.TrySetException(ex);
                }
                return;
            }

            if (ct.IsCancellationRequested)
            {
                // Cancellation was requested while the operation completed.
                // Immediately dispose the result so it doesn't leak or hold the ACL link open,
                // then signal cancellation on tcs.
                if (disposeResult) DisposeWinRtObject(res);
                TrySetCanceled(tcs, ct);
            }
            else if (!tcs.TrySetResult(res) && disposeResult)
            {
                DisposeWinRtObject(res);
            }
        }

        private static Exception GetSafeErrorCode(IAsyncInfo asyncInfo)
        {
            try
            {
                return asyncInfo.ErrorCode ?? new Exception("WinRT error.");
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static void TrySetCanceled<T>(TaskCompletionSource<T> tcs, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                tcs.TrySetCanceled(ct);
            else
                tcs.TrySetCanceled();
        }

        private static void DisposeWinRtObject(object obj)
        {
            if (obj == null) return;
            try
            {
                if (obj is Windows.Devices.Bluetooth.GenericAttributeProfile.GattDeviceServicesResult gattResult)
                {
                    if (gattResult.Services != null)
                    {
                        foreach (var s in gattResult.Services)
                        {
                            try { s.Dispose(); } catch { }
                        }
                    }
                }
                else if (obj is Windows.Devices.Bluetooth.Rfcomm.RfcommDeviceServicesResult rfcommResult)
                {
                    if (rfcommResult.Services != null)
                    {
                        foreach (var s in rfcommResult.Services)
                        {
                            try { s.Dispose(); } catch { }
                        }
                    }
                }

                if (obj is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch { }
        }
    }
}
