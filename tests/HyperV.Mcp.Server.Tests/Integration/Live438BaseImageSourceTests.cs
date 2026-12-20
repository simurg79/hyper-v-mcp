using System.Text.Json;
using FluentAssertions;
using HyperV.Mcp.Server.Configuration;
using HyperV.Mcp.Server.Infrastructure;
using HyperV.Mcp.Server.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace HyperV.Mcp.Server.Tests.Integration;

[Trait("Category", "LiveE2E")]
[Collection("LiveE2E")]
public class Live438BaseImageSourceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task UntaggedSource_ExportsSuccessfully_WithoutJoiningManagedList()
    {
        // Sysprep is irreversible: require a dedicated opt-in and an explicitly supplied disposable source.
        if (!TryGetSource("HYPERV_MCP_BASE_IMAGE_SOURCE_VM", out var sourceName))
            return;
        var username = Environment.GetEnvironmentVariable("HYPERV_MCP_VM_USERNAME");
        var password = Environment.GetEnvironmentVariable("HYPERV_MCP_VM_PASSWORD");
        username.Should().NotBeNullOrWhiteSpace();
        password.Should().NotBeNullOrWhiteSpace();
        using var fixture = new Fixture();
        var matches = await fixture.Manager.FindVmsByNameAsync("local", sourceName, caseSensitive: false);
        var source = matches.Should().ContainSingle().Subject;
        source.State.Should().Be("Running");
        (await fixture.Manager.ListVmsAsync("local")).Should().NotContain(vm => vm.VmId == source.VmId);
        var notesBefore = await fixture.Snapshot(source.VmId, notesOnly: true);

        using var response = JsonDocument.Parse(await fixture.Dispatcher.DispatchAsync("vm_create_base_image",
            new Dictionary<string, object?>
            {
                ["vmName"] = sourceName.ToLowerInvariant(),
                ["imageName"] = "issue438-export",
                ["username"] = username,
                ["password"] = password,
            }));

        response.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(response.RootElement.ToString());
        var data = response.RootElement.GetProperty("data");
        data.GetProperty("sourceVmId").GetString().Should().Be(source.VmId);
        var image = data.GetProperty("image");
        image.GetProperty("generalized").GetBoolean().Should().BeTrue();
        new FileInfo(image.GetProperty("path").GetString()!).Length.Should().BeGreaterThan(0);
        (await fixture.Manager.ListVmsAsync("local")).Should().NotContain(vm => vm.VmId == source.VmId);
        (await fixture.Snapshot(source.VmId, notesOnly: true)).Should().Be(notesBefore);
        output.WriteLine("AC-30: export completed; source Notes unchanged and source still absent from vm_list.");
    }

    [Fact]
    public async Task MissingAndCaseVariantSources_FailWithoutChangingVms()
    {
        if (!TryGetSource("HYPERV_MCP_BASE_IMAGE_AMBIGUOUS_VM", out var sourceName))
            return;
        using var fixture = new Fixture();
        var matches = await fixture.Manager.FindVmsByNameAsync("local", sourceName, caseSensitive: false);
        matches.Should().HaveCount(2);
        matches[0].Name.Should().NotBe(matches[1].Name);
        matches[0].Name.Should().BeEquivalentTo(matches[1].Name);
        var before = new Dictionary<string, string>();
        foreach (var vm in matches)
            before[vm.VmId] = await fixture.Snapshot(vm.VmId);

        foreach (var name in matches.Select(vm => vm.Name).Append("missing-issue438-" + Guid.NewGuid().ToString("N")))
        {
            using var response = JsonDocument.Parse(await fixture.Dispatcher.DispatchAsync("vm_create_base_image",
                new Dictionary<string, object?> { ["vmName"] = name, ["imageName"] = "must-not-export" }));
            response.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
            if (name.StartsWith("missing-issue438-", StringComparison.Ordinal))
            {
                response.RootElement.GetProperty("errorCode").GetString().Should().Be(ErrorCodes.VmNotFound);
            }
            else
            {
                response.RootElement.GetProperty("errorCode").GetString().Should().Be(ErrorCodes.InvalidParameter);
                response.RootElement.GetProperty("error").GetString().Should()
                    .Contain("ambiguous").And.Contain("2").And.ContainEquivalentOf("rename or remove");
            }
        }

        foreach (var vm in matches)
            (await fixture.Snapshot(vm.VmId)).Should().Be(before[vm.VmId]);
        Directory.GetFiles(fixture.ImageDirectory).Should().BeEmpty();
        output.WriteLine("AC-31: missing and ambiguous names refused; VM state, Notes, checkpoints and disk paths unchanged.");
    }

    private bool TryGetSource(string variable, out string sourceName)
    {
        sourceName = Environment.GetEnvironmentVariable(variable) ?? string.Empty;
        if (Environment.GetEnvironmentVariable("HYPERV_MCP_RUN_BASE_IMAGE_TESTS") == "1")
        {
            sourceName.Should().NotBeNullOrWhiteSpace($"set {variable} for this live test");
            return true;
        }
        output.WriteLine("SKIP: requires HYPERV_MCP_RUN_BASE_IMAGE_TESTS=1 and " + variable + ". Not executed.");
        return false;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly PowerShellExecutor _executor = new(NullLogger<PowerShellExecutor>.Instance);
        private readonly PowerShellHost _host = new(NullLogger<PowerShellHost>.Instance);
        private readonly SessionStore _sessions;
        private readonly ConcurrencyGate _gate;
        public string ImageDirectory { get; } = Directory.CreateTempSubdirectory("issue438-live-").FullName;
        public HyperVManager Manager { get; }
        public ToolDispatcher Dispatcher { get; }

        public Fixture()
        {
            var options = new ServerOptions { DefaultHostId = "local", ImageDirectory = ImageDirectory };
            options.Hosts["local"] = new HostProfile { HostId = "local", ComputerName = "localhost" };
            var resolver = new HostResolver(options);
            _gate = new ConcurrencyGate(options);
            _sessions = new SessionStore(_host, NullLogger<SessionStore>.Instance);
            var channel = new PowerShellDirectChannel(_host, _sessions, NullLogger<PowerShellDirectChannel>.Instance);
            Manager = new HyperVManager(_executor, resolver, options, NullLogger<HyperVManager>.Instance,
                new IsoInspector(_executor, NullLogger<IsoInspector>.Instance), psHost: _host);
            Dispatcher = new ToolDispatcher(Manager,
                new CommandExecutor(channel, resolver, NullLogger<CommandExecutor>.Instance),
                new FileTransferService(channel, resolver, NullLogger<FileTransferService>.Instance),
                new CheckpointManager(_executor, resolver, _sessions, NullLogger<CheckpointManager>.Instance),
                resolver, new ErrorMapper(), _gate, _executor, channel, options);
        }

        public async Task<string> Snapshot(string vmId, bool notesOnly = false)
        {
            var safeVmId = InputValidation.ValidateVmId(vmId);
            var projection = notesOnly
                ? "[pscustomobject]@{ Notes = $vm.Notes }"
                : """
                    [pscustomobject]@{
                        Id = [string]$vm.Id; Name = $vm.Name; State = [string]$vm.State; Notes = $vm.Notes
                        Checkpoints = @(Get-VMCheckpoint -VM $vm | Sort-Object Id | Select-Object -ExpandProperty Id)
                        Disks = @(Get-VMHardDiskDrive -VM $vm | Select-Object -ExpandProperty Path)
                    }
                    """;
            var result = await _executor.ExecuteAsync($"""
                $ErrorActionPreference = 'Stop'
                Import-Module Hyper-V -ErrorAction Stop
                $vm = Get-VM -Id '{safeVmId}' -ComputerName localhost
                {projection} | ConvertTo-Json -Compress -Depth 5
                """);
            result.Success.Should().BeTrue(result.Stderr);
            return result.Stdout.Trim();
        }

        public void Dispose()
        {
            _sessions.Dispose();
            _host.Dispose();
            _gate.Dispose();
            Directory.Delete(ImageDirectory, recursive: true);
        }
    }
}
