using ARMeilleure.Memory;
using System;
using System.Threading;

namespace Ryujinx.Cpu.Interpreter
{
    /// <summary>
    /// Thread-safe host-synchronized executor for ARMv8.0 Exclusive / Ordered loads &amp; stores
    /// (<c>LDXR/LDAXR/STXR/STLXR/LDXP/LDAXP/STXP/STLXP/LDAR/STLR/LDLAR/STLLR</c>) and
    /// ARMv8.1 LSE atomics (<c>LDADD/LDCLR/LDEOR/LDSET/LDSMAX/LDSMIN/LDUMAX/LDUMIN/SWP/CAS/CASP</c>).
    /// </summary>
    internal static class A64AtomicsExecutor
    {
        public static bool TryExecuteLoadStoreExclusiveOrAtomic(
            InterpreterExecutionContext ctx,
            IMemoryManager mem,
            uint insn)
        {
            // ARMv8.0 Load/Store Exclusive & Ordered + ARMv8.1 CAS / CASP:
            // bits[29:24] == 0b001000 => (insn & 0x3F00_0000) == 0x0800_0000
            if ((insn & 0x3F00_0000u) == 0x0800_0000u)
            {
                return ExecuteExclusiveOrCas(ctx, mem, insn);
            }

            // ARMv8.1 LSE Atomic Memory Operations (LDADD/LDCLR/LDEOR/LDSET/LDSMAX/LDSMIN/LDUMAX/LDUMIN/SWP):
            // size[31:30] 111 0 00 A[23] R[22] 1 Rs[20:16] o3[15] opc[14:12] 00 Rn[9:5] Rt[4:0]
            if ((insn & 0x3F20_0C00u) == 0x3820_0000u)
            {
                return ExecuteLseAtomic(ctx, mem, insn);
            }

            return false;
        }

        private static bool ExecuteExclusiveOrCas(InterpreterExecutionContext ctx, IMemoryManager mem, uint insn)
        {
            int size = (int)((insn >> 30) & 3u);
            bool o2 = ((insn >> 23) & 1u) != 0;
            bool isLoad = ((insn >> 22) & 1u) != 0;
            bool o1 = ((insn >> 21) & 1u) != 0;
            int rs = (int)((insn >> 16) & 0x1Fu);
            bool o0 = ((insn >> 15) & 1u) != 0;
            int rt2 = (int)((insn >> 10) & 0x1Fu);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rt = (int)(insn & 0x1Fu);

            ulong addr = ctx.ReadRegOrSp(rn);

            // CASP / CASPA / CASPL / CASPAL: (insn & 0xBFA0_7C00) == 0x0820_7C00
            if (!o2 && o1 && ((insn & 0x8000_0000u) == 0) && rt2 == 31)
            {
                ExecuteCasp(ctx, mem, addr, size == 1, rs, rt);
                return true;
            }

            // CAS / CASA / CASL / CASAL: o2=1, o1=1, rt2=31
            if (o2 && o1 && rt2 == 31)
            {
                ExecuteCas(ctx, mem, addr, size, rs, rt);
                return true;
            }

            // Load-Acquire / Store-Release (non-exclusive): o2=1, o1=0
            if (o2 && !o1)
            {
                object stripeLock = ctx.Monitor.GetStripeLock(addr, out int stripe);
                lock (stripeLock)
                {
                    if (isLoad)
                    {
                        ulong val = ReadUnsigned(mem, addr, size);
                        Thread.MemoryBarrier();
                        ctx.WriteRegOrDiscard(rt, val);
                    }
                    else
                    {
                        Thread.MemoryBarrier();
                        WriteUnsigned(mem, addr, size, ctx.ReadRegOrZero(rt));
                        ctx.Monitor.BumpVersionLocked(stripe);
                    }
                }
                return true;
            }

            // Load/Store Exclusive Single: o2=0, o1=0
            if (!o2 && !o1)
            {
                object stripeLock = ctx.Monitor.GetStripeLock(addr, out int stripe);
                lock (stripeLock)
                {
                    if (isLoad)
                    {
                        ulong val = ReadUnsigned(mem, addr, size);
                        if (o0)
                        {
                            Thread.MemoryBarrier();
                        }

                        ctx.HasExclusiveReservation = true;
                        ctx.ExclusiveAddress = addr & ~63UL;
                        ctx.ExclusiveVersion = ctx.Monitor.GetVersionLocked(stripe);
                        ctx.WriteRegOrDiscard(rt, val);
                    }
                    else
                    {
                        bool success = ctx.HasExclusiveReservation
                            && ctx.ExclusiveAddress == (addr & ~63UL)
                            && ctx.ExclusiveVersion == ctx.Monitor.GetVersionLocked(stripe);

                        ctx.HasExclusiveReservation = false;

                        if (success)
                        {
                            if (o0)
                            {
                                Thread.MemoryBarrier();
                            }

                            WriteUnsigned(mem, addr, size, ctx.ReadRegOrZero(rt));
                            ctx.Monitor.BumpVersionLocked(stripe);
                            ctx.WriteRegOrDiscard(rs, 0UL);
                        }
                        else
                        {
                            ctx.WriteRegOrDiscard(rs, 1UL);
                        }
                    }
                }
                return true;
            }

            // Load/Store Exclusive Pair: o2=0, o1=1 (size=2 -> 32-bit pair, size=3 -> 64-bit pair)
            if (!o2 && o1 && (size == 2 || size == 3))
            {
                bool is64 = size == 3;
                ulong elemBytes = is64 ? 8UL : 4UL;
                object stripeLock = ctx.Monitor.GetStripeLock(addr, out int stripe);
                lock (stripeLock)
                {
                    if (isLoad)
                    {
                        ulong v1 = ReadUnsigned(mem, addr, size);
                        ulong v2 = ReadUnsigned(mem, addr + elemBytes, size);
                        if (o0)
                        {
                            Thread.MemoryBarrier();
                        }

                        ctx.HasExclusiveReservation = true;
                        ctx.ExclusiveAddress = addr & ~63UL;
                        ctx.ExclusiveVersion = ctx.Monitor.GetVersionLocked(stripe);
                        ctx.WriteRegOrDiscard(rt, v1);
                        ctx.WriteRegOrDiscard(rt2, v2);
                    }
                    else
                    {
                        bool success = ctx.HasExclusiveReservation
                            && ctx.ExclusiveAddress == (addr & ~63UL)
                            && ctx.ExclusiveVersion == ctx.Monitor.GetVersionLocked(stripe);

                        ctx.HasExclusiveReservation = false;

                        if (success)
                        {
                            if (o0)
                            {
                                Thread.MemoryBarrier();
                            }

                            WriteUnsigned(mem, addr, size, ctx.ReadRegOrZero(rt));
                            WriteUnsigned(mem, addr + elemBytes, size, ctx.ReadRegOrZero(rt2));
                            ctx.Monitor.BumpVersionLocked(stripe);
                            ctx.WriteRegOrDiscard(rs, 0UL);
                        }
                        else
                        {
                            ctx.WriteRegOrDiscard(rs, 1UL);
                        }
                    }
                }
                return true;
            }

            return false;
        }

        private static void ExecuteCas(InterpreterExecutionContext ctx, IMemoryManager mem, ulong addr, int size, int rs, int rt)
        {
            ulong mask = SizeMask(size);
            ulong expected = ctx.ReadRegOrZero(rs) & mask;
            ulong desired = ctx.ReadRegOrZero(rt) & mask;

            object stripeLock = ctx.Monitor.GetStripeLock(addr, out int stripe);
            lock (stripeLock)
            {
                Thread.MemoryBarrier();
                ulong current = ReadUnsigned(mem, addr, size);
                if (current == expected)
                {
                    WriteUnsigned(mem, addr, size, desired);
                    ctx.Monitor.BumpVersionLocked(stripe);
                }
                Thread.MemoryBarrier();
                ctx.WriteRegOrDiscard(rs, current);
            }
        }

        private static void ExecuteCasp(InterpreterExecutionContext ctx, IMemoryManager mem, ulong addr, bool is64, int rs, int rt)
        {
            int elemSize = is64 ? 3 : 2;
            ulong elemBytes = is64 ? 8UL : 4UL;
            ulong mask = is64 ? ulong.MaxValue : uint.MaxValue;

            ulong exp0 = ctx.ReadRegOrZero(rs) & mask;
            ulong exp1 = ctx.ReadRegOrZero(rs + 1) & mask;
            ulong des0 = ctx.ReadRegOrZero(rt) & mask;
            ulong des1 = ctx.ReadRegOrZero(rt + 1) & mask;

            object stripeLock = ctx.Monitor.GetStripeLock(addr, out int stripe);
            lock (stripeLock)
            {
                Thread.MemoryBarrier();
                ulong cur0 = ReadUnsigned(mem, addr, elemSize);
                ulong cur1 = ReadUnsigned(mem, addr + elemBytes, elemSize);
                if (cur0 == exp0 && cur1 == exp1)
                {
                    WriteUnsigned(mem, addr, elemSize, des0);
                    WriteUnsigned(mem, addr + elemBytes, elemSize, des1);
                    ctx.Monitor.BumpVersionLocked(stripe);
                }
                Thread.MemoryBarrier();
                ctx.WriteRegOrDiscard(rs, cur0);
                ctx.WriteRegOrDiscard(rs + 1, cur1);
            }
        }

        private static bool ExecuteLseAtomic(InterpreterExecutionContext ctx, IMemoryManager mem, uint insn)
        {
            int size = (int)((insn >> 30) & 3u);
            int rs = (int)((insn >> 16) & 0x1Fu);
            bool o3 = ((insn >> 15) & 1u) != 0;
            int opc = (int)((insn >> 12) & 7u);
            int rn = (int)((insn >> 5) & 0x1Fu);
            int rt = (int)(insn & 0x1Fu);

            if (o3 && opc != 0)
            {
                return false;
            }

            ulong addr = ctx.ReadRegOrSp(rn);
            ulong mask = SizeMask(size);
            ulong operand = ctx.ReadRegOrZero(rs) & mask;

            object stripeLock = ctx.Monitor.GetStripeLock(addr, out int stripe);
            lock (stripeLock)
            {
                Thread.MemoryBarrier();
                ulong oldVal = ReadUnsigned(mem, addr, size);
                ulong newVal;

                if (o3)
                {
                    // SWP
                    newVal = operand;
                }
                else
                {
                    newVal = opc switch
                    {
                        0 => unchecked(oldVal + operand) & mask, // LDADD
                        1 => (oldVal & ~operand) & mask,         // LDCLR
                        2 => (oldVal ^ operand) & mask,          // LDEOR
                        3 => (oldVal | operand) & mask,          // LDSET
                        4 => SignedMax(oldVal, operand, size),   // LDSMAX
                        5 => SignedMin(oldVal, operand, size),   // LDSMIN
                        6 => Math.Max(oldVal, operand),          // LDUMAX
                        7 => Math.Min(oldVal, operand),          // LDUMIN
                        _ => oldVal,
                    };
                }

                WriteUnsigned(mem, addr, size, newVal);
                ctx.Monitor.BumpVersionLocked(stripe);
                Thread.MemoryBarrier();

                ctx.WriteRegOrDiscard(rt, oldVal);
            }

            return true;
        }

        private static ulong SizeMask(int size) => size switch
        {
            0 => 0xFFUL,
            1 => 0xFFFFUL,
            2 => 0xFFFF_FFFFUL,
            _ => ulong.MaxValue,
        };

        private static ulong SignedMax(ulong a, ulong b, int size)
        {
            long sa = SignExtend(a, size);
            long sb = SignExtend(b, size);
            return (ulong)(sa > sb ? sa : sb) & SizeMask(size);
        }

        private static ulong SignedMin(ulong a, ulong b, int size)
        {
            long sa = SignExtend(a, size);
            long sb = SignExtend(b, size);
            return (ulong)(sa < sb ? sa : sb) & SizeMask(size);
        }

        private static long SignExtend(ulong value, int size) => size switch
        {
            0 => (sbyte)(byte)value,
            1 => (short)(ushort)value,
            2 => (int)(uint)value,
            _ => (long)value,
        };

        private static ulong ReadUnsigned(IMemoryManager mem, ulong addr, int size) => size switch
        {
            0 => mem.ReadGuest<byte>(addr),
            1 => mem.ReadGuest<ushort>(addr),
            2 => mem.ReadGuest<uint>(addr),
            _ => mem.ReadGuest<ulong>(addr),
        };

        private static void WriteUnsigned(IMemoryManager mem, ulong addr, int size, ulong value)
        {
            switch (size)
            {
                case 0:
                    mem.WriteGuest(addr, (byte)value);
                    break;
                case 1:
                    mem.WriteGuest(addr, (ushort)value);
                    break;
                case 2:
                    mem.WriteGuest(addr, (uint)value);
                    break;
                default:
                    mem.WriteGuest(addr, value);
                    break;
            }
        }
    }
}
