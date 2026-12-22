using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Probe.Core.Collector;
using Probe.Core.Json;

namespace Probe.Collector;

public sealed class ProbeCollectorClient
{
    private readonly string _controlPipeName;

    public ProbeCollectorClient(string? pipePrefix = null)
    {
        _controlPipeName = ProbePipeNaming.GetControlPipeName(pipePrefix);
    }

    public string ControlPipeName => _controlPipeName;

    public async Task<bool> IsServerRunningAsync(int timeoutMs = 400, CancellationToken ct = default)
    {
        try
        {
            var resp = await SendAsync(new CollectorControlRequest { Command = "status" }, timeoutMs, ct).ConfigureAwait(false);
            return resp.Ok;
        }
        catch
        {
            return false;
        }
    }

    public async Task<CollectorControlResponse> SendAsync(
        CollectorControlRequest request,
        int connectTimeoutMs = 3000,
        CancellationToken ct = default)
    {
        using var pipe = new NamedPipeClientStream(
            serverName: ".",
            pipeName: _controlPipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        await pipe.ConnectAsync(connectTimeoutMs, ct).ConfigureAwait(false);

        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 8192, leaveOpen: true);

        var reqJson = JsonSerializer.Serialize(request, ProbeJson.Compact);
        await writer.WriteLineAsync(reqJson.AsMemory(), ct).ConfigureAwait(false);
        await writer.FlushAsync(ct).ConfigureAwait(false);

        var respLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(respLine))
        {
            throw new IOException("Collector closed control pipe without sending a response.");
        }

        return JsonSerializer.Deserialize<CollectorControlResponse>(respLine, ProbeJson.Compact)
            ?? throw new IOException("Failed to deserialize collector control response.");
    }
}
