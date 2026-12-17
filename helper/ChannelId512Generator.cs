using System;

namespace SpatialBridge
{
    /// <summary>
    /// Zero-LOH streaming 5.1.2 Channel-ID PCM synthesizer (48 kHz, 8 channels, S16LE)
    /// in exact IAMF 5.1.2 substream channel order:
    ///   [0]=FL, [1]=FR, [2]=SL, [3]=SR, [4]=TFL, [5]=TFR, [6]=FC, [7]=LFE.
    /// Matches the live S95H + HW-Q995GH verified tone frequencies &amp; pulse cadence.
    /// </summary>
    internal static class ChannelId512Generator
    {
        public const int SampleRate = 48000;
        public const int Channels = 8;
        public const int Channels714 = 12;
        public const int FrameSamples = 960; // 20 ms
        public const double IntroSeconds = 2.0;

        public sealed record ChannelSlot(
            int SlotIndex,
            int IamfChannelIndex,
            string Code,
            double Freq1Hz,
            double Weight1,
            double Freq2Hz,
            double Weight2,
            int Pulses,
            bool IsHeight);

        public static readonly ChannelSlot[] Slots =
        {
            new ChannelSlot(0, 0, "FL",  440.00, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot(1, 1, "FR",  493.88, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot(2, 6, "FC",  523.25, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot(3, 7, "LFE",  65.41, 0.85,  130.81, 0.25, 3, false),
            new ChannelSlot(4, 2, "SL",  587.33, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot(5, 3, "SR",  659.25, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot(6, 4, "TFL", 880.00, 0.70, 1318.50, 0.40, 4, true),
            new ChannelSlot(7, 5, "TFR", 987.77, 0.70, 1479.98, 0.40, 4, true)
        };

        // IAMF 7.1.4 order: [0]=FL,[1]=FR,[2]=SL,[3]=SR,[4]=BL,[5]=BR,[6]=TFL,[7]=TFR,[8]=TBL,[9]=TBR,[10]=FC,[11]=LFE
        public static readonly ChannelSlot[] Slots714 =
        {
            new ChannelSlot( 0,  0, "FL",   440.00, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot( 1,  1, "FR",   493.88, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot( 2, 10, "FC",   523.25, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot( 3, 11, "LFE",   65.41, 0.85,  130.81, 0.25, 3, false),
            new ChannelSlot( 4,  2, "SL",   587.33, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot( 5,  3, "SR",   659.25, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot( 6,  4, "BL",   698.46, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot( 7,  5, "BR",   783.99, 1.00,    0.00, 0.00, 3, false),
            new ChannelSlot( 8,  6, "TFL",  880.00, 0.70, 1318.50, 0.40, 4, true),
            new ChannelSlot( 9,  7, "TFR",  987.77, 0.70, 1479.98, 0.40, 4, true),
            new ChannelSlot(10,  8, "TBL", 1046.50, 0.70, 1567.98, 0.40, 4, true),
            new ChannelSlot(11,  9, "TBR", 1174.66, 0.70, 1760.00, 0.40, 4, true)
        };

        /// <summary>
        /// Fills one 960-sample (20 ms) 8-channel interleaved S16LE buffer at the given global sample offset.
        /// If <paramref name="loop"/> is true, wraps smoothly every <paramref name="totalDurationSec"/>.
        /// </summary>
        public static void FillFrame(
            Span<short> pcmOut,
            long globalSampleOffset,
            double totalDurationSec = 18.0,
            bool loop = false) =>
            FillFrameCore(pcmOut, Channels, Slots, globalSampleOffset, totalDurationSec, loop);

        /// <summary>
        /// Fills one 960-sample (20 ms) 12-channel interleaved S16LE buffer in IAMF 7.1.4 order.
        /// </summary>
        public static void FillFrame714(
            Span<short> pcmOut,
            long globalSampleOffset,
            double totalDurationSec = 26.0,
            bool loop = false) =>
            FillFrameCore(pcmOut, Channels714, Slots714, globalSampleOffset, totalDurationSec, loop);

        private static void FillFrameCore(
            Span<short> pcmOut,
            int channels,
            ChannelSlot[] slots,
            long globalSampleOffset,
            double totalDurationSec,
            bool loop)
        {
            if (pcmOut.Length < FrameSamples * channels)
                throw new ArgumentException($"PCM output buffer must hold at least 960 * {channels} shorts.", nameof(pcmOut));

            pcmOut.Slice(0, FrameSamples * channels).Clear();

            double effTotal = Math.Max(6.0, totalDurationSec);
            double introSec = Math.Min(IntroSeconds, effTotal * 0.20);
            double slotSec = (effTotal - introSec) / slots.Length;
            long cycleSamples = (long)Math.Round(effTotal * SampleRate);
            long introSamples = (long)Math.Round(introSec * SampleRate);
            long slotSamples = Math.Max(4800, (long)Math.Round(slotSec * SampleRate));

            const double amp = 0.55 * 32767.0;
            const double introAmp = 0.18 * 32767.0;
            int introStart = (int)(0.40 * SampleRate);
            int introLen = Math.Max(960, Math.Min((int)(0.90 * SampleRate), (int)(introSamples - introStart)));
            int introRamp = Math.Min((int)(0.03 * SampleRate), introLen / 4);

            // Precompute slot window geometry once per 960-sample frame (avoids 864k recomputations on cold start)
            double startS = slotSec * 0.075;
            double usableS = slotSec * 0.70;
            long startOff = (long)(startS * SampleRate);
            long endOff = (long)((startS + usableS) * SampleRate);

            for (int f = 0; f < FrameSamples; f++)
            {
                long g = globalSampleOffset + f;
                if (loop && cycleSamples > 0) g %= cycleSamples;
                if (g < 0 || g >= cycleSamples) continue;

                int baseIdx = f * channels;

                if (g < introSamples)
                {
                    long i = g - introStart;
                    if (i >= 0 && i < introLen)
                    {
                        double env = 1.0;
                        if (i < introRamp)
                            env = 0.5 * (1.0 - Math.Cos(Math.PI * i / introRamp));
                        else if (i >= introLen - introRamp)
                            env = 0.5 * (1.0 - Math.Cos(Math.PI * (introLen - 1 - i) / introRamp));
                        double t = (double)i / SampleRate;
                        double v = introAmp * env * (0.6 * Math.Sin(2.0 * Math.PI * 330.0 * t) + 0.4 * Math.Sin(2.0 * Math.PI * 495.0 * t));
                        short sv = ClampShort(v);
                        pcmOut[baseIdx + 0] = sv; // FL
                        pcmOut[baseIdx + 1] = sv; // FR
                    }
                    continue;
                }

                long afterIntro = g - introSamples;
                int slotIdx = (int)(afterIntro / slotSamples);
                if (slotIdx < 0 || slotIdx >= slots.Length) continue;

                long inSlot = afterIntro - (slotIdx * slotSamples);
                if (inSlot < startOff || inSlot >= endOff) continue;

                var slot = slots[slotIdx];
                double periodS = usableS / slot.Pulses;
                double onS = periodS * 0.65;
                int rampN = Math.Min((int)(0.012 * SampleRate), Math.Max(48, (int)(onS * SampleRate) / 4));

                double tSlot = (double)inSlot / SampleRate;
                int p = (int)((tSlot - startS) / periodS);
                if (p < 0 || p >= slot.Pulses) continue;

                long pStart = (long)((startS + p * periodS) * SampleRate);
                long pLen = Math.Max(240, (long)(onS * SampleRate));
                long iPulse = inSlot - pStart;
                if (iPulse < 0 || iPulse >= pLen) continue;

                double envP = 1.0;
                if (iPulse < rampN)
                    envP = 0.5 * (1.0 - Math.Cos(Math.PI * iPulse / rampN));
                else if (iPulse >= pLen - rampN)
                    envP = 0.5 * (1.0 - Math.Cos(Math.PI * (pLen - 1 - iPulse) / rampN));

                double tP = (double)iPulse / SampleRate;
                double sig = slot.Weight1 * Math.Sin(2.0 * Math.PI * slot.Freq1Hz * tP);
                if (slot.Freq2Hz > 0.0)
                    sig += slot.Weight2 * Math.Sin(2.0 * Math.PI * slot.Freq2Hz * tP);

                pcmOut[baseIdx + slot.IamfChannelIndex] = ClampShort(sig * amp * envP);
            }
        }

        private static short ClampShort(double v)
        {
            int iv = (int)Math.Round(v);
            if (iv > short.MaxValue) return short.MaxValue;
            if (iv < short.MinValue) return short.MinValue;
            return (short)iv;
        }
    }
}
