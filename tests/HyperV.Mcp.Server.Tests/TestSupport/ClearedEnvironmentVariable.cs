namespace HyperV.Mcp.Server.Tests.TestSupport;

public sealed class ClearedEnvironmentVariable : IDisposable
{
    private readonly string _name;
    private readonly string? _previousValue;

    public ClearedEnvironmentVariable(string name)
    {
        _name = name;
        _previousValue = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_name, _previousValue);
    }
}
