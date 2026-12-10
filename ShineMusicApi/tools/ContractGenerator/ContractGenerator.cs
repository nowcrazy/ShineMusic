using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ShineMusic.Tools.Contracts;

public static partial class ContractGenerator
{
    private static readonly Dictionary<string, string> Primitives = new(StringComparer.Ordinal)
    {
        ["string"] = "string", ["bool"] = "boolean", ["int"] = "number", ["long"] = "number",
        ["double"] = "number", ["float"] = "number", ["decimal"] = "number", ["Guid"] = "string",
        ["DateTime"] = "string", ["DateTimeOffset"] = "string", ["DateOnly"] = "string",
        ["TimeSpan"] = "string", ["Uri"] = "string", ["object"] = "unknown",
        ["JsonElement"] = "unknown", ["System.Text.Json.JsonElement"] = "unknown"
    };

    public static string FindRoot(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "ShineMusicApi", "ShineMusic.Model")))
                return directory.FullName;
        throw new InvalidOperationException("找不到仓库根目录，请从仓库或前端目录运行。");
    }

    public static string Generate(string root) => Render(ReadContracts(root));

    public static string GenerateValidation(string root) => RenderValidation(ReadContracts(root));

    private static IReadOnlyCollection<Contract> ReadContracts(string root)
    {
        var records = new Dictionary<string, Contract>(StringComparer.Ordinal);
        foreach (var (project, folder, fileName) in new[]
                 { ("ShineMusic.Model", "Contracts", ""), ("ShineMusic.Api", "Controllers", ""), ("ShineMusic.Service", "", "TokenService.cs") })
        {
            var sourceRoot = Path.Combine(root, "ShineMusicApi", project);
            foreach (var file in Directory.EnumerateFiles(Path.Combine(sourceRoot, folder), "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var parts = Path.GetRelativePath(sourceRoot, file).Split(Path.DirectorySeparatorChar);
                if (parts.Any(part => part is "obj" or "bin" or "Migrations") || (fileName.Length > 0 && Path.GetFileName(file) != fileName)) continue;
                var source = "ShineMusicApi/" + project + "/" + string.Concat(parts[..^1].Where(part => part is "Contracts" or "Controllers").Select(part => part + "/")) + parts[^1];
                foreach (var contract in Parse(File.ReadAllText(file), source)) records[contract.Name] = contract;
            }
        }
        return records.Values;
    }

    public static IReadOnlyList<Contract> Parse(string text, string source)
    {
        var syntax = CSharpSyntaxTree.ParseText(text).GetRoot();
        return syntax.DescendantNodes().OfType<RecordDeclarationSyntax>()
            .Where(record => record.Modifiers.Any(SyntaxKind.PublicKeyword) && record.Modifiers.Any(SyntaxKind.SealedKeyword))
            .Select(record =>
            {
                var doc = string.Join("\n", record.GetLeadingTrivia()
                    .Where(trivia => trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
                        || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                    .Select(trivia => trivia.ToFullString()));
                var summary = SummaryRegex().Match(doc);
                var docs = ParamDocRegex().Matches(doc).ToDictionary(match => match.Groups[1].Value, match => Normalize(match.Groups[2].Value), StringComparer.Ordinal);
                return new Contract(record.Identifier.ValueText,
                    record.TypeParameterList?.Parameters.Select(parameter => parameter.Identifier.ValueText).ToArray() ?? [],
                    (record.ParameterList?.Parameters.Select(parameter => new Property(parameter.Type!.WithoutTrivia().ToString(), parameter.Identifier.ValueText)) ?? [])
                        .Concat(record.Members.OfType<PropertyDeclarationSyntax>().Where(property => property.Modifiers.Any(SyntaxKind.PublicKeyword) && !property.Modifiers.Any(SyntaxKind.StaticKeyword)).Select(property => new Property(property.Type.WithoutTrivia().ToString(), property.Identifier.ValueText))).DistinctBy(property => property.Name, StringComparer.Ordinal).ToArray(),
                    summary.Success ? Normalize(summary.Groups[1].Value) : null, docs, source);
            }).ToArray();
    }

    public static string Render(IEnumerable<Contract> contracts)
    {
        var records = contracts.OrderBy(record => record.Name, StringComparer.Ordinal).ToArray();
        var counts = records.GroupBy(record => TsName(record.Name), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var aliases = records.ToDictionary(record => record.Name, record => counts[TsName(record.Name)] > 1 ? "Api" + record.Name : TsName(record.Name), StringComparer.Ordinal);
        var lines = new List<string> { Header + "\n\n" };
        foreach (var record in records)
        {
            if (record.Summary is not null) lines.Add($"/** {record.Summary} */");
            lines.Add($"/** 来源：`{record.Source}` */");
            var generic = record.GenericParameters.Length == 0 ? "" : "<" + string.Join(", ", record.GenericParameters) + ">";
            lines.Add($"export interface {aliases[record.Name]}{generic} {{");
            foreach (var property in record.Properties)
            {
                if (record.Docs.TryGetValue(property.Name, out var doc)) lines.Add($"  /** {doc} */");
                var type = ToType(SyntaxFactory.ParseTypeName(property.Type), aliases, record.GenericParameters);
                var optional = type.EndsWith("| null", StringComparison.Ordinal) ? "?" : "";
                lines.Add($"  {char.ToLowerInvariant(property.Name[0])}{property.Name[1..]}{optional}: {type}");
            }
            if (record.Properties.Length == 0) lines.Add("  [key: string]: never");
            lines.Add("}");
            lines.Add("");
        }
        return string.Join('\n', lines).ReplaceLineEndings("\n").TrimEnd() + "\n";
    }

    private static string ToType(TypeSyntax type, Dictionary<string, string> aliases, string[] genericParameters)
    {
        if (type is NullableTypeSyntax nullable) return ToType(nullable.ElementType, aliases, genericParameters) + " | null";
        if (type is ArrayTypeSyntax array)
        {
            var inner = ToType(array.ElementType, aliases, genericParameters);
            foreach (var rank in array.RankSpecifiers)
            {
                if (rank.Rank != 1) throw new InvalidOperationException("Multidimensional arrays require an explicit JSON contract.");
                inner = ArrayOf(inner);
            }
            return inner;
        }
        if (type is GenericNameSyntax generic)
        {
            var name = generic.Identifier.ValueText;
            var arguments = generic.TypeArgumentList.Arguments.Select(argument => ToType(argument, aliases, genericParameters)).ToArray();
            if (name is "IReadOnlyList" or "IList" or "List" or "ICollection" or "IEnumerable") return ArrayOf(arguments[0]);
            if (name is "IReadOnlyDictionary" or "IDictionary" or "Dictionary") return $"Record<{string.Join(", ", arguments)}>";
            return $"{aliases.GetValueOrDefault(name, TsName(name))}<{string.Join(", ", arguments)}>";
        }
        var value = type.ToString();
        if (genericParameters.Contains(value, StringComparer.Ordinal)) return value;
        return Primitives.GetValueOrDefault(value) ?? aliases.GetValueOrDefault(value, TsName(value));
    }

    private static string ArrayOf(string inner) => "readonly " + (inner.Contains(" | ", StringComparison.Ordinal) || inner.StartsWith("readonly ", StringComparison.Ordinal) ? "(" + inner + ")" : inner) + "[]";
    private static string TsName(string name) => name.StartsWith("Api", StringComparison.Ordinal) ? name : "Api" + SuffixRegex().Replace(name, "");
    private static string Normalize(string text) => WhitespaceRegex().Replace(text, " ").Trim();

    [GeneratedRegex(@"(Dto|Request|Response)$")]
    private static partial Regex SuffixRegex();
    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
    [GeneratedRegex(@"<summary>(.*?)</summary>", RegexOptions.Singleline)]
    private static partial Regex SummaryRegex();
    [GeneratedRegex("<param name=\"([^\"]+)\">(.*?)</param>", RegexOptions.Singleline)]
    private static partial Regex ParamDocRegex();

    public sealed record Property(string Type, string Name);
    public sealed record Contract(string Name, string[] GenericParameters, Property[] Properties, string? Summary, Dictionary<string, string> Docs, string Source);

    private const string Header = """
/**
 * ============================================================================
 * 【自动生成，请勿手工修改】
 *
 * 本文件由 `dotnet run --project ShineMusicApi/tools/ContractGenerator` 从后端
 * `ShineMusicApi` 目录下的 `public sealed record` DTO 生成。
 *
 * 单一来源：后端 Contracts → App 与 Web 两份同名文件，内容完全一致。
 *
 * 修改契约的流程：
 *   1. 改后端 Contracts/ 下的 record；
 *   2. 跑 `yarn gen:contracts`（App / Web 任一目录）重新生成两份文件；
 *   3. `git diff` 里同步出现的前端变化就是「本次契约变更的影响面」。
 *
 * 若后端的改动没有反映到这里，说明命令没跑；直接手改本文件会在下次生成时被覆盖。
 *
 * 命名规则：C# `XxxDto` / `XxxRequest` / `XxxResponse` → TS `ApiXxx`。
 * 与历史手写名不一致的类型，在 `src/types/music.ts` 中以 export alias 收口，
 * 页面只需 import 老名字，迁移期不需要改业务代码。
 * ============================================================================
 */
""";
}
