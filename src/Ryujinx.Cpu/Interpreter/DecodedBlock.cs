namespace Ryujinx.Cpu.Interpreter
{
    /// <summary>
    /// Top-level A64 encoding class pre-classified at block decode time (pure data).
    /// </summary>
    internal enum A64OpClass : byte
    {
        Unknown = 0,
        DataProcImm = 1,
        BranchExceptionSystem = 2,
        LoadStore = 3,
        DataProcReg = 4,
        FpSimd = 5,
    }

    internal readonly struct DecodedInstruction
    {
        public readonly uint Raw;
        public readonly A64OpClass OpClass;
        public readonly bool EndsBlock;

        public DecodedInstruction(uint raw, A64OpClass opClass, bool endsBlock)
        {
            Raw = raw;
            OpClass = opClass;
            EndsBlock = endsBlock;
        }
    }

    internal sealed class DecodedBlock
    {
        public readonly ulong StartAddress;
        public readonly ulong EndAddress;
        public readonly DecodedInstruction[] Instructions;

        public DecodedBlock(ulong startAddress, DecodedInstruction[] instructions)
        {
            StartAddress = startAddress;
            Instructions = instructions;
            EndAddress = startAddress + (ulong)(instructions.Length * 4);
        }
    }
}
