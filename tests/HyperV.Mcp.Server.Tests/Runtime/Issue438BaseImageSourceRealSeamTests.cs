using System.Management.Automation.Language;
using System.Text.Json;
using FluentAssertions;
using HyperV.Mcp.Server.Configuration;
using HyperV.Mcp.Server.Infrastructure;
using HyperV.Mcp.Server.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace HyperV.Mcp.Server.Tests.Runtime;

[Trait("Category", "Runtime")]
public class Issue438BaseImageSourceRealSeamTests
{
    private const string SourceVmId = "43843843-8438-4384-8438-438438438438";
    private const string SourceName = "a[b]";
    private const string SourcePath = @"C:\test-disks\first.vhdx";

    [Fact]
    [Trait("Category", "RealPowerShell")]
    public async Task DiskResolution_SelectsResolvedId_AndKeepsFirstDiskSelection()
    {
        var executor = new StubHostExecutor();
        var manager = BuildManager(executor);
        var matches = await manager.FindVmsByNameAsync("local", SourceName, caseSensitive: false);
        matches.Should().ContainSingle().Which.VmId.Should().Be(SourceVmId);

        var path = await manager.GetPrimaryVhdxPathAsync("local", matches[0].VmId);

        path.Should().Be(SourcePath);
        var script = executor.Scripts.Last();
        script.Should().Contain($"Get-VM -Id '{SourceVmId}' -ComputerName localhost");
        script.Should().NotContain("-Name").And.NotContain(SourceName).And.NotContain("Notes");
        var syntax = Parser.ParseInput(script, out _, out var errors);
        errors.Should().BeEmpty();
        syntax.FindAll(node => node is CommandAst, true).Cast<CommandAst>()
            .Select(command => command.GetCommandName()).Should().BeEquivalentTo(
                "Import-Module", "Get-VM", "Get-VMHardDiskDrive", "Select-Object", "ConvertTo-Json");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a[b]")]
    [InlineData("not-a-guid")]
    public async Task InvalidDiskVmId_IsRejectedBeforePowerShell(string vmId)
    {
        var executor = new Mock<IPowerShellExecutor>(MockBehavior.Strict);
        var manager = BuildManager(executor.Object);

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => manager.GetPrimaryVhdxPathAsync("local", vmId));

        exception.ParamName.Should().Be("vmId");
        executor.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "RealPowerShell")]
    public async Task MissingDiskVm_ReportsResolvedId()
    {
        var manager = BuildManager(new StubHostExecutor(missingVm: true));

        var exception = await Assert.ThrowsAsync<VmNotFoundException>(
            () => manager.GetPrimaryVhdxPathAsync("local", SourceVmId));

        exception.VmId.Should().Be(SourceVmId);
    }

    [Fact]
    [Trait("Category", "RealPowerShell")]
    public async Task ManagedList_StillHidesUntaggedSource_WithAndWithoutNameFilter()
    {
        var executor = new StubHostExecutor();
        var options = Options();
        var resolver = new HostResolver(options);
        using var gate = new ConcurrencyGate(options);
        var dispatcher = new ToolDispatcher(BuildManager(executor), Mock.Of<ICommandExecutor>(),
            Mock.Of<IFileTransferService>(), Mock.Of<ICheckpointManager>(), resolver,
            new ErrorMapper(), gate, executor, Mock.Of<IPowerShellDirectChannel>(), options);

        foreach (var arguments in new[]
        {
            new Dictionary<string, object?>(),
            new Dictionary<string, object?> { ["nameFilter"] = "a" },
        })
        {
            using var response = JsonDocument.Parse(await dispatcher.DispatchAsync("vm_list", arguments));
            response.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
            var listed = response.RootElement.GetProperty("data").GetProperty("vms");
            listed.EnumerateArray().Select(vm => vm.GetProperty("vmId").GetString())
                .Should().Equal("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        }
        executor.Scripts.Should().OnlyContain(script => !script.Contains("Set-VM", StringComparison.Ordinal));
    }

    private static ServerOptions Options()
    {
        var options = new ServerOptions { DefaultHostId = "local" };
        options.Hosts["local"] = new HostProfile { HostId = "local", ComputerName = "localhost" };
        return options;
    }

    private static HyperVManager BuildManager(IPowerShellExecutor executor)
    {
        var options = Options();
        return new HyperVManager(executor, new HostResolver(options), options,
            NullLogger<HyperVManager>.Instance, new TestIsoInspector());
    }

    private sealed class StubHostExecutor(bool missingVm = false) : IPowerShellExecutor
    {
        public List<string> Scripts { get; } = new();

        public Task<PowerShellResult> ExecuteAsync(
            string script, int timeoutSeconds = 300, CancellationToken ct = default, bool allowDump = true)
        {
            Scripts.Add(script);
            // Stub only host cmdlets to preserve production selection, filtering and JSON.
            var prelude = $$"""
                function Import-Module { [CmdletBinding()] param($Name) }
                function Get-VM {
                    [CmdletBinding()] param($Id, $Name, $ComputerName)
                    if ($ComputerName -ne 'localhost') { throw 'Unexpected host' }
                    if ($Id) {
                        if ($Id -ne '{{SourceVmId}}') { throw 'Wrong VM selected' }
                        if (${{missingVm.ToString().ToLowerInvariant()}}) { return }
                        [pscustomobject]@{ Id = $Id; Name = 'renamed-source'; State = 'Off' }
                    } else {
                        @(
                            [pscustomobject]@{
                                Id = '{{SourceVmId}}'; Name = '{{SourceName}}'; Notes = ''; State = 'Running'
                                ProcessorCount = 2; MemoryStartup = 4GB; Uptime = [timespan]::Zero
                            }
                            [pscustomobject]@{
                                Id = 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'; Name = 'a-managed'; State = 'Off'
                                Notes = 'hyper-v-mcp:created=2026-01-01T00:00:00Z'
                                ProcessorCount = 2; MemoryStartup = 4GB; Uptime = [timespan]::Zero
                            }
                        ) | Where-Object { $_.Name -like $Name }
                    }
                }
                function Get-VMHardDiskDrive {
                    [CmdletBinding()] param($VM)
                    if ($VM.Id -ne '{{SourceVmId}}') { throw 'Wrong disk owner' }
                    [pscustomobject]@{ Path = '{{SourcePath}}' }
                    [pscustomobject]@{ Path = 'C:\test-disks\second.vhdx' }
                }
                function Set-VM { throw 'Notes writes are forbidden' }
                """;
            var executor = new PowerShellExecutor(NullLogger<PowerShellExecutor>.Instance);
            return executor.ExecuteAsync(prelude + Environment.NewLine + script, timeoutSeconds, ct, allowDump);
        }
    }
}
