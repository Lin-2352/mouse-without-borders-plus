// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;

namespace MouseWithoutBorders.Core;

// Pacing applied on the input hook thread after a release package has been sent.
internal static class InputPacing
{
    internal const int ReleaseSleepMs = 10;

    internal static bool IsMouseRelease(int dwFlags) => dwFlags is WM.WM_LBUTTONUP or WM.WM_RBUTTONUP;

    internal static bool IsKeyRelease(int dwFlags) => dwFlags is WM.WM_KEYUP or WM.WM_SYSKEYUP;

    // Legacy behaviour sleeps 10 ms after each release; LowLatencyInput skips it because TCP already keeps packages in order.
    internal static void AfterRelease(bool lowLatency, Action<int> sleep)
    {
        if (!lowLatency)
        {
            sleep(ReleaseSleepMs);
        }
    }
}
