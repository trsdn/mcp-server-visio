namespace VisioMcp.Service.Rpc;

/// <summary>
/// Server-side RPC target that delegates incoming JSON-RPC calls to <see cref="VisioMcpService.ProcessAsync"/>.
/// One instance is attached per pipe connection via <c>JsonRpc.Attach(stream, target)</c>.
/// </summary>
internal sealed class DaemonRpcTarget : IVisioDaemonRpc
{
    private readonly VisioMcpService _service;

    public DaemonRpcTarget(VisioMcpService service)
    {
        _service = service;
    }

    [StreamJsonRpc.JsonRpcMethod("fastCli.v1")]
    public Task<string[]> FastCliAsync(string[] args, string input, CancellationToken token = default)
    {
        _service.RecordActivity();
        return _service.FastCli?.Invoke(args, input, _service.ProcessAsync, token) ?? Task.FromResult(Array.Empty<string>());
    }

    /// <inheritdoc />
    public async Task<ServiceResponse> ProcessCommandAsync(ServiceRequest request)
    {
        _service.RecordActivity();
        return await _service.ProcessAsync(request);
    }
}
