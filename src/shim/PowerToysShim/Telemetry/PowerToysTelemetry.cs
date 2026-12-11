// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics.CodeAnalysis;
using Microsoft.PowerToys.Telemetry.Events;

namespace Microsoft.PowerToys.Telemetry
{
    public enum PartA_PrivTags : ulong
    {
        None = 0,
        ProductAndServicePerformance = 1,
        ProductAndServiceUsage = 2,
    }

    // Telemetry is intentionally a no-op: nothing is recorded or sent.
    public class PowerToysTelemetry
    {
        public static PowerToysTelemetry Log { get; } = new PowerToysTelemetry();

        public void WriteEvent<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(T telemetryEvent)
            where T : EventBase, IEvent
        {
        }
    }

    public sealed class ETWTrace : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
