using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.Il2CppApiFunctions;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.OutputFormats;

/// <summary>
/// Exports an enriched post-analysis IR (<c>annotated_ir</c>) per type, combining
/// field offset layout, resolved locals/types, switch jump tables, CFG edges/IPDOM,
/// and human-annotated operands (field names, string literals, float constants,
/// and full call signatures) suitable for manual review or automated C# reconstruction.
/// </summary>
public class AnnotatedIrOutputFormat : Cpp2IlOutputFormat
{
    public override string OutputFormatId => "annotated_ir";
    public override string OutputFormatName => "Annotated IR Reconstruction";

    public static HashSet<string>? TypeFilter { get; set; }

    public override void DoOutput(ApplicationAnalysisContext context, string outputRoot)
    {
        outputRoot = Path.Combine(outputRoot, "AnnotatedIR");

        var totalTypes = 0;
        foreach (var assembly in context.Assemblies)
            totalTypes += assembly.TopLevelTypes.Count(t => t is not InjectedTypeAnalysisContext);

        Logger.InfoNewline("Exporting annotated IR...", "AnnotatedIrOutputFormat");
        Logger.InfoNewline($"  Assemblies: {context.Assemblies.Count} | Types: {totalTypes:N0}", "AnnotatedIrOutputFormat");

        var numAssemblies = context.Assemblies.Count;
        var asmIdx = 1;
        foreach (var assembly in context.Assemblies)
        {
            var assemblyNameClean = assembly.CleanAssemblyName;
            var matchingTypes = assembly.Types
                .Where(t => t is not InjectedTypeAnalysisContext && MatchesFilter(t))
                .ToList();

            if (matchingTypes.Count == 0)
            {
                asmIdx++;
                continue;
            }

            Logger.InfoNewline($"Processing assembly {asmIdx++} of {numAssemblies}: {assembly.Name} ({matchingTypes.Count} types)", "AnnotatedIrOutputFormat");

            MiscUtils.ExecuteParallel(matchingTypes, type =>
            {
                var content = RenderType(type);
                WriteTypeDump(outputRoot, type, content, assemblyNameClean);
            });
        }
    }

    public static string RenderType(TypeAnalysisContext type)
    {
        var sb = new StringBuilder();
        var baseName = type.BaseType != null ? CsFileUtils.GetTypeName(type.BaseType) : "none";
        sb.Append("// Type: ").Append(type.FullName).Append(" : ").AppendLine(baseName);

        if (type.Fields.Count > 0)
        {
            sb.AppendLine("// Fields:");
            foreach (var field in type.Fields.OrderBy(f => f.BackingData?.FieldOffset ?? long.MaxValue))
            {
                var offset = field.BackingData?.FieldOffset;
                var offsetLabel = field.IsStatic ? "static" : (offset.HasValue ? $"+0x{offset.Value:X}" : "+?");
                var fieldType = CsFileUtils.GetTypeName(field.FieldType);
                sb.Append("  [").Append(offsetLabel).Append("] ").Append(fieldType).Append(' ').Append(field.Name).AppendLine(";");
            }
        }

        sb.AppendLine();

        foreach (var method in type.Methods)
        {
            if (method is InjectedMethodAnalysisContext)
                continue;

            var sig = method.Definition?.HumanReadableSignature ?? method.FullName;
            var va = method.UnderlyingPointer;
            var rva = va == 0 ? 0 : method.Rva;
            sb.Append("// Method: ").Append(sig)
              .Append($" | VA=0x{va:X} | RVA=0x{rva:X} | Size={method.RawBytes.Length}B")
              .AppendLine();

            try
            {
                method.Analyze();
                RenderAnalyzedMethodBody(method, sb);
            }
            catch (Exception e)
            {
                sb.Append("//   [AnalyzeFailed] ").AppendLine(e.ToCollapsedString());
            }
            finally
            {
                method.ReleaseAnalysisData();
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string RenderMethodForTest(MethodAnalysisContext method)
    {
        var sb = new StringBuilder();
        var sig = method.Definition?.HumanReadableSignature ?? method.FullName;
        sb.Append("// Method: ").AppendLine(sig);
        if (method.ControlFlowGraph == null)
            method.Analyze();
        RenderAnalyzedMethodBody(method, sb);
        return sb.ToString();
    }

    private static void RenderAnalyzedMethodBody(MethodAnalysisContext method, StringBuilder sb)
    {
        if (method.AnalysisWarnings.Count > 0)
        {
            foreach (var warning in method.AnalysisWarnings)
                sb.Append("//   [Warning] ").AppendLine(warning);
        }

        var cfg = method.ControlFlowGraph;
        if (cfg == null || cfg.Blocks.Count == 0)
        {
            sb.AppendLine("//   <empty / skipped body>");
            return;
        }

        var dom = method.DominatorInfo ?? new DominatorInfo(cfg);
        var keyFuncs = method.AppContext.GetOrCreateKeyFunctionAddresses();
        var methodsByAddr = method.AppContext.MethodsByAddress;

        if (method.Locals.Count > 0)
        {
            sb.Append("//   Locals: ");
            sb.AppendJoin(", ", method.Locals.Select(l =>
            {
                var role = l.IsThis ? " [this]" : (l.IsMethodInfo ? " [methodInfo]" : (l.IsReturn ? " [ret]" : ""));
                var typeName = l.Type != null ? CsFileUtils.GetTypeName(l.Type) : "?";
                return $"{l.Name}:{typeName}{role}";
            }));
            sb.AppendLine();
        }

        var switchTables = cfg.Instructions
            .Where(i => i.OpCode == OpCode.IndirectJump && i.Operands.Count >= 2 && i.Operands[1] is SwitchJumpTable)
            .Select(i => (SwitchJumpTable)i.Operands[1])
            .Distinct()
            .ToList();

        foreach (var jt in switchTables)
        {
            var defLabel = jt.DefaultTarget is Block db ? $"Block_{db.ID}" : $"0x{jt.DefaultTargetAddress ?? 0:X}";
            sb.AppendLine($"//   SwitchTable @0x{jt.TableAddress:X}: caseOffset={jt.CaseOffset}, entries={jt.Targets.Count}, default={defLabel}");
        }

        foreach (var block in cfg.Blocks)
        {
            var preds = string.Join(", ", block.Predecessors.Select(p => $"Block_{p.ID}"));
            var succs = string.Join(", ", block.Successors.Select(s => $"Block_{s.ID}"));
            var ipdom = dom.ImmediatePostDominators.TryGetValue(block, out var pdom) && pdom != null ? $"Block_{pdom.ID}" : "none";
            sb.AppendLine($"  Block_{block.ID} [{block.BlockType}] (preds: [{preds}] | succs: [{succs}] | ipdom: {ipdom}):");

            foreach (var instr in block.Instructions)
            {
                sb.Append("    ");
                sb.Append(FormatInstruction(method, instr, keyFuncs, methodsByAddr));
                sb.AppendLine();
            }
        }
    }

    private static string FormatInstruction(
        MethodAnalysisContext method,
        Instruction instr,
        BaseKeyFunctionAddresses keyFuncs,
        Dictionary<ulong, List<MethodAnalysisContext>> methodsByAddr)
    {
        var prefix = $"[{instr.Index:D4}] {instr.OpCode,-15}";

        if (instr.OpCode == OpCode.IndirectJump && instr.Operands.Count >= 2 && instr.Operands[1] is SwitchJumpTable jt)
        {
            var idxExpr = FormatOperand(method, instr.Operands[0]);
            var arms = jt.Targets.Select((t, i) =>
            {
                var label = t is Block tb ? $"Block_{tb.ID}" : $"0x{(i < jt.TargetAddresses.Count ? jt.TargetAddresses[i] : 0):X}";
                return $"{i + jt.CaseOffset}->{label}";
            });
            var def = jt.DefaultTarget is Block dBlock ? $"Block_{dBlock.ID}" : "none";
            return $"{prefix} switch({idxExpr}) [{string.Join(", ", arms)}] default->{def}";
        }

        if (instr.OpCode is OpCode.Call or OpCode.CallVoid && instr.Operands.Count >= 1)
        {
            var isCall = instr.OpCode == OpCode.Call;
            var targetText = FormatCallTarget(instr.Operands[0], keyFuncs, methodsByAddr);
            var argsStart = isCall ? 2 : 1;
            var args = new List<string>();
            for (var i = argsStart; i < instr.Operands.Count; i++)
                args.Add(FormatOperand(method, instr.Operands[i]));

            if (isCall && instr.Operands.Count >= 2)
            {
                var dest = FormatOperand(method, instr.Operands[1]);
                return $"{prefix} {dest} = {targetText}({string.Join(", ", args)})";
            }

            return $"{prefix} {targetText}({string.Join(", ", args)})";
        }

        if (instr.Operands.Count == 0)
            return prefix;

        return $"{prefix} {string.Join(", ", instr.Operands.Select(o => FormatOperand(method, o)))}";
    }

    private static string FormatCallTarget(
        object target,
        BaseKeyFunctionAddresses keyFuncs,
        Dictionary<ulong, List<MethodAnalysisContext>> methodsByAddr)
    {
        switch (target)
        {
            case MethodAnalysisContext m:
            {
                var pTypes = string.Join(", ", m.Parameters.Select(p => CsFileUtils.GetTypeName(p.ParameterType)));
                var decl = m.DeclaringType != null ? CsFileUtils.GetTypeName(m.DeclaringType) : "?";
                var ret = CsFileUtils.GetTypeName(m.ReturnType);
                return $"{decl}::{m.Name}({pTypes})->{ret}";
            }
            case string keyName:
                return $"\"{keyName}\"";
            case ulong addr:
                if (keyFuncs.IsKeyFunctionAddress(addr))
                    return $"keyfn@0x{addr:X}";
                if (methodsByAddr.TryGetValue(addr, out var cands) && cands.Count > 0)
                {
                    var sample = cands[0];
                    var decl = sample.DeclaringType != null ? CsFileUtils.GetTypeName(sample.DeclaringType) : "?";
                    return cands.Count == 1
                        ? $"{decl}::{sample.Name}"
                        : $"cand[{cands.Count}]:{decl}::{sample.Name}@0x{addr:X}";
                }
                return $"native@0x{addr:X}";
            default:
                return target.ToString() ?? "?";
        }
    }

    private static string FormatOperand(MethodAnalysisContext method, object operand)
    {
        switch (operand)
        {
            case LocalVariable lv:
                if (lv.IsThis) return "this";
                if (lv.Type is RuntimeMethodInfoAnalysisContext rmi)
                    return $"methodof({rmi.RepresentedMethod.DeclaringType?.Name}::{rmi.RepresentedMethod.Name})";
                if (lv.Type is RuntimeClassTypeAnalysisContext rct)
                    return $"typeof({CsFileUtils.GetTypeName(rct.RepresentedType)})";
                var tName = lv.Type != null ? CsFileUtils.GetTypeName(lv.Type) : null;
                return tName != null ? $"{lv.Name}:{tName}" : lv.Name;

            case FieldReference fr:
                return $"{fr.Local.Name}.{fr.Field.Name}[+0x{fr.Offset:X}:{CsFileUtils.GetTypeName(fr.Field.FieldType)}]";

            case MemoryOperand mem:
                return FormatMemoryOperand(method, mem);

            case string s:
                return $"\"{EscapeString(s)}\"";

            case float f:
                return f.ToString("G", CultureInfo.InvariantCulture) + "f";

            case Block b:
                return $"Block_{b.ID}";

            case Instruction ins:
                return $"@{ins.Index}";

            case RuntimeMethodInfoAnalysisContext rm:
                return $"methodof({rm.RepresentedMethod.DeclaringType?.Name}::{rm.RepresentedMethod.Name})";

            case RuntimeClassTypeAnalysisContext rc:
                return $"typeof({CsFileUtils.GetTypeName(rc.RepresentedType)})";

            case TypeAnalysisContext tac:
                return $"typeof({CsFileUtils.GetTypeName(tac)})";

            case ulong ul:
                return ul <= 9 ? ul.ToString(CultureInfo.InvariantCulture) : $"0x{ul:X}";

            default:
                return operand.ToString() ?? "null";
        }
    }

    private static string FormatMemoryOperand(MethodAnalysisContext method, MemoryOperand mem)
    {
        if (mem.IsConstant)
        {
            var va = (ulong)mem.Addend;
            var str = method.AppContext.LibCpp2IlContext.GetLiteralByAddress(va);
            if (str != null)
                return $"[0x{va:X} -> \"{EscapeString(str)}\"]";

            var floatLit = TryReadFloatLiteral(method, va);
            if (floatLit != null)
                return $"[0x{va:X} -> {floatLit}]";
        }

        if (mem.Base is LocalVariable baseLv && mem.Index == null && mem.Scale == 0 && mem.Addend > 0)
        {
            var baseType = baseLv.Type ?? (baseLv.IsThis ? method.DeclaringType : null);
            var field = FindFieldByOffset(baseType, mem.Addend);
            if (field != null)
                return $"[{baseLv.Name}.{field.Name} (+0x{mem.Addend:X}:{CsFileUtils.GetTypeName(field.FieldType)})]";
        }

        var parts = new List<string>();
        if (mem.Base != null)
            parts.Add(FormatOperand(method, mem.Base));
        if (mem.Index != null)
        {
            var idxText = FormatOperand(method, mem.Index);
            parts.Add(mem.Scale > 1 ? $"{idxText}*{mem.Scale}" : idxText);
        }
        if (mem.Addend != 0 || parts.Count == 0)
            parts.Add(mem.Addend < 0 ? $"-0x{-mem.Addend:X}" : $"0x{mem.Addend:X}");

        return $"[{string.Join(" + ", parts)}]";
    }

    private static FieldAnalysisContext? FindFieldByOffset(TypeAnalysisContext? type, long offset)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            var field = current.Fields.FirstOrDefault(f => f.BackingData?.FieldOffset == offset);
            if (field != null)
                return field;

            if (current.Namespace == "System" && current.Name is "Object" or "ValueType")
                break;
        }
        return null;
    }

    private static string? TryReadFloatLiteral(MethodAnalysisContext method, ulong va)
    {
        try
        {
            var binary = method.AppContext.Binary;
            if (binary == null || !binary.TryMapVirtualAddressToRaw(va, out var raw))
                return null;
            var bytes = binary.Reader.ReadByteArrayAtRawAddress(raw, 4);
            if (bytes == null || bytes.Length < 4)
                return null;
            var f = BitConverter.ToSingle(bytes, 0);
            if (!float.IsNaN(f) && !float.IsInfinity(f) && Math.Abs(f) > 1e-6 && Math.Abs(f) < 1e7)
                return f.ToString("G", CultureInfo.InvariantCulture) + "f";
        }
        catch
        {
            // Ignore unmapped/out-of-range reads.
        }
        return null;
    }

    private static string EscapeString(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    private static bool MatchesFilter(TypeAnalysisContext type)
    {
        if (TypeFilter == null || TypeFilter.Count == 0)
            return true;

        var full = type.FullName;
        var simple = type.Name;
        foreach (var f in TypeFilter)
        {
            if (full.Contains(f, StringComparison.Ordinal) || simple.Contains(f, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string GetFilePathForType(string outputRoot, TypeAnalysisContext type, string assemblyNameClean)
    {
        var assemblyDir = Path.Combine(outputRoot, assemblyNameClean);
        var ultimate = type;
        while (ultimate.DeclaringType != null)
            ultimate = ultimate.DeclaringType;

        var namespaceSplit = (ultimate.Namespace ?? "")
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(n =>
            {
                MiscUtils.InvalidPathChars.ForEach(c => n = n.Replace(c, '_'));
                return MiscUtils.InvalidPathElements.Contains(n) ? $"__illegalwin32name_{n}__" : n;
            })
            .ToArray();

        var declaringHierarchy = new List<string>();
        var parent = type.DeclaringType;
        while (parent != null)
        {
            declaringHierarchy.Add(parent.Name ?? "Type");
            parent = parent.DeclaringType;
        }
        declaringHierarchy.Reverse();

        var filename = declaringHierarchy.Count > 0
            ? $"{string.Join("_NestedType_", declaringHierarchy)}_NestedType_{type.Name}.ir.txt"
            : $"{type.Name}.ir.txt";
        MiscUtils.InvalidPathChars.ForEach(c => filename = filename.Replace(c, '_'));

        var directory = Path.Combine(namespaceSplit.Prepend(assemblyDir).ToArray());
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, filename);
    }

    private static void WriteTypeDump(string outputRoot, TypeAnalysisContext type, string content, string assemblyNameClean)
    {
        var file = GetFilePathForType(outputRoot, type, assemblyNameClean);
        File.WriteAllText(file, content);
    }
}
