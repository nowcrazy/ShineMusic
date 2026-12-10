using ShineMusic.Tools.Contracts;
using Xunit;

namespace ShineMusic.Tools.Tests;

public sealed class ValidationGeneratorTests
{
    [Fact]
    public void Validation_is_generated_from_the_same_nested_nullable_and_generic_contracts()
    {
        const string source = """
            public sealed record EntryDto(string Name, int Count, bool Enabled, string? Note);
            public sealed record PageResult<T>(IReadOnlyList<T> Items, int Total);
            public sealed record ResponseDto(PageResult<EntryDto> Page, IReadOnlyDictionary<string, EntryDto?> Values);
            """;
        var generated = ContractGenerator.RenderValidation(ContractGenerator.Parse(source, "fixture.cs"));

        Assert.Contains("export const ApiEntryContract: ApiContract<Api.ApiEntry>", generated, StringComparison.Ordinal);
        Assert.Contains("name: { contract: contract.string }", generated, StringComparison.Ordinal);
        Assert.Contains("count: { contract: contract.number }", generated, StringComparison.Ordinal);
        Assert.Contains("enabled: { contract: contract.boolean }", generated, StringComparison.Ordinal);
        Assert.Contains("note: { contract: contract.nullable(contract.string), optional: true }", generated, StringComparison.Ordinal);
        Assert.Contains("export function ApiPageResultContract<T>(contractT: ApiContract<T>)", generated, StringComparison.Ordinal);
        Assert.Contains("items: { contract: contract.array(contractT) }", generated, StringComparison.Ordinal);
        Assert.Contains("page: { contract: contract.lazy(() => ApiPageResultContract(contract.lazy(() => ApiEntryContract))) }", generated, StringComparison.Ordinal);
        Assert.Contains("values: { contract: contract.record(contract.nullable(contract.lazy(() => ApiEntryContract))) }", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_keeps_recursive_references_lazy_and_matches_disambiguated_type_names()
    {
        const string source = """
            public sealed record NodeDto(string Label, IReadOnlyList<NodeDto> Children);
            public sealed record NodeRequest(string Name);
            public sealed record WrapperDto(NodeDto Node, NodeRequest Request);
            """;
        var generated = ContractGenerator.RenderValidation(ContractGenerator.Parse(source, "fixture.cs"));

        Assert.Contains("export const ApiNodeDtoContract: ApiContract<Api.ApiNodeDto>", generated, StringComparison.Ordinal);
        Assert.Contains("children: { contract: contract.array(contract.lazy(() => ApiNodeDtoContract)) }", generated, StringComparison.Ordinal);
        Assert.Contains("request: { contract: contract.lazy(() => ApiNodeRequestContract) }", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_contract_types_fail_generation_instead_of_disabling_validation()
    {
        var contracts = ContractGenerator.Parse("public sealed record ResponseDto(UnmappedValue Value);", "fixture.cs");
        var error = Assert.Throws<InvalidOperationException>(() => ContractGenerator.RenderValidation(contracts));
        Assert.Contains("UnmappedValue", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_output_is_repeatable_and_uses_normalized_line_endings()
    {
        var records = ContractGenerator.Parse("public sealed record ZebraDto(); public sealed record AlphaDto(string Value);", "fixture.cs");
        var generated = ContractGenerator.RenderValidation(records);

        Assert.Equal(generated, ContractGenerator.RenderValidation(records.Reverse()));
        Assert.DoesNotContain("\r", generated, StringComparison.Ordinal);
        Assert.EndsWith("\n", generated, StringComparison.Ordinal);
    }
}
