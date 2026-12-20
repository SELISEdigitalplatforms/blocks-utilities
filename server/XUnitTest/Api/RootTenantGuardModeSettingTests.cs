using Api.Security;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace XUnitTest.Api;

public class RootTenantGuardModeSettingTests
{
    private readonly Dictionary<string, string?> _environment = new();

    private string? Apply(Dictionary<string, string?> values) =>
        RootTenantGuardModeSetting.Apply(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(),
            name => _environment.GetValueOrDefault(name),
            (name, value) => _environment[name] = value);

    [Fact]
    public void Configured_mode_is_copied_to_the_environment_variable()
    {
        Apply(new() { ["RootTenantGuardMode"] = "Enforce" }).Should().Be("Enforce");

        _environment["RootTenantGuardMode"].Should().Be("Enforce");
    }

    [Fact]
    public void An_environment_variable_that_is_already_set_wins()
    {
        _environment["RootTenantGuardMode"] = "Audit";

        Apply(new() { ["RootTenantGuardMode"] = "Enforce" }).Should().BeNull();

        _environment["RootTenantGuardMode"].Should().Be("Audit");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Nothing_is_copied_when_configuration_has_no_mode(string? configured)
    {
        Apply(new() { ["RootTenantGuardMode"] = configured }).Should().BeNull();

        _environment.Should().NotContainKey("RootTenantGuardMode");
    }

    [Fact]
    public void The_value_is_trimmed()
    {
        Apply(new() { ["RootTenantGuardMode"] = " Enforce " }).Should().Be("Enforce");

        _environment["RootTenantGuardMode"].Should().Be("Enforce");
    }

    [Fact]
    public void The_key_is_the_name_Genesis_reads()
    {
        RootTenantGuardModeSetting.Key.Should().Be("RootTenantGuardMode");
    }
}
