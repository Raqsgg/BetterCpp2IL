using System;
using System.Collections.Generic;
using System.CodeDom.Compiler;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using StableNameDotNet.Providers;

namespace Cpp2IL.Core.OutputFormats;

/// <summary>
/// Attempts to reconstruct compilable C# source code from the decompiled IL2CPP metadata.
/// This goes beyond the DiffableCs format by including reconstructed method bodies.
/// The generated code is not guaranteed to compile, but aims to be as close as possible.
/// </summary>
public class CSharpSourceOutputFormat : Cpp2IlOutputFormat
{
    public override string OutputFormatId => "csharp_source";
    public override string OutputFormatName => "C# Source Code Reconstruction";

    /// <summary>
    /// Optional set of case-sensitive substrings; when non-null only types whose full or simple
    /// name contains one of these substrings are decompiled. Used for scoped/debug runs.
    /// </summary>
    public static HashSet<string>? TypeFilter { get; set; }

    public static string RenderMethodBodyForTest(MethodAnalysisContext method)
    {
        using var sw = new StringWriter();
        using var tw = new IndentedTextWriter(sw, "\t");
        var generator = new MethodBodyGenerator(method, _ => { }, _ => { });
        generator.GenerateFromIsil(tw);
        return sw.ToString();
    }

    private static int _totalMethods;
    private static int _successfulMethods;
    private static int _failedMethods;

    public override void DoOutput(ApplicationAnalysisContext context, string outputRoot)
    {
        _totalMethods = 0;
        _successfulMethods = 0;
        _failedMethods = 0;

        outputRoot = Path.Combine(outputRoot, "CSharpSource");

        var overallStart = System.Diagnostics.Stopwatch.StartNew();

        if (Directory.Exists(outputRoot))
        {
            Logger.InfoNewline("Removing old CSharpSource output directory...", "CSharpSourceOutputFormat");
            Directory.Delete(outputRoot, true);
        }

        // Count total types for progress tracking
        var totalTypes = 0;
        var totalAssemblies = context.Assemblies.Count;
        foreach (var assembly in context.Assemblies)
            totalTypes += assembly.TopLevelTypes.Count(t => t is not InjectedTypeAnalysisContext);

        Logger.InfoNewline("Reconstructing C# source code...", "CSharpSourceOutputFormat");
        Logger.InfoNewline($"  Assemblies: {totalAssemblies} | Types: {totalTypes:N0}", "CSharpSourceOutputFormat");

        var files = BuildOutput(context, outputRoot, totalTypes);

        Logger.InfoNewline($"Writing {files.Count} C# source files...", "CSharpSourceOutputFormat");
        var fileIndex = 0;
        foreach (var kvp in files)
        {
            var filePath = kvp.Key;
            var fileContent = kvp.Value;
            var dir = Path.GetDirectoryName(filePath)!;
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(filePath, fileContent.ToString());

            fileIndex++;
            if (fileIndex % 100 == 0 || fileIndex == files.Count)
                ProgressHelper.Report("  Writing files", fileIndex, files.Count);
        }
        ProgressHelper.Finish($"  Files written in {overallStart.Elapsed.TotalSeconds:F1}s");

        if (_totalMethods > 0)
        {
            var percent = Math.Round((_successfulMethods / (float)_totalMethods) * 100);
            ProgressHelper.Separator();
            Logger.InfoNewline($"  \u2713 Source reconstruction complete", "CSharpSourceOutputFormat");
            Logger.InfoNewline($"    Methods: {_totalMethods:N0} total | {_successfulMethods:N0} success | {_failedMethods:N0} failed", "CSharpSourceOutputFormat");
            Logger.InfoNewline($"    Success rate: {percent}% ({_successfulMethods:N0}/{_totalMethods:N0})", "CSharpSourceOutputFormat");
            if (_failedMethods > 0)
                Logger.InfoNewline($"    \u26A0 {_failedMethods} methods have error comments in the output", "CSharpSourceOutputFormat");
        }

        // Write build assessment
        WriteBuildAssessment(context, outputRoot);

        // Generate Unity project structure: .meta files alongside each .cs file
        GenerateUnityMetaFiles(outputRoot);

        // Generate stub Unity project configuration
        var unityRoot = Path.Combine(outputRoot, "..", "UnityProject");
        GenerateUnityProjectStubs(unityRoot);

        Logger.InfoNewline($"  Total output time: {overallStart.Elapsed.TotalSeconds:F1}s", "CSharpSourceOutputFormat");
    }

    private static void GenerateUnityProjectStubs(string unityRoot)
    {
        // Packages/manifest.json
        var packagesDir = Path.Combine(unityRoot, "Packages");
        Directory.CreateDirectory(packagesDir);
        var manifestPath = Path.Combine(packagesDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            File.WriteAllText(manifestPath,
                "{\n" +
                "  \"dependencies\": {\n" +
                "    \"com.unity.modules.ai\": \"1.0.0\",\n" +
                "    \"com.unity.modules.animation\": \"1.0.0\",\n" +
                "    \"com.unity.modules.audio\": \"1.0.0\",\n" +
                "    \"com.unity.modules.imgui\": \"1.0.0\",\n" +
                "    \"com.unity.modules.physics\": \"1.0.0\",\n" +
                "    \"com.unity.modules.physics2d\": \"1.0.0\",\n" +
                "    \"com.unity.modules.ui\": \"1.0.0\",\n" +
                "    \"com.unity.modules.uielements\": \"1.0.0\",\n" +
                "    \"com.unity.modules.umbra\": \"1.0.0\",\n" +
                "    \"com.unity.modules.unityanalytics\": \"1.0.0\",\n" +
                "    \"com.unity.modules.unitywebrequest\": \"1.0.0\",\n" +
                "    \"com.unity.modules.unitywebrequesttexture\": \"1.0.0\",\n" +
                "    \"com.unity.modules.video\": \"1.0.0\",\n" +
                "    \"com.unity.modules.vr\": \"1.0.0\",\n" +
                "    \"com.unity.modules.xr\": \"1.0.0\"\n" +
                "  }\n" +
                "}\n");
        }

        // ProjectSettings/ProjectVersion.txt
        var settingsDir = Path.Combine(unityRoot, "ProjectSettings");
        Directory.CreateDirectory(settingsDir);
        var versionPath = Path.Combine(settingsDir, "ProjectVersion.txt");
        if (!File.Exists(versionPath))
        {
            File.WriteAllText(versionPath,
                "m_EditorVersion: 2020.3.49f1\n" +
                "m_EditorVersionWithRevision: 2020.3.49f1 (somehash)\n");
        }

        // ProjectSettings/ProjectSettings.asset (minimal stub)
        var projectSettingsPath = Path.Combine(settingsDir, "ProjectSettings.asset");
        if (!File.Exists(projectSettingsPath))
        {
            File.WriteAllText(projectSettingsPath,
                "%YAML 1.1\n" +
                "%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!129 &1\n" +
                "PlayerSettings:\n" +
                "  productName: Cpp2IL_Output\n" +
                "  applicationIdentifier:\n" +
                "    Android: com.cpp2il.output\n" +
                "    iPhone: com.cpp2il.output\n" +
                "  bundleVersion: 1.0\n" +
                "  apiCompatibilityLevel: 6\n");
        }

        // README
        var readmePath = Path.Combine(unityRoot, "README.txt");
        if (!File.Exists(readmePath))
        {
            File.WriteAllText(readmePath,
                "Cpp2IL Unity Project\n" +
                "====================\n" +
                "\n" +
                "To use this with Unity:\n" +
                "\n" +
                "1. Open this folder with Unity Hub (Add > Add project from disk)\n" +
                "2. Copy the CSharpSource/Assembly-*/ contents into Assets/Scripts/\n" +
                "   OR create a symlink:\n" +
                "     mklink /J Assets\\Scripts ..\\CSharpSource\n" +
                "\n" +
                "The .cs.meta files are already generated for Unity recognition.\n" +
                "Note: The code is reconstructed from IL2CPP bytecode. It will\n" +
                "  likely not compile without manual fixes. See also _BUILD_ASSESSMENT.md\n" +
                "  in the CSharpSource/ directory.\n");
        }
    }

    private static void GenerateUnityMetaFiles(string sourceRoot)
    {
        var csFiles = Directory.GetFiles(sourceRoot, "*.cs", SearchOption.AllDirectories);
        foreach (var csFile in csFiles)
        {
            var metaFile = csFile + ".meta";
            if (File.Exists(metaFile))
                continue;
            // Deterministic GUID from path so repeated runs are stable
            var metaGuid = GuidFromString(csFile);
            File.WriteAllText(metaFile,
                $"fileFormatVersion: 2\n" +
                $"guid: {metaGuid}\n" +
                $"MonoImporter:\n" +
                $"  externalReferences: []\n" +
                $"  serializedVersion: 2\n" +
                $"  defaultReferences: []\n" +
                $"  executionOrder: 0\n" +
                $"  icon: {{instanceID: 0}}\n");
        }
    }

    private static string GuidFromString(string input)
    {
        using var md5 = System.Security.Cryptography.MD5.Create();
        var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(input));
        // Take first 16 bytes as a GUID
        var guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        return new Guid(guidBytes).ToString("N");
    }

    private static Dictionary<string, StringWriter> BuildOutput(ApplicationAnalysisContext context, string outputRoot, int totalTypes)
    {
        var ret = new Dictionary<string, StringWriter>();
        var typeIndex = 0;
        var buildStart = System.Diagnostics.Stopwatch.StartNew();

        foreach (var assembly in context.Assemblies)
        {
            var asmPath = Path.Combine(outputRoot, assembly.CleanAssemblyName);
            Directory.CreateDirectory(asmPath);

            var asmTypeCount = assembly.TopLevelTypes.Count(t => t is not InjectedTypeAnalysisContext);
            Logger.InfoNewline($"  Processing assembly: {assembly.CleanAssemblyName} ({asmTypeCount} types)", "CSharpSourceOutputFormat");

            foreach (var type in assembly.TopLevelTypes)
            {
                if (type is InjectedTypeAnalysisContext)
                    continue;

                if (TypeFilter != null && !TypeFilter.Any(f => (type.FullName?.Contains(f) ?? false) || type.Name.Contains(f)))
                    continue;

                var path = Path.Combine(asmPath, type.NamespaceAsSubdirs, MiscUtils.CleanPathElement(type.Name + ".cs"));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                var stringWriter = new StringWriter();
                var writer = new IndentedTextWriter(stringWriter, "\t");

                var usedNamespaces = new HashSet<string>(StringComparer.Ordinal)
                {
                    "System",
                    "System.Collections.Generic"
                };
                CollectNamespaces(type, usedNamespaces);

                var bodyStringWriter = new StringWriter();
                var baseIndent = string.IsNullOrEmpty(type.Namespace) ? 0 : 1;
                var bodyWriter = new IndentedTextWriter(bodyStringWriter, "\t")
                {
                    Indent = baseIndent
                };

                WriteTypeBody(bodyWriter, type, usedNamespaces);

                // Write using statements after the body is buffered so all referenced namespaces
                // (attributes, generic arguments, and method-body types) are included.
                WriteUsingStatements(writer, usedNamespaces);

                // Namespace
                if (!string.IsNullOrEmpty(type.Namespace))
                {
                    writer.WriteLine($"namespace {type.Namespace}");
                    writer.WriteLine("{");
                }
                else
                {
                    writer.WriteLine("// Type is in global namespace");
                }

                writer.Flush();
                bodyWriter.Flush();
                stringWriter.Write(bodyStringWriter.ToString());

                if (!string.IsNullOrEmpty(type.Namespace))
                {
                    writer.WriteLine("}");
                }

                ret[path] = stringWriter;

                typeIndex++;
                if (typeIndex % 50 == 0 || typeIndex == totalTypes)
                    ProgressHelper.Report("  Reconstructing", typeIndex, totalTypes, $"{_totalMethods:N0} methods");
            }
        }

        ProgressHelper.Finish($"  Reconstruction complete in {buildStart.Elapsed.TotalSeconds:F1}s | {_totalMethods:N0} methods processed");

        return ret;
    }

    private static void WriteUsingStatements(IndentedTextWriter writer, HashSet<string> usings)
    {
        var sortedUsings = usings
            .Where(u => u != "UnityEngine.UIElements" && !u.StartsWith("UnityEngine.UIElements.", StringComparison.Ordinal))
            .OrderBy(u => u, StringComparer.Ordinal)
            .ToList();
        foreach (var ns in sortedUsings)
            writer.WriteLine($"using {ns};");

        if (sortedUsings.Count > 0)
            writer.WriteLine();
    }

    private static void CollectTypeNamespaces(TypeAnalysisContext? type, HashSet<string> namespaces)
    {
        while (type != null)
        {
            if (type is RuntimeClassTypeAnalysisContext runtimeClass)
            {
                type = runtimeClass.RepresentedType;
                continue;
            }
            if (type is WrappedTypeAnalysisContext wrapped)
            {
                type = wrapped.ElementType;
                continue;
            }
            if (type is GenericInstanceTypeAnalysisContext genericInstance)
            {
                foreach (var arg in genericInstance.GenericArguments)
                    CollectTypeNamespaces(arg, namespaces);
                type = genericInstance.GenericType;
                continue;
            }

            var ns = type.Namespace;
            if (!string.IsNullOrEmpty(ns))
                namespaces.Add(ns);

            if (type.DeclaringType != null)
                CollectTypeNamespaces(type.DeclaringType, namespaces);
            break;
        }
    }

    private static void CollectCustomAttributeNamespaces(HasCustomAttributes owner, HashSet<string> namespaces)
    {
        if (owner.CustomAttributes == null)
        {
            try
            {
                owner.AnalyzeCustomAttributeData();
            }
            catch
            {
                return;
            }
        }

        if (owner.CustomAttributes == null)
            return;

        foreach (var attr in owner.CustomAttributes)
        {
            CollectTypeNamespaces(attr.Constructor.DeclaringType, namespaces);
            foreach (var p in attr.ConstructorParameters)
            {
                if (p is Model.CustomAttributes.CustomAttributeTypeParameter tp)
                    CollectTypeNamespaces(tp.TypeContext, namespaces);
                else if (p is Model.CustomAttributes.CustomAttributeArrayParameter ap)
                {
                    foreach (var elem in ap.ArrayElements)
                    {
                        if (elem is Model.CustomAttributes.CustomAttributeTypeParameter etp)
                            CollectTypeNamespaces(etp.TypeContext, namespaces);
                    }
                }
            }
            foreach (var f in attr.Fields)
            {
                if (f.Value is Model.CustomAttributes.CustomAttributeTypeParameter tp)
                    CollectTypeNamespaces(tp.TypeContext, namespaces);
            }
            foreach (var prop in attr.Properties)
            {
                if (prop.Value is Model.CustomAttributes.CustomAttributeTypeParameter tp)
                    CollectTypeNamespaces(tp.TypeContext, namespaces);
            }
        }
    }

    private static void CollectNamespaces(TypeAnalysisContext type, HashSet<string> namespaces)
    {
        CollectTypeNamespaces(type.BaseType, namespaces);
        foreach (var iface in type.InterfaceContexts)
            CollectTypeNamespaces(iface, namespaces);

        CollectCustomAttributeNamespaces(type, namespaces);

        foreach (var field in type.Fields)
        {
            CollectTypeNamespaces(field.FieldType, namespaces);
            CollectCustomAttributeNamespaces(field, namespaces);
        }

        foreach (var prop in type.Properties)
        {
            CollectTypeNamespaces(prop.PropertyType, namespaces);
            CollectCustomAttributeNamespaces(prop, namespaces);
        }

        foreach (var evt in type.Events)
        {
            CollectTypeNamespaces(evt.EventType, namespaces);
            CollectCustomAttributeNamespaces(evt, namespaces);
        }

        foreach (var method in type.Methods)
        {
            CollectTypeNamespaces(method.ReturnType, namespaces);
            CollectCustomAttributeNamespaces(method, namespaces);

            foreach (var param in method.Parameters)
            {
                CollectTypeNamespaces(param.ParameterType, namespaces);
                CollectCustomAttributeNamespaces(param, namespaces);
            }
        }

        foreach (var nested in type.NestedTypes)
            CollectNamespaces(nested, namespaces);
    }

    private static string QualifyTypeName(TypeAnalysisContext? type, HashSet<string>? usedNamespaces)
    {
        if (type == null)
            return "object";

        var formatted = CsFileUtils.GetTypeName(type);
        if (type.Namespace == "UnityEngine.UIElements"
            || (type.Namespace?.StartsWith("UnityEngine.UIElements.", StringComparison.Ordinal) == true))
            return $"{type.Namespace}.{formatted}";

        if (usedNamespaces == null || type is GenericInstanceTypeAnalysisContext or WrappedTypeAnalysisContext)
            return formatted;

        if (type.Name == "Random" && type.Namespace is "UnityEngine" or "System"
            && usedNamespaces.Contains("System") && usedNamespaces.Contains("UnityEngine"))
            return $"{type.Namespace}.{formatted}";

        if (type.Name == "Debug" && type.Namespace is "UnityEngine" or "System.Diagnostics"
            && usedNamespaces.Contains("System.Diagnostics") && usedNamespaces.Contains("UnityEngine"))
            return $"{type.Namespace}.{formatted}";

        return formatted;
    }

    private static void WriteTypeBody(IndentedTextWriter writer, TypeAnalysisContext type, HashSet<string>? usedNamespaces = null)
    {
        // Custom attributes
        WriteCustomAttributes(writer, type);

        // Type declaration
        var keywords = CsFileUtils.GetKeyWordsForType(type);
        writer.Write($"{keywords} {CsFileUtils.GetTypeName(type)}");
        CsFileUtils.WriteInheritanceInfo(type, writer);
        writer.WriteLine();
        writer.WriteLine("{");
        writer.Indent++;

        if (type.IsEnumType)
        {
            WriteEnumBody(writer, type);
        }
        else
        {
            // Nested types first
            foreach (var nested in type.NestedTypes.OrderBy(t => t.Name))
            {
                WriteTypeBody(writer, nested, usedNamespaces);
                writer.WriteLine();
            }

            // Fields
            WriteFields(writer, type, usedNamespaces);

            // Properties
            var accessorMethods = WriteProperties(writer, type, usedNamespaces);

            // Events
            WriteEvents(writer, type);

            // Constructors
            WriteConstructors(writer, type, usedNamespaces);

            // Methods (skip accessors already emitted inside WriteProperties)
            WriteMethods(writer, type, accessorMethods, usedNamespaces);
        }

        writer.Indent--;
        writer.WriteLine("}");
    }

    private static void WriteEnumBody(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        var enumValues = type.Fields.Where(f => f.IsStatic).ToList();
        for (var i = 0; i < enumValues.Count; i++)
        {
            var field = enumValues[i];
            writer.Write(CsFileUtils.SanitizeIdentifier(field.Name));
            if (field.BackingData?.DefaultValue != null)
                writer.Write($" = {field.BackingData.DefaultValue}");
            if (i < enumValues.Count - 1)
                writer.Write(",");
            writer.WriteLine();
        }
    }

    private static string FormatFieldMemberName(string name, TypeAnalysisContext? declaringType)
    {
        var cleaned = CleanClosureFieldName(name, declaringType);
        return CsFileUtils.SanitizeIdentifier(cleaned);
    }

    private static void WriteFieldDeclaration(IndentedTextWriter writer, FieldAnalysisContext field, TypeAnalysisContext type, HashSet<string>? usedNamespaces)
    {
        WriteCustomAttributes(writer, field);
        var keywords = CsFileUtils.GetKeyWordsForField(field);
        var fname = FormatFieldMemberName(field.Name, type);
        var typeName = QualifyTypeName(field.FieldType, usedNamespaces);
        writer.Write($"{keywords} {typeName} {fname}");

        if (field.BackingData?.DefaultValue is { } defaultValue)
        {
            writer.Write(" = ");
            if (defaultValue is string s)
                writer.Write($"\"{EscapeString(s)}\"");
            else if (defaultValue is char c)
                writer.Write($"'{EscapeChar(c)}'");
            else if (defaultValue is bool b)
                writer.Write(b ? "true" : "false");
            else if (defaultValue is float f)
                writer.Write(float.IsNaN(f) ? "float.NaN" : float.IsInfinity(f) ? (f > 0 ? "float.PositiveInfinity" : "float.NegativeInfinity") : f.ToString("R", CultureInfo.InvariantCulture) + "f");
            else if (defaultValue is double d)
                writer.Write(double.IsNaN(d) ? "double.NaN" : double.IsInfinity(d) ? (d > 0 ? "double.PositiveInfinity" : "double.NegativeInfinity") : d.ToString("R", CultureInfo.InvariantCulture));
            else if (defaultValue is decimal m)
                writer.Write(m.ToString(CultureInfo.InvariantCulture) + "m");
            else
                writer.Write(Convert.ToString(defaultValue, CultureInfo.InvariantCulture));
        }

        writer.WriteLine(";");
    }

    private static string EscapeChar(char c) => c switch
    {
        '\\' => "\\\\",
        '\'' => "\\'",
        '\0' => "\\0",
        '\r' => "\\r",
        '\n' => "\\n",
        '\t' => "\\t",
        _ => c.ToString()
    };

    private static void WriteFields(IndentedTextWriter writer, TypeAnalysisContext type, HashSet<string>? usedNamespaces = null)
    {
        foreach (var field in type.Fields.Where(f => !f.IsStatic).OrderBy(f => f.Name))
            WriteFieldDeclaration(writer, field, type, usedNamespaces);

        foreach (var field in type.Fields.Where(f => f.IsStatic).OrderBy(f => f.Name))
            WriteFieldDeclaration(writer, field, type, usedNamespaces);
    }

    private static HashSet<MethodAnalysisContext> WriteProperties(IndentedTextWriter writer, TypeAnalysisContext type, HashSet<string>? usedNamespaces = null)
    {
        var accessorMethods = new HashSet<MethodAnalysisContext>();

        foreach (var prop in type.Properties.OrderBy(p => p.Name))
        {
            WriteCustomAttributes(writer, prop);
            var isExplicit = !type.IsInterface && CsFileUtils.IsExplicitInterfaceMemberName(prop.Name);
            var keywords = CsFileUtils.GetKeyWordsForProperty(prop);
            var prefix = string.IsNullOrEmpty(keywords) ? string.Empty : keywords + " ";
            var propTypeName = QualifyTypeName(prop.PropertyType, usedNamespaces);

            var isIndexer = (prop.Getter?.Parameters.Count ?? 0) > 0 || (prop.Setter?.Parameters.Count ?? 0) > 1;
            string memberDecl;
            if (isIndexer)
            {
                var indexParams = prop.Getter != null
                    ? prop.Getter.Parameters
                    : prop.Setter!.Parameters.Take(prop.Setter.Parameters.Count - 1);
                memberDecl = $"this[{string.Join(", ", indexParams)}]";
            }
            else
            {
                memberDecl = CsFileUtils.SanitizeIdentifier(prop.Name, allowExplicitInterface: true);
            }

            writer.WriteLine($"{prefix}{propTypeName} {memberDecl}");
            writer.WriteLine("{");
            writer.Indent++;

            if (prop.Getter != null)
            {
                accessorMethods.Add(prop.Getter);
                WritePropertyAccessor(writer, type, prop, "get", prop.Getter, isExplicit, usedNamespaces);
            }

            if (prop.Setter != null)
            {
                accessorMethods.Add(prop.Setter);
                WritePropertyAccessor(writer, type, prop, "set", prop.Setter, isExplicit, usedNamespaces);
            }

            writer.Indent--;
            writer.WriteLine("}");
        }

        return accessorMethods;
    }

    private static void WritePropertyAccessor(
        IndentedTextWriter writer,
        TypeAnalysisContext type,
        PropertyAnalysisContext prop,
        string kind,
        MethodAnalysisContext accessor,
        bool isExplicit,
        HashSet<string>? usedNamespaces)
    {
        WriteCustomAttributes(writer, accessor);
        var modifier = !type.IsInterface && !isExplicit && accessor.Visibility != prop.Visibility
            ? CsFileUtils.GetAccessModifiers(accessor) + " "
            : string.Empty;

        if (type.IsInterface || accessor.IsAbstract)
        {
            writer.WriteLine($"{modifier}{kind};");
            System.Threading.Interlocked.Increment(ref _totalMethods);
            return;
        }

        if (accessor.RawBytes.Length == 0)
        {
            writer.WriteLine($"{modifier}{kind} {{ throw new System.NotImplementedException(); }}");
            System.Threading.Interlocked.Increment(ref _totalMethods);
            return;
        }

        writer.Write($"{modifier}{kind}");
        var generator = new MethodBodyGenerator(
            accessor,
            c => System.Threading.Interlocked.Add(ref _successfulMethods, c),
            c => System.Threading.Interlocked.Add(ref _failedMethods, c),
            usedNamespaces);
        generator.GenerateBodyBlockOnly(writer);
        System.Threading.Interlocked.Increment(ref _totalMethods);
    }

    private static void WriteEvents(IndentedTextWriter writer, TypeAnalysisContext type)
    {
        foreach (var evt in type.Events.OrderBy(e => e.Name))
        {
            WriteCustomAttributes(writer, evt);
            var keywords = CsFileUtils.GetKeyWordsForEvent(evt);
            writer.WriteLine($"{keywords} {CsFileUtils.GetTypeName(evt.EventType)} {CsFileUtils.SanitizeIdentifier(evt.Name, allowExplicitInterface: true)};");
        }
    }

    private static void WriteConstructors(IndentedTextWriter writer, TypeAnalysisContext type, HashSet<string>? usedNamespaces = null)
    {
        foreach (var ctor in type.Methods.Where(m => m.Name == ".ctor" || m.Name == ".cctor").OrderBy(m => m.Parameters.Count))
        {
            var generator = new MethodBodyGenerator(
                ctor,
                c => System.Threading.Interlocked.Add(ref _successfulMethods, c),
                c => System.Threading.Interlocked.Add(ref _failedMethods, c),
                usedNamespaces);
            generator.GenerateBody(writer);
            System.Threading.Interlocked.Increment(ref _totalMethods);
        }
    }

    private static void WriteMethods(
        IndentedTextWriter writer,
        TypeAnalysisContext type,
        HashSet<MethodAnalysisContext>? accessorMethods = null,
        HashSet<string>? usedNamespaces = null)
    {
        foreach (var method in type.Methods.Where(m => m.Name != ".ctor" && m.Name != ".cctor").OrderBy(m => m.Name))
        {
            if (accessorMethods != null && accessorMethods.Contains(method))
                continue;

            var generator = new MethodBodyGenerator(
                method,
                c => System.Threading.Interlocked.Add(ref _successfulMethods, c),
                c => System.Threading.Interlocked.Add(ref _failedMethods, c),
                usedNamespaces);
            generator.GenerateBody(writer);
            System.Threading.Interlocked.Increment(ref _totalMethods);
        }
    }

    private static void WriteCustomAttributes(IndentedTextWriter writer, HasCustomAttributes owner)
    {
        CsFileUtils.WriteCustomAttributeStrings(owner, writer, true, true);
    }

    private static string EscapeString(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
    }

    /// <summary>
    /// Writes a build assessment file that evaluates whether the decompiled source could potentially
    /// be compiled, and what would be needed to make it compile.
    /// </summary>
    private void WriteBuildAssessment(ApplicationAnalysisContext context, string outputRoot)
    {
        var assessmentPath = Path.Combine(outputRoot, "_BUILD_ASSESSMENT.md");
        var sb = new StringBuilder();

        sb.AppendLine("# Build Assessment");
        sb.AppendLine();
        sb.AppendLine("This file was automatically generated by Cpp2IL's source reconstruction.");
        sb.AppendLine("It evaluates the feasibility of compiling the reconstructed source code.");
        sb.AppendLine();

        var totalTypes = 0;
        var totalMethods = 0;
        var totalFields = 0;

        foreach (var assembly in context.Assemblies)
        {
            foreach (var type in assembly.TopLevelTypes)
            {
                if (type is InjectedTypeAnalysisContext)
                    continue;

                totalTypes++;
                totalFields += type.Fields.Count;
                totalMethods += type.Methods.Count;
            }
        }

        sb.AppendLine("## Statistics");
        sb.AppendLine();
        sb.AppendLine($"- **Assemblies**: {context.Assemblies.Count}");
        sb.AppendLine($"- **Types**: {totalTypes}");
        sb.AppendLine($"- **Methods**: {totalMethods}");
        sb.AppendLine($"- **Fields**: {totalFields}");
        sb.AppendLine($"- **Methods Successfully Analyzed**: {_successfulMethods}");
        sb.AppendLine($"- **Methods Failed**: {_failedMethods}");
        sb.AppendLine($"- **Analysis Success Rate**: {(totalMethods > 0 ? Math.Round((_successfulMethods / (float)totalMethods) * 100) : 0)}%");
        sb.AppendLine();

        sb.AppendLine("## Compilation Feasibility");
        sb.AppendLine();

        var successRate = totalMethods > 0 ? _successfulMethods / (float)totalMethods : 0;

        if (successRate > 0.9f)
        {
            sb.AppendLine("### HIGH - Likely Compilable");
            sb.AppendLine();
            sb.AppendLine("The source reconstruction is highly complete. Most methods have been successfully");
            sb.AppendLine("decompiled. The generated code should compile with minor manual fixes:");
            sb.AppendLine("- Add missing using statements");
            sb.AppendLine("- Fix any remaining type resolution issues");
            sb.AppendLine("- Add missing interface implementations");
            sb.AppendLine("- Resolve circular dependencies");
        }
        else if (successRate > 0.7f)
        {
            sb.AppendLine("### MEDIUM - Partially Compilable");
            sb.AppendLine();
            sb.AppendLine("A significant portion of the code has been reconstructed. Key obstacles:");
            sb.AppendLine("- Some method bodies have incomplete analysis");
            sb.AppendLine("- Type references may need manual resolution");
            sb.AppendLine("- Generic instantiation may need manual fixing");
            sb.AppendLine("- External dependencies (DLL references) are not included");
        }
        else if (successRate > 0.5f)
        {
            sb.AppendLine("### LOW - Significant Gaps");
            sb.AppendLine();
            sb.AppendLine("While much code has been reconstructed, significant gaps remain:");
            sb.AppendLine("- Many methods have incomplete decompilation");
            sb.AppendLine("- Control flow reconstruction is partial");
            sb.AppendLine("- Type inference is incomplete for some methods");
            sb.AppendLine("- Manual intervention needed for most methods");
        }
        else
        {
            sb.AppendLine("### VERY LOW - Reference Only");
            sb.AppendLine();
            sb.AppendLine("The reconstructed source should be treated as reference material.");
            sb.AppendLine("- Many methods failed decompilation");
            sb.AppendLine("- Consider using the DLL output format for better results");
            sb.AppendLine("- The metadata (types, fields, signatures) is still accurate");
        }

        sb.AppendLine();
        sb.AppendLine("## Recommended Next Steps");
        sb.AppendLine();
        sb.AppendLine("1. **Open in IDE**: Load the .cs files in Visual Studio or Rider");
        sb.AppendLine("2. **Fix compilation errors**: Most errors will be type resolution issues");
        sb.AppendLine("3. **Add Unity references**: Link against UnityEngine.dll and other Unity assemblies");
        sb.AppendLine("4. **Resolve external references**: Some types reference external DLLs");
        sb.AppendLine("5. **Manual review**: Check decompiled logic against game behavior");
        sb.AppendLine();
        sb.AppendLine("## Limitations");
        sb.AppendLine();
        sb.AppendLine("- IL2CPP strips generic type information in some cases");
        sb.AppendLine("- Obfuscated code may have incorrect names");
        sb.AppendLine("- Native/interop methods cannot be decompiled to C#");
        sb.AppendLine("- Some IL patterns have no direct C# equivalent");
        sb.AppendLine("- Metadata version differences may affect accuracy");

        File.WriteAllText(assessmentPath, sb.ToString());
    }

    /// <summary>
    /// True for any compiler-generated closure / state-machine type whose members should be cleaned up
    /// the same way: iterator state machines (<c>&lt;&gt;1__state</c> + <c>&lt;&gt;2__current</c>),
    /// async state machines (<c>&lt;&gt;1__state</c> + <c>&lt;&gt;t__builder</c>), and display classes
    /// that capture the enclosing instance (<c>&lt;&gt;4__this</c>). Hoisted locals and the captured
    /// instance are renamed; the raw state-machine fields are kept declared for valid C#.
    /// </summary>
    private static bool IsGeneratedClosureType(TypeAnalysisContext? type)
    {
        if (type == null) return false;
        var names = new HashSet<string>(type.Fields.Select(f => f.Name));
        if (names.Contains("<>1__state")
            && (names.Contains("<>2__current") || names.Contains("<>3__current") || names.Contains("<>t__builder")))
            return true;
        if (names.Contains("<>4__this")) return true;
        if (names.Any(n => n.StartsWith("<>s__") || n.StartsWith("<>u__") || n.StartsWith("<>3__")))
            return true;
        var t = type.Name ?? "";
        return t.Contains(">d__") || t.Contains("<>c__DisplayClass") || t.Contains("<>c__Iterator");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<TypeAnalysisContext, Dictionary<string, string>> s_hoistedRenameCache = new();

    /// <summary>
    /// Per-type map from original hoisted field name (<c>&lt;name&gt;5__N</c>) to a clean C# name.
    /// Uniqueness is enforced so two hoisted locals that share a C# name in different scopes
    /// (<c>&lt;a&gt;5__2</c>, <c>&lt;a&gt;5__3</c>) don't collapse into a duplicate field; the second
    /// one gets a disambiguating suffix.
    /// </summary>
    private static Dictionary<string, string> GetHoistedRenameMap(TypeAnalysisContext type)
    {
        return s_hoistedRenameCache.GetOrAdd(type, t =>
        {
            var map = new Dictionary<string, string>();
            var used = new HashSet<string>(t.Fields.Select(f => f.Name), StringComparer.Ordinal);
            foreach (var f in t.Fields)
            {
                var m = System.Text.RegularExpressions.Regex.Match(f.Name, @"^<([^>]+)>5__(\d+)$");
                if (!m.Success) continue;
                var baseName = m.Groups[1].Value;
                var n = m.Groups[2].Value;
                var clean = baseName;
                if (!used.Add(clean))
                    clean = $"{baseName}__{n}";
                // If the disambiguated name still collides with an existing field, keep the original.
                if (t.Fields.Any(other => other.Name == clean && other.Name != f.Name))
                    clean = f.Name;
                map[f.Name] = clean;
                used.Add(clean);
            }
            return map;
        });
    }

    /// <summary>
    /// Cleans a closure field name for both declaration and body contexts: <c>&lt;&gt;4__this</c>
    /// (the captured enclosing instance) becomes <c>this</c>, and hoisted locals
    /// <c>&lt;name&gt;5__N</c> become <c>name</c> (disambiguated per type to avoid duplicate fields).
    /// Only affects compiler-generated closure types.
    /// </summary>
    private static string CleanClosureFieldName(string name, TypeAnalysisContext? declaringType)
    {
        if (name == "<>4__this") return "_this";
        if (declaringType == null || !IsGeneratedClosureType(declaringType)) return name;
        if (GetHoistedRenameMap(declaringType).TryGetValue(name, out var renamed))
            return renamed;
        return name;
    }

    /// <summary>
    /// Generates C# method bodies from ISIL instructions.
    /// </summary>
    private class MethodBodyGenerator
    {
        private readonly MethodAnalysisContext _method;
        private readonly Action<int> _onSuccess;
        private readonly Action<int> _onFailure;

        // Tracks Unity null-check pattern: classLocal -> receiver local
        private readonly Dictionary<string, string> _unityNullCheckReceivers = new();
        // Tracks which locals are null-check flags (result of [type+0x133] & 0x4)
        private readonly HashSet<string> _nullCheckFlags = new();
        // Instructions that are part of null-check boilerplate and should be suppressed
        private readonly HashSet<int> _boilerplateInstructionIndices = new();
        // Copy propagation aliases: local name -> source name (for eliminating redundant Moves)
        private readonly Dictionary<string, string> _copyAliases = new();
        // Locals that are copies of 'this' (dest of Move where source is 'this')
        private readonly HashSet<string> _thisAliases = new();
        // Locals that hold the captured outer 'this' of a compiler-generated display class
        // (the <>4__this field). They should render as 'this' too.
        private readonly HashSet<string> _outerThisAliases = new();
        // True when the declaring type is a compiler-generated state-machine/display class that
        // captures the enclosing instance in a field named <>4__this.
        private readonly bool _isDisplayClass;
        // Type-based friendly local names: original name → friendly name (e.g. "v28" → "foxo")
        private readonly Dictionary<string, string> _friendlyLocalNames = new();

        // Max number of call arguments to consider before stripping trailing method-info
        // (IL2CPP appends a RuntimeMethod* pointer as the last argument to every call).
        private const int MaxCallArgs = 8;

        // True once _method.AppContext.MethodsByAddress has been cached for quick lookup.
        private Dictionary<ulong, List<MethodAnalysisContext>>? _methodsByAddress;

        // Local-variable names whose definition was a suppressed IL2CPP codegen dispatch call.
        // Subsequent indirect calls through these variables (the resolved function pointer) should
        // also be suppressed since they have no C# equivalent.
        private readonly HashSet<string> _suppressedDispatchResults = new();

        // Cross-block return-value flow: maps each block to the formatted value held by the method's
        // dedicated return local at the block's exit. Used to inline `return returnValue;` where the
        // assignment lives in a predecessor block (the common IL2CPP lowering).
        private LocalVariable? _returnLocal;
        private Dictionary<Instruction, Block>? _instrToBlock;
        private Dictionary<Block, string?>? _returnValueFlow;
        // When the return local is assigned exactly once across the whole method, every
        // `return returnValue;` yields that single value (safe even through join blocks).
        private string? _singleReturnValue;

        // Pair Newobj allocations with their immediately following .ctor CallVoid in the same block
        // so constructor arguments (e.g. `new WaitForSeconds(0.2f)`) are preserved.
        private readonly Dictionary<int, (object Dest, object Type)> _pairedNewobjByCtorIndex = new();
        // Suppress standalone Newobj emission when paired with a .ctor call.
        private readonly Dictionary<int, int> _pairedNewobjIndices = new();
        // compared with `!= 0`/`== 0` everywhere is really a `bool`). Computed per-method.
        private HashSet<LocalVariable>? _booleanLocals;

        private DominatorInfo? _dominatorInfo;
        private Dictionary<Block, NaturalLoop>? _loopsByHeader;
        private readonly HashSet<string>? _usedNamespaces;
        private readonly HashSet<string> _sanitizedParamNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _paramNameRemap = new(StringComparer.Ordinal);

        // Unity types whose methods should be rendered as clean C# calls rather than /* extern */.
        private static readonly HashSet<string> s_knownUnityTypes = new()
        {
            "MonoBehaviour", "GameObject", "Transform", "Component",
            "Animator", "AudioSource", "Renderer", "Collider", "Rigidbody",
            "RectTransform", "Canvas", "Button", "Image", "Text", "Slider",
            "Toggle", "InputField", "ScrollRect", "Dropdown",
            "ParticleSystem", "Light", "Camera", "MeshRenderer",
            "SkinnedMeshRenderer", "LineRenderer", "TrailRenderer",
            "BoxCollider", "SphereCollider", "CapsuleCollider", "MeshCollider",
            "CharacterController", "NavMeshAgent", "NavMeshObstacle",
            "AudioClip", "AudioMixer", "Material", "Texture2D",
            "Sprite", "SpriteRenderer", "CanvasRenderer",
            "GraphicRaycaster", "EventSystem", "StandaloneInputModule",
            "NavMeshSurface", "OffMeshLink",
            // Unity engine statics
            "Object", "ScriptableObject", "Resources", "SceneManager", "Application",
            "Input", "Random", "Mathf", "Physics", "Physics2D",
            "Time", "Screen", "QualitySettings", "PlayerPrefs",
            "Debug", "GUI", "GL", "Handheld", "SystemInfo",
            "Color", "Vector2", "Vector3", "Vector4", "Quaternion",
            "Matrix4x4", "Rect", "RectInt", "Bounds", "Ray", "RaycastHit",
            "LayerMask", "AnimationCurve", "Keyframe", "Gradient",
            "WaitForSeconds", "WaitForEndOfFrame", "WaitForFixedUpdate",
            "Coroutine", "AsyncOperation",
        };

        public MethodBodyGenerator(
            MethodAnalysisContext method,
            Action<int> onSuccess,
            Action<int> onFailure,
            HashSet<string>? usedNamespaces = null)
        {
            _method = method;
            _onSuccess = onSuccess;
            _onFailure = onFailure;
            _usedNamespaces = usedNamespaces;
            _isDisplayClass = method.DeclaringType?.Fields.Any(f => f.Name == "<>4__this") == true;

            for (var i = 0; i < method.Parameters.Count; i++)
            {
                var p = method.Parameters[i];
                var raw = string.IsNullOrEmpty(p.ParameterName) ? $"unnamed_param_{i}" : p.ParameterName;
                var safe = CsFileUtils.SanitizeIdentifier(raw);
                _sanitizedParamNames.Add(safe);
                if (raw != safe)
                    _paramNameRemap[raw] = safe;
            }

            if (method.ParameterLocals != null)
            {
                foreach (var pl in method.ParameterLocals)
                {
                    if (pl.IsThis || string.IsNullOrEmpty(pl.Name))
                        continue;
                    var safe = CsFileUtils.SanitizeIdentifier(pl.Name);
                    _sanitizedParamNames.Add(safe);
                    if (pl.Name != safe)
                        _paramNameRemap[pl.Name] = safe;
                }
            }

            if (((IMethodInfoProvider)method).MethodSemantics == MethodSemantics.Setter)
                _sanitizedParamNames.Add("value");
        }

        private void TrackNamespace(TypeAnalysisContext? type)
        {
            if (_usedNamespaces != null && type != null)
                CollectTypeNamespaces(type, _usedNamespaces);
        }

        private string FormatTypeName(TypeAnalysisContext? type)
        {
            TrackNamespace(type);
            return QualifyTypeName(type, _usedNamespaces);
        }

        public void GenerateBody(IndentedTextWriter writer)
        {
            CsFileUtils.WriteCustomAttributeStrings(_method, writer, true, true);

            if (_method.Name == ".cctor")
            {
                writer.Write($"static {CsFileUtils.GetConstructorTypeName(_method.DeclaringType!)}()");
            }
            else if (_method.Name == ".ctor")
            {
                var keywords = CsFileUtils.GetKeyWordsForMethod(_method);
                var prefix = string.IsNullOrEmpty(keywords) ? string.Empty : keywords + " ";
                writer.Write($"{prefix}{CsFileUtils.GetConstructorTypeName(_method.DeclaringType!)}");
                writer.Write('(');
                writer.Write(CsFileUtils.GetMethodParameterString(_method));
                writer.Write(')');
            }
            else
            {
                var keywords = CsFileUtils.GetKeyWordsForMethod(_method);
                var prefix = string.IsNullOrEmpty(keywords) ? string.Empty : keywords + " ";
                var retType = FormatTypeName(_method.ReturnType);
                var methodName = CsFileUtils.SanitizeIdentifier(_method.Name, allowExplicitInterface: true);
                writer.Write($"{prefix}{retType} {methodName}");
                writer.Write('(');
                writer.Write(CsFileUtils.GetMethodParameterString(_method));
                writer.Write(')');
            }

            if (_method.IsAbstract || _method.RawBytes.Length == 0)
            {
                writer.WriteLine(";");
                writer.WriteLine();
                return;
            }

            GenerateBodyBlockOnly(writer);
            writer.WriteLine();
        }

        public void GenerateBodyBlockOnly(IndentedTextWriter writer)
        {
            writer.WriteLine();
            writer.WriteLine("{");
            writer.Indent++;

            try
            {
                _method.Analyze();
                GenerateFromIsil(writer);
                _onSuccess(1);
            }
            catch (Exception e)
            {
                _onFailure(1);
                writer.WriteLine($"// Decompilation failed: {EscapeString(e.Message)}");
                writer.WriteLine("throw new System.NotImplementedException();");
            }
            finally
            {
                _method.ReleaseAnalysisData();
            }

            writer.Indent--;
            writer.WriteLine("}");
        }

        internal void GenerateFromIsil(IndentedTextWriter writer)
        {
            _booleanLocals = null;

            if (_method.ControlFlowGraph == null || _method.ControlFlowGraph.Instructions.Count == 0)
            {
                writer.WriteLine("throw new System.NotImplementedException();");
                return;
            }

            var cfg = _method.ControlFlowGraph;
            _dominatorInfo = new DominatorInfo(cfg);
            _loopsByHeader = ControlFlowStructurer.FindLoopsByHeader(cfg);
            var visitedBlocks = new HashSet<Block>();
            var indentLevel = 0;

            // Pre-scan: detect Unity null-check boilerplate pattern
            DetectUnityNullCheckPatterns(cfg);

            // Pre-scan: aggressive copy propagation for redundant local-to-local moves
            PerformCopyPropagation(cfg);

            // Pre-scan: pair Newobj allocations with their following .ctor CallVoid
            PairNewobjConstructors(cfg);

            // Pre-scan: assign human-readable names based on type
            BuildFriendlyLocalNames(cfg);

            // Pre-scan: classify locals that are provably boolean-valued (IL2CPP stores bool in int
            // locals) so `if (flag != 0)` renders as `if (flag)` and `flag == 0` as `!flag`.
            ComputeBooleanLocals(cfg);

            // Pre-scan: compute return-value flow so `return returnValue;` can be inlined even when
            // the assignment lives in a different (predecessor) block.
            ComputeReturnValueFlow(cfg);

            var bodySw = new StringWriter();
            var bodyWriter = new IndentedTextWriter(bodySw, "\t") { Indent = 0 };
            GenerateBlock(bodyWriter, cfg.EntryBlock, visitedBlocks, ref indentLevel);
            bodyWriter.Flush();

            var bodyText = bodySw.ToString();
            EmitLocalVariableDeclarations(writer, cfg, bodyText);

            if (!string.IsNullOrEmpty(bodyText))
            {
                using var reader = new StringReader(bodyText);
                string? line;
                while ((line = reader.ReadLine()) != null)
                    writer.WriteLine(line);
            }
        }

        private void EmitLocalVariableDeclarations(IndentedTextWriter writer, ISILControlFlowGraph cfg, string bodyText)
        {
            var localDecls = CollectLocalDeclarationMetadata(cfg);
            if (localDecls.Count == 0)
                return;

            var usedIdents = CollectUsedStandaloneIdentifiers(bodyText, out var orderedIdents);
            var emittedAny = false;

            foreach (var ident in orderedIdents)
            {
                if (!usedIdents.Contains(ident) || _sanitizedParamNames.Contains(ident))
                    continue;
                if (!localDecls.TryGetValue(ident, out var info))
                    continue;

                if (info.IsBool)
                {
                    writer.WriteLine($"bool {ident} = false;");
                }
                else if (IsUsableLocalType(info.Type))
                {
                    var typeName = FormatTypeName(info.Type);
                    writer.WriteLine($"{typeName} {ident} = default;");
                }
                else
                {
                    writer.WriteLine($"object {ident} = default;");
                }

                emittedAny = true;
            }

            if (emittedAny)
                writer.WriteLine();
        }

        private Dictionary<string, (TypeAnalysisContext? Type, bool IsBool)> CollectLocalDeclarationMetadata(ISILControlFlowGraph cfg)
        {
            var map = new Dictionary<string, (TypeAnalysisContext? Type, bool IsBool)>(StringComparer.Ordinal);

            void Consider(LocalVariable? lv)
            {
                if (lv == null || lv.IsThis || lv.IsMethodInfo
                    || lv.Name is "Il2CppMethodInfo" or "methodInfo"
                    || lv.Type is RuntimeClassTypeAnalysisContext or RuntimeMethodInfoAnalysisContext)
                    return;

                if (_thisAliases.Contains(lv.Name) || _outerThisAliases.Contains(lv.Name))
                    return;

                var resolved = ResolveLocalName(lv);
                if (string.IsNullOrEmpty(resolved)
                    || resolved is "this" or "this._this" or "Il2CppType"
                    || resolved.StartsWith("typeof(", StringComparison.Ordinal)
                    || resolved.StartsWith("methodof(", StringComparison.Ordinal)
                    || _sanitizedParamNames.Contains(resolved))
                    return;

                var candidateType = UnwrapLocalType(lv.Type);
                var isBool = (_booleanLocals != null && _booleanLocals.Contains(lv))
                    || (candidateType is { Namespace: "System", Name: "Boolean" });

                if (!map.TryGetValue(resolved, out var existing))
                {
                    map[resolved] = (candidateType, isBool);
                }
                else
                {
                    var mergedType = existing.Type ?? candidateType;
                    var mergedBool = existing.IsBool || isBool;
                    map[resolved] = (mergedType, mergedBool);
                }
            }

            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    foreach (var op in instr.Operands)
                    {
                        switch (op)
                        {
                            case LocalVariable lv:
                                Consider(lv);
                                break;
                            case FieldReference fr:
                                Consider(fr.Local);
                                break;
                            case MemoryOperand { Base: LocalVariable mb }:
                                Consider(mb);
                                break;
                        }
                    }
                    if (instr.Destination is LocalVariable destLv)
                        Consider(destLv);
                    if (instr.Destination is MemoryOperand { Base: LocalVariable destBase })
                        Consider(destBase);
                }
            }

            if (_method.ReturnType is not { Namespace: "System", Name: "Void" } && !map.ContainsKey("returnValue"))
            {
                var retType = UnwrapLocalType(_method.ReturnType);
                var isBool = retType is { Namespace: "System", Name: "Boolean" };
                map["returnValue"] = (retType, isBool);
            }

            return map;
        }

        private static TypeAnalysisContext? UnwrapLocalType(TypeAnalysisContext? type)
        {
            if (type is ByRefTypeAnalysisContext byRef)
                type = byRef.ElementType;
            if (type is PointerTypeAnalysisContext or null)
                return type;
            if (type is { Namespace: "System", Name: "Void" })
                return null;
            return type;
        }

        private bool IsUsableLocalType(TypeAnalysisContext? type)
        {
            if (type == null || type is { Namespace: "System", Name: "Void" })
                return false;

            if (type is PointerTypeAnalysisContext)
                return false;

            if (type is WrappedTypeAnalysisContext wrapped)
                return IsUsableLocalType(wrapped.ElementType);

            if (type is GenericParameterTypeAnalysisContext gp)
            {
                return (_method.GenericParameters.Any(p => p.Name == gp.Name))
                    || (_method.DeclaringType?.GenericParameters.Any(p => p.Name == gp.Name) == true);
            }

            if (type is GenericInstanceTypeAnalysisContext gi)
                return gi.GenericArguments.All(IsUsableLocalType);

            return true;
        }

        private static HashSet<string> CollectUsedStandaloneIdentifiers(string code, out List<string> ordered)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            ordered = new List<string>();
            var n = code.Length;
            var i = 0;

            while (i < n)
            {
                var c = code[i];

                // Skip line comments
                if (c == '/' && i + 1 < n && code[i + 1] == '/')
                {
                    i += 2;
                    while (i < n && code[i] != '\n')
                        i++;
                    continue;
                }

                // Skip block comments
                if (c == '/' && i + 1 < n && code[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < n && !(code[i] == '*' && code[i + 1] == '/'))
                        i++;
                    i = Math.Min(n, i + 2);
                    continue;
                }

                // Skip string literals
                if (c == '"')
                {
                    i++;
                    while (i < n)
                    {
                        if (code[i] == '\\')
                            i += 2;
                        else if (code[i] == '"')
                        {
                            i++;
                            break;
                        }
                        else
                            i++;
                    }
                    continue;
                }

                // Skip char literals
                if (c == '\'')
                {
                    i++;
                    while (i < n)
                    {
                        if (code[i] == '\\')
                            i += 2;
                        else if (code[i] == '\'')
                        {
                            i++;
                            break;
                        }
                        else
                            i++;
                    }
                    continue;
                }

                if (c == '@' && i + 1 < n && (char.IsLetter(code[i + 1]) || code[i + 1] == '_'))
                {
                    var prevIsDot = i > 0 && code[i - 1] == '.';
                    var start = i;
                    i += 2;
                    while (i < n && (char.IsLetterOrDigit(code[i]) || code[i] == '_'))
                        i++;
                    if (!prevIsDot)
                    {
                        var ident = code[start..i];
                        if (seen.Add(ident))
                            ordered.Add(ident);
                    }
                    continue;
                }

                if (char.IsLetter(c) || c == '_')
                {
                    var prevIsDot = i > 0 && code[i - 1] == '.';
                    var start = i;
                    i++;
                    while (i < n && (char.IsLetterOrDigit(code[i]) || code[i] == '_'))
                        i++;
                    if (!prevIsDot)
                    {
                        var ident = code[start..i];
                        if (seen.Add(ident))
                            ordered.Add(ident);
                    }
                    continue;
                }

                i++;
            }

            return seen;
        }

        private void DetectUnityNullCheckPatterns(ISILControlFlowGraph cfg)
        {
            // Pattern: 
            //   classLocal = receiver  (where classLocal.Type is RuntimeClassTypeAnalysisContext)
            //   flagLocal = [classLocal + 0x133] & 4   (And on MemoryOperand with that offset)
            //   ... CheckEqual(flagLocal, 0) ...  (null check)
            //
            // Also detects:
            //   [classLocal + 0xE0] (type initialization flag)
            //   [classLocal + other_offsets] (IL2CPP metadata accesses)

            var classToLocal = new Dictionary<string, LocalVariable>();

            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    // Detect: classLocal = receiver
                    if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                        && instr.Operands[0] is LocalVariable classLocal
                        && classLocal.Type is RuntimeClassTypeAnalysisContext)
                    {
                        var className = FormatLocalName(classLocal);
                        var receiverName = instr.Operands[1] is LocalVariable recv
                            ? FormatLocalName(recv)
                            : FormatOperand(instr.Operands[1]);
                        classToLocal[className] = classLocal;
                        _unityNullCheckReceivers[className] = receiverName;
                        _boilerplateInstructionIndices.Add(instr.Index);
                    }

                    // Detect: flagLocal = And(Memory(classLocal, 0x133), 4)
                    if (instr.OpCode == OpCode.And && instr.Operands.Count >= 3
                        && instr.Operands[0] is LocalVariable flagLocal
                        && instr.Operands[2] is ulong mask && mask == 4
                        && instr.Operands[1] is MemoryOperand mem
                        && mem.Base is LocalVariable baseLocal
                        && baseLocal.Type is RuntimeClassTypeAnalysisContext
                        && mem.Addend == 0x133)
                    {
                        var flagName = FormatLocalName(flagLocal);
                        _nullCheckFlags.Add(flagName);
                        _boilerplateInstructionIndices.Add(instr.Index);
                    }

                    // Detect: any MemoryOperand with RuntimeClassTypeAnalysisContext base (IL2CPP metadata access)
                    // These include [type + 0xE0] (is_initialized), [type + 0x133] (null check flag), etc.
                    MarkMetadataAccessInstructions(instr);
                }
            }
        }

        private void MarkMetadataAccessInstructions(Instruction instr)
        {
            // Only suppress non-comparison metadata accesses
            // Comparison instructions (CheckEqual etc) are handled by FindConditionExpression
            if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                or OpCode.CheckGreater or OpCode.CheckLess
                or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual)
                return;

            foreach (var operand in instr.Operands)
            {
                if (operand is MemoryOperand mem && mem.Base is LocalVariable baseLocal
                    && baseLocal.Type is RuntimeClassTypeAnalysisContext)
                {
                    _boilerplateInstructionIndices.Add(instr.Index);
                }
            }
        }

        /// <summary>
        /// Aggressive copy propagation: eliminates redundant local-to-local Move instructions
        /// that survive the existing Simplifier.InlineLocals pass (which is blocked by
        /// multiply-defined locals at join blocks after phi destruction).
        /// 
        /// This is safe for output purposes because we only propagate when:
        /// 1. Both source and dest are simple LocalVariables (not field refs, not memory)
        /// 2. The source is defined exactly once in the method (no path-dependent values)
        /// 3. The source is not 'this' or 'returnValue'
        /// </summary>
        private void PerformCopyPropagation(ISILControlFlowGraph cfg)
        {
            // Count definitions per local across all blocks
            var definitionCounts = new Dictionary<string, int>();
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                        && instr.Operands[0] is LocalVariable dest
                        && instr.Operands[1] is LocalVariable source)
                    {
                        var destName = dest.Name;
                        definitionCounts.TryGetValue(destName, out var count);
                        definitionCounts[destName] = count + 1;
                    }
                }
            }

            // Also count non-Move definitions (field writes, calls, etc.)
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.OpCode == OpCode.Move)
                        continue;
                    if (instr.Destination is LocalVariable dest)
                    {
                        var destName = dest.Name;
                        definitionCounts.TryGetValue(destName, out var count);
                        definitionCounts[destName] = count + 1;
                    }
                }
            }

            // In a compiler-generated state machine the captured enclosing instance lives in the
            // <>4__this field. The native code loads it into a register once (e.g. `mov rbx,[rdi+20h]`)
            // and reuses that register directly, so it surfaces as a local that is used but never
            // defined and whose type equals the <>4__this field type. Alias every such local to
            // 'this' so `local.member` renders as `this.member`.
            if (_isDisplayClass)
            {
                var capturedType = _method.DeclaringType?.Fields
                    .FirstOrDefault(f => f.Name == "<>4__this")?.FieldType;
                if (capturedType != null)
                {
                    foreach (var block in cfg.Blocks)
                    {
                        foreach (var instr in block.Instructions)
                        {
                            foreach (var op in instr.Operands)
                            {
                                var local = op switch
                                {
                                    LocalVariable lv => lv,
                                    FieldReference fr => fr.Local,
                                    MemoryOperand { Base: LocalVariable mb } => mb,
                                    _ => null
                                };
                                if (local == null || local.IsThis || local.Type == null)
                                    continue;
                                if (local.Type.FullName == capturedType.FullName
                                    && !definitionCounts.ContainsKey(local.Name))
                                    _outerThisAliases.Add(local.Name);
                            }
                        }
                    }
                }
            }

            // Find propagatable copies: Move dest, source where:
            // - source has exactly 1 definition (this Move)
            // - dest has exactly 1 definition (this Move)
            // - neither is 'this' or 'returnValue'
            var propagatable = new HashSet<(string dest, string source)>();

            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.OpCode != OpCode.Move || instr.Operands.Count < 2)
                        continue;

                    // Detect: dest = <displayClass>.<>4__this → the captured outer 'this' in a
                    // compiler-generated state machine. Mark dest as an outer-this alias so later
                    // `dest.member` reads render as `this.member`. The read of <>4__this can be
                    // either a resolved FieldReference or an unresolved offset-based MemoryOperand.
                    if (_isDisplayClass && instr.Operands[0] is LocalVariable outerDest && !outerDest.IsThis
                        && IsCapturedOuterThisRead(instr.Operands[1]))
                    {
                        _outerThisAliases.Add(outerDest.Name);
                        continue;
                    }

                    if (instr.Operands[0] is not LocalVariable dest || instr.Operands[1] is not LocalVariable source)
                        continue;

                    // Detect: dest = this → mark dest as a this-alias
                    if (source.IsThis && !dest.IsThis)
                    {
                        _thisAliases.Add(dest.Name);
                        _boilerplateInstructionIndices.Add(instr.Index);
                        continue;
                    }

                    if (dest.IsThis || source.IsThis || dest.IsReturn || source.IsReturn)
                        continue;

                    var destName = dest.Name;
                    var sourceName = source.Name;

                    // Source must be defined exactly once
                    if (!definitionCounts.TryGetValue(sourceName, out var srcDefs) || srcDefs != 1)
                        continue;

                    // Dest must be defined exactly once
                    if (!definitionCounts.TryGetValue(destName, out var destDefs) || destDefs != 1)
                        continue;

                    propagatable.Add((destName, sourceName));
                }
            }

            // Build transitive alias map
            foreach (var (dest, source) in propagatable)
            {
                // Follow the chain: if source is itself aliased, use its root
                var root = source;
                var visited = new HashSet<string> { dest };
                while (_copyAliases.TryGetValue(root, out var next) && visited.Add(root))
                    root = next;

                _copyAliases[dest] = root;

                // Mark all Move instructions that define 'dest' as boilerplate
                MarkCopyMovesAsBoilerplate(cfg, dest);
            }
        }

        private void MarkCopyMovesAsBoilerplate(ISILControlFlowGraph cfg, string destName)
        {
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                        && instr.Operands[0] is LocalVariable dest
                        && dest.Name == destName
                        && instr.Operands[1] is LocalVariable)
                    {
                        _boilerplateInstructionIndices.Add(instr.Index);
                    }
                }
            }
        }

        /// <summary>
        /// Computes the set of locals that are provably boolean-valued. IL2CPP represents `bool` in
        /// `int` locals, so a local assigned only `true`/`false`/comparison-results/boolean fields
        /// and used only in boolean contexts (`== 0`, `!= 0`, logical ops, conditions) is really a
        /// `bool`. Knowing this lets us render `if (flag != 0)` as `if (flag)` and `flag == 0` as
        /// `!flag`. The analysis is intentionally conservative (a local is only marked if ALL its
        /// defs and ALL its uses are boolean) so it never mis-classifies a genuine integer.
        /// </summary>
        private void ComputeBooleanLocals(ISILControlFlowGraph cfg)
        {
            var defs = new Dictionary<LocalVariable, List<Instruction>>();
            var uses = new Dictionary<LocalVariable, List<Instruction>>();

            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (instr.Destination is LocalVariable d)
                    {
                        if (!defs.TryGetValue(d, out var dl))
                            defs[d] = dl = new List<Instruction>();
                        dl.Add(instr);
                    }
                    foreach (var s in instr.Sources)
                    {
                        if (s is LocalVariable u)
                        {
                            if (!uses.TryGetValue(u, out var ul))
                                uses[u] = ul = new List<Instruction>();
                            ul.Add(instr);
                        }
                    }
                }
            }

            var set = new HashSet<LocalVariable>();
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var kv in defs)
                {
                    var local = kv.Key;
                    var defOk = kv.Value.All(d => DefIsBoolean(d, set));
                    var useOk = !uses.TryGetValue(local, out var ul) || ul.All(u => UseIsBoolean(u, local, set));
                    var want = defOk && useOk;
                    if (want && !set.Contains(local))
                    {
                        set.Add(local);
                        changed = true;
                    }
                    else if (!want && set.Contains(local))
                    {
                        set.Remove(local);
                        changed = true;
                    }
                }
            }

            _booleanLocals = set;
        }

        private bool DefIsBoolean(Instruction instr, HashSet<LocalVariable> set)
        {
            return instr.OpCode switch
            {
                OpCode.Move => OperandIsBoolExpr(instr.Operands.Count > 1 ? instr.Operands[1] : null, set),
                OpCode.CheckEqual or OpCode.CheckNotEqual or OpCode.CheckGreater or OpCode.CheckLess
                    or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual => true,
                OpCode.Not => true,
                OpCode.And or OpCode.Or or OpCode.Xor =>
                    OperandIsBoolExpr(instr.Operands.Count > 1 ? instr.Operands[1] : null, set)
                    && OperandIsBoolExpr(instr.Operands.Count > 2 ? instr.Operands[2] : null, set),
                OpCode.Call => CallReturnsBool(instr),
                _ => false
            };
        }

        private bool OperandIsBoolExpr(object? operand, HashSet<LocalVariable> set)
        {
            if (operand == null)
                return false;
            if (operand is bool)
                return true;
            if (IsBooleanZero(operand))
                return true;
            if (operand is LocalVariable lv && set.Contains(lv))
                return true;
            if (IsBooleanType(operand))
                return true;
            if (operand is MemoryOperand mem && mem.Base is LocalVariable baseLocal)
            {
                var type = baseLocal.Type ?? (baseLocal.IsThis || (!_method.IsStatic && !_outerThisAliases.Contains(baseLocal.Name)) ? _method.DeclaringType : null);
                if (type != null)
                {
                    var field = FindFieldByOffset(type, mem.Addend);
                    if (field?.FieldType?.Name == "Boolean")
                        return true;
                }
            }
            return false;
        }

        private static bool CallReturnsBool(Instruction instr)
        {
            if (instr.Operands.Count < 1)
                return false;
            return instr.Operands[0] switch
            {
                MethodAnalysisContext m => m.ReturnType?.Name == "Boolean",
                _ => false
            };
        }

        private static bool UseIsBoolean(Instruction instr, LocalVariable local, HashSet<LocalVariable> set)
        {
            if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual or OpCode.CheckGreater or OpCode.CheckLess
                or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual)
                return true;
            if (instr.OpCode == OpCode.Not)
                return true;
            if (instr.OpCode == OpCode.ConditionalJump)
                return true;
            // A local used as the source of a value-preserving copy or logical op keeps its
            // boolean-ness, so it's a boolean use even before the destination is classified.
            // (Arithmetic ops — Add/Sub/Mul/Div/Shift — are deliberately excluded so genuine
            // integers used in math are never swept into the boolean set.)
            if (instr.OpCode == OpCode.Move || instr.OpCode is OpCode.And or OpCode.Or or OpCode.Xor)
            {
                if (ReferenceEquals(instr.Destination, local))
                    return instr.Destination is LocalVariable d && (set.Contains(d) || IsBooleanType(d));
                return true;
            }
            return false;
        }

        /// <summary>
        /// Computes, for each basic block, the value held by the method's dedicated return local at
        /// the block's exit. This lets us inline `return returnValue;` even when the assignment to
        /// the return local happens in a different (predecessor) block, which is how IL2CPP lowers
        /// many returns.
        ///
        /// Merge blocks (multiple predecessors with differing values) are left as null so the
        /// original `return returnValue;` is preserved rather than emitting a wrong constant.
        /// </summary>
        private void ComputeReturnValueFlow(ISILControlFlowGraph cfg)
        {
            LocalVariable? ret = null;
            var instrToBlock = new Dictionary<Instruction, Block>();
            var returnLocals = new HashSet<LocalVariable>();
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    instrToBlock[instr] = block;
                    if (instr.Destination is LocalVariable d && d.IsReturn)
                        returnLocals.Add(d);
                    // The return local is the operand of any `return` instruction. Using the operand
                    // (rather than relying on IsReturn) is more robust across IL2CPP lowering styles.
                    if (instr.OpCode == OpCode.Return && instr.Operands.Count > 0
                        && instr.Operands[0] is LocalVariable rl)
                        returnLocals.Add(rl);
                }
            }

            // Use the single distinct return local. IL2CPP funnels every return through one local;
            // if several distinct locals appear (rare), bail out and keep `return returnValue;`.
            if (returnLocals.Count == 1)
                ret = returnLocals.First();

            if (ret == null)
                return;

            _returnLocal = ret;
            _instrToBlock = instrToBlock;

            // If the return local is defined exactly once in the whole method, that value is what
            // every return yields - safe even across join blocks.
            var defCount = 0;
            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    if (_boilerplateInstructionIndices.Contains(instr.Index))
                        continue;
                    if (instr.Destination is LocalVariable d && d == ret)
                    {
                        var rhs = FormatReturnRhs(instr);
                        if (rhs != null)
                        {
                            defCount++;
                            _singleReturnValue = rhs;
                        }
                    }
                }
            }
            if (defCount != 1)
                _singleReturnValue = null;

            var flow = new Dictionary<Block, string?>();
            var changed = true;
            var guard = 0;
            while (changed && guard++ < cfg.Blocks.Count * 4 + 16)
            {
                changed = false;
                foreach (var block in cfg.Blocks)
                {
                    string? val = null;
                    var hasOwnDef = false;

                    // Last (non-boilerplate) assignment to the return local within this block wins.
                    foreach (var instr in block.Instructions)
                    {
                        if (_boilerplateInstructionIndices.Contains(instr.Index))
                            continue;
                        if (instr.Destination is LocalVariable dest && dest == ret)
                        {
                            var rhs = FormatReturnRhs(instr);
                            if (rhs != null)
                            {
                                val = rhs;
                                hasOwnDef = true;
                            }
                        }
                    }

                    // No own definition: inherit from predecessors. If there's exactly one, or if
                    // every predecessor agrees on the same (non-null) value, use it. Disagreement
                    // (a real phi) leaves it null so `return returnValue;` is preserved.
                    if (!hasOwnDef && block.Predecessors.Count > 0)
                    {
                        string? common = null;
                        var allSame = true;
                        foreach (var pred in block.Predecessors)
                        {
                            flow.TryGetValue(pred, out var pv);
                            if (pv == null)
                            {
                                allSame = false;
                                break;
                            }
                            if (common == null)
                                common = pv;
                            else if (common != pv)
                            {
                                allSame = false;
                                break;
                            }
                        }
                        if (allSame)
                            val = common;
                    }

                    if (!flow.TryGetValue(block, out var old) || old != val)
                    {
                        flow[block] = val;
                        changed = true;
                    }
                }
            }

            _returnValueFlow = flow;
        }

        private void GenerateBlock(IndentedTextWriter writer, Block block, HashSet<Block> visitedBlocks, ref int indentLevel, Block? stopBlock = null)
        {
            if (block == stopBlock)
                return;

            if (!visitedBlocks.Add(block))
                return;

            var indent = GetIndent(indentLevel);

            // Find the comparison instruction that feeds the ConditionalJump (if any)
            Instruction? redundantComparison = null;
            var lastInstr = block.Instructions.LastOrDefault();
            if (lastInstr?.OpCode == OpCode.ConditionalJump && block.Successors.Count >= 2)
            {
                redundantComparison = FindFeedingComparison(block);
            }

            // Detect guarded switch pattern: TwoWay bounds check (`cmp idx, max; ja default`)
            // immediately followed by an IndirectJump dispatch block (`falseBlock`).
            Block? guardedSwitchTrueBlock = null;
            Block? guardedSwitchFalseBlock = null;
            Instruction? guardedSwitchInstr = null;
            SwitchJumpTable? guardedSwitchTable = null;
            string? unwrappedSwitchExpr = null;
            var unwrappedCaseOffset = 0;

            if (lastInstr?.OpCode == OpCode.ConditionalJump && block.Successors.Count >= 2)
            {
                ResolveConditionalSuccessors(block, lastInstr, out guardedSwitchTrueBlock, out guardedSwitchFalseBlock);
                if (TryMatchGuardedSwitch(guardedSwitchTrueBlock, guardedSwitchFalseBlock, out guardedSwitchInstr, out guardedSwitchTable))
                {
                    if (TryUnwrapCaseOffset(block, guardedSwitchInstr, guardedSwitchTable, redundantComparison, out var origExpr, out var offset))
                    {
                        unwrappedSwitchExpr = origExpr;
                        unwrappedCaseOffset = offset;
                    }
                }
                else
                {
                    guardedSwitchInstr = null;
                    guardedSwitchTable = null;
                }
            }

            // Return value inlining: detect "returnValue = expr; return returnValue;" pattern
            if (lastInstr?.OpCode == OpCode.Return
                && lastInstr.Operands.Count > 0 && lastInstr.Operands[0] is LocalVariable retLocal)
            {
                if (block.Instructions.Count < 2)
                    return;

                // Find the instruction that assigns to the return variable
                for (var j = block.Instructions.Count - 2; j >= 0; j--)
                {
                    var prevInstr = block.Instructions[j];
                    if (prevInstr.OpCode == OpCode.Move && prevInstr.Operands.Count >= 2
                        && prevInstr.Operands[0] is LocalVariable destLocal
                        && destLocal == retLocal
                        && prevInstr.Operands[1] is LocalVariable srcLocal)
                    {
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"return {FormatOperand(srcLocal)};");
                        return;
                    }
                    // Also handle Call that assigns to return variable
                    if (prevInstr.OpCode is OpCode.Call or OpCode.Newobj
                        && prevInstr.Operands.Count >= 1
                        && prevInstr.Operands[0] is LocalVariable callDest
                        && callDest == retLocal)
                    {
                        // Emit the call and return
                        GenerateInstruction(writer, prevInstr, ref indentLevel);
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"return {FormatOperand(callDest)};");
                        return;
                    }
                }
            }

            // Check if this block is a natural loop header
            if (_loopsByHeader != null && _loopsByHeader.TryGetValue(block, out var naturalLoop)
                && !visitedBlocks.Contains(naturalLoop.BackEdgeBlock)
                && lastInstr?.OpCode == OpCode.ConditionalJump && block.Successors.Count >= 2)
            {
                var bodySucc = block.Successors.FirstOrDefault(s => naturalLoop.LoopBody.Contains(s));
                var exitSucc = block.Successors.FirstOrDefault(s => !naturalLoop.LoopBody.Contains(s));
                if (bodySucc != null && exitSucc != null)
                {
                    var loopConditionExpr = FindConditionExpression(block);
                    if (loopConditionExpr != null)
                    {
                        Block? jumpTarget = lastInstr.Operands.Count > 0 && lastInstr.Operands[0] is Block bt ? bt : null;
                        var loopCond = jumpTarget == exitSucc ? NegateConditionExpression(block) : loopConditionExpr;

                        // Emit loop header instructions (excluding redundant comparison and the conditional jump)
                        foreach (var instruction in block.Instructions)
                        {
                            if (instruction == redundantComparison) continue;
                            if (_boilerplateInstructionIndices.Contains(instruction.Index)) continue;
                            if (instruction == lastInstr) continue;
                            GenerateInstruction(writer, instruction, ref indentLevel);
                        }

                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"while ({loopCond})");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;

                        GenerateBlock(writer, bodySucc, visitedBlocks, ref indentLevel, exitSucc);

                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");

                        if (exitSucc != stopBlock && !visitedBlocks.Contains(exitSucc) && exitSucc != _method.ControlFlowGraph!.ExitBlock)
                            GenerateBlock(writer, exitSucc, visitedBlocks, ref indentLevel, stopBlock);

                        return;
                    }
                }
            }

            foreach (var instruction in block.Instructions)
            {
                if (instruction == redundantComparison)
                    continue;
                if (_boilerplateInstructionIndices.Contains(instruction.Index))
                    continue;
                if (instruction.OpCode == OpCode.IndirectJump)
                    continue;
                GenerateInstruction(writer, instruction, ref indentLevel);
            }

            if (guardedSwitchInstr != null && guardedSwitchTable != null && guardedSwitchFalseBlock != null)
            {
                visitedBlocks.Add(guardedSwitchFalseBlock);
                GenerateSwitchBlock(
                    writer,
                    guardedSwitchFalseBlock,
                    guardedSwitchInstr,
                    guardedSwitchTable,
                    guardedSwitchTrueBlock,
                    visitedBlocks,
                    ref indentLevel,
                    stopBlock,
                    unwrappedSwitchExpr,
                    unwrappedCaseOffset);
                return;
            }

            if (lastInstr?.OpCode == OpCode.IndirectJump
                && lastInstr.Operands.Count >= 2
                && lastInstr.Operands[1] is SwitchJumpTable directTable)
            {
                string? directExpr = null;
                var directOffset = 0;
                if (TryUnwrapCaseOffset(block, lastInstr, directTable, null, out var origExpr, out var offset))
                {
                    directExpr = origExpr;
                    directOffset = offset;
                }

                GenerateSwitchBlock(
                    writer,
                    block,
                    lastInstr,
                    directTable,
                    null,
                    visitedBlocks,
                    ref indentLevel,
                    stopBlock,
                    directExpr,
                    directOffset);
                return;
            }

            if (lastInstr?.OpCode == OpCode.ConditionalJump && block.Successors.Count >= 2)
            {
                var conditionExpr = FindConditionExpression(block);
                if (conditionExpr != null)
                {
                    // Read the actual jump target from the ConditionalJump instruction's operand.
                    // The CFG successor ordering is inconsistent (sometimes Successors[0] = fall-through,
                    // sometimes Successors[0] = jump target), so we must read the operand directly.
                    Block? trueBlock = null;
                    Block? falseBlock = null;
                    if (lastInstr.Operands.Count > 0 && lastInstr.Operands[0] is Block jumpTarget)
                    {
                        trueBlock = jumpTarget;
                        falseBlock = block.Successors.FirstOrDefault(s => s != jumpTarget);
                    }
                    if (trueBlock == null || falseBlock == null)
                    {
                        trueBlock = block.Successors.Count > 1 ? block.Successors[1] : block.Successors[0];
                        falseBlock = block.Successors[0];
                    }

                    // C# `this` can never be null, so IL2CPP's injected `this == null` / `this != null`
                    // guards are always-dead boilerplate. Drop the conditional and keep only the
                    // reachable branch.
                    if (conditionExpr == "this == null")
                    {
                        if (!visitedBlocks.Contains(falseBlock))
                            GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }
                    if (conditionExpr == "this != null")
                    {
                        if (!visitedBlocks.Contains(trueBlock))
                            GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    // Post-dominator merge block (including triangle-if where ipdom equals one branch)
                    Block? mergeBlock = null;
                    var ipdomIsTrueTriangle = false;
                    var ipdomIsFalseTriangle = false;
                    if (_dominatorInfo != null && _dominatorInfo.ImmediatePostDominators.TryGetValue(block, out var ipdom))
                    {
                        if (ipdom != null && ipdom != _method.ControlFlowGraph!.ExitBlock && !IsThrowOrInterruptBlock(ipdom))
                        {
                            mergeBlock = ipdom;
                            ipdomIsTrueTriangle = ReferenceEquals(ipdom, trueBlock);
                            ipdomIsFalseTriangle = ReferenceEquals(ipdom, falseBlock);
                        }
                    }

                    // Simplification: if true block is effectively empty, negate condition
                    var trueBlockEmpty = IsBlockEffectivelyEmpty(trueBlock);
                    var falseBlockEmpty = IsBlockEffectivelyEmpty(falseBlock);

                    if (trueBlockEmpty && falseBlockEmpty)
                    {
                        // Both blocks empty - skip to merge block
                        if (mergeBlock != null && mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                            GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    // Constant condition folding: if (true) / if (false)
                    if (conditionExpr == "true")
                    {
                        if (trueBlockEmpty)
                        {
                            if (!visitedBlocks.Contains(falseBlock))
                                GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, stopBlock);
                        }
                        else
                        {
                            GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, stopBlock);
                        }
                        return;
                    }
                    if (conditionExpr == "false")
                    {
                        if (!falseBlockEmpty && !visitedBlocks.Contains(falseBlock))
                        {
                            GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, stopBlock);
                        }
                        return;
                    }

                    // Guard-clause optimization: when the true branch is just a single early exit
                    // (return/continue/break) and the false branch holds the real logic, emit the
                    // guard first and then the false body inline - this removes the degenerate
                    // `if (cond) { return; } else { ... }` wrapper Unity's null-check pattern leaves.
                    if (!trueBlockEmpty && !falseBlockEmpty && IsSingleEarlyExit(trueBlock))
                    {
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"if ({conditionExpr})");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;
                        GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, stopBlock);
                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");
                        if (!visitedBlocks.Contains(falseBlock))
                            GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    // Triangle `if (!cond) { falseBlock }`: trueBlock IS the continuation (mergeBlock).
                    if (ipdomIsTrueTriangle && mergeBlock != null)
                    {
                        if (!falseBlockEmpty && !visitedBlocks.Contains(falseBlock))
                        {
                            var negatedCondition = NegateConditionExpression(block);
                            writer.Write(GetIndent(indentLevel));
                            writer.WriteLine($"if ({negatedCondition})");
                            writer.Write(GetIndent(indentLevel));
                            writer.WriteLine("{");
                            indentLevel++;
                            GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, mergeBlock);
                            indentLevel--;
                            writer.Write(GetIndent(indentLevel));
                            writer.WriteLine("}");
                        }

                        if (mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                            GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    // Triangle `if (cond) { trueBlock }`: falseBlock IS the continuation (mergeBlock).
                    if (ipdomIsFalseTriangle && mergeBlock != null)
                    {
                        if (!trueBlockEmpty && !visitedBlocks.Contains(trueBlock))
                        {
                            writer.Write(GetIndent(indentLevel));
                            writer.WriteLine($"if ({conditionExpr})");
                            writer.Write(GetIndent(indentLevel));
                            writer.WriteLine("{");
                            indentLevel++;
                            GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, mergeBlock);
                            indentLevel--;
                            writer.Write(GetIndent(indentLevel));
                            writer.WriteLine("}");
                        }

                        if (mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                            GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    if (trueBlockEmpty && !visitedBlocks.Contains(falseBlock))
                    {
                        var negatedCondition = NegateConditionExpression(block);
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"if ({negatedCondition})");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;
                        GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, mergeBlock ?? stopBlock);
                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");

                        if (mergeBlock != null && mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                            GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    if (!trueBlockEmpty && falseBlockEmpty)
                    {
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"if ({conditionExpr})");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;
                        GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, mergeBlock ?? stopBlock);
                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");

                        if (mergeBlock != null && mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                            GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                        return;
                    }

                    writer.Write(GetIndent(indentLevel));
                    writer.WriteLine($"if ({conditionExpr})");
                    writer.Write(GetIndent(indentLevel));
                    writer.WriteLine("{");
                    indentLevel++;
                    GenerateBlock(writer, trueBlock, visitedBlocks, ref indentLevel, mergeBlock ?? stopBlock);
                    indentLevel--;
                    writer.Write(GetIndent(indentLevel));
                    writer.WriteLine("}");

                    if (!falseBlockEmpty && !visitedBlocks.Contains(falseBlock))
                    {
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("else");
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("{");
                        indentLevel++;
                        GenerateBlock(writer, falseBlock, visitedBlocks, ref indentLevel, mergeBlock ?? stopBlock);
                        indentLevel--;
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine("}");
                    }

                    if (mergeBlock != null && mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock))
                        GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
                    return;
                }
            }

            foreach (var successor in block.Successors)
            {
                if (successor != _method.ControlFlowGraph!.ExitBlock && successor != stopBlock && !visitedBlocks.Contains(successor))
                    GenerateBlock(writer, successor, visitedBlocks, ref indentLevel, stopBlock);
            }
        }

        private static void ResolveConditionalSuccessors(Block block, Instruction condJump, out Block trueBlock, out Block falseBlock)
        {
            Block? tBlock = null;
            Block? fBlock = null;
            if (condJump.Operands.Count > 0 && condJump.Operands[0] is Block jumpTarget)
            {
                tBlock = jumpTarget;
                fBlock = block.Successors.FirstOrDefault(s => s != jumpTarget);
            }

            if (tBlock == null || fBlock == null)
            {
                tBlock = block.Successors.Count > 1 ? block.Successors[1] : block.Successors[0];
                fBlock = block.Successors[0];
            }

            trueBlock = tBlock;
            falseBlock = fBlock;
        }

        private bool TryMatchGuardedSwitch(
            Block trueBlock,
            Block falseBlock,
            out Instruction switchInstr,
            out SwitchJumpTable switchTable)
        {
            switchInstr = null!;
            switchTable = null!;

            if (falseBlock.Predecessors.Count != 1 || falseBlock.Instructions.Count == 0)
                return false;

            var last = falseBlock.Instructions[^1];
            if (last.OpCode != OpCode.IndirectJump || last.Operands.Count < 2 || last.Operands[1] is not SwitchJumpTable table)
                return false;

            if (!ReferenceEquals(table.DefaultTarget, trueBlock))
                return false;

            // Ensure falseBlock contains no side-effecting pre-switch instructions.
            var indexLocal = last.Operands[0] as LocalVariable;
            foreach (var instr in falseBlock.Instructions)
            {
                if (ReferenceEquals(instr, last))
                    continue;
                if (instr.OpCode == OpCode.Nop || _boilerplateInstructionIndices.Contains(instr.Index))
                    continue;
                if (indexLocal != null && instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                    && ReferenceEquals(instr.Operands[0], indexLocal))
                    continue;
                return false;
            }

            switchInstr = last;
            switchTable = table;
            return true;
        }

        private bool TryUnwrapCaseOffset(
            Block guardBlock,
            Instruction switchInstr,
            SwitchJumpTable table,
            Instruction? redundantCmp,
            out string originalExpr,
            out int caseOffset)
        {
            originalExpr = string.Empty;
            caseOffset = 0;

            if (table.CaseOffset == 0 || switchInstr.Operands.Count == 0)
                return false;

            if (switchInstr.Operands[0] is MemoryOperand directMem
                && directMem.Index == null && directMem.Scale == 0 && directMem.Base != null
                && unchecked((int)directMem.Addend) == -table.CaseOffset)
            {
                originalExpr = FormatOperand(directMem.Base);
                caseOffset = table.CaseOffset;
                return true;
            }

            if (switchInstr.Operands[0] is not LocalVariable idxLocal)
                return false;

            Instruction? defInstr = null;
            object? origOperand = null;

            foreach (var instr in guardBlock.Instructions)
            {
                if (!ReferenceEquals(instr.Destination, idxLocal))
                    continue;

                if (instr.OpCode == OpCode.Subtract && instr.Operands.Count >= 3
                    && TryGetSignedIntConstant(instr.Operands[2], out var subVal) && subVal == table.CaseOffset)
                {
                    defInstr = instr;
                    origOperand = instr.Operands[1];
                }
                else if (instr.OpCode == OpCode.Add && instr.Operands.Count >= 3
                    && TryGetSignedIntConstant(instr.Operands[2], out var addVal) && addVal == -table.CaseOffset)
                {
                    defInstr = instr;
                    origOperand = instr.Operands[1];
                }
                else if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                    && instr.Operands[1] is MemoryOperand leaMem
                    && leaMem.Index == null && leaMem.Scale == 0 && leaMem.Base != null
                    && unchecked((int)leaMem.Addend) == -table.CaseOffset)
                {
                    defInstr = instr;
                    origOperand = leaMem.Base;
                }
                else
                {
                    return false;
                }
            }

            if (defInstr == null || origOperand == null)
                return false;

            // Only unwrap if idxLocal is exclusively consumed by the guard comparison and the switch.
            var cfg = _method.ControlFlowGraph!;
            foreach (var b in cfg.Blocks)
            {
                foreach (var instr in b.Instructions)
                {
                    if (_boilerplateInstructionIndices.Contains(instr.Index))
                        continue;
                    if (ReferenceEquals(instr, defInstr) || ReferenceEquals(instr, switchInstr) || ReferenceEquals(instr, redundantCmp))
                        continue;

                    if (instr.Sources.Any(s => ReferenceEquals(s, idxLocal)))
                        return false;
                    if (instr.Operands.Any(op => op is MemoryOperand mem && (ReferenceEquals(mem.Base, idxLocal) || ReferenceEquals(mem.Index, idxLocal))))
                        return false;
                }
            }

            // Do not mark defInstr as boilerplate if origOperand is overwritten before switchInstr.
            _boilerplateInstructionIndices.Add(defInstr.Index);
            originalExpr = FormatOperand(origOperand);
            caseOffset = table.CaseOffset;
            return true;
        }

        private static bool TryGetSignedIntConstant(object operand, out int value)
        {
            switch (operand)
            {
                case int i:
                    value = i;
                    return true;
                case uint ui:
                    value = unchecked((int)ui);
                    return true;
                case long l when l is >= int.MinValue and <= int.MaxValue:
                    value = (int)l;
                    return true;
                case ulong ul when ul <= uint.MaxValue:
                    value = unchecked((int)(uint)ul);
                    return true;
                default:
                    value = 0;
                    return false;
            }
        }

        private void GenerateSwitchBlock(
            IndentedTextWriter writer,
            Block switchBlock,
            Instruction switchInstr,
            SwitchJumpTable table,
            Block? foldedDefaultBlock,
            HashSet<Block> visitedBlocks,
            ref int indentLevel,
            Block? stopBlock,
            string? unwrappedSwitchExpr,
            int unwrappedCaseOffset)
        {
            var switchExpr = unwrappedSwitchExpr ?? FormatOperand(switchInstr.Operands[0]);
            var mergeBlock = FindSwitchMergeBlock(switchBlock, table, foldedDefaultBlock);

            var caseGroups = new List<(Block Target, List<int> Values)>();
            var groupByTarget = new Dictionary<Block, List<int>>();

            for (var k = 0; k < table.Targets.Count; k++)
            {
                if (table.Targets[k] is not Block targetBlock)
                    continue;

                if (!groupByTarget.TryGetValue(targetBlock, out var values))
                {
                    values = [];
                    groupByTarget[targetBlock] = values;
                    caseGroups.Add((targetBlock, values));
                }

                values.Add(k + unwrappedCaseOffset);
            }

            writer.Write(GetIndent(indentLevel));
            writer.WriteLine($"switch ({switchExpr})");
            writer.Write(GetIndent(indentLevel));
            writer.WriteLine("{");
            indentLevel++;

            var caseStopBlock = mergeBlock ?? stopBlock;

            foreach (var (targetBlock, values) in caseGroups)
            {
                if (foldedDefaultBlock != null && ReferenceEquals(targetBlock, foldedDefaultBlock))
                    continue;

                foreach (var val in values)
                {
                    writer.Write(GetIndent(indentLevel));
                    writer.WriteLine($"case {val}:");
                }

                indentLevel++;
                EmitSwitchCaseBody(writer, targetBlock, visitedBlocks, ref indentLevel, caseStopBlock, mergeBlock);
                indentLevel--;
            }

            if (foldedDefaultBlock != null)
            {
                if (groupByTarget.TryGetValue(foldedDefaultBlock, out var defaultAliasValues))
                {
                    foreach (var val in defaultAliasValues)
                    {
                        writer.Write(GetIndent(indentLevel));
                        writer.WriteLine($"case {val}:");
                    }
                }

                writer.Write(GetIndent(indentLevel));
                writer.WriteLine("default:");

                indentLevel++;
                EmitSwitchCaseBody(writer, foldedDefaultBlock, visitedBlocks, ref indentLevel, caseStopBlock, mergeBlock);
                indentLevel--;
            }

            indentLevel--;
            writer.Write(GetIndent(indentLevel));
            writer.WriteLine("}");

            if (mergeBlock != null && mergeBlock != stopBlock && !visitedBlocks.Contains(mergeBlock) && mergeBlock != _method.ControlFlowGraph!.ExitBlock)
                GenerateBlock(writer, mergeBlock, visitedBlocks, ref indentLevel, stopBlock);
        }

        private void EmitSwitchCaseBody(
            IndentedTextWriter writer,
            Block targetBlock,
            HashSet<Block> visitedBlocks,
            ref int indentLevel,
            Block? caseStopBlock,
            Block? mergeBlock)
        {
            if (targetBlock == _method.ControlFlowGraph!.ExitBlock || ReferenceEquals(targetBlock, mergeBlock))
            {
                writer.Write(GetIndent(indentLevel));
                writer.WriteLine("break;");
                return;
            }

            if (visitedBlocks.Contains(targetBlock))
            {
                if (TryFindPureReturnInstruction(targetBlock, out var retInstr))
                {
                    WriteReturn(writer, retInstr, GetIndent(indentLevel));
                    return;
                }

                if (IsAcyclicReturningSubgraph(targetBlock, caseStopBlock))
                {
                    var isolatedVisited = new HashSet<Block>();
                    GenerateBlock(writer, targetBlock, isolatedVisited, ref indentLevel, caseStopBlock);
                    return;
                }

                writer.Write(GetIndent(indentLevel));
                writer.WriteLine($"// shared Block_{targetBlock.ID}");
                writer.Write(GetIndent(indentLevel));
                writer.WriteLine("break;");
                return;
            }

            // If targetBlock is a pure-return epilogue block (e.g. shared across cases and default),
            // emit its return without locking out other paths that also end in that epilogue.
            if (TryFindPureReturnInstruction(targetBlock, out var directRetInstr))
            {
                WriteReturn(writer, directRetInstr, GetIndent(indentLevel));
                return;
            }

            // If targetBlock is strictly downstream of mergeBlock and always returns (e.g. a shared
            // coroutine yield/return epilogue), emit it using an isolated visited set so post-switch
            // merge execution can still reach it.
            if (mergeBlock != null && IsReachable(mergeBlock, targetBlock, _method.ControlFlowGraph.ExitBlock) && IsAcyclicReturningSubgraph(targetBlock, caseStopBlock))
            {
                var isolatedVisited = new HashSet<Block>();
                GenerateBlock(writer, targetBlock, isolatedVisited, ref indentLevel, caseStopBlock);
                return;
            }

            GenerateBlock(writer, targetBlock, visitedBlocks, ref indentLevel, caseStopBlock);

            if (!BlockAlwaysReturns(targetBlock, caseStopBlock))
            {
                writer.Write(GetIndent(indentLevel));
                writer.WriteLine("break;");
            }
        }

        private Block? FindSwitchMergeBlock(Block switchBlock, SwitchJumpTable table, Block? foldedDefaultBlock)
        {
            var cfg = _method.ControlFlowGraph!;
            var caseEntries = new HashSet<Block>();
            foreach (var t in table.Targets)
            {
                if (t is Block b)
                    caseEntries.Add(b);
            }

            if (foldedDefaultBlock != null)
                caseEntries.Add(foldedDefaultBlock);

            var reachCount = new Dictionary<Block, int>();
            var minDistance = new Dictionary<Block, int>();

            foreach (var entry in caseEntries)
            {
                if (foldedDefaultBlock != null && ReferenceEquals(entry, foldedDefaultBlock))
                    continue;

                var seen = new HashSet<Block>();
                var q = new Queue<(Block Block, int Dist)>();
                q.Enqueue((entry, 0));
                seen.Add(entry);

                while (q.Count > 0)
                {
                    var (cur, dist) = q.Dequeue();
                    if (cur == cfg.ExitBlock)
                        continue;

                    if (!ReferenceEquals(cur, entry) && !ReferenceEquals(cur, switchBlock) && !caseEntries.Contains(cur) && !IsThrowOrInterruptBlock(cur))
                    {
                        reachCount[cur] = reachCount.TryGetValue(cur, out var c) ? c + 1 : 1;
                        if (!minDistance.TryGetValue(cur, out var prevDist) || dist < prevDist)
                            minDistance[cur] = dist;
                    }

                    foreach (var succ in cur.Successors)
                    {
                        if (succ != cfg.ExitBlock && seen.Add(succ))
                            q.Enqueue((succ, dist + 1));
                    }
                }
            }

            var candidates = reachCount
                .Where(kv => kv.Value >= 2)
                .Select(kv => kv.Key)
                .ToList();

            if (candidates.Count == 0)
            {
                if (_dominatorInfo != null
                    && _dominatorInfo.ImmediatePostDominators.TryGetValue(switchBlock, out var ipdom)
                    && ipdom != null
                    && ipdom != cfg.ExitBlock
                    && !caseEntries.Contains(ipdom))
                {
                    return ipdom;
                }
                return null;
            }

            // Prioritize maximum case reachability first, then pick the earliest convergence
            // block (not reachable from another candidate with the same reach count).
            var maxReach = candidates.Max(b => reachCount[b]);
            var topCandidates = candidates.Where(b => reachCount[b] == maxReach).ToList();
            var topSet = new HashSet<Block>(topCandidates);
            var earliestCandidates = topCandidates
                .Where(c => !IsReachableFromAnyOtherCandidate(c, topSet, cfg.ExitBlock))
                .ToList();

            var pool = earliestCandidates.Count > 0 ? earliestCandidates : topCandidates;

            // Avoid merging onto a trivial return block when a richer convergence block exists.
            var nonReturnPool = pool.Where(b => !TryFindPureReturnInstruction(b, out _)).ToList();
            if (nonReturnPool.Count > 0)
                pool = nonReturnPool;

            return pool
                .OrderBy(b => minDistance.GetValueOrDefault(b, int.MaxValue))
                .FirstOrDefault();
        }

        private static bool IsReachable(Block from, Block target, Block exitBlock)
        {
            if (ReferenceEquals(from, target))
                return true;

            var visited = new HashSet<Block> { from };
            var q = new Queue<Block>();
            q.Enqueue(from);
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                foreach (var succ in cur.Successors)
                {
                    if (ReferenceEquals(succ, target))
                        return true;
                    if (succ != exitBlock && visited.Add(succ))
                        q.Enqueue(succ);
                }
            }
            return false;
        }

        private static bool IsReachableFromAnyOtherCandidate(Block target, HashSet<Block> candidates, Block exitBlock)
        {
            foreach (var other in candidates)
            {
                if (ReferenceEquals(other, target))
                    continue;

                var visited = new HashSet<Block> { other };
                var q = new Queue<Block>();
                q.Enqueue(other);
                while (q.Count > 0)
                {
                    var cur = q.Dequeue();
                    foreach (var succ in cur.Successors)
                    {
                        if (ReferenceEquals(succ, target))
                            return true;
                        if (succ != exitBlock && visited.Add(succ))
                            q.Enqueue(succ);
                    }
                }
            }
            return false;
        }

        private bool TryFindPureReturnInstruction(Block block, out Instruction returnInstr)
        {
            returnInstr = null!;
            var cur = block;
            for (var hops = 0; hops < 4; hops++)
            {
                Instruction? meaningful = null;
                foreach (var instr in cur.Instructions)
                {
                    if (instr.OpCode == OpCode.Nop || _boilerplateInstructionIndices.Contains(instr.Index))
                        continue;

                    if (meaningful != null)
                        return false;

                    meaningful = instr;
                }

                if (meaningful == null)
                {
                    if (cur.Successors.Count == 1 && cur.Successors[0] != _method.ControlFlowGraph!.ExitBlock)
                    {
                        cur = cur.Successors[0];
                        continue;
                    }
                    return false;
                }

                if (meaningful.OpCode == OpCode.Return)
                {
                    returnInstr = meaningful;
                    return true;
                }

                if (meaningful.OpCode == OpCode.Jump && cur.Successors.Count == 1 && cur.Successors[0] != _method.ControlFlowGraph!.ExitBlock)
                {
                    cur = cur.Successors[0];
                    continue;
                }

                return false;
            }

            return false;
        }

        private bool IsThrowOrInterruptBlock(Block block)
        {
            if (block.Instructions.Count == 0)
                return false;

            var hasMeaningful = false;
            foreach (var instr in block.Instructions)
            {
                if (instr.OpCode == OpCode.Interrupt)
                    return true;
                if (instr.OpCode == OpCode.Nop || _boilerplateInstructionIndices.Contains(instr.Index))
                    continue;
                if (instr.OpCode is OpCode.Call or OpCode.CallVoid && instr.Operands.Count > 0)
                {
                    if (instr.Operands[0] is ulong addr && IsInfrastructureAddress(addr))
                    {
                        hasMeaningful = true;
                        continue;
                    }
                    if (instr.Operands[0] is string s && s is "__throw__" or "__rethrow__")
                        return true;
                }
                return false;
            }

            return hasMeaningful && block.Successors.Count <= 1 && (block.Successors.Count == 0 || block.Successors[0] == _method.ControlFlowGraph!.ExitBlock || block.Successors[0].Instructions.Any(i => i.OpCode == OpCode.Interrupt));
        }

        private bool IsAcyclicReturningSubgraph(Block startBlock, Block? stopBlock)
        {
            var exitBlock = _method.ControlFlowGraph!.ExitBlock;
            var visiting = new HashSet<Block>();
            var memo = new Dictionary<Block, bool>();

            bool Check(Block cur)
            {
                if (memo.TryGetValue(cur, out var cached))
                    return cached;
                if (ReferenceEquals(cur, stopBlock) || ReferenceEquals(cur, exitBlock))
                    return false;
                if (IsThrowOrInterruptBlock(cur))
                    return false;
                if (!visiting.Add(cur))
                    return false;

                var last = cur.Instructions.LastOrDefault();
                bool result;
                if (last?.OpCode == OpCode.Return)
                {
                    result = true;
                }
                else if (cur.Successors.Count == 0)
                {
                    result = false;
                }
                else
                {
                    result = cur.Successors.All(s => s != exitBlock && Check(s));
                }

                visiting.Remove(cur);
                memo[cur] = result;
                return result;
            }

            return Check(startBlock);
        }

        private bool BlockAlwaysReturns(Block startBlock, Block? stopBlock) => IsAcyclicReturningSubgraph(startBlock, stopBlock);

        private Block FollowEmptyTrampolines(Block block)
        {
            var cur = block;
            var visited = new HashSet<Block> { cur };
            var exitBlock = _method.ControlFlowGraph!.ExitBlock;

            while (cur.Successors.Count == 1 && cur.Successors[0] != exitBlock)
            {
                var isTrampoline = true;
                Instruction? jumpInstr = null;

                foreach (var instr in cur.Instructions)
                {
                    if (instr.OpCode == OpCode.Nop || instr.OpCode == OpCode.ShiftStack || _boilerplateInstructionIndices.Contains(instr.Index))
                        continue;
                    if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                        && instr.Operands[0] is LocalVariable dest && instr.Operands[1] is LocalVariable
                        && _copyAliases.ContainsKey(FormatLocalName(dest)))
                        continue;
                    if (instr.OpCode == OpCode.Jump && jumpInstr == null)
                    {
                        jumpInstr = instr;
                        continue;
                    }
                    isTrampoline = false;
                    break;
                }

                if (!isTrampoline)
                    break;

                var next = jumpInstr?.Operands.Count > 0 && jumpInstr.Operands[0] is Block targetBlock
                    ? targetBlock
                    : cur.Successors[0];

                if (next == exitBlock || !visited.Add(next))
                    break;

                cur = next;
            }

            return cur;
        }

        private bool IsBlockEffectivelyEmpty(Block block)
        {
            var resolved = FollowEmptyTrampolines(block);
            foreach (var instr in resolved.Instructions)
            {
                if (instr.OpCode == OpCode.Nop) continue;
                if (_boilerplateInstructionIndices.Contains(instr.Index)) continue;
                if (instr.OpCode is OpCode.Jump or OpCode.ShiftStack) continue;
                if (instr.OpCode == OpCode.Return && instr.Operands.Count == 0) continue;
                if (instr.OpCode == OpCode.Move && instr.Operands.Count >= 2
                    && instr.Operands[0] is LocalVariable dest && instr.Operands[1] is LocalVariable src
                    && _copyAliases.ContainsKey(FormatLocalName(dest))) continue;
                return false;
            }
            return true;
        }

        /// <summary>
        /// True when a block (following any metadata-guard jump trampolines) consists solely of a
        /// single early-exit statement (return), possibly wrapped in boilerplate. Used by the guard-clause optimization.
        /// </summary>
        private bool IsSingleEarlyExit(Block block)
        {
            var resolved = FollowEmptyTrampolines(block);
            var realInstrs = resolved.Instructions
                .Where(instr => !_boilerplateInstructionIndices.Contains(instr.Index)
                                && instr.OpCode != OpCode.Nop)
                .ToList();

            if (realInstrs.Count != 1)
                return false;

            return realInstrs[0].OpCode == OpCode.Return;
        }

        private string NegateConditionExpression(Block block)
        {
            for (var i = block.Instructions.Count - 1; i >= 0; i--)
            {
                var instr = block.Instructions[i];
                if (instr.OpCode is not (OpCode.CheckEqual or OpCode.CheckNotEqual
                    or OpCode.CheckGreater or OpCode.CheckLess
                    or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual))
                    continue;

                if (instr.Operands.Count < 3)
                    continue;

                if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual)
                {
                    object? boolOp = null;
                    object? zeroOp = null;
                    if (IsBooleanOperand(instr.Operands[1]) && IsBooleanZero(instr.Operands[2]))
                    {
                        boolOp = instr.Operands[1];
                        zeroOp = instr.Operands[2];
                    }
                    else if (IsBooleanOperand(instr.Operands[2]) && IsBooleanZero(instr.Operands[1]))
                    {
                        boolOp = instr.Operands[2];
                        zeroOp = instr.Operands[1];
                    }

                    if (boolOp != null)
                    {
                        var boolVal = GetBooleanZeroValue(zeroOp!);
                        var fieldExpr = FormatOperand(boolOp);

                        if (instr.OpCode == OpCode.CheckEqual)
                            return boolVal ? $"!{fieldExpr}" : fieldExpr;
                        else
                            return boolVal ? fieldExpr : $"!{fieldExpr}";
                    }
                }

                var left = FormatExprOperand(instr.Operands[1]);
                var right = FormatExprOperand(instr.Operands[2]);

                // Unity null-check pattern negation
                if (instr.Operands[1] is LocalVariable checkLocal && _nullCheckFlags.Contains(FormatLocalName(checkLocal))
                    && IsZeroComparison(instr.Operands[2]))
                {
                    var receiverName = _unityNullCheckReceivers.Values.FirstOrDefault();
                    if (receiverName != null)
                    {
                        if (instr.OpCode == OpCode.CheckEqual)
                            return $"{receiverName} == null";
                        else
                            return $"{receiverName} != null";
                    }
                }

                // IL2CPP metadata access pattern negation
                if (instr.Operands[1] is MemoryOperand metaMem && metaMem.Base is LocalVariable metaBase
                    && metaBase.Type is RuntimeClassTypeAnalysisContext
                    && IsZeroComparison(instr.Operands[2]))
                {
                    if (instr.OpCode == OpCode.CheckNotEqual)
                        return "false";
                    else
                        return "true";
                }

                if (IsZeroComparison(instr.Operands[2]) && IsLikelyReferenceType(instr.Operands[1]))
                    right = "null";
                else if (IsZeroComparison(instr.Operands[1]) && IsLikelyReferenceType(instr.Operands[2]))
                    left = "null";

                var op = instr.OpCode switch
                {
                    OpCode.CheckEqual => "!=",
                    OpCode.CheckNotEqual => "==",
                    OpCode.CheckGreater => "<=",
                    OpCode.CheckLess => ">=",
                    OpCode.CheckGreaterOrEqual => "<",
                    OpCode.CheckLessOrEqual => ">",
                    _ => "?"
                };

                return $"{left} {op} {right}";
            }

            return "true";
        }

        private Instruction? FindFeedingComparison(Block block)
        {
            for (var i = block.Instructions.Count - 1; i >= 0; i--)
            {
                var instr = block.Instructions[i];
                if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                    or OpCode.CheckGreater or OpCode.CheckLess
                    or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual)
                {
                    if (instr.Operands.Count >= 3 && instr.Operands[0] is LocalVariable condVar)
                    {
                        return instr;
                    }
                }
            }
            return null;
        }

        private string? FindConditionExpression(Block block)
        {
            for (var i = block.Instructions.Count - 1; i >= 0; i--)
            {
                var instr = block.Instructions[i];
                if (instr.OpCode is not (OpCode.CheckEqual or OpCode.CheckNotEqual
                    or OpCode.CheckGreater or OpCode.CheckLess
                    or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual))
                    continue;

                if (instr.Operands.Count < 3)
                    continue;

                // Boolean field/local pattern: boolExpr == 0 -> !boolExpr, boolExpr != 0 -> boolExpr
                // (handles both operand orders, e.g. `0 == flag`).
                if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual)
                {
                    object? boolOp = null;
                    object? zeroOp = null;
                    if (IsBooleanOperand(instr.Operands[1]) && IsBooleanZero(instr.Operands[2]))
                    {
                        boolOp = instr.Operands[1];
                        zeroOp = instr.Operands[2];
                    }
                    else if (IsBooleanOperand(instr.Operands[2]) && IsBooleanZero(instr.Operands[1]))
                    {
                        boolOp = instr.Operands[2];
                        zeroOp = instr.Operands[1];
                    }

                    if (boolOp != null)
                    {
                        var boolVal = GetBooleanZeroValue(zeroOp!);
                        var fieldExpr = FormatOperand(boolOp);

                        if (instr.OpCode == OpCode.CheckEqual)
                            return boolVal ? fieldExpr : $"!{fieldExpr}";
                        else
                            return boolVal ? $"!{fieldExpr}" : fieldExpr;
                    }
                }

                var left = FormatExprOperand(instr.Operands[1]);
                var right = FormatExprOperand(instr.Operands[2]);

                // Unity null-check pattern: flag == 0 -> receiver != null, flag != 0 -> receiver == null
                if (instr.Operands[1] is LocalVariable checkLocal && _nullCheckFlags.Contains(FormatLocalName(checkLocal))
                    && IsZeroComparison(instr.Operands[2]))
                {
                    var receiverName = _unityNullCheckReceivers.Values.FirstOrDefault();
                    if (receiverName != null)
                    {
                        if (instr.OpCode == OpCode.CheckEqual)
                            return $"{receiverName} != null";
                        else
                            return $"{receiverName} == null";
                    }
                }

                // IL2CPP metadata access pattern: [type + 0xE0] != 0 → always true (skip the check)
                if (instr.Operands[1] is MemoryOperand metaMem && metaMem.Base is LocalVariable metaBase
                    && metaBase.Type is RuntimeClassTypeAnalysisContext
                    && IsZeroComparison(instr.Operands[2]))
                {
                    // This is an IL2CPP internal type-check — always true in managed code
                    if (instr.OpCode == OpCode.CheckNotEqual)
                        return "true";
                    else
                        return "false";
                }

                // Null check for reference types
                if (IsZeroComparison(instr.Operands[2]) && IsLikelyReferenceType(instr.Operands[1]))
                    right = "null";
                else if (IsZeroComparison(instr.Operands[1]) && IsLikelyReferenceType(instr.Operands[2]))
                    left = "null";

                // Constant int comparisons fold to a literal bool (e.g. 0 == 0 -> true).
                if (IsIntConstant(instr.Operands[1]) && IsIntConstant(instr.Operands[2]))
                    return CompareConstants(instr.OpCode, instr.Operands[1], instr.Operands[2]) ? "true" : "false";

                var op = instr.OpCode switch
                {
                    OpCode.CheckEqual => "==",
                    OpCode.CheckNotEqual => "!=",
                    OpCode.CheckGreater => ">",
                    OpCode.CheckLess => "<",
                    OpCode.CheckGreaterOrEqual => ">=",
                    OpCode.CheckLessOrEqual => "<=",
                    _ => "?"
                };

                return $"{left} {op} {right}";
            }

            return null;
        }

        private void GenerateInstruction(IndentedTextWriter writer, Instruction instruction, ref int indentLevel)
        {
            var indent = GetIndent(indentLevel);

            switch (instruction.OpCode)
            {
                case OpCode.Nop:
                    break;

                case OpCode.Invalid:
                case OpCode.NotImplemented:
                    break;

                case OpCode.Move when instruction.Operands.Count >= 2:
                    WriteMove(writer, instruction, indent);
                    break;

                case OpCode.Call:
                case OpCode.CallVoid:
                    WriteCall(writer, instruction, indent);
                    break;

                case OpCode.Return:
                    WriteReturn(writer, instruction, indent);
                    break;

                case OpCode.Newobj:
                    WriteNewobj(writer, instruction, indent);
                    break;

                case OpCode.Add:
                case OpCode.Subtract:
                case OpCode.Multiply:
                case OpCode.Divide:
                case OpCode.ShiftLeft:
                case OpCode.ShiftRight:
                case OpCode.And:
                case OpCode.Or:
                case OpCode.Xor:
                    WriteBinaryOp(writer, instruction, indent);
                    break;

                case OpCode.Not:
                case OpCode.Negate:
                    WriteUnaryOp(writer, instruction, indent);
                    break;

                case OpCode.CheckEqual:
                case OpCode.CheckGreater:
                case OpCode.CheckLess:
                case OpCode.CheckNotEqual:
                case OpCode.CheckGreaterOrEqual:
                case OpCode.CheckLessOrEqual:
                    WriteComparison(writer, instruction, indent);
                    break;

                case OpCode.Jump:
                case OpCode.ConditionalJump:
                    break;

                case OpCode.ShiftStack:
                    break;

                default:
                    break;
            }
        }

        private void WriteMove(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            // Suppress copying native MethodInfo* register boilerplate into temps.
            if (instruction.Operands[0] is LocalVariable destMethodInfo && destMethodInfo.IsMethodInfo)
                return;
            if (instruction.Operands[1] is LocalVariable srcMethodInfo
                && (srcMethodInfo.IsMethodInfo || srcMethodInfo.Name is "methodInfo" or "Il2CppMethodInfo"))
                return;

            // Suppress IL2CPP class metadata assignment: typeof(T) = receiver (classLocal assignment)
            if (instruction.Operands[0] is LocalVariable destLocal
                && destLocal.Type is RuntimeClassTypeAnalysisContext)
                return;

            var dest = FormatOperand(instruction.Operands[0]);
            var src = FormatRValueOperand(instruction.Operands[1]);

            // Unresolved memory operand or constant address store on LHS can never be valid C#
            if (instruction.Operands[0] is MemoryOperand lhsMem && (lhsMem.IsConstant || dest.StartsWith("/* [", StringComparison.Ordinal)))
            {
                var rawMem = lhsMem.IsConstant ? $"[0x{lhsMem.Addend:X}]" : dest;
                writer.Write(indent);
                writer.WriteLine($"// unresolved-store: {rawMem} = {src};");
                return;
            }

            // Skip no-op self-assignments (e.g. `this = this;`, `x = x;`) - these are IL2CPP
            // register-allocation artifacts with no semantic effect.
            if (dest == src)
                return;

            // Boolean assignment: field = 0 -> field = false, any non-zero -> field = true
            if (IsBooleanType(instruction.Operands[0]) && IsNonNegativeInt(instruction.Operands[1]))
            {
                var boolStr = IsZero(instruction.Operands[1]) ? "false" : "true";
                writer.Write(indent);
                writer.WriteLine($"{dest} = {boolStr};");
                return;
            }

            writer.Write(indent);
            writer.WriteLine($"{dest} = {src};");
        }

        private static bool IsZeroOrOne(object operand)
        {
            return operand switch
            {
                ulong ul => ul <= 1,
                uint ui => ui <= 1,
                int i => i is 0 or 1,
                long l => l is 0 or 1,
                _ => false
            };
        }

        private static bool IsNonNegativeInt(object operand)
        {
            return operand switch
            {
                ulong => true,
                uint => true,
                int i => i >= 0,
                long l => l >= 0,
                _ => false
            };
        }

        private static bool IsZero(object operand)
        {
            return operand switch
            {
                ulong ul => ul == 0,
                uint ui => ui == 0,
                int i => i == 0,
                long l => l == 0,
                _ => false
            };
        }

        private string FormatReceiverOperand(object operand, TypeAnalysisContext? declaringType)
        {
            var receiver = FormatOperand(operand);
            if (IsConstantReceiver(receiver))
                return "this";
            if (receiver.StartsWith("/* [", StringComparison.Ordinal) && declaringType != null)
                return $"default({FormatTypeName(declaringType)}) {receiver}";
            return receiver;
        }

        private string FormatMemberCallExpression(
            TypeAnalysisContext? declaringType,
            string memberName,
            string? receiver,
            bool isStatic,
            MethodAnalysisContext? targetMethod = null)
        {
            var genericSuffix = string.Empty;
            if (targetMethod is ConcreteGenericMethodAnalysisContext concreteGeneric
                && concreteGeneric.MethodGenericParameters.Count > 0)
            {
                genericSuffix = $"<{string.Join(", ", concreteGeneric.MethodGenericParameters.Select(FormatTypeName))}>";
            }

            if (!isStatic && CsFileUtils.IsExplicitInterfaceMemberName(memberName))
            {
                var lastDot = FindLastDotOutsideAngleBrackets(memberName);
                if (lastDot > 0 && lastDot < memberName.Length - 1)
                {
                    var ifaceName = memberName[..lastDot];
                    var shortMember = CsFileUtils.SanitizeIdentifier(memberName[(lastDot + 1)..]);
                    return $"(({ifaceName}){receiver ?? "this"}).{shortMember}{genericSuffix}";
                }
            }

            var safeMember = CsFileUtils.SanitizeIdentifier(memberName);
            if (isStatic)
            {
                var declName = declaringType != null ? FormatTypeName(declaringType) : "?";
                return $"{declName}.{safeMember}{genericSuffix}";
            }

            return $"{receiver ?? "this"}.{safeMember}{genericSuffix}";
        }

        private string FormatExplicitPropertyExpression(
            TypeAnalysisContext? declaringType,
            string methodName,
            string? receiver,
            bool isStatic,
            string accessorPrefix)
        {
            if (isStatic)
            {
                var idx = methodName.IndexOf('_');
                var propName = idx >= 0 ? methodName[(idx + 1)..] : methodName;
                var declName = declaringType != null ? FormatTypeName(declaringType) : "?";
                return $"{declName}.{CsFileUtils.SanitizeIdentifier(propName)}";
            }

            if (CsFileUtils.IsExplicitInterfaceMemberName(methodName))
            {
                var lastDot = FindLastDotOutsideAngleBrackets(methodName);
                if (lastDot > 0)
                {
                    var ifaceName = methodName[..lastDot];
                    var rawAccessor = methodName[(lastDot + 1)..];
                    var propName = rawAccessor.StartsWith(accessorPrefix, StringComparison.Ordinal)
                        ? rawAccessor[accessorPrefix.Length..]
                        : rawAccessor;
                    return $"(({ifaceName}){receiver ?? "this"}).{CsFileUtils.SanitizeIdentifier(propName)}";
                }
            }

            var shortProp = methodName.StartsWith(accessorPrefix, StringComparison.Ordinal)
                ? methodName[accessorPrefix.Length..]
                : methodName[(methodName.IndexOf('_') + 1)..];
            return $"{receiver ?? "this"}.{CsFileUtils.SanitizeIdentifier(shortProp)}";
        }

        private static int FindLastDotOutsideAngleBrackets(string name)
        {
            var angleDepth = 0;
            var lastDot = -1;
            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (c == '<')
                    angleDepth++;
                else if (c == '>' && angleDepth > 0)
                    angleDepth--;
                else if (c == '.' && angleDepth == 0)
                    lastDot = i;
            }
            return lastDot;
        }

        private static bool IsMethodInfoOperand(object operand)
            => operand is LocalVariable lv && (lv.IsMethodInfo
                || lv.Type is RuntimeMethodInfoAnalysisContext
                || lv.Name is "methodInfo" or "Il2CppMethodInfo");

        private void WriteCall(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 1)
                return;

            var target = instruction.Operands[0];
            string? callExpr = null;
            MethodAnalysisContext? resolvedTarget = null;
            var isStaticCall = false;
            var firstParamSlot = instruction.OpCode == OpCode.Call ? 2 : 1;

            if (target is MethodAnalysisContext method)
            {
                resolvedTarget = method;
                isStaticCall = method.IsStatic;
                TrackNamespace(method.DeclaringType);
                var methodName = method.Name;
                var typeName = method.DeclaringType != null ? FormatTypeName(method.DeclaringType) : "";

                if (methodName == ".ctor")
                {
                    if (_pairedNewobjByCtorIndex.TryGetValue(instruction.Index, out var paired))
                    {
                        var dest = FormatOperand(paired.Dest);
                        var ctorTypeName = FormatTypeOperand(paired.Type);
                        var args = GetCallArguments(instruction, firstParamSlot + 1, method);
                        writer.Write(indent);
                        writer.WriteLine($"{dest} = new {ctorTypeName}({string.Join(", ", args)});");
                    }
                    else if (instruction.OpCode == OpCode.Call)
                    {
                        var dest = FormatOperand(instruction.Operands[1]);
                        var args = GetCallArguments(instruction, 2, method);
                        writer.Write(indent);
                        writer.WriteLine($"{dest} = new {typeName}({string.Join(", ", args)});");
                    }
                    return;
                }

                // Property getter/setter/event add/remove for instance methods
                if (method.IsStatic == false && instruction.Operands.Count > firstParamSlot)
                {
                    var semantics = ((IMethodInfoProvider)method).MethodSemantics;
                    if (semantics == MethodSemantics.Getter)
                    {
                        var receiver = FormatReceiverOperand(instruction.Operands[firstParamSlot], method.DeclaringType);
                        if (instruction.OpCode == OpCode.Call)
                        {
                            var dest = FormatOperand(instruction.Operands[1]);
                            var propExpr = FormatExplicitPropertyExpression(method.DeclaringType, methodName, receiver, false, "get_");
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {propExpr};");
                        }
                        return;
                    }

                    // Property setter: set_Foo(value) → .Foo = value
                    if (semantics == MethodSemantics.Setter)
                    {
                        var receiver = FormatReceiverOperand(instruction.Operands[firstParamSlot], method.DeclaringType);
                        var propExpr = FormatExplicitPropertyExpression(method.DeclaringType, methodName, receiver, false, "set_");
                        var value = instruction.Operands.Count > firstParamSlot + 1
                            ? FormatRValueOperand(instruction.Operands[firstParamSlot + 1])
                            : "null";
                        writer.Write(indent);
                        writer.WriteLine($"{propExpr} = {value};");
                        return;
                    }

                    // Event add/remove: add_Event(handler) → += handler / remove_Event(handler) → -= handler
                    if (semantics == MethodSemantics.AddOn)
                    {
                        var receiver = FormatReceiverOperand(instruction.Operands[firstParamSlot], method.DeclaringType);
                        var eventName = methodName[(methodName.IndexOf('_') + 1)..];
                        var handler = instruction.Operands.Count > firstParamSlot + 1
                            ? FormatRValueOperand(instruction.Operands[firstParamSlot + 1])
                            : "null";
                        writer.Write(indent);
                        writer.WriteLine($"{receiver}.{eventName} += {handler};");
                        return;
                    }
                    if (semantics == MethodSemantics.RemoveOn)
                    {
                        var receiver = FormatReceiverOperand(instruction.Operands[firstParamSlot], method.DeclaringType);
                        var eventName = methodName[(methodName.IndexOf('_') + 1)..];
                        var handler = instruction.Operands.Count > firstParamSlot + 1
                            ? FormatRValueOperand(instruction.Operands[firstParamSlot + 1])
                            : "null";
                        writer.Write(indent);
                        writer.WriteLine($"{receiver}.{eventName} -= {handler};");
                        return;
                    }
                }

                // Static property getter/setter: get_Foo() → ClassName.Foo / set_Foo(val) → ClassName.Foo = val
                if (method.IsStatic)
                {
                    var semantics = ((IMethodInfoProvider)method).MethodSemantics;
                    if (semantics == MethodSemantics.Getter)
                    {
                        if (instruction.OpCode == OpCode.Call)
                        {
                            var dest = FormatOperand(instruction.Operands[1]);
                            var propExpr = FormatExplicitPropertyExpression(method.DeclaringType, methodName, null, true, "get_");
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {propExpr};");
                        }
                        return;
                    }
                    if (semantics == MethodSemantics.Setter)
                    {
                        var propExpr = FormatExplicitPropertyExpression(method.DeclaringType, methodName, null, true, "set_");
                        var value = instruction.Operands.Count > firstParamSlot
                            ? FormatRValueOperand(instruction.Operands[firstParamSlot])
                            : "null";
                        writer.Write(indent);
                        writer.WriteLine($"{propExpr} = {value};");
                        return;
                    }
                }

                // Unity operator methods: op_Equality → ==, op_Inequality → !=, etc.
                if (method.IsStatic && s_operatorMethods.TryGetValue(methodName, out var op))
                {
                    var argsStart = firstParamSlot;
                    if (instruction.Operands.Count > argsStart + 1)
                    {
                        var leftOp = instruction.Operands[argsStart];
                        var rightOp = instruction.Operands[argsStart + 1];
                        var left = FormatExprOperand(leftOp);
                        var right = FormatExprOperand(rightOp);

                        if (instruction.OpCode == OpCode.Call && s_comparisonOps.Contains(op)
                            && ((IsIntConstant(leftOp) && IsIntConstant(rightOp))
                                || (leftOp is LocalVariable la && rightOp is LocalVariable ra && la.Name == ra.Name)))
                        {
                            var folded = la_ReferencesEqual(leftOp, rightOp)
                                ? op is "==" or ">=" or "<="
                                : CompareConstants(OperatorToOpCode(op), leftOp, rightOp);
                            var dest = FormatOperand(instruction.Operands[1]);
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {(folded ? "true" : "false")};");
                            return;
                        }

                        if (instruction.OpCode == OpCode.Call)
                        {
                            var dest = FormatOperand(instruction.Operands[1]);
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {left} {op} {right};");
                        }
                        else
                        {
                            writer.Write(indent);
                            writer.WriteLine($"{left} {op} {right};");
                        }
                        return;
                    }
                }

                // Unary operator methods
                if (method.IsStatic && s_unaryOperatorMethods.TryGetValue(methodName, out var unaryOp))
                {
                    var argsStart = firstParamSlot;
                    if (instruction.Operands.Count > argsStart)
                    {
                        var operand = FormatExprOperand(instruction.Operands[argsStart]);
                        if (instruction.OpCode == OpCode.Call)
                        {
                            var dest = FormatOperand(instruction.Operands[1]);
                            writer.Write(indent);
                            writer.WriteLine($"{dest} = {unaryOp}{operand};");
                        }
                        else
                        {
                            writer.Write(indent);
                            writer.WriteLine($"{unaryOp}{operand};");
                        }
                        return;
                    }
                }

                if (method.IsStatic)
                {
                    callExpr = FormatMemberCallExpression(method.DeclaringType, methodName, null, true, method);
                }
                else if (instruction.Operands.Count > firstParamSlot)
                {
                    var receiver = FormatReceiverOperand(instruction.Operands[firstParamSlot], method.DeclaringType);
                    callExpr = FormatMemberCallExpression(method.DeclaringType, methodName, receiver, false, method);
                }
                else
                {
                    callExpr = FormatMemberCallExpression(method.DeclaringType, methodName, "this", false, method);
                }
            }
            else if (target is Block blockTarget)
            {
                callExpr = $"Block_{blockTarget.ID}";
            }
            else
            {
                // Resolve known managed methods called through native function pointers or addresses.
                if (target is ulong knownMethodAddr
                    && _method.AppContext.MethodsByAddress.TryGetValue(knownMethodAddr, out var _candidates)
                    && _candidates.Count > 0)
                {
                    var candMethod = _candidates[0];
                    var receiverIdx = firstParamSlot;
                    if (_candidates.Count > 1 && instruction.Operands.Count > receiverIdx && instruction.Operands[receiverIdx] is LocalVariable recvVar && recvVar.Type != null)
                    {
                        var matched = _candidates.FirstOrDefault(c => ReferenceEquals(c.DeclaringType, recvVar.Type));
                        if (matched != null)
                            candMethod = matched;
                    }

                    resolvedTarget = candMethod;
                    isStaticCall = candMethod.IsStatic;
                    TrackNamespace(candMethod.DeclaringType);
                    var candTypeName = candMethod.DeclaringType != null ? FormatTypeName(candMethod.DeclaringType) : "?";
                    var candMethodName = candMethod.Name;

                    if (candMethodName == ".ctor")
                    {
                        if (_pairedNewobjByCtorIndex.ContainsKey(instruction.Index))
                            callExpr = $"__CTOR__{candTypeName}";
                        else
                            return; // suppress unpaired base..ctor() call
                    }
                    else if (candMethod.IsStatic)
                        callExpr = FormatMemberCallExpression(candMethod.DeclaringType, candMethodName, null, true, candMethod);
                    else if (instruction.Operands.Count > receiverIdx)
                    {
                        var receiver = FormatReceiverOperand(instruction.Operands[receiverIdx], candMethod.DeclaringType);
                        callExpr = FormatMemberCallExpression(candMethod.DeclaringType, candMethodName, receiver, false, candMethod);
                    }
                    else
                        callExpr = FormatMemberCallExpression(candMethod.DeclaringType, candMethodName, "this", false, candMethod);
                }

                if (callExpr == null)
                {
                    // Primary check: pattern-based detection of IL2CPP infrastructure indirect calls.
                    // These calls always pass a RuntimeMethod* local or 0 as the first argument.
                    var firstArgIdx = instruction.OpCode == OpCode.Call ? 3 : 1;
                    var firstArg = instruction.Operands.Count > firstArgIdx ? instruction.Operands[firstArgIdx] : null;
                    var firstArgIsInfra = firstArg switch
                    {
                        TypeAnalysisContext => true,
                        LocalVariable { Name: "Il2CppMethodInfo" or "methodInfo" } => true,
                        int i when i is >= 0 and <= 100 => true,
                        uint ui when ui <= 100 => true,
                        long l when l is >= 0 and <= 100 => true,
                        ulong ul when ul <= 100 => true,
                        _ => false
                    };

                    if (firstArgIsInfra)
                    {
                        _boilerplateInstructionIndices.Add(instruction.Index);
                        if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable trackDest)
                            _suppressedDispatchResults.Add(trackDest.Name);
                        return;
                    }

                    // Fallback: check if ANY argument indicates infrastructure.
                    // IL2CPP infrastructure calls always pass il2CppMethodInfo, ExecuteEvents,
                    // or an IsMethodInfo-flagged variable somewhere in the argument list.
                    var hasMethodInfoArg = false;
                    for (var i = 0; i < instruction.Operands.Count; i++)
                    {
                        if (i == 0) continue;
                        if (instruction.OpCode == OpCode.Call && i == 1) continue;
                        var arg = instruction.Operands[i];
                        if (arg is LocalVariable lv && (lv.IsMethodInfo
                            || lv.Name.ToLowerInvariant().Contains("methodinfo")
                            || lv.Name is "ExecuteEvents"))
                        {
                            hasMethodInfoArg = true;
                            break;
                        }
                        if (arg is FieldReference fr && (fr.Local.IsMethodInfo
                            || fr.Local.Name.ToLowerInvariant().Contains("methodinfo")))
                        {
                            hasMethodInfoArg = true;
                            break;
                        }
                        if (arg is MemoryOperand mo && mo.Base is LocalVariable moLocal && (moLocal.IsMethodInfo
                            || moLocal.Name.ToLowerInvariant().Contains("methodinfo")))
                        {
                            hasMethodInfoArg = true;
                            break;
                        }
                        if (arg is TypeAnalysisContext)
                        {
                            hasMethodInfoArg = true;
                            break;
                        }
                    }
                    if (hasMethodInfoArg)
                    {
                        _boilerplateInstructionIndices.Add(instruction.Index);
                        if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable trackDest)
                            _suppressedDispatchResults.Add(trackDest.Name);
                        return;
                    }

                    // Tertiary check: the pattern (variable, 0, variable) is very common for IL2CPP
                    // infrastructure calls where the second arg is a null method-info placeholder.
                    var secondArgIdx = firstArgIdx + 1;
                    if (instruction.Operands.Count > secondArgIdx)
                    {
                        var secondArg = instruction.Operands[secondArgIdx];
                        var secondArgIsZero = secondArg switch
                        {
                            int i when i == 0 => true,
                            uint ui when ui == 0 => true,
                            long l when l == 0 => true,
                            ulong ul when ul == 0 => true,
                            _ => false
                        };
                        if (secondArgIsZero)
                        {
                            _boilerplateInstructionIndices.Add(instruction.Index);
                            if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                                && instruction.Operands[1] is LocalVariable trackDest)
                                _suppressedDispatchResults.Add(trackDest.Name);
                            return;
                        }
                    }

                    // Check for a MemoryOperand first argument — vtable/interface dispatch through
                    // an unresolved field offset. These are IL2CPP infrastructure calls.
                    if (instruction.Operands.Count > firstArgIdx
                        && instruction.Operands[firstArgIdx] is MemoryOperand { Base: LocalVariable, Addend: > 0 }
                        && instruction.Operands.Count <= firstArgIdx + 2)
                    {
                        _boilerplateInstructionIndices.Add(instruction.Index);
                        if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable trackDest)
                            _suppressedDispatchResults.Add(trackDest.Name);
                        return;
                    }

                    // Secondary check: suppress indirect calls through a resolved function pointer,
                    // when that pointer came from a now-suppressed dispatch helper.
                    var suppressedBaseName = target switch
                    {
                        LocalVariable lv => _suppressedDispatchResults.Contains(lv.Name) ? lv.Name : null,
                        FieldReference fr => _suppressedDispatchResults.Contains(fr.Local.Name) ? fr.Local.Name : null,
                        MemoryOperand { Base: LocalVariable mb } => _suppressedDispatchResults.Contains(mb.Name) ? mb.Name : null,
                        _ => null
                    };
                    if (suppressedBaseName != null)
                    {
                        var isReturnValue = instruction.OpCode == OpCode.Call
                            && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable rvDest
                            && rvDest.Name == "returnValue";
                        if (!isReturnValue)
                        {
                            _boilerplateInstructionIndices.Add(instruction.Index);
                            // Track this result too so further uses can be suppressed.
                            if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                                && instruction.Operands[1] is LocalVariable trackDest)
                                _suppressedDispatchResults.Add(trackDest.Name);
                            return;
                        }
                    }

                    // Suppress known IL2CPP codegen dispatch/runtime-helper calls.
                    if (target is ulong infraAddr && IsInfrastructureAddress(infraAddr))
                    {
                        var isReturnValueAssign = instruction.OpCode == OpCode.Call
                            && instruction.Operands.Count > 1
                            && instruction.Operands[1] is LocalVariable infraDest
                            && infraDest.Name == "returnValue";
                        if (!isReturnValueAssign)
                        {
                            _boilerplateInstructionIndices.Add(instruction.Index);
                            if (instruction.OpCode == OpCode.Call && instruction.Operands.Count > 1
                                && instruction.Operands[1] is LocalVariable trackDest)
                                _suppressedDispatchResults.Add(trackDest.Name);
                            return;
                        }
                    }

                    // Unresolved native call. When the address maps to a Unity API method, emit a
                    // clean C# call (no /* extern */). Property accessors (get_/set_/op_) are also
                    // rendered directly. Otherwise fall back to a traceable comment.
                    callExpr = target is ulong addr
                        ? ResolveUnityApiCall(addr, instruction, out resolvedTarget) ?? FormatUnresolvedCall(_method, addr)
                        : "/* extern */";
                    if (resolvedTarget != null)
                        isStaticCall = resolvedTarget.IsStatic;
                }
            }

            // Handle constructor marker: callExpr = "__CTOR__TypeName"
            if (callExpr != null && callExpr.StartsWith("__CTOR__"))
            {
                if (_pairedNewobjByCtorIndex.TryGetValue(instruction.Index, out var paired))
                {
                    var ctorTypeName = FormatTypeOperand(paired.Type);
                    var dest = FormatOperand(paired.Dest);
                    var ctorArgs = GetCallArguments(instruction, firstParamSlot + 1, resolvedTarget);
                    writer.Write(indent);
                    writer.WriteLine($"{dest} = new {ctorTypeName}({string.Join(", ", ctorArgs)});");
                }
                else if (instruction.OpCode == OpCode.Call)
                {
                    var ctorTypeName = callExpr.Substring(8);
                    var dest = FormatOperand(instruction.Operands[1]);
                    var ctorArgs = GetCallArguments(instruction, 2, resolvedTarget);
                    writer.Write(indent);
                    writer.WriteLine($"{dest} = new {ctorTypeName}({string.Join(", ", ctorArgs)});");
                }
                // For unpaired CallVoid (e.g. parameterless base() or already emitted): skip if paired, else emit
                return;
            }

            // Handle property-getter marker: callExpr = "__PROPGET__receiver.propName"
            if (callExpr != null && callExpr.StartsWith("__PROPGET__"))
            {
                var propAccess = callExpr.Substring(11);
                if (instruction.OpCode == OpCode.Call)
                {
                    var dest = FormatOperand(instruction.Operands[1]);
                    writer.Write(indent);
                    writer.WriteLine($"{dest} = {propAccess};");
                }
                return;
            }

            // Handle property-setter marker: callExpr = "__PROPSET__receiver.propName = value"
            if (callExpr != null && callExpr.StartsWith("__PROPSET__"))
            {
                var assignment = callExpr.Substring(11);
                writer.Write(indent);
                writer.WriteLine($"{assignment};");
                return;
            }

            // Unresolved native call: comment CallVoid or emit typed `default /* ... */` for Call
            if (callExpr != null && callExpr.StartsWith("/*", StringComparison.Ordinal))
            {
                var fallbackArgs = GetCallArguments(instruction, firstParamSlot, resolvedTarget);
                var callComment = $"{callExpr}({string.Join(", ", fallbackArgs)})";
                writer.Write(indent);
                if (instruction.OpCode == OpCode.Call)
                {
                    var dest = FormatOperand(instruction.Operands[1]);
                    writer.WriteLine($"{dest} = default {callComment};");
                }
                else
                {
                    writer.WriteLine($"// unresolved-call: {callComment};");
                }
                return;
            }

            // Build the argument list: static calls start directly at firstParamSlot, instance calls
            // start right after the receiver. Unresolved externs keep all operands from firstParamSlot.
            var argsStartIdx = resolvedTarget == null
                ? firstParamSlot
                : (isStaticCall ? firstParamSlot : firstParamSlot + 1);
            var argsList = GetCallArguments(instruction, argsStartIdx, resolvedTarget);

            var argsStr = string.Join(", ", argsList);

            if (instruction.OpCode == OpCode.Call)
            {
                var dest = FormatOperand(instruction.Operands[1]);
                writer.Write(indent);
                writer.WriteLine($"{dest} = {callExpr}({argsStr});");
            }
            else
            {
                writer.Write(indent);
                writer.WriteLine($"{callExpr}({argsStr});");
            }
        }

        /// <summary>
        /// Renders an unresolved native call target: when the address maps to known candidate
        /// methods we name the most likely one (best-effort, marked extern), otherwise a unique
        /// address-bearing placeholder. This keeps each unresolved call identifiable rather than
        /// collapsing every one into an identical <c>/* extern */</c>.
        /// </summary>
        private static string FormatUnresolvedCall(MethodAnalysisContext method, ulong address)
        {
            if (method.AppContext.MethodsByAddress.TryGetValue(address, out var candidates) && candidates.Count > 0)
            {
                var best = candidates[0];
                var typeName = best.DeclaringType?.Name ?? "?";
                return $"/* extern: {typeName}.{best.Name} */";
            }
            return $"/* extern_0x{address:X} */";
        }

        /// <summary>
        /// When an unresolved address maps to a known Unity type's method (not a property
        /// accessor or operator), this returns a clean C# call expression. Returns null so the
        /// caller falls back to /* extern */ for non-API calls, property accessors, operators,
        /// and methods with mangled names.
        /// </summary>
        private string? ResolveUnityApiCall(ulong address, Instruction instruction, out MethodAnalysisContext? resolvedTarget)
        {
            resolvedTarget = null;
            if (!_method.AppContext.MethodsByAddress.TryGetValue(address, out var candidates) || candidates.Count == 0)
                return null;

            var best = candidates[0];
            var typeName = best.DeclaringType?.Name;
            if (typeName == null || !s_knownUnityTypes.Contains(typeName))
                return null;

            resolvedTarget = best;
            var qualifiedTypeName = FormatTypeName(best.DeclaringType);

            var methodName = best.Name;
            var receiverIdx = instruction.OpCode == OpCode.Call ? 2 : 1;

            // Property getter: get_Foo → Type.Foo (static) or receiver.Foo (instance)
            if (methodName.StartsWith("get_"))
            {
                var propName = methodName.Substring(4);
                if (best.IsStatic)
                    return $"__PROPGET__{qualifiedTypeName}.{propName}";
                // Instance getter
                var getReceiver = instruction.Operands.Count > receiverIdx
                    ? FormatReceiverOperand(instruction.Operands[receiverIdx], best.DeclaringType)
                    : "this";
                return $"__PROPGET__{getReceiver}.{propName}";
            }

            // Property setter: set_Foo → Type.Foo = value (static) or receiver.Foo = value (instance)
            if (methodName.StartsWith("set_"))
            {
                var propName = methodName.Substring(4);
                if (best.IsStatic)
                {
                    var value = instruction.Operands.Count > receiverIdx
                        ? FormatRValueOperand(instruction.Operands[receiverIdx])
                        : "null";
                    return $"__PROPSET__{qualifiedTypeName}.{propName} = {value}";
                }
                // Instance setter
                var setReceiver = instruction.Operands.Count > receiverIdx
                    ? FormatReceiverOperand(instruction.Operands[receiverIdx], best.DeclaringType)
                    : "this";
                var setValue = instruction.Operands.Count > receiverIdx + 1
                    ? FormatRValueOperand(instruction.Operands[receiverIdx + 1])
                    : "null";
                return $"__PROPSET__{setReceiver}.{propName} = {setValue}";
            }

            // Constructor calls are redundant — the `new TypeName()` is already emitted by
            // the Newobj instruction that precedes the .ctor call. For CallVoid we suppress
            // the output entirely; for Call we emit `dest = new TypeName(args)`.
            if (methodName == ".ctor")
                return $"__CTOR__{qualifiedTypeName}";

            // Skip operators, events — the known-method path handles those when the target is
            // a MethodAnalysisContext; for unresolved addresses we keep /* extern */ for now.
            if (methodName.StartsWith("op_") || methodName.StartsWith("add_") || methodName.StartsWith("remove_")
                || methodName.StartsWith("."))
                return null;

            // Regular method call
            if (best.IsStatic)
                return $"{qualifiedTypeName}.{methodName}";
            if (instruction.Operands.Count > receiverIdx)
            {
                var receiver = FormatReceiverOperand(instruction.Operands[receiverIdx], best.DeclaringType);
                return $"{receiver}.{methodName}";
            }
            return $"this.{methodName}";
        }

        /// <summary>
        /// Collects the visible C# arguments of a call, skipping the trailing IL2CPP method-info
        /// pointer. The native method-info is appended as the final operand: either a dedicated
        /// <see cref="LocalVariable.IsMethodInfo"/> local, or - in stripped builds - a
        /// leftover zero constant. When the target method is known we also drop any trailing args
        /// beyond its signature (the method-info may have been mis-counted).
        /// </summary>
        private List<string> GetCallArguments(Instruction instruction, int argsStartIdx, MethodAnalysisContext? resolvedTarget = null)
        {
            var args = new List<object>();
            for (var i = argsStartIdx; i < instruction.Operands.Count; i++)
            {
                var arg = instruction.Operands[i];
                if (!IsMethodInfoOperand(arg))
                    args.Add(arg);
            }

            // If the target is known, trim trailing extra operands (such as null MethodInfo* or dead ABI regs)
            // beyond its declared C# parameter count.
            var targetMethod = resolvedTarget ?? instruction.Operands[0] as MethodAnalysisContext;
            if (targetMethod != null)
            {
                var expected = targetMethod.Parameters.Count;
                while (args.Count > expected)
                    args.RemoveAt(args.Count - 1);
            }
            // No known target: drop a single trailing zero (common stripped method-info leftover).
            else if (args.Count > 0 && IsZero(args[^1]) && args.Count > 1)
            {
                args.RemoveAt(args.Count - 1);
            }

            return args.Select(FormatRValueOperand).ToList();
        }

        private static readonly Dictionary<string, string> s_operatorMethods = new()
        {
            ["op_Equality"] = "==",
            ["op_Inequality"] = "!=",
            ["op_Addition"] = "+",
            ["op_Subtraction"] = "-",
            ["op_Multiply"] = "*",
            ["op_Division"] = "/",
            ["op_Modulus"] = "%",
            ["op_LessThan"] = "<",
            ["op_GreaterThan"] = ">",
            ["op_LessThanOrEqual"] = "<=",
            ["op_GreaterThanOrEqual"] = ">=",
            ["op_BitwiseAnd"] = "&",
            ["op_BitwiseOr"] = "|",
            ["op_ExclusiveOr"] = "^",
        };

        private static readonly Dictionary<string, string> s_unaryOperatorMethods = new()
        {
            ["op_LogicalNot"] = "!",
            ["op_OnesComplement"] = "~",
            ["op_UnaryNegation"] = "-",
            ["op_UnaryPlus"] = "+",
        };

        /// <summary>
        /// Returns true when <paramref name="address"/> is a native IL2CPP runtime helper (not a
        /// managed method). These are addresses in the binary's code section that do not appear
        /// in <see cref="ApplicationAnalysisContext.MethodsByAddress"/> — they are codegen
        /// dispatches, write barriers, metadata initializers, and other infrastructure that has
        /// no C# equivalent and should be suppressed in decompiled output.
        /// </summary>
        private bool IsInfrastructureAddress(ulong address)
        {
            _methodsByAddress ??= _method.AppContext.MethodsByAddress;
            return address != 0 && !_methodsByAddress.ContainsKey(address);
        }

        private void WriteReturn(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            var isVoidReturn = _method.ReturnType is { Namespace: "System", Name: "Void" };
            if (isVoidReturn)
            {
                writer.Write(indent);
                writer.WriteLine("return;");
                return;
            }

            var isBoolReturn = _method.ReturnType is { Namespace: "System", Name: "Boolean" };

            // Inline `return returnValue;` when the return value was assigned in a predecessor block.
            if (instruction.Operands.Count > 0
                && instruction.Operands[0] is LocalVariable rv && rv == _returnLocal
                && _returnValueFlow != null && _instrToBlock != null)
            {
                string? finalVal = null;
                if (_instrToBlock.TryGetValue(instruction, out var retBlock)
                    && _returnValueFlow.TryGetValue(retBlock, out var flowVal))
                    finalVal = flowVal;
                if (finalVal == null)
                    finalVal = _singleReturnValue;
                if (finalVal != null)
                {
                    if (isBoolReturn)
                    {
                        if (finalVal == "0") finalVal = "false";
                        else if (finalVal == "1") finalVal = "true";
                    }
                    writer.Write(indent);
                    writer.WriteLine($"return {finalVal};");
                    return;
                }
            }

            if (instruction.Operands.Count > 0)
            {
                string value;
                if (isBoolReturn && IsZero(instruction.Operands[0]))
                    value = "false";
                else if (isBoolReturn && IsNonNegativeInt(instruction.Operands[0]))
                    value = "true";
                else
                    value = FormatRValueOperand(instruction.Operands[0]);

                writer.Write(indent);
                writer.WriteLine($"return {value};");
            }
            else
            {
                writer.Write(indent);
                writer.WriteLine("return;");
            }
        }

        private void PairNewobjConstructors(ISILControlFlowGraph cfg)
        {
            foreach (var block in cfg.Blocks)
            {
                for (var i = 0; i < block.Instructions.Count; i++)
                {
                    var newobj = block.Instructions[i];
                    if (newobj.OpCode != OpCode.Newobj || newobj.Operands.Count < 2 || newobj.Operands[0] is not LocalVariable newLocal)
                        continue;

                    var targetName = ResolveLocalName(newLocal);
                    var pairedCtor = FindMatchingCtorCall(block, i + 1, newLocal, targetName);
                    if (pairedCtor != null)
                    {
                        _pairedNewobjByCtorIndex[pairedCtor.Index] = (newobj.Operands[0], newobj.Operands[1]);
                        _pairedNewobjIndices[newobj.Index] = pairedCtor.Index;
                        _boilerplateInstructionIndices.Add(newobj.Index);
                    }
                }
            }
        }

        private Instruction? FindMatchingCtorCall(Block startBlock, int startInstrIdx, LocalVariable newLocal, string targetName)
        {
            var curBlock = startBlock;
            var curIdx = startInstrIdx;

            for (var hop = 0; hop < 4; hop++)
            {
                for (var j = curIdx; j < curBlock.Instructions.Count; j++)
                {
                    var candidate = curBlock.Instructions[j];
                    if (candidate.OpCode is OpCode.CallVoid or OpCode.Call && candidate.Operands.Count >= 2)
                    {
                        var isCtor = candidate.Operands[0] is MethodAnalysisContext m && m.Name == ".ctor";
                        if (!isCtor && candidate.Operands[0] is ulong addr
                            && _method.AppContext.MethodsByAddress.TryGetValue(addr, out var cands))
                            isCtor = cands.Any(c => c.Name == ".ctor");

                        if (isCtor)
                        {
                            var recIdx = candidate.OpCode == OpCode.Call ? 2 : 1;
                            if (candidate.Operands.Count > recIdx && candidate.Operands[recIdx] is LocalVariable recLocal
                                && (ReferenceEquals(recLocal, newLocal) || ResolveLocalName(recLocal) == targetName))
                                return candidate;
                        }
                    }

                    // Stop if another Newobj overwrites the same variable before a .ctor is reached.
                    if (candidate.OpCode == OpCode.Newobj && candidate.Operands.Count > 0 && candidate.Operands[0] is LocalVariable overwrote
                        && (ReferenceEquals(overwrote, newLocal) || ResolveLocalName(overwrote) == targetName))
                        return null;
                }

                if (curBlock.Successors.Count != 1)
                    break;

                var next = curBlock.Successors[0];
                if (next.Predecessors.Count != 1 && !(hop == 0 && curBlock.BlockType == BlockType.Call))
                    break;

                curBlock = next;
                curIdx = 0;
            }

            return null;
        }

        private void WriteNewobj(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 2)
                return;

            var dest = FormatOperand(instruction.Operands[0]);
            var type = FormatTypeOperand(instruction.Operands[1]);

            var args = new List<string>();
            for (var i = 2; i < instruction.Operands.Count; i++)
            {
                var op = instruction.Operands[i];
                if (!IsMethodInfoOperand(op))
                    args.Add(FormatRValueOperand(op));
            }

            writer.Write(indent);
            writer.WriteLine($"{dest} = new {type}({string.Join(", ", args)});");
        }

        private void WriteBinaryOp(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 3)
                return;

            var dest = FormatOperand(instruction.Operands[0]);

            // Suppress IL2CPP write-barrier address arithmetic (`this = this + 0x58` / assign to `this`)
            if (dest == "this" || (instruction.Operands[0] is LocalVariable dLv && dLv.IsThis))
                return;
            if (instruction.OpCode == OpCode.Add && instruction.Operands[1] is LocalVariable addBase
                && addBase.IsThis && IsIntConstant(instruction.Operands[2]))
                return;

            var left = FormatExprOperand(instruction.Operands[1]);
            var right = FormatExprOperand(instruction.Operands[2]);

            // Suppress IL2CPP null-check flag computation: flag = [classLocal + 0x133] & 0x4
            if (instruction.OpCode == OpCode.And && instruction.Operands.Count >= 3
                && instruction.Operands[1] is MemoryOperand mem
                && mem.Base is LocalVariable baseLocal
                && baseLocal.Type is RuntimeClassTypeAnalysisContext
                && mem.Addend == 0x133)
                return;

            var op = instruction.OpCode switch
            {
                OpCode.Add => "+",
                OpCode.Subtract => "-",
                OpCode.Multiply => "*",
                OpCode.Divide => "/",
                OpCode.ShiftLeft => "<<",
                OpCode.ShiftRight => ">>",
                OpCode.And => "&",
                OpCode.Or => "|",
                OpCode.Xor => "^",
                _ => "?"
            };

            writer.Write(indent);
            writer.WriteLine($"{dest} = {left} {op} {right};");
        }

        private void WriteUnaryOp(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 2)
                return;

            var dest = FormatOperand(instruction.Operands[0]);
            var src = FormatExprOperand(instruction.Operands[1]);

            var op = instruction.OpCode switch
            {
                OpCode.Not => "~",
                OpCode.Negate => "-",
                _ => "?"
            };

            writer.Write(indent);
            writer.WriteLine($"{dest} = {op}{src};");
        }

        private void WriteComparison(IndentedTextWriter writer, Instruction instruction, string indent)
        {
            if (instruction.Operands.Count < 3)
                return;

            var dest = FormatOperand(instruction.Operands[0]);

            // Suppress IL2CPP write-barrier address arithmetic (`this = this + 0x58` / assign to `this`)
            if (dest == "this" || (instruction.Operands[0] is LocalVariable dLv && dLv.IsThis))
                return;
            if (instruction.OpCode == OpCode.Add && instruction.Operands[1] is LocalVariable addBase
                && addBase.IsThis && IsIntConstant(instruction.Operands[2]))
                return;

            var left = FormatExprOperand(instruction.Operands[1]);
            var right = FormatExprOperand(instruction.Operands[2]);

            // Suppress IL2CPP metadata comparisons (e.g., [type + 0xE0] != 0)
            if (instruction.Operands[1] is MemoryOperand metaMem
                && metaMem.Base is LocalVariable metaBase
                && metaBase.Type is RuntimeClassTypeAnalysisContext)
                return;

            // Boolean field/local pattern: boolExpr == 0 -> !boolExpr, boolExpr != 0 -> boolExpr
            if (instruction.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual)
            {
                object? boolOp = null;
                object? zeroOp = null;
                if (IsBooleanOperand(instruction.Operands[1]) && IsBooleanZero(instruction.Operands[2]))
                {
                    boolOp = instruction.Operands[1];
                    zeroOp = instruction.Operands[2];
                }
                else if (IsBooleanOperand(instruction.Operands[2]) && IsBooleanZero(instruction.Operands[1]))
                {
                    boolOp = instruction.Operands[2];
                    zeroOp = instruction.Operands[1];
                }

                if (boolOp != null)
                {
                    var boolVal = GetBooleanZeroValue(zeroOp!);
                    var fieldExpr = FormatOperand(boolOp);

                    if (instruction.OpCode == OpCode.CheckEqual)
                    {
                        writer.Write(indent);
                        writer.WriteLine($"{dest} = {(boolVal ? fieldExpr : $"!{fieldExpr}")};");
                    }
                    else
                    {
                        writer.Write(indent);
                        writer.WriteLine($"{dest} = {(boolVal ? $"!{fieldExpr}" : fieldExpr)};");
                    }
                    return;
                }
            }

            // Identity comparisons: x == x, x >= x, x <= x are always true; x != x, x > x, x < x
            // are always false. IL2CPP lowers boolean/unity null-checks into things like
            // `flag = (zeroReg == zeroReg)` which should collapse to a constant.
            if (ReferenceEquals(instruction.Operands[1], instruction.Operands[2])
                || (instruction.Operands[1] is LocalVariable idA && instruction.Operands[2] is LocalVariable idB && idA.Name == idB.Name))
            {
                var identityIsTrue = instruction.OpCode is OpCode.CheckEqual or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual;
                writer.Write(indent);
                writer.WriteLine($"{dest} = {(identityIsTrue ? "true" : "false")};");
                return;
            }

            // Constant folding: comparing two integer literals collapses to a boolean constant.
            if (IsIntConstant(instruction.Operands[1]) && IsIntConstant(instruction.Operands[2]))
            {
                var folded = CompareConstants(instruction.OpCode, instruction.Operands[1], instruction.Operands[2]);
                writer.Write(indent);
                writer.WriteLine($"{dest} = {(folded ? "true" : "false")};");
                return;
            }

            // Null check for reference types
            if (IsZeroComparison(instruction.Operands[2]) && IsLikelyReferenceType(instruction.Operands[1]))
                right = "null";
            else if (IsZeroComparison(instruction.Operands[1]) && IsLikelyReferenceType(instruction.Operands[2]))
                left = "null";

            var op = instruction.OpCode switch
            {
                OpCode.CheckEqual => "==",
                OpCode.CheckNotEqual => "!=",
                OpCode.CheckGreater => ">",
                OpCode.CheckGreaterOrEqual => ">=",
                OpCode.CheckLess => "<",
                OpCode.CheckLessOrEqual => "<=",
                _ => "?"
            };

            writer.Write(indent);
            writer.WriteLine($"{dest} = {left} {op} {right};");
        }

        private static bool IsZeroComparison(object operand)
        {
            return operand switch
            {
                ulong ul => ul == 0,
                uint ui => ui == 0,
                int i => i == 0,
                long l => l == 0,
                float f => f == 0f,
                double d => d == 0.0,
                _ => false
            };
        }

        private static bool IsIntConstant(object operand)
            => operand is int or uint or long or ulong;

        private static readonly HashSet<string> s_comparisonOps = new() { "==", "!=", ">", "<", ">=", "<=" };

        private static bool la_ReferencesEqual(object a, object b)
            => ReferenceEquals(a, b) || (a is LocalVariable la && b is LocalVariable lb && la.Name == lb.Name);

        private static OpCode OperatorToOpCode(string op) => op switch
        {
            "==" => OpCode.CheckEqual,
            "!=" => OpCode.CheckNotEqual,
            ">" => OpCode.CheckGreater,
            "<" => OpCode.CheckLess,
            ">=" => OpCode.CheckGreaterOrEqual,
            "<=" => OpCode.CheckLessOrEqual,
            _ => OpCode.CheckEqual
        };


        private static bool CompareConstants(OpCode op, object a, object b)
        {
            if (a is ulong or uint || b is ulong or uint)
            {
                var ux = Convert.ToUInt64(a);
                var uy = Convert.ToUInt64(b);
                return op switch
                {
                    OpCode.CheckEqual => ux == uy,
                    OpCode.CheckNotEqual => ux != uy,
                    OpCode.CheckGreater => ux > uy,
                    OpCode.CheckLess => ux < uy,
                    OpCode.CheckGreaterOrEqual => ux >= uy,
                    OpCode.CheckLessOrEqual => ux <= uy,
                    _ => false
                };
            }

            try
            {
                var x = Convert.ToInt64(a);
                var y = Convert.ToInt64(b);
                return op switch
                {
                    OpCode.CheckEqual => x == y,
                    OpCode.CheckNotEqual => x != y,
                    OpCode.CheckGreater => x > y,
                    OpCode.CheckLess => x < y,
                    OpCode.CheckGreaterOrEqual => x >= y,
                    OpCode.CheckLessOrEqual => x <= y,
                    _ => false
                };
            }
            catch
            {
                var ux = Convert.ToUInt64(a);
                var uy = Convert.ToUInt64(b);
                return op switch
                {
                    OpCode.CheckEqual => ux == uy,
                    OpCode.CheckNotEqual => ux != uy,
                    OpCode.CheckGreater => ux > uy,
                    OpCode.CheckLess => ux < uy,
                    OpCode.CheckGreaterOrEqual => ux >= uy,
                    OpCode.CheckLessOrEqual => ux <= uy,
                    _ => false
                };
            }
        }


        /// <summary>
        /// True when a formatted call-receiver is a numeric/constant literal, which can never be a
        /// valid C# object receiver. IL2CPP emits the native 'this' pointer or a method-info as a
        /// constant in stripped builds; in that case the receiver should be 'this'.
        /// </summary>
        private static bool IsConstantReceiver(string receiver)
        {
            if (receiver is "0" or "1" or "null")
                return true;
            if (receiver.StartsWith("0x"))
                return true;
            // Any pure integer literal (e.g. "42") is not a valid receiver.
            return int.TryParse(receiver, out _);
        }

        private bool IsLikelyReferenceType(object operand)
        {
            if (operand is LocalVariable local)
                return local.IsThis || (local.Type != null && !IsValueType(local.Type));
            if (operand is FieldReference field)
                return field.Field?.FieldType != null && !IsValueType(field.Field.FieldType);
            if (operand is MemoryOperand mem && mem.Base is LocalVariable baseLocal && mem.Index == null)
            {
                var type = baseLocal.Type ?? (baseLocal.IsThis || (!_method.IsStatic && !_outerThisAliases.Contains(baseLocal.Name)) ? _method.DeclaringType : null);
                if (type != null)
                {
                    var resolved = FindFieldByOffset(type, (long)mem.Addend);
                    if (resolved?.FieldType != null)
                        return !IsValueType(resolved.FieldType);
                }
            }
            return false;
        }

        private static bool IsBooleanType(object operand)
        {
            return operand switch
            {
                LocalVariable local => local.Type != null && local.Type.Name == "Boolean",
                FieldReference field => field.Field?.FieldType != null && field.Field.FieldType.Name == "Boolean",
                _ => false
            };
        }

        /// <summary>
        /// Like <see cref="IsBooleanType"/> but also recognises offset-based field accesses
        /// (MemoryOperand) on `this`/a typed local whose resolved field is a System.Boolean. This
        /// lets us collapse `boolField != 0` → `boolField` and `boolField == 0` → `!boolField`
        /// even when the access was not resolved to a FieldReference.
        /// </summary>
        private bool IsBooleanOperand(object operand)
        {
            if (IsBooleanType(operand))
                return true;
            if (operand is LocalVariable lv && _booleanLocals != null && _booleanLocals.Contains(lv))
                return true;
            if (operand is MemoryOperand mem && mem.Base is LocalVariable baseLocal)
            {
                var type = baseLocal.Type ?? (baseLocal.IsThis || (!_method.IsStatic && !_outerThisAliases.Contains(baseLocal.Name)) ? _method.DeclaringType : null);
                if (type != null)
                {
                    var field = FindFieldByOffset(type, mem.Addend);
                    if (field?.FieldType?.Name == "Boolean")
                        return true;
                }
            }
            return false;
        }

        private static bool IsBooleanZero(object operand)
        {
            return operand switch
            {
                ulong ul => ul == 0 || ul == 1,
                uint ui => ui == 0 || ui == 1,
                int i => i == 0 || i == 1,
                long l => l == 0 || l == 1,
                _ => false
            };
        }

        private static bool GetBooleanZeroValue(object operand)
        {
            return operand switch
            {
                ulong ul => ul != 0,
                uint ui => ui != 0,
                int i => i != 0,
                long l => l != 0,
                _ => false
            };
        }

        private static bool IsValueType(TypeAnalysisContext type)
        {
            var name = type.Name;
            return name is "Int32" or "UInt32" or "Int64" or "UInt64"
                or "Int16" or "UInt16" or "SByte" or "Byte"
                or "Single" or "Double" or "Boolean" or "Char"
                or "IntPtr" or "UIntPtr" or "Decimal";
        }

        /// <summary>
        /// Finds the field at the given IL2CPP layout offset, walking up the base-type hierarchy so
        /// that field accesses into inherited members resolve (their offset is relative to the full
        /// object, not just the most-derived type).
        /// </summary>
        private static FieldAnalysisContext? FindFieldByOffset(TypeAnalysisContext? type, long offset)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                var field = current.Fields.FirstOrDefault(f => !f.IsStatic && f.BackingData?.FieldOffset == offset);
                if (field != null)
                    return field;

                // Stop at System.Object / ValueType to avoid walking into framework roots.
                if (current.Namespace == "System" && current.Name is "Object" or "ValueType")
                    break;
            }
            return null;
        }

        private static (FieldAnalysisContext field, long subOffset)? FindEnclosingField(TypeAnalysisContext? type, long offset)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                var fields = current.Fields
                    .Where(f => !f.IsStatic && f.BackingData?.FieldOffset is { } fo && fo <= offset)
                    .OrderByDescending(f => f.BackingData!.FieldOffset)
                    .ToList();
                if (fields.Count == 0)
                {
                    if (current.Namespace == "System" && current.Name is "Object" or "ValueType")
                        break;
                    continue;
                }

                // The field with the greatest offset <= target is the only plausible container.
                var f = fields[0];
                var fo = f.BackingData!.FieldOffset;
                long extent;
                var sibling = current.Fields
                    .Where(s => !s.IsStatic && s.BackingData?.FieldOffset is { } so && so > fo)
                    .OrderBy(s => s.BackingData!.FieldOffset)
                    .FirstOrDefault();
                if (sibling != null)
                    extent = sibling.BackingData!.FieldOffset - fo;
                else
                    extent = GetVectorComponentCount(f.FieldType) * 4; // last field: only trust vector types
                if (offset < fo + extent)
                    return (f, offset - fo);

                if (current.Namespace == "System" && current.Name is "Object" or "ValueType")
                    break;
            }
            return null;
        }

        private static int GetVectorComponentCount(TypeAnalysisContext? type)
        {
            if (type == null) return 0;
            return type.Name switch
            {
                "Vector2" => 2,
                "Vector3" => 3,
                "Vector4" or "Quaternion" or "Color" or "Color32" => 4,
                _ => 0
            };
        }

        private static string? GetVectorComponentName(TypeAnalysisContext? type, long subOffset)
        {
            if (type == null || subOffset < 0 || subOffset % 4 != 0) return null;
            var idx = (int)(subOffset / 4);
            var names = type.Name switch
            {
                "Vector2" => new[] { "x", "y" },
                "Vector3" => new[] { "x", "y", "z" },
                "Vector4" or "Quaternion" => new[] { "x", "y", "z", "w" },
                "Color" or "Color32" => new[] { "r", "g", "b", "a" },
                _ => null
            };
            if (names == null || idx >= names.Length) return null;
            return names[idx];
        }

        /// <summary>
        /// True when the operand reads the compiler-generated <>4__this field (the captured
        /// enclosing instance) off a display class, whether resolved as a FieldReference or as an
        /// offset-based MemoryOperand.
        /// </summary>
        private bool IsCapturedOuterThisRead(object operand)
        {
            switch (operand)
            {
                case FieldReference { Field.Name: "<>4__this" }:
                    return true;
                case MemoryOperand { Base: LocalVariable memBase } mem when mem.Addend > 0:
                    // The base local's type may be unset when it is 'this'; fall back to the
                    // declaring (display class) type in that case.
                    var baseType = memBase.Type ?? (memBase.IsThis ? _method.DeclaringType : null);
                    if (baseType == null)
                        return false;
                    var field = FindFieldByOffset(baseType, (long)mem.Addend);
                    return field?.Name == "<>4__this";
                default:
                    return false;
            }
        }

        private string FormatRValueOperand(object operand)
        {
            var formatted = FormatOperand(operand);
            return formatted.StartsWith("/* [", StringComparison.Ordinal)
                ? $"default {formatted}"
                : formatted;
        }

        private string FormatExprOperand(object operand, string fallbackLiteral = "0")
        {
            var formatted = FormatOperand(operand);
            return formatted.StartsWith("/* [", StringComparison.Ordinal)
                ? $"{fallbackLiteral} {formatted}"
                : formatted;
        }

        private string FormatOperand(object operand)
        {
            return operand switch
            {
                LocalVariable local => ResolveLocalName(local),
                FieldReference field => FormatFieldReference(field),
                string s => $"\"{EscapeString(s)}\"",
                int i => i.ToString(),
                uint ui => ui.ToString(),
                long l => l.ToString(),
                ulong ul => FormatULongOperand(ul),
                float f => FormatFloat(f),
                double d => $"{d}",
                bool b => b ? "true" : "false",
                TypeAnalysisContext type => FormatTypeName(type),
                MethodAnalysisContext method => FormatMemberCallExpression(method.DeclaringType, method.Name, null, true, method),
                MemoryOperand mem => FormatMemoryOperand(mem),
                Instruction instr => $"@{instr.Index}",
                Block block => $"Block_{block.ID}",
                _ => $"/* {operand} */"
            };
        }

        /// <summary>
        /// Scans all ISIL instructions for locals and assigns human-readable names derived from
        /// their type. For example a local of type Foxo becomes "foxo"; if there are two such
        /// locals they become "foxo" and "foxo2".
        /// </summary>
        private void BuildFriendlyLocalNames(ISILControlFlowGraph cfg)
        {
            var typeNames = new Dictionary<string, string>(); // FullName → friendly base name
            var localTypes = new Dictionary<string, string>(); // local name → type FullName

            // Collect parameter names so we never rename them
            var rawParamNames = new HashSet<string>(
                (_method.ParameterLocals ?? []).Where(p => !p.IsThis).Select(p => p.Name),
                StringComparer.Ordinal);
            foreach (var p in _method.Parameters)
            {
                if (!string.IsNullOrEmpty(p.ParameterName))
                    rawParamNames.Add(p.ParameterName);
            }

            void RegisterLocal(LocalVariable lv)
            {
                if (lv == null || lv.IsThis || lv.IsReturn || lv.IsMethodInfo
                    || lv.Name is "Il2CppMethodInfo" or "methodInfo")
                    return;
                if (lv.Type == null)
                    return;
                // Never rename method parameters away from their metadata name
                if (rawParamNames.Contains(lv.Name))
                    return;
                var key = lv.Type.FullName;
                if (localTypes.ContainsKey(lv.Name))
                    return; // already registered
                localTypes[lv.Name] = key;

                if (!typeNames.ContainsKey(key))
                    typeNames[key] = DeriveBaseName(lv.Type);
            }

            foreach (var block in cfg.Blocks)
            {
                foreach (var instr in block.Instructions)
                {
                    foreach (var op in instr.Operands)
                    {
                        switch (op)
                        {
                            case LocalVariable lv:
                                RegisterLocal(lv);
                                break;
                            case FieldReference fr:
                                RegisterLocal(fr.Local);
                                break;
                            case MemoryOperand { Base: LocalVariable mb }:
                                RegisterLocal(mb);
                                break;
                        }
                    }
                    if (instr.Destination is LocalVariable dest)
                        RegisterLocal(dest);
                    if (instr.Destination is MemoryOperand { Base: LocalVariable destBase })
                        RegisterLocal(destBase);
                }
            }

            // Second pass: assign collision-free friendly names keyed by base name and avoiding
            // parameter names, keywords, or the enclosing class name.
            var usedNames = new HashSet<string>(_sanitizedParamNames, StringComparer.Ordinal)
            {
                "this",
                "returnValue",
                "value"
            };
            if (_method.DeclaringType != null)
                usedNames.Add(CsFileUtils.GetConstructorTypeName(_method.DeclaringType));

            var baseNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kvp in localTypes)
            {
                var baseName = typeNames[kvp.Value];
                baseNameCounts.TryGetValue(baseName, out var count);
                count++;
                var candidate = count == 1 ? baseName : $"{baseName}{count}";
                while (!usedNames.Add(candidate))
                {
                    count++;
                    candidate = $"{baseName}{count}";
                }
                baseNameCounts[baseName] = count;
                _friendlyLocalNames[kvp.Key] = candidate;
            }
        }

        /// <summary>
        /// Derives a camelCase base name from a type, e.g. Foxo → "foxo", Animator → "animator".
        /// </summary>
        private static string DeriveBaseName(TypeAnalysisContext type)
        {
            var name = type.Name;

            // Primitive type mappings
            return name switch
            {
                "Boolean" => "flag",
                "Int32" or "UInt32" or "Int64" or "UInt64" or "Int16" or "UInt16"
                    or "Single" or "Double" or "Decimal" or "SByte" or "Byte" => "num",
                "Char" => "ch",
                "String" => "text",
                "Object" => "obj",
                "IntPtr" or "UIntPtr" => "ptr",
                _ => CamelCase(name)
            };
        }

        private static string CamelCase(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "val";
            // Handle array types: "String[]" → camelCase("String") + "Array"
            var isArray = name.EndsWith("[]");
            if (isArray)
                name = name.Substring(0, name.Length - 2);
            // Strip generic suffix like `1
            var idx = name.IndexOf('`');
            if (idx >= 0)
                name = name.Substring(0, idx);
            if (name.Length == 0)
                return isArray ? "valArray" : "val";
            var sanitized = CsFileUtils.SanitizeIdentifier(name);
            var trimmed = sanitized.StartsWith("@", StringComparison.Ordinal) ? sanitized[1..] : sanitized;
            var result = char.ToLowerInvariant(trimmed[0]) + (trimmed.Length > 1 ? trimmed[1..] : "");
            if (isArray)
                result += "Array";
            return CsFileUtils.SanitizeIdentifier(result);
        }

        private string FormatLocalName(LocalVariable local)
        {
            if (local.IsThis) return "this";
            if (local.IsReturn) return "returnValue";
            if (local.IsMethodInfo && local.Type is RuntimeMethodInfoAnalysisContext methodInfo)
                return $"methodof({methodInfo.RepresentedMethod.DeclaringType?.Name}.{methodInfo.RepresentedMethod.Name})";
            if (local.Type is RuntimeClassTypeAnalysisContext classType)
                return $"typeof({FormatTypeName(classType.RepresentedType)})";
            if (local.Name == "Il2CppMethodInfo")
                return "Il2CppType";
            return local.Name;
        }

        private string ResolveLocalName(LocalVariable local)
        {
            var name = FormatLocalName(local);
            // FormatLocalName returns "this" for IsThis etc. — in those cases just return it.
            if (name is "this" or "returnValue" or "Il2CppType" || name.StartsWith("methodof(") || name.StartsWith("typeof("))
                return name;

            // Apply copy propagation aliases to get the root variable
            if (_copyAliases.TryGetValue(name, out var alias))
                name = alias;
            // Check if this local is a copy of 'this' or captured enclosing '_this'
            if (_thisAliases.Contains(name))
                return "this";
            if (_outerThisAliases.Contains(name))
                return "this._this";
            // Heuristic: if local's type matches the declaring type and we're in a non-static method, it's 'this'
            if (!_method.IsStatic && _method.DeclaringType != null && local.Type != null
                && local.Type.FullName == _method.DeclaringType.FullName)
                return "this";
            if (_paramNameRemap.TryGetValue(name, out var safeParam))
                return safeParam;
            return ApplyFriendlyName(name);
        }

        private string ApplyFriendlyName(string rawName)
        {
            if (_friendlyLocalNames.TryGetValue(rawName, out var friendly))
                return friendly;
            return CsFileUtils.SanitizeIdentifier(rawName);
        }

        private string FormatFieldReference(FieldReference field)
        {
            // Reading the captured outer instance (<>4__this) off a display class yields `this._this`.
            if (field.Field.Name == "<>4__this")
                return "this._this";

            var localName = ResolveLocalName(field.Local);
            if (field.Field.Name == "m_value" && field.Field.DeclaringType?.Namespace == "System"
                && IsPrimitiveTypeName(field.Field.DeclaringType.Name))
                return localName;
            var fieldName = FormatFieldMemberName(field.Field.Name, field.Field.DeclaringType);
            return $"{localName}.{fieldName}";
        }

        private static string FormatULongOperand(ulong ul)
        {
            return ul switch
            {
                0 => "0",
                1 => "1",
                0xFFFFFFFF => "-1",
                0xFFFFFF => "-1",
                _ => $"0x{ul:X}"
            };
        }

        private static string FormatFloat(float f)
        {
            if (float.IsNaN(f)) return "float.NaN";
            if (float.IsInfinity(f)) return f > 0 ? "float.PositiveInfinity" : "float.NegativeInfinity";
            return f.ToString("G", System.Globalization.CultureInfo.InvariantCulture) + "f";
        }

        private static bool IsPrimitiveTypeName(string name)
        {
            return name is "Boolean" or "Byte" or "SByte" or "Int16" or "UInt16"
                or "Int32" or "UInt32" or "Int64" or "UInt64" or "Single"
                or "Double" or "Char" or "String";
        }

        /// <summary>
        /// Formats the right-hand side value assigned to the return local by an instruction, or null
        /// if the instruction cannot be represented as a plain value (e.g. unsupported opcode).
        /// </summary>
        private string? FormatReturnRhs(Instruction instr)
        {
            switch (instr.OpCode)
            {
                case OpCode.Move when instr.Operands.Count >= 2:
                    if (_method.ReturnType is { Namespace: "System", Name: "Boolean" })
                    {
                        if (IsZero(instr.Operands[1])) return "false";
                        if (IsNonNegativeInt(instr.Operands[1])) return "true";
                    }
                    return FormatRValueOperand(instr.Operands[1]);

                case OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide
                    or OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.And or OpCode.Or or OpCode.Xor
                    when instr.Operands.Count >= 3:
                    var bop = instr.OpCode switch
                    {
                        OpCode.Add => "+",
                        OpCode.Subtract => "-",
                        OpCode.Multiply => "*",
                        OpCode.Divide => "/",
                        OpCode.ShiftLeft => "<<",
                        OpCode.ShiftRight => ">>",
                        OpCode.And => "&",
                        OpCode.Or => "|",
                        OpCode.Xor => "^",
                        _ => "?"
                    };
                    return $"{FormatExprOperand(instr.Operands[1])} {bop} {FormatExprOperand(instr.Operands[2])}";

                case OpCode.Not or OpCode.Negate when instr.Operands.Count >= 2:
                    var uop = instr.OpCode == OpCode.Not ? "~" : "-";
                    return $"{uop}{FormatExprOperand(instr.Operands[1])}";

                // Call/Newobj definitions are left as-is (returning a reconstructed call here would
                // duplicate WriteCall's logic and risk divergence); the same-block inline already
                // handles the common `returnValue = Call(); return returnValue;` case.
                case OpCode.Call or OpCode.Newobj:
                    return null;

                default:
                    return null;
            }
        }

        private string FormatTypeOperand(object operand)
        {
            return operand switch
            {
                RuntimeClassTypeAnalysisContext classType => FormatTypeName(classType.RepresentedType),
                TypeAnalysisContext type => FormatTypeName(type),
                LocalVariable local => local.Type != null ? FormatTypeName(local.Type) : "object",
                _ => "object"
            };
        }

        private string FormatMemoryOperand(MemoryOperand mem)
        {
            // Absolute-address constant (no base/offset arithmetic) — these are IL2CPP literal-pool
            // entries (e.g. `360f`). Read the bytes from the binary and emit a real numeric literal.
            if (mem.IsConstant)
            {
                var literal = TryResolveConstLiteral(mem.Addend);
                if (literal != null)
                    return literal;
            }

            // Array length pattern: [arr + 0x18] on 64-bit (0x0C on 32-bit)
            if (mem.Base is LocalVariable arrLenLocal && mem.Index == null
                && arrLenLocal.Type is SzArrayTypeAnalysisContext or ArrayTypeAnalysisContext)
            {
                var lengthOffset = _method.AppContext.Binary?.is32Bit == true ? 0x0CL : 0x18L;
                if ((long)mem.Addend == lengthOffset)
                    return $"{ResolveLocalName(arrLenLocal)}.Length";
            }

            // Try to resolve to a field if base is a known type (walking the base-type hierarchy,
            // since IL2CPP field offsets are relative to the full object layout including bases).
            if (mem.Base is LocalVariable local && local.Type != null && mem.Addend > 0 && mem.Index == null)
            {
                var field = FindFieldByOffset(local.Type, (long)mem.Addend);
                if (field != null)
                {
                    // Reading <>4__this off a display class yields `this._this`.
                    if (field.Name == "<>4__this")
                        return "this._this";
                    var baseName = ResolveLocalName(local);
                    if (baseName != "this" && !_method.IsStatic && _method.DeclaringType != null
                        && _method.DeclaringType.Fields.Any(f => f.Name == field.Name))
                        baseName = "this";
                    if (field.Name == "m_value" && field.DeclaringType?.Namespace == "System"
                        && IsPrimitiveTypeName(field.DeclaringType.Name))
                        return baseName;
                    return $"{baseName}.{FormatFieldMemberName(field.Name, field.DeclaringType)}";
                }

                // Offset lands inside a struct/vector field (e.g. this.worldPos.z).
                var enclosing = FindEnclosingField(local.Type, (long)mem.Addend);
                if (enclosing != null)
                {
                    var comp = GetVectorComponentName(enclosing.Value.field.FieldType, enclosing.Value.subOffset);
                    if (comp != null)
                    {
                        var baseName = ResolveLocalName(local);
                        if (baseName != "this" && !_method.IsStatic && _method.DeclaringType != null
                            && _method.DeclaringType.Fields.Any(f => f.Name == enclosing.Value.field.Name))
                            baseName = "this";
                        return $"{baseName}.{FormatFieldMemberName(enclosing.Value.field.Name, enclosing.Value.field.DeclaringType)}.{comp}";
                    }
                }
            }

            // Heuristic: field access where base is a local with no type, but the field offset
            // matches a field on the declaring type → it's 'this'
            if (!_method.IsStatic && _method.DeclaringType != null && mem.Base is LocalVariable thisCandidate && thisCandidate.Type == null && mem.Addend > 0 && mem.Index == null)
            {
                var field = FindFieldByOffset(_method.DeclaringType, (long)mem.Addend);
                if (field != null)
                {
                    if (field.Name == "<>4__this")
                        return "this._this";
                    var baseName = "this";
                    return $"{baseName}.{FormatFieldMemberName(field.Name, field.DeclaringType)}";
                }

                var enclosing = FindEnclosingField(_method.DeclaringType, (long)mem.Addend);
                if (enclosing != null)
                {
                    var comp = GetVectorComponentName(enclosing.Value.field.FieldType, enclosing.Value.subOffset);
                    if (comp != null)
                        return $"this.{FormatFieldMemberName(enclosing.Value.field.Name, enclosing.Value.field.DeclaringType)}.{comp}";
                }
            }

            // Array/list element access pattern: [base + dataOffset + index * elementSize]
            if (mem.Index != null && mem.Scale > 0 && mem.Base is LocalVariable arrLocal && arrLocal.Type != null)
            {
                var indexExpr = FormatOperand(mem.Index);
                var baseName = ResolveLocalName(arrLocal);
                return $"{baseName}[{indexExpr}]";
            }

            var parts = new List<string>();
            if (mem.Base != null)
                parts.Add(FormatOperand(mem.Base));
            if (mem.Addend != 0)
                parts.Add($"0x{mem.Addend:X}");
            if (mem.Index != null)
            {
                var indexPart = FormatOperand(mem.Index);
                if (mem.Scale > 1)
                    indexPart += $" * {mem.Scale}";
                parts.Add(indexPart);
            }
            return parts.Count > 0 ? $"/* [{string.Join(" + ", parts)}] */" : "/* [?] */";
        }

        /// <summary>
        /// Resolves an absolute-address constant (IL2CPP literal-pool entry, e.g. `360f`) by reading
        /// the bytes at that virtual address from the binary. Returns a C# numeric literal, or null if
        /// the address can't be read or the value doesn't look like a hand-authored constant (e.g. it
        /// is a re-interpreted pointer). Reads 4 bytes first (the common float case) and falls back
        /// to 8 bytes (double) only when the float interpretation is implausible.
        /// </summary>
        private string? TryResolveConstLiteral(long addend)
        {
            try
            {
                var binary = _method.AppContext.Binary;
                if (binary == null || !binary.TryMapVirtualAddressToRaw((ulong)addend, out var raw))
                    return null;

                var bytes = binary.Reader.ReadByteArrayAtRawAddress(raw, 8);
                if (bytes == null || bytes.Length < 4)
                    return null;

                var f = BitConverter.ToSingle(bytes, 0);
                var fLooksLikeLiteral = !float.IsNaN(f) && !float.IsInfinity(f)
                    && (f == 0f || (Math.Abs(f) >= 1e-7f && Math.Abs(f) < 1e30f))
                    && !(Math.Abs(f) >= 1e7 && f == Math.Truncate(f)); // large integers are likely pointers
                if (fLooksLikeLiteral)
                {
                    var fs = f.ToString("R", CultureInfo.InvariantCulture);
                    if (fs.Length <= 17)
                        return $"{fs}f";
                }

                if (bytes.Length >= 8)
                {
                    var d = BitConverter.ToDouble(bytes, 0);
                    var dLooksLikeLiteral = !double.IsNaN(d) && !double.IsInfinity(d)
                        && (d == 0.0 || (Math.Abs(d) >= 1e-12 && Math.Abs(d) < 1e300))
                        && !(Math.Abs(d) >= 1e15 && d == Math.Truncate(d));
                    if (dLooksLikeLiteral)
                    {
                        var ds = d.ToString("R", CultureInfo.InvariantCulture);
                        if (ds.Length <= 17)
                            return $"{ds}d";
                    }
                }
            }
            catch
            {
                // If anything fails, leave the operand unresolved.
            }
            return null;
        }

        private static string GetIndent(int level) => new('\t', level);
    }
}
