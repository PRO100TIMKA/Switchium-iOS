# Switchium-iOS JIT-less Mode (`InterpreterEngine`)

## Interpreter-only iOS build

The `fix/jitless-sminp` build always runs games with the AArch64 interpreter,
software page tables and PTC disabled. The app skips executable-memory probes
and JIT initialization even if another build saved a different CPU preference.
The general mode descriptions below refer to the normal multi-backend build.

The interpreter implements integer NEON `SMINP`, `SMAXP`, `UMINP` and `UMAXP`
for 8-, 16- and 32-bit lanes. The regression test executes `0x0EA0AC02`
followed by an ADD and checks both results. A four-way decoded block cache
evicts one block at a time and discards decodes that race with invalidation.
These changes do not guarantee any specific in-game frame rate.

## Architecture Decision

Switchium-iOS supports two honestly separated CPU execution modes on iOS (AGPL-3.0, `.NET 8 NativeAOT ios-arm64`):

| Mode | CPU Engine | Memory Manager | Signing Requirement | Target Use Cases |
|---|---|---|---|---|
| **JIT (Full Speed)** | `LightningJitEngine` / `JitEngine` | `HostMappedUnsafe` / `HostMapped` | Personal **Development** cert (`get-task-allow`) + LocalDevVPN + StikDebug (or `dynamic-codesigning`) | Heavy 3D titles (*Zelda BotW / TotK* targeting 30 FPS or up to 60 FPS with user FPS mod) |
| **JIT-less (Interpreter)** | **`InterpreterEngine`** (`src/Ryujinx.Cpu/Interpreter/`) | **`SoftwarePageTable`** (4 KiB guest pages, independent of iOS 16 KiB host pages) | Any signing profile including **Distribution certs via Feather** (no `get-task-allow`, no StikDebug) | Homebrew (`.nro`), 2D / indie titles, visual novels, turn-based & lightweight games |

### Why Option A (Pure C# `InterpreterEngine : ICpuEngine`) Was Chosen

1. **Zero `PROT_EXEC` / `MAP_JIT` / `BreakpointJIT`:** Pure managed/unsafe C# running inside the NativeAOT `Ryujinx.Headless.SDL2.dylib` binary. It never allocates executable memory (`mmap(..., PROT_EXEC)`, `mprotect(..., PROT_EXEC)`, `MAP_JIT`), never triggers `brk #0x69` TXM traps, never installs `NativeSignalHandler` JIT code blocks, and never invokes `ARMeilleure.Translation` dynamic emit.
2. **AGPL-3.0 & NativeAOT Native Compatibility:** Compiles directly with `Ryujinx.Cpu` (`net8.0` + `ios-arm64` NativeAOT) with zero third-party native build artifacts, zero external license conflicts, and direct integration with `IMemoryManager` (`SoftwarePageTable`), `ITickSource`, `ExceptionCallbacks`, `MelioraGovernor`, and Metal/MoltenVK.
3. **Data-Only Decoded Block Cache:** Guest instructions are pre-decoded into compact blittable structs (`DecodedBlock` / `DecodedInstruction`) stored strictly in ordinary read/write heap data with a bounded Jetsam-safe entry cap (`16,384` blocks) and automatic range invalidation on `InvalidateCacheRegion`, `IMemoryManager.UnmapEvent`, and guest `IC IVAU` / `DC CVAU`.

## Honest Performance Expectations

- **JIT-less (`InterpreterEngine`) is real ARM64 software interpretation:** every guest instruction is decoded and executed in software data paths. On iPhone 17 Pro Max (A19 Pro), it executes homebrew, menus, 2D/indie, and light titles cleanly without `get-task-allow` or StikDebug, **but heavy 3D open-world games like *The Legend of Zelda (BotW / TotK)* cannot sustain 30–60 FPS in a pure interpreter**.
- For heavy 3D games at 30–60 FPS, sign with a Development certificate (`get-task-allow`, e.g., free Apple ID via SideStore / AltStore / PlumeImpactor + LocalDevVPN + StikDebug) and run in **Auto** or **JIT (StikDebug)** mode.

## Mode Selection (`CpuExecutionMode`)

Configured via Settings → System → **CPU Execution Mode** (and CLI `--cpu-mode Auto|Jit|Interpreter`):

- **`Auto` (default):**
  - If `get-task-allow` (or `dynamic-codesigning` / macOS) is present **and** JIT is active → launches `LightningJitEngine` / `JitEngine`.
  - If `get-task-allow` is absent (e.g., Feather Distribution certificate) or JIT is unavailable → automatically launches **`InterpreterEngine` + `SoftwarePageTable`** without crashing and without blocking on `JITPopover`.
- **`JIT (StikDebug)`:** Explicitly requires StikDebug / `get-task-allow` JIT (for heavy 3D workloads).
- **`JIT-less (Interpreter)`:** Forces `InterpreterEngine` + `SoftwarePageTable` even if JIT is available (useful for testing or offline play without LocalDevVPN/StikDebug).

## AArch64 (A64) Instruction Coverage

- **Integer & Control Flow:** `ADR`/`ADRP`, `ADD`/`ADDS`/`SUB`/`SUBS` (imm, shifted reg, extended reg), `ADC`/`ADCS`/`SBC`/`SBCS`, `AND`/`BIC`/`ORR`/`ORN`/`EOR`/`EON`/`ANDS`/`BICS` (imm bitmask + shifted reg), `MOVN`/`MOVZ`/`MOVK`, `SBFM`/`BFM`/`UBFM`/`EXTR`, `B`/`BL`/`B.cond`/`CBZ`/`CBNZ`/`TBZ`/`TBNZ`/`BR`/`BLR`/`RET`, `CSEL`/`CSINC`/`CSINV`/`CSNEG`, `CCMP`/`CCMN`, `UDIV`/`SDIV`, `LSLV`/`LSRV`/`ASRV`/`RORV`, `MADD`/`MSUB`/`SMADDL`/`SMSUBL`/`SMULH`/`UMADDL`/`UMSUBL`/`UMULH`, `RBIT`/`REV16`/`REV32`/`REV`/`CLZ`/`CLS`, `CRC32*`.
- **Load / Store:** Literal (`LDR`, `LDRSW`, `PRFM`), Pair (`LDP`, `STP`, `LDNP`, `STNP`, `LDPSW` for GPR & SIMD/FP `S`/`D`/`Q`), Single (`LDR`/`STR`/`LDUR`/`STUR`/`LDTR`/`STTR` with B/H/W/X/SB/SH/SW and SIMD `B`/`H`/`S`/`D`/`Q`, pre-index, post-index, unsigned offset, register offset).
- **Thread-Safe Exclusives & LSE Atomics:** `LDXR`/`LDAXR`/`STXR`/`STLXR` (B/H/W/X), `LDXP`/`LDAXP`/`STXP`/`STLXP` (W/X pairs), `LDAR`/`STLR`/`LDLAR`/`STLLR`, `CLREX`, `DMB`/`DSB`/`ISB`, LSE `LDADD`/`LDCLR`/`LDEOR`/`LDSET`/`LDSMAX`/`LDSMIN`/`LDUMAX`/`LDUMIN`/`SWP`/`CAS`/`CASP` (synchronized across guest threads via cache-line striped monitor locks).
- **Floating-Point & NEON/ASIMD:** Scalar FP16/FP32/FP64 arithmetic, FMA, `FCMP`/`FCMPE`/`FCCMP`/`FCSEL`, `FMOV`, `FCVT`, `FRINT*`, saturating `FCVT*S`/`FCVT*U`, `SCVTF`/`UCVTF`, `FPCR`/`FPSR` tracking; Vector 64/128-bit `LD1..4`/`ST1..4`/`LD1R`, `DUP`/`INS`/`SMOV`/`UMOV`/`EXT`/`TBL`/`TBX`/`UZP*`/`TRN*`/`ZIP*`/`REV*`, `MOVI`/`MVNI`, integer & saturating arithmetic, shifts, compares, bitwise (`BSL`/`BIT`/`BIF`), across-lanes (`ADDV`/`*MINV`/`*MAXV`), vector FP arithmetic/FMA/compares/conversions/element-indexed ops.
- **System Registers & Exceptions:** `SVC`, `BRK`, `InterruptCallback` polling, `TPIDR_EL0`, `TPIDRRO_EL0`, `CNTVCT_EL0`, `CNTFRQ_EL0`, `NZCV`, `FPCR`, `FPSR`, `CTR_EL0`, `DCZID_EL0`, `DC ZVA`, `IC IVAU` / `DC CVAU`.
- **Known Scope Limits (Open Stubs):** AArch32/Thumb-2 guest binaries (Switch homebrew and 64-bit games are A64), ARMv8.2+ Crypto AES/SHA/PMULL2 optional extensions (dispatched through `UndefinedCallback` if encountered).
