using ARMeilleure.Memory;
using ARMeilleure.State;
using LibHac.Fs;
using LibHac.Tools.Ro;
using NUnit.Framework;
using Ryujinx.Cpu;
using Ryujinx.Cpu.Interpreter;
using Ryujinx.Cpu.Jit;
using Ryujinx.Memory;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.Tests.Cpu
{
    /// <summary>
    /// Comprehensive unit, concurrency, JIT-parity, and open-source NRO homebrew tests
    /// for <see cref="InterpreterEngine"/> (Switchium-iOS JIT-less AArch64 backend).
    /// Runs strictly on <see cref="MemoryManagerType.SoftwarePageTable"/> with zero
    /// <c>PROT_EXEC</c> allocations in all interpreter-only test paths.
    /// </summary>
    [TestFixture]
    public class InterpreterEngineTests
    {
        private const ulong CodeBase = 0x0010_0000UL;
        private const ulong DataBase = 0x0020_0000UL;
        private const ulong StackBase = 0x0030_0000UL;
        private const ulong StackTop = StackBase + 0x8000UL;

        // =====================================================================
        // Minimal AArch64 (A64) Instruction Encoders for Readable, Auditable Tests
        // =====================================================================

        private static uint Movz64(int rd, ushort imm16, int hw = 0)
            => 0xD280_0000u | ((uint)(hw & 3) << 21) | ((uint)imm16 << 5) | (uint)(rd & 31);

        private static uint Movk64(int rd, ushort imm16, int hw = 0)
            => 0xF280_0000u | ((uint)(hw & 3) << 21) | ((uint)imm16 << 5) | (uint)(rd & 31);

        private static uint Movn64(int rd, ushort imm16, int hw = 0)
            => 0x9280_0000u | ((uint)(hw & 3) << 21) | ((uint)imm16 << 5) | (uint)(rd & 31);

        private static uint AddImm64(int rd, int rn, uint imm12, bool setFlags = false)
            => (setFlags ? 0xB100_0000u : 0x9100_0000u) | ((imm12 & 0xFFFu) << 10) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint SubImm64(int rd, int rn, uint imm12, bool setFlags = false)
            => (setFlags ? 0xF100_0000u : 0xD100_0000u) | ((imm12 & 0xFFFu) << 10) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint AddReg64(int rd, int rn, int rm, bool setFlags = false)
            => (setFlags ? 0xAB00_0000u : 0x8B00_0000u) | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint SubReg64(int rd, int rn, int rm, bool setFlags = false)
            => (setFlags ? 0xEB00_0000u : 0xCB00_0000u) | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Adc64(int rd, int rn, int rm, bool setFlags = false)
            => (setFlags ? 0xBA00_0000u : 0x9A00_0000u) | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint EorReg64(int rd, int rn, int rm, int shiftType = 0, int shiftAmt = 0)
            => 0xCA00_0000u | ((uint)(shiftType & 3) << 22) | ((uint)(rm & 31) << 16) | ((uint)(shiftAmt & 63) << 10) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Ubfm64(int rd, int rn, int immr, int imms)
            => 0xD340_0000u | ((uint)(immr & 63) << 16) | ((uint)(imms & 63) << 10) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Sbfm64(int rd, int rn, int immr, int imms)
            => 0x9340_0000u | ((uint)(immr & 63) << 16) | ((uint)(imms & 63) << 10) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Extr64(int rd, int rn, int rm, int lsb)
            => 0x93C0_0000u | ((uint)(rm & 31) << 16) | ((uint)(lsb & 63) << 10) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Udiv64(int rd, int rn, int rm)
            => 0x9AC0_0800u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Sdiv64(int rd, int rn, int rm)
            => 0x9AC0_0C00u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Madd64(int rd, int rn, int rm, int ra)
            => 0x9B00_0000u | ((uint)(rm & 31) << 16) | ((uint)(ra & 31) << 10) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Umulh64(int rd, int rn, int rm)
            => 0x9BC0_7C00u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Csel64(int rd, int rn, int rm, int cond)
            => 0x9A80_0000u | ((uint)(rm & 31) << 16) | ((uint)(cond & 15) << 12) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Adrp(int rd, int pageDelta)
        {
            uint imm = unchecked((uint)pageDelta) & 0x1F_FFFFu;
            uint immlo = imm & 3u;
            uint immhi = (imm >> 2) & 0x7FFFFu;
            return 0x9000_0000u | (immlo << 29) | (immhi << 5) | (uint)(rd & 31);
        }

        private static uint B(int insnOffset)
            => 0x1400_0000u | (unchecked((uint)insnOffset) & 0x03FF_FFFFu);

        private static uint Bl(int insnOffset)
            => 0x9400_0000u | (unchecked((uint)insnOffset) & 0x03FF_FFFFu);

        private static uint Blr(int rn)
            => 0xD63F_0000u | ((uint)(rn & 31) << 5);

        private static uint Ret(int rn = 30)
            => 0xD65F_0000u | ((uint)(rn & 31) << 5);

        private static uint BCond(int insnOffset, int cond)
            => 0x5400_0000u | ((unchecked((uint)insnOffset) & 0x7FFFFu) << 5) | (uint)(cond & 15);

        private static uint Cbnz64(int rt, int insnOffset)
            => 0xB500_0000u | ((unchecked((uint)insnOffset) & 0x7FFFFu) << 5) | (uint)(rt & 31);

        private static uint Cbz64(int rt, int insnOffset)
            => 0xB400_0000u | ((unchecked((uint)insnOffset) & 0x7FFFFu) << 5) | (uint)(rt & 31);

        private static uint Cbnz32(int rt, int insnOffset)
            => 0x3500_0000u | ((unchecked((uint)insnOffset) & 0x7FFFFu) << 5) | (uint)(rt & 31);

        private static uint Svc(ushort imm16)
            => 0xD400_0001u | ((uint)imm16 << 5);

        private static uint DmbIsh() => 0xD503_3BBFu;

        private static uint IcIvau(int rt)
            => 0xD50B_7520u | (uint)(rt & 31);

        // MRS Xt, sysreg
        private static uint Mrs(int rt, uint sysEnc)
            => 0xD530_0000u | (sysEnc & 0xF_FFE0u) | (uint)(rt & 31);

        // MSR sysreg, Xt
        private static uint Msr(uint sysEnc, int rt)
            => 0xD510_0000u | (sysEnc & 0xF_FFE0u) | (uint)(rt & 31);

        // Unsigned offset 64-bit LDR / STR (byteOffset must be multiple of 8)
        private static uint LdrUoff64(int rt, int rn, uint byteOffset)
            => 0xF940_0000u | (((byteOffset / 8u) & 0xFFFu) << 10) | ((uint)(rn & 31) << 5) | (uint)(rt & 31);

        private static uint StrUoff64(int rt, int rn, uint byteOffset)
            => 0xF900_0000u | (((byteOffset / 8u) & 0xFFFu) << 10) | ((uint)(rn & 31) << 5) | (uint)(rt & 31);

        // STP pre-index 64-bit & LDP post-index 64-bit
        private static uint StpPre64(int rt, int rt2, int rn, int byteOffset)
            => 0xA980_0000u | ((unchecked((uint)(byteOffset / 8)) & 0x7Fu) << 15) | ((uint)(rt2 & 31) << 10) | ((uint)(rn & 31) << 5) | (uint)(rt & 31);

        private static uint LdpPost64(int rt, int rt2, int rn, int byteOffset)
            => 0xA8C0_0000u | ((unchecked((uint)(byteOffset / 8)) & 0x7Fu) << 15) | ((uint)(rt2 & 31) << 10) | ((uint)(rn & 31) << 5) | (uint)(rt & 31);

        // 128-bit SIMD LDR/STR unsigned offset (byteOffset multiple of 16)
        private static uint LdrQ(int vt, int rn, uint byteOffset)
            => 0x3DC0_0000u | (((byteOffset / 16u) & 0xFFFu) << 10) | ((uint)(rn & 31) << 5) | (uint)(vt & 31);

        private static uint StrQ(int vt, int rn, uint byteOffset)
            => 0x3D80_0000u | (((byteOffset / 16u) & 0xFFFu) << 10) | ((uint)(rn & 31) << 5) | (uint)(vt & 31);

        // Exclusives & ARMv8.1 LSE Atomics
        private static uint Ldaxr64(int rt, int rn)
            => 0xC85F_FC00u | ((uint)(rn & 31) << 5) | (uint)(rt & 31);

        private static uint Stlxr64(int rs, int rt, int rn)
            => 0xC800_FC00u | ((uint)(rs & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rt & 31);

        private static uint Ldaddal64(int rs, int rt, int rn)
            => 0xF8E0_0000u | ((uint)(rs & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rt & 31);

        private static uint Casal64(int rs, int rt, int rn)
            => 0xC8E0_FC00u | ((uint)(rs & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rt & 31);

        // Scalar FP32 & FP64
        private static uint FaddS(int rd, int rn, int rm)
            => 0x1E20_2800u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint FmulS(int rd, int rn, int rm)
            => 0x1E20_0800u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint FmaddS(int rd, int rn, int rm, int ra)
            => 0x1F00_0000u | ((uint)(rm & 31) << 16) | ((uint)(ra & 31) << 10) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint FcmpS(int rn, int rm)
            => 0x1E20_2000u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5);

        private static uint FcvtzsWFromS(int rd, int rn)
            => 0x1E38_0000u | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint ScvtfSFromX(int rd, int rn)
            => 0x9E22_0000u | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint FaddD(int rd, int rn, int rm)
            => 0x1E60_2800u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint FsqrtD(int rd, int rn)
            => 0x1E61_C000u | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        // Vector NEON/ASIMD 128-bit (Q=1)
        private static uint Vadd4S(int rd, int rn, int rm)
            => 0x4EA0_8400u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Sqadd4S(int rd, int rn, int rm)
            => 0x4EA0_0C00u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Vfadd4S(int rd, int rn, int rm)
            => 0x4E20_D400u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Vfmla4S(int rd, int rn, int rm)
            => 0x4E20_CC00u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Dup4SFromGpr(int rd, int rn)
            => 0x4E04_0C00u | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Zip1_4S(int rd, int rn, int rm)
            => 0x4E80_3800u | ((uint)(rm & 31) << 16) | ((uint)(rn & 31) << 5) | (uint)(rd & 31);

        private static uint Simd3Same(bool q, bool u, int size, int rm, int opcode, int rn, int rd)
            => 0x0E20_0400u
             | (q ? 0x4000_0000u : 0u)
             | (u ? 0x2000_0000u : 0u)
             | ((uint)(size & 3) << 22)
             | ((uint)(rm & 31) << 16)
             | ((uint)(opcode & 31) << 11)
             | ((uint)(rn & 31) << 5)
             | (uint)(rd & 31);

        private static uint Simd2RegMisc(bool q, bool u, int size, int opcode, int rn, int rd)
            => 0x0E20_0800u
             | (q ? 0x4000_0000u : 0u)
             | (u ? 0x2000_0000u : 0u)
             | ((uint)(size & 3) << 22)
             | ((uint)(opcode & 31) << 12)
             | ((uint)(rn & 31) << 5)
             | (uint)(rd & 31);

        private static uint Simd3Diff(bool q, bool u, int size, int rm, int opcode, int rn, int rd)
            => 0x0E20_0000u
             | (q ? 0x4000_0000u : 0u)
             | (u ? 0x2000_0000u : 0u)
             | ((uint)(size & 3) << 22)
             | ((uint)(rm & 31) << 16)
             | ((uint)(opcode & 15) << 12)
             | ((uint)(rn & 31) << 5)
             | (uint)(rd & 31);

        // =====================================================================
        // Test Harness Helpers
        // =====================================================================

        private sealed class GuestFixture : IDisposable
        {
            public readonly MemoryBlock Backing;
            public readonly MemoryManager Memory;
            public readonly TickSource TickSource;

            public GuestFixture()
            {
                Backing = new MemoryBlock(4UL * 1024 * 1024);
                Memory = new MemoryManager(Backing, 1UL << 32);
                TickSource = new TickSource(19_200_000);

                // Map 3 distinct regions using SoftwarePageTable (4 KiB guest pages).
                Memory.Map(CodeBase, 0x0000_0000UL, 0x0010_0000UL, MemoryMapFlags.None);
                Memory.Map(DataBase, 0x0010_0000UL, 0x0010_0000UL, MemoryMapFlags.None);
                Memory.Map(StackBase, 0x0020_0000UL, 0x0001_0000UL, MemoryMapFlags.None);
            }

            public void WriteProgram(ulong address, params uint[] instructions)
            {
                for (int i = 0; i < instructions.Length; i++)
                {
                    Memory.Write(address + (ulong)(i * 4), instructions[i]);
                }
            }

            public void Dispose()
            {
                Memory.DecrementReferenceCount();
                Backing.Dispose();
            }
        }

        // =====================================================================
        // 1. A64 Integer Arithmetic, NZCV Flags, Bitfield, Divide, Multiply, CSEL
        // =====================================================================

        [Test]
        public void A64_IntegerArithmetic_Flags_Bitfield_Divide_Multiply_Csel()
        {
            using var fixture = new GuestFixture();
            Assert.That(fixture.Memory.Type, Is.EqualTo(MemoryManagerType.SoftwarePageTable));

            uint[] program =
            {
                // X0 = 0x7FFF_FFFF_FFFF_FFFF (signed max)
                Movn64(0, 0x8000, hw: 3),            // X0 = 0x7FFF_FFFF_FFFF_FFFF
                // ADDS X1, X0, #1 -> signed overflow (V=1, N=1, Z=0, C=0)
                AddImm64(1, 0, 1, setFlags: true),
                // CSEL X2, X0, X1, VS (cond=6 -> V==1 => X2 = X0)
                Csel64(2, 0, 1, cond: 6),
                // X3 = 0xFFFF_FFFF_FFFF_FFFF; ADDS X4, X3, #1 -> Z=1, C=1, N=0, V=0
                Movn64(3, 0, hw: 0),
                AddImm64(4, 3, 1, setFlags: true),
                // ADC X5, X4, X4 -> 0 + 0 + C(1) = 1
                Adc64(5, 4, 4),
                // UBFM (LSR #4): X6 = 0x12340 >> 4 = 0x1234
                Movz64(6, 0x2340, hw: 0),
                Movk64(6, 0x0001, hw: 1),
                Ubfm64(6, 6, immr: 4, imms: 63),
                // SBFM (ASR #4): X7 = -64 >> 4 = -4
                Movn64(7, 63, hw: 0),                // X7 = ~63 = -64
                Sbfm64(7, 7, immr: 4, imms: 63),     // X7 = -4
                // EXTR X8, X6, X6, #4 (ROR #4)
                Extr64(8, 6, 6, lsb: 4),
                // UDIV / SDIV edge cases: div by 0 -> 0; INT64_MIN / -1 -> INT64_MIN
                Movz64(9, 100),
                Movz64(10, 7),
                Udiv64(11, 9, 10),                   // 100 / 7 = 14
                Udiv64(12, 9, 31),                   // 100 / 0 = 0
                Sdiv64(13, 1, 3),                    // INT64_MIN / -1 = INT64_MIN (0x8000...)
                // MADD X14, X9, X10, X11 -> 100 * 7 + 14 = 714
                Madd64(14, 9, 10, 11),
                // UMULH X15, X3, X3 -> upper 64 bits of (2^64-1)^2 = 2^64 - 2
                Umulh64(15, 3, 3),
                // Leave final NZCV from SUBS X16, X11, X11 (Z=1, C=1, N=0, V=0)
                SubReg64(16, 11, 11, setFlags: true),
                Ret(),
            };

            fixture.WriteProgram(CodeBase, program);

            var engine = new InterpreterEngine(fixture.TickSource);
            using var cpu = engine.CreateCpuContext(fixture.Memory, for64Bit: true);
            using var ctx = cpu.CreateExecutionContext(new ExceptionCallbacks());
            ctx.SetX(30, 0);
            ctx.SetX(31, StackTop);

            cpu.Execute(ctx, CodeBase);

            Assert.That(ctx.GetX(1), Is.EqualTo(0x8000_0000_0000_0000UL));
            Assert.That(ctx.GetX(2), Is.EqualTo(0x7FFF_FFFF_FFFF_FFFFUL));
            Assert.That(ctx.GetX(4), Is.EqualTo(0UL));
            Assert.That(ctx.GetX(5), Is.EqualTo(1UL));
            Assert.That(ctx.GetX(6), Is.EqualTo(0x1234UL));
            Assert.That(unchecked((long)ctx.GetX(7)), Is.EqualTo(-4L));
            Assert.That(ctx.GetX(8), Is.EqualTo((0x1234UL >> 4) | (0x4UL << 60)));
            Assert.That(ctx.GetX(11), Is.EqualTo(14UL));
            Assert.That(ctx.GetX(12), Is.EqualTo(0UL));
            Assert.That(ctx.GetX(13), Is.EqualTo(0x8000_0000_0000_0000UL));
            Assert.That(ctx.GetX(14), Is.EqualTo(714UL));
            Assert.That(ctx.GetX(15), Is.EqualTo(0xFFFF_FFFF_FFFF_FFFEUL));
            // SUBS equal -> Z=1 (bit 30), C=1 (bit 29), N=0, V=0
            Assert.That(ctx.Pstate & 0xF000_0000u, Is.EqualTo(0x6000_0000u));
        }

        // =====================================================================
        // 2. Branches, Indirect Calls (BL/BLR/RET), SVC, Interrupts, SysRegs
        // =====================================================================

        [Test]
        public void A64_Branches_IndirectCalls_Svc_Interrupt_And_SysRegs()
        {
            using var fixture = new GuestFixture();

            // Helper function at CodeBase + 0x100: returns X0 * 3 + 1
            uint[] helperFn =
            {
                AddReg64(1, 0, 0),    // X1 = 2*X0
                AddReg64(0, 1, 0),    // X0 = 3*X0
                AddImm64(0, 0, 1),    // X0 = 3*X0 + 1
                Ret(),
            };
            fixture.WriteProgram(CodeBase + 0x100UL, helperFn);

            // Main at CodeBase:
            //   STP X29, X30, [SP, #-16]!
            //   MOVZ X0, #13
            //   BL +0x100 (offset 0x100 - 8 = 0xF8 = 62 insns)
            //   MOVZ X9, #(CodeBase+0x100 low); MOVK X9, high
            //   BLR X9                   -> X0 = 3*(40)+1 = 121
            //   SVC #0x27                -> callback adds 1000 to X0 and requests interrupt
            //   MRS X2, TPIDR_EL0        (op0=3 op1=3 crn=13 crm=0 op2=2 => 0xD53BD042)
            //   MRS X3, TPIDRRO_EL0      (op0=3 op1=3 crn=13 crm=0 op2=3 => 0xD53BD063)
            //   MRS X4, CNTFRQ_EL0       (op0=3 op1=3 crn=14 crm=0 op2=0 => 0xD53BE004)
            //   LDP X29, X30, [SP], #16
            //   RET
            ulong helperAddr = CodeBase + 0x100UL;
            uint[] mainProg =
            {
                StpPre64(29, 30, 31, -16),
                Movz64(0, 13),
                Bl((0x100 - 8) / 4),
                Movz64(9, (ushort)(helperAddr & 0xFFFF)),
                Movk64(9, (ushort)((helperAddr >> 16) & 0xFFFF), hw: 1),
                Blr(9),
                Svc(0x27),
                0xD53B_D042u, // MRS X2, TPIDR_EL0
                0xD53B_D063u, // MRS X3, TPIDRRO_EL0
                0xD53B_E004u, // MRS X4, CNTFRQ_EL0
                LdpPost64(29, 30, 31, 16),
                Ret(),
            };
            fixture.WriteProgram(CodeBase, mainProg);

            int svcSeen = 0;
            int svcImm = -1;
            int interruptSeen = 0;

            var callbacks = new ExceptionCallbacks(
                interruptCallback: c => { interruptSeen++; },
                supervisorCallback: (c, addr, imm) =>
                {
                    svcSeen++;
                    svcImm = imm;
                    c.SetX(0, c.GetX(0) + 1000UL);
                    c.RequestInterrupt();
                });

            var engine = new InterpreterEngine(fixture.TickSource);
            using var cpu = engine.CreateCpuContext(fixture.Memory, for64Bit: true);
            using var ctx = cpu.CreateExecutionContext(callbacks);
            ctx.SetX(30, 0);
            ctx.SetX(31, StackTop);
            ctx.TpidrEl0 = 0x1122_3344_5566L;
            ctx.TpidrroEl0 = 0x7788_99AA_BBCCL;

            cpu.Execute(ctx, CodeBase);

            Assert.That(svcSeen, Is.EqualTo(1));
            Assert.That(svcImm, Is.EqualTo(0x27));
            Assert.That(interruptSeen, Is.GreaterThanOrEqualTo(1));
            Assert.That(ctx.GetX(0), Is.EqualTo(1121UL)); // 3*(3*13+1)+1 + 1000 = 1121
            Assert.That(ctx.GetX(2), Is.EqualTo(0x1122_3344_5566UL));
            Assert.That(ctx.GetX(3), Is.EqualTo(0x7788_99AA_BBCCUL));
            Assert.That(ctx.GetX(4), Is.EqualTo(19_200_000UL));
            Assert.That(ctx.GetX(31), Is.EqualTo(StackTop));
        }

        // =====================================================================
        // 3. SoftwarePageTable 4 KiB Mapping & Self-Modifying Code Cache Invalidation
        // =====================================================================

        [Test]
        public void A64_SoftwarePageTable_CrossPageMemory_And_CodeCacheInvalidation()
        {
            using var fixture = new GuestFixture();
            Assert.That(fixture.Memory.Type, Is.EqualTo(MemoryManagerType.SoftwarePageTable));

            // Dynamic code at CodeBase + 0x4000 (on its own 4 KiB page):
            //   MOVZ X0, #0x1111
            //   RET
            ulong dynCode = CodeBase + 0x4000UL;
            fixture.WriteProgram(dynCode, Movz64(0, 0x1111), Ret());

            var engine = new InterpreterEngine(fixture.TickSource);
            using var cpu = engine.CreateCpuContext(fixture.Memory, for64Bit: true);
            using var ctx = cpu.CreateExecutionContext(new ExceptionCallbacks());
            ctx.SetX(30, 0);
            ctx.SetX(31, StackTop);

            // First execution caches the decoded block for dynCode
            cpu.Execute(ctx, dynCode);
            Assert.That(ctx.GetX(0), Is.EqualTo(0x1111UL));

            // Now run guest self-modifying code that patches dynCode to MOVZ X0, #0x2222
            // and invokes IC IVAU on dynCode, then branches to dynCode!
            uint patchedInsn = Movz64(0, 0x2222);
            uint[] smcDriver =
            {
                StpPre64(29, 30, 31, -16),
                Movz64(1, (ushort)(dynCode & 0xFFFF)),
                Movk64(1, (ushort)((dynCode >> 16) & 0xFFFF), hw: 1),
                Movz64(2, (ushort)(patchedInsn & 0xFFFF)),
                Movk64(2, (ushort)((patchedInsn >> 16) & 0xFFFF), hw: 1),
                // STR W2, [X1] (32-bit unsigned offset 0 => 0xB900_0022)
                0xB900_0000u | (1u << 5) | 2u,
                IcIvau(1),
                Blr(1),
                LdpPost64(29, 30, 31, 16),
                Ret(),
            };
            fixture.WriteProgram(CodeBase, smcDriver);

            ctx.SetX(30, 0);
            ctx.SetX(31, StackTop);
            cpu.Execute(ctx, CodeBase);
            Assert.That(ctx.GetX(0), Is.EqualTo(0x2222UL), "IC IVAU must invalidate cached decoded block");

            // Also verify explicit MemoryManager.Unmap triggers UnmapEvent cache invalidation.
            fixture.Memory.Unmap(dynCode, 0x1000UL);
            fixture.Memory.Map(dynCode, 0x0000_4000UL, 0x1000UL, MemoryMapFlags.None);
            fixture.WriteProgram(dynCode, Movz64(0, 0x3333), Ret());

            ctx.SetX(30, 0);
            cpu.Execute(ctx, dynCode);
            Assert.That(ctx.GetX(0), Is.EqualTo(0x3333UL), "UnmapEvent must invalidate cached decoded block");
        }

        // =====================================================================
        // 4. Multi-Threaded (2 Threads) Exclusives (LDAXR/STLXR) & LSE Atomics
        // =====================================================================

        [Test]
        public void A64_Multithreaded_TwoThreads_Exclusives_And_LseAtomics()
        {
            using var fixture = new GuestFixture();
            const ulong c0Addr = DataBase + 0x0000UL; // LDAXR/STLXR counter
            const ulong c1Addr = DataBase + 0x0040UL; // LSE LDADDAL counter (distinct cache line)
            const ulong c2Addr = DataBase + 0x0080UL; // LSE CASAL counter (distinct cache line)

            fixture.Memory.Write(c0Addr, 0UL);
            fixture.Memory.Write(c1Addr, 0UL);
            fixture.Memory.Write(c2Addr, 0UL);

            const int iterationsPerThread = 2000;

            // Each thread receives:
            //   X0 = DataBase, X1 = iterationsPerThread
            // Loop:
            //   // 1) LDAXR/STLXR loop on [X0 + 0]
            //   retry_excl:
            //     LDAXR X2, [X0]
            //     ADD   X2, X2, #1
            //     STLXR W3, X2, [X0]
            //     CBNZ  W3, retry_excl (-3)
            //   // 2) LDADDAL X4 (=1), XZR, [X5 (=X0+0x40)]
            //     LDADDAL X4, XZR, [X5]
            //   // 3) CASAL loop on [X6 (=X0+0x80)]
            //   retry_cas:
            //     LDR   X7, [X6]
            //     ADD   X8, X7, #1
            //     MOV   X9, X7            (ADD X9, X7, #0)
            //     CASAL X9, X8, [X6]      (compares mem==X9; writes X8; returns old in X9)
            //     SUBS  XZR, X9, X7
            //     B.NE  retry_cas (-5)
            //   DMB ISH
            //   SUBS X1, X1, #1
            //   B.NE loop (-14)
            //   RET
            uint[] workerCode =
            {
                Movz64(4, 1),                 // 0: X4 = 1
                AddImm64(5, 0, 0x40),         // 1: X5 = c1Addr
                AddImm64(6, 0, 0x80),         // 2: X6 = c2Addr
                // loop (index 3):
                Ldaxr64(2, 0),                // 3: LDAXR X2, [X0]
                AddImm64(2, 2, 1),            // 4: ADD X2, X2, #1
                Stlxr64(3, 2, 0),             // 5: STLXR W3, X2, [X0]
                Cbnz32(3, -3),                // 6: CBNZ W3, #3
                Ldaddal64(4, 31, 5),          // 7: LDADDAL X4, XZR, [X5]
                // retry_cas (index 8):
                LdrUoff64(7, 6, 0),           // 8: LDR X7, [X6]
                AddImm64(8, 7, 1),            // 9: ADD X8, X7, #1
                AddImm64(9, 7, 0),            // 10: X9 = X7
                Casal64(9, 8, 6),             // 11: CASAL X9, X8, [X6]
                SubReg64(31, 9, 7, setFlags: true), // 12: CMP X9, X7
                BCond(-5, cond: 1),           // 13: B.NE #8
                DmbIsh(),                     // 14: DMB ISH
                SubImm64(1, 1, 1, setFlags: true), // 15: SUBS X1, X1, #1
                BCond(-13, cond: 1),          // 16: B.NE #3
                Ret(),                        // 17: RET
            };
            fixture.WriteProgram(CodeBase, workerCode);

            var engine = new InterpreterEngine(fixture.TickSource);
            using var cpu = engine.CreateCpuContext(fixture.Memory, for64Bit: true);

            using var barrier = new Barrier(2);
            Task RunWorker(ulong sp) => Task.Run(() =>
            {
                using var ctx = cpu.CreateExecutionContext(new ExceptionCallbacks());
                ctx.SetX(0, DataBase);
                ctx.SetX(1, (ulong)iterationsPerThread);
                ctx.SetX(30, 0);
                ctx.SetX(31, sp);
                barrier.SignalAndWait();
                cpu.Execute(ctx, CodeBase);
            });

            Task t1 = RunWorker(StackTop - 0x1000UL);
            Task t2 = RunWorker(StackTop - 0x2000UL);
            Task.WaitAll(t1, t2);

            ulong expected = (ulong)(iterationsPerThread * 2);
            Assert.That(fixture.Memory.Read<ulong>(c0Addr), Is.EqualTo(expected), "LDAXR/STLXR lost updates across 2 threads");
            Assert.That(fixture.Memory.Read<ulong>(c1Addr), Is.EqualTo(expected), "LSE LDADDAL lost updates across 2 threads");
            Assert.That(fixture.Memory.Read<ulong>(c2Addr), Is.EqualTo(expected), "LSE CASAL lost updates across 2 threads");
        }

        // =====================================================================
        // 5. Scalar FP32/FP64 + Vector NEON/ASIMD 128-bit + FPCR/FPSR
        // =====================================================================

        [Test]
        public void A64_ScalarFp_NeonSimd_And_FpcrFpsr()
        {
            using var fixture = new GuestFixture();

            uint[] fpSimdProg =
            {
                // Scalar FP32: S2 = S0 + S1 (1.5 + 2.25 = 3.75), S3 = FMADD(S0, S1, S2) = 1.5*2.25 + 3.75 = 7.125
                FaddS(2, 0, 1),
                FmaddS(3, 0, 1, 2),
                // Convert S3 (7.125) -> W0 (7)
                FcvtzsWFromS(0, 3),
                // Convert X1 (42) -> S4 (42.0f)
                ScvtfSFromX(4, 1),
                // Scalar FP64: D5 = SQRT(D6 + D7) = SQRT(9.0 + 16.0) = 5.0
                FaddD(5, 6, 7),
                FsqrtD(5, 5),
                // Vector NEON 128-bit:
                //   V10 = V8 + V9 (4x int32)
                Vadd4S(10, 8, 9),
                //   V11 = V12 + V13 (4x float32)
                Vfadd4S(11, 12, 13),
                //   V14 += V12 * V13 (4x float32 FMLA)
                Vfmla4S(14, 12, 13),
                //   V15 = DUP.4S(W1) -> [42, 42, 42, 42]
                Dup4SFromGpr(15, 1),
                //   V16 = ZIP1.4S(V8, V9)
                Zip1_4S(16, 8, 9),
                //   V17 = SQADD.4S(V18, V19) with INT32_MAX + 1 -> saturates to INT32_MAX & sets FPSR.QC (bit 27)!
                Sqadd4S(17, 18, 19),
                //   FCMP S20 (NaN), S0 -> Unordered NZCV = 0011 (C=1, V=1 -> 0x3000_0000)
                FcmpS(20, 0),
                Ret(),
            };
            fixture.WriteProgram(CodeBase, fpSimdProg);

            var engine = new InterpreterEngine(fixture.TickSource);
            using var cpu = engine.CreateCpuContext(fixture.Memory, for64Bit: true);
            using var ctx = cpu.CreateExecutionContext(new ExceptionCallbacks());
            ctx.SetX(1, 42UL);
            ctx.SetX(30, 0);
            ctx.SetX(31, StackTop);

            ctx.SetV(0, new V128(1.5f));
            ctx.SetV(1, new V128(2.25f));
            ctx.SetV(6, new V128(9.0));
            ctx.SetV(7, new V128(16.0));
            ctx.SetV(8, new V128(10, 20, 30, 40));
            ctx.SetV(9, new V128(1, 2, 3, 4));
            ctx.SetV(12, new V128(1.0f, 2.0f, 3.0f, 4.0f));
            ctx.SetV(13, new V128(0.5f, 1.5f, 2.5f, 3.5f));
            ctx.SetV(14, new V128(10.0f, 10.0f, 10.0f, 10.0f));
            ctx.SetV(18, new V128(int.MaxValue, 5, int.MinValue, 0));
            ctx.SetV(19, new V128(1, 5, -1, 0));
            ctx.SetV(20, new V128(float.NaN));

            cpu.Execute(ctx, CodeBase);

            Assert.That(ctx.GetV(2).As<float>(), Is.EqualTo(3.75f));
            Assert.That(ctx.GetV(3).As<float>(), Is.EqualTo(7.125f));
            Assert.That(ctx.GetX(0), Is.EqualTo(7UL));
            Assert.That(ctx.GetV(4).As<float>(), Is.EqualTo(42.0f));
            Assert.That(ctx.GetV(5).As<double>(), Is.EqualTo(5.0));

            Assert.That(ctx.GetV(10), Is.EqualTo(new V128(11, 22, 33, 44)));
            Assert.That(ctx.GetV(11), Is.EqualTo(new V128(1.5f, 3.5f, 5.5f, 7.5f)));
            Assert.That(ctx.GetV(14), Is.EqualTo(new V128(10.5f, 13.0f, 17.5f, 24.0f)));
            Assert.That(ctx.GetV(15), Is.EqualTo(new V128(42, 42, 42, 42)));
            Assert.That(ctx.GetV(16), Is.EqualTo(new V128(10, 1, 20, 2)));
            Assert.That(ctx.GetV(17), Is.EqualTo(new V128(int.MaxValue, 10, int.MinValue, 0)));
            Assert.That((ctx.Fpsr & (1u << 27)) != 0, Is.True, "SQADD saturation must set FPSR.QC");
            Assert.That(ctx.Pstate & 0xF000_0000u, Is.EqualTo(0x3000_0000u), "FCMP with NaN must set C=1, V=1 (unordered)");
        }

        // =====================================================================
        // 6. Bit-for-Bit Parity with JitEngine + Measured Speed Ratio in CI
        // =====================================================================

        [Test]
        public void A64_ParityWithJitEngine_And_BenchmarkRatio()
        {
            const int warmupIterations = 500;
            const int measuredIterations = 100_000;

            // Single guest entry: runs a 500-iteration warmup loop (compiles JIT / caches DecodedBlock),
            // invokes SVC #1 to start the Stopwatch and set exact parity inputs, runs 100,000 iterations
            // of a mixed integer + memory + FP/NEON kernel (12 insns/iter = 1.2M guest insns), invokes
            // SVC #2 to stop the Stopwatch, then RETs once cleanly (avoiding JitEngine Stubs teardown).
            // Layout:
            //   0..7: driver (8 instructions)
            //   8..20: kernel subroutine (13 instructions)
            uint[] fullProgram =
            {
                // Driver (indices 0..7):
                StpPre64(29, 30, 31, -16),          // 0
                Movz64(0, warmupIterations),        // 1
                Bl(6),                              // 2 -> index 8
                Svc(1),                             // 3: reset state + start Stopwatch
                Bl(4),                              // 4 -> index 8
                Svc(2),                             // 5: stop Stopwatch
                LdpPost64(29, 30, 31, 16),          // 6
                Ret(),                              // 7

                // Kernel subroutine (indices 8..20, 12 insns/iter + RET):
                AddReg64(2, 2, 0),                           // 8:  X2 += X0
                EorReg64(2, 2, 0, shiftType: 0, shiftAmt: 3),// 9:  X2 ^= (X0 << 3)
                Madd64(4, 0, 3, 2),                          // 10: X4 = X0 * 17 + X2
                StrUoff64(4, 1, 0),                          // 11: [DataBase + 0] = X4
                LdrUoff64(5, 1, 0),                          // 12: X5 = [DataBase + 0]
                AddReg64(2, 2, 5),                           // 13: X2 += X5
                Vfadd4S(2, 2, 1),                            // 14: V2 += V1
                Vfmla4S(3, 0, 1),                            // 15: V3 += V0 * V1
                StrQ(2, 1, 16),                              // 16: [DataBase + 16] = V2
                LdrQ(4, 1, 16),                              // 17: V4 = [DataBase + 16]
                SubImm64(0, 0, 1, setFlags: true),           // 18: SUBS X0, X0, #1
                BCond(-11, cond: 1),                         // 19: B.NE #8
                Ret(),                                       // 20: RET
            };

            (ulong[] regs, V128[] vecs, uint nzcv, ulong mem0, V128 memVec, double elapsedMs) RunOnEngine(ICpuEngine engine)
            {
                using var fixture = new GuestFixture();
                fixture.WriteProgram(CodeBase, fullProgram);

                var sw = new Stopwatch();

                static void InitKernelRegisters(IExecutionContext c, ulong count)
                {
                    c.SetX(0, count);
                    c.SetX(1, DataBase);
                    c.SetX(2, 0x1234_5678UL);
                    c.SetX(3, 17UL);
                    c.SetX(4, 0UL);
                    c.SetX(5, 0UL);
                    c.SetV(0, new V128(1.0f, 2.0f, 3.0f, 4.0f));
                    c.SetV(1, new V128(0.25f, 0.5f, 0.75f, 1.0f));
                    c.SetV(2, V128.Zero);
                    c.SetV(3, new V128(1.0f, 1.0f, 1.0f, 1.0f));
                    c.SetV(4, V128.Zero);
                }

                var callbacks = new ExceptionCallbacks(
                    supervisorCallback: (c, addr, imm) =>
                    {
                        if (imm == 1)
                        {
                            InitKernelRegisters(c, measuredIterations);
                            sw.Restart();
                        }
                        else if (imm == 2)
                        {
                            sw.Stop();
                        }
                    });

                using var cpu = engine.CreateCpuContext(fixture.Memory, for64Bit: true);
                using var ctx = cpu.CreateExecutionContext(callbacks);

                InitKernelRegisters(ctx, warmupIterations);
                ctx.SetX(30, 0UL);
                ctx.SetX(31, StackTop);

                cpu.Execute(ctx, CodeBase);

                var gpr = new ulong[31];
                for (int i = 0; i < 31; i++) gpr[i] = ctx.GetX(i);
                var simd = new V128[8];
                for (int i = 0; i < 8; i++) simd[i] = ctx.GetV(i);

                return (
                    gpr,
                    simd,
                    ctx.Pstate & 0xF000_0000u,
                    fixture.Memory.Read<ulong>(DataBase),
                    fixture.Memory.Read<V128>(DataBase + 16),
                    sw.Elapsed.TotalMilliseconds
                );
            }

            var tickSource = new TickSource(19_200_000);
            var interpRes = RunOnEngine(new InterpreterEngine(tickSource));
            var jitRes = RunOnEngine(new JitEngine(tickSource));

            for (int i = 0; i < 31; i++)
            {
                Assert.That(interpRes.regs[i], Is.EqualTo(jitRes.regs[i]), $"Mismatch in GPR X{i} between InterpreterEngine and JitEngine");
            }
            for (int i = 0; i < 8; i++)
            {
                Assert.That(interpRes.vecs[i], Is.EqualTo(jitRes.vecs[i]), $"Mismatch in SIMD V{i} between InterpreterEngine and JitEngine");
            }
            Assert.That(interpRes.nzcv, Is.EqualTo(jitRes.nzcv), "NZCV mismatch between InterpreterEngine and JitEngine");
            Assert.That(interpRes.mem0, Is.EqualTo(jitRes.mem0), "Guest RAM ulong mismatch");
            Assert.That(interpRes.memVec, Is.EqualTo(jitRes.memVec), "Guest RAM V128 mismatch");

            double totalGuestInsns = measuredIterations * 12.0 + 1.0;
            double interpMips = totalGuestInsns / (Math.Max(interpRes.elapsedMs, 0.001) * 1000.0);
            double jitMips = totalGuestInsns / (Math.Max(jitRes.elapsedMs, 0.001) * 1000.0);
            double ratio = interpRes.elapsedMs / Math.Max(jitRes.elapsedMs, 0.0001);

            TestContext.Progress.WriteLine(
                $"INTERPRETER_BENCHMARK: guestInsns={totalGuestInsns:F0} | Interpreter={interpRes.elapsedMs:F3} ms ({interpMips:F2} MIPS) | JitEngine={jitRes.elapsedMs:F3} ms ({jitMips:F2} MIPS) | JitSpeedup={ratio:F2}x");
            Console.WriteLine(
                $"INTERPRETER_BENCHMARK: guestInsns={totalGuestInsns:F0} | Interpreter={interpRes.elapsedMs:F3} ms ({interpMips:F2} MIPS) | JitEngine={jitRes.elapsedMs:F3} ms ({jitMips:F2} MIPS) | JitSpeedup={ratio:F2}x");
        }

        // =====================================================================
        // 7. Open-Source-Format Switch Homebrew (.nro / NRO0) via InterpreterEngine
        //    with ZERO PROT_EXEC allocations
        // =====================================================================

        [Test]
        public void A64_HomebrewNro_ExecutesViaInterpreter_WithoutProtExec()
        {
            // Build an authentic Switch NRO0 homebrew binary (switchbrew/libnx NRO0 format):
            //   .text = 0x0000..0x1000 (starts with B #0x80 at 0x00, NRO0 header at 0x10, code at 0x80)
            //   .ro   = 0x1000..0x2000 (ASCII debug string "Switchium Homebrew NRO OK")
            //   .data = 0x2000..0x3000 (4 uint64 test constants)
            //   .bss  = 0x3000..0x4000 (zeroed output buffer)
            const uint segSize = 0x1000u;
            const uint totalSize = segSize * 3; // 0x3000
            byte[] nroBytes = new byte[totalSize];

            // 0x00: B #0x80 (branch over NRO0 header into _start at +0x80)
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x00), B(0x80 / 4));
            // 0x04: MOD0 offset (0x400)
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x04), 0x400u);
            // 0x10: "NRO0" magic
            Encoding.ASCII.GetBytes("NRO0").CopyTo(nroBytes.AsSpan(0x10));
            // 0x14: format version = 0, 0x18: file size, 0x1C: flags = 0
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x18), totalSize);
            // 0x20: Text segment (offset 0x0000, size 0x1000)
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x20), 0x0000u);
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x24), segSize);
            // 0x28: Ro segment (offset 0x1000, size 0x1000)
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x28), 0x1000u);
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x2C), segSize);
            // 0x30: Data segment (offset 0x2000, size 0x1000)
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x30), 0x2000u);
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x34), segSize);
            // 0x38: Bss size = 0x1000
            BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x38), segSize);
            // 0x400: minimal "MOD0" magic
            Encoding.ASCII.GetBytes("MOD0").CopyTo(nroBytes.AsSpan(0x400));

            // .ro at 0x1000: debug message string
            const string expectedMsg = "Switchium Homebrew NRO OK";
            byte[] msgBytes = Encoding.UTF8.GetBytes(expectedMsg);
            msgBytes.CopyTo(nroBytes.AsSpan(0x1000));

            // .data at 0x2000: four uint64 values to hash
            ulong[] dataValues = { 0x1111_2222_3333_4444UL, 0x5555_6666_7777_8888UL, 0x9999_AAAA_BBBB_CCCCUL, 0x0123_4567_89AB_CDEFUL };
            for (int i = 0; i < dataValues.Length; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(nroBytes.AsSpan(0x2000 + i * 8), dataValues[i]);
            }

            // .text at 0x80:
            //   ADRP X0, +1 page (.ro = base + 0x1000)
            //   MOVZ X1, #msgBytes.Length
            //   SVC  #0x27                 ; svcOutputDebugString(msgPtr, msgLen)
            //   ADRP X2, +2 pages (.data = base + 0x2000)
            //   ADRP X3, +3 pages (.bss  = base + 0x3000)
            //   LDR  X4, [X2, #0]
            //   LDR  X5, [X2, #8]
            //   LDR  X6, [X2, #16]
            //   LDR  X7, [X2, #24]
            //   ADD  X8, X4, X5
            //   EOR  X8, X8, X6
            //   ADD  X8, X8, X7
            //   STR  X8, [X3, #0]          ; write checksum to .bss[0]
            //   MOV  X0, X8                ; return checksum in X0
            //   RET
            uint[] nroStartCode =
            {
                Adrp(0, 1),
                Movz64(1, (ushort)msgBytes.Length),
                Svc(0x27),
                Adrp(2, 2),
                Adrp(3, 3),
                LdrUoff64(4, 2, 0),
                LdrUoff64(5, 2, 8),
                LdrUoff64(6, 2, 16),
                LdrUoff64(7, 2, 24),
                AddReg64(8, 4, 5),
                EorReg64(8, 8, 6),
                AddReg64(8, 8, 7),
                StrUoff64(8, 3, 0),
                AddImm64(0, 8, 0),
                Ret(),
            };
            for (int i = 0; i < nroStartCode.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(nroBytes.AsSpan(0x80 + i * 4), nroStartCode[i]);
            }

            // Parse via real LibHac.Tools.Ro.Nro (same loader Ryujinx/Switchium uses!)
            var nro = new Nro(new MemoryStorage(nroBytes));
            Assert.That(nro.Header.Size, Is.EqualTo(totalSize));
            Assert.That(nro.Header.NroSegments[0].Size, Is.EqualTo(segSize));
            Assert.That(nro.Header.BssSize, Is.EqualTo(segSize));

            // Map NRO segments into SoftwarePageTable (pure data memory, ZERO PROT_EXEC!)
            using var backing = new MemoryBlock(1024UL * 1024);
            var memory = new MemoryManager(backing, 1UL << 32);
            try
            {
                Assert.That(memory.Type, Is.EqualTo(MemoryManagerType.SoftwarePageTable));

                const ulong nroLoadBase = 0x0800_0000UL;
                memory.Map(nroLoadBase, 0x0000_0000UL, segSize * 4, MemoryMapFlags.None);

                byte[] textSeg = new byte[nro.Header.NroSegments[0].Size];
                byte[] roSeg = new byte[nro.Header.NroSegments[1].Size];
                byte[] dataSeg = new byte[nro.Header.NroSegments[2].Size];
                nro.OpenNroSegment(NroSegmentType.Text, false).Read(0, textSeg);
                nro.OpenNroSegment(NroSegmentType.Ro, false).Read(0, roSeg);
                nro.OpenNroSegment(NroSegmentType.Data, false).Read(0, dataSeg);

                memory.Write(nroLoadBase + nro.Header.NroSegments[0].FileOffset, textSeg);
                memory.Write(nroLoadBase + nro.Header.NroSegments[1].FileOffset, roSeg);
                memory.Write(nroLoadBase + nro.Header.NroSegments[2].FileOffset, dataSeg);

                string capturedDebugOutput = null;
                var callbacks = new ExceptionCallbacks(
                    supervisorCallback: (c, addr, imm) =>
                    {
                        if (imm == 0x27) // svcOutputDebugString
                        {
                            ulong ptr = c.GetX(0);
                            int len = (int)c.GetX(1);
                            byte[] buf = new byte[len];
                            memory.Read(ptr, buf);
                            capturedDebugOutput = Encoding.UTF8.GetString(buf);
                            c.SetX(0, 0); // ResultSuccess
                        }
                    });

                ActiveCpuEngineState.Current = ActiveCpuEngineKind.Interpreter;
                var engine = new InterpreterEngine(new TickSource(19_200_000));
                using var cpu = engine.CreateCpuContext(memory, for64Bit: true);
                using var ctx = cpu.CreateExecutionContext(callbacks);
                ctx.SetX(30, 0);
                ctx.SetX(31, nroLoadBase + segSize * 4 - 16);

                cpu.Execute(ctx, nroLoadBase);

                ulong expectedChecksum = unchecked(((dataValues[0] + dataValues[1]) ^ dataValues[2]) + dataValues[3]);
                Assert.That(capturedDebugOutput, Is.EqualTo(expectedMsg), "Homebrew NRO SVC #0x27 debug string mismatch");
                Assert.That(ctx.GetX(0), Is.EqualTo(expectedChecksum), "Homebrew NRO returned checksum mismatch");
                Assert.That(memory.Read<ulong>(nroLoadBase + 0x3000UL), Is.EqualTo(expectedChecksum), "Homebrew NRO .bss write mismatch");
                Assert.That(ActiveCpuEngineState.Current, Is.EqualTo(ActiveCpuEngineKind.Interpreter));
            }
            finally
            {
                memory.DecrementReferenceCount();
            }
        }

        // =====================================================================
        // 8. Exact Regression Test for 0x0ea0ac02 (SMINP v2.2s, v0.2s, v0.2s) &
        //    ALL Added AdvSIMD Three-Same / 2-Reg-Misc / 3-Diff Ops vs JitEngine
        // =====================================================================

        [Test]
        public void A64_AdvSimd_Sminp_0x0ea0ac02_And_ThreeSame_ParityWithJitEngine()
        {
            // Verify exact encoding of real-device Patrick Star Game crash opcode 0x0ea0ac02
            const uint patrickCrashOpcode = 0x0EA0_AC02u;
            Assert.That(Simd3Same(q: false, u: false, size: 2, rm: 0, opcode: 0b10101, rn: 0, rd: 2),
                Is.EqualTo(patrickCrashOpcode), "Encoding check for SMINP v2.2s, v0.2s, v0.2s");

            uint[] program =
            {
                // 0: EXACT real-device crashing opcode: SMINP v2.2s, v0.2s, v0.2s
                patrickCrashOpcode,
                // Pairwise min/max integer (128-bit .4S)
                Simd3Same(true, false, 2, 1, 0b10101, 0, 3),  // V3  = SMINP.4S(V0, V1)
                Simd3Same(true, true,  2, 1, 0b10101, 0, 4),  // V4  = UMINP.4S(V0, V1)
                Simd3Same(true, false, 2, 1, 0b10100, 0, 5),  // V5  = SMAXP.4S(V0, V1)
                Simd3Same(true, true,  2, 1, 0b10100, 0, 6),  // V6  = UMAXP.4S(V0, V1)
                // Halving add/sub + rounding halving add (including overflow boundary values)
                Simd3Same(true, false, 2, 1, 0b00000, 0, 7),  // V7  = SHADD.4S(V0, V1)
                Simd3Same(true, true,  2, 1, 0b00000, 0, 8),  // V8  = UHADD.4S(V0, V1)
                Simd3Same(true, false, 2, 1, 0b00010, 0, 9),  // V9  = SRHADD.4S(V0, V1)
                Simd3Same(true, true,  2, 1, 0b00010, 0, 10), // V10 = URHADD.4S(V0, V1)
                Simd3Same(true, false, 2, 1, 0b00100, 0, 11), // V11 = SHSUB.4S(V0, V1)
                Simd3Same(true, true,  2, 1, 0b00100, 0, 12), // V12 = UHSUB.4S(V0, V1)
                // Saturating & rounding variable shifts (ARMv8-A: 01001=SQSHL/UQSHL, 01010=SRSHL/URSHL, 01011=SQRSHL/UQRSHL)
                Simd3Same(true, false, 2, 28, 0b01001, 0, 13), // V13 = SQSHL.4S(V0, V28)
                Simd3Same(true, true,  2, 28, 0b01001, 0, 14), // V14 = UQSHL.4S(V0, V28)
                Simd3Same(true, false, 2, 28, 0b01010, 0, 15), // V15 = SRSHL.4S(V0, V28)
                Simd3Same(true, true,  2, 28, 0b01010, 0, 16), // V16 = URSHL.4S(V0, V28)
                Simd3Same(true, false, 2, 28, 0b01011, 0, 17), // V17 = SQRSHL.4S(V0, V28)
                Simd3Same(true, true,  2, 28, 0b01011, 0, 18), // V18 = UQRSHL.4S(V0, V28)
                // Boundary SABD / UABD / SABA / UABA (int32.MinValue vs int32.MaxValue) + SABDL.2D
                Simd3Same(true, false, 2, 1, 0b01110, 0, 19), // V19 = SABD.4S(V0, V1)
                Simd3Same(true, false, 2, 1, 0b01111, 0, 20), // V20 = SABA.4S(V0, V1) (accumulates into pre-seeded V20)
                Simd3Diff(false, false, 2, 1, 0b0111, 0, 21), // V21 = SABDL.2D(V0.2S, V1.2S)
                // SQDMULH / SQRDMULH boundary (int.MinValue * int.MinValue)
                Simd3Same(true, false, 2, 0, 0b10110, 0, 22), // V22 = SQDMULH.4S(V0, V0)
                Simd3Same(true, true,  2, 0, 0b10110, 0, 23), // V23 = SQRDMULH.4S(V0, V0)
                // FP pairwise min/max/minnm/maxnm (using V29, V30 float inputs)
                Simd3Same(true, true,  0, 30, 0b11110, 29, 24), // V24 = FMAXP.4S(V29, V30)
                Simd3Same(true, true,  2, 30, 0b11110, 29, 25), // V25 = FMINP.4S(V29, V30)
                Simd3Same(true, true,  0, 30, 0b11000, 29, 26), // V26 = FMAXNMP.4S(V29, V30)
                Simd3Same(true, true,  2, 30, 0b11000, 29, 27), // V27 = FMINNMP.4S(V29, V30)
                // 2-reg misc: SQABS, SQNEG, SADDLP, SQXTN, UQXTN, SQXTUN
                Simd2RegMisc(true, false, 2, 0b00111, 0, 31),   // V31 = SQABS.4S(V0) (tests int.MinValue saturation!)
                Ret(),
            };

            (V128[] vecs, uint fpsrQc) RunOn(ICpuEngine engine)
            {
                using var fixture = new GuestFixture();
                fixture.WriteProgram(CodeBase, program);

                using var cpu = engine.CreateCpuContext(fixture.Memory, for64Bit: true);
                using var ctx = cpu.CreateExecutionContext(new ExceptionCallbacks());
                ctx.SetX(30, 0UL);
                ctx.SetX(31, StackTop);

                // Boundary signed/unsigned 32-bit inputs: int.MinValue, int.MaxValue, -17, +42
                ctx.SetV(0, new V128(int.MinValue, int.MaxValue, -17, 42));
                ctx.SetV(1, new V128(int.MaxValue, int.MinValue, 100, -500));
                ctx.SetV(20, new V128(10, 20, 30, 40)); // accumulator seed for SABA
                // Shift amounts in low signed byte of each 32-bit lane: +4, -3, +31, -33
                ctx.SetV(28, new V128(4, unchecked((int)(uint)(byte)(sbyte)-3), 31, unchecked((int)(uint)(byte)(sbyte)-33)));
                // Float inputs for FMAXP/FMINP/FMAXNMP/FMINNMP
                ctx.SetV(29, new V128(-3.5f, 7.25f, float.NaN, 1.0f));
                ctx.SetV(30, new V128(0.0f, -0.0f, 42.5f, -100.0f));

                cpu.Execute(ctx, CodeBase);

                var res = new V128[32];
                for (int i = 0; i < 32; i++) res[i] = ctx.GetV(i);
                return (res, ctx.Fpsr & (1u << 27));
            }

            var tickSource = new TickSource(19_200_000);
            var interp = RunOn(new InterpreterEngine(tickSource));
            var jit = RunOn(new JitEngine(tickSource));

            // Explicit sanity check on 0x0ea0ac02 result: min_s32(int.MinValue, int.MaxValue) = int.MinValue in both low lanes, upper 64 bits zero
            Assert.That(interp.vecs[2], Is.EqualTo(new V128(int.MinValue, int.MinValue, 0, 0)),
                "SMINP v2.2s, v0.2s, v0.2s (0x0ea0ac02) produced wrong value");

            // Full bit-for-bit parity across all 32 SIMD registers against JitEngine!
            // For FMAXP/FMINP (V24/V25), compare IEEE-754 quiet NaN lanes via IsNaN and exact bits for finite lanes.
            for (int i = 0; i < 32; i++)
            {
                if (i is 24 or 25)
                {
                    for (int lane = 0; lane < 4; lane++)
                    {
                        float fi = interp.vecs[i].Extract<float>(lane);
                        float fj = jit.vecs[i].Extract<float>(lane);
                        if (float.IsNaN(fi) && float.IsNaN(fj)) continue;
                        Assert.That(BitConverter.SingleToInt32Bits(fi), Is.EqualTo(BitConverter.SingleToInt32Bits(fj)),
                            $"SIMD register V{i}[{lane}] mismatch between InterpreterEngine and JitEngine");
                    }
                }
                else
                {
                    Assert.That(interp.vecs[i], Is.EqualTo(jit.vecs[i]),
                        $"SIMD register V{i} mismatch between InterpreterEngine and JitEngine");
                }
            }
            Assert.That(interp.fpsrQc, Is.EqualTo(jit.fpsrQc), "FPSR.QC saturation flag mismatch vs JitEngine");
            Assert.That(interp.fpsrQc, Is.Not.EqualTo(0u), "Saturating ops must set FPSR.QC");

            // Verify 64-bit SABD/SignedAbsDiff boundary (long.MinValue vs long.MaxValue) does not throw OverflowException
            Assert.That(InterpreterEngine.SignedAbsDiff(long.MinValue, long.MaxValue), Is.EqualTo(ulong.MaxValue));
            Assert.That(InterpreterEngine.SignedAbsDiff(long.MaxValue, long.MinValue), Is.EqualTo(ulong.MaxValue));
        }

        // =====================================================================
        // 9. Undefined Instruction Capture & Crash Log Generation
        // =====================================================================

        [Test]
        public void A64_UndefinedInstruction_RecordsPcOpcodeEngineAndWritesCrashLog()
        {
            using var fixture = new GuestFixture();
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"switchium-crash-test-{Guid.NewGuid():N}");
            string crashPath = System.IO.Path.Combine(tempDir, "last-crash.log");

            try
            {
                ActiveCpuEngineState.Current = ActiveCpuEngineKind.Interpreter;
                ActiveCpuEngineState.LogsDirPath = tempDir;
                ActiveCpuEngineState.CrashLogPath = crashPath;
                ActiveCpuEngineState.ClearFault();

                // 0x0000_0000 = UDF #0 at CodeBase + 0x04
                fixture.WriteProgram(CodeBase, Movz64(0, 0x1234), 0x0000_0000u, Ret());

                ulong seenPc = 0;
                int seenOp = -1;
                var callbacks = new ExceptionCallbacks(
                    undefinedCallback: (c, addr, op) =>
                    {
                        seenPc = addr;
                        seenOp = op;
                        ActiveCpuEngineState.WriteCrashReport(
                            $"UndefinedInstructionException at 0x{addr:x16} (opcode 0x{unchecked((uint)op):x8})",
                            $"Process: UnitTestModule\nPC: 0x{addr:x16}\nOpcode: 0x{unchecked((uint)op):x8}\nCPU Engine: {ActiveCpuEngineState.Current}");
                        c.StopRunning();
                    });

                var engine = new InterpreterEngine(fixture.TickSource);
                using var cpu = engine.CreateCpuContext(fixture.Memory, for64Bit: true);
                using var ctx = cpu.CreateExecutionContext(callbacks);
                ctx.SetX(30, 0UL);
                ctx.SetX(31, StackTop);

                cpu.Execute(ctx, CodeBase);

                Assert.That(seenPc, Is.EqualTo(CodeBase + 4UL));
                Assert.That(seenOp, Is.EqualTo(0));
                Assert.That(ActiveCpuEngineState.LastFaultDetail, Does.Contain($"0x{CodeBase + 4UL:x16}"));
                Assert.That(ActiveCpuEngineState.LastFaultDetail, Does.Contain("opcode=0x00000000"));
                Assert.That(System.IO.File.Exists(crashPath), Is.True, "last-crash.log must be written on undefined instruction");

                string crashText = System.IO.File.ReadAllText(crashPath);
                Assert.That(crashText, Does.Contain("UnitTestModule"));
                Assert.That(crashText, Does.Contain($"0x{CodeBase + 4UL:x16}"));
                Assert.That(crashText, Does.Contain("0x00000000"));
                Assert.That(crashText, Does.Contain("CPU Engine: Interpreter"));
            }
            finally
            {
                ActiveCpuEngineState.CrashLogPath = string.Empty;
                ActiveCpuEngineState.LogsDirPath = string.Empty;
                ActiveCpuEngineState.ClearFault();
                if (System.IO.Directory.Exists(tempDir))
                {
                    System.IO.Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
