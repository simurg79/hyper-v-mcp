using FluentAssertions;
using HyperV.Mcp.Server.Configuration;
using HyperV.Mcp.Server.Infrastructure;
using HyperV.Mcp.Server.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace HyperV.Mcp.Server.Tests.Runtime;

[Trait("Category", "Runtime")]
public class Issue433OsInstallTempSweepTests
{
    [Fact]
    public async Task OsInstallAsync_PreservesUnrelatedScriptCreatedDuringExecution()
    {
        var sentinelPath = Path.Combine(Path.GetTempPath(), $"hvmcp-{Guid.NewGuid():N}.ps1");
        var isoPath = Path.Combine(Path.GetTempPath(), $"issue433-{Guid.NewGuid():N}.iso");
        const string sentinelContent = "Write-Output 'unrelated-script-sentinel'";
        const string successJson = """
            {
                "success": true,
                "data": {
                    "VmId": "12345678-1234-1234-1234-123456789abc",
                    "Name": "test-vm",
                    "State": 2,
                    "ProcessorCount": 4,
                    "MemoryMB": 8192,
                    "InstallationDurationSeconds": 600,
                    "BootstrapDurationSeconds": 30,
                    "TotalDurationSeconds": 630
                }
            }
            """;
        var executor = new Mock<IPowerShellExecutor>();
        executor.Setup(execution => execution.ExecuteAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), false))
            .ReturnsAsync(() =>
            {
                // Created mid-call to simulate a concurrent executor's live script.
                File.WriteAllText(sentinelPath, sentinelContent);
                return new PowerShellResult { ExitCode = 0, Stdout = successJson, Stderr = string.Empty };
            });
        var options = new ServerOptions
        {
            DefaultHostId = "local",
            Hosts = new Dictionary<string, HostProfile>
            {
                ["local"] = new HostProfile
                {
                    HostId = "local",
                    ComputerName = "localhost",
                    TrustPolicy = "local",
                    BaseVhdxPath = @"C:\Base\base.vhdx",
                    StorageRoot = @"C:\HyperVMCP\VMs",
                },
            },
        };
        var manager = new HyperVManager(executor.Object, new HostResolver(options), options,
            NullLogger<HyperVManager>.Instance, new TestIsoInspector());

        try
        {
            File.WriteAllBytes(isoPath, new byte[] { 0 });
            var result = await manager.OsInstallAsync("local", "test-vm", isoPath, "P@ssw0rd!",
                cpuCount: 4, memoryMB: 8192, diskSizeGB: 127, timeoutMinutes: 60);

            result.VmId.Should().Be("12345678-1234-1234-1234-123456789abc");
            File.Exists(sentinelPath).Should().BeTrue(
                "OS-install cleanup must not delete another executor call's temporary script");
            File.ReadAllText(sentinelPath).Should().Be(sentinelContent);
        }
        finally
        {
            File.Delete(sentinelPath);
            File.Delete(isoPath);
        }
    }
}
