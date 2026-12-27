using ARMeilleure.State;
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Ryujinx.Cpu.Interpreter
{
    /// <summary>
    /// Per-thread AArch64 execution state for <see cref="InterpreterEngine"/>.
    /// Holds X0..X30, SP (X31), V0..V31, PC, PSTATE (NZCV), FPCR/FPSR, TPIDR registers,
    /// interrupt flags, and exclusive load/store monitor tracking without any executable code.
    /// </summary>
    public sealed class InterpreterExecutionContext : IExecutionContext
    {
        internal readonly ulong[] X = new ulong[32];
        internal readonly V128[] V = new V128[32];

        private readonly ITickSource _tickSource;
        private readonly ExceptionCallbacks _exceptionCallbacks;
        internal readonly ExclusiveMonitor Monitor;
        internal readonly int ThreadToken;

        private static int _nextThreadToken;

        private ulong _pc;
        private volatile bool _running = true;
        private volatile bool _interruptRequested;

        public ulong Pc
        {
            get => _pc;
            internal set => _pc = value;
        }

        public long TpidrEl0 { get; set; }
        public long TpidrroEl0 { get; set; }
        public uint Pstate { get; set; }
        public uint Fpcr { get; set; }
        public uint Fpsr { get; set; }
        public bool IsAarch32 { get; set; }
        public bool Running => _running;

        internal bool InterruptRequested => _interruptRequested;
        internal ITickSource TickSource => _tickSource;

        // Per-thread local exclusive reservation state (synchronized via Monitor).
        internal bool HasExclusiveReservation;
        internal ulong ExclusiveAddress;
        internal ulong ExclusiveVersion;

        public InterpreterExecutionContext(
            ITickSource tickSource,
            ExceptionCallbacks exceptionCallbacks,
            ExclusiveMonitor monitor)
        {
            _tickSource = tickSource;
            _exceptionCallbacks = exceptionCallbacks;
            Monitor = monitor;
            ThreadToken = Interlocked.Increment(ref _nextThreadToken);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong GetX(int index)
        {
            return (uint)index < 32u ? X[index] : 0UL;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetX(int index, ulong value)
        {
            if ((uint)index < 32u)
            {
                X[index] = value;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V128 GetV(int index)
        {
            return (uint)index < 32u ? V[index] : V128.Zero;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetV(int index, V128 value)
        {
            if ((uint)index < 32u)
            {
                V[index] = value;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ulong ReadRegOrZero(int index) => index == 31 ? 0UL : X[index];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ulong ReadRegOrSp(int index) => X[index];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteRegOrDiscard(int index, ulong value)
        {
            if (index != 31)
            {
                X[index] = value;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteRegOrSp(int index, ulong value)
        {
            X[index] = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetNzcv(bool n, bool z, bool c, bool v)
        {
            uint flags = (n ? (1u << 31) : 0u)
                       | (z ? (1u << 30) : 0u)
                       | (c ? (1u << 29) : 0u)
                       | (v ? (1u << 28) : 0u);
            Pstate = (Pstate & 0x0FFF_FFFFu) | flags;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool FlagN => (Pstate & (1u << 31)) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool FlagZ => (Pstate & (1u << 30)) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool FlagC => (Pstate & (1u << 29)) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool FlagV => (Pstate & (1u << 28)) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool EvaluateCondition(int cond)
        {
            bool res = (cond >> 1) switch
            {
                0 => FlagZ,                               // EQ / NE
                1 => FlagC,                               // CS / CC
                2 => FlagN,                               // MI / PL
                3 => FlagV,                               // VS / VC
                4 => FlagC && !FlagZ,                     // HI / LS
                5 => FlagN == FlagV,                      // GE / LT
                6 => !FlagZ && (FlagN == FlagV),          // GT / LE
                _ => true,                                // AL / NV
            };

            return ((cond & 1) != 0 && cond < 14) ? !res : res;
        }

        internal void ResetForRun(ulong startAddress)
        {
            _pc = startAddress;
            _running = true;
        }

        public void RequestInterrupt()
        {
            _interruptRequested = true;
        }

        internal bool CheckAndServiceInterrupt()
        {
            if (!_interruptRequested)
            {
                return false;
            }

            _interruptRequested = false;
            _exceptionCallbacks.InterruptCallback?.Invoke(this);
            return !_running;
        }

        internal void OnSupervisorCall(ulong instructionAddress, int imm)
        {
            _exceptionCallbacks.SupervisorCallback?.Invoke(this, instructionAddress, imm);
        }

        internal void OnBreak(ulong instructionAddress, int imm)
        {
            _exceptionCallbacks.BreakCallback?.Invoke(this, instructionAddress, imm);
        }

        internal void OnUndefined(ulong instructionAddress, int opCode)
        {
            if (_exceptionCallbacks.UndefinedCallback != null)
            {
                _exceptionCallbacks.UndefinedCallback.Invoke(this, instructionAddress, opCode);
            }
            else
            {
                _running = false;
            }
        }

        public void StopRunning()
        {
            _running = false;
        }

        public void Dispose()
        {
            HasExclusiveReservation = false;
        }
    }
}
