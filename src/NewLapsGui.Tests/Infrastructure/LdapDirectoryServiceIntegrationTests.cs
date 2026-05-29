using NewLapsGui.Core;
using NewLapsGui.Infrastructure.Directory;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

/// <summary>
/// Optional integration tests for <see cref="LdapDirectoryService"/> (detailed-design §5.5).
/// They require a live, domain-joined host and are tagged <c>Integration</c> so the autonomous
/// gate (<c>--filter Category!=Integration</c>) skips them. Set <c>NEWLAPS_TEST_HOST</c> to a
/// known computer's short name to exercise a real find.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LdapDirectoryServiceIntegrationTests
{
    private static string? TestHost => Environment.GetEnvironmentVariable("NEWLAPS_TEST_HOST");

    [Fact]
    public void DetectCurrentDomain_OnDomainJoinedHost_ReturnsNamingContext()
    {
        var service = new LdapDirectoryService();

        Result<DomainInfo> result = service.DetectCurrentDomain();

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.False(string.IsNullOrEmpty(result.Value!.DefaultNamingContext));
        Assert.False(string.IsNullOrEmpty(result.Value.DnsName));
    }

    [Fact]
    public async Task FindComputerAsync_ForKnownComputer_ReturnsAttributes()
    {
        string? host = TestHost;
        Assert.False(string.IsNullOrEmpty(host), "Set NEWLAPS_TEST_HOST to run this integration test.");

        var service = new LdapDirectoryService();

        Result<ComputerLapsAttributes> result = await service.FindComputerAsync(host!);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.False(string.IsNullOrEmpty(result.Value!.DistinguishedName));
    }
}
