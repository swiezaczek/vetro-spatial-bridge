using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace SpatialBridge
{
    internal interface IAlsaControlBackend
    {
        string BackendName { get; }
        bool TryReadInt(string controlName, out int value, out string? error);
        bool TryWriteInt(string controlName, int value, out string? error);
    }

    /// <summary>
    /// Zero-kmod Linux ALSA Card 0 kcontrol backend for Samsung S95H ("iamf watermark enable").
    /// Primary: /usr/lib/libasound.so.2 (ABI-agnostic across armv7l / aarch64 / x86_64).
    /// Fallback: direct /dev/snd/controlC0 ioctl (SNDRV_CTL_IOCTL_ELEM_READ / ELEM_WRITE).
    /// Never spawns shell processes and strictly bounds writes to {0, 1}.
    /// </summary>
    internal sealed unsafe class LinuxAlsaControlBackend : IAlsaControlBackend
    {
        public const string ControlDevicePath = "/dev/snd/controlC0";
        private const int SNDRV_CTL_ELEM_IFACE_MIXER = 2;
        private const int O_RDWR = 0x02;
        private const int O_CLOEXEC = 0x80000;

        // Linux ioctl numbers for struct snd_ctl_elem_value:
        // ARMv7 EABI (32-bit, alignof(int64)=8): sizeof = 712 (0x2C8) -> _IOWR('U', 0x12/0x13, 712)
        // 64-bit (x86_64 / aarch64):             sizeof = 1224 (0x4C8) -> _IOWR('U', 0x12/0x13, 1224)
        private const uint SNDRV_CTL_IOCTL_ELEM_READ_32  = 0xC2C85512u;
        private const uint SNDRV_CTL_IOCTL_ELEM_WRITE_32 = 0xC2C85513u;
        private const uint SNDRV_CTL_IOCTL_ELEM_READ_64  = 0xC4C85512u;
        private const uint SNDRV_CTL_IOCTL_ELEM_WRITE_64 = 0xC4C85513u;

        public string BackendName => Compat.IsLinux() ? "linux-alsa-ctl0" : "non-linux-noop";

        [DllImport("libasound.so.2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int snd_ctl_open(out IntPtr ctlp, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int mode);

        [DllImport("libasound.so.2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int snd_ctl_close(IntPtr ctl);

        [DllImport("libasound.so.2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr snd_ctl_elem_value_sizeof();

        [DllImport("libasound.so.2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void snd_ctl_elem_value_set_interface(IntPtr obj, int iface);

        [DllImport("libasound.so.2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void snd_ctl_elem_value_set_name(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport("libasound.so.2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int snd_ctl_elem_read(IntPtr ctl, IntPtr data);

        [DllImport("libasound.so.2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int snd_ctl_elem_write(IntPtr ctl, IntPtr data);

        [DllImport("libasound.so.2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr snd_ctl_elem_value_get_integer(IntPtr obj, uint idx);

        [DllImport("libasound.so.2", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void snd_ctl_elem_value_set_integer(IntPtr obj, uint idx, IntPtr val);

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int NativeClose(int fd);

        [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static extern int NativeIoctl(int fd, uint request, byte* argp);

        public bool TryReadInt(string controlName, out int value, out string? error)
        {
            value = 0;
            error = null;
            if (!Compat.IsLinux())
            {
                error = "non-linux-host";
                return false;
            }
            if (TryLibasoundRead(controlName, out value, out string? libErr))
                return true;
            if (TryIoctlRead(controlName, out value, out string? ioErr))
                return true;
            error = $"libasound={libErr}; ioctl={ioErr}";
            return false;
        }

        public bool TryWriteInt(string controlName, int value, out string? error)
        {
            error = null;
            if (value != 0 && value != 1)
            {
                error = $"invalid-watermark-value:{value}";
                return false;
            }
            if (!Compat.IsLinux())
            {
                error = "non-linux-host";
                return false;
            }
            if (TryLibasoundWrite(controlName, value, out string? libErr))
                return true;
            if (TryIoctlWrite(controlName, value, out string? ioErr))
                return true;
            error = $"libasound={libErr}; ioctl={ioErr}";
            return false;
        }

        private static bool TryLibasoundRead(string controlName, out int value, out string? error)
        {
            value = 0;
            error = null;
            IntPtr ctl = IntPtr.Zero;
            IntPtr elemBuf = IntPtr.Zero;
            try
            {
                int rc = snd_ctl_open(out ctl, "hw:0", 0);
                if (rc < 0 || ctl == IntPtr.Zero) { error = $"open({rc})"; return false; }
                int sz = snd_ctl_elem_value_sizeof().ToInt32();
                if (sz < 64 || sz > 8192) { error = $"bad-sizeof({sz})"; return false; }
                elemBuf = Marshal.AllocHGlobal(sz);
                new Span<byte>((void*)elemBuf, sz).Clear();
                snd_ctl_elem_value_set_interface(elemBuf, SNDRV_CTL_ELEM_IFACE_MIXER);
                snd_ctl_elem_value_set_name(elemBuf, controlName);
                rc = snd_ctl_elem_read(ctl, elemBuf);
                if (rc < 0) { error = $"read({rc})"; return false; }
                value = snd_ctl_elem_value_get_integer(elemBuf, 0).ToInt32();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                return false;
            }
            finally
            {
                if (elemBuf != IntPtr.Zero) Marshal.FreeHGlobal(elemBuf);
                if (ctl != IntPtr.Zero) { try { snd_ctl_close(ctl); } catch { } }
            }
        }

        private static bool TryLibasoundWrite(string controlName, int value, out string? error)
        {
            error = null;
            IntPtr ctl = IntPtr.Zero;
            IntPtr elemBuf = IntPtr.Zero;
            try
            {
                int rc = snd_ctl_open(out ctl, "hw:0", 0);
                if (rc < 0 || ctl == IntPtr.Zero) { error = $"open({rc})"; return false; }
                int sz = snd_ctl_elem_value_sizeof().ToInt32();
                if (sz < 64 || sz > 8192) { error = $"bad-sizeof({sz})"; return false; }
                elemBuf = Marshal.AllocHGlobal(sz);
                new Span<byte>((void*)elemBuf, sz).Clear();
                snd_ctl_elem_value_set_interface(elemBuf, SNDRV_CTL_ELEM_IFACE_MIXER);
                snd_ctl_elem_value_set_name(elemBuf, controlName);
                rc = snd_ctl_elem_read(ctl, elemBuf);
                if (rc < 0) { error = $"read-before-write({rc})"; return false; }
                snd_ctl_elem_value_set_integer(elemBuf, 0, new IntPtr(value));
                rc = snd_ctl_elem_write(ctl, elemBuf);
                if (rc < 0) { error = $"write({rc})"; return false; }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                return false;
            }
            finally
            {
                if (elemBuf != IntPtr.Zero) Marshal.FreeHGlobal(elemBuf);
                if (ctl != IntPtr.Zero) { try { snd_ctl_close(ctl); } catch { } }
            }
        }

        private static void PopulateElemId(Span<byte> buf, string controlName)
        {
            buf.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4), SNDRV_CTL_ELEM_IFACE_MIXER);
            byte[] nameBytes = Encoding.ASCII.GetBytes(controlName);
            int copyLen = Math.Min(nameBytes.Length, 43);
            nameBytes.AsSpan(0, copyLen).CopyTo(buf.Slice(16, copyLen));
        }

        private static bool TryIoctlRead(string controlName, out int value, out string? error)
        {
            value = 0;
            error = null;
            int fd = NativeOpen(ControlDevicePath, O_RDWR | O_CLOEXEC);
            if (fd < 0) { error = $"open-errno={Marshal.GetLastWin32Error()}"; return false; }
            try
            {
                bool is64 = IntPtr.Size == 8;
                byte[] buf = new byte[is64 ? 1224 : 712];
                PopulateElemId(buf, controlName);
                uint req = is64 ? SNDRV_CTL_IOCTL_ELEM_READ_64 : SNDRV_CTL_IOCTL_ELEM_READ_32;
                fixed (byte* p = buf)
                {
                    if (NativeIoctl(fd, req, p) < 0)
                    {
                        error = $"ioctl-read-errno={Marshal.GetLastWin32Error()}";
                        return false;
                    }
                }
                value = is64
                    ? (int)BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(72, 8))
                    : BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(72, 4));
                return true;
            }
            finally { NativeClose(fd); }
        }

        private static bool TryIoctlWrite(string controlName, int value, out string? error)
        {
            error = null;
            int fd = NativeOpen(ControlDevicePath, O_RDWR | O_CLOEXEC);
            if (fd < 0) { error = $"open-errno={Marshal.GetLastWin32Error()}"; return false; }
            try
            {
                bool is64 = IntPtr.Size == 8;
                byte[] buf = new byte[is64 ? 1224 : 712];
                PopulateElemId(buf, controlName);
                uint readReq = is64 ? SNDRV_CTL_IOCTL_ELEM_READ_64 : SNDRV_CTL_IOCTL_ELEM_READ_32;
                uint writeReq = is64 ? SNDRV_CTL_IOCTL_ELEM_WRITE_64 : SNDRV_CTL_IOCTL_ELEM_WRITE_32;
                fixed (byte* p = buf)
                {
                    if (NativeIoctl(fd, readReq, p) < 0)
                    {
                        error = $"ioctl-read-errno={Marshal.GetLastWin32Error()}";
                        return false;
                    }
                    if (is64) BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(72, 8), value);
                    else BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(72, 4), value);
                    if (NativeIoctl(fd, writeReq, p) < 0)
                    {
                        error = $"ioctl-write-errno={Marshal.GetLastWin32Error()}";
                        return false;
                    }
                }
                return true;
            }
            finally { NativeClose(fd); }
        }
    }

    /// <summary>
    /// Safe, reversible manager for Samsung S95H ALSA Card 0 "iamf watermark enable" (V9):
    ///   - 0 = VirReg[0x217c]=8 (ITU-R BS.2051-3 Sound System I, discrete 7.1.0 PCM over eARC)
    ///   - 1 = VirReg[0x217c]=2 (ITU-R BS.2051-3 Sound System C, 5.1.2 Eclipsa Audio with watermark)
    ///
    /// Invariants:
    ///   1. NEVER writes ALSA unless explicitly opted-in via AcquireLease (plain71Mode == "native-710-iamf").
    ///   2. Always captures original kernel value BEFORE the first write.
    ///   3. Always restores original value when the last active lease is disposed, on Stop(), and in finally/ProcessExit.
    ///   4. Safe no-op on non-S95H / non-Linux hosts without breaking playback.
    /// </summary>
    internal sealed class AlsaWatermarkManager
    {
        public const string ControlName = "iamf watermark enable";

        public static AlsaWatermarkManager Default { get; } = new AlsaWatermarkManager(new LinuxAlsaControlBackend());

        private readonly object _sync = new object();
        private readonly IAlsaControlBackend _backend;
        private readonly List<LeaseToken> _activeLeases = new List<LeaseToken>();

        private int? _originalValue;
        private int? _currentValue;
        private bool? _controlAvailable;
        private bool _modified;
        private int _writeCount;
        private int _restoreCount;
        private string? _lastError;

        public AlsaWatermarkManager(IAlsaControlBackend backend)
        {
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        }

        public int? OriginalValue { get { lock (_sync) return _originalValue; } }
        public int? CurrentValue { get { lock (_sync) return _currentValue; } }
        public bool? ControlAvailable { get { lock (_sync) return _controlAvailable; } }
        public bool IsModified { get { lock (_sync) return _modified; } }
        public int WriteCount { get { lock (_sync) return _writeCount; } }
        public int RestoreCount { get { lock (_sync) return _restoreCount; } }
        public string? LastError { get { lock (_sync) return _lastError; } }
        public int ActiveLeaseCount { get { lock (_sync) return _activeLeases.Count; } }

        /// <summary>
        /// 100% read-only availability probe for ALSA Card 0 "iamf watermark enable" (0 writes).
        /// Used to cleanly fall back from native-710-iamf (V1+V9) to diffuse-height (V5b) on TVs
        /// that do not expose this S95H kernel control.
        /// </summary>
        public bool ProbeControlAvailable()
        {
            lock (_sync)
            {
                if (_controlAvailable.HasValue)
                    return _controlAvailable.Value;
                if (_originalValue.HasValue)
                {
                    _controlAvailable = true;
                    return true;
                }
                if (_backend.TryReadInt(ControlName, out int orig, out string? readErr))
                {
                    _originalValue = orig;
                    _currentValue = orig;
                    _controlAvailable = true;
                    _lastError = null;
                    return true;
                }
                _controlAvailable = false;
                _lastError = readErr ?? "control-not-found";
                return false;
            }
        }

        public string StateLabel
        {
            get
            {
                lock (_sync)
                {
                    if (!_modified && _restoreCount == 0 && _writeCount == 0)
                        return _lastError != null ? $"unavailable({_lastError})" : "untouched";
                    if (!_modified && _restoreCount > 0)
                        return $"restored({_originalValue?.ToString() ?? "?"})";
                    return _currentValue == 0 ? "0(7.1-discrete)" : (_currentValue == 1 ? "1(5.1.2-eclipsa)" : "unknown");
                }
            }
        }

        public object GetStatus()
        {
            lock (_sync)
            {
                return new
                {
                    control = ControlName,
                    available = _controlAvailable,
                    state = StateLabel,
                    originalValue = _originalValue,
                    currentValue = _currentValue,
                    modified = _modified,
                    writeCount = _writeCount,
                    restoreCount = _restoreCount,
                    activeLeases = _activeLeases.Count,
                    lastError = _lastError
                };
            }
        }

        public IDisposable AcquireLease(int desiredValue)
        {
            if (desiredValue != 0 && desiredValue != 1)
                throw new ArgumentOutOfRangeException(nameof(desiredValue), "Watermark value must be 0 or 1.");

            var token = new LeaseToken(this, desiredValue);
            lock (_sync)
            {
                _activeLeases.Add(token);
                ApplyEffectiveTargetLocked();
            }
            return token;
        }

        public void UpdateLeaseValue(IDisposable? lease, int desiredValue)
        {
            if (desiredValue != 0 && desiredValue != 1)
                throw new ArgumentOutOfRangeException(nameof(desiredValue), "Watermark value must be 0 or 1.");
            if (lease is not LeaseToken token || token.Owner != this) return;

            lock (_sync)
            {
                if (token.Disposed) return;
                if (token.DesiredValue == desiredValue) return;
                token.DesiredValue = desiredValue;
                ApplyEffectiveTargetLocked();
            }
        }

        /// <summary>
        /// Immediately restores the original ALSA kcontrol value if we ever modified it,
        /// clearing any tracked leases (for shutdown / ProcessExit / error recovery).
        /// </summary>
        public bool RestoreOriginalIfModified()
        {
            lock (_sync)
            {
                for (int i = 0; i < _activeLeases.Count; i++)
                    _activeLeases[i].Disposed = true;
                _activeLeases.Clear();
                return RestoreOriginalLocked();
            }
        }

        private void ReleaseLease(LeaseToken token)
        {
            lock (_sync)
            {
                if (token.Disposed) return;
                token.Disposed = true;
                _activeLeases.Remove(token);
                if (_activeLeases.Count == 0)
                    RestoreOriginalLocked();
                else
                    ApplyEffectiveTargetLocked();
            }
        }

        private void ApplyEffectiveTargetLocked()
        {
            if (_activeLeases.Count == 0) return;
            // If ANY active stream is true 3D (desired == 1), keep watermark ON (1) so 3D heights work;
            // otherwise use the latest lease target (0 for plain 7.1 native IAMF 7.1.0).
            int effective = 0;
            for (int i = 0; i < _activeLeases.Count; i++)
            {
                if (_activeLeases[i].DesiredValue == 1) { effective = 1; break; }
            }

            if (!_originalValue.HasValue)
            {
                if (!_backend.TryReadInt(ControlName, out int orig, out string? readErr))
                {
                    _controlAvailable = false;
                    _lastError = readErr ?? "read-failed";
                    HelperLogger.Warn($"ALSA '{ControlName}' read skipped/unavailable ({_lastError})");
                    return;
                }
                _originalValue = orig;
                _currentValue = orig;
                _controlAvailable = true;
            }

            if (_currentValue == effective)
            {
                _lastError = null;
                return;
            }

            if (_backend.TryWriteInt(ControlName, effective, out string? writeErr))
            {
                _currentValue = effective;
                _modified = (_currentValue != _originalValue);
                _writeCount++;
                _lastError = null;
                HelperLogger.Info($"ALSA '{ControlName}' set {effective} (orig={_originalValue})");
            }
            else
            {
                _lastError = writeErr ?? "write-failed";
                HelperLogger.Warn($"ALSA '{ControlName}' write({effective}) failed ({_lastError})");
            }
        }

        private bool RestoreOriginalLocked()
        {
            if (!_originalValue.HasValue || !_modified)
                return true;

            int orig = _originalValue.Value;
            if (_backend.TryWriteInt(ControlName, orig, out string? err))
            {
                _currentValue = orig;
                _modified = false;
                _restoreCount++;
                _lastError = null;
                HelperLogger.Info($"ALSA '{ControlName}' restored to original value {orig}");
                return true;
            }
            _lastError = err ?? "restore-failed";
            HelperLogger.Error($"ALSA '{ControlName}' restore({orig}) failed ({_lastError})");
            return false;
        }

        private sealed class LeaseToken : IDisposable
        {
            public readonly AlsaWatermarkManager Owner;
            public int DesiredValue;
            public bool Disposed;

            public LeaseToken(AlsaWatermarkManager owner, int desiredValue)
            {
                Owner = owner;
                DesiredValue = desiredValue;
            }

            public void Dispose() => Owner.ReleaseLease(this);
        }
    }
}
