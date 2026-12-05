using ShineMusic.Tools.Contracts;
using Xunit;

namespace ShineMusic.Tools.Tests;

public sealed class ContractGeneratorTests
{
    [Fact]
    public void Parser_uses_csharp_syntax_for_attributes_default_values_and_nested_generics()
    {
        const string source = """
            public sealed record ExampleDto(
                [property: JsonPropertyName("label")] string Label = "a,b(c)",
                IReadOnlyDictionary<string, IReadOnlyList<int?>>? Values = null,
                string[]? Names = null);
            private sealed record InternalDto(string Secret);
            public record UnsealedDto(string Value);
            """;

        var records = ContractGenerator.Parse(source, "fixture.cs");
        var contract = Assert.Single(records);
        Assert.Equal("ExampleDto", contract.Name);
        Assert.Equal(3, contract.Properties.Length);
        var rendered = ContractGenerator.Render(records);
        Assert.Contains("  label: string\n", rendered, StringComparison.Ordinal);
        Assert.Contains("  values?: Record<string, readonly (number | null)[]> | null\n", rendered, StringComparison.Ordinal);
        Assert.Contains("  names?: readonly string[] | null\n", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("Internal", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("Unsealed", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void Rendering_retains_distinct_contract_aliases_and_generic_parameters()
    {
        const string source = """
            public sealed record ThingDto(string Id);
            public sealed record ThingRequest(string Name);
            public sealed record Envelope<TValue, TError>(TValue Value, TError Error);
            public sealed record ResultDto(ThingDto Detail, ThingRequest Request, Envelope<ThingDto, string> Wrapped);
            """;

        var rendered = ContractGenerator.Render(ContractGenerator.Parse(source, "fixture.cs"));

        Assert.Contains("export interface ApiThingDto {", rendered, StringComparison.Ordinal);
        Assert.Contains("export interface ApiThingRequest {", rendered, StringComparison.Ordinal);
        Assert.Contains("export interface ApiEnvelope<TValue, TError> {", rendered, StringComparison.Ordinal);
        Assert.Contains("  value: TValue\n", rendered, StringComparison.Ordinal);
        Assert.Contains("  error: TError\n", rendered, StringComparison.Ordinal);
        Assert.Contains("  detail: ApiThingDto\n", rendered, StringComparison.Ordinal);
        Assert.Contains("  request: ApiThingRequest\n", rendered, StringComparison.Ordinal);
        Assert.Contains("  wrapped: ApiEnvelope<ApiThingDto, string>\n", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void Rendering_preserves_array_element_nullability_and_nested_arrays()
    {
        const string source = """
            public sealed record ArraysDto(IReadOnlyList<string?> Values, int[][] Matrix, IReadOnlyList<string>? Optional);
            """;

        var rendered = ContractGenerator.Render(ContractGenerator.Parse(source, "fixture.cs"));

        Assert.Contains("  values: readonly (string | null)[]\n", rendered, StringComparison.Ordinal);
        Assert.Contains("  matrix: readonly (readonly number[])[]\n", rendered, StringComparison.Ordinal);
        Assert.Contains("  optional?: readonly string[] | null\n", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void Rendering_sorts_contracts_ordinally_and_is_repeatable()
    {
        var contracts = ContractGenerator.Parse("public sealed record ZebraDto(); public sealed record AlphaDto();", "fixture.cs");

        var forward = ContractGenerator.Render(contracts);
        var reverse = ContractGenerator.Render(contracts.Reverse());

        Assert.Equal(forward, reverse);
        Assert.True(forward.IndexOf("export interface ApiAlpha", StringComparison.Ordinal) < forward.IndexOf("export interface ApiZebra", StringComparison.Ordinal));
        Assert.Contains("  [key: string]: never", forward, StringComparison.Ordinal);
        Assert.EndsWith("}\n", forward, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", forward, StringComparison.Ordinal);
    }

    [Fact]
    public void Parser_includes_public_record_properties_without_capturing_static_or_private_state()
    {
        const string source = """
            public sealed record BodyDto
            {
                public string Title { get; init; } = "Example";
                public IReadOnlyList<string?>? Artists { get; init; }
                public static string Shared { get; } = "Internal";
                private string Secret { get; init; } = "Internal";
            }
            """;

        var rendered = ContractGenerator.Render(ContractGenerator.Parse(source, "fixture.cs"));

        Assert.Contains("export interface ApiBody {", rendered, StringComparison.Ordinal);
        Assert.Contains("  title: string\n", rendered, StringComparison.Ordinal);
        Assert.Contains("  artists?: readonly (string | null)[] | null\n", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("shared:", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("secret:", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void Parser_does_not_duplicate_explicit_properties_that_replace_primary_constructor_properties()
    {
        const string source = """
            public sealed record NetworkDto(IReadOnlyList<string>? LocalIpv4s)
            {
                public IReadOnlyList<string>? LocalIpv4s { get; init; } = LocalIpv4s;
            }
            """;

        var contract = Assert.Single(ContractGenerator.Parse(source, "fixture.cs"));
        var property = Assert.Single(contract.Properties);
        Assert.Equal("LocalIpv4s", property.Name);
        var rendered = ContractGenerator.Render([contract]);
        Assert.Contains("  localIpv4s?: readonly string[] | null\n", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_uses_only_contract_sources_and_keeps_output_stable_when_modules_move()
    {
        using var fixture = new RepositoryFixture();
        fixture.Write("ShineMusic.Model/Contracts/Catalog/Sample.cs", "public sealed record PublicDto(string Title);");
        fixture.Write("ShineMusic.Model/Contracts/obj/Generated.cs", "public sealed record BuildArtifactDto(string Secret);");
        fixture.Write("ShineMusic.Model/Contracts/Migrations/Old.cs", "public sealed record MigrationDto(string Secret);");
        fixture.Write("ShineMusic.Model/Entities/Hidden.cs", "public sealed record EntityDto(string Secret);");
        fixture.Write("ShineMusic.Api/Controllers/Admin/Sample.cs", "public sealed record EndpointRequest(bool Enabled);");
        fixture.Write("ShineMusic.Service/Identity/TokenService.cs", "public sealed record AuthTokenResponse(string AccessToken);");
        fixture.Write("ShineMusic.Service/Other.cs", "public sealed record InternalServiceDto(string Secret);");

        var original = ContractGenerator.Generate(fixture.Root);

        Assert.Contains("export interface ApiPublic {", original, StringComparison.Ordinal);
        Assert.Contains("export interface ApiEndpoint {", original, StringComparison.Ordinal);
        Assert.Contains("export interface ApiAuthToken {", original, StringComparison.Ordinal);
        Assert.Contains("ShineMusicApi/ShineMusic.Model/Contracts/Sample.cs", original, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiBuildArtifact", original, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiMigration", original, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiEntity", original, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiInternalService", original, StringComparison.Ordinal);
        fixture.Move("ShineMusic.Model/Contracts/Catalog/Sample.cs", "ShineMusic.Model/Contracts/Media/Sample.cs");
        fixture.Move("ShineMusic.Api/Controllers/Admin/Sample.cs", "ShineMusic.Api/Controllers/App/Sample.cs");
        fixture.Move("ShineMusic.Service/Identity/TokenService.cs", "ShineMusic.Service/Auth/TokenService.cs");

        Assert.Equal(original, ContractGenerator.Generate(fixture.Root));
        Assert.Equal(fixture.Root, ContractGenerator.FindRoot(Path.Combine(fixture.Root, "ShineMusicApi", "ShineMusic.Api", "Controllers")));
    }

    [Fact]
    public void Parser_and_renderer_produce_identical_output_for_lf_and_crlf_sources()
    {
        const string source = """
            namespace Fixture;
            /// <summary>A stable description.</summary>
            /// <param name="Title">The title.</param>
            public sealed record ExampleDto(string Title);
            """;
        var lf = ContractGenerator.Render(ContractGenerator.Parse(source.ReplaceLineEndings("\n"), "fixture.cs"));
        var crlf = ContractGenerator.Render(ContractGenerator.Parse(source.ReplaceLineEndings("\r\n"), "fixture.cs"));

        Assert.Equal(lf, crlf);
        Assert.DoesNotContain("\r", crlf, StringComparison.Ordinal);
        Assert.Contains("/** A stable description. */", crlf, StringComparison.Ordinal);
        Assert.Contains("  /** The title. */", crlf, StringComparison.Ordinal);
    }

    private sealed class RepositoryFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"contract-test-{Guid.NewGuid():N}");

        public void Write(string relativePath, string source)
        {
            var path = Path.Combine(Root, "ShineMusicApi", relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, source);
        }

        public void Move(string relativeSource, string relativeDestination)
        {
            var source = Path.Combine(Root, "ShineMusicApi", relativeSource);
            var destination = Path.Combine(Root, "ShineMusicApi", relativeDestination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(source, destination);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
