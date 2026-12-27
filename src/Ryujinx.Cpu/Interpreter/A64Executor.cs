using ARMeilleure.Memory;
using ARMeilleure.State;
using Ryujinx.Common.Logging;
using Ryujinx.Memory;
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace Ryujinx.Cpu.Interpreter
{
    /// <summary>
    /// Pure-data AArch64 (A64) instruction execution engine for <see cref="InterpreterEngine"/>.
    /// Executes decoded basic blocks strictly in managed/unsafe data paths — zero JIT / PROT_EXEC.
    /// </summary>
    internal static class A64Executor
    {
        public static void RunLoop(InterpreterCpuContext cpu, InterpreterExecutionContext ctx)
        {
            IMemoryManager mem = cpu.Memory;
            int stepsSinceInterruptCheck = 0;

            while (ctx.Running)
            {
                ulong blockPc = ctx.Pc;
                if (blockPc == 0)
                {
                    // Returning to address 0 terminates guest execution cleanly (matches JitEngine ABI).
                    ctx.StopRunning();
                    break;
                }

                if (ctx.InterruptRequested || (++stepsSinceInterruptCheck & 0x3F) == 0)
                {
                    if (ctx.CheckAndServiceInterrupt())
                    {
                        break;
                    }
                }

                DecodedBlock block = cpu.GetOrDecodeBlock(blockPc);
                DecodedInstruction[] instructions = block.Instructions;

                for (int i = 0; i < instructions.Length && ctx.Running; i++)
                {
                    ulong insnPc = blockPc + (ulong)(i * 4);
                    ctx.Pc = insnPc;
                    ref readonly DecodedInstruction di = ref instructions[i];

                    bool branched = false;
                    try
                    {
                        branched = ExecuteInstruction(cpu, ctx, mem, insnPc, di.Raw, di.OpClass);
                    }
                    catch (InvalidMemoryRegionException ex)
                    {
                        // MemoryManager.ReadGuest/WriteGuest already invoked InvalidAccessHandler if configured.
                        string detail = FormatFaultContext("InvalidMemoryRegionException", insnPc, di.Raw, ctx, ex.Message);
                        Logger.Error?.Print(LogClass.Cpu, detail);
                        ActiveCpuEngineState.RecordFault(detail);
                        ctx.StopRunning();
                        break;
                    }

                    if (!branched)
                    {
                        ctx.Pc = insnPc + 4;
                    }
                    else
                    {
                        break;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ExecuteInstruction(
            InterpreterCpuContext cpu,
            InterpreterExecutionContext ctx,
            IMemoryManager mem,
            ulong pc,
            uint insn,
            A64OpClass opClass)
        {
            return opClass switch
            {
                A64OpClass.DataProcImm => ExecuteDataProcImm(ctx, pc, insn),
                A64OpClass.BranchExceptionSystem => ExecuteBranchExceptionSystem(cpu, ctx, mem, pc, insn),
                A64OpClass.LoadStore => ExecuteLoadStore(ctx, mem, pc, insn),
                A64OpClass.DataProcReg => ExecuteDataProcReg(ctx, pc, insn),
                A64OpClass.FpSimd => A64FpSimdExecutor.Execute(ctx, mem, pc, insn),
                _ => ExecuteUndefined(ctx, pc, insn),
            };
        }

        private static bool ExecuteUndefined(InterpreterExecutionContext ctx, ulong pc, uint insn)
        {
            string detail = FormatFaultContext("UndefinedInstruction", pc, insn, ctx, null);
            Logger.Error?.Print(LogClass.Cpu, detail);
            ActiveCpuEngineState.RecordFault(detail);
            ctx.OnUndefined(pc, unchecked((int)insn));
            return false;
        }

        internal static string FormatFaultContext(
            string kind,
            ulong pc,
            uint insn,
            InterpreterExecutionContext ctx,
            string extraMessage)
        {
            var sb = new StringBuilder(512);
            sb.Append($"[InterpreterEngine] {kind} at PC=0x{pc:x16} opcode=0x{insn:x8} engine={ActiveCpuEngineState.Current}");
            if (!string.IsNullOrEmpty(extraMessage))
            {
                sb.Append($" ({extraMessage})");
            }
            sb.AppendLine();
            sb.AppendLine($"  SP=0x{ctx.X[31]:x16} LR(X30)=0x{ctx.X[30]:x16} FP(X29)=0x{ctx.X[29]:x16} PSTATE=0x{ctx.Pstate:x8} FPCR=0x{ctx.Fpcr:x8} FPSR=0x{ctx.Fpsr:x8}");
            sb.Append($"  X0..X7:");
            for (int r = 0; r < 8; r++)
            {
                sb.Append($" X{r}=0x{ctx.X[r]:x16}");
            }
            return sb.ToString();
        }

        // =====================================================================
        // 1. DATA PROCESSING — IMMEDIATE
        // =====================================================================

        private static bool ExecuteDataProcImm(InterpreterExecutionContext ctx, ulong pc, uint insn)
        {
            uint op0 = (insn >> 23) & 7u;

            switch (op0)
            {
                case 0b000:
                case 0b001:
                {
                    // PC-rel addressing: ADR / ADRP
                    bool isAdrp = (insn >> 31) != 0;
                    int rd = (int)(insn & 0x1Fu);
                    long immhi = SignExtend((insn >> 5) & 0x7FFFFu, 19);
                    long immlo = (insn >> 29) & 3u;
                    long imm = (immhi << 2) | immlo;
                    ulong basePc = isAdrp ? (pc & ~0xFFFUL) : pc;
                    ulong result = isAdrp
                        ? unchecked(basePc + (ulong)(imm << 12))
                        : unchecked(basePc + (ulong)imm);
                    ctx.WriteRegOrDiscard(rd, result);
                    return false;
                }

                case 0b010:
                case 0b011:
                {
                    // Add/subtract (immediate): ADD, ADDS, SUB, SUBS
                    bool is64 = (insn >> 31) != 0;
                    bool isSub = ((insn >> 30) & 1u) != 0;
                    bool setFlags = ((insn >> 29) & 1u) != 0;
                    bool shift12 = ((insn >> 22) & 1u) != 0;
                    ulong imm12 = (insn >> 10) & 0xFFFu;
                    if (shift12)
                    {
                        imm12 <<= 12;
                    }

                    int rn = (int)((insn >> 5) & 0x1Fu);
                    int rd = (int)(insn & 0x1Fu);

                    ulong op1 = ctx.ReadRegOrSp(rn);
                    ulong res = AddSubWithFlags(ctx, op1, imm12, isSub, is64, setFlags);

                    if (setFlags)
                    {
                        ctx.WriteRegOrDiscard(rd, res);
                    }
                    else
                    {
                        ctx.WriteRegOrSp(rd, res);
                    }
                    return false;
                }

                case 0b100:
                {
                    // Logical (immediate): AND, ORR, EOR, ANDS
                    bool is64 = (insn >> 31) != 0;
                    uint opc = (insn >> 29) & 3u;
                    uint n = (insn >> 22) & 1u;
                    uint immr = (insn >> 16) & 0x3Fu;
                    uint imms = (insn >> 10) & 0x3Fu;
                    int rn = (int)((insn >> 5) & 0x1Fu);
                    int rd = (int)(insn & 0x1Fu);

                    if (!is64 && n != 0)
                    {
                        return ExecuteUndefined(ctx, pc, insn);
                    }

                    if (!TryDecodeBitMasks(n, imms, immr, is64 ? 64 : 32, immediate: true, out ulong imm, out _))
                    {
                        return ExecuteUndefined(ctx, pc, insn);
                    }

                    ulong op1 = ctx.ReadRegOrZero(rn);
                    if (!is64)
                    {
                        op1 = (uint)op1;
                        imm = (uint)imm;
                    }

                    ulong res = opc switch
                    {
                        0 => op1 & imm, // AND
                        1 => op1 | imm, // ORR
                        2 => op1 ^ imm, // EOR
                        _ => op1 & imm, // ANDS
                    };

                    if (!is64)
                    {
                        res = (uint)res;
                    }

                    if (opc == 3)
                    {
                        bool neg = is64 ? ((long)res < 0) : ((int)(uint)res < 0);
                        ctx.SetNzcv(neg, res == 0, false, false);
                        ctx.WriteRegOrDiscard(rd, res);
                    }
                    else
                    {
                        ctx.WriteRegOrSp(rd, res);
                    }
                    return false;
                }

                case 0b101:
                {
                    // Move wide (immediate): MOVN, MOVZ, MOVK
                    bool is64 = (insn >> 31) != 0;
                    uint opc = (insn >> 29) & 3u;
                    int hw = (int)((insn >> 21) & 3u);
                    if (!is64 && hw >= 2)
                    {
                        return ExecuteUndefined(ctx, pc, insn);
                    }

                    ulong imm16 = (insn >> 5) & 0xFFFFu;
                    int rd = (int)(insn & 0x1Fu);
                    int shift = hw * 16;

                    ulong res = opc switch
                    {
                        0 => ~(imm16 << shift), // MOVN
                        2 => imm16 << shift,    // MOVZ
                        3 => (ctx.ReadRegOrZero(rd) & ~(0xFFFFUL << shift)) | (imm16 << shift), // MOVK
                        _ => 0UL,
                    };

                    if (opc == 1)
                    {
                        return ExecuteUndefined(ctx, pc, insn);
                    }

                    if (!is64)
                    {
                        res = (uint)res;
                    }

                    ctx.WriteRegOrDiscard(rd, res);
                    return false;
                }

                case 0b110:
                {
                    // Bitfield: SBFM, BFM, UBFM
                    bool is64 = (insn >> 31) != 0;
                    uint opc = (insn >> 29) & 3u;
                    uint n = (insn >> 22) & 1u;
                    int immr = (int)((insn >> 16) & 0x3Fu);
                    int imms = (int)((insn >> 10) & 0x3Fu);
                    int rn = (int)((insn >> 5) & 0x1Fu);
                    int rd = (int)(insn & 0x1Fu);

                    if ((is64 && n == 0) || (!is64 && n != 0) || opc == 3)
                    {
                        return ExecuteUndefined(ctx, pc, insn);
                    }

                    int width = is64 ? 64 : 32;
                    if (!TryDecodeBitMasks(n, (uint)imms, (uint)immr, width, immediate: false, out ulong wmask, out ulong tmask))
                    {
                        return ExecuteUndefined(ctx, pc, insn);
                    }

                    ulong src = ctx.ReadRegOrZero(rn);
                    ulong dst = opc == 1 ? ctx.ReadRegOrZero(rd) : 0UL;
                    if (!is64)
                    {
                        src = (uint)src;
                        dst = (uint)dst;
                    }

                    ulong rotated = RotateRight(src, immr, width);
                    ulong bot = (dst & ~wmask) | (rotated & wmask);
                    ulong res;

                    if (opc == 0)
                    {
                        // SBFM
                        bool signBit = ((src >> imms) & 1UL) != 0;
                        ulong top = signBit ? ulong.MaxValue : 0UL;
                        res = (top & ~tmask) | (bot & tmask);
                    }
                    else if (opc == 1)
                    {
                        // BFM
                        res = (dst & ~tmask) | (bot & tmask);
                    }
                    else
                    {
                        // UBFM
                        res = bot & tmask;
                    }

                    if (!is64)
                    {
                        res = (uint)res;
                    }

                    ctx.WriteRegOrDiscard(rd, res);
                    return false;
                }

                case 0b111:
                {
                    // Extract: EXTR
                    bool is64 = (insn >> 31) != 0;
                    uint n = (insn >> 22) & 1u;
                    int rm = (int)((insn >> 16) & 0x1Fu);
                    int imms = (int)((insn >> 10) & 0x3Fu);
                    int rn = (int)((insn >> 5) & 0x1Fu);
                    int rd = (int)(insn & 0x1Fu);

                    if ((is64 && n == 0) || (!is64 && (n != 0 || imms >= 32)))
                    {
                        return ExecuteUndefined(ctx, pc, insn);
                    }

                    ulong op1 = ctx.ReadRegOrZero(rn);
                    ulong op2 = ctx.ReadRegOrZero(rm);
                    ulong res;

                    if (is64)
                    {
                        res = imms == 0 ? op2 : ((op1 << (64 - imms)) | (op2 >> imms));
                    }
                    else
                    {
                        uint w1 = (uint)op1;
                        uint w2 = (uint)op2;
                        res = imms == 0 ? w2 : (((ulong)w1 << (32 - imms)) | ((ulong)w2 >> imms));
                        res = (uint)res;
                    }

                    ctx.WriteRegOrDiscard(rd, res);
                    return false;
                }

                default:
                    return ExecuteUndefined(ctx, pc, insn);
            }
        }

        // =====================================================================
        // 2. BRANCHES, EXCEPTION GENERATING & SYSTEM INSTRUCTIONS
        // =====================================================================

        private static bool ExecuteBranchExceptionSystem(
            InterpreterCpuContext cpu,
            InterpreterExecutionContext ctx,
            IMemoryManager mem,
            ulong pc,
            uint insn)
        {
            uint op0 = (insn >> 29) & 7u;

            // Unconditional branch immediate: B (000) / BL (100)
            if ((insn & 0x7C00_0000u) == 0x1400_0000u)
            {
                bool isLink = (insn >> 31) != 0;
                long imm26 = SignExtend(insn & 0x03FF_FFFFu, 26) << 2;
                if (isLink)
                {
                    ctx.X[30] = pc + 4;
                }

                ctx.Pc = unchecked(pc + (ulong)imm26);
                return true;
            }

            // Compare and branch immediate: CBZ / CBNZ
            if ((insn & 0x7E00_0000u) == 0x3400_0000u)
            {
                bool is64 = (insn >> 31) != 0;
                bool nonZero = ((insn >> 24) & 1u) != 0;
                long imm19 = SignExtend((insn >> 5) & 0x7FFFFu, 19) << 2;
                int rt = (int)(insn & 0x1Fu);
                ulong val = ctx.ReadRegOrZero(rt);
                if (!is64)
                {
                    val = (uint)val;
                }

                if ((val != 0) == nonZero)
                {
                    ctx.Pc = unchecked(pc + (ulong)imm19);
                    return true;
                }
                return false;
            }

            // Test and branch immediate: TBZ / TBNZ
            if ((insn & 0x7E00_0000u) == 0x3600_0000u)
            {
                bool nonZero = ((insn >> 24) & 1u) != 0;
                int bitPos = (int)(((insn >> 31) << 5) | ((insn >> 19) & 0x1Fu));
                long imm14 = SignExtend((insn >> 5) & 0x3FFFu, 14) << 2;
                int rt = (int)(insn & 0x1Fu);
                ulong val = ctx.ReadRegOrZero(rt);

                if ((((val >> bitPos) & 1UL) != 0) == nonZero)
                {
                    ctx.Pc = unchecked(pc + (ulong)imm14);
                    return true;
                }
                return false;
            }

            // Conditional branch immediate: B.cond
            if ((insn & 0xFF00_0010u) == 0x5400_0000u)
            {
                int cond = (int)(insn & 0xFu);
                if (ctx.EvaluateCondition(cond))
                {
                    long imm19 = SignExtend((insn >> 5) & 0x7FFFFu, 19) << 2;
                    ctx.Pc = unchecked(pc + (ulong)imm19);
                    return true;
                }
                return false;
            }

            // Exception generation: SVC / BRK / HLT
            if ((insn & 0xFF00_0000u) == 0xD400_0000u)
            {
                uint opc = (insn >> 21) & 7u;
                uint ll = insn & 3u;
                int imm16 = (int)((insn >> 5) & 0xFFFFu);

                if (opc == 0 && ll == 1)
                {
                    // SVC #imm16 — Advance PC first so HLE syscall inspects post-SVC PC (matches JitEngine)
                    ctx.Pc = pc + 4;
                    ctx.OnSupervisorCall(pc, imm16);
                    return true;
                }

                if (opc == 1 && ll == 0)
                {
                    // BRK #imm16
                    ctx.OnBreak(pc, imm16);
                    return false;
                }

                if (opc == 2 && ll == 0)
                {
                    // HLT #imm16
                    ctx.OnBreak(pc, imm16);
                    ctx.StopRunning();
                    return true;
                }

                return ExecuteUndefined(ctx, pc, insn);
            }

            // Unconditional branch (register): BR, BLR, RET, plus PAC-authenticated RETAA/RETAB/BRAA*/BLRAA* safe fallback
            if ((insn & 0xFE00_0000u) == 0xD600_0000u)
            {
                uint opc = (insn >> 21) & 0xFu;
                int rn = (int)((insn >> 5) & 0x1Fu);
                ulong target = ctx.ReadRegOrZero(rn);

                switch (opc)
                {
                    case 0b0000: // BR
                    case 0b1000: // BRAAZ / BRABZ / BRAA / BRAB (PAC hint pass-through)
                        ctx.Pc = target;
                        return true;
                    case 0b0001: // BLR
                    case 0b1001: // BLRAAZ / BLRABZ / BLRAA / BLRAB (PAC hint pass-through)
                        ctx.X[30] = pc + 4;
                        ctx.Pc = target;
                        return true;
                    case 0b0010: // RET
                        ctx.Pc = target;
                        return true;
                    case 0b1010: // RETAA / RETAB (PAC-authenticated return -> X30)
                        ctx.Pc = ctx.X[30];
                        return true;
                    default:
                        return ExecuteUndefined(ctx, pc, insn);
                }
            }

            // System instructions: HINT / Barriers / MRS / MSR / SYS
            if ((insn & 0xFFC0_0000u) == 0xD500_0000u)
            {
                return ExecuteSystem(cpu, ctx, mem, pc, insn);
            }

            _ = op0;
            return ExecuteUndefined(ctx, pc, insn);
        }

        private static bool ExecuteSystem(
            InterpreterCpuContext cpu,
            InterpreterExecutionContext ctx,
            IMemoryManager mem,
            ulong pc,
            uint insn)
        {
            // HINT (NOP, YIELD, WFE, WFI, SEV, SEVL, BTI, PAC hints)
            if ((insn & 0xFFFF_F01Fu) == 0xD503_201Fu)
            {
                uint crmOp2 = (insn >> 5) & 0x7Fu;
                if (crmOp2 == 1) // YIELD
                {
                    Thread.Yield();
                }
                return false;
            }

            // Barriers & CLREX: 11010101 00000 011 0011 CRm[11:8] op2[7:5] 11111
            if ((insn & 0xFFFF_F01Fu) == 0xD503_301Fu)
            {
                uint op2 = (insn >> 5) & 7u;
                switch (op2)
                {
                    case 2: // CLREX
                        ctx.HasExclusiveReservation = false;
                        return false;
                    case 4: // DSB
                    case 5: // DMB
                    case 6: // ISB
                        Thread.MemoryBarrier();
                        return false;
                }
            }

            // MSR (register) / MRS: 11010101 00 L[21] 1 o0[19] op1[18:16] CRn[15:12] CRm[11:8] op2[7:5] Rt[4:0]
            if ((insn & 0xFFD0_0000u) == 0xD510_0000u)
            {
                bool isMrs = ((insn >> 21) & 1u) != 0;
                uint sysReg = (insn >> 5) & 0xFFFFu; // (1<<15) | (o0<<14) | (op1<<11) | (CRn<<7) | (CRm<<3) | op2
                int rt = (int)(insn & 0x1Fu);

                if (isMrs)
                {
                    ulong val = sysReg switch
                    {
                        0xDA10u => ctx.Pstate & 0xF000_0000UL,       // NZCV (3,3,4,2,0)
                        0xDA20u => ctx.Fpcr,                         // FPCR (3,3,4,4,0)
                        0xDA21u => ctx.Fpsr,                         // FPSR (3,3,4,4,1)
                        0xDE82u => (ulong)ctx.TpidrEl0,              // TPIDR_EL0 (3,3,13,0,2)
                        0xDE83u => (ulong)ctx.TpidrroEl0,            // TPIDRRO_EL0 (3,3,13,0,3)
                        0xDCE8u => ctx.TickSource?.Counter ?? 0UL,   // PMCCNTR_EL0 (3,3,9,13,0)
                        0xDF00u => ctx.TickSource?.Frequency ?? 19_200_000UL, // CNTFRQ_EL0 (3,3,14,0,0)
                        0xDF01u => ctx.TickSource?.Counter ?? 0UL,   // CNTPCT_EL0 (3,3,14,0,1)
                        0xDF02u => ctx.TickSource?.Counter ?? 0UL,   // CNTVCT_EL0 (3,3,14,0,2)
                        0xD801u => 0x8444_C004UL,                    // CTR_EL0 (3,3,0,0,1) — 64B I/D lines
                        0xD807u => 0x0000_0004UL,                    // DCZID_EL0 (3,3,0,0,7) — 64B DC ZVA
                        0xC000u => 0x411F_D071UL,                    // MIDR_EL1 (Cortex-A57 r1p1, Switch SoC)
                        0xC005u => 0x8000_0000UL,                    // MPIDR_EL1
                        // ID_AA64* feature registers (3,0,0,4..7,*) — advertise ARMv8.0 + FP/ASIMD + CRC32 + LSE
                        0xC020u => 0x0000_0000_0001_0000UL,          // ID_AA64PFR0_EL1 (FP + AdvSIMD)
                        0xC030u => 0x0000_0000_0011_0000UL,          // ID_AA64ISAR0_EL1 (CRC32 + Atomic/LSE)
                        _ => 0UL,
                    };
                    ctx.WriteRegOrDiscard(rt, val);
                }
                else
                {
                    ulong val = ctx.ReadRegOrZero(rt);
                    switch (sysReg)
                    {
                        case 0xDA10u: // NZCV
                            ctx.Pstate = (ctx.Pstate & 0x0FFF_FFFFu) | ((uint)val & 0xF000_0000u);
                            break;
                        case 0xDA20u: // FPCR
                            ctx.Fpcr = (uint)val;
                            break;
                        case 0xDA21u: // FPSR
                            ctx.Fpsr = (uint)val;
                            break;
                        case 0xDE82u: // TPIDR_EL0
                            ctx.TpidrEl0 = (long)val;
                            break;
                    }
                }
                return false;
            }

            // SYS (DC ZVA / IC IVAU / DC CVAU / DC CIVAC): 11010101 00 0 01 op1[18:16] CRn[15:12] CRm[11:8] op2[7:5] Rt[4:0]
            if ((insn & 0xFFF8_0000u) == 0xD508_0000u)
            {
                uint op1 = (insn >> 16) & 7u;
                uint crn = (insn >> 12) & 0xFu;
                uint crm = (insn >> 8) & 0xFu;
                uint op2 = (insn >> 5) & 7u;
                int rt = (int)(insn & 0x1Fu);
                ulong va = ctx.ReadRegOrZero(rt);

                if (op1 == 3 && crn == 7 && crm == 4 && op2 == 1)
                {
                    // DC ZVA: zero 64-byte aligned block
                    ulong aligned = va & ~63UL;
                    for (ulong off = 0; off < 64; off += 8)
                    {
                        mem.WriteGuest(aligned + off, 0UL);
                    }
                    return false;
                }

                if (op1 == 3 && crn == 7 && (crm == 5 || crm == 10 || crm == 11 || crm == 14))
                {
                    // IC IVAU / DC CVAU / DC CIVAC: invalidate decoded data cache on modified code line
                    cpu.InvalidateCacheRegion(va & ~63UL, 64);
                    return false;
                }

                return false;
            }

            // Safe no-op for benign PSTATE immediate hints if any
            if ((insn & 0xFFF8_F01Fu) == 0xD500_401Fu)
            {
                return false;
            }

            return ExecuteUndefined(ctx, pc, insn);
        }

        // =====================================================================
        // 3. LOADS AND STORES
        // =====================================================================

        private static bool ExecuteLoadStore(
            InterpreterExecutionContext ctx,
            IMemoryManager mem,
            ulong pc,
            uint insn)
        {
            // 3a. Atomics & Exclusives (LDXR/STXR/LDAR/STLR/CAS/CASP/LDADD/SWP/etc.)
            if (A64AtomicsExecutor.TryExecuteLoadStoreExclusiveOrAtomic(ctx, mem, insn))
            {
                return false;
            }

            // 3b. Advanced SIMD LD1..LD4 / ST1..ST4 structures
            if ((insn & 0xBF00_0000u) == 0x0C00_0000u || (insn & 0xBF00_0000u) == 0x0D00_0000u)
            {
                return A64FpSimdExecutor.ExecuteSimdLoadStoreStructure(ctx, mem, pc, insn);
            }

            // 3c. Load register (literal): opc[31:30] 011 V[26] 00 imm19[23:5] Rt[4:0]
            if ((insn & 0x3B00_0000u) == 0x1800_0000u)
            {
                uint opc = (insn >> 30) & 3u;
                bool isSimd = ((insn >> 26) & 1u) != 0;
                long imm19 = SignExtend((insn >> 5) & 0x7FFFFu, 19) << 2;
                int rt = (int)(insn & 0x1Fu);
                ulong addr = unchecked(pc + (ulong)imm19);

                if (isSimd)
                {
                    switch (opc)
                    {
                        case 0: // LDR St
                            ctx.SetV(rt, new V128((ulong)mem.ReadGuest<uint>(addr), 0));
                            break;
                        case 1: // LDR Dt
                            ctx.SetV(rt, new V128(mem.ReadGuest<ulong>(addr), 0));
                            break;
                        case 2: // LDR Qt
                            ctx.SetV(rt, new V128(mem.ReadGuest<ulong>(addr), mem.ReadGuest<ulong>(addr + 8)));
                            break;
                        default:
                            return ExecuteUndefined(ctx, pc, insn);
                    }
                }
                else
                {
                    switch (opc)
                    {
                        case 0: // LDR Wt
                            ctx.WriteRegOrDiscard(rt, mem.ReadGuest<uint>(addr));
                            break;
                        case 1: // LDR Xt
                            ctx.WriteRegOrDiscard(rt, mem.ReadGuest<ulong>(addr));
                            break;
                        case 2: // LDRSW Xt
                            ctx.WriteRegOrDiscard(rt, (ulong)(long)mem.ReadGuest<int>(addr));
                            break;
                        case 3: // PRFM (literal) — prefetch hint
                            break;
                    }
                }
                return false;
            }

            // 3d. Load/Store Register Pair (non-temporal / post-index / signed offset / pre-index):
            // opc[31:30] 101 V[26] type[25:23] L[22] imm7[21:15] Rt2[14:10] Rn[9:5] Rt[4:0]
            if ((insn & 0x3A00_0000u) == 0x2800_0000u)
            {
                uint opc = (insn >> 30) & 3u;
                bool isSimd = ((insn >> 26) & 1u) != 0;
                uint mode = (insn >> 23) & 7u; // 0=STNP/LDNP, 1=post-index, 2=signed offset, 3=pre-index
                bool isLoad = ((insn >> 22) & 1u) != 0;
                long imm7 = SignExtend((insn >> 15) & 0x7Fu, 7);
                int rt2 = (int)((insn >> 10) & 0x1Fu);
                int rn = (int)((insn >> 5) & 0x1Fu);
                int rt = (int)(insn & 0x1Fu);

                int scale = isSimd ? (2 + (int)opc) : (2 + (int)(opc >> 1));
                if (scale > 4)
                {
                    return ExecuteUndefined(ctx, pc, insn);
                }

                long offset = imm7 << scale;
                ulong elemBytes = 1UL << scale;
                ulong baseAddr = ctx.ReadRegOrSp(rn);
                ulong addr = mode == 1 ? baseAddr : unchecked(baseAddr + (ulong)offset);

                if (isSimd)
                {
                    if (isLoad)
                    {
                        ctx.SetV(rt, ReadSimd(mem, addr, scale));
                        ctx.SetV(rt2, ReadSimd(mem, addr + elemBytes, scale));
                    }
                    else
                    {
                        WriteSimd(mem, addr, scale, ctx.GetV(rt));
                        WriteSimd(mem, addr + elemBytes, scale, ctx.GetV(rt2));
                    }
                }
                else
                {
                    if (isLoad)
                    {
                        ulong v1, v2;
                        if (opc == 0)
                        {
                            v1 = mem.ReadGuest<uint>(addr);
                            v2 = mem.ReadGuest<uint>(addr + 4);
                        }
                        else if (opc == 1) // LDPSW
                        {
                            v1 = (ulong)(long)mem.ReadGuest<int>(addr);
                            v2 = (ulong)(long)mem.ReadGuest<int>(addr + 4);
                        }
                        else
                        {
                            v1 = mem.ReadGuest<ulong>(addr);
                            v2 = mem.ReadGuest<ulong>(addr + 8);
                        }
                        ctx.WriteRegOrDiscard(rt, v1);
                        ctx.WriteRegOrDiscard(rt2, v2);
                    }
                    else
                    {
                        if (opc == 0)
                        {
                            mem.WriteGuest(addr, (uint)ctx.ReadRegOrZero(rt));
                            mem.WriteGuest(addr + 4, (uint)ctx.ReadRegOrZero(rt2));
                        }
                        else
                        {
                            mem.WriteGuest(addr, ctx.ReadRegOrZero(rt));
                            mem.WriteGuest(addr + 8, ctx.ReadRegOrZero(rt2));
                        }
                    }
                }

                if (mode == 1 || mode == 3)
                {
                    ctx.WriteRegOrSp(rn, unchecked(baseAddr + (ulong)offset));
                }
                return false;
            }

            // 3e. Load/Store Register (unscaled, pre-index, post-index, unprivileged, register offset, unsigned offset)
            // size[31:30] 111 V[26] 0 op24[24] opc[23:22] ...
            if ((insn & 0x3B00_0000u) == 0x3800_0000u || (insn & 0x3B00_0000u) == 0x3900_0000u)
            {
                int size = (int)((insn >> 30) & 3u);
                bool isSimd = ((insn >> 26) & 1u) != 0;
                bool isUnsignedImm = ((insn >> 24) & 1u) != 0;
                int opc = (int)((insn >> 22) & 3u);
                int rn = (int)((insn >> 5) & 0x1Fu);
                int rt = (int)(insn & 0x1Fu);

                int scale = (isSimd && size == 0 && (opc & 2) != 0) ? 4 : size;
                ulong baseAddr = ctx.ReadRegOrSp(rn);
                ulong addr;
                bool writeback = false;
                ulong wbAddr = baseAddr;

                if (isUnsignedImm)
                {
                    ulong imm12 = (insn >> 10) & 0xFFFu;
                    addr = unchecked(baseAddr + (imm12 << scale));
                }
                else
                {
                    bool bit21 = ((insn >> 21) & 1u) != 0;
                    uint subOp = (insn >> 10) & 3u;

                    if (bit21 && subOp == 2)
                    {
                        // Register offset
                        int rm = (int)((insn >> 16) & 0x1Fu);
                        int option = (int)((insn >> 13) & 7u);
                        bool sBit = ((insn >> 12) & 1u) != 0;
                        int shiftAmt = sBit ? scale : 0;
                        ulong regOff = ExtendReg(ctx.ReadRegOrZero(rm), option, shiftAmt);
                        addr = unchecked(baseAddr + regOff);
                    }
                    else if (!bit21)
                    {
                        long imm9 = SignExtend((insn >> 12) & 0x1FFu, 9);
                        switch (subOp)
                        {
                            case 0: // Unscaled immediate (LDUR/STUR)
                            case 2: // Unprivileged (LDTR/STTR)
                                addr = unchecked(baseAddr + (ulong)imm9);
                                break;
                            case 1: // Post-index
                                addr = baseAddr;
                                writeback = true;
                                wbAddr = unchecked(baseAddr + (ulong)imm9);
                                break;
                            case 3: // Pre-index
                                addr = unchecked(baseAddr + (ulong)imm9);
                                writeback = true;
                                wbAddr = addr;
                                break;
                            default:
                                return ExecuteUndefined(ctx, pc, insn);
                        }
                    }
                    else
                    {
                        return ExecuteUndefined(ctx, pc, insn);
                    }
                }

                if (isSimd)
                {
                    bool isLoad = (opc & 1) != 0;
                    if (isLoad)
                    {
                        ctx.SetV(rt, ReadSimd(mem, addr, scale));
                    }
                    else
                    {
                        WriteSimd(mem, addr, scale, ctx.GetV(rt));
                    }
                }
                else
                {
                    // PRFM prefetch hint: size=3, opc=2
                    if (size == 3 && opc == 2)
                    {
                        return false;
                    }

                    if (opc == 0)
                    {
                        // Store
                        ulong val = ctx.ReadRegOrZero(rt);
                        switch (size)
                        {
                            case 0: mem.WriteGuest(addr, (byte)val); break;
                            case 1: mem.WriteGuest(addr, (ushort)val); break;
                            case 2: mem.WriteGuest(addr, (uint)val); break;
                            case 3: mem.WriteGuest(addr, val); break;
                        }
                    }
                    else if (opc == 1)
                    {
                        // Unsigned load
                        ulong val = size switch
                        {
                            0 => mem.ReadGuest<byte>(addr),
                            1 => mem.ReadGuest<ushort>(addr),
                            2 => mem.ReadGuest<uint>(addr),
                            _ => mem.ReadGuest<ulong>(addr),
                        };
                        ctx.WriteRegOrDiscard(rt, val);
                    }
                    else
                    {
                        // Signed load (opc == 2 -> 64-bit dest, opc == 3 -> 32-bit dest)
                        bool dest64 = opc == 2;
                        long sval = size switch
                        {
                            0 => mem.ReadGuest<sbyte>(addr),
                            1 => mem.ReadGuest<short>(addr),
                            2 => mem.ReadGuest<int>(addr),
                            _ => mem.ReadGuest<long>(addr),
                        };
                        ctx.WriteRegOrDiscard(rt, dest64 ? (ulong)sval : (uint)(int)sval);
                    }
                }

                if (writeback)
                {
                    ctx.WriteRegOrSp(rn, wbAddr);
                }

                return false;
            }

            return ExecuteUndefined(ctx, pc, insn);
        }

        // =====================================================================
        // 4. DATA PROCESSING — REGISTER
        // =====================================================================

        private static bool ExecuteDataProcReg(InterpreterExecutionContext ctx, ulong pc, uint insn)
        {
            bool is64 = (insn >> 31) != 0;
            bool op0 = ((insn >> 30) & 1u) != 0;
            bool op1 = ((insn >> 28) & 1u) != 0;
            uint op2 = (insn >> 21) & 0xFu;

            if (!op1)
            {
                if ((op2 & 0b1000u) == 0)
                {
                    // Logical (shifted register): AND, BIC, ORR, ORN, EOR, EON, ANDS, BICS
                    uint opc = (insn >> 29) & 3u;
                    int shiftType = (int)((insn >> 22) & 3u);
                    bool invert = ((insn >> 21) & 1u) != 0;
                    int rm = (int)((insn >> 16) & 0x1Fu);
                    int imm6 = (int)((insn >> 10) & 0x3Fu);
                    int rn = (int)((insn >> 5) & 0x1Fu);
                    int rd = (int)(insn & 0x1Fu);

                    ulong opA = ctx.ReadRegOrZero(rn);
                    ulong opB = ShiftReg(ctx.ReadRegOrZero(rm), shiftType, imm6, is64);
                    if (invert)
                    {
                        opB = ~opB;
                    }

                    if (!is64)
                    {
                        opA = (uint)opA;
                        opB = (uint)opB;
                    }

                    ulong res = opc switch
                    {
                        0 => opA & opB,
                        1 => opA | opB,
                        2 => opA ^ opB,
                        _ => opA & opB,
                    };

                    if (!is64)
                    {
                        res = (uint)res;
                    }

                    if (opc == 3)
                    {
                        bool neg = is64 ? ((long)res < 0) : ((int)(uint)res < 0);
                        ctx.SetNzcv(neg, res == 0, false, false);
                    }

                    ctx.WriteRegOrDiscard(rd, res);
                    return false;
                }
                else
                {
                    // Add/subtract (shifted or extended register)
                    bool isSub = ((insn >> 30) & 1u) != 0;
                    bool setFlags = ((insn >> 29) & 1u) != 0;
                    bool isExtended = ((insn >> 21) & 1u) != 0;
                    int rm = (int)((insn >> 16) & 0x1Fu);
                    int rn = (int)((insn >> 5) & 0x1Fu);
                    int rd = (int)(insn & 0x1Fu);

                    if (!isExtended)
                    {
                        int shiftType = (int)((insn >> 22) & 3u);
                        int imm6 = (int)((insn >> 10) & 0x3Fu);
                        ulong opA = ctx.ReadRegOrZero(rn);
                        ulong opB = ShiftReg(ctx.ReadRegOrZero(rm), shiftType, imm6, is64);
                        ulong res = AddSubWithFlags(ctx, opA, opB, isSub, is64, setFlags);
                        ctx.WriteRegOrDiscard(rd, res);
                        return false;
                    }
                    else
                    {
                        int option = (int)((insn >> 13) & 7u);
                        int imm3 = (int)((insn >> 10) & 7u);
                        ulong opA = ctx.ReadRegOrSp(rn);
                        ulong opB = ExtendReg(ctx.ReadRegOrZero(rm), option, imm3);
                        ulong res = AddSubWithFlags(ctx, opA, opB, isSub, is64, setFlags);
                        if (setFlags)
                        {
                            ctx.WriteRegOrDiscard(rd, res);
                        }
                        else
                        {
                            ctx.WriteRegOrSp(rd, res);
                        }
                        return false;
                    }
                }
            }

            // op1 == 1
            if (op2 == 0b0000)
            {
                // Add/subtract (with carry): ADC, ADCS, SBC, SBCS
                bool isSub = op0;
                bool setFlags = ((insn >> 29) & 1u) != 0;
                int rm = (int)((insn >> 16) & 0x1Fu);
                int rn = (int)((insn >> 5) & 0x1Fu);
                int rd = (int)(insn & 0x1Fu);

                ulong opA = ctx.ReadRegOrZero(rn);
                ulong opB = ctx.ReadRegOrZero(rm);
                ulong res = AddWithCarry(ctx, opA, isSub ? ~opB : opB, ctx.FlagC, is64, setFlags);
                ctx.WriteRegOrDiscard(rd, res);
                return false;
            }

            if (op2 == 0b0010)
            {
                // Conditional compare (register / immediate): CCMN, CCMP
                bool isSub = op0;
                bool isImm = ((insn >> 11) & 1u) != 0;
                int cond = (int)((insn >> 12) & 0xFu);
                uint nzcv = insn & 0xFu;
                int rn = (int)((insn >> 5) & 0x1Fu);
                ulong opA = ctx.ReadRegOrZero(rn);
                ulong opB = isImm ? ((insn >> 16) & 0x1Fu) : ctx.ReadRegOrZero((int)((insn >> 16) & 0x1Fu));

                if (ctx.EvaluateCondition(cond))
                {
                    AddSubWithFlags(ctx, opA, opB, isSub, is64, setFlags: true);
                }
                else
                {
                    ctx.Pstate = (ctx.Pstate & 0x0FFF_FFFFu) | (nzcv << 28);
                }
                return false;
            }

            if (op2 == 0b0100)
            {
                // Conditional select: CSEL, CSINC, CSINV, CSNEG
                bool invert = op0;
                bool inc = ((insn >> 10) & 1u) != 0;
                int cond = (int)((insn >> 12) & 0xFu);
                int rm = (int)((insn >> 16) & 0x1Fu);
                int rn = (int)((insn >> 5) & 0x1Fu);
                int rd = (int)(insn & 0x1Fu);

                ulong res;
                if (ctx.EvaluateCondition(cond))
                {
                    res = ctx.ReadRegOrZero(rn);
                }
                else
                {
                    res = ctx.ReadRegOrZero(rm);
                    if (invert) res = ~res;
                    if (inc) res = unchecked(res + 1UL);
                }

                if (!is64) res = (uint)res;
                ctx.WriteRegOrDiscard(rd, res);
                return false;
            }

            if (op2 == 0b0110)
            {
                int rm = (int)((insn >> 16) & 0x1Fu);
                int opcode = (int)((insn >> 10) & 0x3Fu);
                int rn = (int)((insn >> 5) & 0x1Fu);
                int rd = (int)(insn & 0x1Fu);

                if (op0)
                {
                    // Data-processing (1 source): RBIT, REV16, REV32, REV, CLZ, CLS
                    ulong src = ctx.ReadRegOrZero(rn);
                    ulong res;
                    switch (opcode)
                    {
                        case 0b000000: // RBIT
                            res = is64 ? ReverseBits64(src) : ReverseBits32((uint)src);
                            break;
                        case 0b000001: // REV16
                            res = ReverseBytes16(src, is64);
                            break;
                        case 0b000010: // REV32 (64-bit) / REV (32-bit)
                            res = is64 ? ReverseBytes32In64(src) : ReverseBytes32((uint)src);
                            break;
                        case 0b000011: // REV (64-bit)
                            res = is64 ? ReverseBytes64(src) : ReverseBytes32((uint)src);
                            break;
                        case 0b000100: // CLZ
                            res = is64 ? (ulong)BitOperations.LeadingZeroCount(src) : (ulong)BitOperations.LeadingZeroCount((uint)src);
                            break;
                        case 0b000101: // CLS
                            res = CountLeadingSignBits(src, is64);
                            break;
                        default:
                            // ARMv8.3 Pointer Authentication (PACIA/PACIB/PACDA/PACDB/AUTIA/AUTIB/AUTDA/AUTDB/XPACI/XPACD):
                            // Safe identity pass-through when opcode2 == 0b00001 (bits[15:10] = 000000..010011, bit[16]=1).
                            if (is64 && ((insn >> 16) & 0x1Fu) == 1u)
                            {
                                res = ctx.ReadRegOrZero(rd);
                                break;
                            }
                            return ExecuteUndefined(ctx, pc, insn);
                    }
                    ctx.WriteRegOrDiscard(rd, res);
                    return false;
                }
                else
                {
                    // Data-processing (2 source): UDIV, SDIV, LSLV, LSRV, ASRV, RORV, CRC32*
                    ulong opA = ctx.ReadRegOrZero(rn);
                    ulong opB = ctx.ReadRegOrZero(rm);
                    ulong res;

                    switch (opcode)
                    {
                        case 0b000010: // UDIV
                            if (is64)
                            {
                                res = opB == 0 ? 0UL : opA / opB;
                            }
                            else
                            {
                                uint ua = (uint)opA, ub = (uint)opB;
                                res = ub == 0 ? 0UL : (ua / ub);
                            }
                            break;
                        case 0b000011: // SDIV
                            if (is64)
                            {
                                long sa = (long)opA, sb = (long)opB;
                                if (sb == 0) res = 0UL;
                                else if (sa == long.MinValue && sb == -1) res = unchecked((ulong)long.MinValue);
                                else res = unchecked((ulong)(sa / sb));
                            }
                            else
                            {
                                int sa = (int)(uint)opA, sb = (int)(uint)opB;
                                if (sb == 0) res = 0UL;
                                else if (sa == int.MinValue && sb == -1) res = unchecked((uint)int.MinValue);
                                else res = unchecked((uint)(sa / sb));
                            }
                            break;
                        case 0b001000: // LSLV
                            res = is64 ? (opA << ((int)opB & 63)) : (uint)((uint)opA << ((int)opB & 31));
                            break;
                        case 0b001001: // LSRV
                            res = is64 ? (opA >> ((int)opB & 63)) : ((uint)opA >> ((int)opB & 31));
                            break;
                        case 0b001010: // ASRV
                            res = is64 ? (ulong)((long)opA >> ((int)opB & 63)) : (uint)((int)(uint)opA >> ((int)opB & 31));
                            break;
                        case 0b001011: // RORV
                            res = is64
                                ? BitOperations.RotateRight(opA, (int)opB & 63)
                                : BitOperations.RotateRight((uint)opA, (int)opB & 31);
                            break;
                        case 0b010000: // CRC32B
                        case 0b010001: // CRC32H
                        case 0b010010: // CRC32W
                        case 0b010011: // CRC32X
                        case 0b010100: // CRC32CB
                        case 0b010101: // CRC32CH
                        case 0b010110: // CRC32CW
                        case 0b010111: // CRC32CX
                        {
                            bool castagnoli = (opcode & 4) != 0;
                            int bytes = 1 << (opcode & 3);
                            res = ComputeCrc32((uint)opA, opB, bytes, castagnoli);
                            break;
                        }
                        default:
                            return ExecuteUndefined(ctx, pc, insn);
                    }

                    ctx.WriteRegOrDiscard(rd, res);
                    return false;
                }
            }

            if ((op2 & 0b1000u) != 0)
            {
                // Data-processing (3 source): MADD, MSUB, SMADDL, SMSUBL, SMULH, UMADDL, UMSUBL, UMULH
                uint op31 = (insn >> 21) & 7u;
                bool o0 = ((insn >> 15) & 1u) != 0;
                int rm = (int)((insn >> 16) & 0x1Fu);
                int ra = (int)((insn >> 10) & 0x1Fu);
                int rn = (int)((insn >> 5) & 0x1Fu);
                int rd = (int)(insn & 0x1Fu);

                ulong nVal = ctx.ReadRegOrZero(rn);
                ulong mVal = ctx.ReadRegOrZero(rm);
                ulong aVal = ctx.ReadRegOrZero(ra);
                ulong res;

                switch (op31)
                {
                    case 0b000: // MADD / MSUB
                        if (is64)
                        {
                            ulong prod = unchecked(nVal * mVal);
                            res = o0 ? unchecked(aVal - prod) : unchecked(aVal + prod);
                        }
                        else
                        {
                            uint prod = unchecked((uint)nVal * (uint)mVal);
                            res = o0 ? unchecked((uint)aVal - prod) : unchecked((uint)aVal + prod);
                        }
                        break;
                    case 0b001: // SMADDL / SMSUBL
                    {
                        long prod = unchecked((long)(int)(uint)nVal * (long)(int)(uint)mVal);
                        res = o0 ? unchecked(aVal - (ulong)prod) : unchecked(aVal + (ulong)prod);
                        break;
                    }
                    case 0b010: // SMULH
                    {
                        res = (ulong)Math.BigMul((long)nVal, (long)mVal, out _);
                        break;
                    }
                    case 0b101: // UMADDL / UMSUBL
                    {
                        ulong prod = unchecked((ulong)(uint)nVal * (ulong)(uint)mVal);
                        res = o0 ? unchecked(aVal - prod) : unchecked(aVal + prod);
                        break;
                    }
                    case 0b110: // UMULH
                    {
                        res = Math.BigMul(nVal, mVal, out _);
                        break;
                    }
                    default:
                        return ExecuteUndefined(ctx, pc, insn);
                }

                ctx.WriteRegOrDiscard(rd, res);
                return false;
            }

            return ExecuteUndefined(ctx, pc, insn);
        }

        // =====================================================================
        // HELPER MATH & BIT OPERATIONS
        // =====================================================================

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static long SignExtend(uint value, int bits)
        {
            int shift = 64 - bits;
            return ((long)value << shift) >> shift;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong AddSubWithFlags(
            InterpreterExecutionContext ctx,
            ulong op1,
            ulong op2,
            bool isSub,
            bool is64,
            bool setFlags)
        {
            return AddWithCarry(ctx, op1, isSub ? ~op2 : op2, isSub, is64, setFlags);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong AddWithCarry(
            InterpreterExecutionContext ctx,
            ulong op1,
            ulong op2,
            bool carryIn,
            bool is64,
            bool setFlags)
        {
            if (is64)
            {
                UInt128 sum = (UInt128)op1 + (UInt128)op2 + (carryIn ? (UInt128)1 : UInt128.Zero);
                ulong res = (ulong)sum;

                if (setFlags)
                {
                    bool n = (long)res < 0;
                    bool z = res == 0;
                    bool c = (sum >> 64) != UInt128.Zero;
                    bool v = ((~(op1 ^ op2) & (op1 ^ res)) >> 63) != 0;
                    ctx.SetNzcv(n, z, c, v);
                }
                return res;
            }
            else
            {
                uint a = (uint)op1;
                uint b = (uint)op2;
                ulong sum = (ulong)a + (ulong)b + (carryIn ? 1UL : 0UL);
                uint res = (uint)sum;

                if (setFlags)
                {
                    bool n = (int)res < 0;
                    bool z = res == 0;
                    bool c = (sum >> 32) != 0;
                    bool v = ((~(a ^ b) & (a ^ res)) >> 31) != 0;
                    ctx.SetNzcv(n, z, c, v);
                }
                return res;
            }
        }

        internal static bool TryDecodeBitMasks(uint immN, uint imms, uint immr, int regSize, bool immediate, out ulong wmask, out ulong tmask)
        {
            wmask = 0;
            tmask = 0;

            int len;
            if (immediate)
            {
                uint combined = (immN << 6) | (~imms & 0x3Fu);
                if (combined == 0)
                {
                    return false;
                }

                len = 31 - BitOperations.LeadingZeroCount(combined);
                if (len < 1)
                {
                    return false;
                }
            }
            else
            {
                // For BFM/SBFM/UBFM, element size is the full register width (N=1 -> 64, N=0 -> 32)
                // and imms == levels (e.g. 63 for 64-bit LSR/ASR) is valid.
                len = immN != 0 ? 6 : 5;
            }

            int esize = 1 << len;
            if (esize > regSize)
            {
                return false;
            }

            uint levels = (uint)(esize - 1);
            uint s = imms & levels;
            uint r = immr & levels;

            if (immediate && s == levels)
            {
                return false;
            }

            uint diff = (s - r) & levels;
            ulong welem = OneBits((int)s + 1);
            ulong telem = OneBits((int)diff + 1);

            ulong wrot = RotateRight(welem, (int)r, esize);
            wmask = ReplicatePattern(wrot, esize, regSize);
            tmask = ReplicatePattern(telem, esize, regSize);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong OneBits(int count) => count >= 64 ? ulong.MaxValue : ((1UL << count) - 1UL);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong RotateRight(ulong value, int shift, int width)
        {
            if (width == 64)
            {
                return BitOperations.RotateRight(value, shift & 63);
            }

            shift &= (width - 1);
            ulong mask = OneBits(width);
            value &= mask;
            return shift == 0 ? value : (((value >> shift) | (value << (width - shift))) & mask);
        }

        private static ulong ReplicatePattern(ulong pattern, int esize, int totalBits)
        {
            ulong result = pattern;
            for (int size = esize; size < totalBits; size <<= 1)
            {
                result |= result << size;
            }
            return totalBits == 64 ? result : (uint)result;
        }

        private static ulong ShiftReg(ulong value, int shiftType, int amount, bool is64)
        {
            if (!is64)
            {
                uint w = (uint)value;
                amount &= 31;
                return shiftType switch
                {
                    0 => w << amount,
                    1 => w >> amount,
                    2 => (uint)((int)w >> amount),
                    3 => BitOperations.RotateRight(w, amount),
                    _ => w,
                };
            }

            amount &= 63;
            return shiftType switch
            {
                0 => value << amount,
                1 => value >> amount,
                2 => (ulong)((long)value >> amount),
                3 => BitOperations.RotateRight(value, amount),
                _ => value,
            };
        }

        private static ulong ExtendReg(ulong value, int option, int shift)
        {
            ulong ext = option switch
            {
                0b000 => (byte)value,                      // UXTB
                0b001 => (ushort)value,                    // UXTH
                0b010 => (uint)value,                      // UXTW
                0b011 => value,                            // UXTX
                0b100 => (ulong)(long)(sbyte)(byte)value,  // SXTB
                0b101 => (ulong)(long)(short)(ushort)value,// SXTH
                0b110 => (ulong)(long)(int)(uint)value,    // SXTW
                0b111 => value,                            // SXTX
                _ => value,
            };
            return ext << shift;
        }

        internal static V128 ReadSimd(IMemoryManager mem, ulong addr, int scale) => scale switch
        {
            0 => new V128((ulong)mem.ReadGuest<byte>(addr), 0),
            1 => new V128((ulong)mem.ReadGuest<ushort>(addr), 0),
            2 => new V128((ulong)mem.ReadGuest<uint>(addr), 0),
            3 => new V128(mem.ReadGuest<ulong>(addr), 0),
            4 => new V128(mem.ReadGuest<ulong>(addr), mem.ReadGuest<ulong>(addr + 8)),
            _ => V128.Zero,
        };

        internal static void WriteSimd(IMemoryManager mem, ulong addr, int scale, V128 val)
        {
            switch (scale)
            {
                case 0: mem.WriteGuest(addr, val.Extract<byte>(0)); break;
                case 1: mem.WriteGuest(addr, val.Extract<ushort>(0)); break;
                case 2: mem.WriteGuest(addr, val.Extract<uint>(0)); break;
                case 3: mem.WriteGuest(addr, val.Extract<ulong>(0)); break;
                case 4:
                    mem.WriteGuest(addr, val.Extract<ulong>(0));
                    mem.WriteGuest(addr + 8, val.Extract<ulong>(1));
                    break;
            }
        }

        private static uint ReverseBits32(uint v)
        {
            v = ((v >> 1) & 0x55555555u) | ((v & 0x55555555u) << 1);
            v = ((v >> 2) & 0x33333333u) | ((v & 0x33333333u) << 2);
            v = ((v >> 4) & 0x0F0F0F0Fu) | ((v & 0x0F0F0F0Fu) << 4);
            v = ((v >> 8) & 0x00FF00FFu) | ((v & 0x00FF00FFu) << 8);
            return (v >> 16) | (v << 16);
        }

        private static ulong ReverseBits64(ulong v)
        {
            uint lo = ReverseBits32((uint)v);
            uint hi = ReverseBits32((uint)(v >> 32));
            return ((ulong)lo << 32) | hi;
        }

        private static ulong ReverseBytes16(ulong v, bool is64)
        {
            ulong r = ((v & 0x00FF_00FF_00FF_00FFUL) << 8) | ((v >> 8) & 0x00FF_00FF_00FF_00FFUL);
            return is64 ? r : (uint)r;
        }

        private static uint ReverseBytes32(uint v)
        {
            return ((v & 0x000000FFu) << 24)
                 | ((v & 0x0000FF00u) << 8)
                 | ((v & 0x00FF0000u) >> 8)
                 | ((v & 0xFF000000u) >> 24);
        }

        private static ulong ReverseBytes32In64(ulong v)
        {
            return ((ulong)ReverseBytes32((uint)(v >> 32)) << 32) | ReverseBytes32((uint)v);
        }

        private static ulong ReverseBytes64(ulong v)
        {
            return ((ulong)ReverseBytes32((uint)v) << 32) | ReverseBytes32((uint)(v >> 32));
        }

        private static ulong CountLeadingSignBits(ulong v, bool is64)
        {
            if (is64)
            {
                ulong x = v ^ (ulong)((long)v >> 63);
                return (ulong)BitOperations.LeadingZeroCount(x) - 1UL;
            }
            else
            {
                uint w = (uint)v;
                uint x = w ^ (uint)((int)w >> 31);
                return (ulong)BitOperations.LeadingZeroCount(x) - 1UL;
            }
        }

        private static uint ComputeCrc32(uint acc, ulong data, int byteCount, bool castagnoli)
        {
            uint poly = castagnoli ? 0x82F63B78u : 0xEDB88320u;
            for (int b = 0; b < byteCount; b++)
            {
                acc ^= (byte)(data >> (b * 8));
                for (int bit = 0; bit < 8; bit++)
                {
                    acc = (acc & 1u) != 0 ? ((acc >> 1) ^ poly) : (acc >> 1);
                }
            }
            return acc;
        }
    }
}
