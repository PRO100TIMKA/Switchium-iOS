namespace Ryujinx.Common.Configuration
{
    /// <summary>
    /// Selects how Switchium executes guest ARM64 CPU code.
    /// Auto uses JIT when available (e.g. get-task-allow + StikDebug) and
    /// falls back cleanly to the JIT-less InterpreterEngine otherwise.
    /// </summary>
    public enum CpuExecutionMode
    {
        Auto = 0,
        Jit = 1,
        Interpreter = 2,
    }
}
