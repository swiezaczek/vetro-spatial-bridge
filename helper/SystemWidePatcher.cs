using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SpatialBridge
{
    public sealed class SpatialPatchSite
    {
        public string Label { get; set; } = "";
        public string TargetLib { get; set; } = "";
        public uint FileOffset { get; set; }
        public byte[] Expected { get; set; } = Array.Empty<byte>();
        public byte[] Replacement { get; set; } = Array.Empty<byte>();
    }

    public sealed class SpatialCaveLayout
    {
        public string Arch { get; set; } = SystemWidePatcher.ARCH_PHASE2C;
        public uint CaveFileOffset { get; set; }
        public uint CodeStartRel { get; set; }
        public uint HdrOffset { get; set; }
        public uint StringsOffset { get; set; }
        public uint HookOffset { get; set; }
        public uint DestroyOffset { get; set; }
        public uint ProbeOffset { get; set; }
        public uint SrcProbeOffset { get; set; }
        public int TotalBytes { get; set; }
        public byte[] CaveBytes { get; set; } = Array.Empty<byte>();
    }

    public sealed class SpatialFirmwarePlan
    {
        public bool Ok { get; set; }
        public bool OtaBlocked { get; set; }
        public string Arch { get; set; } = SystemWidePatcher.ARCH_PHASE2C;
        public string Error { get; set; } = "";
        public string FirmwareId { get; set; } = "";
        public string DiscoveryMode { get; set; } = "";
        public string MmfPath { get; set; } = SystemWidePatcher.LIB_MMF;
        public string FfPath { get; set; } = SystemWidePatcher.LIB_FF;
        public string MmfSha256 { get; set; } = "";
        public string FfSha256 { get; set; } = "";
        public uint CaveFileOffset { get; set; }
        public uint CaveMaxBytes { get; set; }
        public uint FunEd500FileOffset { get; set; }
        public uint GetResourceFileOffset { get; set; }
        public uint HookSiteFileOffset { get; set; }
        public uint HookContFileOffset { get; set; }
        public uint FallbackContFileOffset { get; set; }
        public List<SpatialPatchSite> FfPatches { get; set; } = new List<SpatialPatchSite>();
        public List<SpatialPatchSite> MmfPatches { get; set; } = new List<SpatialPatchSite>();
    }

    public sealed class SystemWidePatchResult
    {
        public bool Ok { get; set; }
        public bool OtaBlocked { get; set; }
        public int MusePid { get; set; }
        public string FirmwareId { get; set; } = "";
        public string DiscoveryMode { get; set; } = "";
        public string PatchProfile { get; set; } = "full";
        public int AppliedPatches { get; set; }
        public int ExpectedPatches { get; set; }
        public int CaveBytes { get; set; }
        public string Message { get; set; } = "";
    }

    public sealed class SystemWideVerifyResult
    {
        public bool Ok { get; set; }
        public bool IsStock { get; set; }
        public bool IsPatched { get; set; }
        public bool OtaSupported { get; set; }
        public int MusePid { get; set; }
        public string FirmwareId { get; set; } = "";
        public string MmfSha256 { get; set; } = "";
        public string FfSha256 { get; set; } = "";
        public string Message { get; set; } = "";
    }

    /// <summary>
    /// Phase 2b S95H System-Wide Eclipsa Audio in-RAM COW patcher for muse-server.
    /// Routes TrueHD / DTS / DTS-HD MA / DTS:X decoded by ffdec_truehd/ffdec_dca through:
    ///   audioconvert -> capsfilter(S16LE) -> audioresample -> capsfilter(48k)
    ///   -> identity(SpatialPadProbe + /dev/shm .NET Opus/IAMF sidecar)
    ///   -> omx_audiodec(audio/x-iamf) -> mmaudiosink -> avocd (Eclipsa Audio / 8ch MCH PCM).
    /// Zero ALSA writes, zero mmpcmsink patches, zero persistent flash writes, fail-closed OTA guard.
    /// </summary>
    public static unsafe class SystemWidePatcher
    {
        public const string ARCH_PHASE2C = "phase2c";
        public const string ARCH_PHASE2B = "phase2b";

        public const string LIB_MMF = "/usr/lib/libmmfplayer.so.0.0.0";
        public const string LIB_FF  = "/usr/lib/gstreamer-1.0/libgstffmpeg.so";

        // Verified Samsung S95H (T-RSMFDEUC-0090, Tizen 9.0 armv7l) disk SHA-256 baselines
        public const string S95H_MMF_SHA256 = "02f64960975fdfbe3ebeba09d9459beb99a25b2184dc8ea704bdd39bf3836636";
        public const string S95H_FF_SHA256  = "d67503aa84e3779f2ba8fde67a8c3139af1b5ddb7836b6c4e4b1521cd86a0c99";

        // Verified S95H r-xp single-page zero cave: 0x13924c..0x139da8 (2908 B, page 0x139000..0x139fff)
        public const uint CAVE_DEFAULT_OFFSET = 0x139260u;
        public const int  HDR_SIZE            = 0x100; // 256 B
        public const int  STRINGS_SIZE        = 0x120; // 288 B

        // HDR field offsets (relative to cave base)
        public const int HDR_ENABLED          = 0x00;
        public const int HDR_INTERCEPT_ALL_SW = 0x04;
        public const int HDR_RETIRED          = 0x08;
        public const int HDR_IACB_LEN         = 0x0C;
        public const int HDR_FN_GET_FACTORY   = 0x10;
        public const int HDR_FN_GET_STATIC_PAD= 0x14;
        public const int HDR_FN_PAD_ADD_PROBE = 0x18;
        public const int HDR_FN_PAD_PUSH      = 0x1C;
        public const int HDR_FN_EV_NEW_CAPS   = 0x20;
        public const int HDR_FN_EV_PARSE_CAPS = 0x24;
        public const int HDR_FN_CAPS_NEW_SIMP = 0x28;
        public const int HDR_FN_CAPS_FROM_STR = 0x2C;
        public const int HDR_FN_CAPS_GET_STR  = 0x30;
        public const int HDR_FN_STRUCT_GET_INT= 0x34;
        public const int HDR_FN_BUF_NEW_ALLOC = 0x38;
        public const int HDR_FN_BUF_FILL      = 0x3C;
        public const int HDR_FN_BUF_MAP       = 0x40;
        public const int HDR_FN_BUF_UNMAP     = 0x44;
        public const int HDR_FN_BUF_GET_TYPE  = 0x48;
        public const int HDR_FN_MINI_UNREF    = 0x4C;
        public const int HDR_FN_OBJ_UNREF     = 0x50;
        public const int HDR_FN_Q_SET_CAPS    = 0x54;
        public const int HDR_FN_Q_SET_ACCEPT  = 0x58;
        public const int HDR_FN_G_MALLOC0     = 0x5C;
        public const int HDR_FN_G_FREE        = 0x60;
        public const int HDR_FN_PAD_PUSH_EV   = 0x64;
        public const int HDR_FN_OPEN          = 0x68;
        public const int HDR_FN_CLOSE         = 0x6C;
        public const int HDR_FN_MMAP          = 0x70;
        public const int HDR_FN_MUNMAP        = 0x74;
        public const int HDR_FN_SYSCALL       = 0x78;
        public const int HDR_FN_MEMCPY        = 0x7C;
        public const int HDR_FN_STRCMP        = 0x80;
        public const int HDR_FN_STRSTR        = 0x84;
        public const int HDR_FN_FUN_ED500     = 0x88;
        public const int HDR_TARGET_CONT_VA   = 0x8C;
        public const int HDR_PROBE_FN_VA      = 0x90;
        public const int HDR_DESTROY_FN_VA    = 0x94;
        public const int HDR_IACB_BYTES       = 0x98; // up to 136 B -> 0x120 (actual dual-layout iacb is 128 B)
        public const int HDR_IACB_MAX         = 136;
        public const int HDR_FN_GET_RESOURCE  = 0x120; // __mmplayer_get_resource(player, element, caps)
        public const int HDR_FALLBACK_CONT_VA = 0x124; // Phase 2c fallback resume VA (0x0c5e54 | 1) — reclaimed from removed SpatialOmxSrcProbe!
        public const int HDR_SRC_PROBE_FN_VA  = 0x128; // SpatialSrcProbe QUERY_UPSTREAM on identity:src
        public const int HDR_FN_STRUCT_GET_NAME = 0x12C; // gst_structure_get_name(GstStructure*)

        // Tightly-packed NUL-terminated string table (relative to cave base = 0x130..)
        public const int STR_IDENTITY         = 0x130; // "identity\0" (9 B -> 0x139)
        public const int STR_TAP_NAME         = 0x139; // "spatial-bridge-tap\0" (19 B -> 0x14C)
        public const int STR_OMX_DEC          = 0x14C; // "omx_audiodec\0" (13 B -> 0x159)
        public const int STR_OMX_NAME         = 0x159; // "spatial-iamf-dec\0" (17 B -> 0x16A)
        public const int STR_SINK             = 0x16A; // "sink\0" (5 B -> 0x16F)
        public const int STR_SRC              = 0x16F; // "src\0" (4 B -> 0x173)
        public const int STR_SHM_PATH         = 0x173; // "/dev/shm/vetro_spatial_shm\0" (27 B -> 0x18E)
        public const int STR_IAMF_MIME        = 0x18E; // "audio/x-iamf\0" (13 B -> 0x19B)
        public const int STR_RATE             = 0x19B; // "rate\0" (5 B -> 0x1A0)
        public const int STR_CHANNELS         = 0x1A0; // "channels\0" (9 B -> 0x1A9)
        public const int STR_CODEC_DATA       = 0x1A9; // "codec_data\0" (11 B -> 0x1B4)
        public const int STR_FFDEC_TRUEHD     = 0x1B4; // "ffdec_truehd\0" (13 B -> 0x1C1)
        public const int STR_FFDEC_DCA        = 0x1C1; // "ffdec_dca\0" (10 B -> 0x1CB)
        public const int STR_IAMF_CODEC_ID    = 0x1CB; // "iamf-codec-id\0" (14 B -> 0x1D9)
        public const int STR_OPUS             = 0x1D9; // "opus\0" (5 B -> 0x1DE)
        public const int STR_TRUEHD_MIME      = 0x1DE; // "audio/x-true-hd\0" (16 B -> 0x1EE)
        public const int STR_DTS_MIME         = 0x1EE; // "audio/x-dts\0" (12 B -> 0x1FA)
        public const int CODE_START_REL_2C    = 0x1FC; // 4-byte aligned (Phase 2c does not need STR_RAW_CAPS!)
        public const int STR_RAW_CAPS         = 0x1FA; // Phase 2b only: "audio/x-raw, ..." (100 B -> 0x25E)
        public const int CODE_START_REL_2B    = 0x260; // 4-byte aligned (Phase 2b fallback)
        public const int CODE_START_REL       = CODE_START_REL_2C;

        // Verified GStreamer 1.22 ARM32 constants (binary-confirmed on S95H libgstreamer-1.0.so.0.2208.0)
        private const uint GST_PROBE_MASK       = 0x350u; // BUFFER(0x10) | EVENT_DS(0x40) | EVENT_FLUSH(0x100) | QUERY_DS(0x200)
        private const uint GST_SRC_PROBE_MASK   = 0x400u; // QUERY_UPSTREAM(0x400) on identity:src for gst_pad_link -> omx_audiodec!
        private const uint GST_QUERY_ACCEPT_CAPS= 0xA003u;
        private const uint GST_QUERY_CAPS       = 0xAA03u;
        private const uint GST_EVENT_FLUSH_START= 0x0A03u;
        private const uint GST_EVENT_FLUSH_STOP = 0x1407u;
        private const uint GST_EVENT_CAPS       = 0x320Eu;
        private const uint GST_EVENT_EOS        = 0x6E0Eu;

        private const int O_RDONLY  = 0;
        private const int O_RDWR    = 2;
        private const int O_CLOEXEC = 0x80000;

        [DllImport("libc", SetLastError = true)]
        private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int close(int fd);

        [DllImport("libc", SetLastError = true)]
        private static extern IntPtr pread64(int fd, byte* buf, IntPtr count, long offset);

        [DllImport("libc", SetLastError = true)]
        private static extern IntPtr pwrite64(int fd, byte* buf, IntPtr count, long offset);

        // =========================================================================
        //  Minimal ELF32 ARM32 Inspector
        // =========================================================================
        private sealed class ElfLoadSeg
        {
            public uint Flags, Offset, VAddr, FileSz, MemSz;
            public bool IsExec => (Flags & 1u) != 0;
        }

        internal readonly struct ProcMapEntry
        {
            public readonly uint Start;
            public readonly uint End;
            public readonly uint FileOff;
            public readonly string Path;
            public uint BaseVa => Start - FileOff;

            public ProcMapEntry(uint start, uint end, uint fileOff, string path)
            {
                Start = start;
                End = end;
                FileOff = fileOff;
                Path = path;
            }
        }

        private sealed class Elf32Mini
        {
            public byte[] Data = Array.Empty<byte>();
            public List<ElfLoadSeg> Loads = new List<ElfLoadSeg>();
            public uint RxpStart, RxpEnd, RxpVAddr, RxpOffset, RxpFileSz, CaveStart, CaveEnd;
            public Dictionary<string, (uint Value, byte Type)> DynSyms = new Dictionary<string, (uint, byte)>(StringComparer.Ordinal);
            public Dictionary<string, uint> PltByName = new Dictionary<string, uint>(StringComparer.Ordinal);

            public static Elf32Mini? TryParse(byte[] data, out string err)
            {
                err = "";
                if (data == null || data.Length < 52 || data[0] != 0x7F || data[1] != (byte)'E' || data[2] != (byte)'L' || data[3] != (byte)'F')
                { err = "not-elf"; return null; }
                if (data[4] != 1 || data[5] != 1) { err = "not-elf32le"; return null; }
                ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18, 2));
                if (machine != 40) { err = $"not-arm(e_machine={machine})"; return null; }

                uint phoff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28, 4));
                ushort phentsize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(42, 2));
                ushort phnum = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(44, 2));
                uint shoff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(32, 4));
                ushort shentsize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(46, 2));
                ushort shnum = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(48, 2));
                ushort shstrndx = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(50, 2));

                var elf = new Elf32Mini { Data = data };
                for (int i = 0; i < phnum; i++)
                {
                    int o = (int)phoff + i * phentsize;
                    if (o + 32 > data.Length) break;
                    uint ptype = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
                    if (ptype != 1u) continue; // PT_LOAD
                    elf.Loads.Add(new ElfLoadSeg
                    {
                        Offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 4, 4)),
                        VAddr  = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 8, 4)),
                        FileSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 16, 4)),
                        MemSz  = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 20, 4)),
                        Flags  = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 24, 4))
                    });
                }

                var rxp = elf.Loads.FirstOrDefault(s => s.IsExec);
                var rw  = elf.Loads.FirstOrDefault(s => !s.IsExec);
                if (rxp == null) { err = "no-rxp-segment"; return null; }
                elf.RxpStart = rxp.Offset;
                elf.RxpEnd = rxp.Offset + rxp.FileSz;
                elf.RxpVAddr = rxp.VAddr;
                elf.RxpOffset = rxp.Offset;
                elf.RxpFileSz = rxp.FileSz;

                // Find zero-padded single-page cave right after r-xp PT_LOAD
                uint pageEnd = (elf.RxpEnd + 0xFFFu) & ~0xFFFu;
                uint limit = rw != null ? Math.Min(pageEnd, rw.Offset) : Math.Min(pageEnd, (uint)data.Length);
                uint z = elf.RxpEnd;
                while (z < limit && data[z] == 0) z++;
                elf.CaveStart = (elf.RxpEnd + 15u) & ~15u;
                elf.CaveEnd = z;

                // Parse section headers for .dynsym / .dynstr / .rel.plt / .plt
                if (shoff > 0 && shnum > 0 && shstrndx < shnum)
                {
                    int strSecOff = (int)shoff + shstrndx * shentsize;
                    uint shstrFileOff = strSecOff + 20 <= data.Length ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(strSecOff + 16, 4)) : 0;
                    uint dynsymOff = 0, dynsymSize = 0, dynsymEnt = 16;
                    uint dynstrOff = 0, dynstrSize = 0;
                    uint relpltOff = 0, relpltSize = 0, relpltEnt = 8;
                    uint pltAddr = 0, pltOff = 0, pltSize = 0;

                    for (int i = 0; i < shnum; i++)
                    {
                        int o = (int)shoff + i * shentsize;
                        if (o + 40 > data.Length) break;
                        uint nameIdx = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
                        string sname = ReadCString(data, (int)(shstrFileOff + nameIdx));
                        uint sAddr = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 12, 4));
                        uint sOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 16, 4));
                        uint sSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 20, 4));
                        uint sEnt = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 36, 4));
                        if (sname == ".dynsym") { dynsymOff = sOff; dynsymSize = sSize; if (sEnt > 0) dynsymEnt = sEnt; }
                        else if (sname == ".dynstr") { dynstrOff = sOff; dynstrSize = sSize; }
                        else if (sname == ".rel.plt") { relpltOff = sOff; relpltSize = sSize; if (sEnt > 0) relpltEnt = sEnt; }
                        else if (sname == ".plt") { pltAddr = sAddr; pltOff = sOff; pltSize = sSize; }
                    }

                    if (dynsymOff > 0 && dynstrOff > 0 && dynsymSize > 0)
                    {
                        int count = (int)(dynsymSize / dynsymEnt);
                        for (int i = 0; i < count; i++)
                        {
                            int o = (int)dynsymOff + i * (int)dynsymEnt;
                            if (o + 16 > data.Length) break;
                            uint stName = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
                            uint stVal = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 4, 4));
                            byte stInfo = data[o + 12];
                            byte stType = (byte)(stInfo & 0x0F);
                            ushort stShndx = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(o + 14, 2));
                            if (stShndx == 0 || stVal == 0 || stName >= dynstrSize) continue;
                            string name = ReadCString(data, (int)(dynstrOff + stName));
                            if (!string.IsNullOrEmpty(name) && !elf.DynSyms.ContainsKey(name))
                                elf.DynSyms[name] = (stVal, stType);
                        }

                        // Exact ARM .plt decoder: handles variable-size entries caused by 4-byte Thumb-to-ARM
                        // veneers (0x4778 = bx pc) by decoding each ARM PLT stub's target GOT address and
                        // matching it directly against .rel.plt r_offset!
                        if (relpltOff > 0 && pltAddr > 0 && pltOff > 0 && pltSize > 20)
                        {
                            var gotToSym = new Dictionary<uint, string>();
                            int rcount = (int)(relpltSize / relpltEnt);
                            for (int i = 0; i < rcount; i++)
                            {
                                int o = (int)relpltOff + i * (int)relpltEnt;
                                if (o + 8 > data.Length) break;
                                uint rOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
                                uint rInfo = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 4, 4));
                                int symIdx = (int)(rInfo >> 8);
                                int so = (int)dynsymOff + symIdx * (int)dynsymEnt;
                                if (so + 16 > data.Length) continue;
                                uint stName = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(so, 4));
                                if (stName >= dynstrSize) continue;
                                string name = ReadCString(data, (int)(dynstrOff + stName));
                                if (!string.IsNullOrEmpty(name) && !gotToSym.ContainsKey(rOffset))
                                    gotToSym[rOffset] = name;
                            }

                            static uint ArmRotImm(uint insn)
                            {
                                uint imm8 = insn & 0xFFu;
                                int rot = (int)(((insn >> 8) & 0xFu) * 2u);
                                return rot == 0 ? imm8 : ((imm8 >> rot) | (imm8 << (32 - rot)));
                            }

                            uint pltEnd = Math.Min(pltOff + pltSize, (uint)data.Length);
                            uint pos = pltOff + 20u;
                            while (pos + 12u <= pltEnd)
                            {
                                // Skip 4-byte Thumb-to-ARM veneer (bx pc = 0x4778, followed by nop/b.)
                                ushort hw0 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)pos, 2));
                                if (hw0 == 0x4778u)
                                {
                                    pos += 4u;
                                    continue;
                                }
                                uint a0 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)pos, 4));
                                uint a1 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)pos + 4, 4));
                                uint a2 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)pos + 8, 4));
                                if ((a0 & 0xFFFFF000u) == 0xE28FC000u &&
                                    (a1 & 0xFFFFF000u) == 0xE28CC000u &&
                                    (a2 & 0xFFFFF000u) == 0xE5BCF000u)
                                {
                                    uint armVa = pltAddr + (pos - pltOff);
                                    uint gotVa = unchecked((armVa + 8u) + ArmRotImm(a0) + ArmRotImm(a1) + (a2 & 0xFFFu));
                                    if (gotToSym.TryGetValue(gotVa, out string? symName) && !elf.PltByName.ContainsKey(symName))
                                        elf.PltByName[symName] = armVa;
                                    pos += 12u;
                                }
                                else
                                {
                                    pos += 4u;
                                }
                            }
                        }
                    }
                }
                return elf;
            }

            private static string ReadCString(byte[] data, int off)
            {
                if (off < 0 || off >= data.Length) return "";
                int end = off;
                while (end < data.Length && data[end] != 0) end++;
                return Encoding.ASCII.GetString(data, off, end - off);
            }
        }

        // =========================================================================
        //  Fail-Closed S95H Discovery (Phase 2c Arch C2 Default + Phase 2b Fallback)
        // =========================================================================
        public static string NormalizeArch(string? arch)
        {
            string a = (arch ?? ARCH_PHASE2C).Trim().ToLowerInvariant();
            return a == ARCH_PHASE2B ? ARCH_PHASE2B : ARCH_PHASE2C;
        }

        public static string ResolveArchForProfile(string? profile)
        {
            string p = NormalizePatchProfile(profile);
            return p == ARCH_PHASE2C ? ARCH_PHASE2C : ARCH_PHASE2B;
        }

        public static SpatialFirmwarePlan DiscoverFromBuffers(
            byte[] mmfBytes,
            byte[]? ffBytes,
            string mmfPath = LIB_MMF,
            string ffPath = LIB_FF,
            string arch = ARCH_PHASE2C)
        {
            string normArch = NormalizeArch(arch);
            bool is2c = normArch == ARCH_PHASE2C;

            var plan = new SpatialFirmwarePlan { Arch = normArch, MmfPath = mmfPath, FfPath = ffPath };
            plan.MmfSha256 = Sha256Hex(mmfBytes);
            plan.FfSha256 = (ffBytes != null && ffBytes.Length > 0) ? Sha256Hex(ffBytes) : "";

            var mmfElf = Elf32Mini.TryParse(mmfBytes, out string mmfErr);
            if (mmfElf == null) { plan.OtaBlocked = true; plan.Error = $"mmf-elf:{mmfErr}"; return plan; }
            if (mmfElf.RxpVAddr != 0 || mmfElf.RxpOffset != 0)
            { plan.OtaBlocked = true; plan.Error = $"mmf-prelinked-unsupported(vaddr=0x{mmfElf.RxpVAddr:x})"; return plan; }

            if (ffBytes == null || ffBytes.Length == 0) { plan.OtaBlocked = true; plan.Error = "ff-elf:missing"; return plan; }
            var ffElf = Elf32Mini.TryParse(ffBytes, out string ffErr);
            if (ffElf == null) { plan.OtaBlocked = true; plan.Error = $"ff-elf:{ffErr}"; return plan; }
            if (ffElf.RxpVAddr != 0 || ffElf.RxpOffset != 0)
            { plan.OtaBlocked = true; plan.Error = $"ff-prelinked-unsupported(vaddr=0x{ffElf.RxpVAddr:x})"; return plan; }

            bool isVerifiedS95H = string.Equals(plan.MmfSha256, S95H_MMF_SHA256, StringComparison.OrdinalIgnoreCase)
                && string.Equals(plan.FfSha256, S95H_FF_SHA256, StringComparison.OrdinalIgnoreCase);

            plan.FirmwareId = isVerifiedS95H ? "s95h-tizen9-0090" : $"semantic-{plan.MmfSha256.Substring(0, 8)}";
            plan.DiscoveryMode = isVerifiedS95H ? "verified-baseline" : "semantic-dynamic";

            // 1. Discover libgstffmpeg.so 3 demuxer/codec-unlock patches (required for BOTH Phase 2c & Phase 2b so matroskademux/ffmpeg exposes TrueHD & DTS!)
            if (!DiscoverFfmpegPatches(ffElf, plan.FfPatches, out string ffReason))
            { plan.OtaBlocked = true; plan.Error = $"ff:{ffReason}"; return plan; }

            // 2. Discover r-xp zero-cave in libmmfplayer.so.0.0.0 (>= 2048 B within single 4 KiB page)
            uint caveStart = isVerifiedS95H ? CAVE_DEFAULT_OFFSET : mmfElf.CaveStart;
            if (caveStart < mmfElf.RxpEnd || mmfElf.CaveEnd <= caveStart || (mmfElf.CaveEnd - caveStart) < 2048u)
            { plan.OtaBlocked = true; plan.Error = $"mmf:insufficient-rxp-cave({mmfElf.CaveEnd - caveStart}B)"; return plan; }
            for (uint z = caveStart; z < caveStart + 2048u; z++)
            {
                if (mmfBytes[z] != 0) { plan.OtaBlocked = true; plan.Error = $"mmf:cave-not-zero@0x{z:x}"; return plan; }
            }
            plan.CaveFileOffset = caveStart;
            plan.CaveMaxBytes = mmfElf.CaveEnd - caveStart;

            // 3. Discover libmmfplayer.so.0.0.0 patches:
            //    Phase 2c (Arch C2): 3 MMF patches (truehd_pad, autoplug_es_expose, hook_spatial@0x0c5e50) + 3 FFmpeg demuxer patches (6 total)
            //    Phase 2b (fallback): 7 MMF patches + 3 FFmpeg patches (10 total)
            bool mmfOk = is2c
                ? DiscoverMmfPatchesPhase2c(mmfElf, plan, out string mmfReason)
                : DiscoverMmfPatches(mmfElf, plan, out mmfReason);
            if (!mmfOk)
            { plan.OtaBlocked = true; plan.Error = $"mmf:{mmfReason}"; return plan; }

            plan.Ok = true;
            return plan;
        }

        private static bool DiscoverFfmpegPatches(Elf32Mini elf, List<SpatialPatchSite> outList, out string err)
        {
            err = "";
            byte[] thAnchor = Compat.FromHexString("45F23001C0F201018A42");
            var hits = FindAll(elf.Data, thAnchor, (int)elf.RxpStart, (int)elf.RxpEnd, 2);
            if (hits.Count != 1) { err = $"ff-truehd-anchor={hits.Count}"; return false; }

            uint thBranchOff = (uint)(hits[0] + thAnchor.Length);
            if (!Thumb2Emitter.TryDecodeBccW(elf.Data, thBranchOff, thBranchOff, out uint thCond, out uint dtsVa) || thCond != 1u)
            { err = "ff-truehd-not-bnew"; return false; }

            byte[] dts1Anchor = Compat.FromHexString("45F20401C0F201018A42");
            if (!SliceEq(elf.Data, (int)dtsVa, dts1Anchor)) { err = "ff-dts1-mismatch"; return false; }
            uint dts1BranchOff = dtsVa + (uint)dts1Anchor.Length;
            if (!Thumb2Emitter.TryDecodeBcc16(elf.Data, dts1BranchOff, dts1BranchOff, out uint c1, out uint d1Tgt) || c1 != 0u)
            { err = "ff-dts1-not-beq"; return false; }

            byte[] dts2Anchor = Compat.FromHexString("45F20701C0F201018A42");
            uint dts2Off = dts1BranchOff + 2u;
            if (!SliceEq(elf.Data, (int)dts2Off, dts2Anchor)) { err = "ff-dts2-mismatch"; return false; }
            uint dts2BranchOff = dts2Off + (uint)dts2Anchor.Length;
            if (!Thumb2Emitter.TryDecodeBcc16(elf.Data, dts2BranchOff, dts2BranchOff, out uint c2, out uint d2Tgt) || c2 != 1u)
            { err = "ff-dts2-not-bne"; return false; }
            if (d1Tgt != dts2BranchOff + 2u) { err = "ff-dts1-target"; return false; }

            outList.Add(new SpatialPatchSite { Label = "ff_truehd", TargetLib = LIB_FF, FileOffset = thBranchOff, Expected = CopySlice(elf.Data, (int)thBranchOff, 4), Replacement = Thumb2Emitter.EncodeBW(thBranchOff, dtsVa) });
            outList.Add(new SpatialPatchSite { Label = "ff_dts_1",  TargetLib = LIB_FF, FileOffset = dts1BranchOff, Expected = CopySlice(elf.Data, (int)dts1BranchOff, 2), Replacement = new byte[] { 0x00, 0xBF } });
            outList.Add(new SpatialPatchSite { Label = "ff_dts_2",  TargetLib = LIB_FF, FileOffset = dts2BranchOff, Expected = CopySlice(elf.Data, (int)dts2BranchOff, 2), Replacement = Thumb2Emitter.EncodeB16(dts2BranchOff, d2Tgt) });
            return true;
        }

        /// <summary>
        /// Phase 2c (Arch C2) discovery: 3 MMF patches (paired with 3 libgstffmpeg.so demuxer patches = 6 total):
        ///   1. mmf_truehd_pad (2 B @ 0x0d0924): allow exposed audio/x-true-hd pad in __mmplayer_gst_decode_pad_added
        ///   2. mmf_autoplug_es_expose (84 B @ 0x0b858c): return GST_AUTOPLUG_SELECT_EXPOSE (1) for audio/x-true-hd &amp; audio/x-dts
        ///   3. mmf_hook_spatial (4 B @ 0x0c5e50): bypass FUN_00073e60 (audioconvert/audioresample) and route raw ES to sidecar!
        /// </summary>
        private static bool DiscoverMmfPatchesPhase2c(Elf32Mini elf, SpatialFirmwarePlan plan, out string err)
        {
            err = "";
            byte[] d = elf.Data;

            if (!elf.PltByName.TryGetValue("strstr", out uint pltStrstr))
            { err = "missing-plt-strstr"; return false; }

            // 1. mmf_truehd_pad: __mmplayer_gst_decode_pad_added "x-true-hd" reject check (cmp r0,#0; bne +0x102 -> nop)
            byte[] thdPadPat = Compat.FromHexString("00287FD14846");
            var thdHits = FindAll(d, thdPadPat, (int)elf.RxpStart, (int)elf.RxpEnd, 2);
            if (thdHits.Count != 1) { err = $"truehd-pad-hits={thdHits.Count}"; return false; }
            uint thdBneOff = (uint)(thdHits[0] + 2);
            plan.MmfPatches.Add(new SpatialPatchSite
            {
                Label = "mmf_truehd_pad", TargetLib = LIB_MMF, FileOffset = thdBneOff,
                Expected = CopySlice(d, (int)thdBneOff, 2),
                Replacement = new byte[] { 0x00, 0xBF }
            });

            // 2. mmf_autoplug_es_expose @ 0x0b858c (84 B): expose raw audio/x-true-hd & audio/x-dts (r7=1 -> 0x0b85e0)
            byte[] apHead = Compat.FromHexString("42F6D453E718E35623B9");
            var apHits = FindAll(d, apHead, (int)elf.RxpStart, (int)elf.RxpEnd, 2);
            if (apHits.Count != 1) { err = $"autoplug-hits={apHits.Count}"; return false; }
            uint apOff = (uint)apHits[0];
            if (!Thumb2Emitter.TryDecodeB16(d, apOff + 10u, apOff + 10u, out uint apAllowVa))
            { err = "autoplug-allow-b16"; return false; }
            if (!Thumb2Emitter.TryDecodeBLX(d, apOff + 0x18u, apOff + 0x18u, out uint stockStrstrPlt) || stockStrstrPlt != pltStrstr)
            { err = $"autoplug-strstr-plt-mismatch(got=0x{pltStrstr:x},stock=0x{stockStrstrPlt:x})"; return false; }
            uint apExposeVa = apOff + 84u;
            byte[] apRepl = BuildAutoplugEsExposePatch(apOff, apExposeVa, apAllowVa, pltStrstr);
            plan.MmfPatches.Add(new SpatialPatchSite
            {
                Label = "mmf_autoplug_es_expose", TargetLib = LIB_MMF, FileOffset = apOff,
                Expected = CopySlice(d, (int)apOff, 84),
                Replacement = apRepl
            });

            // 3. mmf_hook_spatial @ 0x0c5e50 (VA 0x0d5e50 in Ghidra): bypasses FUN_00073e60!
            //    Anchor: movw r3, #0x4724; ldr r3, [r4, r3]; cmp r3, #0; beq.w <FUN_00073e60>
            byte[] hook2cAnchor = Compat.FromHexString("44F22473E358002B00F08084");
            var hook2cHits = FindAll(d, hook2cAnchor, (int)elf.RxpStart, (int)elf.RxpEnd, 2);
            if (hook2cHits.Count != 1) { err = $"spatial-hook2c-hits={hook2cHits.Count}"; return false; }
            uint hookSiteOff = (uint)hook2cHits[0];

            byte[] contPat = Compat.FromHexString("099B0C2229462046");
            var contHits = FindAll(d, contPat, (int)hookSiteOff + 0x80, (int)hookSiteOff + 0x180, 2);
            if (contHits.Count != 1) { err = $"spatial-cont2c-hits={contHits.Count}"; return false; }
            uint hookContOff = (uint)contHits[0];

            uint blEd500Off = hookContOff + 16u;
            if (!Thumb2Emitter.TryDecodeBL(d, blEd500Off, blEd500Off, out uint funEd500Off))
            { err = "fun-ed500-bl-decode"; return false; }

            byte[] getResAnchor = Compat.FromHexString("696E3A462046");
            var getResHits = FindAll(d, getResAnchor, (int)hookContOff + 0x40, (int)hookContOff + 0xD0, 2);
            if (getResHits.Count != 1) { err = $"get-resource-anchor={getResHits.Count}"; return false; }
            uint blGetResOff = (uint)(getResHits[0] + getResAnchor.Length);
            if (!Thumb2Emitter.TryDecodeBL(d, blGetResOff, blGetResOff, out uint getResOff))
            { err = "get-resource-bl-decode"; return false; }
            if (!SliceEq(d, (int)getResOff, Compat.FromHexString("2DE9F04F")))
            { err = $"get-resource-prologue-mismatch@0x{getResOff:x}"; return false; }

            plan.HookSiteFileOffset = hookSiteOff;
            plan.FallbackContFileOffset = hookSiteOff + 4u;
            plan.HookContFileOffset = hookContOff;
            plan.FunEd500FileOffset = funEd500Off;
            plan.GetResourceFileOffset = getResOff;

            uint hookCodeVa = plan.CaveFileOffset + CODE_START_REL_2C;
            plan.MmfPatches.Add(new SpatialPatchSite
            {
                Label = "mmf_hook_spatial", TargetLib = LIB_MMF, FileOffset = hookSiteOff,
                Expected = CopySlice(d, (int)hookSiteOff, 4),
                Replacement = Thumb2Emitter.EncodeBW(hookSiteOff, hookCodeVa)
            });

            return true;
        }

        /// <summary>
        /// Builds the 84-byte Phase 2c (Arch C2) mmf_autoplug_es_expose replacement:
        ///   if (caps_str && (strstr(caps_str, "audio/x-true-hd") || strstr(caps_str, "audio/x-dts")))
        ///       { r7 = 1; goto apExposeVa; } // GST_AUTOPLUG_SELECT_EXPOSE (skip ffdec/omx; feed raw ES!)
        ///   goto apAllowVa;                  // leave video, AC-3, E-AC-3 Atmos, AAC, IAMF 100% stock!
        /// </summary>
        private static byte[] BuildAutoplugEsExposePatch(uint apVa, uint apExposeVa, uint apAllowVa, uint pltStrstr)
        {
            uint strThdVa = (apVa + 44u + 3u) & ~3u; // 4-byte aligned @ +44 (16 B: "audio/x-true-hd\0")
            uint strDtsVa = strThdVa + 16u;          // 4-byte aligned @ +60 (12 B: "audio/x-dts\0")
            var e = new Thumb2Emitter(apVa);
            e.CmpImm(Thumb2Emitter.R6, 0);
            e.Bcc16(Thumb2Emitter.COND_EQ, "allow");
            e.Mov(Thumb2Emitter.R0, Thumb2Emitter.R6);
            e.AdrW(Thumb2Emitter.R1, strThdVa);
            e.EmitBytes(Thumb2Emitter.EncodeBLX(e.CurrentVa, pltStrstr));
            e.CmpImm(Thumb2Emitter.R0, 0);
            e.Bcc16(Thumb2Emitter.COND_NE, "expose");
            e.Mov(Thumb2Emitter.R0, Thumb2Emitter.R6);
            e.AdrW(Thumb2Emitter.R1, strDtsVa);
            e.EmitBytes(Thumb2Emitter.EncodeBLX(e.CurrentVa, pltStrstr));
            e.CmpImm(Thumb2Emitter.R0, 0);
            e.Bcc16(Thumb2Emitter.COND_EQ, "allow");
            e.Label("expose");
            e.MovS(Thumb2Emitter.R7, 1); // GST_AUTOPLUG_SELECT_EXPOSE = 1
            e.BW(apExposeVa);
            e.Label("allow");
            e.BW(apAllowVa);
            byte[] code = e.FinalizeCode();
            if (code.Length > (int)(strThdVa - apVa))
                throw new InvalidOperationException($"autoplug_es_expose code overflow: {code.Length} > {strThdVa - apVa}");
            byte[] block = new byte[84];
            Array.Copy(code, 0, block, 0, code.Length);
            Encoding.ASCII.GetBytes("audio/x-true-hd\0").CopyTo(block, (int)(strThdVa - apVa));
            Encoding.ASCII.GetBytes("audio/x-dts\0").CopyTo(block, (int)(strDtsVa - apVa));
            return block;
        }

        private static bool DiscoverMmfPatches(Elf32Mini elf, SpatialFirmwarePlan plan, out string err)
        {
            err = "";
            byte[] d = elf.Data;

            if (!elf.PltByName.TryGetValue("strstr", out uint pltStrstr))
            { err = "missing-plt-strstr"; return false; }

            // 1. mmf_check_caps: anchor movw ip, #0x9dbd (accept) & adjacent reject block before 0x9dc3
            byte[] acceptAnchor = Compat.FromHexString("49F6BD5C"); // movw ip, #0x9dbd
            var accHits = FindAll(d, acceptAnchor, (int)elf.RxpStart, (int)elf.RxpEnd, 2);
            if (accHits.Count != 1) { err = $"check-caps-accept={accHits.Count}"; return false; }
            uint acceptVa = (uint)(accHits[0] - 2); // ldr r3, [pc, #imm] right before movw ip, #0x9dbd
            // Reject block starts with ldr r3, [pc, #imm]; movs r1, #3 (0321) within +0x40..+0x90 after acceptVa
            uint rejectVa = 0;
            for (uint off = acceptVa + 0x40u; off < acceptVa + 0xB0u; off += 2)
            {
                ushort h0 = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan((int)off, 2));
                ushort h1 = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan((int)off + 2, 2));
                if ((h0 & 0xFF00) == 0x4B00 && h1 == 0x2103) { rejectVa = off; break; }
            }
            if (rejectVa == 0) { err = "check-caps-reject-not-found"; return false; }
            plan.MmfPatches.Add(new SpatialPatchSite
            {
                Label = "mmf_check_caps", TargetLib = LIB_MMF, FileOffset = rejectVa,
                Expected = CopySlice(d, (int)rejectVa, 2),
                Replacement = Thumb2Emitter.EncodeB16(rejectVa, acceptVa)
            });

            // 2. mmf_truehd_pad: "x-true-hd" check followed by cmp r0,#0 (0028); bne <err> (7fd1)
            byte[] thdPadPat = Compat.FromHexString("00287FD14846"); // cmp r0,#0; bne +0x102; mov r0, sb
            var thdHits = FindAll(d, thdPadPat, (int)elf.RxpStart, (int)elf.RxpEnd, 2);
            if (thdHits.Count != 1) { err = $"truehd-pad-hits={thdHits.Count}"; return false; }
            uint thdBneOff = (uint)(thdHits[0] + 2);
            plan.MmfPatches.Add(new SpatialPatchSite
            {
                Label = "mmf_truehd_pad", TargetLib = LIB_MMF, FileOffset = thdBneOff,
                Expected = CopySlice(d, (int)thdBneOff, 2),
                Replacement = new byte[] { 0x00, 0xBF }
            });

            // 3. mmf_no_2ch_1, mmf_no_2ch_2, mmf_resamp_univ inside FUN_00073e60 (SW audio setup)
            byte[] bicsPat = Compat.FromHexString("33F0020302D1");
            var bicsHits = FindAll(d, bicsPat, (int)elf.RxpStart, (int)elf.RxpEnd, 2);
            if (bicsHits.Count != 1) { err = $"no2ch1-hits={bicsHits.Count}"; return false; }
            uint no2ch1Off = (uint)(bicsHits[0] + bicsPat.Length + 4);
            if (!Thumb2Emitter.TryDecodeBcc16(d, no2ch1Off, no2ch1Off, out uint gtCond, out _) || gtCond != 12u)
            { err = "no2ch1-not-bgt"; return false; }

            byte[] no2ch2Pre = Compat.FromHexString("46F67C23E35C002B");
            var no2ch2Hits = FindAll(d, no2ch2Pre, (int)no2ch1Off, (int)no2ch1Off + 24, 2);
            if (no2ch2Hits.Count != 1) { err = $"no2ch2-hits={no2ch2Hits.Count}"; return false; }
            uint no2ch2Off = (uint)(no2ch2Hits[0] + no2ch2Pre.Length);
            if (!Thumb2Emitter.TryDecodeBccW(d, no2ch2Off, no2ch2Off, out uint neCond, out uint s16BlockVa) || neCond != 1u)
            { err = "no2ch2-not-bnew"; return false; }

            byte[] rate96Pat = Compat.FromHexString("4FF4EE42C0F20102");
            var rate96Hits = FindAll(d, rate96Pat, (int)no2ch2Off, (int)no2ch2Off + 0xA0, 2);
            if (rate96Hits.Count != 1) { err = $"resamp-96k-hits={rate96Hits.Count}"; return false; }
            uint resampOff = (uint)rate96Hits[0];

            byte[] rate48Pat = Compat.FromHexString("4BF68032");
            var rate48Hits = FindAll(d, rate48Pat, (int)resampOff + 8, (int)resampOff + 64, 2);
            if (rate48Hits.Count != 1) { err = $"resamp-48k-hits={rate48Hits.Count}"; return false; }
            uint target48Off = (uint)rate48Hits[0];
            if (target48Off >= 2 && (BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan((int)target48Off - 2, 2)) & 0xFF00) == 0x4F00)
                target48Off -= 2u;
            byte[] b48 = Thumb2Emitter.EncodeB16(resampOff, target48Off);
            byte[] resampRepl = { b48[0], b48[1], 0x00, 0xBF };

            plan.MmfPatches.Add(new SpatialPatchSite { Label = "mmf_no_2ch_1", TargetLib = LIB_MMF, FileOffset = no2ch1Off, Expected = CopySlice(d, (int)no2ch1Off, 2), Replacement = new byte[] { 0x00, 0xBF } });
            plan.MmfPatches.Add(new SpatialPatchSite { Label = "mmf_no_2ch_2", TargetLib = LIB_MMF, FileOffset = no2ch2Off, Expected = CopySlice(d, (int)no2ch2Off, 4), Replacement = Thumb2Emitter.EncodeBW(no2ch2Off, s16BlockVa) });
            plan.MmfPatches.Add(new SpatialPatchSite { Label = "mmf_resamp_univ", TargetLib = LIB_MMF, FileOffset = resampOff, Expected = CopySlice(d, (int)resampOff, 4), Replacement = resampRepl });

            // 4. mmf_autoplug_truehd_noini (skip HW omx_audiodec ONLY for audio/x-true-hd, leaving video/AC-3/E-AC-3/AAC/IAMF 100% stock!)
            byte[] apHead = Compat.FromHexString("42F6D453E718E35623B9");
            var apHits = FindAll(d, apHead, (int)elf.RxpStart, (int)elf.RxpEnd, 2);
            if (apHits.Count != 1) { err = $"autoplug-hits={apHits.Count}"; return false; }
            uint apOff = (uint)apHits[0];
            if (!Thumb2Emitter.TryDecodeB16(d, apOff + 10u, apOff + 10u, out uint apAllowVa))
            { err = "autoplug-allow-b16"; return false; }
            // Double-lock strstr@plt: decode stock `blx strstr@plt` at apOff + 0x18 (0x0b85a4) and require exact match with .plt GOT decode!
            if (!Thumb2Emitter.TryDecodeBLX(d, apOff + 0x18u, apOff + 0x18u, out uint stockStrstrPlt) || stockStrstrPlt != pltStrstr)
            { err = $"autoplug-strstr-plt-mismatch(got=0x{pltStrstr:x},stock=0x{stockStrstrPlt:x})"; return false; }
            uint apSkipVa = apOff + 84u;
            byte[] apRepl = BuildAutoplugTruehdOnlyPatch(apOff, apSkipVa, apAllowVa, pltStrstr);
            plan.MmfPatches.Add(new SpatialPatchSite
            {
                Label = "mmf_autoplug_truehd_noini", TargetLib = LIB_MMF, FileOffset = apOff,
                Expected = CopySlice(d, (int)apOff, 84),
                Replacement = apRepl
            });

            // 5. mmf_hook_spatial inside FUN_000d55e4: add.w r8, r4, #0x1880; movw r1, #0x6188 ... cont @ 099b 0c22 2946 2046 ... bl FUN_000ed500
            byte[] hookPre = Compat.FromHexString("04F5C45846F28811");
            var hookHits = FindAll(d, hookPre, (int)elf.RxpStart, (int)elf.RxpEnd, 2);
            if (hookHits.Count != 1) { err = $"spatial-hook-hits={hookHits.Count}"; return false; }
            uint hookSiteOff = (uint)hookHits[0];

            byte[] contPat = Compat.FromHexString("099B0C2229462046");
            var contHits = FindAll(d, contPat, (int)hookSiteOff + 8, (int)hookSiteOff + 0x70, 2);
            if (contHits.Count != 1) { err = $"spatial-cont-hits={contHits.Count}"; return false; }
            uint hookContOff = (uint)contHits[0];

            // Decode bl FUN_000ed500 right after contPat (+16 bytes: 099b 0c22 2946 2046 0193 4346 cdf80080 -> bl @ +16)
            uint blEd500Off = hookContOff + 16u;
            if (!Thumb2Emitter.TryDecodeBL(d, blEd500Off, blEd500Off, out uint funEd500Off))
            { err = "fun-ed500-bl-decode"; return false; }

            // Decode bl __mmplayer_get_resource (0x08956c on S95H-0090) after hookContOff:
            // anchor `69 6e 3a 46 20 46` (`ldr r1,[r5,#0x64]; mov r2,r7; mov r0,r4`) followed by `bl __mmplayer_get_resource`
            byte[] getResAnchor = Compat.FromHexString("696E3A462046");
            var getResHits = FindAll(d, getResAnchor, (int)hookContOff + 0x40, (int)hookContOff + 0xD0, 2);
            if (getResHits.Count != 1) { err = $"get-resource-anchor={getResHits.Count}"; return false; }
            uint blGetResOff = (uint)(getResHits[0] + getResAnchor.Length);
            if (!Thumb2Emitter.TryDecodeBL(d, blGetResOff, blGetResOff, out uint getResOff))
            { err = "get-resource-bl-decode"; return false; }
            if (!SliceEq(d, (int)getResOff, Compat.FromHexString("2DE9F04F")))
            { err = $"get-resource-prologue-mismatch@0x{getResOff:x}"; return false; }

            plan.HookSiteFileOffset = hookSiteOff;
            plan.HookContFileOffset = hookContOff;
            plan.FunEd500FileOffset = funEd500Off;
            plan.GetResourceFileOffset = getResOff;

            uint hookCodeVa = plan.CaveFileOffset + CODE_START_REL_2B;
            plan.MmfPatches.Add(new SpatialPatchSite
            {
                Label = "mmf_hook_spatial", TargetLib = LIB_MMF, FileOffset = hookSiteOff,
                Expected = CopySlice(d, (int)hookSiteOff, 4),
                Replacement = Thumb2Emitter.EncodeBW(hookSiteOff, hookCodeVa)
            });

            return true;
        }

        /// <summary>
        /// Builds the 84-byte mmf_autoplug_truehd_noini replacement:
        ///   if (factory && factory[0..4]=="omx_a" && caps_str && strstr(caps_str, "true-hd"))
        ///       { r7 = 2; goto apSkipVa; } // skip HW omx_audiodec so decodebin picks ffdec_truehd
        ///   goto apAllowVa;               // leave video (omx_videodec), AC-3, E-AC-3 Atmos, AAC, IAMF 100% stock!
        /// </summary>
        private static byte[] BuildAutoplugTruehdOnlyPatch(uint apVa, uint apSkipVa, uint apAllowVa, uint pltStrstr)
        {
            var e = new Thumb2Emitter(apVa);
            // Input registers at apVa: r5 = factory_name (char*), r6 = caps_str (char*)
            // Guard r5 != NULL and match "omx_a" (skips omx_videodec/video pads without calling strstr!)
            e.CmpImm(Thumb2Emitter.R5, 0);
            e.Bcc16(Thumb2Emitter.COND_EQ, "allow");
            e.Emit16(0x7828); // ldrb r0, [r5, #0]
            e.CmpImm(Thumb2Emitter.R0, (byte)'o');
            e.Bcc16(Thumb2Emitter.COND_NE, "allow");
            e.Emit16(0x7868); // ldrb r0, [r5, #1]
            e.CmpImm(Thumb2Emitter.R0, (byte)'m');
            e.Bcc16(Thumb2Emitter.COND_NE, "allow");
            e.Emit16(0x78A8); // ldrb r0, [r5, #2]
            e.CmpImm(Thumb2Emitter.R0, (byte)'x');
            e.Bcc16(Thumb2Emitter.COND_NE, "allow");
            e.Emit16(0x78E8); // ldrb r0, [r5, #3]
            e.CmpImm(Thumb2Emitter.R0, (byte)'_');
            e.Bcc16(Thumb2Emitter.COND_NE, "allow");
            e.Emit16(0x7928); // ldrb r0, [r5, #4]
            e.CmpImm(Thumb2Emitter.R0, (byte)'a');
            e.Bcc16(Thumb2Emitter.COND_NE, "allow");
            e.CmpImm(Thumb2Emitter.R6, 0);
            e.Bcc16(Thumb2Emitter.COND_EQ, "allow");
            e.Mov(Thumb2Emitter.R0, Thumb2Emitter.R6);
            // PC-relative ADR to "true-hd\0" placed at apVa + 72 (4-byte aligned, inside 84 B block)
            uint strVa = (apVa + 72u + 3u) & ~3u;
            e.AdrW(Thumb2Emitter.R1, strVa);
            e.EmitBytes(Thumb2Emitter.EncodeBLX(e.CurrentVa, pltStrstr));
            e.CmpImm(Thumb2Emitter.R0, 0);
            e.Bcc16(Thumb2Emitter.COND_EQ, "allow");
            e.MovS(Thumb2Emitter.R7, 2);
            e.BW(apSkipVa);
            e.Label("allow");
            e.BW(apAllowVa);
            byte[] code = e.FinalizeCode();
            if (code.Length > (int)(strVa - apVa))
                throw new InvalidOperationException($"autoplug code overflow: {code.Length} > {strVa - apVa}");
            byte[] block = new byte[84];
            Array.Copy(code, 0, block, 0, code.Length);
            Encoding.ASCII.GetBytes("true-hd\0").CopyTo(block, (int)(strVa - apVa));
            return block;
        }

        // =========================================================================
        //  Build Complete S95H r-xp Cave (Phase 2c Arch C2 Default + Phase 2b Fallback)
        //  Diagnostic SpatialOmxSrcProbe removed (-204 B); Phase 2c cave ~2490 / 2888 B (~398 B free!)
        // =========================================================================
        public static SpatialCaveLayout BuildSpatialCave(
            SpatialFirmwarePlan plan,
            uint mmfRuntimeBase,
            IReadOnlyDictionary<string, uint> symVAs,
            byte[] iacbBytes,
            bool enabled = true,
            bool interceptAllSw = false)
        {
            if (iacbBytes == null || iacbBytes.Length == 0 || iacbBytes.Length > HDR_IACB_MAX)
                throw new ArgumentException($"iacbBytes must be 1..{HDR_IACB_MAX} bytes");

            bool is2c = NormalizeArch(plan.Arch) == ARCH_PHASE2C;
            uint codeStartRel = is2c ? (uint)CODE_START_REL_2C : (uint)CODE_START_REL_2B;
            uint caveVa = mmfRuntimeBase + plan.CaveFileOffset;
            uint codeStartVa = caveVa + codeStartRel;
            var em = new Thumb2Emitter(codeStartVa);

            // ---------------------------------------------------------------------
            //  1. SpatialAudiobinHook
            //     Phase 2c (@ 0x0c5e50): Entry r4=player, r5=audiobin, r7=GstCaps* of exposed pad.
            //       Intercepts audio/x-true-hd & audio/x-dts BEFORE FUN_00073e60 (0 audioconvert/resample!).
            //       Fallback restores regs, runs overwritten `movw r3, #0x4724`, branches to 0x0c5e54.
            //     Phase 2b (@ 0x0c5f34): Entry r4=player, r5=audiobin, [sp+0x24]=p_glist, [sp+0x28]="mmaudiosink".
            //       Matches ffdec_truehd / ffdec_dca (or all SW). Fallback jumps to mmpcmsink @ hookContVa.
            // ---------------------------------------------------------------------
            em.Label("SpatialAudiobinHook");
            em.PushW(0x4EF0); // push.w {r4, r5, r6, r7, r9, r10, r11, lr} (32 B)
            int localSp = is2c ? 0x18 : 0x10;
            em.SubSp(localSp); // 32 + 24 = 56 B (0x38, 8B-aligned) in 2c; 32 + 16 = 48 B (0x30) in 2b

            em.AdrW(Thumb2Emitter.R7, caveVa); // r7 = &HDR (cave base VA!)

            // Check Enabled != 0 && Retired == 0
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R7, HDR_ENABLED);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R7, HDR_RETIRED);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_NE, "hook_fallback");

            if (is2c)
            {
                // Phase 2c (Arch C2): inspect incoming pad GstCaps* (entry r7 saved at [sp+0x24])
                em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x24);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");
                em.MovS(Thumb2Emitter.R1, 0);
                em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_CAPS_GET_STR);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");
                em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_STRUCT_GET_NAME);
                em.Mov(Thumb2Emitter.R6, Thumb2Emitter.R0); // r6 = structure mime name
                em.CmpImm(Thumb2Emitter.R6, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");

                em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R6);
                em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R7, STR_TRUEHD_MIME);
                em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_STRSTR);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.Bcc16(Thumb2Emitter.COND_NE, "hook_match_thd");

                em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R6);
                em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R7, STR_DTS_MIME);
                em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_STRSTR);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");

                em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.CODEC_DTS_ES);
                em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x10);
                em.BW("hook_matched");

                em.Label("hook_match_thd");
                em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.CODEC_TRUEHD_ES);
                em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x10);
            }
            else
            {
                // Phase 2b fallback: check SW decoder element dec = *(*(*(r4 + 0x194) + 4) + 0xb4)
                em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R4, 0x194);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");
                em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R0, 4);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");
                em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R0, 0xB4);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");

                em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_GET_FACTORY);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");
                em.LdrW(Thumb2Emitter.R6, Thumb2Emitter.R0, 0x14);
                em.CmpImm(Thumb2Emitter.R6, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");

                em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R7, HDR_INTERCEPT_ALL_SW);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_NE, "hook_matched");

                em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R6);
                em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R7, STR_FFDEC_TRUEHD);
                em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_STRCMP);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_EQ, "hook_matched");

                em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R6);
                em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R7, STR_FFDEC_DCA);
                em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_STRCMP);
                em.CmpImm(Thumb2Emitter.R0, 0);
                em.BccW(Thumb2Emitter.COND_NE, "hook_fallback");
            }

            em.Label("hook_matched");
            // Open & mmap /dev/shm/vetro_spatial_shm (fail-safe to stock path if sidecar not running!)
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_SHM_PATH);
            em.MovS(Thumb2Emitter.R1, O_RDWR);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_OPEN);
            em.Mov(Thumb2Emitter.R9, Thumb2Emitter.R0); // r9 = fd
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_LT, "hook_fallback");

            // mmap(0, 0x40000, PROT_RW=3, MAP_SHARED=1, fd, 0)
            em.MovS(Thumb2Emitter.R0, 0);
            em.MovImm32(Thumb2Emitter.R1, (uint)SpatialShmProtocol.TotalSize);
            em.MovS(Thumb2Emitter.R2, 3);
            em.MovS(Thumb2Emitter.R3, 1);
            em.StrW(Thumb2Emitter.R9, Thumb2Emitter.SP, 0);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 4);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 8);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 12);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_MMAP);
            em.Mov(Thumb2Emitter.R10, Thumb2Emitter.R0); // r10 = shm ptr

            // close(fd) unconditionally
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_CLOSE);

            // Check shm != NULL && shm != -1 && Magic == VSP2 && SidecarReady == 1
            em.CmpImm(Thumb2Emitter.R10, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");
            em.MovImm32(Thumb2Emitter.R1, 0xFFFFFFFFu);
            em.CmpReg(Thumb2Emitter.R10, Thumb2Emitter.R1);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_fallback");

            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R10, SpatialShmProtocol.OFF_MAGIC);
            em.MovImm32(Thumb2Emitter.R1, SpatialShmProtocol.MagicValue);
            em.CmpReg(Thumb2Emitter.R0, Thumb2Emitter.R1);
            em.BccW(Thumb2Emitter.COND_NE, "hook_unmap_fallback");

            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R10, SpatialShmProtocol.OFF_SIDECAR_READY);
            em.CmpImm(Thumb2Emitter.R0, 1);
            em.BccW(Thumb2Emitter.COND_NE, "hook_unmap_fallback");

            // Breadcrumb: BC_STAGE_HOOK_ENTER (1) + BC_HOOK_ENTER++
            em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.BC_STAGE_HOOK_ENTER);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R10, SpatialShmProtocol.OFF_BC_LAST_STAGE);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R10, SpatialShmProtocol.OFF_BC_HOOK_ENTER);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R10, SpatialShmProtocol.OFF_BC_HOOK_ENTER);

            if (is2c)
            {
                // Phase 2c bypassed 0x0c5e5c & 0x0c5e90: initialize caller's [orig_sp+0x24]=&local_c0 & [orig_sp+0x28]=r4+0x181c ("mmaudiosink")!
                em.MovS(Thumb2Emitter.R0, 0);
                em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x70); // local_c0 = NULL
                em.AddW(Thumb2Emitter.R6, Thumb2Emitter.SP, 0x70); // r6 = p_glist (&orig_sp+0x38)
                em.StrW(Thumb2Emitter.R6, Thumb2Emitter.SP, 0x5C); // [orig_sp+0x24] = p_glist
                em.MovW(Thumb2Emitter.R0, 0x181C);
                em.AddReg(Thumb2Emitter.R0, Thumb2Emitter.R4, Thumb2Emitter.R0);
                em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x60); // [orig_sp+0x28] = "mmaudiosink"
            }
            else
            {
                em.LdrW(Thumb2Emitter.R6, Thumb2Emitter.SP, 0x54); // r6 = p_glist (&local_c0)
            }

            // Append slot 17 ("identity", "spatial-bridge-tap") via FUN_000ed500(r4, r5, 17, factory, name, p_glist)
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_TAP_NAME);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0);
            em.StrW(Thumb2Emitter.R6, Thumb2Emitter.SP, 4);
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R4);
            em.Mov(Thumb2Emitter.R1, Thumb2Emitter.R5);
            em.MovS(Thumb2Emitter.R2, 17);
            em.AddW(Thumb2Emitter.R3, Thumb2Emitter.R7, STR_IDENTITY);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_FUN_ED500);

            // Verify slot 17 element ([r5 + 17*8 + 4] = [r5 + 0x8c]) created
            em.LdrW(Thumb2Emitter.R11, Thumb2Emitter.R5, 0x8C); // r11 = identity GstElement*
            em.CmpImm(Thumb2Emitter.R11, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_unmap_fallback");

            // Append slot 18 ("omx_audiodec", "spatial-iamf-dec") via FUN_000ed500
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_OMX_NAME);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0);
            em.StrW(Thumb2Emitter.R6, Thumb2Emitter.SP, 4);
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R4);
            em.Mov(Thumb2Emitter.R1, Thumb2Emitter.R5);
            em.MovS(Thumb2Emitter.R2, 18);
            em.AddW(Thumb2Emitter.R3, Thumb2Emitter.R7, STR_OMX_DEC);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_FUN_ED500);

            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R5, 0x94); // slot 18 = omx_audiodec
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_unmap_fallback");

            // Allocate ProbeState (32 B): [0]=hdr, [4]=shm, [8]=srcpad, [12]=in_caps, [16]=in_ch(8), [20]=in_rate(48000), [24]=stream_gen(0), [28]=in_codec
            em.MovS(Thumb2Emitter.R0, 32);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_G_MALLOC0);
            em.Mov(Thumb2Emitter.R6, Thumb2Emitter.R0); // r6 = ProbeState*
            em.CmpImm(Thumb2Emitter.R6, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_unmap_fallback");

            em.StrW(Thumb2Emitter.R7, Thumb2Emitter.R6, 0);   // state->hdr = hdr
            em.StrW(Thumb2Emitter.R10, Thumb2Emitter.R6, 4);  // state->shm = shm
            em.MovS(Thumb2Emitter.R0, 8);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, 16);  // state->in_channels = 8
            em.MovImm32(Thumb2Emitter.R0, 48000u);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, 20);  // state->in_rate = 48000

            if (is2c)
            {
                // Store in_codec (1=TRUEHD_ES, 2=DTS_ES) in state[28] and build matching ES sink caps!
                em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.SP, 0x10);
                em.StrW(Thumb2Emitter.R1, Thumb2Emitter.R6, 28);
                em.CmpImm(Thumb2Emitter.R1, (int)SpatialShmProtocol.CODEC_TRUEHD_ES);
                em.Bcc16(Thumb2Emitter.COND_NE, "hook_caps_dts");
                em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_TRUEHD_MIME);
                em.BW("hook_caps_from_str");
                em.Label("hook_caps_dts");
                em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_DTS_MIME);
                em.Label("hook_caps_from_str");
                em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_CAPS_FROM_STR);
                em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, 12);
            }
            else
            {
                // Phase 2b: in_codec = 0 (PCM_S16LE), state->in_caps = audio/x-raw S16LE
                em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_RAW_CAPS);
                em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_CAPS_FROM_STR);
                em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, 12);
            }

            // state->srcpad = gst_element_get_static_pad(identity, "src")
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R11);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R7, STR_SRC);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_GET_STATIC_PAD);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, 8);
            em.Mov(Thumb2Emitter.R9, Thumb2Emitter.R0); // r9 = srcpad
            em.CmpImm(Thumb2Emitter.R9, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_add_sink_probe");

            // Attach SpatialSrcProbe (QUERY_UPSTREAM = 0x400) on identity:src so gst_pad_link(identity:src, omx_audiodec:sink)
            // sees audio/x-iamf instead of upstream ES/raw! Uses independent SrcState (g_malloc0(32)) cleaned by SpatialProbeDestroy.
            em.MovS(Thumb2Emitter.R0, 32);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_G_MALLOC0);
            em.Mov(Thumb2Emitter.R8, Thumb2Emitter.R0); // r8 = srcState (r8 is overwritten in hook_set_hw_sink)
            em.CmpImm(Thumb2Emitter.R8, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_add_sink_probe");

            em.StrW(Thumb2Emitter.R7, Thumb2Emitter.R8, 0);   // srcState->hdr = hdr
            em.StrW(Thumb2Emitter.R10, Thumb2Emitter.R8, 24); // srcState->shm = shm (non-owning)
            em.BL("BuildIamfCaps");
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R8, 12);  // srcState->iamf_caps (owned, unreffed by SpatialProbeDestroy)
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_add_sink_probe");

            // Allocate Samsung Resource Manager RM_CATEGORY_AUDIO_DECODER ("IAMF_OPUS") for slot 18 (omx_audiodec)!
            em.Mov(Thumb2Emitter.R2, Thumb2Emitter.R0);        // r2 = iamf_caps (borrow-only)
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R4);        // r0 = player (mm_player_t*)
            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.R5, 0x94); // r1 = slot 18 (omx_audiodec)
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_GET_RESOURCE);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R10, SpatialShmProtocol.OFF_BC_GET_RES_RET);
            em.MovS(Thumb2Emitter.R1, (int)SpatialShmProtocol.BC_STAGE_GET_RESOURCE);
            em.StrW(Thumb2Emitter.R1, Thumb2Emitter.R10, SpatialShmProtocol.OFF_BC_LAST_STAGE);
            em.CmpImm(Thumb2Emitter.R0, 1);
            em.Bcc16(Thumb2Emitter.COND_NE, "hook_after_get_res");
            em.MovW(Thumb2Emitter.R1, 0x46CC);
            em.MovS(Thumb2Emitter.R0, 1);
            em.StrReg(Thumb2Emitter.R0, Thumb2Emitter.R4, Thumb2Emitter.R1);
            em.Label("hook_after_get_res");

            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R7, HDR_DESTROY_FN_VA);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0);
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.MovImm32(Thumb2Emitter.R1, GST_SRC_PROBE_MASK);
            em.LdrW(Thumb2Emitter.R2, Thumb2Emitter.R7, HDR_SRC_PROBE_FN_VA);
            em.Mov(Thumb2Emitter.R3, Thumb2Emitter.R8);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_PAD_ADD_PROBE);

            // (Diagnostic SpatialOmxSrcProbe removed in Phase 2c unification: frees 204 B!)

            em.Label("hook_add_sink_probe");
            // sinkpad = gst_element_get_static_pad(identity, "sink")
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R11);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R7, STR_SINK);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_GET_STATIC_PAD);
            em.Mov(Thumb2Emitter.R9, Thumb2Emitter.R0); // r9 = sinkpad
            em.CmpImm(Thumb2Emitter.R9, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "hook_set_hw_sink");

            // gst_pad_add_probe(sinkpad, 0x350, ProbeFnVa, state, DestroyFnVa)
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R7, HDR_DESTROY_FN_VA);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0);
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.MovImm32(Thumb2Emitter.R1, GST_PROBE_MASK);
            em.LdrW(Thumb2Emitter.R2, Thumb2Emitter.R7, HDR_PROBE_FN_VA);
            em.Mov(Thumb2Emitter.R3, Thumb2Emitter.R6);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_PAD_ADD_PROBE);

            // gst_object_unref(sinkpad)
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_OBJ_UNREF);

            // Breadcrumb: BC_STAGE_HOOK_ATTACH (2) + BC_HOOK_ATTACH++
            em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.BC_STAGE_HOOK_ATTACH);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R10, SpatialShmProtocol.OFF_BC_LAST_STAGE);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R10, SpatialShmProtocol.OFF_BC_HOOK_ATTACH);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R10, SpatialShmProtocol.OFF_BC_HOOK_ATTACH);

            em.Label("hook_set_hw_sink");
            // Set r8 = "mmaudiosink" ([orig_sp+0x28]), *(r4 + 0x6188) = 10, restore regs & jump to hookContVa
            em.LdrW(Thumb2Emitter.R8, Thumb2Emitter.SP, is2c ? 0x60 : 0x58);
            em.MovW(Thumb2Emitter.R1, 0x6188);
            em.MovS(Thumb2Emitter.R0, 10);
            em.StrReg(Thumb2Emitter.R0, Thumb2Emitter.R4, Thumb2Emitter.R1);
            em.LdrW(Thumb2Emitter.R12, Thumb2Emitter.R7, HDR_TARGET_CONT_VA);
            em.AddSp(localSp);
            em.PopW(0x4EF0);
            em.BxReg(Thumb2Emitter.R12);

            em.Label("hook_unmap_fallback");
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R10);
            em.MovImm32(Thumb2Emitter.R1, (uint)SpatialShmProtocol.TotalSize);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_MUNMAP);

            em.Label("hook_fallback");
            if (is2c)
            {
                // Phase 2c fallback: restore ALL registers, execute overwritten `movw r3, #0x4724`, resume stock @ 0x0c5e54!
                em.LdrW(Thumb2Emitter.R12, Thumb2Emitter.R7, HDR_FALLBACK_CONT_VA);
                em.AddSp(localSp);
                em.PopW(0x4EF0);
                em.MovW(Thumb2Emitter.R3, 0x4724);
                em.BxReg(Thumb2Emitter.R12);
            }
            else
            {
                // Phase 2b stock path: r8 = r4 + 0x1880 ("mmpcmsink"), *(r4 + 0x6188) = 7, jump to hookContVa
                em.MovW(Thumb2Emitter.R0, 0x1880);
                em.AddReg(Thumb2Emitter.R8, Thumb2Emitter.R4, Thumb2Emitter.R0);
                em.MovW(Thumb2Emitter.R1, 0x6188);
                em.MovS(Thumb2Emitter.R0, 7);
                em.StrReg(Thumb2Emitter.R0, Thumb2Emitter.R4, Thumb2Emitter.R1);
                em.LdrW(Thumb2Emitter.R12, Thumb2Emitter.R7, HDR_TARGET_CONT_VA);
                em.AddSp(localSp);
                em.PopW(0x4EF0);
                em.BxReg(Thumb2Emitter.R12);
            }

            // ---------------------------------------------------------------------
            //  2. SpatialProbeDestroy(ProbeState *state)
            // ---------------------------------------------------------------------
            em.Align4();
            em.Label("SpatialProbeDestroy");
            em.PushW(0x4070); // push.w {r4, r5, r6, lr} (16 B, 8-byte aligned)
            em.Mov(Thumb2Emitter.R4, Thumb2Emitter.R0);
            em.CmpImm(Thumb2Emitter.R4, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "destroy_done");
            em.LdrW(Thumb2Emitter.R5, Thumb2Emitter.R4, 0); // r5 = hdr

            // unref srcpad
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R4, 8);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "destroy_caps");
            em.CallHdrFn(Thumb2Emitter.R5, HDR_FN_OBJ_UNREF);

            em.Label("destroy_caps");
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R4, 12);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "destroy_shm");
            em.CallHdrFn(Thumb2Emitter.R5, HDR_FN_MINI_UNREF);

            em.Label("destroy_shm");
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R4, 4);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "destroy_free");
            em.MovImm32(Thumb2Emitter.R1, (uint)SpatialShmProtocol.TotalSize);
            em.CallHdrFn(Thumb2Emitter.R5, HDR_FN_MUNMAP);

            em.Label("destroy_free");
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R4);
            em.CallHdrFn(Thumb2Emitter.R5, HDR_FN_G_FREE);

            em.Label("destroy_done");
            em.PopW(0x8070); // pop.w {r4, r5, r6, pc}

            // ---------------------------------------------------------------------
            //  2b. BuildIamfCaps(r7 = hdr) -> r0 = GstCaps* ("audio/x-iamf", rate=48000, channels=8, iamf-codec-id="opus", codec_data=<iacb>)
            // ---------------------------------------------------------------------
            em.Align4();
            em.Label("BuildIamfCaps");
            em.PushW(0x4070); // push.w {r4, r5, r6, lr} (16 B, 8-byte aligned)
            em.SubSp(0x30);   // 48 B stack args (8-byte aligned)

            // r4 = iacb_buf = gst_buffer_new_allocate(0, hdr->IacbLen, 0)
            em.MovS(Thumb2Emitter.R0, 0);
            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.R7, HDR_IACB_LEN);
            em.MovS(Thumb2Emitter.R2, 0);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_BUF_NEW_ALLOC);
            em.Mov(Thumb2Emitter.R4, Thumb2Emitter.R0);
            em.CmpImm(Thumb2Emitter.R4, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "build_caps_ret0");

            // gst_buffer_fill(iacb_buf, 0, hdr + HDR_IACB_BYTES, hdr->IacbLen)
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R4);
            em.MovS(Thumb2Emitter.R1, 0);
            em.AddW(Thumb2Emitter.R2, Thumb2Emitter.R7, HDR_IACB_BYTES);
            em.LdrW(Thumb2Emitter.R3, Thumb2Emitter.R7, HDR_IACB_LEN);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_BUF_FILL);

            // r5 = gst_buffer_get_type()
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_BUF_GET_TYPE);
            em.Mov(Thumb2Emitter.R5, Thumb2Emitter.R0);

            // gst_caps_new_simple("audio/x-iamf", "rate", 0x18, 48000, "channels", 0x18, 8,
            //                     "iamf-codec-id", 0x40, "opus", "codec_data", r5, r4, NULL)
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_CHANNELS);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x00);
            em.MovS(Thumb2Emitter.R0, 0x18); // G_TYPE_INT
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x04);
            em.MovS(Thumb2Emitter.R0, 8);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x08);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_IAMF_CODEC_ID);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x0C);
            em.MovS(Thumb2Emitter.R0, 0x40); // G_TYPE_STRING
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x10);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_OPUS);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x14);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_CODEC_DATA);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x18);
            em.StrW(Thumb2Emitter.R5, Thumb2Emitter.SP, 0x1C);
            em.StrW(Thumb2Emitter.R4, Thumb2Emitter.SP, 0x20);
            em.MovS(Thumb2Emitter.R0, 0);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x24);

            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R7, STR_IAMF_MIME);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R7, STR_RATE);
            em.MovS(Thumb2Emitter.R2, 0x18);
            em.MovImm32(Thumb2Emitter.R3, 48000u);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_CAPS_NEW_SIMP);
            em.Mov(Thumb2Emitter.R6, Thumb2Emitter.R0); // r6 = iamf_caps

            // gst_mini_object_unref(iacb_buf)
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R4);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_MINI_UNREF);

            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R6);
            em.AddSp(0x30);
            em.PopW(0x8070);

            em.Label("build_caps_ret0");
            em.MovS(Thumb2Emitter.R0, 0);
            em.AddSp(0x30);
            em.PopW(0x8070);

            // ---------------------------------------------------------------------
            //  2c. SpatialSrcProbe(GstPad *srcpad, GstPadProbeInfo *info, ProbeState *srcState)
            //      Answers QUERY_UPSTREAM (0x400) CAPS/ACCEPT_CAPS on identity:src with audio/x-iamf
            //      so gst_pad_link(identity:src, omx_audiodec:sink) succeeds!
            // ---------------------------------------------------------------------
            em.Align4();
            em.Label("SpatialSrcProbe");
            em.PushW(0x42F0); // push.w {r4, r5, r6, r7, r9, lr} (24 B, 8-byte aligned)
            em.Mov(Thumb2Emitter.R4, Thumb2Emitter.R1); // r4 = info
            em.Mov(Thumb2Emitter.R5, Thumb2Emitter.R2); // r5 = srcState
            em.CmpImm(Thumb2Emitter.R5, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "srcp_ret_ok");

            em.LdrW(Thumb2Emitter.R7, Thumb2Emitter.R5, 0); // r7 = hdr
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R7, HDR_RETIRED);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_NE, "srcp_ret_ok");

            em.LdrW(Thumb2Emitter.R9, Thumb2Emitter.R4, 8); // r9 = info->data (GstQuery*)
            em.CmpImm(Thumb2Emitter.R9, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "srcp_ret_ok");

            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.R9, 0x24); // query->type
            em.MovImm32(Thumb2Emitter.R0, GST_QUERY_CAPS);
            em.CmpReg(Thumb2Emitter.R1, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_NE, "srcp_check_accept");

            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.R5, 12); // srcState->iamf_caps
            em.CmpImm(Thumb2Emitter.R1, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "srcp_ret_ok");
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_Q_SET_CAPS);

            // Breadcrumb: BC_STAGE_SRC_QUERY (8) + OFF_BC_SRC_QUERIES++
            em.LdrW(Thumb2Emitter.R6, Thumb2Emitter.R5, 24); // non-owning shm
            em.CmpImm(Thumb2Emitter.R6, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "srcp_ret_handled");
            em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.BC_STAGE_SRC_QUERY);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_LAST_STAGE);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_SRC_QUERIES);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_SRC_QUERIES);
            em.BW("srcp_ret_handled");

            em.Label("srcp_check_accept");
            em.MovImm32(Thumb2Emitter.R0, GST_QUERY_ACCEPT_CAPS);
            em.CmpReg(Thumb2Emitter.R1, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_NE, "srcp_ret_ok");
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.MovS(Thumb2Emitter.R1, 1);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_Q_SET_ACCEPT);

            em.Label("srcp_ret_handled");
            em.MovS(Thumb2Emitter.R0, 4); // GST_PAD_PROBE_HANDLED
            em.PopW(0x82F0);

            em.Label("srcp_ret_ok");
            em.MovS(Thumb2Emitter.R0, 1); // GST_PAD_PROBE_OK
            em.PopW(0x82F0);

            // ---------------------------------------------------------------------
            //  3. SpatialPadProbe(GstPad *pad, GstPadProbeInfo *info, ProbeState *state)
            //     Stack frame (0x90 = 144 B, 8-byte aligned):
            //       [sp+0x00..0x1F]: call stack args (up to 8 words for gst_caps_new_simple / syscall)
            //       [sp+0x20..0x27]: struct timespec32 { 0, 50_000_000 } / parse tmp
            //       [sp+0x28..0x2F]: local int tmp (ch/rate/in_caps)
            //       [sp+0x30..0x37]: first_slice (0x30), wait_iters (0x34)
            //       [sp+0x38..0x87]: GstMapInfo (0x50 B: data @ sp+0x40, size @ sp+0x44)
            // ---------------------------------------------------------------------
            em.Align4();
            em.Label("SpatialPadProbe");
            em.PushW(0x4FF0); // push.w {r4-r11, lr} (36 B)
            em.SubSp(0x94);   // 36 + 148 = 184 B (8-byte aligned!)

            em.Mov(Thumb2Emitter.R4, Thumb2Emitter.R1); // r4 = info
            em.Mov(Thumb2Emitter.R5, Thumb2Emitter.R2); // r5 = state
            em.CmpImm(Thumb2Emitter.R5, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_ret_ok");

            em.LdrW(Thumb2Emitter.R7, Thumb2Emitter.R5, 0); // r7 = hdr
            em.LdrW(Thumb2Emitter.R6, Thumb2Emitter.R5, 4); // r6 = shm
            em.LdrW(Thumb2Emitter.R8, Thumb2Emitter.R4, 0); // r8 = info->type
            em.LdrW(Thumb2Emitter.R9, Thumb2Emitter.R4, 8); // r9 = info->data

            // Safe retirement: if HDR_RETIRED != 0, DROP raw PCM buffers (never leak raw PCM into omx_audiodec!)
            // and return OK for events/queries so pipeline teardown + SpatialProbeDestroy complete cleanly.
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R7, HDR_RETIRED);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_active");
            em.MovS(Thumb2Emitter.R0, 0x10);
            em.TstReg(Thumb2Emitter.R8, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_NE, "probe_ret_drop");
            em.BW("probe_ret_ok");

            em.Label("probe_active");
            em.CmpImm(Thumb2Emitter.R9, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_ret_ok");

            // --- Branch A: QUERY_DOWNSTREAM (0x200) ---
            em.MovImm32(Thumb2Emitter.R0, 0x200u);
            em.TstReg(Thumb2Emitter.R8, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_check_event");

            em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.BC_STAGE_PROBE_QUERY);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_LAST_STAGE);

            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.R9, 0x24); // query->type
            em.MovImm32(Thumb2Emitter.R0, GST_QUERY_CAPS);
            em.CmpReg(Thumb2Emitter.R1, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_NE, "probe_q_accept");
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.R5, 12); // state->raw_caps
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_Q_SET_CAPS);
            em.BW("probe_ret_handled");

            em.Label("probe_q_accept");
            em.MovImm32(Thumb2Emitter.R0, GST_QUERY_ACCEPT_CAPS);
            em.CmpReg(Thumb2Emitter.R1, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_NE, "probe_ret_ok");
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.MovS(Thumb2Emitter.R1, 1);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_Q_SET_ACCEPT);
            em.BW("probe_ret_handled");

            // --- Branch B: EVENT_DOWNSTREAM | EVENT_FLUSH (0x140) ---
            em.Label("probe_check_event");
            em.MovImm32(Thumb2Emitter.R0, 0x140u);
            em.TstReg(Thumb2Emitter.R8, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_check_buffer");

            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.R9, 0x24); // event->type
            em.MovImm32(Thumb2Emitter.R0, GST_EVENT_FLUSH_START);
            em.CmpReg(Thumb2Emitter.R1, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_ev_flush");
            em.MovImm32(Thumb2Emitter.R0, GST_EVENT_FLUSH_STOP);
            em.CmpReg(Thumb2Emitter.R1, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_ev_flush");
            em.MovImm32(Thumb2Emitter.R0, GST_EVENT_EOS);
            em.CmpReg(Thumb2Emitter.R1, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_ev_flush");

            em.MovImm32(Thumb2Emitter.R0, GST_EVENT_CAPS);
            em.CmpReg(Thumb2Emitter.R1, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_NE, "probe_ret_ok");

            // GST_EVENT_CAPS: parse incoming channels/rate, bump stream_gen, replace event with audio/x-iamf + iacb!
            em.MovS(Thumb2Emitter.R0, 0);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x28); // in_caps = NULL
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.SP, 0x28);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_EV_PARSE_CAPS);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x28);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_caps_build");

            em.MovS(Thumb2Emitter.R1, 0);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_CAPS_GET_STR);
            em.Mov(Thumb2Emitter.R10, Thumb2Emitter.R0); // r10 = GstStructure*
            em.CmpImm(Thumb2Emitter.R10, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_caps_build");

            // gst_structure_get_int(st, "channels", &state->in_channels)
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R10);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R7, STR_CHANNELS);
            em.AddW(Thumb2Emitter.R2, Thumb2Emitter.R5, 16);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_STRUCT_GET_INT);

            // gst_structure_get_int(st, "rate", &state->in_rate)
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R10);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R7, STR_RATE);
            em.AddW(Thumb2Emitter.R2, Thumb2Emitter.R5, 20);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_STRUCT_GET_INT);

            em.Label("probe_caps_build");
            // Update shm->InChannels, shm->InSampleRate, shm->InCodec, shm->StreamGen++
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R5, 16);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_IN_CHANNELS);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R5, 20);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_IN_RATE);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R5, 28);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_IN_CODEC);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_STREAM_GEN);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.DmbIsh();
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_STREAM_GEN);
            em.DmbIsh();

            // Build iamf_caps via shared BuildIamfCaps helper and push GST_EVENT_CAPS(iamf_caps)
            // directly onto state->srcpad (omx_audiodec:sink), bypassing identity's GstBaseTransform setcaps!
            em.BL("BuildIamfCaps");
            em.Mov(Thumb2Emitter.R11, Thumb2Emitter.R0); // r11 = iamf_caps
            em.CmpImm(Thumb2Emitter.R11, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_ret_ok");

            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R11);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_EV_NEW_CAPS);
            em.Mov(Thumb2Emitter.R10, Thumb2Emitter.R0); // r10 = new_ev

            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R11);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_MINI_UNREF);

            em.CmpImm(Thumb2Emitter.R10, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_ret_ok");

            // gst_pad_push_event(state->srcpad, new_ev) (takes ownership of new_ev!)
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R5, 8);
            em.Mov(Thumb2Emitter.R1, Thumb2Emitter.R10);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_PAD_PUSH_EV);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_CAPS_PUSH_RET);

            // Breadcrumb: BC_STAGE_PROBE_CAPS (4) + BC_PROBE_CAPS++
            em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.BC_STAGE_PROBE_CAPS);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_LAST_STAGE);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_PROBE_CAPS);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_PROBE_CAPS);
            em.BW("probe_ret_drop"); // unrefs old audio/x-raw CAPS event and returns TRUE upstream!

            em.Label("probe_ev_flush");
            em.DmbIsh();
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_FLUSH_GEN);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_FLUSH_GEN);
            em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.BC_STAGE_PROBE_FLUSH);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_LAST_STAGE);
            em.DmbIsh();
            em.BW("probe_ret_ok");

            // --- Branch C: BUFFER (0x10) ---
            em.Label("probe_check_buffer");
            em.MovS(Thumb2Emitter.R0, 0x10);
            em.TstReg(Thumb2Emitter.R8, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_ret_ok");

            // Check shm->SidecarReady == 1 (never feed raw PCM into omx_audiodec!)
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_SIDECAR_READY);
            em.CmpImm(Thumb2Emitter.R0, 1);
            em.BccW(Thumb2Emitter.COND_NE, "probe_ret_drop");

            // Breadcrumb: BC_STAGE_PROBE_BUF (5) + BC_PROBE_BUFFERS++
            em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.BC_STAGE_PROBE_BUF);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_LAST_STAGE);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_PROBE_BUFFERS);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_PROBE_BUFFERS);

            // gst_buffer_map(buf, &map @ sp+0x38, GST_MAP_READ=1)
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.SP, 0x38);
            em.MovS(Thumb2Emitter.R2, 1);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_BUF_MAP);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "probe_ret_drop");

            // r10 = map.data ([sp+0x40]), r11 = map.size ([sp+0x44])
            em.LdrW(Thumb2Emitter.R10, Thumb2Emitter.SP, 0x40);
            em.LdrW(Thumb2Emitter.R11, Thumb2Emitter.SP, 0x44);
            em.MovS(Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x30); // first_slice = 1

            // Init timespec32 @ sp+0x20 = { 0, 50_000_000 }
            em.MovS(Thumb2Emitter.R0, 0);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x20);
            em.MovImm32(Thumb2Emitter.R0, 50_000_000u);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x24);

            em.Label("buf_slice_loop");
            em.CmpImm(Thumb2Emitter.R11, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "buf_unmap_drop");

            // chunk (r8) = min(r11, 0x10000)
            em.MovImm32(Thumb2Emitter.R8, (uint)SpatialShmProtocol.MAX_REQ_PCM_BYTES);
            em.CmpReg(Thumb2Emitter.R11, Thumb2Emitter.R8);
            em.BccW(Thumb2Emitter.COND_HI, "buf_chunk_capped");
            em.Mov(Thumb2Emitter.R8, Thumb2Emitter.R11);
            em.Label("buf_chunk_capped");

            // memcpy(shm + 0x200, pcm_ptr, chunk)
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_BUF);
            em.Mov(Thumb2Emitter.R1, Thumb2Emitter.R10);
            em.Mov(Thumb2Emitter.R2, Thumb2Emitter.R8);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_MEMCPY);

            // Populate shm request header
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R5, 16);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_IN_CHANNELS);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R5, 20);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_IN_RATE);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R5, 28);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_IN_CODEC);
            em.StrW(Thumb2Emitter.R8, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_PCM_BYTES);

            // PTS + flags (only on first_slice)
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x30);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "buf_no_pts");
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R9, 0x28); // buf->pts lo
            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.R9, 0x2C); // buf->pts hi
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_PTS_NS);
            em.StrW(Thumb2Emitter.R1, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_PTS_NS + 4);
            em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.FLAG_HAS_PTS);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_FLAGS);
            em.MovS(Thumb2Emitter.R0, 0);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x30); // first_slice = 0
            em.BW("buf_kick_sidecar");

            em.Label("buf_no_pts");
            em.MovImm32(Thumb2Emitter.R0, 0xFFFFFFFFu);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_PTS_NS);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_PTS_NS + 4);
            em.MovS(Thumb2Emitter.R0, 0);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_FLAGS);

            em.Label("buf_kick_sidecar");
            em.DmbIsh();
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_SEQ);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_SEQ);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x28); // target_seq = new_seq
            em.DmbIsh();

            // syscall(SYS_futex=240, &shm->ReqSeq, FUTEX_WAKE=1, 1, 0, 0, 0)
            em.MovS(Thumb2Emitter.R0, 0);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 4);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 8);
            em.MovS(Thumb2Emitter.R0, SpatialShmProtocol.ARM32_SYS_FUTEX);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R6, SpatialShmProtocol.OFF_REQ_SEQ);
            em.MovS(Thumb2Emitter.R2, SpatialShmProtocol.FUTEX_WAKE);
            em.MovS(Thumb2Emitter.R3, 1);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_SYSCALL);

            // Wait for shm->RespSeq == target_seq (up to 4 x 50 ms = 200 ms safety bound)
            em.MovS(Thumb2Emitter.R0, 4);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x34); // wait_iters = 4

            em.Label("buf_wait_resp");
            em.LdrW(Thumb2Emitter.R3, Thumb2Emitter.R6, SpatialShmProtocol.OFF_RESP_SEQ);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x28);
            em.CmpReg(Thumb2Emitter.R3, Thumb2Emitter.R0);
            em.BccW(Thumb2Emitter.COND_EQ, "buf_got_resp");

            // Abort immediately if sidecar stopped or probe retired
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_SIDECAR_READY);
            em.CmpImm(Thumb2Emitter.R0, 1);
            em.BccW(Thumb2Emitter.COND_NE, "buf_unmap_drop");
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R7, HDR_RETIRED);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_NE, "buf_unmap_drop");

            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x34);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "buf_unmap_drop");
            em.SubW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x34);

            // syscall(SYS_futex=240, &shm->RespSeq, FUTEX_WAIT=0, observed_resp(r3), &ts_50ms, 0, 0)
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x20);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0);
            em.MovS(Thumb2Emitter.R0, 0);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 4);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 8);
            em.MovS(Thumb2Emitter.R0, SpatialShmProtocol.ARM32_SYS_FUTEX);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.R6, SpatialShmProtocol.OFF_RESP_SEQ);
            em.MovS(Thumb2Emitter.R2, SpatialShmProtocol.FUTEX_WAIT);
            // r3 already holds observed_resp!
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_SYSCALL);
            em.BW("buf_wait_resp");

            // Push 0..RespCount IAMF Temporal Units from RespBuf -> state->srcpad!
            em.Label("buf_got_resp");
            em.DmbIsh();
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_RESP_COUNT);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "buf_next_slice");
            em.CmpImm(Thumb2Emitter.R0, SpatialShmProtocol.MAX_RESP_RECORDS);
            em.BccW(Thumb2Emitter.COND_LS, "buf_cnt_ok");
            em.MovS(Thumb2Emitter.R0, SpatialShmProtocol.MAX_RESP_RECORDS);
            em.Label("buf_cnt_ok");
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x2C); // rem_recs

            // Save pcm_ptr/pcm_rem/chunk across push loop in [sp+0x88..0x90]? We have [sp+0x28] free now; reuse r4? No, keep r4=rec_ptr, push loop only needs r4=rec_ptr!
            // Save r4 (info) isn't needed anymore in BUFFER branch!
            em.MovImm32(Thumb2Emitter.R0, (uint)SpatialShmProtocol.OFF_RESP_BUF);
            em.AddReg(Thumb2Emitter.R4, Thumb2Emitter.R6, Thumb2Emitter.R0); // r4 = cur_rec ptr

            em.Label("buf_push_loop");
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x2C);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "buf_next_slice");
            em.SubW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x2C);

            // rec_len = [r4 + 0x10]
            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.R4, SpatialShmProtocol.REC_OFF_LEN);
            em.CmpImm(Thumb2Emitter.R1, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "buf_advance_rec");

            // out_buf = gst_buffer_new_allocate(0, rec_len, 0)
            em.MovS(Thumb2Emitter.R0, 0);
            em.MovS(Thumb2Emitter.R2, 0);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_BUF_NEW_ALLOC);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.SP, 0x28); // save out_buf
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.BccW(Thumb2Emitter.COND_EQ, "buf_advance_rec");

            // gst_buffer_fill(out_buf, 0, r4 + 24, rec_len)
            em.MovS(Thumb2Emitter.R1, 0);
            em.AddW(Thumb2Emitter.R2, Thumb2Emitter.R4, SpatialShmProtocol.REC_HDR_SIZE);
            em.LdrW(Thumb2Emitter.R3, Thumb2Emitter.R4, SpatialShmProtocol.REC_OFF_LEN);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_BUF_FILL);

            // Stamp pts (+0x28), dts (+0x30), duration (+0x38) on out_buf
            em.LdrW(Thumb2Emitter.R1, Thumb2Emitter.SP, 0x28); // out_buf
            em.LdrW(Thumb2Emitter.R2, Thumb2Emitter.R4, SpatialShmProtocol.REC_OFF_PTS_NS);
            em.LdrW(Thumb2Emitter.R3, Thumb2Emitter.R4, SpatialShmProtocol.REC_OFF_PTS_NS + 4);
            em.StrW(Thumb2Emitter.R2, Thumb2Emitter.R1, 0x28); // pts lo
            em.StrW(Thumb2Emitter.R3, Thumb2Emitter.R1, 0x2C); // pts hi
            em.StrW(Thumb2Emitter.R2, Thumb2Emitter.R1, 0x30); // dts lo
            em.StrW(Thumb2Emitter.R3, Thumb2Emitter.R1, 0x34); // dts hi
            em.LdrW(Thumb2Emitter.R2, Thumb2Emitter.R4, SpatialShmProtocol.REC_OFF_DUR_NS);
            em.LdrW(Thumb2Emitter.R3, Thumb2Emitter.R4, SpatialShmProtocol.REC_OFF_DUR_NS + 4);
            em.StrW(Thumb2Emitter.R2, Thumb2Emitter.R1, 0x38); // dur lo
            em.StrW(Thumb2Emitter.R3, Thumb2Emitter.R1, 0x3C); // dur hi

            // gst_pad_push(state->srcpad, out_buf) (takes ownership of out_buf!)
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R5, 8);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_PAD_PUSH);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_LAST_PUSH_FLOW);
            em.CmpImm(Thumb2Emitter.R0, 0);
            em.Bcc16(Thumb2Emitter.COND_GE, "buf_push_ok_bc");
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_PUSH_ERRORS);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_PUSH_ERRORS);
            em.Label("buf_push_ok_bc");

            // Breadcrumb: BC_STAGE_PROBE_PUSH (6) + BC_PROBE_PUSHES++
            em.MovS(Thumb2Emitter.R0, (int)SpatialShmProtocol.BC_STAGE_PROBE_PUSH);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_LAST_STAGE);
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_PROBE_PUSHES);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 1);
            em.StrW(Thumb2Emitter.R0, Thumb2Emitter.R6, SpatialShmProtocol.OFF_BC_PROBE_PUSHES);

            em.Label("buf_advance_rec");
            // r4 += 24 + Align4(rec_len)
            em.LdrW(Thumb2Emitter.R0, Thumb2Emitter.R4, SpatialShmProtocol.REC_OFF_LEN);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, 3);
            em.BicImm8(Thumb2Emitter.R0, Thumb2Emitter.R0, 3);
            em.AddW(Thumb2Emitter.R0, Thumb2Emitter.R0, SpatialShmProtocol.REC_HDR_SIZE);
            em.AddReg(Thumb2Emitter.R4, Thumb2Emitter.R4, Thumb2Emitter.R0);
            em.BW("buf_push_loop");

            em.Label("buf_next_slice");
            em.AddReg(Thumb2Emitter.R10, Thumb2Emitter.R10, Thumb2Emitter.R8);
            em.SubReg(Thumb2Emitter.R11, Thumb2Emitter.R11, Thumb2Emitter.R8);
            em.BW("buf_slice_loop");

            em.Label("buf_unmap_drop");
            em.Mov(Thumb2Emitter.R0, Thumb2Emitter.R9);
            em.AddW(Thumb2Emitter.R1, Thumb2Emitter.SP, 0x38);
            em.CallHdrFn(Thumb2Emitter.R7, HDR_FN_BUF_UNMAP);

            em.Label("probe_ret_drop");
            em.MovS(Thumb2Emitter.R0, 0); // GST_PAD_PROBE_DROP
            em.BW("probe_epilogue");

            em.Label("probe_ret_ok");
            em.MovS(Thumb2Emitter.R0, 1); // GST_PAD_PROBE_OK
            em.BW("probe_epilogue");

            em.Label("probe_ret_handled");
            em.MovS(Thumb2Emitter.R0, 4); // GST_PAD_PROBE_HANDLED

            em.Label("probe_epilogue");
            em.AddSp(0x94);
            em.PopW(0x8FF0); // pop.w {r4-r11, pc}

            byte[] codeBytes = em.FinalizeCode();
            int totalBytes = (int)codeStartRel + codeBytes.Length;
            if ((uint)totalBytes > plan.CaveMaxBytes)
                throw new InvalidOperationException($"Spatial cave ({totalBytes} B) exceeds r-xp slack ({plan.CaveMaxBytes} B)");

            byte[] cave = new byte[totalBytes];

            // Populate HDR
            uint GetSym(string name) => symVAs.TryGetValue(name, out uint v) ? v : 0u;
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_ENABLED, 4), enabled ? 1u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_INTERCEPT_ALL_SW, 4), interceptAllSw ? 1u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_RETIRED, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_IACB_LEN, 4), (uint)iacbBytes.Length);

            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_GET_FACTORY, 4),    GetSym("gst_element_get_factory"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_GET_STATIC_PAD, 4), GetSym("gst_element_get_static_pad"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_PAD_ADD_PROBE, 4),  GetSym("gst_pad_add_probe"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_PAD_PUSH, 4),       GetSym("gst_pad_push"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_EV_NEW_CAPS, 4),    GetSym("gst_event_new_caps"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_EV_PARSE_CAPS, 4),  GetSym("gst_event_parse_caps"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_CAPS_NEW_SIMP, 4),  GetSym("gst_caps_new_simple"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_CAPS_FROM_STR, 4),  GetSym("gst_caps_from_string"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_CAPS_GET_STR, 4),   GetSym("gst_caps_get_structure"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_STRUCT_GET_INT, 4), GetSym("gst_structure_get_int"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_BUF_NEW_ALLOC, 4),  GetSym("gst_buffer_new_allocate"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_BUF_FILL, 4),       GetSym("gst_buffer_fill"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_BUF_MAP, 4),        GetSym("gst_buffer_map"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_BUF_UNMAP, 4),      GetSym("gst_buffer_unmap"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_BUF_GET_TYPE, 4),   GetSym("gst_buffer_get_type"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_MINI_UNREF, 4),     GetSym("gst_mini_object_unref"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_OBJ_UNREF, 4),      GetSym("gst_object_unref"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_Q_SET_CAPS, 4),     GetSym("gst_query_set_caps_result"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_Q_SET_ACCEPT, 4),   GetSym("gst_query_set_accept_caps_result"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_G_MALLOC0, 4),      GetSym("g_malloc0"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_G_FREE, 4),         GetSym("g_free"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_PAD_PUSH_EV, 4),    GetSym("gst_pad_push_event"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_OPEN, 4),           GetSym("open"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_CLOSE, 4),          GetSym("close"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_MMAP, 4),           GetSym("mmap"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_MUNMAP, 4),         GetSym("munmap"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_SYSCALL, 4),        GetSym("syscall"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_MEMCPY, 4),         GetSym("memcpy"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_STRCMP, 4),         GetSym("strcmp"));
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_STRSTR, 4),         GetSym("strstr"));

            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_FUN_ED500, 4),      (mmfRuntimeBase + plan.FunEd500FileOffset) | 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_TARGET_CONT_VA, 4),    (mmfRuntimeBase + plan.HookContFileOffset) | 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_PROBE_FN_VA, 4),       em.GetLabelVa("SpatialPadProbe") | 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_DESTROY_FN_VA, 4),     em.GetLabelVa("SpatialProbeDestroy") | 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_GET_RESOURCE, 4),   (mmfRuntimeBase + plan.GetResourceFileOffset) | 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FALLBACK_CONT_VA, 4),  plan.FallbackContFileOffset > 0 ? ((mmfRuntimeBase + plan.FallbackContFileOffset) | 1u) : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_SRC_PROBE_FN_VA, 4),   em.GetLabelVa("SpatialSrcProbe") | 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(cave.AsSpan(HDR_FN_STRUCT_GET_NAME, 4), GetSym("gst_structure_get_name"));
            iacbBytes.CopyTo(cave, HDR_IACB_BYTES);

            // Populate STRINGS
            WriteAsciiZ(cave, STR_IDENTITY,      "identity");
            WriteAsciiZ(cave, STR_TAP_NAME,      "spatial-bridge-tap");
            WriteAsciiZ(cave, STR_OMX_DEC,       "omx_audiodec");
            WriteAsciiZ(cave, STR_OMX_NAME,      "spatial-iamf-dec");
            WriteAsciiZ(cave, STR_SINK,          "sink");
            WriteAsciiZ(cave, STR_SRC,           "src");
            WriteAsciiZ(cave, STR_SHM_PATH,      SpatialShmProtocol.DefaultShmPath);
            WriteAsciiZ(cave, STR_IAMF_MIME,     "audio/x-iamf");
            WriteAsciiZ(cave, STR_RATE,          "rate");
            WriteAsciiZ(cave, STR_CHANNELS,      "channels");
            WriteAsciiZ(cave, STR_CODEC_DATA,    "codec_data");
            WriteAsciiZ(cave, STR_FFDEC_TRUEHD,  "ffdec_truehd");
            WriteAsciiZ(cave, STR_FFDEC_DCA,     "ffdec_dca");
            WriteAsciiZ(cave, STR_IAMF_CODEC_ID, "iamf-codec-id");
            WriteAsciiZ(cave, STR_OPUS,          "opus");
            WriteAsciiZ(cave, STR_TRUEHD_MIME,   "audio/x-true-hd");
            WriteAsciiZ(cave, STR_DTS_MIME,      "audio/x-dts");
            if (!is2c)
                WriteAsciiZ(cave, STR_RAW_CAPS,  "audio/x-raw, format=(string)S16LE, layout=(string)interleaved, rate=(int)48000, channels=(int)[1,8]");

            Array.Copy(codeBytes, 0, cave, (int)codeStartRel, codeBytes.Length);

            return new SpatialCaveLayout
            {
                Arch = plan.Arch,
                CaveFileOffset = plan.CaveFileOffset,
                CodeStartRel = codeStartRel,
                HdrOffset = plan.CaveFileOffset,
                StringsOffset = plan.CaveFileOffset + STR_IDENTITY,
                HookOffset = plan.CaveFileOffset + (em.GetLabelVa("SpatialAudiobinHook") - caveVa),
                DestroyOffset = plan.CaveFileOffset + (em.GetLabelVa("SpatialProbeDestroy") - caveVa),
                ProbeOffset = plan.CaveFileOffset + (em.GetLabelVa("SpatialPadProbe") - caveVa),
                SrcProbeOffset = plan.CaveFileOffset + (em.GetLabelVa("SpatialSrcProbe") - caveVa),
                TotalBytes = totalBytes,
                CaveBytes = cave
            };
        }

        // =========================================================================
        //  Live Linux /proc/<muse_pid>/mem COW Apply, Verify & Restore (Zero Flash!)
        // =========================================================================
        public static readonly string[] RequiredRuntimeSymbols =
        {
            "gst_element_get_factory", "gst_element_get_static_pad", "gst_pad_add_probe", "gst_pad_push",
            "gst_pad_push_event", "gst_event_new_caps", "gst_event_parse_caps", "gst_caps_new_simple",
            "gst_caps_from_string", "gst_caps_get_structure", "gst_structure_get_int", "gst_structure_get_name",
            "gst_buffer_new_allocate",
            "gst_buffer_fill", "gst_buffer_map", "gst_buffer_unmap", "gst_buffer_get_type", "gst_mini_object_unref",
            "gst_object_unref", "gst_query_set_caps_result", "gst_query_set_accept_caps_result",
            "g_malloc0", "g_free", "open", "close", "mmap", "munmap", "syscall", "memcpy", "strcmp", "strstr"
        };

        public static int FindMuseServerPid()
        {
            if (!Compat.IsLinux()) return 0;
            try
            {
                foreach (string dir in Directory.EnumerateDirectories("/proc"))
                {
                    string name = Path.GetFileName(dir);
                    if (!int.TryParse(name, out int pid) || pid <= 1) continue;
                    try
                    {
                        string comm = File.ReadAllText(Path.Combine(dir, "comm")).Trim();
                        if (comm == "muse-server") return pid;
                    }
                    catch { }
                }
            }
            catch { }
            return 0;
        }

        internal static Dictionary<string, ProcMapEntry> ParseProcMapsRxpLines(IEnumerable<string> lines)
        {
            var result = new Dictionary<string, ProcMapEntry>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                if (!line.Contains(" r-xp ")) continue;
                string[] parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 6) continue;
                string[] range = parts[0].Split('-');
                if (range.Length != 2) continue;
                if (!uint.TryParse(range[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint start)) continue;
                if (!uint.TryParse(range[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint end)) continue;
                if (end <= start) continue;
                if (!uint.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint fileOff)) continue;
                string libPath = parts[parts.Length - 1];
                if (!libPath.StartsWith("/", StringComparison.Ordinal)) continue;
                string baseName = Path.GetFileName(libPath);
                if (!result.ContainsKey(baseName))
                    result[baseName] = new ProcMapEntry(start, end, fileOff, libPath);
            }
            return result;
        }

        private static Dictionary<string, ProcMapEntry> ParseProcMapsRxp(int pid)
            => ParseProcMapsRxpLines(File.ReadLines($"/proc/{pid}/maps"));

        internal static bool IsLibraryFamilyMatch(string baseName, string family)
        {
            if (string.IsNullOrEmpty(baseName)) return false;
            switch (family)
            {
                case "libgstreamer-1.0":
                    return baseName.Equals("libgstreamer-1.0.so", StringComparison.Ordinal)
                        || baseName.StartsWith("libgstreamer-1.0.so.", StringComparison.Ordinal);
                case "libglib-2.0":
                    return baseName.Equals("libglib-2.0.so", StringComparison.Ordinal)
                        || baseName.StartsWith("libglib-2.0.so.", StringComparison.Ordinal);
                case "libc":
                    // Match libc.so, libc.so.6, libc-2.30.so — NEVER libcap/libcrypt/libcapi/libcairo/libcrypto/libcynara/libcurl!
                    return baseName.Equals("libc.so", StringComparison.Ordinal)
                        || baseName.StartsWith("libc.so.", StringComparison.Ordinal)
                        || (baseName.StartsWith("libc-", StringComparison.Ordinal)
                            && baseName.Length > 8
                            && char.IsDigit(baseName[5])
                            && (baseName.EndsWith(".so", StringComparison.Ordinal) || baseName.Contains(".so.")));
                case "libpthread":
                    return baseName.Equals("libpthread.so", StringComparison.Ordinal)
                        || baseName.StartsWith("libpthread.so.", StringComparison.Ordinal)
                        || (baseName.StartsWith("libpthread-", StringComparison.Ordinal)
                            && baseName.Length > 14
                            && char.IsDigit(baseName[11])
                            && (baseName.EndsWith(".so", StringComparison.Ordinal) || baseName.Contains(".so.")));
                case "libdl":
                    return baseName.Equals("libdl.so", StringComparison.Ordinal)
                        || baseName.StartsWith("libdl.so.", StringComparison.Ordinal)
                        || (baseName.StartsWith("libdl-", StringComparison.Ordinal)
                            && baseName.Length > 9
                            && char.IsDigit(baseName[6])
                            && (baseName.EndsWith(".so", StringComparison.Ordinal) || baseName.Contains(".so.")));
                case "libmmfplayer":
                    return baseName.Equals("libmmfplayer.so", StringComparison.Ordinal)
                        || baseName.StartsWith("libmmfplayer.so.", StringComparison.Ordinal);
                default:
                    return false;
            }
        }

        internal static Dictionary<string, uint> ResolveRuntimeSymbols(
            Dictionary<string, ProcMapEntry> maps,
            Func<string, byte[]?> readFileBytes,
            out List<string> missing,
            out List<string> rejectedIfunc,
            out List<string> diagNotes,
            out Dictionary<string, byte[]> expectedFirstBytes,
            IEnumerable<string>? requestedSymbols = null)
        {
            var resolved = new Dictionary<string, uint>(StringComparer.Ordinal);
            expectedFirstBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var needed = new HashSet<string>(requestedSymbols ?? RequiredRuntimeSymbols, StringComparer.Ordinal);
            var ifuncSet = new HashSet<string>(StringComparer.Ordinal);
            diagNotes = new List<string>();

            // Deterministic priority order so glibc (libc-2.30.so / libc.so.6) always wins over weak wrappers in libpthread
            string[] searchFamilies = { "libgstreamer-1.0", "libglib-2.0", "libc", "libpthread", "libdl", "libmmfplayer" };
            var visited = new HashSet<string>(StringComparer.Ordinal);

            foreach (string family in searchFamilies)
            {
                if (needed.Count == 0) break;
                foreach (var kv in maps)
                {
                    if (!visited.Contains(kv.Key) && IsLibraryFamilyMatch(kv.Key, family))
                    {
                        visited.Add(kv.Key);
                        try
                        {
                            byte[]? bytes = readFileBytes(kv.Value.Path);
                            if (bytes == null || bytes.Length < 52) continue;
                            var elf = Elf32Mini.TryParse(bytes, out _);
                            if (elf == null) continue;
                            int libResolved = 0;
                            foreach (string sym in needed.ToArray())
                            {
                                if (!elf.DynSyms.TryGetValue(sym, out var symInfo)) continue;
                                // Fail closed on STT_GNU_IFUNC (10) — jumping directly to an IFUNC resolver would crash!
                                if (symInfo.Type == 10)
                                {
                                    ifuncSet.Add(sym);
                                    continue;
                                }
                                // Accept only STT_FUNC (2) or STT_NOTYPE (0)
                                if (symInfo.Type != 2 && symInfo.Type != 0) continue;

                                uint thumbBit = symInfo.Value & 1u;
                                uint symVaddr = symInfo.Value & ~1u;
                                // Exact prelinked & PIE load-bias formula:
                                //   symFileOff = (symVaddr - elf.RxpVAddr) + elf.RxpOffset
                                //   runtimeAddr = map.Start + (symFileOff - map.FileOff)
                                if (symVaddr < elf.RxpVAddr || symVaddr >= elf.RxpVAddr + elf.RxpFileSz)
                                    continue;
                                uint symFileOff = (symVaddr - elf.RxpVAddr) + elf.RxpOffset;
                                if (symFileOff < kv.Value.FileOff || symFileOff + 4u > (uint)bytes.Length)
                                    continue;
                                uint runtimeAddr = kv.Value.Start + (symFileOff - kv.Value.FileOff);
                                // Fail-closed bounds guard: resolved VA MUST lie strictly inside [map.Start, map.End)
                                if (runtimeAddr < kv.Value.Start || runtimeAddr >= kv.Value.End)
                                    continue;

                                resolved[sym] = runtimeAddr | thumbBit;
                                expectedFirstBytes[sym] = CopySlice(bytes, (int)symFileOff, 4);
                                needed.Remove(sym);
                                ifuncSet.Remove(sym);
                                libResolved++;
                            }
                            if (libResolved > 0)
                            {
                                diagNotes.Add($"{kv.Key}(rxp_vaddr=0x{elf.RxpVAddr:x},map=0x{kv.Value.Start:x}..0x{kv.Value.End:x},syms={libResolved})");
                            }
                        }
                        catch (Exception ex)
                        {
                            diagNotes.Add($"{kv.Key}(err={ex.GetType().Name})");
                        }
                    }
                }
            }
            missing = needed.OrderBy(s => s, StringComparer.Ordinal).ToList();
            rejectedIfunc = ifuncSet.OrderBy(s => s, StringComparer.Ordinal).ToList();
            return resolved;
        }

        private static Dictionary<string, uint> ResolveRuntimeSymbols(
            Dictionary<string, ProcMapEntry> maps,
            out List<string> missing,
            out List<string> rejectedIfunc,
            out List<string> diagNotes,
            out Dictionary<string, byte[]> expectedFirstBytes)
            => ResolveRuntimeSymbols(maps, p => File.Exists(p) ? File.ReadAllBytes(p) : null, out missing, out rejectedIfunc, out diagNotes, out expectedFirstBytes);

        public static string NormalizePatchProfile(string? profile)
        {
            string p = (profile ?? "phase2c").Trim().ToLowerInvariant();
            if (p == "phase2c") return "phase2c";
            if (p == "phase2b" || p == "full") return "full";
            if (p == "mmf-only" || p == "ff-only" || p == "mmf-no-autoplug") return p;
            return "phase2c";
        }

        public static int ExpectedPatchCountForProfile(SpatialFirmwarePlan plan, string profile)
        {
            string p = NormalizePatchProfile(profile);
            if (p == "phase2c") return plan.MmfPatches.Count + plan.FfPatches.Count;
            if (p == "ff-only") return plan.FfPatches.Count;
            if (p == "mmf-only") return plan.MmfPatches.Count;
            if (p == "mmf-no-autoplug") return plan.MmfPatches.Count(x => x.Label != "mmf_autoplug_truehd_noini") + plan.FfPatches.Count;
            return plan.MmfPatches.Count + plan.FfPatches.Count;
        }

        internal static bool IsLibraryMapped(int pid, string libPath)
        {
            if (pid <= 0 || string.IsNullOrWhiteSpace(libPath)) return false;
            var maps = ParseProcMapsRxp(pid);
            return maps.ContainsKey(Path.GetFileName(libPath));
        }

        public static SystemWideVerifyResult VerifyLiveStock()
        {
            var res = new SystemWideVerifyResult();
            if (!Compat.IsLinux())
            {
                res.Message = "non-linux-host";
                return res;
            }
            if (!File.Exists(LIB_MMF))
            {
                res.Message = "missing-system-libs";
                return res;
            }
            byte[] mmfBytes = File.ReadAllBytes(LIB_MMF);
            byte[] ffBytes = File.Exists(LIB_FF) ? File.ReadAllBytes(LIB_FF) : Array.Empty<byte>();
            var plan2c = DiscoverFromBuffers(mmfBytes, ffBytes, arch: ARCH_PHASE2C);
            var plan2b = ffBytes.Length > 0 ? DiscoverFromBuffers(mmfBytes, ffBytes, arch: ARCH_PHASE2B) : null;
            var primaryPlan = plan2c.Ok ? plan2c : (plan2b ?? plan2c);
            res.FirmwareId = primaryPlan.FirmwareId;
            res.MmfSha256 = primaryPlan.MmfSha256;
            res.FfSha256 = primaryPlan.FfSha256;
            res.OtaSupported = primaryPlan.Ok;
            res.MusePid = FindMuseServerPid();
            if (!primaryPlan.Ok)
            {
                res.Message = $"ota-unsupported:{primaryPlan.Error}";
                return res;
            }
            if (res.MusePid <= 0)
            {
                res.Ok = true;
                res.IsStock = true;
                res.Message = "muse-server-not-running";
                return res;
            }
            var maps = ParseProcMapsRxp(res.MusePid);
            if (!maps.TryGetValue(Path.GetFileName(LIB_MMF), out var mmfMap))
            {
                res.Ok = true;
                res.IsStock = true;
                res.Message = "libmmfplayer-not-mapped";
                return res;
            }
            int fd = open($"/proc/{res.MusePid}/mem", O_RDONLY | O_CLOEXEC);
            if (fd < 0)
            {
                res.Message = $"open-proc-mem-failed(errno={Marshal.GetLastWin32Error()})";
                return res;
            }
            try
            {
                bool anyPatched = false;
                bool allStock = true;
                bool anyUnknown = false;
                string patchedTag = "";

                if (plan2c.Ok)
                {
                    byte[] cur2c = new byte[4];
                    if (!ReadMem(fd, mmfMap.BaseVa + plan2c.HookSiteFileOffset, cur2c))
                    {
                        res.Message = "pread64-failed";
                        return res;
                    }
                    var hp2c = plan2c.MmfPatches.First(p => p.Label == "mmf_hook_spatial");
                    if (cur2c.AsSpan().SequenceEqual(hp2c.Replacement)) { anyPatched = true; allStock = false; patchedTag = "phase2c"; }
                    else if (!cur2c.AsSpan().SequenceEqual(hp2c.Expected)) { allStock = false; anyUnknown = true; }
                }

                if (plan2b != null && plan2b.Ok)
                {
                    byte[] cur2b = new byte[4];
                    if (!ReadMem(fd, mmfMap.BaseVa + plan2b.HookSiteFileOffset, cur2b))
                    {
                        res.Message = "pread64-failed";
                        return res;
                    }
                    var hp2b = plan2b.MmfPatches.First(p => p.Label == "mmf_hook_spatial");
                    if (cur2b.AsSpan().SequenceEqual(hp2b.Replacement)) { anyPatched = true; allStock = false; patchedTag = string.IsNullOrEmpty(patchedTag) ? "phase2b" : patchedTag + "+phase2b"; }
                    else if (!cur2b.AsSpan().SequenceEqual(hp2b.Expected)) { allStock = false; anyUnknown = true; }
                }

                // Also verify libgstffmpeg.so demuxer/codec-unlock sites whenever libgstffmpeg.so is mapped in muse-server
                // so VerifyLiveStock never falsely reports "stock-clean" if FFmpeg sites remain patched or modified.
                var ffCheckPlan = (plan2c.Ok && plan2c.FfPatches.Count > 0) ? plan2c : plan2b;
                if (ffCheckPlan != null && ffCheckPlan.Ok && ffCheckPlan.FfPatches.Count > 0
                    && maps.TryGetValue(Path.GetFileName(LIB_FF), out var ffMap))
                {
                    bool ffPatched = false;
                    foreach (var p in ffCheckPlan.FfPatches)
                    {
                        byte[] curFf = new byte[p.Expected.Length];
                        if (!ReadMem(fd, ffMap.BaseVa + p.FileOffset, curFf))
                        {
                            res.Message = "pread64-failed";
                            return res;
                        }
                        if (curFf.AsSpan().SequenceEqual(p.Replacement)) { anyPatched = true; allStock = false; ffPatched = true; }
                        else if (!curFf.AsSpan().SequenceEqual(p.Expected)) { allStock = false; anyUnknown = true; }
                    }
                    if (ffPatched)
                        patchedTag = string.IsNullOrEmpty(patchedTag) ? "ff" : patchedTag + "+ff";
                }

                res.IsStock = allStock && !anyPatched && !anyUnknown;
                res.IsPatched = anyPatched && !anyUnknown;
                res.Ok = res.IsStock || res.IsPatched;
                res.Message = res.IsPatched ? $"patched-active({patchedTag})" : (res.IsStock ? "stock-clean" : "unknown-bytes-at-hook");
                return res;
            }
            finally { close(fd); }
        }

        public static SystemWidePatchResult ApplyLive(byte[] iacbBytes, bool interceptAllSw = false, string patchProfile = "phase2c")
        {
            string normProfile = NormalizePatchProfile(patchProfile);
            string arch = ResolveArchForProfile(normProfile);
            bool needFf = normProfile != "mmf-only";
            var res = new SystemWidePatchResult { PatchProfile = normProfile };
            if (!Compat.IsLinux()) { res.Message = "linux-only"; return res; }
            if (!File.Exists(LIB_MMF) || (needFf && !File.Exists(LIB_FF))) { res.Message = "missing-system-libs"; return res; }

            byte[] mmfBytes = File.ReadAllBytes(LIB_MMF);
            byte[] ffBytes = File.Exists(LIB_FF) ? File.ReadAllBytes(LIB_FF) : Array.Empty<byte>();
            var plan = DiscoverFromBuffers(mmfBytes, ffBytes, arch: arch);
            res.FirmwareId = plan.FirmwareId;
            res.DiscoveryMode = plan.DiscoveryMode;
            if (!plan.Ok)
            {
                res.OtaBlocked = true;
                res.Message = $"ota-fail-closed:{plan.Error}";
                return res;
            }
            res.ExpectedPatches = ExpectedPatchCountForProfile(plan, normProfile);

            int pid = FindMuseServerPid();
            res.MusePid = pid;
            if (pid <= 0) { res.Message = "muse-server-not-found"; return res; }

            var maps = ParseProcMapsRxp(pid);
            if (!maps.TryGetValue(Path.GetFileName(LIB_MMF), out var mmfMap))
            { res.Message = "libmmfplayer-not-mapped-in-muse-server"; return res; }

            bool applyMmf = normProfile != "ff-only";
            bool applyFf = normProfile != "mmf-only";
            bool skipAutoplug = normProfile == "mmf-no-autoplug";

            var symVAs = ResolveRuntimeSymbols(maps, out var missingSyms, out var rejectedIfunc, out var diagNotes, out var symExpectedBytes);
            HelperLogger.Info($"ApplyLive pid={pid} fw={plan.FirmwareId} arch={arch} mode={plan.DiscoveryMode} profile={normProfile} libs=[{string.Join("; ", diagNotes)}] resolved={symVAs.Count}/{RequiredRuntimeSymbols.Length}");
            if (applyMmf && rejectedIfunc.Count > 0)
            {
                res.OtaBlocked = true;
                res.Message = "ifunc-runtime-symbols-unsupported:" + string.Join(",", rejectedIfunc);
                HelperLogger.Warn("ApplyLive blocked: " + res.Message);
                return res;
            }
            if (applyMmf && missingSyms.Count > 0)
            {
                res.OtaBlocked = true;
                res.Message = "missing-runtime-symbols:" + string.Join(",", missingSyms);
                HelperLogger.Warn("ApplyLive blocked: " + res.Message);
                return res;
            }

            SpatialCaveLayout? cave = applyMmf
                ? BuildSpatialCave(plan, mmfMap.BaseVa, symVAs, iacbBytes, enabled: true, interceptAllSw: interceptAllSw)
                : null;
            res.CaveBytes = cave?.TotalBytes ?? 0;

            int fd = open($"/proc/{pid}/mem", O_RDWR | O_CLOEXEC);
            if (fd < 0)
            {
                res.Message = $"open-proc-mem-rw-failed(errno={Marshal.GetLastWin32Error()})";
                HelperLogger.Error("ApplyLive: " + res.Message);
                return res;
            }
            try
            {
                // Pre-write fail-closed sanity check: compare first 4 bytes at EVERY resolved runtime symbol VA
                // in live /proc/<pid>/mem against the on-disk ELF bytes before writing a single byte!
                if (applyMmf)
                {
                    byte[] liveFirst4 = new byte[4];
                    foreach (var kv in symVAs)
                    {
                        uint addr = kv.Value & ~1u;
                        if (!ReadMem(fd, addr, liveFirst4) || !symExpectedBytes.TryGetValue(kv.Key, out byte[]? exp4) || !liveFirst4.AsSpan().SequenceEqual(exp4))
                        {
                            res.OtaBlocked = true;
                            res.Message = $"runtime-symbol-mem-mismatch:{kv.Key}@0x{addr:x8}";
                            HelperLogger.Warn("ApplyLive blocked: " + res.Message);
                            return res;
                        }
                    }
                    HelperLogger.Info($"ApplyLive pre-write /proc/{pid}/mem first-4B cross-check OK ({symVAs.Count}/{symVAs.Count} symbols verified)");
                }

                int applied = 0;
                if (applyMmf && cave != null)
                {
                    // Step 1: Write single-page r-xp cave BEFORE installing hook branch (idempotent: skip live overwrite if already identical).
                    byte[] existingCave = new byte[cave.CaveBytes.Length];
                    bool caveAlreadyIdentical = ReadMem(fd, mmfMap.BaseVa + cave.CaveFileOffset, existingCave)
                        && existingCave.AsSpan().SequenceEqual(cave.CaveBytes);
                    if (!caveAlreadyIdentical && !WriteMem(fd, mmfMap.BaseVa + cave.CaveFileOffset, cave.CaveBytes))
                    { res.Message = "write-cave-failed"; HelperLogger.Error("ApplyLive: " + res.Message); return res; }

                    // Step 2: Apply libmmfplayer.so patches (with strict expected-or-already-patched guard)
                    foreach (var p in plan.MmfPatches)
                    {
                        if (skipAutoplug && p.Label == "mmf_autoplug_truehd_noini") continue;
                        if (!ApplyOnePatch(fd, mmfMap.BaseVa + p.FileOffset, p.Expected, p.Replacement, out string perr))
                        { res.OtaBlocked = true; res.Message = $"mmf-patch-mismatch:{p.Label}:{perr}"; HelperLogger.Warn("ApplyLive: " + res.Message); return res; }
                        applied++;
                    }
                }

                // Step 3: Apply libgstffmpeg.so demuxer/codec-unlock patches if already mapped (Phase 2c + Phase 2b; watcher retries on lazy dlopen)
                if (applyFf && maps.TryGetValue(Path.GetFileName(LIB_FF), out var ffMap))
                {
                    foreach (var p in plan.FfPatches)
                    {
                        if (!ApplyOnePatch(fd, ffMap.BaseVa + p.FileOffset, p.Expected, p.Replacement, out string perr))
                        { res.OtaBlocked = true; res.Message = $"ff-patch-mismatch:{p.Label}:{perr}"; HelperLogger.Warn("ApplyLive: " + res.Message); return res; }
                        applied++;
                    }
                }

                res.Ok = true;
                res.AppliedPatches = applied;
                res.Message = $"applied({applied}/{res.ExpectedPatches} patches, arch={arch}, profile={normProfile}, cave={res.CaveBytes}B, pid={pid})";
                HelperLogger.Info("ApplyLive OK: " + res.Message);
                return res;
            }
            finally { close(fd); }
        }

        public static SystemWidePatchResult RestoreLiveToStock()
        {
            var res = new SystemWidePatchResult();
            if (!Compat.IsLinux()) { res.Message = "linux-only"; return res; }
            if (!File.Exists(LIB_MMF)) { res.Ok = true; res.Message = "no-libs"; return res; }

            byte[] mmfBytes = File.ReadAllBytes(LIB_MMF);
            byte[] ffBytes = File.Exists(LIB_FF) ? File.ReadAllBytes(LIB_FF) : Array.Empty<byte>();
            var plan2c = DiscoverFromBuffers(mmfBytes, ffBytes, arch: ARCH_PHASE2C);
            var plan2b = ffBytes.Length > 0 ? DiscoverFromBuffers(mmfBytes, ffBytes, arch: ARCH_PHASE2B) : null;
            var primaryPlan = plan2c.Ok ? plan2c : (plan2b ?? plan2c);
            res.FirmwareId = primaryPlan.FirmwareId;
            if (!primaryPlan.Ok) { res.Message = $"plan-unavailable:{primaryPlan.Error}"; return res; }

            int pid = FindMuseServerPid();
            res.MusePid = pid;
            if (pid <= 0) { res.Ok = true; res.Message = "muse-server-not-running"; return res; }

            var maps = ParseProcMapsRxp(pid);
            int fd = open($"/proc/{pid}/mem", O_RDWR | O_CLOEXEC);
            if (fd < 0) { res.Message = $"open-proc-mem-rw-failed(errno={Marshal.GetLastWin32Error()})"; return res; }
            try
            {
                int restored = 0;
                if (maps.TryGetValue(Path.GetFileName(LIB_MMF), out var mmfMap))
                {
                    // Step 1: Retire active probes first (HDR_ENABLED=0, HDR_RETIRED=1)
                    byte[] retireHdr = new byte[12];
                    BinaryPrimitives.WriteUInt32LittleEndian(retireHdr.AsSpan(HDR_ENABLED, 4), 0u);
                    BinaryPrimitives.WriteUInt32LittleEndian(retireHdr.AsSpan(HDR_RETIRED, 4), 1u);
                    WriteMem(fd, mmfMap.BaseVa + primaryPlan.CaveFileOffset, retireHdr);

                    // Step 2: Restore ALL Phase 2c and Phase 2b libmmfplayer patch sites in reverse order (hooks first!), deduplicated by offset
                    var restoredOffsets = new HashSet<uint>();
                    var plansToRestore = new List<SpatialFirmwarePlan>();
                    if (plan2c.Ok) plansToRestore.Add(plan2c);
                    if (plan2b != null && plan2b.Ok) plansToRestore.Add(plan2b);
                    foreach (var pl in plansToRestore)
                    {
                        for (int i = pl.MmfPatches.Count - 1; i >= 0; i--)
                        {
                            var p = pl.MmfPatches[i];
                            if (!restoredOffsets.Add(p.FileOffset)) continue;
                            if (WriteMem(fd, mmfMap.BaseVa + p.FileOffset, p.Expected)) restored++;
                        }
                    }
                }
                var ffRestorePlan = (plan2c.Ok && plan2c.FfPatches.Count > 0) ? plan2c : plan2b;
                if (ffRestorePlan != null && ffRestorePlan.Ok && maps.TryGetValue(Path.GetFileName(LIB_FF), out var ffMap))
                {
                    var restoredFfOffsets = new HashSet<uint>();
                    foreach (var p in ffRestorePlan.FfPatches)
                    {
                        if (!restoredFfOffsets.Add(p.FileOffset)) continue;
                        if (WriteMem(fd, ffMap.BaseVa + p.FileOffset, p.Expected)) restored++;
                    }
                }
                res.Ok = true;
                res.AppliedPatches = restored;
                res.Message = $"restored-stock({restored} sites, pid={pid})";
                HelperLogger.Info("RestoreLiveToStock OK: " + res.Message);
                return res;
            }
            finally { close(fd); }
        }

        private static bool ApplyOnePatch(int fd, uint addr, byte[] expected, byte[] replacement, out string err)
        {
            err = "";
            byte[] cur = new byte[expected.Length];
            if (!ReadMem(fd, addr, cur)) { err = "pread64-failed"; return false; }
            if (cur.AsSpan().SequenceEqual(replacement)) return true; // idempotent
            if (!cur.AsSpan().SequenceEqual(expected))
            {
                err = $"expected={BitConverter.ToString(expected).Replace("-", "")},got={BitConverter.ToString(cur).Replace("-", "")}";
                return false;
            }
            if (!WriteMem(fd, addr, replacement)) { err = "pwrite64-failed"; return false; }
            return true;
        }

        private static bool ReadMem(int fd, uint addr, byte[] buf)
        {
            fixed (byte* p = buf)
            {
                int total = 0;
                while (total < buf.Length)
                {
                    long n = pread64(fd, p + total, (IntPtr)(buf.Length - total), (long)addr + total).ToInt64();
                    if (n <= 0) return false;
                    total += (int)n;
                }
            }
            return true;
        }

        private static bool WriteMem(int fd, uint addr, byte[] buf)
        {
            fixed (byte* p = buf)
            {
                int total = 0;
                while (total < buf.Length)
                {
                    long n = pwrite64(fd, p + total, (IntPtr)(buf.Length - total), (long)addr + total).ToInt64();
                    if (n <= 0) return false;
                    total += (int)n;
                }
            }
            return true;
        }

        // =========================================================================
        //  Helpers
        // =========================================================================
        public static string Sha256Hex(byte[] data)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(data);
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static List<int> FindAll(byte[] data, byte[] needle, int start, int end, int step)
        {
            var hits = new List<int>();
            int limit = Math.Min(end, data.Length) - needle.Length;
            for (int i = Math.Max(0, start); i <= limit; i += step)
            {
                if (SliceEq(data, i, needle)) hits.Add(i);
            }
            return hits;
        }

        private static bool SliceEq(byte[] data, int off, byte[] pat)
        {
            if (off < 0 || off + pat.Length > data.Length) return false;
            for (int i = 0; i < pat.Length; i++)
                if (data[off + i] != pat[i]) return false;
            return true;
        }

        private static byte[] CopySlice(byte[] data, int off, int len)
        {
            byte[] res = new byte[len];
            Buffer.BlockCopy(data, off, res, 0, len);
            return res;
        }

        private static void WriteAsciiZ(byte[] dst, int off, string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            Buffer.BlockCopy(b, 0, dst, off, b.Length);
            dst[off + b.Length] = 0;
        }
    }
}
