using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace SpatialBridge
{
    /// <summary>
    /// Minimal, self-verifying ARMv7-A Thumb-2 machine code emitter & branch encoder
    /// for S95H Phase 2b System-Wide Eclipsa Audio r-xp cave generation.
    /// </summary>
    public sealed class Thumb2Emitter
    {
        public const int R0 = 0, R1 = 1, R2 = 2, R3 = 3, R4 = 4, R5 = 5, R6 = 6, R7 = 7;
        public const int R8 = 8, R9 = 9, R10 = 10, R11 = 11, R12 = 12, SP = 13, LR = 14, PC = 15;

        public const uint COND_EQ = 0, COND_NE = 1, COND_CS = 2, COND_CC = 3;
        public const uint COND_MI = 4, COND_PL = 5, COND_HI = 8, COND_LS = 9;
        public const uint COND_GE = 10, COND_LT = 11, COND_GT = 12, COND_LE = 13;

        private readonly uint _baseVa;
        private readonly List<byte> _buf = new List<byte>(1024);
        private readonly Dictionary<string, uint> _labels = new Dictionary<string, uint>(StringComparer.Ordinal);
        private readonly List<(int Offset, uint Va, string Label, int Kind, uint Cond)> _fixups = new List<(int, uint, string, int, uint)>();

        private const int FIX_BW = 1;
        private const int FIX_BCCW = 2;
        private const int FIX_BL = 3;
        private const int FIX_BCC16 = 4;

        public Thumb2Emitter(uint baseVa)
        {
            if ((baseVa & 1u) != 0) throw new ArgumentException("baseVa must be halfword aligned");
            _baseVa = baseVa;
        }

        public int Length => _buf.Count;
        public uint CurrentVa => _baseVa + (uint)_buf.Count;

        public void Label(string name)
        {
            if (_labels.ContainsKey(name)) throw new InvalidOperationException($"Duplicate label: {name}");
            _labels[name] = CurrentVa;
        }

        public void Align4()
        {
            if ((_buf.Count & 2) != 0) Nop();
        }

        public void Emit16(ushort hw)
        {
            _buf.Add((byte)(hw & 0xFF));
            _buf.Add((byte)((hw >> 8) & 0xFF));
        }

        public void Emit32(ushort hw1, ushort hw2)
        {
            Emit16(hw1);
            Emit16(hw2);
        }

        public void EmitBytes(ReadOnlySpan<byte> data)
        {
            for (int i = 0; i < data.Length; i++) _buf.Add(data[i]);
        }

        public void Nop() => Emit16(0xBF00);
        public void DmbIsh() => Emit32(0xF3BF, 0x8F5B);

        public void PushW(ushort regMask) => Emit32(0xE92D, regMask);
        public void PopW(ushort regMask) => Emit32(0xE8BD, regMask);

        public void SubSp(int bytes)
        {
            if (bytes < 0 || (bytes & 3) != 0) throw new ArgumentOutOfRangeException(nameof(bytes));
            if (bytes == 0) return;
            if (bytes <= 508) Emit16((ushort)(0xB080 | (bytes >> 2)));
            else SubW(SP, SP, bytes);
        }

        public void AddSp(int bytes)
        {
            if (bytes < 0 || (bytes & 3) != 0) throw new ArgumentOutOfRangeException(nameof(bytes));
            if (bytes == 0) return;
            if (bytes <= 508) Emit16((ushort)(0xB000 | (bytes >> 2)));
            else AddW(SP, SP, bytes);
        }

        public void Mov(int rd, int rm) =>
            Emit16((ushort)(0x4600 | ((rd & 8) << 4) | (rm << 3) | (rd & 7)));

        public void MovS(int rd, int imm8)
        {
            if (rd > 7 || imm8 < 0 || imm8 > 255) throw new ArgumentOutOfRangeException();
            Emit16((ushort)(0x2000 | (rd << 8) | imm8));
        }

        public void MovW(int rd, ushort imm16)
        {
            uint i = (uint)(imm16 >> 11) & 1u;
            uint imm4 = (uint)(imm16 >> 12) & 0xFu;
            uint imm3 = (uint)(imm16 >> 8) & 7u;
            uint imm8 = (uint)imm16 & 0xFFu;
            Emit32((ushort)(0xF240u | (i << 10) | imm4), (ushort)((imm3 << 12) | ((uint)rd << 8) | imm8));
        }

        public void MovT(int rd, ushort imm16)
        {
            uint i = (uint)(imm16 >> 11) & 1u;
            uint imm4 = (uint)(imm16 >> 12) & 0xFu;
            uint imm3 = (uint)(imm16 >> 8) & 7u;
            uint imm8 = (uint)imm16 & 0xFFu;
            Emit32((ushort)(0xF2C0u | (i << 10) | imm4), (ushort)((imm3 << 12) | ((uint)rd << 8) | imm8));
        }

        public void MovImm32(int rd, uint val)
        {
            if (rd <= 7 && val <= 255u) { MovS(rd, (int)val); return; }
            MovW(rd, (ushort)(val & 0xFFFFu));
            if (val > 0xFFFFu) MovT(rd, (ushort)(val >> 16));
        }

        public void AddW(int rd, int rn, int imm12)
        {
            if (imm12 < 0 || imm12 > 4095) throw new ArgumentOutOfRangeException(nameof(imm12));
            uint i = ((uint)imm12 >> 11) & 1u;
            uint imm3 = ((uint)imm12 >> 8) & 7u;
            uint imm8 = (uint)imm12 & 0xFFu;
            Emit32((ushort)(0xF200u | (i << 10) | (uint)rn), (ushort)((imm3 << 12) | ((uint)rd << 8) | imm8));
        }

        public void SubW(int rd, int rn, int imm12)
        {
            if (imm12 < 0 || imm12 > 4095) throw new ArgumentOutOfRangeException(nameof(imm12));
            uint i = ((uint)imm12 >> 11) & 1u;
            uint imm3 = ((uint)imm12 >> 8) & 7u;
            uint imm8 = (uint)imm12 & 0xFFu;
            Emit32((ushort)(0xF2A0u | (i << 10) | (uint)rn), (ushort)((imm3 << 12) | ((uint)rd << 8) | imm8));
        }

        /// <summary>
        /// Emits PC-relative ADR.W (ADDW/SUBW Rd, PC, #imm12) targeting a known VA within +/-4095 B.
        /// ARM Thumb-2 computes Align(PC, 4) +/- imm12 where PC = instrVa + 4.
        /// </summary>
        public void AdrW(int rd, uint targetVa)
        {
            uint pcAligned = (CurrentVa + 4u) & ~3u;
            int delta = unchecked((int)targetVa - (int)pcAligned);
            if (delta >= 0 && delta <= 4095) AddW(rd, PC, delta);
            else if (delta < 0 && -delta <= 4095) SubW(rd, PC, -delta);
            else throw new InvalidOperationException($"AdrW target 0x{targetVa:x} out of range from 0x{CurrentVa:x} (delta={delta})");
        }

        public void AddReg(int rd, int rn, int rm) =>
            Emit32((ushort)(0xEB00u | (uint)rn), (ushort)(((uint)rd << 8) | (uint)rm));

        public void SubReg(int rd, int rn, int rm) =>
            Emit32((ushort)(0xEBA0u | (uint)rn), (ushort)(((uint)rd << 8) | (uint)rm));

        public void BicImm8(int rd, int rn, byte imm8) =>
            Emit32((ushort)(0xF020u | (uint)rn), (ushort)(((uint)rd << 8) | imm8));

        public void CmpImm(int rn, int imm8)
        {
            if (imm8 < 0 || imm8 > 255) throw new ArgumentOutOfRangeException(nameof(imm8));
            if (rn <= 7) Emit16((ushort)(0x2800 | (rn << 8) | imm8));
            else Emit32((ushort)(0xF1B0u | (uint)rn), (ushort)(0x0F00u | (uint)imm8));
        }

        public void CmpReg(int rn, int rm)
        {
            if (rn <= 7 && rm <= 7) Emit16((ushort)(0x4280 | (rm << 3) | rn));
            else Emit16((ushort)(0x4500 | ((rn & 8) << 4) | (rm << 3) | (rn & 7)));
        }

        public void TstReg(int rn, int rm) =>
            Emit32((ushort)(0xEA10u | (uint)rn), (ushort)(0x0F00u | (uint)rm));

        public void LdrW(int rt, int rn, int imm12)
        {
            if (imm12 < 0 || imm12 > 4095) throw new ArgumentOutOfRangeException(nameof(imm12));
            Emit32((ushort)(0xF8D0u | (uint)rn), (ushort)(((uint)rt << 12) | (uint)imm12));
        }

        public void StrW(int rt, int rn, int imm12)
        {
            if (imm12 < 0 || imm12 > 4095) throw new ArgumentOutOfRangeException(nameof(imm12));
            Emit32((ushort)(0xF8C0u | (uint)rn), (ushort)(((uint)rt << 12) | (uint)imm12));
        }

        public void StrReg(int rt, int rn, int rm) =>
            Emit32((ushort)(0xF840u | (uint)rn), (ushort)(((uint)rt << 12) | (uint)rm));

        public void LdrReg(int rt, int rn, int rm) =>
            Emit32((ushort)(0xF850u | (uint)rn), (ushort)(((uint)rt << 12) | (uint)rm));

        public void BlxReg(int rm) => Emit16((ushort)(0x4780 | (rm << 3)));
        public void BxReg(int rm) => Emit16((ushort)(0x4700 | (rm << 3)));

        public void CallHdrFn(int hdrReg, int hdrOff, int scratchReg = R12)
        {
            LdrW(scratchReg, hdrReg, hdrOff);
            BlxReg(scratchReg);
        }

        public void BW(string label)
        {
            _fixups.Add((_buf.Count, CurrentVa, label, FIX_BW, 0));
            Emit32(0xF000, 0xB800);
        }

        public void BW(uint targetVa) => EmitBytes(EncodeBW(CurrentVa, targetVa));

        public void BccW(uint cond, string label)
        {
            _fixups.Add((_buf.Count, CurrentVa, label, FIX_BCCW, cond));
            Emit32(0xF000, 0x8000);
        }

        public void Bcc16(uint cond, string label)
        {
            _fixups.Add((_buf.Count, CurrentVa, label, FIX_BCC16, cond));
            Emit16((ushort)(0xD000u | ((cond & 0xFu) << 8)));
        }

        public void BL(string label)
        {
            _fixups.Add((_buf.Count, CurrentVa, label, FIX_BL, 0));
            Emit32(0xF000, 0xF800);
        }

        public void BL(uint targetVa) => EmitBytes(EncodeBL(CurrentVa, targetVa));

        public byte[] FinalizeCode()
        {
            byte[] bytes = _buf.ToArray();
            foreach (var fx in _fixups)
            {
                if (!_labels.TryGetValue(fx.Label, out uint targetVa))
                    throw new InvalidOperationException($"Undefined label: {fx.Label}");
                byte[] enc = fx.Kind switch
                {
                    FIX_BW => EncodeBW(fx.Va, targetVa),
                    FIX_BCCW => EncodeBccW(fx.Va, targetVa, fx.Cond),
                    FIX_BL => EncodeBL(fx.Va, targetVa),
                    FIX_BCC16 => EncodeBcc16(fx.Va, targetVa, fx.Cond),
                    _ => throw new InvalidOperationException($"Unknown fixup kind {fx.Kind}")
                };
                Array.Copy(enc, 0, bytes, fx.Offset, enc.Length);
            }
            return bytes;
        }

        public uint GetLabelVa(string name) => _labels[name];

        // =========================================================================
        //  Static Thumb-2 Branch Encoders & Decoders
        // =========================================================================
        public static byte[] EncodeB16(uint instrVa, uint targetVa)
        {
            int delta = unchecked((int)targetVa - (int)(instrVa + 4u));
            if ((delta & 1) != 0 || delta < -2048 || delta > 2046)
                throw new InvalidOperationException($"B16 out of range: 0x{instrVa:x} -> 0x{targetVa:x} (delta={delta})");
            ushort hw = (ushort)(0xE000u | (((uint)(delta >> 1)) & 0x7FFu));
            return new[] { (byte)(hw & 0xFF), (byte)(hw >> 8) };
        }

        public static byte[] EncodeBcc16(uint instrVa, uint targetVa, uint cond)
        {
            int delta = unchecked((int)targetVa - (int)(instrVa + 4u));
            if ((delta & 1) != 0 || delta < -256 || delta > 254 || cond > 13u)
                throw new InvalidOperationException($"Bcc16 out of range: 0x{instrVa:x} -> 0x{targetVa:x} (delta={delta}, cond={cond})");
            ushort hw = (ushort)(0xD000u | ((cond & 0xFu) << 8) | (((uint)(delta >> 1)) & 0xFFu));
            return new[] { (byte)(hw & 0xFF), (byte)(hw >> 8) };
        }

        public static byte[] EncodeBW(uint instrVa, uint targetVa)
        {
            int delta = unchecked((int)targetVa - (int)(instrVa + 4u));
            if ((delta & 1) != 0 || delta < -16777216 || delta > 16777214)
                throw new InvalidOperationException($"B.W out of range: 0x{instrVa:x} -> 0x{targetVa:x}");
            uint imm = (uint)delta;
            uint s = (imm >> 24) & 1u;
            uint i1 = (imm >> 23) & 1u;
            uint i2 = (imm >> 22) & 1u;
            uint j1 = (~(i1 ^ s)) & 1u;
            uint j2 = (~(i2 ^ s)) & 1u;
            uint imm10 = (imm >> 12) & 0x3FFu;
            uint imm11 = (imm >> 1) & 0x7FFu;
            ushort hw1 = (ushort)(0xF000u | (s << 10) | imm10);
            ushort hw2 = (ushort)(0x9000u | (j1 << 13) | (j2 << 11) | imm11);
            return new[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
        }

        public static byte[] EncodeBccW(uint instrVa, uint targetVa, uint cond)
        {
            int delta = unchecked((int)targetVa - (int)(instrVa + 4u));
            if ((delta & 1) != 0 || delta < -1048576 || delta > 1048574 || cond > 13u)
                throw new InvalidOperationException($"Bcc.W out of range: 0x{instrVa:x} -> 0x{targetVa:x} (cond={cond})");
            uint imm = (uint)delta;
            uint s = (imm >> 20) & 1u;
            uint j2 = (imm >> 19) & 1u;
            uint j1 = (imm >> 18) & 1u;
            uint imm6 = (imm >> 12) & 0x3Fu;
            uint imm11 = (imm >> 1) & 0x7FFu;
            ushort hw1 = (ushort)(0xF000u | (s << 10) | (cond << 6) | imm6);
            ushort hw2 = (ushort)(0x8000u | (j1 << 13) | (j2 << 11) | imm11);
            return new[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
        }

        public static byte[] EncodeBL(uint instrVa, uint targetVa)
        {
            int delta = unchecked((int)targetVa - (int)(instrVa + 4u));
            if ((delta & 1) != 0 || delta < -16777216 || delta > 16777214)
                throw new InvalidOperationException($"BL out of range: 0x{instrVa:x} -> 0x{targetVa:x}");
            uint imm = (uint)delta;
            uint s = (imm >> 24) & 1u;
            uint i1 = (imm >> 23) & 1u;
            uint i2 = (imm >> 22) & 1u;
            uint j1 = (~(i1 ^ s)) & 1u;
            uint j2 = (~(i2 ^ s)) & 1u;
            uint imm10 = (imm >> 12) & 0x3FFu;
            uint imm11 = (imm >> 1) & 0x7FFu;
            ushort hw1 = (ushort)(0xF000u | (s << 10) | imm10);
            ushort hw2 = (ushort)(0xD000u | (j1 << 13) | (j2 << 11) | imm11);
            return new[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
        }

        public static byte[] EncodeBLX(uint instrVa, uint armTargetVa)
        {
            if ((armTargetVa & 3u) != 0) throw new InvalidOperationException("BLX target must be 4-byte aligned");
            uint pcAligned = (instrVa + 4u) & ~3u;
            int delta = unchecked((int)armTargetVa - (int)pcAligned);
            if ((delta & 3) != 0 || delta < -16777216 || delta > 16777212)
                throw new InvalidOperationException($"BLX out of range: 0x{instrVa:x} -> 0x{armTargetVa:x}");
            uint imm = (uint)delta;
            uint s = (imm >> 24) & 1u;
            uint i1 = (imm >> 23) & 1u;
            uint i2 = (imm >> 22) & 1u;
            uint j1 = (~(i1 ^ s)) & 1u;
            uint j2 = (~(i2 ^ s)) & 1u;
            uint imm10H = (imm >> 12) & 0x3FFu;
            uint imm10L = (imm >> 2) & 0x3FFu;
            ushort hw1 = (ushort)(0xF000u | (s << 10) | imm10H);
            ushort hw2 = (ushort)(0xC000u | (j1 << 13) | (j2 << 11) | (imm10L << 1));
            return new[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
        }

        public static bool TryDecodeBcc16(ReadOnlySpan<byte> buf, uint off, uint instrVa, out uint cond, out uint targetVa)
        {
            cond = 0; targetVa = 0;
            if (off + 2 > (uint)buf.Length) return false;
            ushort hw = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice((int)off, 2));
            if ((hw & 0xF000) != 0xD000) return false;
            cond = (uint)((hw >> 8) & 0xF);
            if (cond >= 14u) return false;
            int imm = (sbyte)(hw & 0xFF) << 1;
            targetVa = unchecked((uint)((int)(instrVa + 4u) + imm));
            return true;
        }

        public static bool TryDecodeB16(ReadOnlySpan<byte> buf, uint off, uint instrVa, out uint targetVa)
        {
            targetVa = 0;
            if (off + 2 > (uint)buf.Length) return false;
            ushort hw = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice((int)off, 2));
            if ((hw & 0xF800) != 0xE000) return false;
            int imm = (hw & 0x7FF) << 1;
            if ((imm & 0x800) != 0) imm |= unchecked((int)0xFFFFF000);
            targetVa = unchecked((uint)((int)(instrVa + 4u) + imm));
            return true;
        }

        public static bool TryDecodeBccW(ReadOnlySpan<byte> buf, uint off, uint instrVa, out uint cond, out uint targetVa)
        {
            cond = 0; targetVa = 0;
            if (off + 4 > (uint)buf.Length) return false;
            ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice((int)off, 2));
            ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice((int)off + 2, 2));
            if ((hw1 & 0xF800) != 0xF000 || (hw2 & 0xD000) != 0x8000) return false;
            cond = (uint)((hw1 >> 6) & 0xF);
            if (cond >= 14u) return false;
            uint s = (uint)(hw1 >> 10) & 1u;
            uint j1 = (uint)(hw2 >> 13) & 1u;
            uint j2 = (uint)(hw2 >> 11) & 1u;
            uint imm6 = (uint)hw1 & 0x3Fu;
            uint imm11 = (uint)hw2 & 0x7FFu;
            int delta = (int)((s << 20) | (j2 << 19) | (j1 << 18) | (imm6 << 12) | (imm11 << 1));
            if (s != 0) delta |= unchecked((int)0xFFE00000);
            targetVa = unchecked((uint)((int)(instrVa + 4u) + delta));
            return true;
        }

        public static bool TryDecodeBL(ReadOnlySpan<byte> buf, uint off, uint instrVa, out uint targetVa)
        {
            targetVa = 0;
            if (off + 4 > (uint)buf.Length) return false;
            ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice((int)off, 2));
            ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice((int)off + 2, 2));
            if ((hw1 & 0xF800) != 0xF000 || (hw2 & 0xD000) != 0xD000) return false;
            uint s = (uint)(hw1 >> 10) & 1u;
            uint j1 = (uint)(hw2 >> 13) & 1u;
            uint j2 = (uint)(hw2 >> 11) & 1u;
            uint i1 = (~(j1 ^ s)) & 1u;
            uint i2 = (~(j2 ^ s)) & 1u;
            uint imm10 = (uint)hw1 & 0x3FFu;
            uint imm11 = (uint)hw2 & 0x7FFu;
            int delta = (int)((s << 24) | (i1 << 23) | (i2 << 22) | (imm10 << 12) | (imm11 << 1));
            if (s != 0) delta |= unchecked((int)0xFE000000);
            targetVa = unchecked((uint)((int)(instrVa + 4u) + delta));
            return true;
        }

        public static bool TryDecodeBLX(ReadOnlySpan<byte> buf, uint off, uint instrVa, out uint armTargetVa)
        {
            armTargetVa = 0;
            if (off + 4 > (uint)buf.Length) return false;
            ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice((int)off, 2));
            ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice((int)off + 2, 2));
            if ((hw1 & 0xF800) != 0xF000 || (hw2 & 0xD001) != 0xC000) return false;
            uint s = (uint)(hw1 >> 10) & 1u;
            uint j1 = (uint)(hw2 >> 13) & 1u;
            uint j2 = (uint)(hw2 >> 11) & 1u;
            uint i1 = (~(j1 ^ s)) & 1u;
            uint i2 = (~(j2 ^ s)) & 1u;
            uint imm10H = (uint)hw1 & 0x3FFu;
            uint imm10L = (uint)(hw2 >> 1) & 0x3FFu;
            int delta = (int)((s << 24) | (i1 << 23) | (i2 << 22) | (imm10H << 12) | (imm10L << 2));
            if (s != 0) delta |= unchecked((int)0xFE000000);
            uint pcAligned = (instrVa + 4u) & ~3u;
            armTargetVa = unchecked((uint)((int)pcAligned + delta));
            return true;
        }
    }
}
