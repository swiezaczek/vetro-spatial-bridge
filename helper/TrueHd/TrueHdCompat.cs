// SPDX-License-Identifier: Apache-2.0
// netcoreapp3.1 compatibility polyfill for BitOperations.RoundUpToPowerOf2 (.NET 6+).

using System.Runtime.CompilerServices;

namespace VetroSpatialEngine.Core.TrueHd;

internal static class TrueHdCompat
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint RoundUpToPowerOf2(uint value)
    {
        if (value <= 1u) return 1u;
        --value;
        value |= value >> 1;
        value |= value >> 2;
        value |= value >> 4;
        value |= value >> 8;
        value |= value >> 16;
        return value + 1u;
    }
}
