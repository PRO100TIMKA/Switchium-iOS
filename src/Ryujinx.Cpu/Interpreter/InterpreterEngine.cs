using ARMeilleure.Memory;

namespace Ryujinx.Cpu.Interpreter
{
    /// <summary>
    /// Runtime indicator of which CPU backend is active for the current session.
    /// Exported to the iOS performance overlay so JIT vs Interpreter is shown honestly.
    /// </summary>
    public enum ActiveCpuEngineKind
    {
        None = 0,
        Jit = 1,
        Interpreter = 2,
        Hypervisor = 3,
    }

    public static class ActiveCpuEngineState
    {
        private static volatile int _currentKind;

        public static ActiveCpuEngineKind Current
        {
            get => (ActiveCpuEngineKind)_currentKind;
            set => _currentKind = (int)value;
        }
    }

    /// <summary>
    /// Pure C# AArch64 (A64) interpreter implementing <see cref="ICpuEngine"/>.
    /// Executes guest code strictly from data memory using <c>SoftwarePageTable</c>
    /// with zero <c>PROT_EXEC</c>, <c>MAP_JIT</c>, <c>BreakpointJIT</c>, or dynamic code emit.
    /// </summary>
    public sealed class InterpreterEngine : ICpuEngine
    {
        private readonly ITickSource _tickSource;

        public InterpreterEngine(ITickSource tickSource)
        {
            _tickSource = tickSource;
        }

        /// <inheritdoc/>
        public ICpuContext CreateCpuContext(IMemoryManager memoryManager, bool for64Bit)
        {
            return new InterpreterCpuContext(_tickSource, memoryManager, for64Bit);
        }
    }
}
