using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.OutputFormats;
using Instruction = Cpp2IL.Core.ISIL.Instruction;
using IsilRegister = Cpp2IL.Core.ISIL.Register;

namespace Cpp2IL.Core.Tests.Analysis;

public class Stage3ReconstructorTests
{
    private static ApplicationAnalysisContext LoadFreshGame()
    {
        Cpp2IlApi.ResetInternalState();
        return TestGameLoader.LoadSimple2019Game();
    }

    private static Block BlockOf(ISILControlFlowGraph cfg, Instruction ins)
        => cfg.Blocks.First(b => b.Instructions.Contains(ins));

    [Test]
    public void StackAnalyzer_HandlesOver2500SequentialBlocks_WithoutKeyNotFoundOrLimit()
    {
        var appContext = LoadFreshGame();
        var caller = new InjectedMethodAnalysisContext(
            appContext.SystemTypes.SystemObjectType,
            "LongSequentialChain",
            appContext.SystemTypes.SystemVoidType,
            MethodAttributes.Public | MethodAttributes.Static,
            []);

        const int blockCount = 2600;
        var instructions = new List<Instruction>(blockCount * 2 + 1);
        var rax = new IsilRegister(null, "rax");
        var jumpsToFix = new List<(Instruction Jump, int TargetIdx)>();

        var idx = 0;
        for (var b = 0; b < blockCount; b++)
        {
            var mov = new Instruction(idx++, OpCode.Move, rax, b);
            var jmp = new Instruction(idx++, OpCode.Jump, 0);
            instructions.Add(mov);
            instructions.Add(jmp);
            jumpsToFix.Add((jmp, instructions.Count)); // points to start of next block (or Return)
        }

        var ret = new Instruction(idx, OpCode.Return);
        instructions.Add(ret);

        foreach (var (jump, targetIdx) in jumpsToFix)
            jump.Operands[0] = instructions[targetIdx];

        caller.ControlFlowGraph = new ISILControlFlowGraph(instructions);
        caller.Locals = [];
        caller.ParameterLocals = [];
        caller.AnalysisWarnings = [];

        Assert.DoesNotThrow(() => StackAnalyzer.Analyze(caller));
        Assert.That(caller.ControlFlowGraph!.Blocks.Count, Is.GreaterThanOrEqualTo(1));
    }

    [Test]
    public void DominatorInfo_HandlesDiamondLoop()
    {
        var flag = new LocalVariable("flag", new IsilRegister(null, "t0"));
        var cond = new IsilRegister(null, "rcx");

        // Entry -> Header (i1: cond jump to Else or fallthrough to Then)
        // Then (i2: Move, i2Jump -> Join)
        // Else (i3: Move -> Join)
        // Join (i4: CheckEqual, i5: cond jump back to Header; else Return i6)
        var i0 = new Instruction(0, OpCode.Move, flag, 1);
        var i1 = new Instruction(1, OpCode.ConditionalJump, 0, cond);
        var i2 = new Instruction(2, OpCode.Move, flag, 2);
        var i2Jump = new Instruction(3, OpCode.Jump, 0);
        var i3 = new Instruction(4, OpCode.Move, flag, 3);
        var i4 = new Instruction(5, OpCode.CheckEqual, flag, flag, 0);
        var i5 = new Instruction(6, OpCode.ConditionalJump, 0, flag);
        var i6 = new Instruction(7, OpCode.Return);

        i1.Operands[0] = i3;     // branch to Else on true, fallthrough to Then (i2)
        i2Jump.Operands[0] = i4; // Then jumps to Join
        i5.Operands[0] = i1;     // Join loops back to Header (i1)

        var cfg = new ISILControlFlowGraph([i0, i1, i2, i2Jump, i3, i4, i5, i6]);
        var dom = new DominatorInfo(cfg);

        var entryBlock = cfg.EntryBlock;
        var exitBlock = cfg.ExitBlock;
        var headerBlock = BlockOf(cfg, i1);
        var thenBlock = BlockOf(cfg, i2);
        var elseBlock = BlockOf(cfg, i3);
        var joinBlock = BlockOf(cfg, i4);

        Assert.Multiple(() =>
        {
            Assert.That(dom.ImmediateDominators[entryBlock], Is.Null);
            Assert.That(dom.ImmediateDominators[headerBlock], Is.SameAs(BlockOf(cfg, i0)));
            Assert.That(dom.ImmediateDominators[thenBlock], Is.SameAs(headerBlock));
            Assert.That(dom.ImmediateDominators[elseBlock], Is.SameAs(headerBlock));
            Assert.That(dom.ImmediateDominators[joinBlock], Is.SameAs(headerBlock));
            Assert.That(dom.ImmediateDominators[exitBlock], Is.SameAs(BlockOf(cfg, i6)));

            Assert.That(dom.Dominates(headerBlock, joinBlock), Is.True);
            Assert.That(dom.Dominates(thenBlock, joinBlock), Is.False);
            Assert.That(dom.Dominates(elseBlock, joinBlock), Is.False);
            Assert.That(dom.Dominates(entryBlock, exitBlock), Is.True);

            Assert.That(dom.DominanceFrontier[thenBlock], Does.Contain(joinBlock));
            Assert.That(dom.DominanceFrontier[elseBlock], Does.Contain(joinBlock));
            Assert.That(dom.ImmediatePostDominators[headerBlock], Is.SameAs(joinBlock));
            Assert.That(dom.ImmediatePostDominators[thenBlock], Is.SameAs(joinBlock));
            Assert.That(dom.ImmediatePostDominators[elseBlock], Is.SameAs(joinBlock));
        });
    }

    [Test]
    public void DeadCodeEliminator_EliminatesLongDeadChainInSingleRun()
    {
        var x = new LocalVariable("x", new IsilRegister(null, "x"));
        var instructions = new List<Instruction> { new(0, OpCode.Move, x, 42) };

        LocalVariable prev = x;
        for (var i = 1; i <= 200; i++)
        {
            var next = new LocalVariable($"dead_{i}", new IsilRegister(null, $"t{i}"));
            instructions.Add(new Instruction(i, OpCode.Add, next, prev, 1));
            prev = next;
        }

        instructions.Add(new Instruction(201, OpCode.Return, x));

        var graph = new ISILControlFlowGraph(instructions);
        DeadCodeEliminator.Run(graph);

        var remaining = graph.Blocks
            .SelectMany(b => b.Instructions)
            .Where(ins => ins.OpCode != OpCode.Nop)
            .ToList();

        Assert.That(remaining.Count, Is.EqualTo(2));
        Assert.That(remaining[0].OpCode, Is.EqualTo(OpCode.Move));
        Assert.That(remaining[1].OpCode, Is.EqualTo(OpCode.Return));
    }

    [Test]
    public void CSharpOutput_ForwardsCtorArgs_OnNewobjFollowedByCallVoidCtor()
    {
        var appContext = LoadFreshGame();
        var systemObject = appContext.SystemTypes.SystemObjectType;
        var systemVoid = appContext.SystemTypes.SystemVoidType;
        var systemSingle = appContext.SystemTypes.SystemSingleType;

        var waitType = new InjectedTypeAnalysisContext(
            appContext.Assemblies[0],
            "UnityEngine",
            "WaitForSeconds",
            systemObject,
            TypeAttributes.Public);

        var ctor = new InjectedMethodAnalysisContext(
            waitType,
            ".ctor",
            systemVoid,
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            [systemSingle]);

        var caller = new InjectedMethodAnalysisContext(
            systemObject,
            "CreateWait",
            waitType,
            MethodAttributes.Public | MethodAttributes.Static,
            []);

        var objLocal = new LocalVariable("wfs", new IsilRegister(null, "rax")) { Type = waitType };
        var retLocal = new LocalVariable("ret", new IsilRegister(null, "rax")) { Type = waitType, IsReturn = true };
        var methodInfoLocal = new LocalVariable("mi", new IsilRegister(null, "r8")) { IsMethodInfo = true };

        var i0 = new Instruction(0, OpCode.Newobj, objLocal, waitType);
        var i1 = new Instruction(1, OpCode.CallVoid, ctor, objLocal, 0.25f, methodInfoLocal);
        var i2 = new Instruction(2, OpCode.Return, objLocal);

        var cfg = new ISILControlFlowGraph([i0, i1, i2]);
        // Force a block split between Newobj and CallVoid .ctor (matching real ISIL call/newobj blocks).
        var block0 = BlockOf(cfg, i0);
        if (block0.Instructions.Contains(i1))
        {
            var splitBlock = new Block { ID = 99, BlockType = BlockType.Call };
            block0.Instructions.Remove(i1);
            block0.Instructions.Remove(i2);
            splitBlock.Instructions.Add(i1);
            splitBlock.Instructions.Add(i2);
            splitBlock.Successors.AddRange(block0.Successors);
            foreach (var succ in block0.Successors)
            {
                var idx = succ.Predecessors.IndexOf(block0);
                if (idx >= 0) succ.Predecessors[idx] = splitBlock;
            }
            block0.Successors.Clear();
            block0.Successors.Add(splitBlock);
            splitBlock.Predecessors.Add(block0);
            cfg.Blocks.Add(splitBlock);
        }

        caller.ControlFlowGraph = cfg;
        caller.Locals = [objLocal, retLocal, methodInfoLocal];
        caller.ParameterLocals = [];
        caller.AnalysisWarnings = [];

        var output = CSharpSourceOutputFormat.RenderMethodBodyForTest(caller);

        Assert.Multiple(() =>
        {
            Assert.That(output, Does.Contain("new WaitForSeconds(0.25f)"));
            Assert.That(output, Does.Not.Contain("..ctor"));
            Assert.That(output, Does.Not.Contain(".ctor("));
        });
    }

    [Test]
    public void AnnotatedIrOutput_ExportsLocalsSwitchCfgIpdomAndCallSignatures()
    {
        var appContext = LoadFreshGame();
        var systemObject = appContext.SystemTypes.SystemObjectType;
        var systemVoid = appContext.SystemTypes.SystemVoidType;
        var systemInt = appContext.SystemTypes.SystemInt32Type;
        var systemString = appContext.SystemTypes.SystemStringType;

        var callee = new InjectedMethodAnalysisContext(
            systemObject,
            "ApplyText",
            systemVoid,
            MethodAttributes.Public | MethodAttributes.Static,
            [systemString, systemInt]);

        var caller = new InjectedMethodAnalysisContext(
            systemObject,
            "DispatchCase",
            systemVoid,
            MethodAttributes.Public | MethodAttributes.Static,
            [systemInt]);

        var idxLocal = new LocalVariable("idx", new IsilRegister(null, "rcx")) { Type = systemInt };
        var targetReg = new IsilRegister(null, "rax");

        var i0 = new Instruction(0, OpCode.Move, idxLocal, idxLocal);
        var i2 = new Instruction(2, OpCode.CallVoid, callee, "CaseZero", 0);
        var i3 = new Instruction(3, OpCode.Return);
        var i4 = new Instruction(4, OpCode.CallVoid, callee, "CaseOne", 1);
        var i5 = new Instruction(5, OpCode.Return);

        var jt = new SwitchJumpTable
        {
            TableAddress = 0x180100000,
            CaseOffset = 0,
            DefaultTargetAddress = 0x180002000,
            DefaultTarget = i4
        };
        jt.Targets.Add(i2);
        jt.Targets.Add(i4);

        var i1 = new Instruction(1, OpCode.IndirectJump, targetReg, jt);
        var cfg = new ISILControlFlowGraph([i0, i1, i2, i3, i4, i5]);

        caller.ControlFlowGraph = cfg;
        caller.Locals = [idxLocal];
        caller.ParameterLocals = [idxLocal];
        caller.AnalysisWarnings = [];

        var output = AnnotatedIrOutputFormat.RenderMethodForTest(caller);

        Assert.Multiple(() =>
        {
            Assert.That(output, Does.Contain("// Method:"));
            Assert.That(output, Does.Contain("//   Locals: idx:int"));
            Assert.That(output, Does.Contain("//   SwitchTable @0x180100000"));
            Assert.That(output, Does.Contain("[0->Block_"));
            Assert.That(output, Does.Contain("default->Block_"));
            Assert.That(output, Does.Contain("ipdom:"));
            Assert.That(output, Does.Contain("\"CaseZero\""));
            Assert.That(output, Does.Contain("object::ApplyText(string, int)->void(\"CaseZero\", 0)"));
        });
    }
}
