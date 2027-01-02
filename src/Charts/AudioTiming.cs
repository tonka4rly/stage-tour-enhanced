using System;

namespace StageTourEnhanced.Charts
{
    public static class AudioTiming
    {
        /// How many audio frames to skip so that the notes come offsetMs later in the music (negative: add
        /// silence first). An offset as long as the audio itself can't be right, so it's ignored.
        public static long SkipFrames(double offsetMs, long frames, int rate)
        {
            double skip = Math.Round(offsetMs * rate / 1000.0);
            return Math.Abs(skip) < frames ? (long)skip : 0; // false for NaN too
        }
    }
}
