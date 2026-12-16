using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}

namespace SpatialBridge
{
    internal static class Compat
    {
        public static bool IsLinux() => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

        public static bool IsWindows() => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        public static int ProcessId => Process.GetCurrentProcess().Id;

        private static readonly char[] HexLower = "0123456789abcdef".ToCharArray();

        public static string ToHexLower(ReadOnlySpan<byte> bytes)
        {
            char[] chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                chars[i * 2] = HexLower[b >> 4];
                chars[i * 2 + 1] = HexLower[b & 0x0F];
            }
            return new string(chars);
        }

        public static long MonotonicMs() => Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;

        public static byte[] FromHexString(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return Array.Empty<byte>();
            if ((hex.Length & 1) != 0) throw new ArgumentException("Hex string must have even length", nameof(hex));
            byte[] res = new byte[hex.Length / 2];
            for (int i = 0; i < res.Length; i++)
            {
                int hi = HexVal(hex[i * 2]);
                int lo = HexVal(hex[i * 2 + 1]);
                res[i] = (byte)((hi << 4) | lo);
            }
            return res;
        }

        private static int HexVal(char c) => c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => throw new ArgumentException($"Invalid hex char: '{c}'")
        };
    }

    internal sealed record CpuProbeInfo(
        int Cores,
        string Architecture,
        string? Model,
        string? Features,
        string Source);

    internal static class CpuInfo
    {
        /// <summary>
        /// Reads CPU count &amp; capabilities from /proc/cpuinfo (never invokes nproc, which is absent on Tizen S95H),
        /// with clean fallback to Environment.ProcessorCount.
        /// </summary>
        public static CpuProbeInfo Read(string cpuInfoPath = "/proc/cpuinfo")
        {
            string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            try
            {
                if (File.Exists(cpuInfoPath))
                {
                    int cores = 0;
                    string? model = null;
                    string? cpuPart = null;
                    string? features = null;
                    foreach (string rawLine in File.ReadLines(cpuInfoPath))
                    {
                        int colon = rawLine.IndexOf(':');
                        if (colon < 0) continue;
                        string key = rawLine.Substring(0, colon).Trim();
                        string val = rawLine.Substring(colon + 1).Trim();
                        if (key.Equals("processor", StringComparison.OrdinalIgnoreCase))
                        {
                            cores++;
                        }
                        else if (model == null && (key.Equals("model name", StringComparison.OrdinalIgnoreCase) || key.Equals("Hardware", StringComparison.OrdinalIgnoreCase)))
                        {
                            model = val;
                        }
                        else if (cpuPart == null && key.Equals("CPU part", StringComparison.OrdinalIgnoreCase))
                        {
                            cpuPart = val;
                        }
                        else if (features == null && (key.Equals("Features", StringComparison.OrdinalIgnoreCase) || key.Equals("flags", StringComparison.OrdinalIgnoreCase)))
                        {
                            features = val;
                        }
                    }

                    if (model == null && cpuPart != null)
                    {
                        model = cpuPart.Equals("0xd0b", StringComparison.OrdinalIgnoreCase)
                            ? "ARM Cortex-A76 (0xd0b)"
                            : "CPU part " + cpuPart;
                    }

                    if (cores > 0)
                        return new CpuProbeInfo(cores, arch, model, features, "proc-cpuinfo");
                }
            }
            catch
            {
                // Fall back to Environment.ProcessorCount below
            }

            return new CpuProbeInfo(Math.Max(1, Environment.ProcessorCount), arch, null, null, "environment");
        }
    }

    internal static class LocalAddressGuard
    {
        private static readonly object CacheLock = new object();
        private static DateTime _cacheExpiryUtc = DateTime.MinValue;
        private static HashSet<string> _ownAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static bool IsLocal(IPAddress? address, IEnumerable<IPAddress>? ownOverride = null)
        {
            if (address == null) return false;
            IPAddress norm = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

            if (IPAddress.IsLoopback(norm)) return true;

            if (norm.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = norm.GetAddressBytes();
                if (b.Length == 4 && b[0] == 127) return true;
            }

            string key = StripScope(norm);
            if (ownOverride != null)
            {
                foreach (var own in ownOverride)
                {
                    if (own == null) continue;
                    IPAddress ownNorm = own.IsIPv4MappedToIPv6 ? own.MapToIPv4() : own;
                    if (string.Equals(key, StripScope(ownNorm), StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }

            return GetOwnAddressesCached().Contains(key);
        }

        private static string StripScope(IPAddress ip)
        {
            string s = ip.ToString();
            int pct = s.IndexOf('%');
            return pct >= 0 ? s.Substring(0, pct) : s;
        }

        private static HashSet<string> GetOwnAddressesCached()
        {
            DateTime now = DateTime.UtcNow;
            lock (CacheLock)
            {
                if (now < _cacheExpiryUtc)
                    return _ownAddresses;

                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (nic.OperationalStatus != OperationalStatus.Up) continue;
                        foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address == null) continue;
                            IPAddress norm = ua.Address.IsIPv4MappedToIPv6 ? ua.Address.MapToIPv4() : ua.Address;
                            if (norm.Equals(IPAddress.Any) || norm.Equals(IPAddress.IPv6Any)) continue;
                            set.Add(StripScope(norm));
                        }
                    }
                }
                catch
                {
                    // Loopback check above still succeeds even if NIC enumeration fails
                }

                _ownAddresses = set;
                _cacheExpiryUtc = now.AddSeconds(5);
                return _ownAddresses;
            }
        }
    }
}
