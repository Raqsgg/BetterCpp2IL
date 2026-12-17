using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BinaryPrimitives = System.Buffers.Binary.BinaryPrimitives;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.OutputFormats;
using Iced.Intel;
using LibCpp2IL;
using StableNameDotNet.Providers;
using static Iced.Intel.AssemblerRegisters;
using Instruction = Cpp2IL.Core.ISIL.Instruction;
using IsilRegister = Cpp2IL.Core.ISIL.Register;

namespace Cpp2IL.Core.Tests.Analysis;

public class Stage2ReconstructorTests
{
    private sealed class MinimalX64Binary : Il2CppBinary
    {
        private readonly byte[] _raw;
        private readonly ulong _imageBase;
        private readonly ulong _codeStartVa;

        public MinimalX64Binary(byte[] raw, ulong imageBase, ulong codeStartVa)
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

        public override long MapVirtualAddressToRaw(ulong uiAddr, bool throwOnError = true) =>
            uiAddr >= _codeStartVa && uiAddr < _codeStartVa + (ulong)_raw.Length
                ? (long)(uiAddr - _codeStartVa)
                : VirtToRawInvalidOutOfBounds;

        public override ulong MapRawAddressToVirtual(uint offset, bool throwOnError = true) => _codeStartVa + offset;
        public override ulong GetRva(ulong pointer) => pointer - _imageBase;
        public override ReadOnlySpan<byte> GetRawBinaryContent() => _raw;
        public override ulong GetVirtualAddressOfExportedFunctionByName(string toFind) => 0;
        public override ReadOnlySpan<byte> GetEntirePrimaryExecutableSection() => _raw;
        public override ulong GetVirtualAddressOfPrimaryExecutableSection() => _codeStartVa;
    }

    private sealed class SyntheticSetterMethodContext(
        TypeAnalysisContext declaringType,
        string name,
        TypeAnalysisContext returnType,
        MethodAttributes attributes,
        TypeAnalysisContext[] parameters)
        : InjectedMethodAnalysisContext(declaringType, name, returnType, attributes, parameters), IMethodInfoProvider
    {
        MethodSemantics IMethodInfoProvider.MethodSemantics => MethodSemantics.Setter;
    }

    private sealed class SyntheticX64MethodContext : InjectedMethodAnalysisContext
    {
        private readonly ulong _va;

        public SyntheticX64MethodContext(
            TypeAnalysisContext declaringType,
            string name,
            TypeAnalysisContext returnType,
            MethodAttributes attributes,
            TypeAnalysisContext[] parameters,
            byte[] bytes,
            ulong va)
            : base(declaringType, name, returnType, attributes, parameters)
        {
            RawBytes = new BinarySlice(bytes);
            _va = va;
        }

        public override ulong UnderlyingPointer => _va;
    }

    private static ApplicationAnalysisContext LoadFreshGame()
    {
        Cpp2IlApi.ResetInternalState();
        return TestGameLoader.LoadSimple2019Game();
    }

    [Test]
    public void ChainedSubAndDec_UpdateFlags_AndRecoverDistinctBranchConditions()
    {
        const ulong methodVa = 0x180004000;

        var asm = new Assembler(64);
        var l0 = asm.CreateLabel("c0");
        var l1 = asm.CreateLabel("c1");
        var l2 = asm.CreateLabel("c2");

        asm.test(edx, edx);
        asm.je(l0);
        asm.sub(edx, 1);
        asm.je(l1);
        asm.dec(edx);
        asm.je(l2);
        asm.mov(eax, 99);
        asm.ret();

        asm.Label(ref l0);
        asm.mov(eax, 10);
        asm.ret();

        asm.Label(ref l1);
        asm.mov(eax, 20);
        asm.ret();

        asm.Label(ref l2);
        asm.mov(eax, 30);
        asm.ret();

        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), methodVa);
        var bytes = ms.ToArray();

        // Build an isolated minimal app context using the loaded game model.
        var appContext = LoadFreshGame();
        var ctx = new SyntheticX64MethodContext(
            appContext.SystemTypes.SystemObjectType,
            "ChainedSub",
            appContext.SystemTypes.SystemInt32Type,
            MethodAttributes.Public | MethodAttributes.Static,
            [appContext.SystemTypes.SystemInt32Type],
            bytes,
            methodVa);

        // Verify flags are updated after sub & dec via X86InstructionSet + SSA + FlagConditionRecovery.
        var iset = new X86InstructionSet();
        ctx.ConvertedIsil = iset.GetIsilFromMethod(ctx);

        var zfWrites = ctx.ConvertedIsil.Count(i =>
            i.Destination is IsilRegister r && r.Name == "ZF");
        Assert.That(zfWrites, Is.EqualTo(3), "test, sub, and dec must each write ZF");

        ctx.ControlFlowGraph = new ISILControlFlowGraph(ctx.ConvertedIsil);
        ctx.ParameterOperands = [new IsilRegister(null, "rdx")];
        ctx.DominatorInfo = new DominatorInfo(ctx.ControlFlowGraph);
        SsaForm.Build(ctx);
        LocalVariables.CreateAll(ctx);
        FlagConditionRecovery.Run(ctx);
        DeadCodeEliminator.Run(ctx);

        var checkEquals = ctx.ControlFlowGraph.Instructions
            .Where(i => i.OpCode == OpCode.CheckEqual)
            .ToList();
        Assert.That(checkEquals, Has.Count.EqualTo(3));
        Assert.That(checkEquals[0].Operands[2], Is.EqualTo(0));
        Assert.That(checkEquals[1].Operands[2], Is.EqualTo(1));
        Assert.That(checkEquals[2].Operands[2], Is.EqualTo(1));
    }

    [Test]
    public void X86JumpTableResolver_SkipsHoistedImageBaseLea_WhenOverwrittenBeforeCall()
    {
        const ulong imageBase = 0x180000000;

        var asm = new Assembler(64);
        var lblImageBase = asm.CreateLabel("image_base");
        var lblMethod = asm.CreateLabel("method_start");
        var lblCase0 = asm.CreateLabel("case0");
        var lblCase1 = asm.CreateLabel("case1");
        var lblMerge = asm.CreateLabel("merge");
        var lblDefault = asm.CreateLabel("default");
        var lblRaise = asm.CreateLabel("raise");
        var lblTable = asm.CreateLabel("table");

        asm.Label(ref lblImageBase);
        asm.int3();
        asm.int3();
        asm.int3();
        asm.int3();

        asm.Label(ref lblMethod);
        asm.cmp(edi, 1);
        asm.ja(lblDefault);
        asm.lea(rdx, __[lblImageBase]);
        var leaIndex = asm.Instructions.Count - 1;
        asm.mov(ecx, __[rdx + rdi * 4 + 0x12345678]);
        asm.add(rcx, rdx);
        asm.jmp(rcx);

        asm.Label(ref lblCase0);
        asm.mov(rcx, 10);
        asm.jmp(lblMerge);

        asm.Label(ref lblCase1);
        asm.mov(rcx, 20);
        asm.jmp(lblMerge);

        asm.Label(ref lblMerge);
        asm.test(rcx, rcx);
        asm.je(lblRaise);
        asm.mov(dl, 1);
        asm.call(imageBase + 0x900);

        asm.Label(ref lblDefault);
        asm.ret();

        asm.Label(ref lblRaise);
        asm.call(imageBase + 0x800);
        asm.int3();

        asm.Label(ref lblTable);
        asm.dd(0, 0);

        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), imageBase);
        var fullBytes = ms.ToArray();

        ulong IpOf(Label label)
        {
            var dec = Decoder.Create(64, new ByteArrayCodeReader(fullBytes));
            dec.IP = imageBase;
            var idx = 0;
            while (dec.IP < imageBase + (ulong)fullBytes.Length)
            {
                var ip = dec.IP;
                if (idx == label.InstructionIndex) return ip;
                dec.Decode(out _);
                idx++;
            }
            throw new InvalidOperationException();
        }

        ulong IpAt(int instructionIndex)
        {
            var dec = Decoder.Create(64, new ByteArrayCodeReader(fullBytes));
            dec.IP = imageBase;
            for (var idx = 0; dec.IP < imageBase + (ulong)fullBytes.Length; idx++)
            {
                var ip = dec.IP;
                if (idx == instructionIndex) return ip;
                dec.Decode(out _);
            }
            throw new InvalidOperationException();
        }

        var methodVa = IpOf(lblMethod);
        var tableVa = IpOf(lblTable);
        var c0 = IpOf(lblCase0);
        var c1 = IpOf(lblCase1);
        var leaVa = IpAt(leaIndex);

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
        BinaryPrimitives.WriteUInt32LittleEndian(fullBytes.AsSpan(tableOffset + 0, 4), (uint)(c0 - imageBase));
        BinaryPrimitives.WriteUInt32LittleEndian(fullBytes.AsSpan(tableOffset + 4, 4), (uint)(c1 - imageBase));

        var methodBytes = fullBytes.AsSpan((int)(methodVa - imageBase)).ToArray();
        var binary = new MinimalX64Binary(methodBytes, imageBase, methodVa);
        var decoded = X86JumpTableResolver.DecodeBytes(methodBytes, methodVa, binary, imageBase);

        Assert.That(decoded.SkippedArithmeticIps, Contains.Item(leaVa));
    }

    [Test]
    public void LocalVariables_DoesNotPoisonUnrelatedBranchThroughThrowPhi()
    {
        var appContext = LoadFreshGame();
        var systemObject = appContext.SystemTypes.SystemObjectType;
        var typeA = appContext.SystemTypes.SystemStringType;
        var typeB = appContext.SystemTypes.SystemInt32Type;

        var cond = new LocalVariable("flag", new IsilRegister(null, "rax")) { Type = appContext.SystemTypes.SystemBooleanType };
        var rdxA = new LocalVariable("rdx_a", new IsilRegister(null, "rdx", 1)) { Type = typeA };
        var rdxB = new LocalVariable("rdx_b", new IsilRegister(null, "rdx", 2)); // initially untyped before Move rdx_b, "hello" or typed in forward pass
        var rdxPhi = new LocalVariable("rdx_phi", new IsilRegister(null, "rdx", 3));
        var strTarget = new LocalVariable("str_val", new IsilRegister(null, "rcx")) { Type = typeB };

        // Block 0: if (cond) goto Throw else goto B1
        var checkNullA = new Instruction(0, OpCode.ConditionalJump, 0, cond);
        // Block 1 (throws, placed early in block list!): Phi(rdxPhi, rdxA, rdxB); call raise; interrupt
        var throwPhi = new Instruction(1, OpCode.Phi, rdxPhi, rdxA, rdxB);
        var throwCall = new Instruction(2, OpCode.CallVoid, 0x180464370UL, rdxPhi);
        var throwInt = new Instruction(3, OpCode.Interrupt);
        // Block 2 (branch B): Move rdxB, strTarget (which is Int32); if (cond) goto Throw else Return
        var moveB = new Instruction(4, OpCode.Move, rdxB, strTarget);
        var checkNullB = new Instruction(5, OpCode.ConditionalJump, 0, cond);
        var ret = new Instruction(6, OpCode.Return);

        checkNullA.Operands[0] = throwPhi;
        checkNullB.Operands[0] = throwPhi;

        var cfg = new ISILControlFlowGraph([checkNullA, moveB, checkNullB, ret, throwPhi, throwCall, throwInt]);
        var caller = new InjectedMethodAnalysisContext(
            systemObject,
            "PhiTest",
            appContext.SystemTypes.SystemVoidType,
            MethodAttributes.Public | MethodAttributes.Static,
            []);
        caller.ControlFlowGraph = cfg;
        caller.Locals = [cond, rdxA, rdxB, rdxPhi, strTarget];
        caller.ParameterLocals = [];
        caller.AnalysisWarnings = [];

        LocalVariables.ResolveTypesAndFields(caller);

        Assert.That(rdxA.Type, Is.SameAs(typeA));
        Assert.That(rdxB.Type, Is.SameAs(typeB), "Throw block Phi must not poison rdx_b with rdx_a's type before forward Move typing runs");
    }

    [Test]
    public void CSharpOutput_HandlesStaticCallsSetters_InstanceReceivers_TriangleIf_AndGuardTrampoline()
    {
        var appContext = LoadFreshGame();
        var systemObject = appContext.SystemTypes.SystemObjectType;
        var systemVoid = appContext.SystemTypes.SystemVoidType;
        var systemInt = appContext.SystemTypes.SystemInt32Type;
        var systemString = appContext.SystemTypes.SystemStringType;
        var systemBool = appContext.SystemTypes.SystemBooleanType;

        var caller = new InjectedMethodAnalysisContext(
            systemObject,
            "TestCaller",
            systemVoid,
            MethodAttributes.Public | MethodAttributes.Static,
            [systemInt, systemObject]);

        var staticCreate = new InjectedMethodAnalysisContext(
            systemObject,
            "CreateLocale",
            systemString,
            MethodAttributes.Public | MethodAttributes.Static,
            [systemString]);

        var staticSetter = new SyntheticSetterMethodContext(
            systemObject,
            "set_SelectedLocale",
            systemVoid,
            MethodAttributes.Public | MethodAttributes.Static,
            [systemString]);

        var instanceMethod = new InjectedMethodAnalysisContext(
            systemObject,
            "SetActive",
            systemVoid,
            MethodAttributes.Public,
            [systemBool]);

        var instanceNoArg = new InjectedMethodAnalysisContext(
            systemObject,
            "AfterIfCall",
            systemVoid,
            MethodAttributes.Public,
            []);

        var iLocal = new LocalVariable("i", new IsilRegister(null, "rdx")) { Type = systemInt };
        var objLocal = new LocalVariable("gameObj", new IsilRegister(null, "rbx")) { Type = systemObject };
        var localeLocal = new LocalVariable("loc", new IsilRegister(null, "rax")) { Type = systemString };
        var methodInfoLocal = new LocalVariable("methodInfo", new IsilRegister(null, "r8")) { IsMethodInfo = true };
        var cmp1 = new LocalVariable("c1", new IsilRegister(null, "t1")) { Type = systemBool };
        var cmp2 = new LocalVariable("c2", new IsilRegister(null, "t2")) { Type = systemBool };

        // 1. Metadata guard jump trampoline targeting static CreateLocale("ja") + SelectedLocale = loc
        // 2. Triangle if (objLocal != null) objLocal.SetActive(false); followed unconditionally by objLocal.AfterIfCall()
        var i0 = new Instruction(0, OpCode.CheckEqual, cmp1, iLocal, 0);
        var i1 = new Instruction(1, OpCode.ConditionalJump, 0, cmp1);
        var i2 = new Instruction(2, OpCode.CheckEqual, cmp2, objLocal, 0);
        var i3 = new Instruction(3, OpCode.ConditionalJump, 0, cmp2);
        var i4 = new Instruction(4, OpCode.CallVoid, instanceMethod, objLocal, 0, methodInfoLocal);
        var i5 = new Instruction(5, OpCode.CallVoid, instanceNoArg, objLocal, 0);
        var i6 = new Instruction(6, OpCode.Return);
        // Trampoline block: empty Jump -> i8
        var i7 = new Instruction(7, OpCode.Jump, 0);
        var i8 = new Instruction(8, OpCode.Call, staticCreate, localeLocal, "ja", 0);
        var i9 = new Instruction(9, OpCode.CallVoid, staticSetter, localeLocal, 0);
        var i10 = new Instruction(10, OpCode.Return);

        i1.Operands[0] = i7; // if (i == 0) jump to trampoline
        i7.Operands[0] = i8; // trampoline -> CreateLocale("ja")
        i3.Operands[0] = i5; // if (objLocal == null) skip SetActive straight to AfterIfCall (triangle if!)

        caller.ControlFlowGraph = new ISILControlFlowGraph([i0, i1, i2, i3, i4, i5, i6, i7, i8, i9, i10]);
        caller.Locals = [iLocal, objLocal, localeLocal, methodInfoLocal, cmp1, cmp2];
        caller.ParameterLocals = [iLocal, objLocal];
        caller.AnalysisWarnings = [];

        var output = CSharpSourceOutputFormat.RenderMethodBodyForTest(caller);

        Assert.Multiple(() =>
        {
            Assert.That(output, Does.Contain("CreateLocale(\"ja\")"));
            Assert.That(output, Does.Contain(".SelectedLocale = "));
            Assert.That(output, Does.Not.Contain("SelectedLocale = 0;"));
            Assert.That(output, Does.Contain(".SetActive(0);"));
            Assert.That(output, Does.Not.Contain(".SetActive(0, 0)"));
            Assert.That(output, Does.Contain(".AfterIfCall();"));
        });

        // Verify AfterIfCall is emitted AFTER the closing brace of the SetActive triangle-if block.
        var setActiveIdx = output.IndexOf(".SetActive(0);", StringComparison.Ordinal);
        var closeBraceAfterSetActive = output.IndexOf('}', setActiveIdx);
        var afterIfIdx = output.IndexOf(".AfterIfCall();", StringComparison.Ordinal);
        Assert.That(closeBraceAfterSetActive, Is.GreaterThan(setActiveIdx));
        Assert.That(afterIfIdx, Is.GreaterThan(closeBraceAfterSetActive),
            "Triangle-if continuation AfterIfCall() must appear outside the if block");
    }
}
