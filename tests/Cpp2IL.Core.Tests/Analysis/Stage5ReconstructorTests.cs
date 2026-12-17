using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.CodeDom.Compiler;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.Utils;
using Instruction = Cpp2IL.Core.ISIL.Instruction;
using IsilRegister = Cpp2IL.Core.ISIL.Register;

namespace Cpp2IL.Core.Tests.Analysis;

public class Stage5ReconstructorTests
{
    private static ApplicationAnalysisContext LoadFreshGame()
    {
        Cpp2IlApi.ResetInternalState();
        return TestGameLoader.LoadSimple2019Game();
    }

    private static Block BlockOf(ISILControlFlowGraph cfg, Instruction ins)
        => cfg.Blocks.First(b => b.Instructions.Contains(ins));

    [Test]
    public void MetadataInitGuardRemover_RemovesRuntimeClassInitExportGuard_WithoutExternalFlagStore()
    {
        var appContext = LoadFreshGame();
        var runtimeClass = new RuntimeClassTypeAnalysisContext(
            appContext.SystemTypes.SystemObjectType,
            appContext.SystemTypes.SystemObjectType.DeclaringAssembly);
        var typeLocal = new LocalVariable("t", new IsilRegister(null, "rax")) { Type = runtimeClass };
        var flagLocal = new LocalVariable("flag", new IsilRegister(null, "rcx")) { Type = appContext.SystemTypes.SystemBooleanType };
        var retLocal = new LocalVariable("ret", new IsilRegister(null, "rax")) { Type = appContext.SystemTypes.SystemInt32Type };

        var guardCheck = new Instruction(0, OpCode.CheckNotEqual, flagLocal, new MemoryOperand(baseRegister: typeLocal, addend: 0xE0), 0);
        var branch = new Instruction(1, OpCode.ConditionalJump, 0, flagLocal);
        var initCall = new Instruction(2, OpCode.Call, "il2cpp_runtime_class_init_export", new LocalVariable("tmp", new IsilRegister(null, "rax")), typeLocal, 0);
        var jumpMerge = new Instruction(3, OpCode.Jump, 0);
        var mergeMove = new Instruction(4, OpCode.Move, retLocal, 42);
        var mergeRet = new Instruction(5, OpCode.Return, retLocal);

        branch.Operands[0] = mergeMove;
        jumpMerge.Operands[0] = mergeMove;

        var cfg = new ISILControlFlowGraph([guardCheck, branch, initCall, jumpMerge, mergeMove, mergeRet]);
        var initBlock = BlockOf(cfg, initCall);

        MetadataInitGuardRemover.Run(cfg);

        Assert.Multiple(() =>
        {
            Assert.That(cfg.Blocks, Does.Not.Contain(initBlock), "runtime_class_init_export init block should be excised");
            var remaining = cfg.Instructions;
            Assert.That(remaining.Any(i => i.OpCode == OpCode.Call), Is.False, "guard call should be removed");
            Assert.That(remaining.Any(i => i.OpCode == OpCode.CheckNotEqual), Is.False, "dead guard condition check should be removed");
            Assert.That(remaining.Any(i => i.OpCode == OpCode.Return), Is.True);
        });
    }

    [Test]
    public void CsFileUtils_PreservesGenericArguments_DeduplicatesInterfaces_AndSanitizesCompilerNames()
    {
        var appContext = LoadFreshGame();
        var strType = appContext.SystemTypes.SystemStringType;
        var intType = appContext.SystemTypes.SystemInt32Type;
        var listDef = appContext.Assemblies
            .SelectMany(a => a.TopLevelTypes)
            .FirstOrDefault(t => t.FullName == "System.Collections.Generic.List`1");
        var dictDef = appContext.Assemblies
            .SelectMany(a => a.TopLevelTypes)
            .FirstOrDefault(t => t.FullName == "System.Collections.Generic.Dictionary`2");

        Assert.Multiple(() =>
        {
            if (listDef != null)
            {
                var listStr = listDef.MakeGenericInstanceType(strType);
                Assert.That(CsFileUtils.GetTypeName(listStr), Is.EqualTo("List<string>"));
            }

            if (dictDef != null)
            {
                var dictStrInt = dictDef.MakeGenericInstanceType(strType, intType);
                Assert.That(CsFileUtils.GetTypeName(dictStrInt), Is.EqualTo("Dictionary<string, int>"));
            }

            Assert.That(CsFileUtils.SanitizeIdentifier("<>c"), Is.EqualTo("__c"));
            Assert.That(CsFileUtils.SanitizeIdentifier("<Awake_Corou>d__12"), Is.EqualTo("_Awake_Corou_d__12"));
            Assert.That(CsFileUtils.SanitizeIdentifier("<LastDateTime>k__BackingField"), Is.EqualTo("_LastDateTime_k__BackingField"));
            Assert.That(CsFileUtils.SanitizeIdentifier("object"), Is.EqualTo("@object"));
            Assert.That(CsFileUtils.IsExplicitInterfaceMemberName("System.IDisposable.Dispose"), Is.True);
            Assert.That(CsFileUtils.IsExplicitInterfaceMemberName(".ctor"), Is.False);
        });

        var mainAsm = appContext.Assemblies.First(a => a.Name != "mscorlib");
        var outerType = mainAsm.InjectType("TestNs", "<Corou>d__5", appContext.SystemTypes.SystemObjectType, TypeAttributes.NestedPrivate | TypeAttributes.Sealed);
        var ienum = appContext.Assemblies.SelectMany(a => a.TopLevelTypes).First(t => t.FullName == "System.Collections.IEnumerator");
        outerType.InterfaceContexts.Add(ienum);
        outerType.InterfaceContexts.Add(ienum); // duplicate

        using var sw = new StringWriter();
        using var tw = new IndentedTextWriter(sw, "\t");
        CsFileUtils.WriteInheritanceInfo(outerType, tw);
        var inheritStr = sw.ToString();
        Assert.That(inheritStr, Is.EqualTo(" : IEnumerator"));

        var moveNext = new InjectedMethodAnalysisContext(outerType, "MoveNext", appContext.SystemTypes.SystemBooleanType, MethodAttributes.Private, []);
        var explicitDispose = new InjectedMethodAnalysisContext(outerType, "System.IDisposable.Dispose", appContext.SystemTypes.SystemVoidType, MethodAttributes.Private | MethodAttributes.Final | MethodAttributes.Virtual, []);

        Assert.Multiple(() =>
        {
            Assert.That(CsFileUtils.GetKeyWordsForMethod(moveNext), Is.EqualTo("public"));
            Assert.That(CsFileUtils.GetKeyWordsForMethod(explicitDispose), Is.EqualTo(string.Empty));
        });
    }

    [Test]
    public void CSharpOutput_DeclaresUsedLocals_FormatsBoolReturns_ArrayLength_AndUnresolvedSafety()
    {
        var appContext = LoadFreshGame();
        var systemBool = appContext.SystemTypes.SystemBooleanType;
        var systemInt = appContext.SystemTypes.SystemInt32Type;
        var systemStr = appContext.SystemTypes.SystemStringType;
        var arrType = new SzArrayTypeAnalysisContext(systemStr);

        var caller = new InjectedMethodAnalysisContext(
            appContext.SystemTypes.SystemObjectType,
            "CheckAndCount",
            systemBool,
            MethodAttributes.Public | MethodAttributes.Static,
            [arrType]);

        var arrParam = new LocalVariable("arr", new IsilRegister(null, "rcx")) { Type = arrType };
        var lenLocal = new LocalVariable("len", new IsilRegister(null, "rax")) { Type = systemInt };
        var flagLocal = new LocalVariable("cmp", new IsilRegister(null, "rdx")) { Type = systemBool };
        var methodInfoLocal = new LocalVariable("mi", new IsilRegister(null, "r8")) { IsMethodInfo = true };

        var i0 = new Instruction(0, OpCode.Move, new MemoryOperand(addend: 0x183001004), 1);
        var i1 = new Instruction(1, OpCode.Move, lenLocal, new MemoryOperand(baseRegister: arrParam, addend: 0x18));
        var i2 = new Instruction(2, OpCode.CheckGreater, flagLocal, lenLocal, 0);
        var i3 = new Instruction(3, OpCode.ConditionalJump, 0, flagLocal);
        var i4 = new Instruction(4, OpCode.Return, 1);
        var i5 = new Instruction(5, OpCode.Return, 0);

        i3.Operands[0] = i5;

        caller.ControlFlowGraph = new ISILControlFlowGraph([i0, i1, i2, i3, i4, i5]);
        caller.Locals = [arrParam, lenLocal, flagLocal, methodInfoLocal];
        caller.ParameterLocals = [arrParam];
        caller.AnalysisWarnings = [];

        var output = CSharpSourceOutputFormat.RenderMethodBodyForTest(caller);

        Assert.Multiple(() =>
        {
            Assert.That(output, Does.Contain("int num = default;"));
            Assert.That(output, Does.Contain("arr.Length"));
            Assert.That(output, Does.Contain("// unresolved-store:"));
            Assert.That(output, Does.Contain("return true;"));
            Assert.That(output, Does.Contain("return false;"));
            Assert.That(output, Does.Not.Contain("return 0;"));
            Assert.That(output, Does.Not.Contain("return 1;"));
        });
    }
}
