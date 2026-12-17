using System.Collections.Generic;

namespace Cpp2IL.Core.ISIL;

/// <summary>
/// Metadata for a resolved indirect switch jump table attached to <see cref="OpCode.IndirectJump"/>.
/// Target entries begin as target <see cref="Instruction"/> objects after lifting and are converted
/// to target CFG <see cref="Graphs.Block"/> objects during <see cref="Graphs.ISILControlFlowGraph"/> construction.
/// </summary>
public sealed class SwitchJumpTable
{
    public ulong TableAddress { get; init; }
    public int CaseOffset { get; init; }
    public ulong? DefaultTargetAddress { get; init; }
    public object? DefaultTarget { get; set; }
    public List<ulong> TargetAddresses { get; } = [];
    public List<object> Targets { get; } = [];

    public override string ToString() =>
        $"switch_table(0x{TableAddress:X}, entries={Targets.Count}, offset={CaseOffset})";
}
