// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading.Tasks;

namespace MouseWithoutBorders.Core;

// How a blocking cross-thread invoke waits for the target form thread to run the action.
internal static class UiWait
{
    internal const int PollSliceMs = 16;

    // A kernel wait does not pump Win32 messages, so the UI and input-callback threads still run DoEvents
    // between short slices; otherwise a target thread that invokes back into the waiter would deadlock.
    internal const int PumpSliceMs = 1;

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

    // LowLatencyInput: wake as soon as the action completes.
    internal static void Signalled(Task done, bool pump, Action doEvents)
    {
        if (!pump)
        {
            done.Wait();
            return;
        }

        while (!done.Wait(PumpSliceMs))
        {
            doEvents();
        }
    }
}
