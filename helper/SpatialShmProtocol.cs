using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SpatialBridge
{
    /// <summary>
    /// Binary shared-memory RPC protocol between muse-server (SpatialPadProbe in libmmfplayer.so)
    /// and the .NET SpatialShmSidecar process via /dev/shm/vetro_spatial_shm (256 KiB RAM-only).
    /// All multi-byte integers are little-endian (ARM32/x86_64).
    /// </summary>
    public static unsafe class SpatialShmProtocol
    {
        public const string DefaultShmPath = "/dev/shm/vetro_spatial_shm";
        public const uint MagicValue = 0x56535032u; // "VSP2"
        public const uint ProtocolVersion = 1u;
        public const int TotalSize = 262144;        // 256 KiB (0x40000)

        // Header field offsets (0x0000 .. 0x00FF)
        public const int OFF_MAGIC           = 0x00;
        public const int OFF_VERSION         = 0x04;
        public const int OFF_SIDECAR_READY   = 0x08;
        public const int OFF_SIDECAR_PID     = 0x0C;
        public const int OFF_REQ_SEQ         = 0x10;
        public const int OFF_RESP_SEQ        = 0x14;
        public const int OFF_STREAM_GEN      = 0x18;
        public const int OFF_FLUSH_GEN       = 0x1C;
        public const int OFF_IN_RATE         = 0x20;
        public const int OFF_IN_CHANNELS     = 0x24;
        public const int OFF_REQ_PCM_BYTES   = 0x28;
        public const int OFF_REQ_FLAGS       = 0x2C;
        public const int OFF_REQ_PTS_NS      = 0x30; // uint64
        public const int OFF_RESP_COUNT      = 0x38;
        public const int OFF_RESP_STATUS     = 0x3C;
        public const int OFF_TOTAL_FRAMES_IN = 0x40; // uint64
        public const int OFF_TOTAL_TUS_OUT   = 0x48; // uint64
        public const int OFF_HEARTBEAT_MS    = 0x50; // uint64
        public const int OFF_UPMIX_MODE      = 0x58;
        public const int OFF_BITRATE_KBPS    = 0x5C;
        public const int OFF_PRESKIP_SAMPLES = 0x60;
        public const int OFF_IACB_LEN        = 0x64;
        public const int OFF_IACB_BYTES      = 0x68; // up to 160 bytes -> 0x108
        public const int MAX_IACB_BYTES      = 160;
        public const int OFF_IN_CODEC        = 0x108; // uint32: 0=PCM_S16LE (Phase 2b), 1=TRUEHD_ES (Phase 2c), 2=DTS_ES (Phase 2c)

        public const uint CODEC_PCM_S16LE    = 0u;
        public const uint CODEC_TRUEHD_ES    = 1u;
        public const uint CODEC_DTS_ES       = 2u;

        public static string CodecCodeToName(uint code) => code switch
        {
            CODEC_TRUEHD_ES => "truehd-es",
            CODEC_DTS_ES => "dts-es",
            _ => "pcm-s16le"
        };

        // Diagnostic breadcrumbs written by cave (SpatialAudiobinHook + SpatialSrcProbe + SpatialPadProbe + SpatialOmxSrcProbe) in 0x120..0x157
        public const int OFF_BC_LAST_STAGE      = 0x120;
        public const int OFF_BC_HOOK_ENTER      = 0x124;
        public const int OFF_BC_HOOK_ATTACH     = 0x128;
        public const int OFF_BC_PROBE_CAPS      = 0x12C;
        public const int OFF_BC_PROBE_BUFFERS   = 0x130;
        public const int OFF_BC_PROBE_PUSHES    = 0x134;
        public const int OFF_BC_SRC_QUERIES     = 0x138;
        public const int OFF_BC_GET_RES_RET     = 0x13C; // int32: __mmplayer_get_resource(player, omx_audiodec, iamf_caps) return (-1 = not called)
        public const int OFF_BC_CAPS_PUSH_RET   = 0x140; // int32: gst_pad_push_event(identity:src, CAPS) return (-1 = not called, 0 = FALSE, 1 = TRUE)
        public const int OFF_BC_LAST_PUSH_FLOW  = 0x144; // int32: last gst_pad_push(identity:src, out_buf) GstFlowReturn (0x7FFFFFFF = not called, 0 = OK, <0 = error)
        public const int OFF_BC_PUSH_ERRORS     = 0x148; // uint32: count of gst_pad_push() calls returning < 0
        public const int OFF_BC_OMX_SRC_CAPS    = 0x14C; // uint32: GST_EVENT_CAPS count observed on omx_audiodec:src
        public const int OFF_BC_OMX_SRC_BUFS    = 0x150; // uint32: GstBuffer count observed on omx_audiodec:src
        public const int OFF_BC_OMX_SRC_LAST_EV = 0x154; // uint32: last GstEventType observed on omx_audiodec:src

        public const uint BC_STAGE_NONE         = 0u;
        public const uint BC_STAGE_HOOK_ENTER   = 1u;
        public const uint BC_STAGE_HOOK_ATTACH  = 2u;
        public const uint BC_STAGE_PROBE_QUERY  = 3u;
        public const uint BC_STAGE_PROBE_CAPS   = 4u;
        public const uint BC_STAGE_PROBE_BUF    = 5u;
        public const uint BC_STAGE_PROBE_PUSH   = 6u;
        public const uint BC_STAGE_PROBE_FLUSH  = 7u;
        public const uint BC_STAGE_SRC_QUERY    = 8u;
        public const uint BC_STAGE_GET_RESOURCE = 9u;
        public const uint BC_STAGE_OMX_SRC_CAPS = 10u;
        public const uint BC_STAGE_OMX_SRC_BUF  = 11u;

        public static string BreadcrumbStageName(uint stage) => stage switch
        {
            BC_STAGE_HOOK_ENTER => "hook-enter",
            BC_STAGE_HOOK_ATTACH => "hook-attached",
            BC_STAGE_PROBE_QUERY => "probe-query",
            BC_STAGE_PROBE_CAPS => "probe-caps-iamf",
            BC_STAGE_PROBE_BUF => "probe-buffer-in",
            BC_STAGE_PROBE_PUSH => "probe-iamf-pushed",
            BC_STAGE_PROBE_FLUSH => "probe-flush",
            BC_STAGE_SRC_QUERY => "src-query-iamf",
            BC_STAGE_GET_RESOURCE => "get-resource-rm",
            BC_STAGE_OMX_SRC_CAPS => "omx-src-caps",
            BC_STAGE_OMX_SRC_BUF => "omx-src-buffer",
            _ => "none"
        };

        // Request / Response payload regions
        public const int OFF_REQ_BUF         = 0x0200;
        public const int MAX_REQ_PCM_BYTES   = 0x10000; // 64 KiB
        public const int OFF_RESP_BUF        = 0x10200;
        public const int MAX_RESP_BUF_BYTES  = TotalSize - OFF_RESP_BUF; // 196 096 B
        public const int MAX_RESP_RECORDS    = 16;

        // Response record header (24 bytes, followed by PayloadLen bytes, 4-byte aligned)
        public const int REC_HDR_SIZE        = 24;
        public const int REC_OFF_PTS_NS      = 0x00; // uint64
        public const int REC_OFF_DUR_NS      = 0x08; // uint64
        public const int REC_OFF_LEN         = 0x10; // uint32
        public const int REC_OFF_RESERVED    = 0x14; // uint32

        public const ulong GST_CLOCK_TIME_NONE = ulong.MaxValue;
        public const ulong IAMF_FRAME_DUR_NS   = 20_000_000UL; // 960 / 48000 = 20 ms

        public const uint FLAG_HAS_PTS     = 1u << 0;
        public const uint FLAG_FLUSH_DRAIN = 1u << 1;

        public const uint UPMIX_ELEVATE_SURROUNDS = 0u;
        public const uint UPMIX_REAR_TO_HEIGHT    = 1u;
        public const uint UPMIX_DIRECT            = 2u;
        public const uint UPMIX_DIFFUSE_HEIGHT    = 3u;
        public const uint UPMIX_PURIST_510        = 4u;
        public const uint UPMIX_NATIVE_710_IAMF   = 5u;

        // ARM32/x86_64 Linux shared futex constants
        // Note: __NR_futex is 240 on ARM32 EABI and 202 on x86_64 (never use FUTEX_PRIVATE_FLAG across processes!)
        public const int ARM32_SYS_FUTEX = 240;
        public const int X64_SYS_FUTEX   = 202;
        public const int FUTEX_WAIT      = 0;
        public const int FUTEX_WAKE      = 1;

        public static uint UpmixModeToCode(string? mode)
        {
            string m = (mode ?? "diffuse-height").Trim().ToLowerInvariant();
            if (m == "purist-510") return UPMIX_PURIST_510;
            if (m == "native-710-iamf") return UPMIX_NATIVE_710_IAMF;
            if (m == "elevate-surrounds") return UPMIX_ELEVATE_SURROUNDS;
            if (m == "rear-to-height") return UPMIX_REAR_TO_HEIGHT;
            if (m == "direct") return UPMIX_DIRECT;
            return UPMIX_DIFFUSE_HEIGHT;
        }

        public static string CodeToUpmixMode(uint code) => code switch
        {
            UPMIX_ELEVATE_SURROUNDS => "elevate-surrounds",
            UPMIX_REAR_TO_HEIGHT => "rear-to-height",
            UPMIX_DIRECT => "direct",
            UPMIX_PURIST_510 => "purist-510",
            UPMIX_NATIVE_710_IAMF => "native-710-iamf",
            _ => "diffuse-height"
        };

        public static void InitializeHeader(
            Span<byte> shm,
            int sidecarPid,
            int bitrateKbps,
            string upmixMode,
            int preSkipSamples,
            ReadOnlySpan<byte> iacbBytes)
        {
            if (shm.Length < TotalSize)
                throw new ArgumentException($"SHM buffer must be >= {TotalSize} bytes");
            shm.Slice(0, OFF_REQ_BUF).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_MAGIC, 4), MagicValue);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_VERSION, 4), ProtocolVersion);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_SIDECAR_READY, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_SIDECAR_PID, 4), (uint)Math.Max(0, sidecarPid));
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_IN_RATE, 4), 48000u);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_IN_CHANNELS, 4), 8u);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_UPMIX_MODE, 4), UpmixModeToCode(upmixMode));
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_BITRATE_KBPS, 4), (uint)Math.Clamp(bitrateKbps, 192, 1024));
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_PRESKIP_SAMPLES, 4), (uint)Math.Max(0, preSkipSamples));
            int iacbCopy = Math.Min(iacbBytes.Length, MAX_IACB_BYTES);
            BinaryPrimitives.WriteUInt32LittleEndian(shm.Slice(OFF_IACB_LEN, 4), (uint)iacbCopy);
            if (iacbCopy > 0) iacbBytes.Slice(0, iacbCopy).CopyTo(shm.Slice(OFF_IACB_BYTES, iacbCopy));
            BinaryPrimitives.WriteInt32LittleEndian(shm.Slice(OFF_BC_GET_RES_RET, 4), -1);
            BinaryPrimitives.WriteInt32LittleEndian(shm.Slice(OFF_BC_CAPS_PUSH_RET, 4), -1);
            BinaryPrimitives.WriteInt32LittleEndian(shm.Slice(OFF_BC_LAST_PUSH_FLOW, 4), int.MaxValue);
            BinaryPrimitives.WriteUInt64LittleEndian(shm.Slice(OFF_HEARTBEAT_MS, 8), (ulong)Compat.MonotonicMs());
        }

        public static int Align4(int n) => (n + 3) & ~3;

        // Linux native mmap/futex P/Invoke for live TV operation
        private const int O_CREAT   = 0x40;
        private const int O_RDWR    = 0x02;
        private const int O_CLOEXEC = 0x80000;
        private const int PROT_RW   = 0x03;
        private const int MAP_SHARED = 0x01;

        [StructLayout(LayoutKind.Sequential)]
        private struct Timespec32
        {
            public int tv_sec;
            public int tv_nsec;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Timespec64
        {
            public long tv_sec;
            public long tv_nsec;
        }

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);

        [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
        private static extern int NativeChmod([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

        [DllImport("libc", EntryPoint = "ftruncate", SetLastError = true)]
        private static extern int NativeFtruncate(int fd, IntPtr length);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int NativeClose(int fd);

        [DllImport("libc", EntryPoint = "unlink", SetLastError = true)]
        private static extern int NativeUnlink([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport("libc", EntryPoint = "mmap", SetLastError = true)]
        private static extern IntPtr NativeMmap(IntPtr addr, IntPtr length, int prot, int flags, int fd, IntPtr offset);

        [DllImport("libc", EntryPoint = "munmap", SetLastError = true)]
        private static extern int NativeMunmap(IntPtr addr, IntPtr length);

        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern int NativeSyscallFutex(int sysno, void* uaddr, int op, uint val, void* timeout, void* uaddr2, uint val3);

        public static int LinuxFutexSysno => RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? X64_SYS_FUTEX
            : ARM32_SYS_FUTEX;

        public static void FutexWait(uint* uaddr, uint expectedVal, int timeoutMs)
        {
            if (!Compat.IsLinux() || uaddr == null) return;
            int sec = timeoutMs / 1000;
            int nsec = (timeoutMs % 1000) * 1_000_000;
            if (IntPtr.Size == 4)
            {
                Timespec32 ts = new Timespec32 { tv_sec = sec, tv_nsec = nsec };
                NativeSyscallFutex(LinuxFutexSysno, uaddr, FUTEX_WAIT, expectedVal, &ts, null, 0);
            }
            else
            {
                Timespec64 ts = new Timespec64 { tv_sec = sec, tv_nsec = nsec };
                NativeSyscallFutex(LinuxFutexSysno, uaddr, FUTEX_WAIT, expectedVal, &ts, null, 0);
            }
        }

        public static void FutexWake(uint* uaddr, uint count = 1u)
        {
            if (!Compat.IsLinux() || uaddr == null) return;
            NativeSyscallFutex(LinuxFutexSysno, uaddr, FUTEX_WAKE, count, null, null, 0);
        }

        public sealed class MappedShmRegion : IDisposable
        {
            private IntPtr _ptr;
            private readonly int _size;
            private readonly string _path;
            private readonly bool _unlinkOnDispose;
            private bool _disposed;

            public byte* Pointer => (byte*)_ptr;
            public int Size => _size;
            public string Path => _path;
            public Span<byte> AsSpan() => _ptr == IntPtr.Zero ? Span<byte>.Empty : new Span<byte>((void*)_ptr, _size);

            private MappedShmRegion(IntPtr ptr, int size, string path, bool unlinkOnDispose)
            {
                _ptr = ptr;
                _size = size;
                _path = path;
                _unlinkOnDispose = unlinkOnDispose;
            }

            public static MappedShmRegion CreateOrOpenLinux(string path, int size = TotalSize, bool unlinkOnDispose = true)
            {
                if (!Compat.IsLinux())
                    throw new PlatformNotSupportedException("POSIX mmap /dev/shm is Linux-only");
                int fd = NativeOpen(path, O_CREAT | O_RDWR | O_CLOEXEC, 0x1B6 /* 0666 */);
                if (fd < 0)
                    throw new InvalidOperationException($"open({path}) failed errno={Marshal.GetLastWin32Error()}");
                try
                {
                    NativeChmod(path, 0x1B6 /* 0666 so muse-server can open O_RDWR */);
                    if (NativeFtruncate(fd, (IntPtr)size) != 0)
                        throw new InvalidOperationException($"ftruncate({path}, {size}) failed errno={Marshal.GetLastWin32Error()}");
                    IntPtr p = NativeMmap(IntPtr.Zero, (IntPtr)size, PROT_RW, MAP_SHARED, fd, IntPtr.Zero);
                    if (p == IntPtr.Zero || p == new IntPtr(-1))
                        throw new InvalidOperationException($"mmap({path}) failed errno={Marshal.GetLastWin32Error()}");
                    return new MappedShmRegion(p, size, path, unlinkOnDispose);
                }
                finally
                {
                    NativeClose(fd);
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (_ptr != IntPtr.Zero)
                {
                    try
                    {
                        uint* ready = (uint*)((byte*)_ptr + OFF_SIDECAR_READY);
                        *ready = 0u;
                        System.Threading.Thread.MemoryBarrier();
                        FutexWake((uint*)((byte*)_ptr + OFF_RESP_SEQ), 4u);
                    }
                    catch { }
                    try { NativeMunmap(_ptr, (IntPtr)_size); } catch { }
                    _ptr = IntPtr.Zero;
                }
                if (_unlinkOnDispose && Compat.IsLinux())
                {
                    try { NativeUnlink(_path); } catch { }
                }
            }
        }
    }
}
