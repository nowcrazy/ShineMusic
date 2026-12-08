using ShineMusic.Service.SourceProviders.Abstractions;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class RealProviderCompatibilityTests
{
    [Fact]
    public void Registry_keeps_unknown_and_unavailable_capabilities_undispatchable()
    {
        var metadataOnly = new FakeV2Provider("metadata-only", capabilities: FrameworkFixtures.Capabilities(
            (ProviderCapability.Metadata, ProviderStatus.Available),
            (ProviderCapability.Resolve, ProviderStatus.Unknown)));
        var partial = new FakeV2Provider("partial", capabilities: FrameworkFixtures.Capabilities(
            (ProviderCapability.Resolve, ProviderStatus.Degraded),
            (ProviderCapability.Download320, ProviderStatus.Degraded),
            (ProviderCapability.DownloadLossless, ProviderStatus.Unavailable)));
        var (registry, _, _) = FrameworkFixtures.Build(FrameworkFixtures.Options(), metadataOnly, partial);

        Assert.True(registry.IsConfigured("metadata-only", ProviderCapability.Metadata));
        Assert.False(registry.IsConfigured("metadata-only", ProviderCapability.Resolve));
        Assert.True(registry.IsConfigured("partial", ProviderCapability.Download320));
        Assert.False(registry.IsConfigured("partial", ProviderCapability.DownloadLossless));
        Assert.Equal("partial", Assert.Single(registry.Resolve<IMusicDownloadProvider>(ProviderCapability.Resolve)).ProviderName);
        Assert.Equal(ProviderStatus.Unknown, registry.List().Single(provider => provider.ProviderName == "metadata-only")
            .Capabilities.Single(capability => capability.Capability == ProviderCapability.Resolve).Status);
    }
}
