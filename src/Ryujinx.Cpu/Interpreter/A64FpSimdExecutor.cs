using ARMeilleure.Memory;
using ARMeilleure.State;
using Ryujinx.Common.Logging;
using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Ryujinx.Cpu.Interpreter
{
    /// <summary>
    /// Scalar Floating-Point (FP16/FP32/FP64) and Advanced SIMD (NEON/ASIMD 64/128-bit)
    /// interpreter for <see cref="InterpreterEngine"/>. Pure managed data execution with
    /// full <c>FPCR</c>/<c>FPSR</c> flag tracking and zero executable code generation.
    /// </summary>
    internal static class A64FpSimdExecutor
    {
        private const uint FpcrRModeMask = 3u << 22;
        private const uint FpcrFzBit = 1u << 24;
        private const uint FpcrDnBit = 1u << 25;

        private const uint FpsrIoc = 1u << 0;
        private const uint FpsrDzc = 1u << 1;
        private const uint FpsrOfc = 1u << 2;
        private const uint FpsrUfc = 1u << 3;
        private const uint FpsrIxc = 1u << 4;
        private const uint FpsrQc = 1u << 27;

        public static bool Execute(InterpreterExecutionContext ctx, IMemoryManager mem, ulong pc, uint insn)
        {
            _ = mem;

            // Dispatch between Scalar FP and Advanced SIMD (op0 = x111)
            // Scalar FP encodings have bit[28] == 0 and bit[24] == 1 -> (insn & 0x1F00_0000) == 0x1E00_0000 or 0x1F00_0000
            uint top = (insn >> 24) & 0x7Fu;

            if ((top & 0x5Fu) == 0x1Eu)
            {
                // 0x1E (op0=0111, bit24=0) / 0x3E / 0x5E / 0x7E => Scalar FP conversions / 1-src / 2-src / compare / imm / csel
                if (TryExecuteScalarFp(ctx, insn))
                {
                    return false;
                }
            }

            if ((top & 0x5Fu) == 0x1Fu)
            {
                // 0x1F => Scalar FP 3-source (FMADD, FMSUB, FNMADD, FNMSUB)
                if (TryExecuteScalarFp3Src(ctx, insn))
                {
                    return false;
                }
            }

            // Advanced SIMD (Vector & Scalar SIMD)
            if (TryExecuteAdvancedSimd(ctx, insn))
            {
                return false;
            }

            string detail = A64Executor.FormatFaultContext("UndefinedFpSimdInstruction", pc, insn, ctx, null);
            Logger.Error?.Print(LogClass.Cpu, detail);
            ActiveCpuEngineState.RecordFault(detail);
            ctx.OnUndefined(pc, unchecked((int)insn));
            return false;
        }

        // =====================================================================
        // SCALAR FLOATING-POINT (FP16 / FP32 / FP64)
        // =====================================================================

        private static bool TryExecuteScalarFp3Src(InterpreterExecutionContext ctx, uint insn)
        {
            // M[31]=0 S[29]=0 11111 ftype[23:22] o1[21] Rm[20:16] o0[15] Ra[14:10] Rn[9:5] Rd[4:0]
            if ((insn & 0xBF00_0000u) != 0x1F00_0000u)
            {
                return false;
            }

            int ftype = (int)((insn >> 22) & 3u);
            bool o1 = ((insn >> 21) & 1u) != 0;
            int rm = (int)((insn >> 16) & 0x1Fu);
            bool o0 = ((insn >> 15) & 1u) != 0;
            int ra = (int)((insn >> 10) & 0x1Fu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            if (ftype == 0) // FP32
            {
                float a = ApplyFzF(ctx, ctx.GetV(ra).As<float>());
                float n = ApplyFzF(ctx, ctx.GetV(rn).As<float>());
                float m = ApplyFzF(ctx, ctx.GetV(rm).As<float>());
                float res = (o1, o0) switch
                {
                    (false, false) => MathF.FusedMultiplyAdd(n, m, a),       // FMADD
                    (false, true) => MathF.FusedMultiplyAdd(-n, m, a),       // FMSUB
                    (true, false) => MathF.FusedMultiplyAdd(-n, m, -a),      // FNMADD
                    (true, true) => MathF.FusedMultiplyAdd(n, m, -a),        // FNMSUB
                };
                ctx.SetV(rd, new V128(CanonicalizeF(ctx, res)));
                return true;
            }
            else if (ftype == 1) // FP64
            {
                double a = ApplyFzD(ctx, ctx.GetV(ra).As<double>());
                double n = ApplyFzD(ctx, ctx.GetV(rn).As<double>());
                double m = ApplyFzD(ctx, ctx.GetV(rm).As<double>());
                double res = (o1, o0) switch
                {
                    (false, false) => Math.FusedMultiplyAdd(n, m, a),
                    (false, true) => Math.FusedMultiplyAdd(-n, m, a),
                    (true, false) => Math.FusedMultiplyAdd(-n, m, -a),
                    (true, true) => Math.FusedMultiplyAdd(n, m, -a),
                };
                ctx.SetV(rd, new V128(CanonicalizeD(ctx, res)));
                return true;
            }
            else if (ftype == 3) // FP16
            {
                float a = (float)BitConverter.UInt16BitsToHalf(ctx.GetV(ra).As<ushort>());
                float n = (float)BitConverter.UInt16BitsToHalf(ctx.GetV(rn).As<ushort>());
                float m = (float)BitConverter.UInt16BitsToHalf(ctx.GetV(rm).As<ushort>());
                float res = (o1, o0) switch
                {
                    (false, false) => MathF.FusedMultiplyAdd(n, m, a),
                    (false, true) => MathF.FusedMultiplyAdd(-n, m, a),
                    (true, false) => MathF.FusedMultiplyAdd(-n, m, -a),
                    (true, true) => MathF.FusedMultiplyAdd(n, m, -a),
                };
                ushort h = BitConverter.HalfToUInt16Bits((Half)res);
                ctx.SetV(rd, new V128((ulong)h, 0));
                return true;
            }

            return false;
        }

        private static bool TryExecuteScalarFp(InterpreterExecutionContext ctx, uint insn)
        {
            bool sf = (insn >> 31) != 0;
            bool bit21 = ((insn >> 21) & 1u) != 0;
            int ftype = (int)((insn >> 22) & 3u);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            // Conversion between FP and fixed-point (bit21 == 0)
            if (!bit21 && (insn & 0x7F20_0000u) == 0x1E00_0000u)
            {
                int rmode = (int)((insn >> 19) & 3u);
                int opcode = (int)((insn >> 16) & 7u);
                int scale = 64 - (int)((insn >> 10) & 0x3Fu);
                return ExecuteFpIntConvert(ctx, sf, ftype, rmode, opcode, rn, rd, scale);
            }

            if (!bit21)
            {
                return false;
            }

            // Conversion between FP and integer (bit21==1, bits[15:10]==000000): (insn & 0x7F20_FC00) == 0x1E20_0000
            if ((insn & 0x7F20_FC00u) == 0x1E20_0000u)
            {
                int rmode = (int)((insn >> 19) & 3u);
                int opcode = (int)((insn >> 16) & 7u);
                return ExecuteFpIntConvert(ctx, sf, ftype, rmode, opcode, rn, rd, fbits: 0);
            }

            // Below instructions require sf == 0 (bit[31] == 0) and bit[29] == 0
            if ((insn & 0xBF20_0000u) != 0x1E20_0000u)
            {
                return false;
            }

            uint low12 = insn & 0xFC00u;

            // FP data-processing (1 source): bits[20:15] = opcode, bits[14:10] = 10000
            if ((insn & 0x0000_7C00u) == 0x0000_4000u)
            {
                int opcode = (int)((insn >> 15) & 0x3Fu);
                return ExecuteScalarFp1Src(ctx, ftype, opcode, rn, rd);
            }

            // FP compare (FCMP / FCMPE): bits[15:10] = 001000
            if ((insn & 0x0000_FC00u) == 0x0000_2000u)
            {
                int rm = (int)((insn >> 16) & 0x1Fu);
                int op = (int)((insn >> 3) & 3u);
                bool withZero = (op & 1) != 0;
                bool signaling = (op & 2) != 0;
                ExecuteScalarFpCompare(ctx, ftype, rn, rm, withZero, signaling);
                return true;
            }

            // FP immediate (FMOV imm): bits[12:5] = 0x100? Exact: bits[12:10]=100, bits[9:5]=00000 => (insn & 0x0000_1FE0) == 0x0000_1000
            if ((insn & 0x0000_1FE0u) == 0x0000_1000u)
            {
                byte imm8 = (byte)((insn >> 13) & 0xFFu);
                if (ftype == 0)
                {
                    ctx.SetV(rd, new V128(ExpandFpImm32(imm8)));
                    return true;
                }
                if (ftype == 1)
                {
                    ctx.SetV(rd, new V128(ExpandFpImm64(imm8)));
                    return true;
                }
                if (ftype == 3)
                {
                    ctx.SetV(rd, new V128((ulong)BitConverter.HalfToUInt16Bits((Half)ExpandFpImm32(imm8)), 0));
                    return true;
                }
                return false;
            }

            // FP conditional compare (FCCMP / FCCMPE): bits[11:10] = 01
            if ((insn & 0x0000_0C00u) == 0x0000_0400u)
            {
                int rm = (int)((insn >> 16) & 0x1Fu);
                int cond = (int)((insn >> 12) & 0xFu);
                bool signaling = ((insn >> 4) & 1u) != 0;
                uint nzcv = insn & 0xFu;

                if (ctx.EvaluateCondition(cond))
                {
                    ExecuteScalarFpCompare(ctx, ftype, rn, rm, withZero: false, signaling: signaling);
                }
                else
                {
                    ctx.Pstate = (ctx.Pstate & 0x0FFF_FFFFu) | (nzcv << 28);
                }
                return true;
            }

            // FP data-processing (2 source): bits[11:10] = 10
            if ((insn & 0x0000_0C00u) == 0x0000_0800u)
            {
                int rm = (int)((insn >> 16) & 0x1Fu);
                int opcode = (int)((insn >> 12) & 0xFu);
                return ExecuteScalarFp2Src(ctx, ftype, opcode, rn, rm, rd);
            }

            // FP conditional select (FCSEL): bits[11:10] = 11
            if ((insn & 0x0000_0C00u) == 0x0000_0C00u)
            {
                int rm = (int)((insn >> 16) & 0x1Fu);
                int cond = (int)((insn >> 12) & 0xFu);
                V128 chosen = ctx.EvaluateCondition(cond) ? ctx.GetV(rn) : ctx.GetV(rm);
                ulong lo = ftype switch
                {
                    0 => chosen.As<uint>(),
                    1 => chosen.As<ulong>(),
                    3 => chosen.As<ushort>(),
                    _ => chosen.As<ulong>(),
                };
                ctx.SetV(rd, new V128(lo, 0));
                return true;
            }

            _ = low12;
            return false;
        }

        private static bool ExecuteFpIntConvert(
            InterpreterExecutionContext ctx,
            bool sf,
            int ftype,
            int rmode,
            int opcode,
            int rn,
            int rd,
            int fbits)
        {
            // FMOV GPR <-> FP (fbits == 0, opcode == 6 or 7)
            if (fbits == 0 && opcode == 6)
            {
                // FMOV Wd/Xd, Sn/Dn/Hn  or  FMOV Xd, Vn.D[1] (rmode=1, ftype=2, sf=1)
                if (ftype == 2 && rmode == 1 && sf)
                {
                    ctx.WriteRegOrDiscard(rd, ctx.GetV(rn).Extract<ulong>(1));
                    return true;
                }

                ulong val = ftype switch
                {
                    0 => ctx.GetV(rn).As<uint>(),
                    1 => ctx.GetV(rn).As<ulong>(),
                    3 => ctx.GetV(rn).As<ushort>(),
                    _ => 0UL,
                };
                ctx.WriteRegOrDiscard(rd, sf ? val : (uint)val);
                return true;
            }

            if (fbits == 0 && opcode == 7)
            {
                // FMOV Sd/Dd/Hd, Wn/Xn  or  FMOV Vd.D[1], Xn (rmode=1, ftype=2, sf=1)
                ulong val = ctx.ReadRegOrZero(rn);
                if (ftype == 2 && rmode == 1 && sf)
                {
                    V128 cur = ctx.GetV(rd);
                    ctx.SetV(rd, new V128(cur.Extract<ulong>(0), val));
                    return true;
                }

                ulong masked = ftype switch
                {
                    0 => (uint)val,
                    1 => val,
                    3 => (ushort)val,
                    _ => 0UL,
                };
                ctx.SetV(rd, new V128(masked, 0));
                return true;
            }

            // SCVTF (opcode == 2) / UCVTF (opcode == 3): Integer/Fixed -> FP
            if (opcode == 2 || opcode == 3)
            {
                bool isUnsigned = opcode == 3;
                ulong raw = ctx.ReadRegOrZero(rn);
                double dval;
                if (isUnsigned)
                {
                    dval = sf ? (double)raw : (double)(uint)raw;
                }
                else
                {
                    dval = sf ? (double)(long)raw : (double)(int)(uint)raw;
                }

                if (fbits > 0)
                {
                    dval = Math.ScaleB(dval, -fbits);
                }

                if (ftype == 0)
                {
                    ctx.SetV(rd, new V128((float)dval));
                    return true;
                }
                if (ftype == 1)
                {
                    ctx.SetV(rd, new V128(dval));
                    return true;
                }
                if (ftype == 3)
                {
                    ctx.SetV(rd, new V128((ulong)BitConverter.HalfToUInt16Bits((Half)dval), 0));
                    return true;
                }
                return false;
            }

            // FCVT*S (opcode == 0) / FCVT*U (opcode == 1) / FCVTAS (opcode == 4) / FCVTAU (opcode == 5)
            if (opcode == 0 || opcode == 1 || opcode == 4 || opcode == 5)
            {
                bool isUnsigned = (opcode & 1) != 0;
                bool tiesAway = opcode >= 4;
                double src = ftype switch
                {
                    0 => ApplyFzF(ctx, ctx.GetV(rn).As<float>()),
                    1 => ApplyFzD(ctx, ctx.GetV(rn).As<double>()),
                    3 => (double)BitConverter.UInt16BitsToHalf(ctx.GetV(rn).As<ushort>()),
                    _ => 0.0,
                };

                if (fbits > 0)
                {
                    src = Math.ScaleB(src, fbits);
                }

                double rounded = tiesAway
                    ? Math.Round(src, MidpointRounding.AwayFromZero)
                    : RoundWithMode(src, rmode);

                ulong result = ConvertDoubleToInt(ctx, rounded, sf, isUnsigned);
                ctx.WriteRegOrDiscard(rd, result);
                return true;
            }

            return false;
        }

        private static bool ExecuteScalarFp1Src(InterpreterExecutionContext ctx, int ftype, int opcode, int rn, int rd)
        {
            // FCVT between precisions: opcode 4 (to FP32), 5 (to FP64), 7 (to FP16)
            if (opcode == 4 || opcode == 5 || opcode == 7)
            {
                double val = ftype switch
                {
                    0 => ApplyFzF(ctx, ctx.GetV(rn).As<float>()),
                    1 => ApplyFzD(ctx, ctx.GetV(rn).As<double>()),
                    3 => (double)BitConverter.UInt16BitsToHalf(ctx.GetV(rn).As<ushort>()),
                    _ => double.NaN,
                };

                switch (opcode)
                {
                    case 4: ctx.SetV(rd, new V128(CanonicalizeF(ctx, (float)val))); return true;
                    case 5: ctx.SetV(rd, new V128(CanonicalizeD(ctx, val))); return true;
                    case 7: ctx.SetV(rd, new V128((ulong)BitConverter.HalfToUInt16Bits((Half)val), 0)); return true;
                }
            }

            if (ftype == 0) // FP32
            {
                uint raw = ctx.GetV(rn).As<uint>();
                float v = ApplyFzF(ctx, BitConverter.UInt32BitsToSingle(raw));
                float res;
                switch (opcode)
                {
                    case 0: ctx.SetV(rd, new V128((ulong)raw, 0)); return true;                      // FMOV
                    case 1: ctx.SetV(rd, new V128((ulong)(raw & 0x7FFF_FFFFu), 0)); return true;     // FABS
                    case 2: ctx.SetV(rd, new V128((ulong)(raw ^ 0x8000_0000u), 0)); return true;     // FNEG
                    case 3: res = MathF.Sqrt(v); break;                                              // FSQRT
                    case 8: res = MathF.Round(v, MidpointRounding.ToEven); break;                    // FRINTN
                    case 9: res = MathF.Ceiling(v); break;                                           // FRINTP
                    case 10: res = MathF.Floor(v); break;                                            // FRINTM
                    case 11: res = MathF.Truncate(v); break;                                         // FRINTZ
                    case 12: res = MathF.Round(v, MidpointRounding.AwayFromZero); break;             // FRINTA
                    case 14:                                                                         // FRINTX
                    case 15: res = (float)RoundWithFpcr(ctx, v); break;                              // FRINTI
                    default: return false;
                }
                ctx.SetV(rd, new V128(CanonicalizeF(ctx, res)));
                return true;
            }
            else if (ftype == 1) // FP64
            {
                ulong raw = ctx.GetV(rn).As<ulong>();
                double v = ApplyFzD(ctx, BitConverter.UInt64BitsToDouble(raw));
                double res;
                switch (opcode)
                {
                    case 0: ctx.SetV(rd, new V128(raw, 0)); return true;
                    case 1: ctx.SetV(rd, new V128(raw & 0x7FFF_FFFF_FFFF_FFFFUL, 0)); return true;
                    case 2: ctx.SetV(rd, new V128(raw ^ 0x8000_0000_0000_0000UL, 0)); return true;
                    case 3: res = Math.Sqrt(v); break;
                    case 8: res = Math.Round(v, MidpointRounding.ToEven); break;
                    case 9: res = Math.Ceiling(v); break;
                    case 10: res = Math.Floor(v); break;
                    case 11: res = Math.Truncate(v); break;
                    case 12: res = Math.Round(v, MidpointRounding.AwayFromZero); break;
                    case 14:
                    case 15: res = RoundWithFpcr(ctx, v); break;
                    default: return false;
                }
                ctx.SetV(rd, new V128(CanonicalizeD(ctx, res)));
                return true;
            }
            else if (ftype == 3) // FP16
            {
                ushort raw = ctx.GetV(rn).As<ushort>();
                float v = (float)BitConverter.UInt16BitsToHalf(raw);
                float res;
                switch (opcode)
                {
                    case 0: ctx.SetV(rd, new V128((ulong)raw, 0)); return true;
                    case 1: ctx.SetV(rd, new V128((ulong)(raw & 0x7FFFu), 0)); return true;
                    case 2: ctx.SetV(rd, new V128((ulong)(raw ^ 0x8000u), 0)); return true;
                    case 3: res = MathF.Sqrt(v); break;
                    case 8: res = MathF.Round(v, MidpointRounding.ToEven); break;
                    case 9: res = MathF.Ceiling(v); break;
                    case 10: res = MathF.Floor(v); break;
                    case 11: res = MathF.Truncate(v); break;
                    case 12: res = MathF.Round(v, MidpointRounding.AwayFromZero); break;
                    case 14:
                    case 15: res = (float)RoundWithFpcr(ctx, v); break;
                    default: return false;
                }
                ctx.SetV(rd, new V128((ulong)BitConverter.HalfToUInt16Bits((Half)res), 0));
                return true;
            }

            return false;
        }

        private static bool ExecuteScalarFp2Src(InterpreterExecutionContext ctx, int ftype, int opcode, int rn, int rm, int rd)
        {
            if (ftype == 0)
            {
                float a = ApplyFzF(ctx, ctx.GetV(rn).As<float>());
                float b = ApplyFzF(ctx, ctx.GetV(rm).As<float>());
                float res = opcode switch
                {
                    0 => a * b,                // FMUL
                    1 => FpDivF(ctx, a, b),    // FDIV
                    2 => a + b,                // FADD
                    3 => a - b,                // FSUB
                    4 => FpMaxF(a, b),         // FMAX
                    5 => FpMinF(a, b),         // FMIN
                    6 => FpMaxNmF(a, b),       // FMAXNM
                    7 => FpMinNmF(a, b),       // FMINNM
                    8 => -(a * b),             // FNMUL
                    _ => float.NaN,
                };
                if (opcode > 8) return false;
                ctx.SetV(rd, new V128(CanonicalizeF(ctx, res)));
                return true;
            }
            else if (ftype == 1)
            {
                double a = ApplyFzD(ctx, ctx.GetV(rn).As<double>());
                double b = ApplyFzD(ctx, ctx.GetV(rm).As<double>());
                double res = opcode switch
                {
                    0 => a * b,
                    1 => FpDivD(ctx, a, b),
                    2 => a + b,
                    3 => a - b,
                    4 => FpMaxD(a, b),
                    5 => FpMinD(a, b),
                    6 => FpMaxNmD(a, b),
                    7 => FpMinNmD(a, b),
                    8 => -(a * b),
                    _ => double.NaN,
                };
                if (opcode > 8) return false;
                ctx.SetV(rd, new V128(CanonicalizeD(ctx, res)));
                return true;
            }
            else if (ftype == 3)
            {
                float a = (float)BitConverter.UInt16BitsToHalf(ctx.GetV(rn).As<ushort>());
                float b = (float)BitConverter.UInt16BitsToHalf(ctx.GetV(rm).As<ushort>());
                float res = opcode switch
                {
                    0 => a * b,
                    1 => FpDivF(ctx, a, b),
                    2 => a + b,
                    3 => a - b,
                    4 => FpMaxF(a, b),
                    5 => FpMinF(a, b),
                    6 => FpMaxNmF(a, b),
                    7 => FpMinNmF(a, b),
                    8 => -(a * b),
                    _ => float.NaN,
                };
                if (opcode > 8) return false;
                ctx.SetV(rd, new V128((ulong)BitConverter.HalfToUInt16Bits((Half)res), 0));
                return true;
            }

            return false;
        }

        private static void ExecuteScalarFpCompare(
            InterpreterExecutionContext ctx,
            int ftype,
            int rn,
            int rm,
            bool withZero,
            bool signaling)
        {
            double a, b;
            if (ftype == 0)
            {
                a = ApplyFzF(ctx, ctx.GetV(rn).As<float>());
                b = withZero ? 0.0 : ApplyFzF(ctx, ctx.GetV(rm).As<float>());
            }
            else if (ftype == 1)
            {
                a = ApplyFzD(ctx, ctx.GetV(rn).As<double>());
                b = withZero ? 0.0 : ApplyFzD(ctx, ctx.GetV(rm).As<double>());
            }
            else
            {
                a = (double)BitConverter.UInt16BitsToHalf(ctx.GetV(rn).As<ushort>());
                b = withZero ? 0.0 : (double)BitConverter.UInt16BitsToHalf(ctx.GetV(rm).As<ushort>());
            }

            if (double.IsNaN(a) || double.IsNaN(b))
            {
                if (signaling)
                {
                    ctx.Fpsr |= FpsrIoc;
                }
                // ARM64 unordered: N=0, Z=0, C=1, V=1
                ctx.SetNzcv(false, false, true, true);
            }
            else if (a == b)
            {
                // Equal: N=0, Z=1, C=1, V=0
                ctx.SetNzcv(false, true, true, false);
            }
            else if (a < b)
            {
                // Less than: N=1, Z=0, C=0, V=0
                ctx.SetNzcv(true, false, false, false);
            }
            else
            {
                // Greater than: N=0, Z=0, C=1, V=0
                ctx.SetNzcv(false, false, true, false);
            }
        }

        // =====================================================================
        // ADVANCED SIMD (NEON / ASIMD) LOAD / STORE MULTIPLE & SINGLE STRUCTURES
        // =====================================================================

        public static bool ExecuteSimdLoadStoreStructure(
            InterpreterExecutionContext ctx,
            IMemoryManager mem,
            ulong pc,
            uint insn)
        {
            bool isQ = ((insn >> 30) & 1u) != 0;
            bool isLoad = ((insn >> 22) & 1u) != 0;
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rt = (int)(insn & 0x1Fu);
            ulong baseAddr = ctx.ReadRegOrSp(rn);

            // Multiple structures: 0 Q 001100 0/1 L 00000/Rm opcode[15:12] size[11:10] Rn Rt
            bool isPostIndex = ((insn >> 23) & 1u) != 0;
            bool isSingleStruct = ((insn >> 24) & 1u) != 0;

            if (!isSingleStruct)
            {
                int rm = (int)((insn >> 16) & 0x1Fu);
                int opcode = (int)((insn >> 12) & 0xFu);
                int size = (int)((insn >> 10) & 3u);
                int elemBytes = 1 << size;
                int regBytes = isQ ? 16 : 8;
                int elemsPerReg = regBytes / elemBytes;

                int rpt, selem;
                switch (opcode)
                {
                    case 0b0000: rpt = 1; selem = 4; break; // LD4/ST4
                    case 0b0010: rpt = 4; selem = 1; break; // LD1/ST1 (4 regs)
                    case 0b0100: rpt = 1; selem = 3; break; // LD3/ST3
                    case 0b0110: rpt = 3; selem = 1; break; // LD1/ST1 (3 regs)
                    case 0b0111: rpt = 1; selem = 1; break; // LD1/ST1 (1 reg)
                    case 0b1000: rpt = 1; selem = 2; break; // LD2/ST2
                    case 0b1010: rpt = 2; selem = 1; break; // LD1/ST1 (2 regs)
                    default:
                        ctx.OnUndefined(pc, unchecked((int)insn));
                        return false;
                }

                ulong offs = 0;
                int tt = rt;
                for (int r = 0; r < rpt; r++)
                {
                    if (selem == 1)
                    {
                        if (isLoad)
                        {
                            ctx.SetV(tt, ReadSimdPartial(mem, baseAddr + offs, regBytes));
                        }
                        else
                        {
                            WriteSimdPartial(mem, baseAddr + offs, regBytes, ctx.GetV(tt));
                        }
                        offs += (ulong)regBytes;
                        tt = (tt + 1) & 31;
                    }
                    else
                    {
                        Span<V128> regs = stackalloc V128[4];
                        if (!isLoad)
                        {
                            for (int s = 0; s < selem; s++) regs[s] = ctx.GetV((tt + s) & 31);
                        }

                        for (int e = 0; e < elemsPerReg; e++)
                        {
                            for (int s = 0; s < selem; s++)
                            {
                                if (isLoad)
                                {
                                    ulong v = ReadElem(mem, baseAddr + offs, size);
                                    SetElem(ref regs[s], e, size, v);
                                }
                                else
                                {
                                    WriteElem(mem, baseAddr + offs, size, GetElem(regs[s], e, size));
                                }
                                offs += (ulong)elemBytes;
                            }
                        }

                        if (isLoad)
                        {
                            for (int s = 0; s < selem; s++) ctx.SetV((tt + s) & 31, regs[s]);
                        }
                        tt = (tt + selem) & 31;
                    }
                }

                if (isPostIndex)
                {
                    ulong inc = rm == 31 ? offs : ctx.ReadRegOrZero(rm);
                    ctx.WriteRegOrSp(rn, unchecked(baseAddr + inc));
                }

                return false;
            }
            else
            {
                // Single structure & Replicate (LD1R/LD2R/LD3R/LD4R, LD1..4 single lane, ST1..4 single lane)
                int rm = (int)((insn >> 16) & 0x1Fu);
                int rBit = (int)((insn >> 21) & 1u);
                int opcode = (int)((insn >> 13) & 7u);
                int sBit = (int)((insn >> 12) & 1u);
                int size = (int)((insn >> 10) & 3u);

                bool replicate = false;
                int selem = ((opcode & 1) << 1) | rBit;
                selem += 1;
                int scale;
                int index = 0;

                switch (opcode >> 1)
                {
                    case 0: // 8-bit
                        scale = 0;
                        index = ((isQ ? 1 : 0) << 3) | (sBit << 2) | size;
                        break;
                    case 1: // 16-bit
                        scale = 1;
                        index = ((isQ ? 1 : 0) << 2) | (sBit << 1) | (size >> 1);
                        break;
                    case 2: // 32-bit or 64-bit
                        if ((size & 1) == 0)
                        {
                            scale = 2;
                            index = ((isQ ? 1 : 0) << 1) | sBit;
                        }
                        else
                        {
                            scale = 3;
                            index = isQ ? 1 : 0;
                        }
                        break;
                    case 3: // LDnR replicate (load only)
                        if (!isLoad)
                        {
                            ctx.OnUndefined(pc, unchecked((int)insn));
                            return false;
                        }
                        replicate = true;
                        scale = size;
                        break;
                    default:
                        ctx.OnUndefined(pc, unchecked((int)insn));
                        return false;
                }

                int elemBytes = 1 << scale;
                ulong offs = 0;

                if (replicate)
                {
                    int regBytes = isQ ? 16 : 8;
                    int lanes = regBytes / elemBytes;
                    for (int s = 0; s < selem; s++)
                    {
                        ulong val = ReadElem(mem, baseAddr + offs, scale);
                        V128 vec = V128.Zero;
                        for (int e = 0; e < lanes; e++)
                        {
                            SetElem(ref vec, e, scale, val);
                        }
                        ctx.SetV((rt + s) & 31, vec);
                        offs += (ulong)elemBytes;
                    }
                }
                else
                {
                    for (int s = 0; s < selem; s++)
                    {
                        int regIdx = (rt + s) & 31;
                        if (isLoad)
                        {
                            V128 vec = ctx.GetV(regIdx);
                            ulong val = ReadElem(mem, baseAddr + offs, scale);
                            SetElem(ref vec, index, scale, val);
                            ctx.SetV(regIdx, vec);
                        }
                        else
                        {
                            ulong val = GetElem(ctx.GetV(regIdx), index, scale);
                            WriteElem(mem, baseAddr + offs, scale, val);
                        }
                        offs += (ulong)elemBytes;
                    }
                }

                if (isPostIndex)
                {
                    ulong inc = rm == 31 ? offs : ctx.ReadRegOrZero(rm);
                    ctx.WriteRegOrSp(rn, unchecked(baseAddr + inc));
                }

                return false;
            }
        }

        // =====================================================================
        // ADVANCED SIMD (NEON / ASIMD) DATA PROCESSING
        // =====================================================================

        private static bool TryExecuteAdvancedSimd(InterpreterExecutionContext ctx, uint insn)
        {
            // 1. Advanced SIMD Copy (DUP elem/GPR, SMOV, UMOV, INS GPR/elem):
            // 0 Q[30] op[29] 01110000 imm5[20:16] 0 imm4[14:11] 1 Rn Rd  (scalar DUP has bit[30]=1, bit[29]=1, bits[28:21]=01111000)
            if ((insn & 0x9FE0_8400u) == 0x0E00_0400u || (insn & 0xFFE0_FC00u) == 0x5E00_0400u)
            {
                return TryExecuteSimdCopy(ctx, insn);
            }

            // 2. Advanced SIMD Table Lookup (TBL / TBX):
            // 0 Q[30] 001110 00 0 Rm[20:16] 0 len[14:13] op[12] 00 Rn Rd
            if ((insn & 0xBFE0_8C00u) == 0x0E00_0000u)
            {
                return TryExecuteSimdTbl(ctx, insn);
            }

            // 3. Advanced SIMD Permute (UZP1, TRN1, ZIP1, UZP2, TRN2, ZIP2):
            // 0 Q[30] 001110 size[23:22] 0 Rm[20:16] 0 opcode[14:12] 10 Rn Rd
            if ((insn & 0xBF20_8C00u) == 0x0E00_0800u)
            {
                return TryExecuteSimdPermute(ctx, insn);
            }

            // 4. Advanced SIMD Extract (EXT):
            // 0 Q[30] 101110 00 0 Rm[20:16] 0 imm4[14:11] 0 Rn Rd
            if ((insn & 0xBFE0_8400u) == 0x2E00_0000u)
            {
                bool isQ = ((insn >> 30) & 1u) != 0;
                int rm = (int)((insn >> 16) & 0x1Fu);
                int imm4 = (int)((insn >> 11) & 0xFu);
                int rn = (int)((insn >> 5) & 0x1Fu);
                int rd = (int)(insn & 0x1Fu);

                int bytes = isQ ? 16 : 8;
                if (!isQ && imm4 >= 8) return false;

                V128 vn = ctx.GetV(rn);
                V128 vm = ctx.GetV(rm);
                V128 res = V128.Zero;
                for (int i = 0; i < bytes; i++)
                {
                    int srcIdx = i + imm4;
                    byte b = srcIdx < bytes ? vn.Extract<byte>(srcIdx) : vm.Extract<byte>(srcIdx - bytes);
                    res.Insert(i, b);
                }
                ctx.SetV(rd, res);
                return true;
            }

            // 5. Advanced SIMD Modified Immediate (MOVI, MVNI, ORR imm, BIC imm, FMOV vec imm):
            // 0 Q[30] op[29] 0111100000 a b c cmode[15:12] 01 d e f g h Rd
            if ((insn & 0x9FF8_0C00u) == 0x0F00_0400u)
            {
                return TryExecuteSimdModifiedImm(ctx, insn);
            }

            // 6. Advanced SIMD Shift by Immediate (Vector & Scalar):
            // Vector: 0 Q[30] U[29] 011110 immh[22:19] immb[18:16] opcode[15:11] 1 Rn Rd (immh != 0)
            // Scalar: 0 1 U[29] 111110 immh[22:19] immb[18:16] opcode[15:11] 1 Rn Rd (immh != 0)
            if (((insn & 0x9F80_0400u) == 0x0F00_0400u || (insn & 0xDF80_0400u) == 0x5F00_0400u)
                && ((insn >> 19) & 0xFu) != 0)
            {
                return TryExecuteSimdShiftImm(ctx, insn);
            }

            // 7. Advanced SIMD Across Lanes (ADDV, SADDLV, UADDLV, SMAXV, UMAXV, SMINV, UMINV, FMAXV, FMINV, FMAXNMV, FMINNMV):
            // 0 Q[30] U[29] 01110 size[23:22] 11000 opcode[16:12] 10 Rn Rd
            if ((insn & 0x9F3E_0C00u) == 0x0E30_0800u)
            {
                return TryExecuteSimdAcrossLanes(ctx, insn);
            }

            // 8. Advanced SIMD 2-Reg Misc (Vector & Scalar):
            // Vector: 0 Q[30] U[29] 01110 size[23:22] 10000 opcode[16:12] 10 Rn Rd
            // Scalar: 0 1 U[29] 11110 size[23:22] 10000 opcode[16:12] 10 Rn Rd
            if ((insn & 0x9F3E_0C00u) == 0x0E20_0800u || (insn & 0xDF3E_0C00u) == 0x5E20_0800u)
            {
                return TryExecuteSimd2RegMisc(ctx, insn);
            }

            // 8b. Advanced SIMD 3-Same Extra (SQRDMLAH, SQRDMLSH, SDOT, UDOT):
            // Vector: 0 Q[30] U[29] 01110 size[23:22] 0 Rm[20:16] 1 opcode[14:11] 1 Rn Rd
            // Scalar: 0 1 U[29] 11110 size[23:22] 0 Rm[20:16] 1 opcode[14:11] 1 Rn Rd
            if ((insn & 0x9F20_8400u) == 0x0E00_8400u || (insn & 0xDF20_8400u) == 0x5E00_8400u)
            {
                return TryExecuteSimd3SameExtra(ctx, insn);
            }

            // 9. Advanced SIMD 3-Same (Vector & Scalar):
            // Vector: 0 Q[30] U[29] 01110 size[23:22] 1 Rm[20:16] opcode[15:11] 1 Rn Rd
            // Scalar: 0 1 U[29] 11110 size[23:22] 1 Rm[20:16] opcode[15:11] 1 Rn Rd
            if ((insn & 0x9F20_0400u) == 0x0E20_0400u || (insn & 0xDF20_0400u) == 0x5E20_0400u)
            {
                return TryExecuteSimd3Same(ctx, insn);
            }

            // 10. Advanced SIMD 3-Different (SADDL, UADDL, SSUBL, USUBL, SADDW, UADDW, SSUBW, USUBW, SMULL, UMULL, SMLAL, UMLAL, SMLSL, UMLSL, PMULL):
            // 0 Q[30] U[29] 01110 size[23:22] 1 Rm[20:16] opcode[15:12] 00 Rn Rd
            if ((insn & 0x9F20_0C00u) == 0x0E20_0000u)
            {
                return TryExecuteSimd3Diff(ctx, insn);
            }

            // 11. Advanced SIMD Vector/Scalar Indexed Element (MUL, MLA, MLS, FMUL, FMLA, FMLS, FMULX, SMULL, UMULL, SMLAL, UMLAL):
            // Vector: 0 Q[30] U[29] 01111 size[23:22] L[21] M[20] Rm[19:16] opcode[15:12] H[11] 0 Rn Rd
            // Scalar: 0 1 U[29] 11111 size[23:22] L[21] M[20] Rm[19:16] opcode[15:12] H[11] 0 Rn Rd
            if ((insn & 0x9F00_0400u) == 0x0F00_0000u || (insn & 0xDF00_0400u) == 0x5F00_0000u)
            {
                return TryExecuteSimdIndexed(ctx, insn);
            }

            // 12. Advanced SIMD Scalar Pairwise (ADDP, FADDP, FMAXP, FMINP, FMAXNMP, FMINNMP):
            // 0 1 U[29] 11110 size[23:22] 11000 opcode[16:12] 10 Rn Rd
            if ((insn & 0xDF3E_0C00u) == 0x5E30_0800u)
            {
                return TryExecuteSimdScalarPairwise(ctx, insn);
            }

            return false;
        }

        private static bool TryExecuteSimdCopy(InterpreterExecutionContext ctx, uint insn)
        {
            bool isScalar = ((insn >> 28) & 1u) != 0;
            bool isQ = ((insn >> 30) & 1u) != 0;
            bool op = ((insn >> 29) & 1u) != 0;
            int imm5 = (int)((insn >> 16) & 0x1Fu);
            int imm4 = (int)((insn >> 11) & 0xFu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            if (imm5 == 0) return false;
            int size = BitOperations.TrailingZeroCount((uint)imm5);
            if (size > 3) return false;
            int index = imm5 >> (size + 1);

            if (isScalar)
            {
                // Scalar DUP Vd, Vn.<Ts>[index]
                ulong val = GetElem(ctx.GetV(rn), index, size);
                V128 res = V128.Zero;
                SetElem(ref res, 0, size, val);
                ctx.SetV(rd, res);
                return true;
            }

            if (op)
            {
                // INS Vd.<Ts>[dstIdx], Vn.<Ts>[srcIdx]
                int srcIdx = imm4 >> size;
                V128 dst = ctx.GetV(rd);
                ulong val = GetElem(ctx.GetV(rn), srcIdx, size);
                SetElem(ref dst, index, size, val);
                ctx.SetV(rd, dst);
                return true;
            }

            switch (imm4)
            {
                case 0b0000: // DUP Vd.<T>, Vn.<Ts>[index]
                {
                    ulong val = GetElem(ctx.GetV(rn), index, size);
                    int lanes = (isQ ? 16 : 8) >> size;
                    V128 res = V128.Zero;
                    for (int i = 0; i < lanes; i++) SetElem(ref res, i, size, val);
                    ctx.SetV(rd, res);
                    return true;
                }
                case 0b0001: // DUP Vd.<T>, Rn
                {
                    ulong val = ctx.ReadRegOrZero(rn);
                    int lanes = (isQ ? 16 : 8) >> size;
                    V128 res = V128.Zero;
                    for (int i = 0; i < lanes; i++) SetElem(ref res, i, size, val);
                    ctx.SetV(rd, res);
                    return true;
                }
                case 0b0101: // SMOV Wd/Xd, Vn.<Ts>[index]
                {
                    ulong raw = GetElem(ctx.GetV(rn), index, size);
                    long sval = SignExtendElem(raw, size);
                    ctx.WriteRegOrDiscard(rd, isQ ? (ulong)sval : (uint)(int)sval);
                    return true;
                }
                case 0b0111: // UMOV Wd/Xd, Vn.<Ts>[index]
                {
                    ulong raw = GetElem(ctx.GetV(rn), index, size);
                    ctx.WriteRegOrDiscard(rd, raw);
                    return true;
                }
                case 0b0011: // INS Vd.<Ts>[index], Rn
                {
                    V128 dst = ctx.GetV(rd);
                    SetElem(ref dst, index, size, ctx.ReadRegOrZero(rn));
                    ctx.SetV(rd, dst);
                    return true;
                }
                default:
                    return false;
            }
        }

        private static bool TryExecuteSimdTbl(InterpreterExecutionContext ctx, uint insn)
        {
            bool isQ = ((insn >> 30) & 1u) != 0;
            int rm = (int)((insn >> 16) & 0x1Fu);
            int len = (int)((insn >> 13) & 3u) + 1;
            bool isTbx = ((insn >> 12) & 1u) != 0;
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            Span<byte> table = stackalloc byte[64];
            for (int r = 0; r < len; r++)
            {
                V128 vr = ctx.GetV((rn + r) & 31);
                for (int b = 0; b < 16; b++)
                {
                    table[r * 16 + b] = vr.Extract<byte>(b);
                }
            }

            int totalBytes = len * 16;
            int outBytes = isQ ? 16 : 8;
            V128 idxVec = ctx.GetV(rm);
            V128 res = isTbx ? ctx.GetV(rd) : V128.Zero;
            if (!isQ) res = new V128(res.Extract<ulong>(0), 0);

            for (int i = 0; i < outBytes; i++)
            {
                byte idx = idxVec.Extract<byte>(i);
                if (idx < totalBytes)
                {
                    res.Insert(i, table[idx]);
                }
                else if (!isTbx)
                {
                    res.Insert(i, (byte)0);
                }
            }

            ctx.SetV(rd, res);
            return true;
        }

        private static bool TryExecuteSimdPermute(InterpreterExecutionContext ctx, uint insn)
        {
            bool isQ = ((insn >> 30) & 1u) != 0;
            int size = (int)((insn >> 22) & 3u);
            int rm = (int)((insn >> 16) & 0x1Fu);
            int opcode = (int)((insn >> 12) & 7u);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            int lanes = (isQ ? 16 : 8) >> size;
            if (lanes < 2) return false;

            V128 vn = ctx.GetV(rn);
            V128 vm = ctx.GetV(rm);
            V128 res = V128.Zero;

            switch (opcode)
            {
                case 1: // UZP1
                case 5: // UZP2
                {
                    int part = opcode == 5 ? 1 : 0;
                    int half = lanes / 2;
                    for (int i = 0; i < half; i++)
                    {
                        SetElem(ref res, i, size, GetElem(vn, 2 * i + part, size));
                        SetElem(ref res, half + i, size, GetElem(vm, 2 * i + part, size));
                    }
                    break;
                }
                case 2: // TRN1
                case 6: // TRN2
                {
                    int part = opcode == 6 ? 1 : 0;
                    for (int i = 0; i < lanes; i += 2)
                    {
                        SetElem(ref res, i, size, GetElem(vn, i + part, size));
                        SetElem(ref res, i + 1, size, GetElem(vm, i + part, size));
                    }
                    break;
                }
                case 3: // ZIP1
                case 7: // ZIP2
                {
                    int baseIdx = opcode == 7 ? (lanes / 2) : 0;
                    for (int i = 0; i < lanes / 2; i++)
                    {
                        SetElem(ref res, 2 * i, size, GetElem(vn, baseIdx + i, size));
                        SetElem(ref res, 2 * i + 1, size, GetElem(vm, baseIdx + i, size));
                    }
                    break;
                }
                default:
                    return false;
            }

            ctx.SetV(rd, res);
            return true;
        }

        private static bool TryExecuteSimdModifiedImm(InterpreterExecutionContext ctx, uint insn)
        {
            bool isQ = ((insn >> 30) & 1u) != 0;
            bool op = ((insn >> 29) & 1u) != 0;
            int cmode = (int)((insn >> 12) & 0xFu);
            int rd = (int)(insn & 0x1Fu);
            byte imm8 = (byte)((((insn >> 16) & 7u) << 5) | ((insn >> 5) & 0x1Fu));

            ulong imm64 = 0;
            bool isOrr = false;
            bool isBic = false;

            if (!op)
            {
                if ((cmode & 0b1001) == 0b0000) // MOVI 32-bit shifted
                {
                    int shift = ((cmode >> 1) & 3) * 8;
                    uint w = (uint)imm8 << shift;
                    imm64 = w | ((ulong)w << 32);
                }
                else if ((cmode & 0b1001) == 0b0001) // ORR 32-bit shifted
                {
                    int shift = ((cmode >> 1) & 3) * 8;
                    uint w = (uint)imm8 << shift;
                    imm64 = w | ((ulong)w << 32);
                    isOrr = true;
                }
                else if ((cmode & 0b1101) == 0b1000) // MOVI 16-bit shifted
                {
                    int shift = ((cmode >> 1) & 1) * 8;
                    ushort h = (ushort)((uint)imm8 << shift);
                    imm64 = h | ((ulong)h << 16) | ((ulong)h << 32) | ((ulong)h << 48);
                }
                else if ((cmode & 0b1101) == 0b1001) // ORR 16-bit shifted
                {
                    int shift = ((cmode >> 1) & 1) * 8;
                    ushort h = (ushort)((uint)imm8 << shift);
                    imm64 = h | ((ulong)h << 16) | ((ulong)h << 32) | ((ulong)h << 48);
                    isOrr = true;
                }
                else if (cmode == 0b1100 || cmode == 0b1101) // MOVI 32-bit shifting ones
                {
                    uint w = cmode == 0b1100 ? (((uint)imm8 << 8) | 0xFFu) : (((uint)imm8 << 16) | 0xFFFFu);
                    imm64 = w | ((ulong)w << 32);
                }
                else if (cmode == 0b1110) // MOVI 8-bit
                {
                    imm64 = 0x0101_0101_0101_0101UL * imm8;
                }
                else if (cmode == 0b1111) // FMOV 32-bit vector
                {
                    uint w = (uint)BitConverter.SingleToInt32Bits(ExpandFpImm32(imm8));
                    imm64 = w | ((ulong)w << 32);
                }
                else
                {
                    return false;
                }
            }
            else
            {
                if ((cmode & 0b1001) == 0b0000) // MVNI 32-bit
                {
                    int shift = ((cmode >> 1) & 3) * 8;
                    uint w = ~((uint)imm8 << shift);
                    imm64 = w | ((ulong)w << 32);
                }
                else if ((cmode & 0b1001) == 0b0001) // BIC 32-bit
                {
                    int shift = ((cmode >> 1) & 3) * 8;
                    uint w = (uint)imm8 << shift;
                    imm64 = w | ((ulong)w << 32);
                    isBic = true;
                }
                else if ((cmode & 0b1101) == 0b1000) // MVNI 16-bit
                {
                    int shift = ((cmode >> 1) & 1) * 8;
                    ushort h = (ushort)~((uint)imm8 << shift);
                    imm64 = h | ((ulong)h << 16) | ((ulong)h << 32) | ((ulong)h << 48);
                }
                else if ((cmode & 0b1101) == 0b1001) // BIC 16-bit
                {
                    int shift = ((cmode >> 1) & 1) * 8;
                    ushort h = (ushort)((uint)imm8 << shift);
                    imm64 = h | ((ulong)h << 16) | ((ulong)h << 32) | ((ulong)h << 48);
                    isBic = true;
                }
                else if (cmode == 0b1100 || cmode == 0b1101) // MVNI shifting ones
                {
                    uint w = cmode == 0b1100 ? ~(((uint)imm8 << 8) | 0xFFu) : ~(((uint)imm8 << 16) | 0xFFFFu);
                    imm64 = w | ((ulong)w << 32);
                }
                else if (cmode == 0b1110) // MOVI 64-bit (scalar/vector)
                {
                    ulong expanded = 0;
                    for (int b = 0; b < 8; b++)
                    {
                        if (((imm8 >> b) & 1) != 0) expanded |= 0xFFUL << (b * 8);
                    }
                    imm64 = expanded;
                }
                else if (cmode == 0b1111 && isQ) // FMOV 64-bit vector (2D)
                {
                    imm64 = (ulong)BitConverter.DoubleToInt64Bits(ExpandFpImm64(imm8));
                }
                else
                {
                    return false;
                }
            }

            V128 immVec = isQ ? new V128(imm64, imm64) : new V128(imm64, 0);
            if (isOrr)
            {
                V128 cur = ctx.GetV(rd);
                ctx.SetV(rd, isQ ? (cur | immVec) : new V128(cur.Extract<ulong>(0) | imm64, 0));
            }
            else if (isBic)
            {
                V128 cur = ctx.GetV(rd);
                ctx.SetV(rd, isQ ? (cur & ~immVec) : new V128(cur.Extract<ulong>(0) & ~imm64, 0));
            }
            else
            {
                ctx.SetV(rd, immVec);
            }

            return true;
        }

        private static bool TryExecuteSimdShiftImm(InterpreterExecutionContext ctx, uint insn)
        {
            bool isScalar = ((insn >> 28) & 1u) != 0;
            bool isQ = isScalar || (((insn >> 30) & 1u) != 0);
            bool uBit = ((insn >> 29) & 1u) != 0;
            int immh = (int)((insn >> 19) & 0xFu);
            int immb = (int)((insn >> 16) & 7u);
            int opcode = (int)((insn >> 11) & 0x1Fu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            int size = 31 - BitOperations.LeadingZeroCount((uint)immh);
            int esize = 8 << size;
            int imm7 = (immh << 3) | immb;
            int shiftLeft = imm7 - esize;
            int shiftRight = (esize * 2) - imm7;

            int lanes = isScalar ? 1 : ((isQ ? 16 : 8) >> size);
            V128 vn = ctx.GetV(rn);
            V128 vd = ctx.GetV(rd);
            V128 res = V128.Zero;

            switch (opcode)
            {
                case 0b00000: // SSHR / USHR
                case 0b00010: // SRSHR / URSHR
                case 0b00001: // SSRA / USRA
                case 0b00011: // SRSRA / URSRA
                {
                    bool round = (opcode & 2) != 0;
                    bool accum = (opcode & 1) != 0;
                    for (int i = 0; i < lanes; i++)
                    {
                        ulong val = GetElem(vn, i, size);
                        ulong shifted;
                        if (uBit)
                        {
                            ulong r = (round && shiftRight > 0 && shiftRight <= 64) ? (1UL << (shiftRight - 1)) : 0UL;
                            shifted = shiftRight >= 64 ? ((round && shiftRight == 64 && (val >> 63) != 0) ? 1UL : 0UL) : unchecked(val + r) >> shiftRight;
                            if (round && shiftRight > 0 && shiftRight < 64 && unchecked(val + r) < val)
                            {
                                shifted = (val >> shiftRight) + (((val >> (shiftRight - 1)) & 1UL));
                            }
                        }
                        else
                        {
                            long sv = SignExtendElem(val, size);
                            long s = shiftRight >= 64 ? (sv < 0 ? -1L : 0L) : (sv >> shiftRight);
                            if (round && shiftRight > 0 && shiftRight <= 64)
                            {
                                long bit = shiftRight == 64 ? ((sv < 0) ? 1L : 0L) : ((sv >> (shiftRight - 1)) & 1L);
                                s += bit;
                            }
                            shifted = (ulong)s;
                        }

                        if (accum)
                        {
                            shifted = unchecked(GetElem(vd, i, size) + shifted);
                        }
                        SetElem(ref res, i, size, shifted);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }

                case 0b01010: // SHL / SLI
                {
                    if (!uBit) // SHL
                    {
                        for (int i = 0; i < lanes; i++)
                        {
                            SetElem(ref res, i, size, GetElem(vn, i, size) << shiftLeft);
                        }
                    }
                    else // SLI
                    {
                        ulong mask = shiftLeft == 0 ? 0UL : ((1UL << shiftLeft) - 1UL);
                        for (int i = 0; i < lanes; i++)
                        {
                            ulong keep = GetElem(vd, i, size) & mask;
                            ulong ins = GetElem(vn, i, size) << shiftLeft;
                            SetElem(ref res, i, size, keep | ins);
                        }
                    }
                    ctx.SetV(rd, res);
                    return true;
                }

                case 0b01000: // SRI (uBit==1)
                {
                    if (!uBit) return false;
                    ulong keepMask = shiftRight >= esize ? ulong.MaxValue : ~((1UL << (esize - shiftRight)) - 1UL);
                    for (int i = 0; i < lanes; i++)
                    {
                        ulong keep = GetElem(vd, i, size) & keepMask;
                        ulong ins = shiftRight >= 64 ? 0UL : (GetElem(vn, i, size) >> shiftRight);
                        SetElem(ref res, i, size, keep | ins);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }

                case 0b01100: // SQSHLU (U=1, signed-to-unsigned saturating shift left)
                {
                    if (!uBit) return false;
                    ulong maxU = ElemMask(size);
                    for (int i = 0; i < lanes; i++)
                    {
                        long sv = SignExtendElem(GetElem(vn, i, size), size);
                        ulong outVal;
                        if (sv < 0)
                        {
                            ctx.Fpsr |= FpsrQc;
                            outVal = 0UL;
                        }
                        else
                        {
                            UInt128 shifted = (UInt128)(ulong)sv << shiftLeft;
                            if (shifted > maxU)
                            {
                                ctx.Fpsr |= FpsrQc;
                                outVal = maxU;
                            }
                            else
                            {
                                outVal = (ulong)shifted;
                            }
                        }
                        SetElem(ref res, i, size, outVal);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }

                case 0b01110: // SQSHL (U=0) / UQSHL (U=1) immediate
                {
                    ulong maxU = ElemMask(size);
                    long maxS = (long)(maxU >> 1);
                    long minS = -maxS - 1;
                    for (int i = 0; i < lanes; i++)
                    {
                        ulong val = GetElem(vn, i, size);
                        ulong outVal;
                        if (uBit)
                        {
                            UInt128 shifted = (UInt128)val << shiftLeft;
                            if (shifted > maxU) { ctx.Fpsr |= FpsrQc; outVal = maxU; }
                            else outVal = (ulong)shifted;
                        }
                        else
                        {
                            long sv = SignExtendElem(val, size);
                            Int128 shifted = (Int128)sv << shiftLeft;
                            if (shifted > maxS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)maxS; }
                            else if (shifted < minS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)minS; }
                            else outVal = (ulong)(long)shifted;
                        }
                        SetElem(ref res, i, size, outVal);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }

                case 0b10000: // SHRN/SHRN2 (U=0) / SQSHRUN/SQSHRUN2 (U=1)
                case 0b10001: // RSHRN/RSHRN2 (U=0) / SQRSHRUN/SQRSHRUN2 (U=1)
                case 0b10010: // SQSHRN/SQSHRN2 (U=0) / UQSHRN/UQSHRN2 (U=1)
                case 0b10011: // SQRSHRN/SQRSHRN2 (U=0) / UQRSHRN/UQRSHRN2 (U=1)
                {
                    if (size >= 3) return false;
                    bool round = (opcode & 1) != 0;
                    bool isSatSignedToUnsigned = (opcode is 0b10000 or 0b10001) && uBit;
                    bool isSatSameSign = opcode is 0b10010 or 0b10011;
                    if (isScalar && !isSatSignedToUnsigned && !isSatSameSign) return false;

                    int srcSize = size + 1;
                    int count = isScalar ? 1 : (8 >> size);
                    res = (!isScalar && isQ) ? vd : V128.Zero;
                    int dstOffset = (!isScalar && isQ) ? count : 0;
                    ulong maxU = ElemMask(size);
                    long maxS = (long)(maxU >> 1);
                    long minS = -maxS - 1;

                    for (int i = 0; i < count; i++)
                    {
                        ulong rawSrc = GetElem(vn, i, srcSize);
                        ulong outVal;

                        if (isSatSignedToUnsigned)
                        {
                            long sv = SignExtendElem(rawSrc, srcSize);
                            Int128 shifted = round
                                ? (((Int128)sv + ((Int128)1 << (shiftRight - 1))) >> shiftRight)
                                : ((Int128)sv >> shiftRight);
                            if (shifted < 0) { ctx.Fpsr |= FpsrQc; outVal = 0UL; }
                            else if (shifted > (Int128)maxU) { ctx.Fpsr |= FpsrQc; outVal = maxU; }
                            else outVal = (ulong)shifted;
                        }
                        else if (isSatSameSign)
                        {
                            if (uBit)
                            {
                                UInt128 shifted = round
                                    ? (((UInt128)rawSrc + ((UInt128)1 << (shiftRight - 1))) >> shiftRight)
                                    : ((UInt128)rawSrc >> shiftRight);
                                if (shifted > maxU) { ctx.Fpsr |= FpsrQc; outVal = maxU; }
                                else outVal = (ulong)shifted;
                            }
                            else
                            {
                                long sv = SignExtendElem(rawSrc, srcSize);
                                Int128 shifted = round
                                    ? (((Int128)sv + ((Int128)1 << (shiftRight - 1))) >> shiftRight)
                                    : ((Int128)sv >> shiftRight);
                                if (shifted > maxS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)maxS; }
                                else if (shifted < minS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)minS; }
                                else outVal = (ulong)(long)shifted;
                            }
                        }
                        else
                        {
                            UInt128 shifted = round
                                ? (((UInt128)rawSrc + ((UInt128)1 << (shiftRight - 1))) >> shiftRight)
                                : ((UInt128)rawSrc >> shiftRight);
                            outVal = (ulong)shifted;
                        }

                        SetElem(ref res, dstOffset + i, size, outVal);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }

                case 0b10100: // SSHLL / SSHLL2 / USHLL / USHLL2 (widening shift left)
                {
                    if (isScalar || size >= 3) return false;
                    int dstSize = size + 1;
                    int count = 8 >> size;
                    int srcOffset = isQ ? count : 0;
                    for (int i = 0; i < count; i++)
                    {
                        ulong sv = GetElem(vn, srcOffset + i, size);
                        ulong widened = uBit ? sv : (ulong)SignExtendElem(sv, size);
                        SetElem(ref res, i, dstSize, widened << shiftLeft);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }

                case 0b11100: // SCVTF / UCVTF (fixed-point vector/scalar)
                case 0b11111: // FCVTZS / FCVTZU (fixed-point vector/scalar)
                {
                    bool toInt = opcode == 0b11111;
                    if (size < 2) return false; // 32-bit or 64-bit float lanes
                    int fbits = shiftRight;
                    for (int i = 0; i < lanes; i++)
                    {
                        if (size == 2)
                        {
                            if (!toInt)
                            {
                                uint raw = (uint)GetElem(vn, i, 2);
                                double d = uBit ? (double)raw : (double)(int)raw;
                                float f = (float)Math.ScaleB(d, -fbits);
                                SetElem(ref res, i, 2, (uint)BitConverter.SingleToInt32Bits(f));
                            }
                            else
                            {
                                float f = ApplyFzF(ctx, BitConverter.UInt32BitsToSingle((uint)GetElem(vn, i, 2)));
                                double d = Math.Truncate(Math.ScaleB(f, fbits));
                                SetElem(ref res, i, 2, ConvertDoubleToInt(ctx, d, is64: false, isUnsigned: uBit));
                            }
                        }
                        else
                        {
                            if (!toInt)
                            {
                                ulong raw = GetElem(vn, i, 3);
                                double d = uBit ? (double)raw : (double)(long)raw;
                                double r = Math.ScaleB(d, -fbits);
                                SetElem(ref res, i, 3, (ulong)BitConverter.DoubleToInt64Bits(r));
                            }
                            else
                            {
                                double d = ApplyFzD(ctx, BitConverter.UInt64BitsToDouble(GetElem(vn, i, 3)));
                                double r = Math.Truncate(Math.ScaleB(d, fbits));
                                SetElem(ref res, i, 3, ConvertDoubleToInt(ctx, r, is64: true, isUnsigned: uBit));
                            }
                        }
                    }
                    ctx.SetV(rd, res);
                    return true;
                }

                default:
                    return false;
            }
        }

        private static bool TryExecuteSimdAcrossLanes(InterpreterExecutionContext ctx, uint insn)
        {
            bool isQ = ((insn >> 30) & 1u) != 0;
            bool uBit = ((insn >> 29) & 1u) != 0;
            int size = (int)((insn >> 22) & 3u);
            int opcode = (int)((insn >> 12) & 0x1Fu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);
            V128 vn = ctx.GetV(rn);

            // FP across lanes: FMAXNMV (0x0C, uBit=1), FMAXV (0x0F, uBit=1), FMINNMV (0x0C, uBit=0? Actually U=1 for FMINNMV/FMINV with size[1]=1)
            if (opcode == 0b01100 || opcode == 0b01111)
            {
                bool isMin = (size & 2) != 0;
                bool isNm = opcode == 0b01100;
                int lanes = isQ ? 4 : 2;
                float acc = ApplyFzF(ctx, vn.Extract<float>(0));
                for (int i = 1; i < lanes; i++)
                {
                    float x = ApplyFzF(ctx, vn.Extract<float>(i));
                    acc = (isMin, isNm) switch
                    {
                        (false, false) => FpMaxF(acc, x),
                        (true, false) => FpMinF(acc, x),
                        (false, true) => FpMaxNmF(acc, x),
                        (true, true) => FpMinNmF(acc, x),
                    };
                }
                ctx.SetV(rd, new V128(CanonicalizeF(ctx, acc)));
                return true;
            }

            int elemCount = (isQ ? 16 : 8) >> size;
            V128 res = V128.Zero;

            switch (opcode)
            {
                case 0b00011: // SADDLV / UADDLV
                {
                    long sSum = 0;
                    ulong uSum = 0;
                    for (int i = 0; i < elemCount; i++)
                    {
                        ulong e = GetElem(vn, i, size);
                        if (uBit) uSum += e;
                        else sSum += SignExtendElem(e, size);
                    }
                    SetElem(ref res, 0, Math.Min(3, size + 1), uBit ? uSum : (ulong)sSum);
                    ctx.SetV(rd, res);
                    return true;
                }
                case 0b11011: // ADDV
                {
                    ulong sum = 0;
                    for (int i = 0; i < elemCount; i++) sum = unchecked(sum + GetElem(vn, i, size));
                    SetElem(ref res, 0, size, sum);
                    ctx.SetV(rd, res);
                    return true;
                }
                case 0b01010: // SMAXV / UMAXV
                case 0b11010: // SMINV / UMINV
                {
                    bool isMin = opcode == 0b11010;
                    ulong best = GetElem(vn, 0, size);
                    for (int i = 1; i < elemCount; i++)
                    {
                        ulong cur = GetElem(vn, i, size);
                        if (uBit)
                        {
                            best = isMin ? Math.Min(best, cur) : Math.Max(best, cur);
                        }
                        else
                        {
                            long sb = SignExtendElem(best, size);
                            long sc = SignExtendElem(cur, size);
                            best = (isMin ? (sc < sb) : (sc > sb)) ? cur : best;
                        }
                    }
                    SetElem(ref res, 0, size, best);
                    ctx.SetV(rd, res);
                    return true;
                }
                default:
                    return false;
            }
        }

        private static bool TryExecuteSimdScalarPairwise(InterpreterExecutionContext ctx, uint insn)
        {
            bool uBit = ((insn >> 29) & 1u) != 0;
            int size = (int)((insn >> 22) & 3u);
            int opcode = (int)((insn >> 12) & 0x1Fu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);
            V128 vn = ctx.GetV(rn);

            if (opcode == 0b11011 && !uBit && size == 3)
            {
                // ADDP Dd, Vn.2D
                ctx.SetV(rd, new V128(unchecked(vn.Extract<ulong>(0) + vn.Extract<ulong>(1)), 0));
                return true;
            }

            if (opcode == 0b01101 || opcode == 0b01100 || opcode == 0b01111)
            {
                bool isDouble = (size & 1) != 0;
                bool isMin = (size & 2) != 0;
                if (isDouble)
                {
                    double a = ApplyFzD(ctx, vn.Extract<double>(0));
                    double b = ApplyFzD(ctx, vn.Extract<double>(1));
                    double r = opcode switch
                    {
                        0b01101 => a + b, // FADDP
                        0b01100 => isMin ? FpMinNmD(a, b) : FpMaxNmD(a, b),
                        _ => isMin ? FpMinD(a, b) : FpMaxD(a, b),
                    };
                    ctx.SetV(rd, new V128(CanonicalizeD(ctx, r)));
                    return true;
                }
                else
                {
                    float a = ApplyFzF(ctx, vn.Extract<float>(0));
                    float b = ApplyFzF(ctx, vn.Extract<float>(1));
                    float r = opcode switch
                    {
                        0b01101 => a + b,
                        0b01100 => isMin ? FpMinNmF(a, b) : FpMaxNmF(a, b),
                        _ => isMin ? FpMinF(a, b) : FpMaxF(a, b),
                    };
                    ctx.SetV(rd, new V128(CanonicalizeF(ctx, r)));
                    return true;
                }
            }

            return false;
        }

        private static bool TryExecuteSimd2RegMisc(InterpreterExecutionContext ctx, uint insn)
        {
            bool isScalar = ((insn >> 28) & 1u) != 0;
            bool isQ = !isScalar && (((insn >> 30) & 1u) != 0);
            bool uBit = ((insn >> 29) & 1u) != 0;
            int size = (int)((insn >> 22) & 3u);
            int opcode = (int)((insn >> 12) & 0x1Fu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            V128 vn = ctx.GetV(rn);
            V128 res = V128.Zero;
            int regBytes = isQ ? 16 : 8;

            // Byte / reverse / popcnt / NOT / RBIT
            if (!isScalar)
            {
                if (opcode == 0b00000) // REV64 (uBit==0) / REV32 (uBit==1)
                {
                    int containerBytes = uBit ? 4 : 8;
                    int elemBytes = 1 << size;
                    int elemsPerContainer = containerBytes / elemBytes;
                    for (int c = 0; c < regBytes; c += containerBytes)
                    {
                        for (int e = 0; e < elemsPerContainer; e++)
                        {
                            int srcElem = (c / elemBytes) + (elemsPerContainer - 1 - e);
                            int dstElem = (c / elemBytes) + e;
                            SetElem(ref res, dstElem, size, GetElem(vn, srcElem, size));
                        }
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b00001 && !uBit) // REV16
                {
                    for (int i = 0; i < regBytes; i += 2)
                    {
                        res.Insert(i, vn.Extract<byte>(i + 1));
                        res.Insert(i + 1, vn.Extract<byte>(i));
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b00101 && size == 0) // CNT (uBit==0) / NOT (uBit==1) / RBIT (uBit==1, size==1)
                {
                    for (int i = 0; i < regBytes; i++)
                    {
                        byte b = vn.Extract<byte>(i);
                        res.Insert(i, uBit ? (byte)~b : (byte)BitOperations.PopCount(b));
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b00101 && size == 1 && uBit) // RBIT
                {
                    for (int i = 0; i < regBytes; i++)
                    {
                        byte b = vn.Extract<byte>(i);
                        byte rb = 0;
                        for (int k = 0; k < 8; k++) rb = (byte)((rb << 1) | ((b >> k) & 1));
                        res.Insert(i, rb);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b00100) // CLS (uBit==0) / CLZ (uBit==1)
                {
                    int lanes = regBytes >> size;
                    int bits = 8 << size;
                    for (int i = 0; i < lanes; i++)
                    {
                        ulong e = GetElem(vn, i, size);
                        int c;
                        if (uBit)
                        {
                            c = e == 0 ? bits : (BitOperations.LeadingZeroCount(e) - (64 - bits));
                        }
                        else
                        {
                            long se = SignExtendElem(e, size);
                            ulong x = (ulong)se ^ (ulong)(se >> 63);
                            c = x == 0 ? (bits - 1) : (BitOperations.LeadingZeroCount(x) - (64 - bits) - 1);
                            if (c < 0) c = 0;
                        }
                        SetElem(ref res, i, size, (ulong)c);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b00010 && size < 3) // SADDLP (U=0) / UADDLP (U=1)
                {
                    int dstSize = size + 1;
                    int dstLanes = regBytes >> dstSize;
                    for (int i = 0; i < dstLanes; i++)
                    {
                        ulong a = GetElem(vn, 2 * i, size);
                        ulong b = GetElem(vn, 2 * i + 1, size);
                        ulong sum = uBit
                            ? unchecked(a + b)
                            : unchecked((ulong)(SignExtendElem(a, size) + SignExtendElem(b, size)));
                        SetElem(ref res, i, dstSize, sum);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b00110 && size < 3) // SADALP (U=0) / UADALP (U=1)
                {
                    int dstSize = size + 1;
                    int dstLanes = regBytes >> dstSize;
                    V128 vdCur = ctx.GetV(rd);
                    for (int i = 0; i < dstLanes; i++)
                    {
                        ulong a = GetElem(vn, 2 * i, size);
                        ulong b = GetElem(vn, 2 * i + 1, size);
                        ulong pair = uBit
                            ? unchecked(a + b)
                            : unchecked((ulong)(SignExtendElem(a, size) + SignExtendElem(b, size)));
                        SetElem(ref res, i, dstSize, unchecked(GetElem(vdCur, i, dstSize) + pair));
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b10010 && size < 3) // XTN/XTN2 (U=0) / SQXTUN/SQXTUN2 (U=1)
                {
                    int srcSize = size + 1;
                    int count = 8 >> size;
                    res = isQ ? ctx.GetV(rd) : V128.Zero;
                    int dstOffset = isQ ? count : 0;
                    ulong maxU = ElemMask(size);
                    for (int i = 0; i < count; i++)
                    {
                        ulong raw = GetElem(vn, i, srcSize);
                        ulong outVal;
                        if (uBit)
                        {
                            long sv = SignExtendElem(raw, srcSize);
                            if (sv < 0) { ctx.Fpsr |= FpsrQc; outVal = 0UL; }
                            else if ((ulong)sv > maxU) { ctx.Fpsr |= FpsrQc; outVal = maxU; }
                            else outVal = (ulong)sv;
                        }
                        else
                        {
                            outVal = raw;
                        }
                        SetElem(ref res, dstOffset + i, size, outVal);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b10011 && uBit && size < 3) // SHLL / SHLL2 (shift left long by esize)
                {
                    int dstSize = size + 1;
                    int count = 8 >> size;
                    int srcOffset = isQ ? count : 0;
                    int shift = 8 << size;
                    for (int i = 0; i < count; i++)
                    {
                        ulong sv = GetElem(vn, srcOffset + i, size);
                        SetElem(ref res, i, dstSize, sv << shift);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b10110 && size < 2) // FCVTN/FCVTN2 (U=0) / FCVTXN/FCVTXN2 (U=1, size=1)
                {
                    int count = size == 1 ? 2 : 4;
                    res = isQ ? ctx.GetV(rd) : V128.Zero;
                    int dstOffset = isQ ? count : 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (size == 1)
                        {
                            double dv = ApplyFzD(ctx, vn.Extract<double>(i));
                            float f = (float)dv;
                            if (uBit && !double.IsNaN(dv) && !double.IsInfinity(dv) && (double)f != dv)
                            {
                                uint fbits = (uint)BitConverter.SingleToInt32Bits(f);
                                fbits |= 1u; // round-to-odd when inexact
                                f = BitConverter.UInt32BitsToSingle(fbits);
                            }
                            res.Insert(dstOffset + i, CanonicalizeF(ctx, f));
                        }
                        else if (!uBit)
                        {
                            Half h = (Half)ApplyFzF(ctx, vn.Extract<float>(i));
                            res.Insert(dstOffset + i, BitConverter.HalfToUInt16Bits(h));
                        }
                        else
                        {
                            return false;
                        }
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b10111 && !uBit && size < 2) // FCVTL / FCVTL2 (float->double / half->float)
                {
                    int count = size == 1 ? 2 : 4;
                    int srcOffset = isQ ? count : 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (size == 1)
                        {
                            double d = ApplyFzF(ctx, vn.Extract<float>(srcOffset + i));
                            res.Insert(i, CanonicalizeD(ctx, d));
                        }
                        else
                        {
                            float f = (float)BitConverter.UInt16BitsToHalf(vn.Extract<ushort>(srcOffset + i));
                            res.Insert(i, CanonicalizeF(ctx, f));
                        }
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
                if (opcode == 0b11100 && size == 2) // URECPE (U=0) / URSQRTE (U=1) on 32-bit unsigned lanes
                {
                    int lanes = regBytes >> 2;
                    for (int i = 0; i < lanes; i++)
                    {
                        uint x = (uint)GetElem(vn, i, 2);
                        uint est;
                        if (!uBit) // URECPE
                        {
                            est = (x & 0x8000_0000u) == 0
                                ? 0xFFFF_FFFFu
                                : (uint)Math.Clamp((ulong)(4294967296.0 * (4294967296.0 / (double)x)), 0UL, 0xFFFF_FFFFUL);
                        }
                        else // URSQRTE
                        {
                            est = (x & 0xC000_0000u) == 0
                                ? 0xFFFF_FFFFu
                                : (uint)Math.Clamp((ulong)(4294967296.0 / Math.Sqrt((double)x / 4294967296.0)), 0UL, 0xFFFF_FFFFUL);
                        }
                        SetElem(ref res, i, 2, est);
                    }
                    ctx.SetV(rd, res);
                    return true;
                }
            }

            // Scalar/Vector saturating narrow: SQXTUN (0b10010, U=1, scalar), SQXTN/UQXTN (0b10100, vector & scalar)
            if ((opcode == 0b10010 && isScalar && uBit && size < 3) || (opcode == 0b10100 && size < 3))
            {
                int srcSize = size + 1;
                int count = isScalar ? 1 : (8 >> size);
                res = (!isScalar && isQ) ? ctx.GetV(rd) : V128.Zero;
                int dstOffset = (!isScalar && isQ) ? count : 0;
                ulong maxU = ElemMask(size);
                long maxS = (long)(maxU >> 1);
                long minS = -maxS - 1;
                bool signedToUnsigned = opcode == 0b10010;

                for (int i = 0; i < count; i++)
                {
                    ulong raw = GetElem(vn, i, srcSize);
                    ulong outVal;
                    if (signedToUnsigned)
                    {
                        long sv = SignExtendElem(raw, srcSize);
                        if (sv < 0) { ctx.Fpsr |= FpsrQc; outVal = 0UL; }
                        else if ((ulong)sv > maxU) { ctx.Fpsr |= FpsrQc; outVal = maxU; }
                        else outVal = (ulong)sv;
                    }
                    else if (uBit) // UQXTN
                    {
                        if (raw > maxU) { ctx.Fpsr |= FpsrQc; outVal = maxU; }
                        else outVal = raw;
                    }
                    else // SQXTN
                    {
                        long sv = SignExtendElem(raw, srcSize);
                        if (sv > maxS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)maxS; }
                        else if (sv < minS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)minS; }
                        else outVal = (ulong)sv;
                    }
                    SetElem(ref res, dstOffset + i, size, outVal);
                }
                ctx.SetV(rd, res);
                return true;
            }

            // Vector/Scalar SUQADD (0b00011, U=0) / USQADD (0b00011, U=1) / SQABS (0b00111, U=0) / SQNEG (0b00111, U=1)
            if (opcode is 0b00011 or 0b00111)
            {
                int lanes = isScalar ? 1 : (regBytes >> size);
                V128 vdCur = ctx.GetV(rd);
                ulong maxU = ElemMask(size);
                long maxS = (long)(maxU >> 1);
                long minS = -maxS - 1;
                for (int i = 0; i < lanes; i++)
                {
                    ulong src = GetElem(vn, i, size);
                    ulong outVal;
                    if (opcode == 0b00111) // SQABS / SQNEG
                    {
                        long sv = SignExtendElem(src, size);
                        if (!uBit) // SQABS
                        {
                            if (sv == minS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)maxS; }
                            else outVal = (ulong)(sv < 0 ? -sv : sv);
                        }
                        else // SQNEG
                        {
                            if (sv == minS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)maxS; }
                            else outVal = (ulong)(-sv);
                        }
                    }
                    else if (!uBit) // SUQADD: signed dest + unsigned src -> signed sat
                    {
                        Int128 sum = (Int128)SignExtendElem(GetElem(vdCur, i, size), size) + (Int128)src;
                        if (sum > maxS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)maxS; }
                        else if (sum < minS) { ctx.Fpsr |= FpsrQc; outVal = (ulong)minS; }
                        else outVal = (ulong)(long)sum;
                    }
                    else // USQADD: unsigned dest + signed src -> unsigned sat
                    {
                        Int128 sum = (Int128)GetElem(vdCur, i, size) + (Int128)SignExtendElem(src, size);
                        if (sum > (Int128)maxU) { ctx.Fpsr |= FpsrQc; outVal = maxU; }
                        else if (sum < 0) { ctx.Fpsr |= FpsrQc; outVal = 0UL; }
                        else outVal = (ulong)sum;
                    }
                    SetElem(ref res, i, size, outVal);
                }
                ctx.SetV(rd, res);
                return true;
            }

            // Integer compares against zero & ABS/NEG:
            // CMGT #0 (0x08, U=0), CMGE #0 (0x08, U=1), CMEQ #0 (0x09, U=0), CMLE #0 (0x09, U=1), CMLT #0 (0x0A, U=0)
            // ABS (0x0B, U=0), NEG (0x0B, U=1)
            if (opcode is 0b01000 or 0b01001 or 0b01010 or 0b01011)
            {
                int lanes = isScalar ? 1 : (regBytes >> size);
                ulong allOnes = ElemMask(size);
                for (int i = 0; i < lanes; i++)
                {
                    long sv = SignExtendElem(GetElem(vn, i, size), size);
                    ulong outVal = (opcode, uBit) switch
                    {
                        (0b01000, false) => sv > 0 ? allOnes : 0UL,    // CMGT #0
                        (0b01000, true) => sv >= 0 ? allOnes : 0UL,    // CMGE #0
                        (0b01001, false) => sv == 0 ? allOnes : 0UL,   // CMEQ #0
                        (0b01001, true) => sv <= 0 ? allOnes : 0UL,    // CMLE #0
                        (0b01010, false) => sv < 0 ? allOnes : 0UL,    // CMLT #0
                        (0b01011, false) => (ulong)(sv < 0 ? unchecked(-sv) : sv), // ABS
                        (0b01011, true) => (ulong)unchecked(-sv),      // NEG
                        _ => 0UL,
                    };
                    SetElem(ref res, i, size, outVal);
                }
                ctx.SetV(rd, res);
                return true;
            }

            // FP 2-reg misc (size[1]=fp op family, size[0]=0:FP32 / 1:FP64)
            bool isDouble = (size & 1) != 0;
            bool szHi = (size & 2) != 0;
            int fpLanes = isScalar ? 1 : (isDouble ? (isQ ? 2 : 1) : (isQ ? 4 : 2));

            // FABS (opcode=0x0F, U=0, szHi=1), FNEG (opcode=0x0F, U=1, szHi=1), FSQRT (opcode=0x1F, U=1, szHi=1)
            // FCMEQ/FCMGT/FCMGE/FCMLE/FCMLT #0 (opcode=0x0C/0x0D/0x0E)
            // SCVTF/UCVTF (opcode=0x1D, szHi=0), FCVTZS/FCVTZU (opcode=0x1B, szHi=1), FCVTNS/FCVTNU (0x1A, szHi=0),
            // FCVTMS/FCVTMU (0x1B, szHi=0), FCVTPS/FCVTPU (0x1A, szHi=1), FCVTAS/FCVTAU (0x1C, szHi=0)
            // FRINTN/P/M/Z/A/X/I (0x18/0x19), FRECPE (0x1D, U=0, szHi=1), FRSQRTE (0x1D, U=1, szHi=1)
            if (opcode is 0b01100 or 0b01101 or 0b01110 or 0b01111 or 0b11000 or 0b11001 or 0b11010 or 0b11011 or 0b11100 or 0b11101 or 0b11111)
            {
                for (int i = 0; i < fpLanes; i++)
                {
                    if (isDouble)
                    {
                        ulong raw = vn.Extract<ulong>(i);
                        double d = ApplyFzD(ctx, BitConverter.UInt64BitsToDouble(raw));
                        ulong outBits;
                        if (opcode == 0b01111 && szHi) // FABS / FNEG
                        {
                            outBits = uBit ? (raw ^ 0x8000_0000_0000_0000UL) : (raw & 0x7FFF_FFFF_FFFF_FFFFUL);
                        }
                        else if (opcode == 0b11111 && szHi && uBit) // FSQRT
                        {
                            outBits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, Math.Sqrt(d)));
                        }
                        else if (opcode == 0b01100 && szHi) // FCMGT #0 (U=0) / FCMGE #0 (U=1)
                        {
                            outBits = (uBit ? (d >= 0.0) : (d > 0.0)) ? ulong.MaxValue : 0UL;
                        }
                        else if (opcode == 0b01101 && szHi) // FCMEQ #0 (U=0) / FCMLE #0 (U=1)
                        {
                            outBits = (uBit ? (d <= 0.0) : (d == 0.0)) ? ulong.MaxValue : 0UL;
                        }
                        else if (opcode == 0b01110 && szHi && !uBit) // FCMLT #0
                        {
                            outBits = (d < 0.0) ? ulong.MaxValue : 0UL;
                        }
                        else if (opcode == 0b11101 && !szHi) // SCVTF / UCVTF
                        {
                            double f = uBit ? (double)raw : (double)(long)raw;
                            outBits = (ulong)BitConverter.DoubleToInt64Bits(f);
                        }
                        else if (opcode == 0b11101 && szHi) // FRECPE (U=0) / FRSQRTE (U=1)
                        {
                            double est = uBit ? (1.0 / Math.Sqrt(d)) : (1.0 / d);
                            outBits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, est));
                        }
                        else if (opcode == 0b11011 && szHi) // FCVTZS / FCVTZU
                        {
                            outBits = ConvertDoubleToInt(ctx, Math.Truncate(d), is64: true, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11010 && !szHi) // FCVTNS / FCVTNU
                        {
                            outBits = ConvertDoubleToInt(ctx, Math.Round(d, MidpointRounding.ToEven), is64: true, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11010 && szHi) // FCVTPS / FCVTPU
                        {
                            outBits = ConvertDoubleToInt(ctx, Math.Ceiling(d), is64: true, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11011 && !szHi) // FCVTMS / FCVTMU
                        {
                            outBits = ConvertDoubleToInt(ctx, Math.Floor(d), is64: true, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11100 && !szHi) // FCVTAS / FCVTAU
                        {
                            outBits = ConvertDoubleToInt(ctx, Math.Round(d, MidpointRounding.AwayFromZero), is64: true, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11000 || opcode == 0b11001) // FRINT*
                        {
                            double r = (opcode, uBit, szHi) switch
                            {
                                (0b11000, false, false) => Math.Round(d, MidpointRounding.ToEven),       // FRINTN
                                (0b11000, false, true) => Math.Floor(d),                                 // FRINTM
                                (0b11000, true, false) => Math.Round(d, MidpointRounding.AwayFromZero),  // FRINTA
                                (0b11000, true, true) => Math.Ceiling(d),                                // FRINTP
                                (0b11001, false, true) => Math.Truncate(d),                              // FRINTZ
                                _ => RoundWithFpcr(ctx, d),                                              // FRINTX / FRINTI
                            };
                            outBits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, r));
                        }
                        else
                        {
                            return false;
                        }
                        res.Insert(i, outBits);
                    }
                    else
                    {
                        uint raw = vn.Extract<uint>(i);
                        float f = ApplyFzF(ctx, BitConverter.UInt32BitsToSingle(raw));
                        uint outBits;
                        if (opcode == 0b01111 && szHi) // FABS / FNEG
                        {
                            outBits = uBit ? (raw ^ 0x8000_0000u) : (raw & 0x7FFF_FFFFu);
                        }
                        else if (opcode == 0b11111 && szHi && uBit) // FSQRT
                        {
                            outBits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, MathF.Sqrt(f)));
                        }
                        else if (opcode == 0b01100 && szHi)
                        {
                            outBits = (uBit ? (f >= 0f) : (f > 0f)) ? uint.MaxValue : 0u;
                        }
                        else if (opcode == 0b01101 && szHi)
                        {
                            outBits = (uBit ? (f <= 0f) : (f == 0f)) ? uint.MaxValue : 0u;
                        }
                        else if (opcode == 0b01110 && szHi && !uBit)
                        {
                            outBits = (f < 0f) ? uint.MaxValue : 0u;
                        }
                        else if (opcode == 0b11101 && !szHi) // SCVTF / UCVTF
                        {
                            float cvt = uBit ? (float)raw : (float)(int)raw;
                            outBits = (uint)BitConverter.SingleToInt32Bits(cvt);
                        }
                        else if (opcode == 0b11101 && szHi) // FRECPE / FRSQRTE
                        {
                            float est = uBit ? (1f / MathF.Sqrt(f)) : (1f / f);
                            outBits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, est));
                        }
                        else if (opcode == 0b11011 && szHi) // FCVTZS / FCVTZU
                        {
                            outBits = (uint)ConvertDoubleToInt(ctx, Math.Truncate(f), is64: false, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11010 && !szHi)
                        {
                            outBits = (uint)ConvertDoubleToInt(ctx, Math.Round(f, MidpointRounding.ToEven), is64: false, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11010 && szHi)
                        {
                            outBits = (uint)ConvertDoubleToInt(ctx, Math.Ceiling(f), is64: false, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11011 && !szHi)
                        {
                            outBits = (uint)ConvertDoubleToInt(ctx, Math.Floor(f), is64: false, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11100 && !szHi)
                        {
                            outBits = (uint)ConvertDoubleToInt(ctx, Math.Round(f, MidpointRounding.AwayFromZero), is64: false, isUnsigned: uBit);
                        }
                        else if (opcode == 0b11000 || opcode == 0b11001)
                        {
                            float r = (opcode, uBit, szHi) switch
                            {
                                (0b11000, false, false) => MathF.Round(f, MidpointRounding.ToEven),
                                (0b11000, false, true) => MathF.Floor(f),
                                (0b11000, true, false) => MathF.Round(f, MidpointRounding.AwayFromZero),
                                (0b11000, true, true) => MathF.Ceiling(f),
                                (0b11001, false, true) => MathF.Truncate(f),
                                _ => (float)RoundWithFpcr(ctx, f),
                            };
                            outBits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, r));
                        }
                        else
                        {
                            return false;
                        }
                        res.Insert(i, outBits);
                    }
                }
                ctx.SetV(rd, res);
                return true;
            }

            return false;
        }

        private static bool TryExecuteSimd3Same(InterpreterExecutionContext ctx, uint insn)
        {
            bool isScalar = ((insn >> 28) & 1u) != 0;
            bool isQ = !isScalar && (((insn >> 30) & 1u) != 0);
            bool uBit = ((insn >> 29) & 1u) != 0;
            int size = (int)((insn >> 22) & 3u);
            int rm = (int)((insn >> 16) & 0x1Fu);
            int opcode = (int)((insn >> 11) & 0x1Fu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            V128 vn = ctx.GetV(rn);
            V128 vm = ctx.GetV(rm);
            V128 vd = ctx.GetV(rd);
            V128 res = V128.Zero;
            int regBytes = isQ ? 16 : 8;

            // Bitwise vector operations: opcode == 0b00011 (AND, BIC, ORR, ORN, EOR, BSL, BIT, BIF)
            if (!isScalar && opcode == 0b00011)
            {
                V128 outVec = (uBit, size) switch
                {
                    (false, 0) => vn & vm,                         // AND
                    (false, 1) => vn & ~vm,                        // BIC
                    (false, 2) => vn | vm,                         // ORR / MOV
                    (false, 3) => vn | ~vm,                        // ORN
                    (true, 0) => vn ^ vm,                          // EOR
                    (true, 1) => (vn & vd) | (vm & ~vd),           // BSL
                    (true, 2) => (vn & vm) | (vd & ~vm),           // BIT
                    (true, 3) => (vn & ~vm) | (vd & vm),           // BIF
                    _ => V128.Zero,
                };
                ctx.SetV(rd, isQ ? outVec : new V128(outVec.Extract<ulong>(0), 0));
                return true;
            }

            // Floating-point 3-same ops (opcode 0b11000..0b11111)
            if (opcode >= 0b11000)
            {
                bool isDouble = (size & 1) != 0;
                bool szHi = (size & 2) != 0;
                int lanes = isScalar ? 1 : (isDouble ? (isQ ? 2 : 1) : (isQ ? 4 : 2));

                for (int i = 0; i < lanes; i++)
                {
                    if (isDouble)
                    {
                        double a = ApplyFzD(ctx, vn.Extract<double>(i));
                        double b = ApplyFzD(ctx, vm.Extract<double>(i));
                        double d = ApplyFzD(ctx, vd.Extract<double>(i));
                        ulong bits;
                        switch (opcode)
                        {
                            case 0b11000 when !uBit && !szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, FpMaxNmD(a, b))); break; // FMAXNM
                            case 0b11000 when !uBit && szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, FpMinNmD(a, b))); break;  // FMINNM
                            case 0b11000 when uBit && !isScalar: // FMAXNMP (szHi=0) / FMINNMP (szHi=1)
                            {
                                int half = lanes / 2;
                                double p0 = i < half ? ApplyFzD(ctx, vn.Extract<double>(2 * i)) : ApplyFzD(ctx, vm.Extract<double>(2 * (i - half)));
                                double p1 = i < half ? ApplyFzD(ctx, vn.Extract<double>(2 * i + 1)) : ApplyFzD(ctx, vm.Extract<double>(2 * (i - half) + 1));
                                bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, szHi ? FpMinNmD(p0, p1) : FpMaxNmD(p0, p1)));
                                break;
                            }
                            case 0b11001 when !uBit && !szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, Math.FusedMultiplyAdd(a, b, d))); break; // FMLA
                            case 0b11001 when !uBit && szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, Math.FusedMultiplyAdd(-a, b, d))); break; // FMLS
                            case 0b11010 when !uBit && !szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, a + b)); break; // FADD
                            case 0b11010 when !uBit && szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, a - b)); break; // FSUB
                            case 0b11010 when uBit && szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, Math.Abs(a - b))); break; // FABD
                            case 0b11010 when uBit && !szHi && !isScalar: // FADDP
                            {
                                int half = lanes / 2;
                                double p0 = i < half ? ApplyFzD(ctx, vn.Extract<double>(2 * i)) : ApplyFzD(ctx, vm.Extract<double>(2 * (i - half)));
                                double p1 = i < half ? ApplyFzD(ctx, vn.Extract<double>(2 * i + 1)) : ApplyFzD(ctx, vm.Extract<double>(2 * (i - half) + 1));
                                bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, p0 + p1));
                                break;
                            }
                            case 0b11011 when uBit && !szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, a * b)); break; // FMUL
                            case 0b11011 when !uBit && !szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, FpMulxD(a, b))); break; // FMULX
                            case 0b11111 when uBit && !szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, FpDivD(ctx, a, b))); break; // FDIV
                            case 0b11110 when !uBit && !szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, FpMaxD(a, b))); break; // FMAX
                            case 0b11110 when !uBit && szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, FpMinD(a, b))); break; // FMIN
                            case 0b11110 when uBit && !isScalar: // FMAXP (szHi=0) / FMINP (szHi=1)
                            {
                                int half = lanes / 2;
                                double p0 = i < half ? ApplyFzD(ctx, vn.Extract<double>(2 * i)) : ApplyFzD(ctx, vm.Extract<double>(2 * (i - half)));
                                double p1 = i < half ? ApplyFzD(ctx, vn.Extract<double>(2 * i + 1)) : ApplyFzD(ctx, vm.Extract<double>(2 * (i - half) + 1));
                                bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, szHi ? FpMinD(p0, p1) : FpMaxD(p0, p1)));
                                break;
                            }
                            case 0b11100 when !uBit && !szHi: bits = (a == b) ? ulong.MaxValue : 0UL; break; // FCMEQ
                            case 0b11100 when uBit && !szHi: bits = (a >= b) ? ulong.MaxValue : 0UL; break;  // FCMGE
                            case 0b11100 when uBit && szHi: bits = (a > b) ? ulong.MaxValue : 0UL; break;    // FCMGT
                            case 0b11101 when uBit && !szHi: bits = (Math.Abs(a) >= Math.Abs(b)) ? ulong.MaxValue : 0UL; break; // FACGE
                            case 0b11101 when uBit && szHi: bits = (Math.Abs(a) > Math.Abs(b)) ? ulong.MaxValue : 0UL; break;   // FACGT
                            case 0b11111 when !uBit && !szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, 2.0 - a * b)); break; // FRECPS
                            case 0b11111 when !uBit && szHi: bits = (ulong)BitConverter.DoubleToInt64Bits(CanonicalizeD(ctx, (3.0 - a * b) * 0.5)); break; // FRSQRTS
                            default: return false;
                        }
                        res.Insert(i, bits);
                    }
                    else
                    {
                        float a = ApplyFzF(ctx, vn.Extract<float>(i));
                        float b = ApplyFzF(ctx, vm.Extract<float>(i));
                        float d = ApplyFzF(ctx, vd.Extract<float>(i));
                        uint bits;
                        switch (opcode)
                        {
                            case 0b11000 when !uBit && !szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, FpMaxNmF(a, b))); break;
                            case 0b11000 when !uBit && szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, FpMinNmF(a, b))); break;
                            case 0b11000 when uBit && !isScalar: // FMAXNMP (szHi=0) / FMINNMP (szHi=1)
                            {
                                int half = lanes / 2;
                                float p0 = i < half ? ApplyFzF(ctx, vn.Extract<float>(2 * i)) : ApplyFzF(ctx, vm.Extract<float>(2 * (i - half)));
                                float p1 = i < half ? ApplyFzF(ctx, vn.Extract<float>(2 * i + 1)) : ApplyFzF(ctx, vm.Extract<float>(2 * (i - half) + 1));
                                bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, szHi ? FpMinNmF(p0, p1) : FpMaxNmF(p0, p1)));
                                break;
                            }
                            case 0b11001 when !uBit && !szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, MathF.FusedMultiplyAdd(a, b, d))); break;
                            case 0b11001 when !uBit && szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, MathF.FusedMultiplyAdd(-a, b, d))); break;
                            case 0b11010 when !uBit && !szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, a + b)); break;
                            case 0b11010 when !uBit && szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, a - b)); break;
                            case 0b11010 when uBit && szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, MathF.Abs(a - b))); break;
                            case 0b11010 when uBit && !szHi && !isScalar:
                            {
                                int half = lanes / 2;
                                float p0 = i < half ? ApplyFzF(ctx, vn.Extract<float>(2 * i)) : ApplyFzF(ctx, vm.Extract<float>(2 * (i - half)));
                                float p1 = i < half ? ApplyFzF(ctx, vn.Extract<float>(2 * i + 1)) : ApplyFzF(ctx, vm.Extract<float>(2 * (i - half) + 1));
                                bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, p0 + p1));
                                break;
                            }
                            case 0b11011 when uBit && !szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, a * b)); break;
                            case 0b11011 when !uBit && !szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, FpMulxF(a, b))); break;
                            case 0b11111 when uBit && !szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, FpDivF(ctx, a, b))); break;
                            case 0b11110 when !uBit && !szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, FpMaxF(a, b))); break;
                            case 0b11110 when !uBit && szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, FpMinF(a, b))); break;
                            case 0b11110 when uBit && !isScalar: // FMAXP (szHi=0) / FMINP (szHi=1)
                            {
                                int half = lanes / 2;
                                float p0 = i < half ? ApplyFzF(ctx, vn.Extract<float>(2 * i)) : ApplyFzF(ctx, vm.Extract<float>(2 * (i - half)));
                                float p1 = i < half ? ApplyFzF(ctx, vn.Extract<float>(2 * i + 1)) : ApplyFzF(ctx, vm.Extract<float>(2 * (i - half) + 1));
                                bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, szHi ? FpMinF(p0, p1) : FpMaxF(p0, p1)));
                                break;
                            }
                            case 0b11100 when !uBit && !szHi: bits = (a == b) ? uint.MaxValue : 0u; break;
                            case 0b11100 when uBit && !szHi: bits = (a >= b) ? uint.MaxValue : 0u; break;
                            case 0b11100 when uBit && szHi: bits = (a > b) ? uint.MaxValue : 0u; break;
                            case 0b11101 when uBit && !szHi: bits = (MathF.Abs(a) >= MathF.Abs(b)) ? uint.MaxValue : 0u; break;
                            case 0b11101 when uBit && szHi: bits = (MathF.Abs(a) > MathF.Abs(b)) ? uint.MaxValue : 0u; break;
                            case 0b11111 when !uBit && !szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, 2f - a * b)); break;
                            case 0b11111 when !uBit && szHi: bits = (uint)BitConverter.SingleToInt32Bits(CanonicalizeF(ctx, (3f - a * b) * 0.5f)); break;
                            default: return false;
                        }
                        res.Insert(i, bits);
                    }
                }
                ctx.SetV(rd, res);
                return true;
            }

            // Integer 3-same ops
            int elemCount = isScalar ? 1 : (regBytes >> size);
            ulong allOnes = ElemMask(size);

            for (int i = 0; i < elemCount; i++)
            {
                ulong a = GetElem(vn, i, size);
                ulong b = GetElem(vm, i, size);
                ulong d = GetElem(vd, i, size);
                long sa = SignExtendElem(a, size);
                long sb = SignExtendElem(b, size);
                ulong outVal;

                switch (opcode)
                {
                    case 0b00000 when !isScalar && size < 3: // SHADD (U=0) / UHADD (U=1)
                        outVal = uBit
                            ? (ulong)(((UInt128)a + (UInt128)b) >> 1)
                            : (ulong)(long)(((Int128)sa + (Int128)sb) >> 1);
                        break;
                    case 0b00001: // SQADD / UQADD
                        outVal = uBit ? SatAddUnsigned(ctx, a, b, size) : SatAddSigned(ctx, sa, sb, size);
                        break;
                    case 0b00010 when !isScalar && size < 3: // SRHADD (U=0) / URHADD (U=1)
                        outVal = uBit
                            ? (ulong)(((UInt128)a + (UInt128)b + 1) >> 1)
                            : (ulong)(long)(((Int128)sa + (Int128)sb + 1) >> 1);
                        break;
                    case 0b00100 when !isScalar && size < 3: // SHSUB (U=0) / UHSUB (U=1)
                        outVal = uBit
                            ? (ulong)(long)(((Int128)a - (Int128)b) >> 1)
                            : (ulong)(long)(((Int128)sa - (Int128)sb) >> 1);
                        break;
                    case 0b00101: // SQSUB / UQSUB
                        outVal = uBit ? SatSubUnsigned(ctx, a, b, size) : SatSubSigned(ctx, sa, sb, size);
                        break;
                    case 0b00110: // CMGT (U=0) / CMHI (U=1)
                        outVal = (uBit ? (a > b) : (sa > sb)) ? allOnes : 0UL;
                        break;
                    case 0b00111: // CMGE (U=0) / CMHS (U=1)
                        outVal = (uBit ? (a >= b) : (sa >= sb)) ? allOnes : 0UL;
                        break;
                    case 0b01000: // SSHL / USHL
                    case 0b01001: // SQSHL / UQSHL (bit[11]=1 -> saturating)
                    case 0b01010: // SRSHL / URSHL (bit[12]=1 -> rounding)
                    case 0b01011: // SQRSHL / UQRSHL (bits[12:11]=11 -> rounding + saturating)
                    {
                        bool sat = (opcode & 1) != 0;
                        bool round = (opcode & 2) != 0;
                        sbyte shift = (sbyte)(byte)b;
                        int bits = 8 << size;

                        if (shift >= 0)
                        {
                            if (!sat)
                            {
                                outVal = shift >= bits ? 0UL : (a << shift);
                            }
                            else if (uBit)
                            {
                                if (a == 0)
                                {
                                    outVal = 0UL;
                                }
                                else if (shift >= bits)
                                {
                                    ctx.Fpsr |= FpsrQc;
                                    outVal = allOnes;
                                }
                                else
                                {
                                    UInt128 shifted = (UInt128)a << shift;
                                    if (shifted > allOnes)
                                    {
                                        ctx.Fpsr |= FpsrQc;
                                        outVal = allOnes;
                                    }
                                    else
                                    {
                                        outVal = (ulong)shifted;
                                    }
                                }
                            }
                            else
                            {
                                long maxS = (long)(allOnes >> 1);
                                long minS = -maxS - 1;
                                if (sa == 0)
                                {
                                    outVal = 0UL;
                                }
                                else if (shift >= bits)
                                {
                                    ctx.Fpsr |= FpsrQc;
                                    outVal = sa > 0 ? (ulong)maxS : (ulong)minS;
                                }
                                else
                                {
                                    Int128 shifted = (Int128)sa << shift;
                                    if (shifted > maxS)
                                    {
                                        ctx.Fpsr |= FpsrQc;
                                        outVal = (ulong)maxS;
                                    }
                                    else if (shifted < minS)
                                    {
                                        ctx.Fpsr |= FpsrQc;
                                        outVal = (ulong)minS;
                                    }
                                    else
                                    {
                                        outVal = (ulong)(long)shifted;
                                    }
                                }
                            }
                        }
                        else
                        {
                            int rsh = -shift;
                            if (uBit)
                            {
                                if (!round)
                                {
                                    outVal = rsh >= bits ? 0UL : (a >> rsh);
                                }
                                else if (rsh < bits)
                                {
                                    outVal = (ulong)(((UInt128)a + ((UInt128)1 << (rsh - 1))) >> rsh);
                                }
                                else if (rsh == bits)
                                {
                                    outVal = (a >> (bits - 1)) & 1UL;
                                }
                                else
                                {
                                    outVal = 0UL;
                                }
                            }
                            else
                            {
                                if (!round)
                                {
                                    outVal = rsh >= bits ? (ulong)(sa < 0 ? -1L : 0L) : (ulong)(sa >> rsh);
                                }
                                else if (rsh < bits)
                                {
                                    outVal = (ulong)(long)(((Int128)sa + ((Int128)1 << (rsh - 1))) >> rsh);
                                }
                                else
                                {
                                    outVal = 0UL;
                                }
                            }
                        }
                        break;
                    }
                    case 0b01100 when !isScalar && size < 3: // SMAX / UMAX
                        outVal = uBit ? Math.Max(a, b) : (sa >= sb ? a : b);
                        break;
                    case 0b01101 when !isScalar && size < 3: // SMIN / UMIN
                        outVal = uBit ? Math.Min(a, b) : (sa <= sb ? a : b);
                        break;
                    case 0b01110 when !isScalar && size < 3: // SABD / UABD (overflow-safe)
                        outVal = uBit ? (a >= b ? a - b : b - a) : SignedAbsDiff(sa, sb);
                        break;
                    case 0b01111 when !isScalar && size < 3: // SABA / UABA (overflow-safe)
                        outVal = unchecked(d + (uBit ? (a >= b ? a - b : b - a) : SignedAbsDiff(sa, sb)));
                        break;
                    case 0b10000: // ADD (U=0) / SUB (U=1)
                        outVal = uBit ? unchecked(a - b) : unchecked(a + b);
                        break;
                    case 0b10001: // CMTST (U=0) / CMEQ (U=1)
                        outVal = (uBit ? (a == b) : ((a & b) != 0)) ? allOnes : 0UL;
                        break;
                    case 0b10010 when !isScalar && size < 3: // MLA (U=0) / MLS (U=1)
                        outVal = uBit ? unchecked(d - unchecked(a * b)) : unchecked(d + unchecked(a * b));
                        break;
                    case 0b10011 when !isScalar && size < 3: // MUL (U=0) / PMUL (U=1, size=0)
                        if (uBit)
                        {
                            if (size != 0) return false;
                            byte pa = (byte)a, pb = (byte)b, pr = 0;
                            for (int k = 0; k < 8; k++)
                            {
                                if (((pb >> k) & 1) != 0) pr ^= (byte)(pa << k);
                            }
                            outVal = pr;
                        }
                        else
                        {
                            outVal = unchecked(a * b);
                        }
                        break;
                    case 0b10100 when !isScalar && size < 3: // SMAXP (U=0) / UMAXP (U=1)
                    {
                        int half = elemCount / 2;
                        ulong p0 = i < half ? GetElem(vn, 2 * i, size) : GetElem(vm, 2 * (i - half), size);
                        ulong p1 = i < half ? GetElem(vn, 2 * i + 1, size) : GetElem(vm, 2 * (i - half) + 1, size);
                        outVal = uBit
                            ? Math.Max(p0, p1)
                            : (SignExtendElem(p0, size) >= SignExtendElem(p1, size) ? p0 : p1);
                        break;
                    }
                    case 0b10101 when !isScalar && size < 3: // SMINP (U=0) / UMINP (U=1) — fixes 0x0ea0ac02!
                    {
                        int half = elemCount / 2;
                        ulong p0 = i < half ? GetElem(vn, 2 * i, size) : GetElem(vm, 2 * (i - half), size);
                        ulong p1 = i < half ? GetElem(vn, 2 * i + 1, size) : GetElem(vm, 2 * (i - half) + 1, size);
                        outVal = uBit
                            ? Math.Min(p0, p1)
                            : (SignExtendElem(p0, size) <= SignExtendElem(p1, size) ? p0 : p1);
                        break;
                    }
                    case 0b10111 when !isScalar && !uBit: // ADDP (pairwise integer)
                    {
                        int half = elemCount / 2;
                        ulong p0 = i < half ? GetElem(vn, 2 * i, size) : GetElem(vm, 2 * (i - half), size);
                        ulong p1 = i < half ? GetElem(vn, 2 * i + 1, size) : GetElem(vm, 2 * (i - half) + 1, size);
                        outVal = unchecked(p0 + p1);
                        break;
                    }
                    case 0b10110 when size is 1 or 2: // SQDMULH (U=0) / SQRDMULH (U=1)
                    {
                        int bits = 8 << size;
                        Int128 prod = (Int128)sa * (Int128)sb * 2;
                        if (uBit) prod += (Int128)1 << (bits - 1);
                        Int128 shifted = prod >> bits;
                        long maxV = (1L << (bits - 1)) - 1L;
                        long minV = -(1L << (bits - 1));
                        if (shifted > maxV) { shifted = maxV; ctx.Fpsr |= FpsrQc; }
                        else if (shifted < minV) { shifted = minV; ctx.Fpsr |= FpsrQc; }
                        outVal = (ulong)(long)shifted;
                        break;
                    }
                    default:
                        return false;
                }

                SetElem(ref res, i, size, outVal);
            }

            ctx.SetV(rd, res);
            return true;
        }

        private static bool TryExecuteSimd3SameExtra(InterpreterExecutionContext ctx, uint insn)
        {
            bool isScalar = ((insn >> 28) & 1u) != 0;
            bool isQ = !isScalar && (((insn >> 30) & 1u) != 0);
            bool uBit = ((insn >> 29) & 1u) != 0;
            int size = (int)((insn >> 22) & 3u);
            int rm = (int)((insn >> 16) & 0x1Fu);
            int opcode = (int)((insn >> 11) & 0xFu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            V128 vn = ctx.GetV(rn);
            V128 vm = ctx.GetV(rm);
            V128 vd = ctx.GetV(rd);
            V128 res = V128.Zero;
            int regBytes = isQ ? 16 : 8;

            // SQRDMLAH (opcode=0b0000, U=1) / SQRDMLSH (opcode=0b0001, U=1)
            if (uBit && (opcode is 0b0000 or 0b0001) && (size is 1 or 2))
            {
                bool isSub = opcode == 0b0001;
                int bits = 8 << size;
                int lanes = isScalar ? 1 : (regBytes >> size);
                long maxV = (1L << (bits - 1)) - 1L;
                long minV = -(1L << (bits - 1));

                for (int i = 0; i < lanes; i++)
                {
                    long sa = SignExtendElem(GetElem(vn, i, size), size);
                    long sb = SignExtendElem(GetElem(vm, i, size), size);
                    long sd = SignExtendElem(GetElem(vd, i, size), size);
                    Int128 acc = ((Int128)sd << bits) + (isSub ? (-((Int128)sa * (Int128)sb * 2)) : ((Int128)sa * (Int128)sb * 2));
                    acc += (Int128)1 << (bits - 1);
                    Int128 shifted = acc >> bits;
                    if (shifted > maxV) { shifted = maxV; ctx.Fpsr |= FpsrQc; }
                    else if (shifted < minV) { shifted = minV; ctx.Fpsr |= FpsrQc; }
                    SetElem(ref res, i, size, (ulong)(long)shifted);
                }
                ctx.SetV(rd, res);
                return true;
            }

            // SDOT (opcode=0b0010, U=0, size=2) / UDOT (opcode=0b0010, U=1, size=2)
            if (!isScalar && opcode == 0b0010 && size == 2)
            {
                int lanes = isQ ? 4 : 2;
                for (int i = 0; i < lanes; i++)
                {
                    uint acc = (uint)GetElem(vd, i, 2);
                    for (int k = 0; k < 4; k++)
                    {
                        byte ba = vn.Extract<byte>(4 * i + k);
                        byte bb = vm.Extract<byte>(4 * i + k);
                        acc = uBit
                            ? unchecked(acc + (uint)ba * (uint)bb)
                            : unchecked(acc + (uint)((sbyte)ba * (sbyte)bb));
                    }
                    SetElem(ref res, i, 2, acc);
                }
                ctx.SetV(rd, res);
                return true;
            }

            return false;
        }

        private static bool TryExecuteSimd3Diff(InterpreterExecutionContext ctx, uint insn)
        {
            bool isQ = ((insn >> 30) & 1u) != 0;
            bool uBit = ((insn >> 29) & 1u) != 0;
            int size = (int)((insn >> 22) & 3u);
            int rm = (int)((insn >> 16) & 0x1Fu);
            int opcode = (int)((insn >> 12) & 0xFu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            if (size >= 3) return false;

            // Narrowing high-half ops: ADDHN/RADDHN (0b0100), SUBHN/RSUBHN (0b0110)
            if (opcode is 0b0100 or 0b0110)
            {
                int srcSize = size + 1;
                int lanesNarrow = 8 >> size;
                int shift = 8 << size;
                V128 vnN = ctx.GetV(rn);
                V128 vmN = ctx.GetV(rm);
                V128 resN = isQ ? ctx.GetV(rd) : V128.Zero;
                int dstOff = isQ ? lanesNarrow : 0;
                ulong roundBias = uBit ? (1UL << (shift - 1)) : 0UL;
                for (int i = 0; i < lanesNarrow; i++)
                {
                    ulong a = GetElem(vnN, i, srcSize);
                    ulong b = GetElem(vmN, i, srcSize);
                    ulong sum = opcode == 0b0100
                        ? unchecked(a + b + roundBias)
                        : unchecked(a - b + roundBias);
                    SetElem(ref resN, dstOff + i, size, sum >> shift);
                }
                ctx.SetV(rd, resN);
                return true;
            }

            int dstSize = size + 1;
            int lanes = 8 >> size;
            int partOffset = isQ ? lanes : 0;

            V128 vn = ctx.GetV(rn);
            V128 vm = ctx.GetV(rm);
            V128 vd = ctx.GetV(rd);
            V128 res = V128.Zero;

            for (int i = 0; i < lanes; i++)
            {
                ulong aRaw = GetElem(vn, partOffset + i, size);
                ulong bRaw = GetElem(vm, partOffset + i, size);
                ulong aWide = uBit ? aRaw : (ulong)SignExtendElem(aRaw, size);
                ulong bWide = uBit ? bRaw : (ulong)SignExtendElem(bRaw, size);
                ulong outVal;

                switch (opcode)
                {
                    case 0b0000: outVal = unchecked(aWide + bWide); break; // SADDL / UADDL
                    case 0b0001: outVal = unchecked(GetElem(vn, i, dstSize) + bWide); break; // SADDW / UADDW
                    case 0b0010: outVal = unchecked(aWide - bWide); break; // SSUBL / USUBL
                    case 0b0011: outVal = unchecked(GetElem(vn, i, dstSize) - bWide); break; // SSUBW / USUBW
                    case 0b0101: // SABAL / UABAL
                    {
                        ulong diff = uBit
                            ? (aWide >= bWide ? aWide - bWide : bWide - aWide)
                            : SignedAbsDiff((long)aWide, (long)bWide);
                        outVal = unchecked(GetElem(vd, i, dstSize) + diff);
                        break;
                    }
                    case 0b0111: // SABDL / UABDL (overflow-safe)
                        outVal = uBit
                            ? (aWide >= bWide ? aWide - bWide : bWide - aWide)
                            : SignedAbsDiff((long)aWide, (long)bWide);
                        break;
                    case 0b1000: outVal = unchecked(GetElem(vd, i, dstSize) + unchecked(aWide * bWide)); break; // SMLAL / UMLAL
                    case 0b1001 when !uBit && size is 1 or 2: // SQDMLAL
                    {
                        Int128 prod = (Int128)(long)aWide * (Int128)(long)bWide * 2;
                        Int128 acc = (Int128)SignExtendElem(GetElem(vd, i, dstSize), dstSize) + prod;
                        outVal = SatClampSigned(ctx, acc, dstSize);
                        break;
                    }
                    case 0b1010: outVal = unchecked(GetElem(vd, i, dstSize) - unchecked(aWide * bWide)); break; // SMLSL / UMLSL
                    case 0b1011 when !uBit && size is 1 or 2: // SQDMLSL
                    {
                        Int128 prod = (Int128)(long)aWide * (Int128)(long)bWide * 2;
                        Int128 acc = (Int128)SignExtendElem(GetElem(vd, i, dstSize), dstSize) - prod;
                        outVal = SatClampSigned(ctx, acc, dstSize);
                        break;
                    }
                    case 0b1100: outVal = unchecked(aWide * bWide); break; // SMULL / UMULL
                    case 0b1101 when !uBit && size is 1 or 2: // SQDMULL
                    {
                        Int128 prod = (Int128)(long)aWide * (Int128)(long)bWide * 2;
                        outVal = SatClampSigned(ctx, prod, dstSize);
                        break;
                    }
                    case 0b1110 when !uBit && size == 0: // PMULL (8-bit -> 16-bit polynomial mul)
                    {
                        ushort pa = (byte)aRaw, pb = (byte)bRaw, pr = 0;
                        for (int k = 0; k < 8; k++)
                        {
                            if (((pb >> k) & 1) != 0) pr ^= (ushort)(pa << k);
                        }
                        outVal = pr;
                        break;
                    }
                    default: return false;
                }
                SetElem(ref res, i, dstSize, outVal);
            }

            ctx.SetV(rd, res);
            return true;
        }

        private static bool TryExecuteSimdIndexed(InterpreterExecutionContext ctx, uint insn)
        {
            bool isScalar = ((insn >> 28) & 1u) != 0;
            bool isQ = isScalar || (((insn >> 30) & 1u) != 0);
            bool uBit = ((insn >> 29) & 1u) != 0;
            int size = (int)((insn >> 22) & 3u);
            int lBit = (int)((insn >> 21) & 1u);
            int mBit = (int)((insn >> 20) & 1u);
            int rmLo = (int)((insn >> 16) & 0xFu);
            int opcode = (int)((insn >> 12) & 0xFu);
            int hBit = (int)((insn >> 11) & 1u);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rd = (int)(insn & 0x1Fu);

            // FP indexed: FMLA (1), FMLS (5), FMUL (9), FMULX (9, U=1)
            if (opcode is 0b0001 or 0b0101 or 0b1001)
            {
                bool isDouble = (size & 1) != 0;
                int rm = (mBit << 4) | rmLo;
                int idx = isDouble ? hBit : ((hBit << 1) | lBit);
                int lanes = isScalar ? 1 : (isDouble ? (isQ ? 2 : 1) : (isQ ? 4 : 2));

                V128 vn = ctx.GetV(rn);
                V128 vm = ctx.GetV(rm);
                V128 vd = ctx.GetV(rd);
                V128 res = V128.Zero;

                for (int i = 0; i < lanes; i++)
                {
                    if (isDouble)
                    {
                        double a = ApplyFzD(ctx, vn.Extract<double>(i));
                        double b = ApplyFzD(ctx, vm.Extract<double>(idx));
                        double d = ApplyFzD(ctx, vd.Extract<double>(i));
                        double r = opcode switch
                        {
                            0b0001 => Math.FusedMultiplyAdd(a, b, d),
                            0b0101 => Math.FusedMultiplyAdd(-a, b, d),
                            _ => uBit ? FpMulxD(a, b) : (a * b),
                        };
                        res.Insert(i, CanonicalizeD(ctx, r));
                    }
                    else
                    {
                        float a = ApplyFzF(ctx, vn.Extract<float>(i));
                        float b = ApplyFzF(ctx, vm.Extract<float>(idx));
                        float d = ApplyFzF(ctx, vd.Extract<float>(i));
                        float r = opcode switch
                        {
                            0b0001 => MathF.FusedMultiplyAdd(a, b, d),
                            0b0101 => MathF.FusedMultiplyAdd(-a, b, d),
                            _ => uBit ? FpMulxF(a, b) : (a * b),
                        };
                        res.Insert(i, CanonicalizeF(ctx, r));
                    }
                }
                ctx.SetV(rd, res);
                return true;
            }

            // Integer indexed: MLA (0), MLS (4), MUL (8), SQDMULH (12, U=0), SQRDMULH (13, U=0), SQRDMLAH (13, U=1), SQRDMLSH (15, U=1)
            if ((opcode is 0b0000 or 0b0100 or 0b1000 or 0b1100 or 0b1101 or 0b1111) && (size == 1 || size == 2))
            {
                if (isScalar && opcode is 0b0000 or 0b0100 or 0b1000) return false;
                int rm = size == 1 ? rmLo : ((mBit << 4) | rmLo);
                int idx = size == 1 ? ((hBit << 2) | (lBit << 1) | mBit) : ((hBit << 1) | lBit);
                int lanes = isScalar ? 1 : ((isQ ? 16 : 8) >> size);
                int bits = 8 << size;
                long maxV = (1L << (bits - 1)) - 1L;
                long minV = -(1L << (bits - 1));
                V128 vn = ctx.GetV(rn);
                V128 vm = ctx.GetV(rm);
                V128 vd = ctx.GetV(rd);
                V128 res = V128.Zero;
                ulong b = GetElem(vm, idx, size);
                long sb = SignExtendElem(b, size);

                for (int i = 0; i < lanes; i++)
                {
                    ulong a = GetElem(vn, i, size);
                    ulong d = GetElem(vd, i, size);
                    ulong r;
                    if (opcode is 0b0000 or 0b0100 or 0b1000)
                    {
                        ulong prod = unchecked(a * b);
                        r = opcode switch
                        {
                            0b0000 => unchecked(d + prod),
                            0b0100 => unchecked(d - prod),
                            _ => prod,
                        };
                    }
                    else
                    {
                        long sa = SignExtendElem(a, size);
                        long sd = SignExtendElem(d, size);
                        Int128 val;
                        if (opcode == 0b1100 && !uBit) // SQDMULH
                        {
                            val = ((Int128)sa * (Int128)sb * 2) >> bits;
                        }
                        else if (opcode == 0b1101 && !uBit) // SQRDMULH
                        {
                            val = (((Int128)sa * (Int128)sb * 2) + ((Int128)1 << (bits - 1))) >> bits;
                        }
                        else if (opcode == 0b1101 && uBit) // SQRDMLAH
                        {
                            val = (((Int128)sd << bits) + ((Int128)sa * (Int128)sb * 2) + ((Int128)1 << (bits - 1))) >> bits;
                        }
                        else if (opcode == 0b1111 && uBit) // SQRDMLSH
                        {
                            val = (((Int128)sd << bits) - ((Int128)sa * (Int128)sb * 2) + ((Int128)1 << (bits - 1))) >> bits;
                        }
                        else
                        {
                            return false;
                        }

                        if (val > maxV) { val = maxV; ctx.Fpsr |= FpsrQc; }
                        else if (val < minV) { val = minV; ctx.Fpsr |= FpsrQc; }
                        r = (ulong)(long)val;
                    }
                    SetElem(ref res, i, size, r);
                }
                ctx.SetV(rd, res);
                return true;
            }

            // Integer widening indexed: SMLAL/UMLAL (2), SQDMLAL (3), SMLSL/UMLSL (6), SQDMLSL (7), SMULL/UMULL (10), SQDMULL (11)
            if ((opcode is 0b0010 or 0b0011 or 0b0110 or 0b0111 or 0b1010 or 0b1011) && (size == 1 || size == 2))
            {
                bool isSatDouble = (opcode & 1) != 0;
                if (isScalar && !isSatDouble) return false;
                if (isSatDouble && uBit) return false;
                int dstSize = size + 1;
                int rm = size == 1 ? rmLo : ((mBit << 4) | rmLo);
                int idx = size == 1 ? ((hBit << 2) | (lBit << 1) | mBit) : ((hBit << 1) | lBit);
                int lanes = isScalar ? 1 : (8 >> size);
                int partOffset = (!isScalar && isQ) ? lanes : 0;

                V128 vn = ctx.GetV(rn);
                V128 vm = ctx.GetV(rm);
                V128 vd = ctx.GetV(rd);
                V128 res = V128.Zero;
                ulong bRaw = GetElem(vm, idx, size);
                ulong bWide = uBit ? bRaw : (ulong)SignExtendElem(bRaw, size);

                for (int i = 0; i < lanes; i++)
                {
                    ulong aRaw = GetElem(vn, partOffset + i, size);
                    ulong aWide = uBit ? aRaw : (ulong)SignExtendElem(aRaw, size);
                    ulong outVal;
                    if (isSatDouble)
                    {
                        Int128 prod = (Int128)(long)aWide * (Int128)(long)bWide * 2;
                        Int128 acc = opcode switch
                        {
                            0b0011 => (Int128)SignExtendElem(GetElem(vd, i, dstSize), dstSize) + prod,
                            0b0111 => (Int128)SignExtendElem(GetElem(vd, i, dstSize), dstSize) - prod,
                            _ => prod,
                        };
                        outVal = SatClampSigned(ctx, acc, dstSize);
                    }
                    else
                    {
                        ulong prod = unchecked(aWide * bWide);
                        outVal = opcode switch
                        {
                            0b0010 => unchecked(GetElem(vd, i, dstSize) + prod),
                            0b0110 => unchecked(GetElem(vd, i, dstSize) - prod),
                            _ => prod,
                        };
                    }
                    SetElem(ref res, i, dstSize, outVal);
                }
                ctx.SetV(rd, res);
                return true;
            }

            return false;
        }

        // =====================================================================
        // FP & SIMD ELEMENT / ARITHMETIC HELPERS
        // =====================================================================

        private static float ApplyFzF(InterpreterExecutionContext ctx, float v)
        {
            if ((ctx.Fpcr & FpcrFzBit) != 0 && float.IsSubnormal(v))
            {
                return float.IsNegative(v) ? -0.0f : 0.0f;
            }
            return v;
        }

        private static double ApplyFzD(InterpreterExecutionContext ctx, double v)
        {
            if ((ctx.Fpcr & FpcrFzBit) != 0 && double.IsSubnormal(v))
            {
                return double.IsNegative(v) ? -0.0 : 0.0;
            }
            return v;
        }

        private static float CanonicalizeF(InterpreterExecutionContext ctx, float v)
        {
            if (float.IsNaN(v))
            {
                return (ctx.Fpcr & FpcrDnBit) != 0 ? BitConverter.UInt32BitsToSingle(0x7FC0_0000u) : v;
            }
            return ApplyFzF(ctx, v);
        }

        private static double CanonicalizeD(InterpreterExecutionContext ctx, double v)
        {
            if (double.IsNaN(v))
            {
                return (ctx.Fpcr & FpcrDnBit) != 0 ? BitConverter.UInt64BitsToDouble(0x7FF8_0000_0000_0000UL) : v;
            }
            return ApplyFzD(ctx, v);
        }

        private static float FpDivF(InterpreterExecutionContext ctx, float a, float b)
        {
            if (b == 0f && a != 0f && !float.IsNaN(a)) ctx.Fpsr |= FpsrDzc;
            return a / b;
        }

        private static double FpDivD(InterpreterExecutionContext ctx, double a, double b)
        {
            if (b == 0.0 && a != 0.0 && !double.IsNaN(a)) ctx.Fpsr |= FpsrDzc;
            return a / b;
        }

        private static float FpMaxF(float a, float b)
        {
            if (float.IsNaN(a) || float.IsNaN(b)) return float.NaN;
            if (a == 0f && b == 0f) return (!float.IsNegative(a) || !float.IsNegative(b)) ? 0f : -0f;
            return a > b ? a : b;
        }

        private static float FpMinF(float a, float b)
        {
            if (float.IsNaN(a) || float.IsNaN(b)) return float.NaN;
            if (a == 0f && b == 0f) return (float.IsNegative(a) || float.IsNegative(b)) ? -0f : 0f;
            return a < b ? a : b;
        }

        private static float FpMaxNmF(float a, float b)
        {
            if (float.IsNaN(a)) return b;
            if (float.IsNaN(b)) return a;
            return FpMaxF(a, b);
        }

        private static float FpMinNmF(float a, float b)
        {
            if (float.IsNaN(a)) return b;
            if (float.IsNaN(b)) return a;
            return FpMinF(a, b);
        }

        private static double FpMaxD(double a, double b)
        {
            if (double.IsNaN(a) || double.IsNaN(b)) return double.NaN;
            if (a == 0.0 && b == 0.0) return (!double.IsNegative(a) || !double.IsNegative(b)) ? 0.0 : -0.0;
            return a > b ? a : b;
        }

        private static double FpMinD(double a, double b)
        {
            if (double.IsNaN(a) || double.IsNaN(b)) return double.NaN;
            if (a == 0.0 && b == 0.0) return (double.IsNegative(a) || double.IsNegative(b)) ? -0.0 : 0.0;
            return a < b ? a : b;
        }

        private static double FpMaxNmD(double a, double b)
        {
            if (double.IsNaN(a)) return b;
            if (double.IsNaN(b)) return a;
            return FpMaxD(a, b);
        }

        private static double FpMinNmD(double a, double b)
        {
            if (double.IsNaN(a)) return b;
            if (double.IsNaN(b)) return a;
            return FpMinD(a, b);
        }

        private static float FpMulxF(float a, float b)
        {
            if ((a == 0f && float.IsInfinity(b)) || (float.IsInfinity(a) && b == 0f))
            {
                return (float.IsNegative(a) ^ float.IsNegative(b)) ? -2f : 2f;
            }
            return a * b;
        }

        private static double FpMulxD(double a, double b)
        {
            if ((a == 0.0 && double.IsInfinity(b)) || (double.IsInfinity(a) && b == 0.0))
            {
                return (double.IsNegative(a) ^ double.IsNegative(b)) ? -2.0 : 2.0;
            }
            return a * b;
        }

        private static double RoundWithFpcr(InterpreterExecutionContext ctx, double v)
        {
            int rmode = (int)((ctx.Fpcr & FpcrRModeMask) >> 22);
            return RoundWithMode(v, rmode);
        }

        private static double RoundWithMode(double v, int rmode) => rmode switch
        {
            0 => Math.Round(v, MidpointRounding.ToEven), // RN
            1 => Math.Ceiling(v),                        // RP
            2 => Math.Floor(v),                          // RM
            _ => Math.Truncate(v),                       // RZ
        };

        private static ulong ConvertDoubleToInt(InterpreterExecutionContext ctx, double v, bool is64, bool isUnsigned)
        {
            if (double.IsNaN(v))
            {
                ctx.Fpsr |= FpsrIoc;
                return 0UL;
            }

            if (isUnsigned)
            {
                if (v < 0.0)
                {
                    ctx.Fpsr |= FpsrIoc;
                    return 0UL;
                }

                if (is64)
                {
                    if (v >= 18446744073709551616.0)
                    {
                        ctx.Fpsr |= FpsrIoc;
                        return ulong.MaxValue;
                    }
                    return (ulong)v;
                }
                else
                {
                    if (v >= 4294967296.0)
                    {
                        ctx.Fpsr |= FpsrIoc;
                        return uint.MaxValue;
                    }
                    return (uint)v;
                }
            }
            else
            {
                if (is64)
                {
                    if (v >= 9223372036854775808.0)
                    {
                        ctx.Fpsr |= FpsrIoc;
                        return (ulong)long.MaxValue;
                    }
                    if (v < -9223372036854775808.0)
                    {
                        ctx.Fpsr |= FpsrIoc;
                        return unchecked((ulong)long.MinValue);
                    }
                    return unchecked((ulong)(long)v);
                }
                else
                {
                    if (v >= 2147483648.0)
                    {
                        ctx.Fpsr |= FpsrIoc;
                        return (uint)int.MaxValue;
                    }
                    if (v < -2147483648.0)
                    {
                        ctx.Fpsr |= FpsrIoc;
                        return unchecked((uint)int.MinValue);
                    }
                    return unchecked((uint)(int)v);
                }
            }
        }

        private static float ExpandFpImm32(byte imm8)
        {
            uint sign = (uint)(imm8 >> 7);
            uint expBit = (uint)((imm8 >> 6) & 1);
            uint expRest = (uint)((imm8 >> 4) & 3);
            uint frac = (uint)(imm8 & 0xF);
            uint exp = ((expBit ^ 1u) << 7) | (expBit * 0x7Cu) | expRest;
            uint bits = (sign << 31) | (exp << 23) | (frac << 19);
            return BitConverter.UInt32BitsToSingle(bits);
        }

        private static double ExpandFpImm64(byte imm8)
        {
            ulong sign = (ulong)(imm8 >> 7);
            ulong expBit = (ulong)((imm8 >> 6) & 1);
            ulong expRest = (ulong)((imm8 >> 4) & 3);
            ulong frac = (ulong)(imm8 & 0xF);
            ulong exp = ((expBit ^ 1UL) << 10) | (expBit * 0x3FCUL) | expRest;
            ulong bits = (sign << 63) | (exp << 52) | (frac << 48);
            return BitConverter.UInt64BitsToDouble(bits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong ElemMask(int size) => size switch
        {
            0 => 0xFFUL,
            1 => 0xFFFFUL,
            2 => 0xFFFF_FFFFUL,
            _ => ulong.MaxValue,
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long SignExtendElem(ulong v, int size) => size switch
        {
            0 => (sbyte)(byte)v,
            1 => (short)(ushort)v,
            2 => (int)(uint)v,
            _ => (long)v,
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong GetElem(V128 v, int idx, int size) => size switch
        {
            0 => v.Extract<byte>(idx),
            1 => v.Extract<ushort>(idx),
            2 => v.Extract<uint>(idx),
            _ => v.Extract<ulong>(idx),
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetElem(ref V128 v, int idx, int size, ulong val)
        {
            switch (size)
            {
                case 0: v.Insert(idx, (byte)val); break;
                case 1: v.Insert(idx, (ushort)val); break;
                case 2: v.Insert(idx, (uint)val); break;
                default: v.Insert(idx, val); break;
            }
        }

        private static ulong ReadElem(IMemoryManager mem, ulong addr, int size) => size switch
        {
            0 => mem.ReadGuest<byte>(addr),
            1 => mem.ReadGuest<ushort>(addr),
            2 => mem.ReadGuest<uint>(addr),
            _ => mem.ReadGuest<ulong>(addr),
        };

        private static void WriteElem(IMemoryManager mem, ulong addr, int size, ulong val)
        {
            switch (size)
            {
                case 0: mem.WriteGuest(addr, (byte)val); break;
                case 1: mem.WriteGuest(addr, (ushort)val); break;
                case 2: mem.WriteGuest(addr, (uint)val); break;
                default: mem.WriteGuest(addr, val); break;
            }
        }

        private static V128 ReadSimdPartial(IMemoryManager mem, ulong addr, int regBytes)
        {
            return regBytes == 16
                ? new V128(mem.ReadGuest<ulong>(addr), mem.ReadGuest<ulong>(addr + 8))
                : new V128(mem.ReadGuest<ulong>(addr), 0);
        }

        private static void WriteSimdPartial(IMemoryManager mem, ulong addr, int regBytes, V128 val)
        {
            mem.WriteGuest(addr, val.Extract<ulong>(0));
            if (regBytes == 16)
            {
                mem.WriteGuest(addr + 8, val.Extract<ulong>(1));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong SignedAbsDiff(long sa, long sb)
        {
            return sa >= sb
                ? unchecked((ulong)sa - (ulong)sb)
                : unchecked((ulong)sb - (ulong)sa);
        }

        private static ulong SatClampSigned(InterpreterExecutionContext ctx, Int128 val, int size)
        {
            ulong maxU = ElemMask(size);
            long maxS = (long)(maxU >> 1);
            long minS = -maxS - 1;
            if (val > maxS) { ctx.Fpsr |= FpsrQc; return (ulong)maxS; }
            if (val < minS) { ctx.Fpsr |= FpsrQc; return (ulong)minS; }
            return (ulong)(long)val;
        }

        private static ulong SatAddUnsigned(InterpreterExecutionContext ctx, ulong a, ulong b, int size)
        {
            ulong max = ElemMask(size);
            if (size == 3)
            {
                ulong sum = unchecked(a + b);
                if (sum < a) { ctx.Fpsr |= FpsrQc; return ulong.MaxValue; }
                return sum;
            }
            ulong res = (a & max) + (b & max);
            if (res > max) { ctx.Fpsr |= FpsrQc; return max; }
            return res;
        }

        private static ulong SatSubUnsigned(InterpreterExecutionContext ctx, ulong a, ulong b, int size)
        {
            ulong max = ElemMask(size);
            ulong ua = a & max, ub = b & max;
            if (ua < ub) { ctx.Fpsr |= FpsrQc; return 0UL; }
            return ua - ub;
        }

        private static ulong SatAddSigned(InterpreterExecutionContext ctx, long a, long b, int size)
        {
            if (size == 3)
            {
                Int128 sum = (Int128)a + (Int128)b;
                if (sum > long.MaxValue) { ctx.Fpsr |= FpsrQc; return (ulong)long.MaxValue; }
                if (sum < long.MinValue) { ctx.Fpsr |= FpsrQc; return unchecked((ulong)long.MinValue); }
                return (ulong)(long)sum;
            }
            int bits = 8 << size;
            long max = (1L << (bits - 1)) - 1;
            long min = -(1L << (bits - 1));
            long res = a + b;
            if (res > max) { ctx.Fpsr |= FpsrQc; return (ulong)max; }
            if (res < min) { ctx.Fpsr |= FpsrQc; return (ulong)min; }
            return (ulong)res;
        }

        private static ulong SatSubSigned(InterpreterExecutionContext ctx, long a, long b, int size)
        {
            if (size == 3)
            {
                Int128 diff = (Int128)a - (Int128)b;
                if (diff > long.MaxValue) { ctx.Fpsr |= FpsrQc; return (ulong)long.MaxValue; }
                if (diff < long.MinValue) { ctx.Fpsr |= FpsrQc; return unchecked((ulong)long.MinValue); }
                return (ulong)(long)diff;
            }
            int bits = 8 << size;
            long max = (1L << (bits - 1)) - 1;
            long min = -(1L << (bits - 1));
            long res = a - b;
            if (res > max) { ctx.Fpsr |= FpsrQc; return (ulong)max; }
            if (res < min) { ctx.Fpsr |= FpsrQc; return (ulong)min; }
            return (ulong)res;
        }
    }
}
