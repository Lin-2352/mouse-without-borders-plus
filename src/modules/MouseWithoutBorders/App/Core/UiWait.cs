// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Runtime.InteropServices;
using System.Threading;

using Microsoft.Win32.SafeHandles;

namespace MouseWithoutBorders.Core;

// How a blocking cross-thread invoke waits for the target form thread to run the action.
internal static partial class UiWait
{
    internal const int PollSliceMs = 16;

    // A kernel wait does not pump Win32 messages, so the UI and input-callback threads still run DoEvents
    // between short slices; otherwise a target thread that invokes back into the waiter would deadlock.
    internal const int PumpSliceMs = 1;

    private const int Infinite = -1;

    // Legacy: check the flag, sleep 16 ms, pump if asked, repeat.
    internal static void Poll(Func<bool> isDone, bool pump, Action<int> sleep, Action doEvents)
    {
        while (!isDone())
        {
            sleep(PollSliceMs);

            if (pump)
            {
                doEvents();
            }
        }
    }

    // LowLatencyInput: wake as soon as the action completes. Managed waits (Task.Wait, ManualResetEventSlim.Wait,
    // WaitHandle.WaitOne) dispatch cross-thread sent messages on an STA thread; a raw kernel wait does not,
    // so the only pumping left is the explicit DoEvents, as in the legacy Thread.Sleep loop.
    internal static void Signalled(ManualResetEventSlim done, bool pump, Action doEvents)
    {
        while (!done.IsSet)
        {
            _ = WaitForSingleObject(done.WaitHandle.SafeWaitHandle, pump ? PumpSliceMs : Infinite);

            if (pump && !done.IsSet)
            {
                doEvents();
            }
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeWaitHandle handle, int milliseconds);
}
