using System.IO.Pipes;

namespace ModelHop;

/// <summary>One tray instance per portable root; later launches forward their command over a named pipe.</summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();

    public SingleInstance(string key)
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName(key), out var created);
        IsFirst = created;
        _pipeName = PipeName(key);
    }

    public bool IsFirst { get; }

    public event Action<string>? CommandReceived;

    public static string MutexName(string key) => $"Local\\ModelHop-{key}";
    private static string PipeName(string key) => $"ModelHop-{key}";

    public static bool IsRunning(string key)
    {
        if (!Mutex.TryOpenExisting(MutexName(key), out var m)) return false;
        m.Dispose();
        return true;
    }

    public void StartServer() => _ = Task.Run(ServerLoop);

    private async Task ServerLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_cts.Token);
                using var reader = new StreamReader(server);
                var line = await reader.ReadLineAsync(_cts.Token);
                if (!string.IsNullOrWhiteSpace(line)) CommandReceived?.Invoke(line.Trim());
            }
            catch (OperationCanceledException) { break; }
            catch (IOException) { await Task.Delay(200); }
        }
    }

    public static bool Send(string key, string command, int timeoutMs = 3000)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName(key), PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(timeoutMs);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine(command);
            return true;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        _cts.Cancel();
        if (IsFirst)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* not owned on this thread */ }
        }
        _mutex.Dispose();
    }
}
