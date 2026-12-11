// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace ManagedCommon
{
    public static class RunnerHelper
    {
        // The standalone build has no PowerToys.exe runner to follow, so there is nothing to wait for.
        public static void WaitForPowerToysRunnerExitFallback(System.Action act)
        {
            Logger.LogInfo("No PowerToys runner in standalone mode; not waiting for it to exit.");
        }
    }
}
