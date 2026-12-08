using System.Reflection;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class TestProjectPathsTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "shinemusic-project-paths-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Factory_content_root_metadata_points_to_the_checked_in_api_project()
    {
        var apiAssembly = typeof(Program).Assembly;
        var metadata = Assert.Single(typeof(TestProjectPathsTests).Assembly
            .GetCustomAttributes<WebApplicationFactoryContentRootAttribute>(), attribute =>
                attribute.Key == apiAssembly.GetName().Name || attribute.Key == apiAssembly.FullName);

        Assert.Equal("ShineMusic.Api.csproj", metadata.ContentRootTest);
        Assert.Equal(0, metadata.Priority);
        Assert.True(Path.IsPathFullyQualified(metadata.ContentRootPath));
        Assert.Equal(TestProjectPaths.ApiDirectory(), metadata.ContentRootPath);
        Assert.True(File.Exists(Path.Combine(metadata.ContentRootPath, metadata.ContentRootTest)));
        Assert.True(File.Exists(Path.Combine(metadata.ContentRootPath, "appsettings.json")));
    }

    [Theory]
    [InlineData("ShineMusicApi/ShineMusic.Tests/bin/Release/net10.0")]
    [InlineData(".artifacts/ci/build/bin/ShineMusic.Tests/release")]
    public void Api_configuration_is_found_from_standard_and_ci_output_layouts(string outputPath)
    {
        var project = CreateApiProject();
        var output = CreateDirectory(Path.Combine("checkout", outputPath));

        Assert.Equal(project, TestProjectPaths.FindApiDirectory(output));
    }

    [Theory]
    [InlineData("ShineMusicApi")]
    [InlineData("ShineMusicApi/ShineMusic.Api")]
    [InlineData("ShineMusicApi/ShineMusic.Tests/Integration")]
    public void Working_or_source_directory_is_used_when_output_is_outside_the_checkout(string fallbackPath)
    {
        var project = CreateApiProject();
        var output = CreateDirectory("external-output/bin");
        var fallback = CreateDirectory(Path.Combine("checkout", fallbackPath));
        File.WriteAllText(Path.Combine(output, "appsettings.json"), "{}");

        Assert.Equal(project, TestProjectPaths.FindApiDirectory(output, fallback));
    }

    [Fact]
    public void Copied_output_configuration_is_not_treated_as_the_source_project()
    {
        var output = CreateDirectory("output/ShineMusic.Api");
        File.WriteAllText(Path.Combine(output, "appsettings.json"), "{}");

        Assert.Throws<DirectoryNotFoundException>(() => TestProjectPaths.FindApiDirectory(output));
    }

    private string CreateApiProject()
    {
        var project = CreateDirectory("checkout/ShineMusicApi/ShineMusic.Api");
        File.WriteAllText(Path.Combine(project, "ShineMusic.Api.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(project, "appsettings.json"), "{}");
        return project;
    }

    private string CreateDirectory(string relativePath)
    {
        var directory = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(directory);
        return directory;
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
