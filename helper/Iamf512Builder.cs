using System;
using System.Collections.Generic;
using System.Text;

namespace SpatialBridge
{
    /// <summary>
    /// IAMF v1.0.0 dual-layout (stereo + 5.1.2) Opus OBU descriptor builder, ISOBMFF iacb payload builder,
    /// temporal unit packer, and binary validator matching the live-verified Samsung S95H Eclipsa Audio format.
    /// </summary>
    internal static class Iamf512Builder
    {
        public const int SampleRate = 48000;
        public const int SamplesPerFrame = 960; // 20 ms
        public const int SubstreamCount = 5;
        public const int CoupledSubstreamCount = 3; // FL+FR, SL+SR, TFL+TFR (or BL+BR); mono: FC, LFE
        public const int Channels714 = 12;
        public const int SubstreamCount714 = 7;
        public const int CoupledSubstreamCount714 = 5; // FL+FR, SL+SR, BL+BR, TFL+TFR, TBL+TBR; mono: FC, LFE

        public const byte ObuCodecConfig = 0;
        public const byte ObuAudioElement = 1;
        public const byte ObuMixPresentation = 2;
        public const byte ObuTemporalDelimiter = 4;
        public const byte ObuAudioFrameBase = 6; // ID0..ID4 -> 0x30..0x50; ID0..ID6 (7.1.4) -> 0x30..0x60
        public const byte ObuSequenceHeader = 31;

        public enum IamfLayoutKind
        {
            Layout512 = 0,
            Layout710 = 1,
            Layout714 = 2
        }

        public const int LoudspeakerLayout512 = 3; // IAMF 1.0: 3 = 5.1.2 (FL,FR,SL,SR,TFL,TFR,FC,LFE)
        public const int LoudspeakerLayout710 = 5; // IAMF 1.0: 5 = 7.1.0 (FL,FR,SL,SR,BL,BR,FC,LFE)
        public const int LoudspeakerLayout714 = 7; // IAMF 1.0: 7 = 7.1.4 (FL,FR,SL,SR,BL,BR,TFL,TFR,TBL,TBR,FC,LFE)
        public const int SoundSystemStereo = 0;    // ITU-R BS.2051-3 Sound System A (Stereo, 0x80)
        public const int SoundSystem512 = 2;       // ITU-R BS.2051-3 Sound System C (5.1.2, 0x88)
        public const int SoundSystem710 = 8;       // ITU-R BS.2051-3 Sound System I (7.1.0, 0xA0)
        public const int SoundSystem714 = 9;       // ITU-R BS.2051-3 Sound System J (7.1.4, 0xA4)

        public static int GetSubstreamCount(IamfLayoutKind layout) =>
            layout == IamfLayoutKind.Layout714 ? SubstreamCount714 : SubstreamCount;

        public static int GetCoupledSubstreamCount(IamfLayoutKind layout) =>
            layout == IamfLayoutKind.Layout714 ? CoupledSubstreamCount714 : CoupledSubstreamCount;

        public static int GetChannelCount(IamfLayoutKind layout) =>
            layout == IamfLayoutKind.Layout714 ? Channels714 : 8;

        public static string LayoutToString(IamfLayoutKind layout) => layout switch
        {
            IamfLayoutKind.Layout714 => "7.1.4",
            IamfLayoutKind.Layout710 => "7.1.0",
            _ => "5.1.2"
        };

        public static byte[] EncodeLeb128(uint value)
        {
            var bytes = new List<byte>(5);
            do
            {
                byte b = (byte)(value & 0x7Fu);
                value >>= 7;
                if (value != 0) b |= 0x80;
                bytes.Add(b);
            } while (value != 0);
            return bytes.ToArray();
        }

        public static bool TryDecodeLeb128(ReadOnlySpan<byte> data, ref int offset, out uint value)
        {
            value = 0;
            int shift = 0;
            for (int i = 0; i < 5; i++)
            {
                if (offset >= data.Length) return false;
                byte b = data[offset++];
                if (i == 4 && (b & 0xF0) != 0) return false;
                value |= (uint)(b & 0x7Fu) << shift;
                if ((b & 0x80) == 0) return true;
                shift += 7;
            }
            return false;
        }

        public static byte[] WrapObu(byte obuType, ReadOnlySpan<byte> payload)
        {
            if (obuType > 31) throw new ArgumentOutOfRangeException(nameof(obuType));
            byte header = (byte)(obuType << 3); // redundant=0, trimming=0, extension=0
            byte[] sizeLeb = EncodeLeb128((uint)payload.Length);
            byte[] obu = new byte[1 + sizeLeb.Length + payload.Length];
            obu[0] = header;
            Buffer.BlockCopy(sizeLeb, 0, obu, 1, sizeLeb.Length);
            payload.CopyTo(obu.AsSpan(1 + sizeLeb.Length));
            return obu;
        }

        private static void WriteU16BE(List<byte> dst, ushort v)
        {
            dst.Add((byte)(v >> 8));
            dst.Add((byte)(v & 0xFF));
        }

        private static void WriteI16BE(List<byte> dst, short v) => WriteU16BE(dst, unchecked((ushort)v));

        private static void WriteU32BE(List<byte> dst, uint v)
        {
            dst.Add((byte)((v >> 24) & 0xFF));
            dst.Add((byte)((v >> 16) & 0xFF));
            dst.Add((byte)((v >> 8) & 0xFF));
            dst.Add((byte)(v & 0xFF));
        }

        private static void WriteCString(List<byte> dst, string s)
        {
            dst.AddRange(Encoding.UTF8.GetBytes(s));
            dst.Add(0);
        }

        /// <summary>
        /// Builds the 4 IAMF v1.0.0 descriptor OBUs matching the Samsung S95H live-verified
        /// dual-layout (stereo + 5.1.2) IAMF_OPUS configuration verbatim.
        /// </summary>
        public static byte[] BuildDualLayout512DescriptorObus(
            ushort preSkipSamples = 312,
            string mixLabel = "Main",
            string elementLabel = "5.1.2_Spatial_Bridge") =>
            BuildDualLayoutDescriptorObus(IamfLayoutKind.Layout512, preSkipSamples, mixLabel, elementLabel);

        /// <summary>
        /// Builds the 4 IAMF v1.0.0 descriptor OBUs for native discrete 7.1.0 (V1: loudspeaker_layout=5,
        /// sound_system=8, dual-layout stereo + 7.1.0, 113 B raw OBUs / 115 B iacb verified in FFmpeg 9.0.1).
        /// </summary>
        public static byte[] BuildDualLayout710DescriptorObus(
            ushort preSkipSamples = 312,
            string mixLabel = "Main",
            string elementLabel = "7.1_Bed") =>
            BuildDualLayoutDescriptorObus(IamfLayoutKind.Layout710, preSkipSamples, mixLabel, elementLabel);

        /// <summary>
        /// Builds the 4 IAMF v1.0.0 descriptor OBUs for native discrete 7.1.4 Opus
        /// (loudspeaker_layout=7, 7 substreams = 5 coupled + 2 mono, sound_systems=[0,2,9],
        /// 119 B raw OBUs / 121 B iacb — byte-for-byte identical to live-verified S95H 03a_V2_iamf_714_opus.mp4).
        /// </summary>
        public static byte[] BuildDualLayout714DescriptorObus(
            ushort preSkipSamples = 312,
            string mixLabel = "Main",
            string elementLabel = "7.1.4") =>
            BuildDualLayoutDescriptorObus(IamfLayoutKind.Layout714, preSkipSamples, mixLabel, elementLabel);

        public static byte[] BuildDualLayoutDescriptorObus(
            IamfLayoutKind layout,
            ushort preSkipSamples = 312,
            string mixLabel = "Main",
            string? elementLabel = null)
        {
            bool is710 = layout == IamfLayoutKind.Layout710;
            bool is714 = layout == IamfLayoutKind.Layout714;
            int lsLayout = is714 ? LoudspeakerLayout714 : (is710 ? LoudspeakerLayout710 : LoudspeakerLayout512);
            byte subCnt = (byte)(is714 ? SubstreamCount714 : SubstreamCount);
            byte cplCnt = (byte)(is714 ? CoupledSubstreamCount714 : CoupledSubstreamCount);
            string effLabel = elementLabel ?? (is714 ? "7.1.4" : (is710 ? "7.1_Bed" : "5.1.2_Spatial_Bridge"));

            var all = new List<byte>(160);

            // 1) OBU_IA_SEQUENCE_HEADER (type 31): "iamf", primary=0 (Simple), additional=0 (Simple)
            all.AddRange(WrapObu(ObuSequenceHeader, new byte[] { 0x69, 0x61, 0x6D, 0x66, 0x00, 0x00 }));

            // 2) OBU_IA_CODEC_CONFIG (type 0): id=0, "Opus", 960 samples/frame, roll=-4
            var cc = new List<byte>(24);
            cc.AddRange(EncodeLeb128(0)); // codec_config_id = 0
            cc.AddRange(new byte[] { (byte)'O', (byte)'p', (byte)'u', (byte)'s' });
            cc.AddRange(EncodeLeb128(SamplesPerFrame));
            WriteI16BE(cc, -4); // audio_roll_distance
            // Opus DecoderConfig (IAMF 3.11.2.1): version=1, output_channel_count=2, pre_skip, sr=48000, gain=0, map=0
            cc.Add(1);
            cc.Add(2);
            WriteU16BE(cc, preSkipSamples);
            WriteU32BE(cc, SampleRate);
            WriteI16BE(cc, 0);
            cc.Add(0);
            all.AddRange(WrapObu(ObuCodecConfig, cc.ToArray()));

            // 3) OBU_IA_AUDIO_ELEMENT (type 1): id=1, CHANNEL_BASED
            //    5.1.2 (layout=3): 5 substreams (3 coupled + 2 mono): FL+FR, SL+SR, TFL+TFR, FC, LFE
            //    7.1.0 (layout=5): 5 substreams (3 coupled + 2 mono): FL+FR, SL+SR, BL+BR,   FC, LFE
            //    7.1.4 (layout=7): 7 substreams (5 coupled + 2 mono): FL+FR, SL+SR, BL+BR, TFL+TFR, TBL+TBR, FC, LFE
            var ae = new List<byte>(36);
            ae.AddRange(EncodeLeb128(1)); // audio_element_id = 1
            ae.Add(0x00);                 // audio_element_type = 0 (CHANNEL_BASED)
            ae.AddRange(EncodeLeb128(0)); // codec_config_id = 0
            ae.AddRange(EncodeLeb128(subCnt));
            for (uint sid = 0; sid < subCnt; sid++)
                ae.AddRange(EncodeLeb128(sid));
            // num_parameters = 1 (Demixing param, type=1, id=0, rate=48000, mode=0, dur=960, csd=960, dmixp=0, default_w=0)
            ae.AddRange(EncodeLeb128(1));
            ae.AddRange(EncodeLeb128(1)); // param_definition_type = 1 (DEMIXING)
            ae.AddRange(EncodeLeb128(0)); // parameter_id = 0
            ae.AddRange(EncodeLeb128(SampleRate));
            ae.Add(0x00);                 // param_definition_mode = 0
            ae.AddRange(EncodeLeb128(SamplesPerFrame)); // duration = 960
            ae.AddRange(EncodeLeb128(SamplesPerFrame)); // constant_subblock_duration = 960
            ae.Add(0x00);                 // dmixp_mode(3b)=0 | reserved(5b)=0
            ae.Add(0x00);                 // default_w(4b)=0 | reserved(4b)=0
            // scalable_channel_layout_config: num_layers=1 (bits 7..5)
            ae.Add(1 << 5);
            // layer 0: loudspeaker_layout (3=5.1.2, 5=7.1.0, 7=7.1.4, bits 7..4), output_gain=0, recon_gain=0
            ae.Add((byte)(lsLayout << 4));
            ae.Add(subCnt);
            ae.Add(cplCnt);
            all.AddRange(WrapObu(ObuAudioElement, ae.ToArray()));

            // 4) OBU_IA_MIX_PRESENTATION (type 2):
            //    5.1.2: 2 layouts [0=Stereo(0x80), 2=5.1.2(0x88)]
            //    7.1.0: 2 layouts [0=Stereo(0x80), 8=7.1.0(0xA0)]
            //    7.1.4: 3 layouts [0=Stereo(0x80), 2=5.1.2(0x88), 9=7.1.4(0xA4)] (verbatim S95H 03a match!)
            var mp = new List<byte>(104);
            mp.AddRange(EncodeLeb128(2)); // mix_presentation_id = 2
            mp.AddRange(EncodeLeb128(1)); // count_label = 1
            WriteCString(mp, "en-us");
            WriteCString(mp, mixLabel);
            mp.AddRange(EncodeLeb128(1)); // num_sub_mixes = 1
            mp.AddRange(EncodeLeb128(1)); // num_audio_elements = 1
            mp.AddRange(EncodeLeb128(1)); // audio_element_id = 1
            WriteCString(mp, effLabel);
            // rendering_config: headphones_rendering_mode=0, reserved=0, ext_size=0
            mp.Add(0x00);
            mp.AddRange(EncodeLeb128(0));
            // element_mix_gain (param_id=101, rate=48000, mode=1, default_mix_gain=0)
            mp.AddRange(EncodeLeb128(101));
            mp.AddRange(EncodeLeb128(SampleRate));
            mp.Add(0x80);
            WriteI16BE(mp, 0);
            // output_mix_gain (param_id=100, rate=48000, mode=1, default_mix_gain=0)
            mp.AddRange(EncodeLeb128(100));
            mp.AddRange(EncodeLeb128(SampleRate));
            mp.Add(0x80);
            WriteI16BE(mp, 0);

            if (is714)
            {
                // Exact 3-layout Mix Presentation matching live-verified S95H 03a_V2_iamf_714_opus.mp4:
                // [0] Stereo (0x80), [1] 5.1.2 (0x88), [2] 7.1.4 (0xA4)
                mp.AddRange(EncodeLeb128(3));
                int[] ss714 = { SoundSystemStereo, SoundSystem512, SoundSystem714 };
                for (int i = 0; i < ss714.Length; i++)
                {
                    mp.Add((byte)((2 << 6) | (ss714[i] << 2)));
                    mp.Add(0x00); // info_type = 0
                    WriteI16BE(mp, 0); // integrated_loudness = 0 (matches 03a verbatim)
                    WriteI16BE(mp, 0); // digital_peak = 0 (matches 03a verbatim)
                }
            }
            else
            {
                int soundSys = is710 ? SoundSystem710 : SoundSystem512;
                // Dual loudspeaker layouts: [0] Stereo (0x80), [1] 5.1.2 (0x88) or 7.1.0 (0xA0)
                mp.AddRange(EncodeLeb128(2));
                // Layout 0: Stereo (layout_type=2, sound_system=0)
                mp.Add((byte)((2 << 6) | (SoundSystemStereo << 2)));
                mp.Add(0x00); // info_type = 0
                WriteI16BE(mp, -23 * 256); // integrated_loudness = -23 LKFS
                WriteI16BE(mp, -1 * 256);  // digital_peak = -1 dBFS
                // Layout 1: 5.1.2 (sound_system=2 -> 0x88) or 7.1.0 (sound_system=8 -> 0xA0)
                mp.Add((byte)((2 << 6) | (soundSys << 2)));
                mp.Add(0x00); // info_type = 0
                WriteI16BE(mp, -23 * 256);
                WriteI16BE(mp, -1 * 256);
            }
            all.AddRange(WrapObu(ObuMixPresentation, mp.ToArray()));

            return all.ToArray();
        }

        /// <summary>
        /// Builds the payload of the ISOBMFF 'iacb' box:
        /// configurationVersion(1B=1) + config_obus_size(LEB128) + config_obus.
        /// </summary>
        public static byte[] BuildIacbPayload(
            ushort preSkipSamples = 312,
            string mixLabel = "Main",
            string elementLabel = "5.1.2_Spatial_Bridge") =>
            BuildIacbPayload(IamfLayoutKind.Layout512, preSkipSamples, mixLabel, elementLabel);

        public static byte[] BuildIacbPayload710(
            ushort preSkipSamples = 312,
            string mixLabel = "Main",
            string elementLabel = "7.1_Bed") =>
            BuildIacbPayload(IamfLayoutKind.Layout710, preSkipSamples, mixLabel, elementLabel);

        public static byte[] BuildIacbPayload714(
            ushort preSkipSamples = 312,
            string mixLabel = "Main",
            string elementLabel = "7.1.4") =>
            BuildIacbPayload(IamfLayoutKind.Layout714, preSkipSamples, mixLabel, elementLabel);

        public static byte[] BuildIacbPayload(
            IamfLayoutKind layout,
            ushort preSkipSamples = 312,
            string mixLabel = "Main",
            string? elementLabel = null)
        {
            byte[] obus = BuildDualLayoutDescriptorObus(layout, preSkipSamples, mixLabel, elementLabel);
            byte[] sizeLeb = EncodeLeb128((uint)obus.Length);
            byte[] payload = new byte[1 + sizeLeb.Length + obus.Length];
            payload[0] = 1; // configurationVersion = 1
            Buffer.BlockCopy(sizeLeb, 0, payload, 1, sizeLeb.Length);
            Buffer.BlockCopy(obus, 0, payload, 1 + sizeLeb.Length, obus.Length);
            return payload;
        }

        /// <summary>
        /// Packs 5 (5.1.2 / 7.1.0) or 7 (7.1.4) standard RFC 6716 Opus substream packets into a single
        /// IAMF-in-ISOBMFF sample (Temporal Unit without OBU_IA_TEMPORAL_DELIMITER: ID0..ID(N-1) back-to-back).
        /// </summary>
        public static byte[] PackTemporalUnitForIsobmff(byte[][] substreamPackets)
        {
            if (substreamPackets == null || (substreamPackets.Length != SubstreamCount && substreamPackets.Length != SubstreamCount714))
                throw new ArgumentException($"Expected {SubstreamCount} or {SubstreamCount714} substream packets.", nameof(substreamPackets));

            int count = substreamPackets.Length;
            int totalSize = 0;
            byte[][] sizeLebs = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                if (substreamPackets[i] == null || substreamPackets[i].Length == 0)
                    throw new ArgumentException($"Substream packet {i} is empty.");
                sizeLebs[i] = EncodeLeb128((uint)substreamPackets[i].Length);
                totalSize += 1 + sizeLebs[i].Length + substreamPackets[i].Length;
            }

            byte[] sample = new byte[totalSize];
            int pos = 0;
            for (int i = 0; i < count; i++)
            {
                sample[pos++] = (byte)((ObuAudioFrameBase + i) << 3); // 0x30..0x50 (5) or 0x30..0x60 (7)
                Buffer.BlockCopy(sizeLebs[i], 0, sample, pos, sizeLebs[i].Length);
                pos += sizeLebs[i].Length;
                Buffer.BlockCopy(substreamPackets[i], 0, sample, pos, substreamPackets[i].Length);
                pos += substreamPackets[i].Length;
            }
            return sample;
        }

        /// <summary>
        /// Packs 5 (5.1.2 / 7.1.0) or 7 (7.1.4) standard RFC 6716 Opus substream packets into a standalone
        /// IAMF Elementary Stream Temporal Unit: optional raw Descriptor OBUs prefix (without the 2-byte
        /// ISOBMFF iacb header) + optional OBU_IA_TEMPORAL_DELIMITER (0x20 0x00) + OBU_IA_AUDIO_FRAME_ID0..N-1.
        /// Required by Samsung S95H omx_audiodec / sdp_alsa IAMF DSP, which does not ingest out-of-band
        /// ISOBMFF codec_data (iacb) and expects raw Descriptor OBUs in-band on the first feed.
        /// </summary>
        public static byte[] PackTemporalUnitForElementaryStream(
            byte[][] substreamPackets,
            byte[]? descriptorObusPrefix = null,
            bool includeTemporalDelimiter = true)
        {
            if (substreamPackets == null || (substreamPackets.Length != SubstreamCount && substreamPackets.Length != SubstreamCount714))
                throw new ArgumentException($"Expected {SubstreamCount} or {SubstreamCount714} substream packets.", nameof(substreamPackets));

            int count = substreamPackets.Length;
            int descLen = descriptorObusPrefix != null ? descriptorObusPrefix.Length : 0;
            int tdLen = includeTemporalDelimiter ? 2 : 0;
            int totalSize = descLen + tdLen;
            byte[][] sizeLebs = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                if (substreamPackets[i] == null || substreamPackets[i].Length == 0)
                    throw new ArgumentException($"Substream packet {i} is empty.");
                sizeLebs[i] = EncodeLeb128((uint)substreamPackets[i].Length);
                totalSize += 1 + sizeLebs[i].Length + substreamPackets[i].Length;
            }

            byte[] sample = new byte[totalSize];
            int pos = 0;
            if (descLen > 0)
            {
                Buffer.BlockCopy(descriptorObusPrefix!, 0, sample, pos, descLen);
                pos += descLen;
            }
            if (includeTemporalDelimiter)
            {
                sample[pos++] = (byte)(ObuTemporalDelimiter << 3); // 0x20
                sample[pos++] = 0x00;                              // size = 0
            }
            for (int i = 0; i < count; i++)
            {
                sample[pos++] = (byte)((ObuAudioFrameBase + i) << 3); // 0x30..0x50 (5) or 0x30..0x60 (7)
                Buffer.BlockCopy(sizeLebs[i], 0, sample, pos, sizeLebs[i].Length);
                pos += sizeLebs[i].Length;
                Buffer.BlockCopy(substreamPackets[i], 0, sample, pos, substreamPackets[i].Length);
                pos += substreamPackets[i].Length;
            }
            return sample;
        }

        public sealed record IacbValidationResult(
            bool Ok,
            string? Error,
            int ConfigurationVersion,
            string? IaCode,
            string? CodecId,
            int SamplesPerFrame,
            int SampleRateHz,
            int PreSkipSamples,
            int LoudspeakerLayout,
            int Substreams,
            int CoupledSubstreams,
            int[] MixSoundSystems);

        public static IacbValidationResult ValidateIacbPayload(ReadOnlySpan<byte> iacbPayload)
        {
            if (iacbPayload.Length < 10)
                return new IacbValidationResult(false, "iacb-too-short", 0, null, null, 0, 0, 0, -1, 0, 0, Array.Empty<int>());

            int cfgVer = iacbPayload[0];
            int off = 1;
            if (!TryDecodeLeb128(iacbPayload, ref off, out uint cfgSize) || off + cfgSize > (uint)iacbPayload.Length)
                return new IacbValidationResult(false, "bad-iacb-size", cfgVer, null, null, 0, 0, 0, -1, 0, 0, Array.Empty<int>());

            ReadOnlySpan<byte> obus = iacbPayload.Slice(off, (int)cfgSize);
            int pos = 0;
            string? iaCode = null;
            string? codecId = null;
            int samplesPerFrame = 0, sampleRate = 0, preSkip = 0;
            int lsLayout = -1, subCnt = 0, cplCnt = 0;
            var soundSystems = new List<int>();

            while (pos < obus.Length)
            {
                byte hdr = obus[pos++];
                byte obuType = (byte)((hdr >> 3) & 0x1F);
                if (!TryDecodeLeb128(obus, ref pos, out uint sz) || pos + sz > (uint)obus.Length)
                    return new IacbValidationResult(false, $"truncated-obu-{obuType}", cfgVer, iaCode, codecId, samplesPerFrame, sampleRate, preSkip, lsLayout, subCnt, cplCnt, soundSystems.ToArray());
                ReadOnlySpan<byte> p = obus.Slice(pos, (int)sz);
                pos += (int)sz;

                switch (obuType)
                {
                    case ObuSequenceHeader:
                        if (p.Length != 6) return new IacbValidationResult(false, "bad-seq-hdr", cfgVer, iaCode, codecId, samplesPerFrame, sampleRate, preSkip, lsLayout, subCnt, cplCnt, soundSystems.ToArray());
                        iaCode = Encoding.ASCII.GetString(p.Slice(0, 4));
                        break;

                    case ObuCodecConfig:
                    {
                        int k = 0;
                        if (!TryDecodeLeb128(p, ref k, out _) || k + 4 > p.Length)
                            return new IacbValidationResult(false, "bad-codec-config", cfgVer, iaCode, codecId, samplesPerFrame, sampleRate, preSkip, lsLayout, subCnt, cplCnt, soundSystems.ToArray());
                        codecId = Encoding.ASCII.GetString(p.Slice(k, 4));
                        k += 4;
                        if (!TryDecodeLeb128(p, ref k, out uint spf) || k + 2 > p.Length)
                            return new IacbValidationResult(false, "bad-codec-spf", cfgVer, iaCode, codecId, samplesPerFrame, sampleRate, preSkip, lsLayout, subCnt, cplCnt, soundSystems.ToArray());
                        samplesPerFrame = (int)spf;
                        k += 2; // roll distance
                        if (codecId == "Opus" && k + 11 <= p.Length)
                        {
                            preSkip = (p[k + 2] << 8) | p[k + 3];
                            sampleRate = (p[k + 4] << 24) | (p[k + 5] << 16) | (p[k + 6] << 8) | p[k + 7];
                        }
                        break;
                    }

                    case ObuAudioElement:
                    {
                        int k = 0;
                        if (!TryDecodeLeb128(p, ref k, out _) || k >= p.Length) break;
                        k++; // ae_type
                        if (!TryDecodeLeb128(p, ref k, out _)) break;
                        if (!TryDecodeLeb128(p, ref k, out uint nSub)) break;
                        for (uint i = 0; i < nSub; i++) TryDecodeLeb128(p, ref k, out _);
                        if (!TryDecodeLeb128(p, ref k, out uint nPar)) break;
                        for (uint i = 0; i < nPar; i++)
                        {
                            TryDecodeLeb128(p, ref k, out uint ptype);
                            TryDecodeLeb128(p, ref k, out _); // param_id
                            TryDecodeLeb128(p, ref k, out _); // param_rate
                            byte pdm = (byte)((p[k++] >> 7) & 1);
                            if (pdm == 0)
                            {
                                TryDecodeLeb128(p, ref k, out _);
                                TryDecodeLeb128(p, ref k, out uint csd);
                                if (csd == 0)
                                {
                                    TryDecodeLeb128(p, ref k, out uint nsb);
                                    for (uint j = 0; j < nsb; j++) TryDecodeLeb128(p, ref k, out _);
                                }
                            }
                            if (ptype == 1) k += 2;
                            else if (ptype != 2) { TryDecodeLeb128(p, ref k, out uint esz); k += (int)esz; }
                        }
                        if (k + 4 <= p.Length)
                        {
                            k++; // num_layers
                            lsLayout = (p[k] >> 4) & 0x0F;
                            subCnt = p[k + 1];
                            cplCnt = p[k + 2];
                        }
                        break;
                    }

                    case ObuMixPresentation:
                    {
                        int k = 0;
                        TryDecodeLeb128(p, ref k, out _); // mp_id
                        TryDecodeLeb128(p, ref k, out uint cntLbl);
                        for (uint i = 0; i < cntLbl * 2; i++)
                        {
                            while (k < p.Length && p[k] != 0) k++;
                            k++;
                        }
                        TryDecodeLeb128(p, ref k, out _); // num_submixes
                        TryDecodeLeb128(p, ref k, out uint nElem);
                        for (uint i = 0; i < nElem; i++)
                        {
                            TryDecodeLeb128(p, ref k, out _); // ae_id
                            for (uint j = 0; j < cntLbl; j++) { while (k < p.Length && p[k] != 0) k++; k++; }
                            k++; // rendering_config flags
                            TryDecodeLeb128(p, ref k, out uint extSz);
                            k += (int)extSz;
                            SkipMixGain(p, ref k);
                        }
                        SkipMixGain(p, ref k); // output_mix_gain
                        if (TryDecodeLeb128(p, ref k, out uint nLayouts))
                        {
                            for (uint i = 0; i < nLayouts && k + 6 <= p.Length; i++)
                            {
                                byte lb = p[k++];
                                int ss = (lb >> 2) & 0x0F;
                                byte infoType = p[k++];
                                k += 4; // integrated_loudness + digital_peak
                                if ((infoType & 1) != 0) k += 2;
                                if ((infoType & 2) != 0 && k < p.Length)
                                {
                                    int nAnch = p[k++];
                                    k += nAnch * 3;
                                }
                                soundSystems.Add(ss);
                            }
                        }
                        break;
                    }
                }
            }

            bool layoutMatch512 = lsLayout == LoudspeakerLayout512
                && subCnt == SubstreamCount
                && cplCnt == CoupledSubstreamCount
                && soundSystems.Count == 2
                && soundSystems[0] == SoundSystemStereo
                && soundSystems[1] == SoundSystem512;
            bool layoutMatch710 = lsLayout == LoudspeakerLayout710
                && subCnt == SubstreamCount
                && cplCnt == CoupledSubstreamCount
                && soundSystems.Count == 2
                && soundSystems[0] == SoundSystemStereo
                && soundSystems[1] == SoundSystem710;
            bool layoutMatch714 = lsLayout == LoudspeakerLayout714
                && subCnt == SubstreamCount714
                && cplCnt == CoupledSubstreamCount714
                && ((soundSystems.Count == 3
                     && soundSystems[0] == SoundSystemStereo
                     && soundSystems[1] == SoundSystem512
                     && soundSystems[2] == SoundSystem714)
                    || (soundSystems.Count == 2
                        && soundSystems[0] == SoundSystemStereo
                        && soundSystems[1] == SoundSystem714));

            bool ok = cfgVer == 1
                && iaCode == "iamf"
                && codecId == "Opus"
                && samplesPerFrame == SamplesPerFrame
                && sampleRate == SampleRate
                && (layoutMatch512 || layoutMatch710 || layoutMatch714);

            return new IacbValidationResult(
                ok,
                ok ? null : "iacb-contract-mismatch",
                cfgVer, iaCode, codecId, samplesPerFrame, sampleRate, preSkip, lsLayout, subCnt, cplCnt, soundSystems.ToArray());
        }

        private static void SkipMixGain(ReadOnlySpan<byte> p, ref int k)
        {
            TryDecodeLeb128(p, ref k, out _); // param_id
            TryDecodeLeb128(p, ref k, out _); // param_rate
            if (k >= p.Length) return;
            byte pdm = (byte)((p[k++] >> 7) & 1);
            if (pdm == 0)
            {
                TryDecodeLeb128(p, ref k, out _);
                TryDecodeLeb128(p, ref k, out uint csd);
                if (csd == 0)
                {
                    TryDecodeLeb128(p, ref k, out uint nsb);
                    for (uint j = 0; j < nsb; j++) TryDecodeLeb128(p, ref k, out _);
                }
            }
            k += 2; // default_mix_gain
        }
    }
}
