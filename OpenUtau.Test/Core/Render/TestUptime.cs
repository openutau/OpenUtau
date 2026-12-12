using System;

namespace OpenUtau.Core.Render {
    /// <summary>
    /// Clock offsets for the repaint pumps, to park them in the region of system
    /// uptime where the 32-bit <see cref="Environment.TickCount"/> those pumps
    /// used to read is negative — past 2^31 ms, i.e. ~24.9 days of uptime.
    /// The pumps add the offset to their own clock rather than swapping clocks,
    /// so a timestamp taken on one timebase can never gate a wait measured on
    /// another. See https://github.com/openutau/OpenUtau/issues/2605.
    /// </summary>
    internal static class TestUptime {
        /// <summary>Where a signed 32-bit millisecond counter turns negative.</summary>
        public const long BoundaryMs = 1L << 31;

        /// <summary>Offset putting the clock just past the boundary: a 32-bit counter reads negative.</summary>
        public static long PastBoundary() => BoundaryMs + 1 - Environment.TickCount64;

        /// <summary>Offset putting the clock a minute before the boundary, so a later offset can cross it.</summary>
        public static long JustBeforeBoundary() => BoundaryMs - 60_000 - Environment.TickCount64;

        /// <summary>True if the clock at this offset reads negative as a signed 32-bit counter.</summary>
        public static bool NegativeAsInt32(long offset) =>
            unchecked((int)(Environment.TickCount64 + offset)) < 0;
    }
}
