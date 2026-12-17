using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Model.Contexts;
using Iced.Intel;
using LibCpp2IL;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// CFG-guided x86/x64 function decoder and MSVC/IL2CPP jump-table resolver.
/// Follows reachable control flow so embedded jump-table bytes are never decoded as code
/// and resolves indirect <c>jmp reg</c> switch dispatches into explicit target lists.
/// </summary>
public static class X86JumpTableResolver
{
    public sealed class ResolvedJumpTable
    {
        public ulong JumpInstructionAddress { get; init; }
        public ulong AddInstructionAddress { get; init; }
        public ulong TableLookupInstructionAddress { get; init; }
        public ulong TableAddress { get; init; }
        public Register BaseRegister { get; init; }
        public Register IndexRegister { get; init; }
        public Register? PreOffsetRegister { get; init; }
        public int CaseOffset { get; init; }
        public int EntryCount { get; init; }
        public ulong? DefaultTargetAddress { get; init; }
        public ulong? GuardBranchAddress { get; init; }
        public List<ulong> TargetAddresses { get; init; } = [];
    }

    public sealed class DecodedMethod
    {
        public List<Instruction> Instructions { get; init; } = [];
        public Dictionary<ulong, ResolvedJumpTable> JumpTablesByJumpIp { get; init; } = [];
        public Dictionary<ulong, ResolvedJumpTable> JumpTablesByLookupIp { get; init; } = [];
        public HashSet<ulong> SkippedArithmeticIps { get; init; } = [];
    }

    private static readonly HashSet<Register> Win64VolatileRegisters =
    [
        Register.RAX, Register.RCX, Register.RDX, Register.R8, Register.R9, Register.R10, Register.R11
    ];

    private static readonly HashSet<Register> X86VolatileRegisters =
    [
        Register.EAX, Register.ECX, Register.EDX
    ];

    public static DecodedMethod DecodeMethod(MethodAnalysisContext context)
    {
        var rawSpan = context.RawBytes.AsSpan();
        if (rawSpan.Length == 0 || context.UnderlyingPointer == 0)
            return new DecodedMethod();

        var binary = context.AppContext.Binary;
        var imageBase = ResolveImageBase(binary, context.UnderlyingPointer);
        return DecodeBytes(rawSpan, context.UnderlyingPointer, binary, imageBase);
    }

    public static unsafe DecodedMethod DecodeBytes(ReadOnlySpan<byte> rawSpan, ulong methodStart, Il2CppBinary binary, ulong imageBase)
    {
        if (rawSpan.Length == 0 || methodStart == 0)
            return new DecodedMethod();

        var methodEnd = methodStart + (ulong)rawSpan.Length;
        var is32Bit = binary.is32Bit;

        var decodedByIp = new Dictionary<ulong, Instruction>();
        var traceByStartIp = new Dictionary<ulong, List<Instruction>>();
        var predecessors = new Dictionary<ulong, List<ulong>>();
        var constRegsEntry = new Dictionary<ulong, Dictionary<Register, ulong>>();
        var jumpTablesByJumpIp = new Dictionary<ulong, ResolvedJumpTable>();
        var jumpTablesByLookupIp = new Dictionary<ulong, ResolvedJumpTable>();
        var jumpTableDataRanges = new List<(ulong Start, ulong End)>();

        var queue = new Queue<ulong>();
        var processedStarts = new HashSet<ulong>();

        constRegsEntry[methodStart] = new Dictionary<Register, ulong>();
        queue.Enqueue(methodStart);

        fixed (byte* basePtr = rawSpan)
        {
            while (queue.Count > 0)
            {
                var blockStartIp = queue.Dequeue();
                if (!processedStarts.Add(blockStartIp))
                    continue;

                if (blockStartIp < methodStart || blockStartIp >= methodEnd)
                    continue;

                if (IsInsideRanges(blockStartIp, jumpTableDataRanges))
                    continue;

                var startOffset = (int)(blockStartIp - methodStart);
                var codeReader = new SliceCodeReader(basePtr + startOffset, rawSpan.Length - startOffset);
                var decoder = Decoder.Create(is32Bit ? 32 : 64, codeReader);
                decoder.IP = blockStartIp;

                var constRegs = new Dictionary<Register, ulong>(constRegsEntry[blockStartIp]);
                var trace = new List<Instruction>();

                while (decoder.IP < methodEnd)
                {
                    if (decodedByIp.ContainsKey(decoder.IP) || IsInsideRanges(decoder.IP, jumpTableDataRanges))
                        break;

                    decoder.Decode(out var insn);
                    if (insn.IsInvalid || insn.IP + (ulong)insn.Length > methodEnd)
                        break;

                    decodedByIp[insn.IP] = insn;
                    trace.Add(insn);

                    UpdateConstRegisters(insn, constRegs, is32Bit);

                    if (insn.Mnemonic is Mnemonic.Ret or Mnemonic.Int3 or Mnemonic.Ud2)
                        break;

                    if (insn.Mnemonic == Mnemonic.Jmp)
                    {
                        if (insn.Op0Kind != OpKind.Register)
                        {
                            var target = insn.NearBranchTarget;
                            if (target >= methodStart && target < methodEnd)
                                EnqueueTarget(target, blockStartIp, constRegs, constRegsEntry, predecessors, queue);
                        }
                        else
                        {
                            var jt = TryResolveJumpTable(
                                insn, trace, blockStartIp, predecessors, traceByStartIp,
                                constRegs, binary, imageBase, methodStart, methodEnd);

                            if (jt != null)
                            {
                                jumpTablesByJumpIp[insn.IP] = jt;
                                jumpTablesByLookupIp[jt.TableLookupInstructionAddress] = jt;
                                jumpTableDataRanges.Add((jt.TableAddress, jt.TableAddress + (ulong)jt.EntryCount * 4));

                                foreach (var targetVa in jt.TargetAddresses)
                                {
                                    if (targetVa >= methodStart && targetVa < methodEnd)
                                        EnqueueTarget(targetVa, blockStartIp, constRegs, constRegsEntry, predecessors, queue);
                                }

                                if (jt.DefaultTargetAddress is ulong defVa && defVa >= methodStart && defVa < methodEnd)
                                    EnqueueTarget(defVa, blockStartIp, constRegs, constRegsEntry, predecessors, queue);
                            }
                        }

                        break;
                    }

                    if (insn.FlowControl == FlowControl.ConditionalBranch)
                    {
                        var branchTarget = insn.NearBranchTarget;
                        if (branchTarget >= methodStart && branchTarget < methodEnd)
                            EnqueueTarget(branchTarget, blockStartIp, constRegs, constRegsEntry, predecessors, queue);
                    }
                }

                traceByStartIp[blockStartIp] = trace;
            }
        }

        var sortedInstructions = new List<Instruction>(decodedByIp.Count);
        foreach (var kv in decodedByIp)
            sortedInstructions.Add(kv.Value);
        sortedInstructions.Sort((a, b) => a.IP.CompareTo(b.IP));

        var skippedIps = CollectDeadJumpTableArithmetic(sortedInstructions, jumpTablesByJumpIp, imageBase);

        return new DecodedMethod
        {
            Instructions = sortedInstructions,
            JumpTablesByJumpIp = jumpTablesByJumpIp,
            JumpTablesByLookupIp = jumpTablesByLookupIp,
            SkippedArithmeticIps = skippedIps,
        };
    }

    private static HashSet<ulong> CollectDeadJumpTableArithmetic(
        List<Instruction> sortedInstructions,
        Dictionary<ulong, ResolvedJumpTable> jumpTablesByJumpIp,
        ulong imageBase)
    {
        var skipped = new HashSet<ulong>();
        if (jumpTablesByJumpIp.Count == 0)
            return skipped;

        var jumpTableBaseRegs = new HashSet<Register>();
        foreach (var jt in jumpTablesByJumpIp.Values)
        {
            skipped.Add(jt.TableLookupInstructionAddress);
            skipped.Add(jt.AddInstructionAddress);
            jumpTableBaseRegs.Add(jt.BaseRegister);
        }

        if (imageBase == 0)
            return skipped;

        // Also drop `lea baseReg, [imageBase]` when baseReg has no non-jump-table reads in the decoded method.
        var candidateLeas = new List<(ulong Ip, Register Reg)>();
        foreach (var insn in sortedInstructions)
        {
            if (insn.Mnemonic == Mnemonic.Lea
                && insn.Op0Kind == OpKind.Register
                && insn.IsIPRelativeMemoryOperand
                && insn.IPRelativeMemoryAddress == imageBase)
            {
                var reg = insn.Op0Register.GetFullRegister();
                if (jumpTableBaseRegs.Contains(reg))
                    candidateLeas.Add((insn.IP, reg));
            }
        }

        var indexByIp = new Dictionary<ulong, int>(sortedInstructions.Count);
        for (var i = 0; i < sortedInstructions.Count; i++)
            indexByIp[sortedInstructions[i].IP] = i;

        foreach (var (leaIp, reg) in candidateLeas)
        {
            if (!indexByIp.TryGetValue(leaIp, out var leaIndex))
                continue;

            if (!HasReachableNonTableRead(sortedInstructions, indexByIp, leaIndex, reg, skipped, jumpTablesByJumpIp))
                skipped.Add(leaIp);
        }

        return skipped;
    }

    private static bool HasReachableNonTableRead(
        List<Instruction> sortedInstructions,
        Dictionary<ulong, int> indexByIp,
        int leaIndex,
        Register reg,
        HashSet<ulong> skipped,
        Dictionary<ulong, ResolvedJumpTable> jumpTablesByJumpIp)
    {
        var visited = new HashSet<int>();
        var queue = new Queue<int>();
        if (leaIndex + 1 < sortedInstructions.Count)
            queue.Enqueue(leaIndex + 1);

        while (queue.Count > 0)
        {
            var idx = queue.Dequeue();
            while (idx >= 0 && idx < sortedInstructions.Count && visited.Add(idx))
            {
                var insn = sortedInstructions[idx];
                if (insn.Mnemonic is Mnemonic.Ret or Mnemonic.Int3 or Mnemonic.Ud2)
                {
                    if (insn.Mnemonic == Mnemonic.Ret && reg == Register.RAX)
                        return true;
                    break;
                }

                // Unmanaged noreturn raise helpers followed by int3 never consume imageBase.
                if (insn.Mnemonic == Mnemonic.Call && idx + 1 < sortedInstructions.Count && sortedInstructions[idx + 1].Mnemonic == Mnemonic.Int3)
                    break;

                if (jumpTablesByJumpIp.TryGetValue(insn.IP, out var jt))
                {
                    foreach (var targetVa in jt.TargetAddresses)
                    {
                        if (indexByIp.TryGetValue(targetVa, out var targetIdx) && !visited.Contains(targetIdx))
                            queue.Enqueue(targetIdx);
                    }
                    if (jt.DefaultTargetAddress is ulong defVa && indexByIp.TryGetValue(defVa, out var defIdx) && !visited.Contains(defIdx))
                        queue.Enqueue(defIdx);
                    break;
                }

                if (!skipped.Contains(insn.IP))
                {
                    if (ReadsRegister(insn, reg))
                        return true;

                    if (OverwritesRegister(insn, reg))
                        break;
                }

                if (insn.Mnemonic == Mnemonic.Jmp)
                {
                    if (insn.Op0Kind != OpKind.Register && indexByIp.TryGetValue(insn.NearBranchTarget, out var jmpIdx) && !visited.Contains(jmpIdx))
                        queue.Enqueue(jmpIdx);
                    break;
                }

                if (insn.FlowControl == FlowControl.ConditionalBranch)
                {
                    if (indexByIp.TryGetValue(insn.NearBranchTarget, out var branchIdx) && !visited.Contains(branchIdx))
                        queue.Enqueue(branchIdx);
                }

                idx++;
            }
        }

        return false;
    }

    private static bool OverwritesRegister(Instruction insn, Register fullReg)
    {
        if (insn.Op0Kind != OpKind.Register || insn.Op0Register.GetFullRegister() != fullReg)
            return false;

        if (insn.Mnemonic is Mnemonic.Lea or Mnemonic.Mov or Mnemonic.Movsxd or Mnemonic.Movzx or Mnemonic.Pop)
            return true;

        return IsSelfZeroing(insn, fullReg);
    }

    private static bool IsSelfZeroing(Instruction insn, Register fullReg) =>
        insn.Mnemonic is Mnemonic.Xor or Mnemonic.Sub
        && insn.OpCount >= 2
        && insn.Op0Kind == OpKind.Register
        && insn.Op1Kind == OpKind.Register
        && insn.Op0Register.GetFullRegister() == fullReg
        && insn.Op1Register.GetFullRegister() == fullReg;

    private static bool ReadsRegister(Instruction insn, Register fullReg)
    {
        if (insn.Mnemonic == Mnemonic.Call)
            return true;

        if (insn.Mnemonic == Mnemonic.Ret)
            return fullReg == Register.RAX;

        if (IsSelfZeroing(insn, fullReg))
            return false;

        if (insn.Op0Kind == OpKind.Memory && (insn.MemoryBase.GetFullRegister() == fullReg || insn.MemoryIndex.GetFullRegister() == fullReg))
            return true;

        // Instruction writes Op0 only (Lea, Mov, Movsxd, Movzx, Pop) vs reads Op0 (Cmp, Test, Add, Sub, etc.).
        var op0IsPureWrite = insn.Mnemonic is Mnemonic.Lea or Mnemonic.Mov or Mnemonic.Movsxd or Mnemonic.Movzx or Mnemonic.Pop;
        if (!op0IsPureWrite && insn.Op0Kind == OpKind.Register && insn.Op0Register.GetFullRegister() == fullReg)
            return true;

        for (var op = 1; op < insn.OpCount; op++)
        {
            var kind = insn.GetOpKind(op);
            if (kind == OpKind.Register && insn.GetOpRegister(op).GetFullRegister() == fullReg)
                return true;
            if (kind == OpKind.Memory && (insn.MemoryBase.GetFullRegister() == fullReg || insn.MemoryIndex.GetFullRegister() == fullReg))
                return true;
        }

        return false;
    }

    private static ulong ResolveImageBase(Il2CppBinary binary, ulong methodStart)
    {
        if (binary.ImageBase != 0)
            return binary.ImageBase;

        var rva = binary.GetRva(methodStart);
        return methodStart >= rva ? methodStart - rva : 0;
    }

    private static void EnqueueTarget(
        ulong target,
        ulong fromStart,
        Dictionary<Register, ulong> currentState,
        Dictionary<ulong, Dictionary<Register, ulong>> constRegsEntry,
        Dictionary<ulong, List<ulong>> predecessors,
        Queue<ulong> queue)
    {
        if (!predecessors.TryGetValue(target, out var preds))
            predecessors[target] = preds = [];
        if (!preds.Contains(fromStart))
            preds.Add(fromStart);

        if (!constRegsEntry.TryGetValue(target, out var existingState))
        {
            constRegsEntry[target] = new Dictionary<Register, ulong>(currentState);
            queue.Enqueue(target);
            return;
        }

        // Intersect constant register knowledge across incoming paths.
        var toRemove = new List<Register>();
        foreach (var kv in existingState)
        {
            if (!currentState.TryGetValue(kv.Key, out var val) || val != kv.Value)
                toRemove.Add(kv.Key);
        }

        foreach (var reg in toRemove)
            existingState.Remove(reg);
    }

    private static bool IsInsideRanges(ulong ip, List<(ulong Start, ulong End)> ranges)
    {
        for (var i = 0; i < ranges.Count; i++)
        {
            if (ip >= ranges[i].Start && ip < ranges[i].End)
                return true;
        }
        return false;
    }

    private static void UpdateConstRegisters(Instruction insn, Dictionary<Register, ulong> constRegs, bool is32Bit)
    {
        if (insn.Mnemonic == Mnemonic.Call)
        {
            var volatileRegs = is32Bit ? X86VolatileRegisters : Win64VolatileRegisters;
            foreach (var reg in volatileRegs)
                constRegs.Remove(reg);
            return;
        }

        if (insn.Mnemonic == Mnemonic.Lea && insn.Op0Kind == OpKind.Register && insn.IsIPRelativeMemoryOperand)
        {
            constRegs[insn.Op0Register.GetFullRegister()] = insn.IPRelativeMemoryAddress;
            return;
        }

        if (insn.Mnemonic == Mnemonic.Mov && insn.Op0Kind == OpKind.Register)
        {
            var dst = insn.Op0Register.GetFullRegister();
            if (insn.Op1Kind == OpKind.Register && constRegs.TryGetValue(insn.Op1Register.GetFullRegister(), out var srcVal))
                constRegs[dst] = srcVal;
            else if (insn.Op1Kind.IsImmediate())
                constRegs[dst] = insn.GetImmediate(1);
            else
                constRegs.Remove(dst);
            return;
        }

        if (insn.Mnemonic is Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Comiss or Mnemonic.Ucomiss or Mnemonic.Push or Mnemonic.Nop or Mnemonic.Ret)
            return;

        if (insn.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch or FlowControl.IndirectBranch)
            return;

        if (insn.Mnemonic is Mnemonic.Cdqe or Mnemonic.Cwde or Mnemonic.Cbw)
        {
            constRegs.Remove(Register.RAX);
            return;
        }

        if (insn.Mnemonic == Mnemonic.Xchg)
        {
            if (insn.Op0Kind == OpKind.Register) constRegs.Remove(insn.Op0Register.GetFullRegister());
            if (insn.Op1Kind == OpKind.Register) constRegs.Remove(insn.Op1Register.GetFullRegister());
            return;
        }

        if (insn.OpCount > 0 && insn.Op0Kind == OpKind.Register)
            constRegs.Remove(insn.Op0Register.GetFullRegister());
    }

    private static ResolvedJumpTable? TryResolveJumpTable(
        Instruction jmpInsn,
        List<Instruction> trace,
        ulong blockStartIp,
        Dictionary<ulong, List<ulong>> predecessors,
        Dictionary<ulong, List<Instruction>> traceByStartIp,
        Dictionary<Register, ulong> constRegs,
        Il2CppBinary binary,
        ulong imageBase,
        ulong methodStart,
        ulong methodEnd)
    {
        var targetFull = jmpInsn.Op0Register.GetFullRegister();

        // 1. Find the `add targetReg, baseReg` feeding `jmp targetReg`.
        var addIndex = FindFeedingAdd(trace, targetFull, out var baseReg);
        if (addIndex < 0 || baseReg == Register.None)
            return null;

        // 2. Find the table lookup `mov targetReg, [baseReg + indexReg*4 + tableDisp]`.
        var movIndex = FindTableLoad(trace, addIndex, targetFull, baseReg, out var indexReg, out var tableDisp, out var hasDisplacement);
        if (movIndex < 0 || indexReg == Register.None)
            return null;

        var movInsn = trace[movIndex];

        // 3. Determine base VA for the jump table.
        ulong baseVa = 0;
        if (!TryFindBaseVaInTrace(trace, movIndex, baseReg, out baseVa) && !constRegs.TryGetValue(baseReg, out baseVa))
        {
            if (hasDisplacement && imageBase != 0)
                baseVa = imageBase;
        }

        if (baseVa == 0)
            return null;

        ulong tableVa = hasDisplacement
            ? (baseVa == imageBase ? baseVa + tableDisp : unchecked(baseVa + (ulong)(long)(int)tableDisp))
            : baseVa;

        var rawTableOffset = binary.MapVirtualAddressToRaw(tableVa, false);
        if (rawTableOffset < 0 || rawTableOffset + 4 > binary.RawLength)
            return null;

        // 4. Find bounds check (`cmp idx, max; ja/jae default` or predecessor `jbe`) and CaseOffset.
        var bounds = FindBoundsAndOffset(trace, movIndex, indexReg, blockStartIp, predecessors, traceByStartIp);

        var targets = ReadJumpTableEntries(
            binary, rawTableOffset, baseVa, imageBase, methodStart, methodEnd,
            bounds?.Count);

        if (targets == null || targets.Count == 0)
            return null;

        return new ResolvedJumpTable
        {
            JumpInstructionAddress = jmpInsn.IP,
            AddInstructionAddress = trace[addIndex].IP,
            TableLookupInstructionAddress = movInsn.IP,
            TableAddress = tableVa,
            BaseRegister = baseReg,
            IndexRegister = indexReg,
            PreOffsetRegister = bounds?.PreOffsetRegister,
            CaseOffset = bounds?.CaseOffset ?? 0,
            EntryCount = targets.Count,
            DefaultTargetAddress = bounds?.DefaultTargetAddress,
            GuardBranchAddress = bounds?.GuardBranchAddress,
            TargetAddresses = targets,
        };
    }

    private static int FindFeedingAdd(List<Instruction> trace, Register targetFull, out Register baseReg)
    {
        baseReg = Register.None;
        var limit = Math.Max(0, trace.Count - 16);

        for (var i = trace.Count - 2; i >= limit; i--)
        {
            var insn = trace[i];

            if (insn.Mnemonic is Mnemonic.Call or Mnemonic.Ret or Mnemonic.Pop)
                return -1;

            if (insn.Mnemonic == Mnemonic.Add
                && insn.Op0Kind == OpKind.Register
                && insn.Op0Register.GetFullRegister() == targetFull
                && insn.Op1Kind == OpKind.Register)
            {
                baseReg = insn.Op1Register.GetFullRegister();
                return i;
            }

            // Abort if targetReg was overwritten by a non-matching instruction between add and jmp.
            if (WritesRegister(insn, targetFull))
                return -1;
        }

        return -1;
    }

    private static int FindTableLoad(
        List<Instruction> trace,
        int addIndex,
        Register targetFull,
        Register baseReg,
        out Register indexReg,
        out uint tableDisp,
        out bool hasDisplacement)
    {
        indexReg = Register.None;
        tableDisp = 0;
        hasDisplacement = false;
        var limit = Math.Max(0, addIndex - 16);

        for (var i = addIndex - 1; i >= limit; i--)
        {
            var insn = trace[i];

            if (insn.Mnemonic is Mnemonic.Call or Mnemonic.Ret)
                return -1;

            if (insn.Mnemonic is Mnemonic.Mov or Mnemonic.Movsxd
                && insn.Op0Kind == OpKind.Register
                && insn.Op0Register.GetFullRegister() == targetFull
                && insn.Op1Kind == OpKind.Memory
                && insn.MemoryIndex != Register.None
                && insn.MemoryIndexScale == 4)
            {
                if (insn.MemoryBase != Register.None && insn.MemoryBase.GetFullRegister() != baseReg)
                    return -1;

                indexReg = insn.MemoryIndex.GetFullRegister();
                tableDisp = insn.MemoryDisplacement32;
                hasDisplacement = insn.MemoryDisplSize > 0 || tableDisp != 0;
                return i;
            }

            if (WritesRegister(insn, targetFull) || WritesRegister(insn, baseReg))
                return -1;
        }

        return -1;
    }

    private static bool TryFindBaseVaInTrace(List<Instruction> trace, int beforeIndex, Register baseReg, out ulong baseVa)
    {
        baseVa = 0;
        for (var i = beforeIndex - 1; i >= 0; i--)
        {
            var insn = trace[i];
            if (insn.Mnemonic == Mnemonic.Lea && insn.Op0Kind == OpKind.Register && insn.Op0Register.GetFullRegister() == baseReg && insn.IsIPRelativeMemoryOperand)
            {
                baseVa = insn.IPRelativeMemoryAddress;
                return true;
            }

            if (insn.Mnemonic == Mnemonic.Mov && insn.Op0Kind == OpKind.Register && insn.Op0Register.GetFullRegister() == baseReg)
            {
                if (insn.Op1Kind.IsImmediate())
                {
                    baseVa = insn.GetImmediate(1);
                    return true;
                }
                if (insn.Op1Kind == OpKind.Register)
                {
                    baseReg = insn.Op1Register.GetFullRegister();
                    continue;
                }
                return false;
            }

            if (WritesRegister(insn, baseReg))
                return false;
        }
        return false;
    }

    private sealed class BoundsInfo
    {
        public int Count { get; init; }
        public int CaseOffset { get; init; }
        public Register? PreOffsetRegister { get; init; }
        public ulong DefaultTargetAddress { get; init; }
        public ulong GuardBranchAddress { get; init; }
    }

    private static BoundsInfo? FindBoundsAndOffset(
        List<Instruction> trace,
        int movIndex,
        Register indexReg,
        ulong blockStartIp,
        Dictionary<ulong, List<ulong>> predecessors,
        Dictionary<ulong, List<Instruction>> traceByStartIp)
    {
        var tracked = indexReg;
        for (var i = movIndex - 1; i >= 0; i--)
        {
            var insn = trace[i];

            if (insn.Mnemonic == Mnemonic.Cdqe)
                continue;

            if (insn.Mnemonic is Mnemonic.Mov or Mnemonic.Movsxd or Mnemonic.Movzx
                && insn.Op0Kind == OpKind.Register
                && insn.Op0Register.GetFullRegister() == tracked
                && insn.Op1Kind == OpKind.Register)
            {
                tracked = insn.Op1Register.GetFullRegister();
                continue;
            }

            if (insn.Mnemonic is Mnemonic.Ja or Mnemonic.Jae)
            {
                var cmpIndex = FindPrecedingCmp(trace, i, tracked);
                if (cmpIndex >= 0)
                    return ExtractBoundsFromCmp(trace, cmpIndex, i, tracked);
                break;
            }

            if (insn.Mnemonic == Mnemonic.Call || insn.FlowControl == FlowControl.ConditionalBranch)
                break;
        }

        // Fallback: predecessor block ended with `cmp reg, imm; jbe blockStartIp`.
        if (predecessors.TryGetValue(blockStartIp, out var preds) && preds.Count == 1
            && traceByStartIp.TryGetValue(preds[0], out var predTrace) && predTrace.Count >= 2)
        {
            var last = predTrace[^1];
            if (last.Mnemonic is Mnemonic.Jbe or Mnemonic.Jb && last.NearBranchTarget == blockStartIp)
            {
                var cmpIndex = FindPrecedingCmp(predTrace, predTrace.Count - 1, tracked);
                if (cmpIndex >= 0)
                {
                    var cmp = predTrace[cmpIndex];
                    var imm = cmp.GetImmediate(1);
                    var count = last.Mnemonic == Mnemonic.Jbe ? (int)imm + 1 : (int)imm;
                    if (count is > 0 and <= 4096)
                    {
                        var (caseOffset, preOffsetReg) = ExtractCaseOffset(predTrace, cmpIndex, tracked);
                        return new BoundsInfo
                        {
                            Count = count,
                            CaseOffset = caseOffset,
                            PreOffsetRegister = preOffsetReg,
                            DefaultTargetAddress = last.NextIP,
                            GuardBranchAddress = last.IP,
                        };
                    }
                }
            }
        }

        return null;
    }

    private static int FindPrecedingCmp(List<Instruction> trace, int jccIndex, Register tracked)
    {
        var limit = Math.Max(0, jccIndex - 4);
        for (var i = jccIndex - 1; i >= limit; i--)
        {
            var insn = trace[i];
            if (insn.Mnemonic == Mnemonic.Cmp
                && insn.Op0Kind == OpKind.Register
                && insn.Op0Register.GetFullRegister() == tracked
                && insn.Op1Kind.IsImmediate())
            {
                return i;
            }

            // Stop if flags might have been overwritten before cmp.
            if (insn.Mnemonic is not (Mnemonic.Mov or Mnemonic.Movsxd or Mnemonic.Movzx or Mnemonic.Lea or Mnemonic.Cdqe or Mnemonic.Push or Mnemonic.Nop))
                return -1;
        }
        return -1;
    }

    private static BoundsInfo? ExtractBoundsFromCmp(List<Instruction> trace, int cmpIndex, int jccIndex, Register tracked)
    {
        var cmpInsn = trace[cmpIndex];
        var jccInsn = trace[jccIndex];
        var imm = cmpInsn.GetImmediate(1);
        var count = jccInsn.Mnemonic == Mnemonic.Ja ? (int)imm + 1 : (int)imm;
        if (count <= 0 || count > 4096)
            return null;

        var (caseOffset, preOffsetReg) = ExtractCaseOffset(trace, cmpIndex, tracked);
        return new BoundsInfo
        {
            Count = count,
            CaseOffset = caseOffset,
            PreOffsetRegister = preOffsetReg,
            DefaultTargetAddress = jccInsn.NearBranchTarget,
            GuardBranchAddress = jccInsn.IP,
        };
    }

    private static (int CaseOffset, Register? PreOffsetRegister) ExtractCaseOffset(List<Instruction> trace, int cmpIndex, Register tracked)
    {
        var caseOffset = 0;
        Register? preOffsetReg = null;
        var limit = Math.Max(0, cmpIndex - 6);

        for (var i = cmpIndex - 1; i >= limit; i--)
        {
            var insn = trace[i];

            if (insn.Mnemonic == Mnemonic.Dec && insn.Op0Kind == OpKind.Register && insn.Op0Register.GetFullRegister() == tracked)
            {
                caseOffset += 1;
                continue;
            }

            if (insn.Mnemonic == Mnemonic.Inc && insn.Op0Kind == OpKind.Register && insn.Op0Register.GetFullRegister() == tracked)
            {
                caseOffset -= 1;
                continue;
            }

            if (insn.Mnemonic == Mnemonic.Sub && insn.Op0Kind == OpKind.Register && insn.Op0Register.GetFullRegister() == tracked && insn.Op1Kind.IsImmediate())
            {
                caseOffset += unchecked((int)(uint)insn.GetImmediate(1));
                continue;
            }

            if (insn.Mnemonic == Mnemonic.Add && insn.Op0Kind == OpKind.Register && insn.Op0Register.GetFullRegister() == tracked && insn.Op1Kind.IsImmediate())
            {
                caseOffset -= unchecked((int)(uint)insn.GetImmediate(1));
                continue;
            }

            if (insn.Mnemonic == Mnemonic.Lea
                && insn.Op0Kind == OpKind.Register
                && insn.Op0Register.GetFullRegister() == tracked
                && insn.MemoryBase != Register.None
                && insn.MemoryIndex == Register.None)
            {
                caseOffset -= unchecked((int)insn.MemoryDisplacement32);
                preOffsetReg = insn.MemoryBase.GetFullRegister();
                break;
            }

            if (WritesRegister(insn, tracked) || insn.Mnemonic == Mnemonic.Call || insn.FlowControl != FlowControl.Next)
                break;
        }

        return (caseOffset, preOffsetReg);
    }

    private static List<ulong>? ReadJumpTableEntries(
        Il2CppBinary binary,
        long rawTableOffset,
        ulong baseVa,
        ulong imageBase,
        ulong methodStart,
        ulong methodEnd,
        int? knownCount)
    {
        var rawBytes = binary.GetRawBinaryContent();
        var useSignedOffset = baseVa != imageBase;

        if (knownCount is int count)
        {
            if (rawTableOffset + (long)count * 4 > rawBytes.Length)
                return null;

            var targets = new List<ulong>(count);
            for (var k = 0; k < count; k++)
            {
                var entryOffset = BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.Slice((int)rawTableOffset + k * 4, 4));
                var entryVa = useSignedOffset
                    ? unchecked(baseVa + (ulong)(long)(int)entryOffset)
                    : baseVa + entryOffset;

                if (entryVa < methodStart || entryVa >= methodEnd)
                    return null;

                targets.Add(entryVa);
            }
            return targets;
        }

        // Unbounded fallback: read consecutive valid target RVAs inside the method bounds.
        var fallback = new List<ulong>();
        const int maxFallbackEntries = 512;
        for (var k = 0; k < maxFallbackEntries; k++)
        {
            var offsetPos = (int)rawTableOffset + k * 4;
            if (offsetPos + 4 > rawBytes.Length)
                break;

            var entryOffset = BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.Slice(offsetPos, 4));
            var entryVa = useSignedOffset
                ? unchecked(baseVa + (ulong)(long)(int)entryOffset)
                : baseVa + entryOffset;

            if (entryVa < methodStart || entryVa >= methodEnd)
                break;

            fallback.Add(entryVa);
        }

        return fallback.Count >= 2 ? fallback : null;
    }

    private static bool WritesRegister(Instruction insn, Register fullReg)
    {
        if (insn.Mnemonic is Mnemonic.Cmp or Mnemonic.Test or Mnemonic.Comiss or Mnemonic.Ucomiss or Mnemonic.Push)
            return false;

        if (insn.Mnemonic is Mnemonic.Cdqe or Mnemonic.Cwde or Mnemonic.Cbw)
            return fullReg == Register.RAX;

        return insn.OpCount > 0 && insn.Op0Kind == OpKind.Register && insn.Op0Register.GetFullRegister() == fullReg;
    }

    private sealed unsafe class SliceCodeReader(byte* ptr, int length) : CodeReader
    {
        private int _position;

        public override int ReadByte()
        {
            if (_position >= length)
                return -1;

            return ptr[_position++];
        }
    }
}
