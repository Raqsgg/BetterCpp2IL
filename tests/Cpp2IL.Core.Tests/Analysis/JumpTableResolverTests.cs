using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Iced.Intel;
using LibCpp2IL;
using static Iced.Intel.AssemblerRegisters;
using Instruction = Cpp2IL.Core.ISIL.Instruction;
using ReflectionMethodAttributes = System.Reflection.MethodAttributes;

namespace Cpp2IL.Core.Tests.Analysis;

public class JumpTableResolverTests
{
    private sealed class TestX64Binary : Il2CppBinary
    {
        private readonly byte[] _raw;
        private readonly ulong _imageBase;
        private readonly ulong _codeStartVa;

        public TestX64Binary(byte[] raw, ulong imageBase, ulong codeStartVa)
            : base(new MemoryStream(raw, writable: false))
        {
            _raw = raw;
            _imageBase = imageBase;
            _codeStartVa = codeStartVa;
            is32Bit = false;
            InstructionSetId = DefaultInstructionSets.X86_64;
        }

        public override long RawLength => _raw.Length;
        public override ulong ImageBase => _imageBase;
        public override byte GetByteAtRawAddress(ulong addr) => _raw[addr];

        public override long MapVirtualAddressToRaw(ulong uiAddr, bool throwOnError = true)
        {
            if (uiAddr < _codeStartVa || uiAddr >= _codeStartVa + (ulong)_raw.Length)
                return VirtToRawInvalidOutOfBounds;
            return (long)(uiAddr - _codeStartVa);
        }

        public override ulong MapRawAddressToVirtual(uint offset, bool throwOnError = true) =>
            _codeStartVa + offset;

        public override ulong GetRva(ulong pointer) => pointer - _imageBase;
        public override ReadOnlySpan<byte> GetRawBinaryContent() => _raw;
        public override ulong GetVirtualAddressOfExportedFunctionByName(string toFind) => 0;
        public override ReadOnlySpan<byte> GetEntirePrimaryExecutableSection() => _raw;
        public override ulong GetVirtualAddressOfPrimaryExecutableSection() => _codeStartVa;
    }

    private static byte[] AssembleWithTwoWayJumpTable(ulong imageBase, out ulong methodVa, out ulong tableVa, out ulong[] caseTargets, out ulong defaultTarget)
    {
        var asm = new Assembler(64);
        var lblImageBase = asm.CreateLabel("image_base");
        var lblMethod = asm.CreateLabel("method_start");
        var lblCase0 = asm.CreateLabel("case0");
        var lblCase1 = asm.CreateLabel("case1");
        var lblCase2 = asm.CreateLabel("case2");
        var lblDefault = asm.CreateLabel("default");
        var lblDone = asm.CreateLabel("done");
        var lblTable = asm.CreateLabel("table");

        asm.Label(ref lblImageBase);
        asm.int3();
        asm.int3();
        asm.int3();
        asm.int3();

        asm.Label(ref lblMethod);
        asm.cmp(edi, 2);
        asm.ja(lblDefault);
        asm.lea(rdx, __[lblImageBase]);
        asm.mov(ecx, __[rdx + rdi * 4 + 0x12345678]); // placeholder disp32 patched after assembly
        asm.add(rcx, rdx);
        asm.jmp(rcx);

        asm.Label(ref lblCase0);
        asm.mov(eax, 10);
        asm.jmp(lblDone);

        asm.Label(ref lblCase1);
        asm.mov(eax, 20);
        asm.jmp(lblDone);

        asm.Label(ref lblCase2);
        asm.mov(eax, 30);
        asm.jmp(lblDone);

        asm.Label(ref lblDefault);
        asm.mov(eax, -1);

        asm.Label(ref lblDone);
        asm.ret();

        asm.Label(ref lblTable);
        asm.dd(0, 0, 0);

        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), imageBase);
        var bytes = ms.ToArray();

        methodVa = GetLabelIp(bytes, imageBase, lblMethod);
        tableVa = GetLabelIp(bytes, imageBase, lblTable);
        var c0 = GetLabelIp(bytes, imageBase, lblCase0);
        var c1 = GetLabelIp(bytes, imageBase, lblCase1);
        var c2 = GetLabelIp(bytes, imageBase, lblCase2);
        defaultTarget = GetLabelIp(bytes, imageBase, lblDefault);
        caseTargets = [c0, c1, c2];

        var tableRva = (uint)(tableVa - imageBase);
        var patched = false;
        for (var i = 0; i <= bytes.Length - 4; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i, 4)) == 0x12345678u)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i, 4), tableRva);
                patched = true;
                break;
            }
        }
        Assert.That(patched, Is.True);

        var tableOffset = (int)(tableVa - imageBase);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(tableOffset + 0, 4), (uint)(c0 - imageBase));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(tableOffset + 4, 4), (uint)(c1 - imageBase));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(tableOffset + 8, 4), (uint)(c2 - imageBase));

        return bytes;
    }

    private static ulong GetLabelIp(byte[] bytes, ulong baseVa, Label label)
    {
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes));
        decoder.IP = baseVa;
        var index = 0;
        while (decoder.IP < baseVa + (ulong)bytes.Length)
        {
            var ip = decoder.IP;
            if (index == label.InstructionIndex)
                return ip;
            decoder.Decode(out _);
            index++;
        }
        throw new InvalidOperationException($"Label instruction index {label.InstructionIndex} not reached");
    }

    [Test]
    public void ResolvesStandardBoundsCheckedJumpTable_AndSkipsDataBytes()
    {
        const ulong imageBase = 0x180000000;

        var fullBytes = AssembleWithTwoWayJumpTable(imageBase, out var methodVa, out var tableVa, out var expectedTargets, out var defaultTarget);
        var methodOffset = (int)(methodVa - imageBase);
        var methodBytes = fullBytes.AsSpan(methodOffset).ToArray();
        var binary = new TestX64Binary(methodBytes, imageBase, methodVa);

        var decoded = X86JumpTableResolver.DecodeBytes(methodBytes, methodVa, binary, imageBase);

        Assert.That(decoded.JumpTablesByJumpIp, Has.Count.EqualTo(1));
        var jt = decoded.JumpTablesByJumpIp.Values.Single();
        Assert.Multiple(() =>
        {
            Assert.That(jt.TableAddress, Is.EqualTo(tableVa));
            Assert.That(jt.EntryCount, Is.EqualTo(3));
            Assert.That(jt.CaseOffset, Is.EqualTo(0));
            Assert.That(jt.IndexRegister, Is.EqualTo(Iced.Intel.Register.RDI));
            Assert.That(jt.DefaultTargetAddress, Is.EqualTo(defaultTarget));
            Assert.That(jt.TargetAddresses, Is.EqualTo(expectedTargets));
            Assert.That(decoded.Instructions.Any(i => i.IP >= tableVa), Is.False, "Jump table data bytes must not be decoded as instructions");
            Assert.That(decoded.SkippedArithmeticIps, Contains.Item(jt.TableLookupInstructionAddress));
            Assert.That(decoded.SkippedArithmeticIps, Contains.Item(jt.AddInstructionAddress));
        });
    }

    [Test]
    public void ResolvesOffsetAndHoistedBaseJumpTable_AcrossPredecessor()
    {
        const ulong imageBase = 0x180000000;

        var asm = new Assembler(64);
        var lblImageBase = asm.CreateLabel("image_base");
        var lblMethod = asm.CreateLabel("method_start");
        var lblSwitch2 = asm.CreateLabel("sw2");
        var lblCase1 = asm.CreateLabel("case1");
        var lblCase2 = asm.CreateLabel("case2");
        var lblDefault = asm.CreateLabel("default");
        var lblTable = asm.CreateLabel("table");

        asm.Label(ref lblImageBase);
        asm.int3();
        asm.int3();
        asm.int3();
        asm.int3();

        // Load ImageBase into non-volatile RSI early, then make a call before the switch.
        asm.Label(ref lblMethod);
        asm.lea(rsi, __[lblImageBase]);
        asm.call(imageBase + 0x500);
        asm.jmp(lblSwitch2);

        asm.Label(ref lblSwitch2);
        asm.dec(eax);
        asm.cmp(eax, 1);
        asm.ja(lblDefault);
        asm.cdqe();
        asm.mov(ecx, __[rsi + rax * 4 + 0x12345678]);
        asm.add(rcx, rsi);
        asm.jmp(rcx);

        asm.Label(ref lblCase1);
        asm.mov(eax, 100);
        asm.ret();

        asm.Label(ref lblCase2);
        asm.mov(eax, 200);
        asm.ret();

        asm.Label(ref lblDefault);
        asm.xor(eax, eax);
        asm.ret();

        asm.Label(ref lblTable);
        asm.dd(0, 0);

        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), imageBase);
        var fullBytes = ms.ToArray();

        var methodVa = GetLabelIp(fullBytes, imageBase, lblMethod);
        var tableVa = GetLabelIp(fullBytes, imageBase, lblTable);
        var c1 = GetLabelIp(fullBytes, imageBase, lblCase1);
        var c2 = GetLabelIp(fullBytes, imageBase, lblCase2);
        var defVa = GetLabelIp(fullBytes, imageBase, lblDefault);

        var tableRva = (uint)(tableVa - imageBase);
        for (var i = 0; i <= fullBytes.Length - 4; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(fullBytes.AsSpan(i, 4)) == 0x12345678u)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(fullBytes.AsSpan(i, 4), tableRva);
                break;
            }
        }

        var tableOffset = (int)(tableVa - imageBase);
        BinaryPrimitives.WriteUInt32LittleEndian(fullBytes.AsSpan(tableOffset + 0, 4), (uint)(c1 - imageBase));
        BinaryPrimitives.WriteUInt32LittleEndian(fullBytes.AsSpan(tableOffset + 4, 4), (uint)(c2 - imageBase));

        var methodOffset = (int)(methodVa - imageBase);
        var methodBytes = fullBytes.AsSpan(methodOffset).ToArray();
        var binary = new TestX64Binary(methodBytes, imageBase, methodVa);
        var decoded = X86JumpTableResolver.DecodeBytes(methodBytes, methodVa, binary, imageBase);

        Assert.That(decoded.JumpTablesByJumpIp, Has.Count.EqualTo(1));
        var jt = decoded.JumpTablesByJumpIp.Values.Single();
        Assert.Multiple(() =>
        {
            Assert.That(jt.CaseOffset, Is.EqualTo(1));
            Assert.That(jt.BaseRegister, Is.EqualTo(Iced.Intel.Register.RSI));
            Assert.That(jt.DefaultTargetAddress, Is.EqualTo(defVa));
            Assert.That(jt.TargetAddresses, Is.EqualTo(new[] { c1, c2 }));
        });
    }

    [Test]
    public void DoesNotMisclassifyTailCallJmpRegisterAsJumpTable()
    {
        const ulong imageBase = 0x180000000;
        const ulong methodVa = 0x180003000;

        var asm = new Assembler(64);
        asm.sub(rsp, 0x20);
        asm.mov(rax, __[rcx + 0x558]);
        asm.add(rsp, 0x20);
        asm.jmp(rax);

        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), methodVa);
        var bytes = ms.ToArray();

        var binary = new TestX64Binary(bytes, imageBase, methodVa);
        var decoded = X86JumpTableResolver.DecodeBytes(bytes, methodVa, binary, imageBase);

        Assert.That(decoded.JumpTablesByJumpIp, Is.Empty);
    }

    [Test]
    public void IndirectJumpBuildsNWayCfg_DeduplicatesEdges_AndEmitsCilSwitch()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();
        var appContext = Cpp2IlApi.CurrentAppContext!;

        var callerContext = new InjectedMethodAnalysisContext(
            appContext.SystemTypes.SystemObjectType,
            "SwitchMethod",
            appContext.SystemTypes.SystemInt32Type,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            [appContext.SystemTypes.SystemInt32Type]);

        var idxReg = new Cpp2IL.Core.ISIL.Register(null, "rcx");
        var retReg = new Cpp2IL.Core.ISIL.Register(null, "rax");

        var case0Move = new Instruction(1, OpCode.Move, retReg, 10);
        var case0Ret = new Instruction(2, OpCode.Return, retReg);
        var case1Move = new Instruction(3, OpCode.Move, retReg, 20);
        var case1Ret = new Instruction(4, OpCode.Return, retReg);
        var defMove = new Instruction(5, OpCode.Move, retReg, -1);
        var defRet = new Instruction(6, OpCode.Return, retReg);

        var switchTable = new SwitchJumpTable { TableAddress = 0x180001000 };
        switchTable.Targets.Add(case0Move);
        switchTable.Targets.Add(case1Move);
        switchTable.Targets.Add(case0Move); // Duplicate target shares case 0 block
        switchTable.DefaultTarget = defMove;

        var indirectJump = new Instruction(0, OpCode.IndirectJump, idxReg, switchTable);
        List<Instruction> instructions = [indirectJump, case0Move, case0Ret, case1Move, case1Ret, defMove, defRet];

        var cfg = new ISILControlFlowGraph(instructions);
        var switchBlock = cfg.Blocks.First(b => b.BlockType == BlockType.NWay);

        // Two distinct target blocks + no duplicate predecessor edge on case0Block.
        Assert.That(switchBlock.Successors, Has.Count.EqualTo(2));
        var case0Block = (Block)switchTable.Targets[0];
        Assert.That(case0Block.Predecessors, Has.Count.EqualTo(1));

        callerContext.ControlFlowGraph = cfg;
        callerContext.ParameterOperands = [idxReg];
        callerContext.DominatorInfo = new DominatorInfo(cfg);
        SsaForm.Build(callerContext);
        LocalVariables.CreateAll(callerContext);
        DeadCodeEliminator.Run(callerContext);
        SsaForm.Remove(callerContext);
        callerContext.AnalysisWarnings = [];

        var module = new ModuleDefinition("TestSwitch.dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        var typeDef = new TypeDefinition("Cpp2IL.Core.Tests", "SwitchTestType", TypeAttributes.Class | TypeAttributes.Public);
        module.TopLevelTypes.Add(typeDef);
        var methodDef = new MethodDefinition("SwitchMethod", MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Int32, [module.CorLibTypeFactory.Int32]));
        typeDef.Methods.Add(methodDef);

        IlGenerator.GenerateIl(callerContext, methodDef);

        var cil = methodDef.CilMethodBody!.Instructions;
        var switchCil = cil.FirstOrDefault(i => i.OpCode == CilOpCodes.Switch);
        Assert.That(switchCil, Is.Not.Null);
        var labels = (ICilLabel[])switchCil!.Operand!;
        Assert.That(labels, Has.Length.EqualTo(3));
        Assert.That(labels[0], Is.Not.Null);
        Assert.That(labels[2], Is.EqualTo(labels[0]).Using<ICilLabel>((a, b) =>
            ReferenceEquals(((CilInstructionLabel)a).Instruction, ((CilInstructionLabel)b).Instruction)));
    }
}
