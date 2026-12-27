using ARMeilleure.Memory;
using Ryujinx.Memory;
using System;
using System.Runtime.CompilerServices;

namespace Ryujinx.Cpu.Interpreter
{
    /// <summary>
    /// Decodes A64 guest instructions into data-only <see cref="DecodedBlock"/> sequences.
    /// Stops each basic block at control-flow transfers, exceptions (SVC/BRK), cache
    /// maintenance, page boundaries, or <see cref="MaxBlockInstructions"/>.
    /// </summary>
    internal static class A64Decoder
    {
        public const int MaxBlockInstructions = 64;

        public static DecodedBlock DecodeBlock(IMemoryManager memory, ulong startAddress)
        {
            Span<DecodedInstruction> temp = stackalloc DecodedInstruction[MaxBlockInstructions];
            int count = 0;
            ulong pc = startAddress;
            ulong startPage = startAddress >> 12;

            while (count < MaxBlockInstructions)
            {
                // Never cross a 4 KiB page boundary while decoding a block, and ensure all 4 bytes
                // of the instruction lie on the mapped page so preloading cannot fault across pages.
                if (((pc >> 12) != startPage || ((pc + 3UL) >> 12) != startPage) && count > 0)
                {
                    break;
                }

                if (!memory.IsMapped(pc) || (((pc + 3UL) >> 12) != (pc >> 12) && !memory.IsMapped(pc + 3UL)))
                {
                    break;
                }

                uint raw;
                try
                {
                    raw = memory.Read<uint>(pc);
                }
                catch (InvalidMemoryRegionException)
                {
                    // Concurrent unmap or unmapped page boundary: stop decoding cleanly.
                    break;
                }

                A64OpClass opClass = Classify(raw);
                bool endsBlock = IsBlockTerminator(raw, opClass);

                temp[count++] = new DecodedInstruction(raw, opClass, endsBlock);
                pc += 4;

                if (endsBlock)
                {
                    break;
                }
            }

            if (count == 0)
            {
                // Unmapped fetch: emit single sentinel instruction so executor faults via ReadGuest<uint>.
                return new DecodedBlock(startAddress, new[] { new DecodedInstruction(0, A64OpClass.Unknown, true) });
            }

            var instructions = new DecodedInstruction[count];
            temp[..count].CopyTo(instructions);
            return new DecodedBlock(startAddress, instructions);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static A64OpClass Classify(uint insn)
        {
            uint op0 = (insn >> 25) & 0xFu;

            // ARMv8-A A64 top-level decode table (op0 = bits[28:25]):
            // 100x (8, 9)           -> Data Processing - Immediate
            // 101x (10, 11)         -> Branches, Exception Generating & System
            // x1x0 (4, 6, 12, 14)   -> Loads and Stores
            // x101 (5, 13)          -> Data Processing - Register
            // x111 (7, 15)          -> Data Processing - Scalar FP and Advanced SIMD
            return op0 switch
            {
                0b1000 or 0b1001 => A64OpClass.DataProcImm,
                0b1010 or 0b1011 => A64OpClass.BranchExceptionSystem,
                0b0100 or 0b0110 or 0b1100 or 0b1110 => A64OpClass.LoadStore,
                0b0101 or 0b1101 => A64OpClass.DataProcReg,
                0b0111 or 0b1111 => A64OpClass.FpSimd,
                _ => A64OpClass.Unknown,
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsBlockTerminator(uint insn, A64OpClass opClass)
        {
            if (opClass == A64OpClass.Unknown)
            {
                return true;
            }

            if (opClass != A64OpClass.BranchExceptionSystem)
            {
                return false;
            }

            // System register MRS/MSR and pure hints/barriers don't change PC, except
            // SYS (IC/DC cache maintenance) or exceptions/branches which end the block.
            // Checking (insn & 0xFFC00000) == 0xD5000000 covers system instructions:
            // keep NOP/HINT/DMB/DSB/MRS/MSR inside the block, terminate on SYS/ISB/branches/SVC/BRK.
            if ((insn & 0xFFC0_0000u) == 0xD500_0000u)
            {
                // System instructions:
                // NOP/HINT: 0xD503201F..0xD5032FFF
                // Barriers DMB/DSB/CLREX: (insn & 0xFFFFF09F) == 0xD503309F (ISB has crm/op2=6 -> terminate)
                // MRS/MSR (register): (insn & 0xFFD00000) == 0xD5100000 -> safe inside block
                if ((insn & 0xFFD0_0000u) == 0xD510_0000u)
                {
                    return false;
                }

                // HINT (NOP/YIELD/etc.)
                if ((insn & 0xFFFF_F01Fu) == 0xD503_201Fu)
                {
                    return false;
                }

                // Barrier: ISB terminates block (could follow self-modifying code), DMB/DSB/CLREX continue
                if ((insn & 0xFFFF_F0FFu) == 0xD503_30DFu)
                {
                    return true;
                }

                if ((insn & 0xFFFF_F09Fu) == 0xD503_301Fu || (insn & 0xFFFF_F0FFu) == 0xD503_305Fu || (insn & 0xFFFF_F0FFu) == 0xD503_309Fu || (insn & 0xFFFF_F0FFu) == 0xD503_30BFu)
                {
                    return false;
                }

                // SYS (DC ZVA / IC IVAU / etc.) ends block so any cache invalidation takes effect immediately
                return true;
            }

            // All branches (B, BL, B.cond, CBZ, CBNZ, TBZ, TBNZ, BR, BLR, RET) and SVC/BRK/HLT terminate block
            return true;
        }
    }
}
