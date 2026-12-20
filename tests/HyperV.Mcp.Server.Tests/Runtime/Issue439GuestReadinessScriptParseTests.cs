using System.Management.Automation.Language;
using FluentAssertions;
using HyperV.Mcp.Server.Infrastructure;
using Xunit;

namespace HyperV.Mcp.Server.Tests.Runtime;

[Trait("Category", "Runtime")]
public class Issue439GuestReadinessScriptParseTests
{
    [Fact]
    public void BuildPollScript_ParsesWithoutErrors()
    {
        var script = GuestReadinessPoller.BuildPollScript("readiness-vm", 150);

        Parser.ParseInput(script, out _, out var errors);

        errors.Should().BeEmpty();
    }
}
