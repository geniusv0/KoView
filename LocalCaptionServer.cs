using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace KoVideo;

internal sealed class LocalCaptionServer(LocalTranslationTools tools) : IDisposable
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
    private readonly object gate = new();
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private ServerProcess? server;
    private bool disposed;
    public string ModelName => tools.ModelName;

    private sealed class ServerProcess(Process process, Uri address)
    {
        public Process Process { get; } = process;
        public Uri Address { get; } = address;
        public volatile bool Ready;
        public int ConsecutiveFailures;
    }

    public async Task<HttpResponseMessage> SendAsync(Func<Uri, HttpRequestMessage> createRequest, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var current = GetOrStartServer();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        bool largeModel = tools.Size == QwenCaptionModel.EightB;
        var requestTimeout = TimeSpan.FromSeconds(largeModel ? 45 : 25);
        timeout.CancelAfter(TimeSpan.FromSeconds(largeModel ? 120 : 90));
        bool startedRequest = false;
        try
        {
            await WaitUntilReadyAsync(current, timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(requestTimeout);
            startedRequest = true;
            using var request = createRequest(current.Address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await Client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode >= 500)
                CountFailedRequest(current);
            else
                Interlocked.Exchange(ref current.ConsecutiveFailures, 0);
            return response;
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        {
            if (startedRequest)
                CountFailedRequest(current);
            else
                Reset(current);
            string phase = startedRequest ? "번역 응답" : "모델 로딩";
            throw new InvalidOperationException($"{ModelName} {phase} 시간이 초과됐습니다.", error);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException)
        {
            Reset(current);
            cancellation.ThrowIfCancellationRequested();
            if (error is InvalidOperationException)
                throw;
            throw new InvalidOperationException($"{ModelName} 로컬 번역 서버 연결이 끊겼습니다.", error);
        }
    }

    private void CountFailedRequest(ServerProcess current)
    {
        // One overloaded or slow request can recover without paying the model load cost again.
        if (Interlocked.Increment(ref current.ConsecutiveFailures) >= 2)
            Reset(current);
    }

    private ServerProcess GetOrStartServer()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (server is { } current)
            {
                if (!current.Process.HasExited)
                    return current;
                server = null;
                current.Process.Dispose();
            }
            try { return server = StartServer(); }
            catch (Exception error) when (error is Win32Exception or SocketException)
            {
                throw new InvalidOperationException($"{ModelName} 로컬 번역 서버를 시작할 수 없습니다.", error);
            }
        }
    }

    private ServerProcess StartServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var address = new Uri($"http://127.0.0.1:{port}/");
        var settings = new ProcessStartInfo(tools.Server)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(tools.Server)!
        };
        foreach (string key in settings.Environment.Keys.Where(key => key.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase)
            || key is "OPENAI_API_KEY" or "ANTHROPIC_API_KEY").ToArray())
            settings.Environment.Remove(key);
        foreach (string argument in new[] { "--model", tools.Model, "--alias", ModelName, "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture), "--api-key", token, "--offline",
            "--no-webui", "--no-slots", "--ctx-size", "4096", "--parallel", "1",
            "--device", tools.UseGpu ? "Vulkan0" : "none", "--n-gpu-layers", tools.UseGpu ? "all" : "0" })
            settings.ArgumentList.Add(argument);
        var process = Process.Start(settings) ?? throw new InvalidOperationException($"{ModelName} 로컬 번역 서버를 시작할 수 없습니다.");
        return new(process, address);
    }

    private async Task WaitUntilReadyAsync(ServerProcess current, CancellationToken cancellation)
    {
        while (!current.Ready)
        {
            cancellation.ThrowIfCancellationRequested();
            if (current.Process.HasExited)
                throw new InvalidOperationException($"{ModelName} 모델을 시작할 수 없습니다 (종료 코드 {current.Process.ExitCode})."
                    + (tools.UseGpu ? " Vulkan 드라이버와 GPU 메모리를 확인하거나 설정에서 CPU를 선택하세요." : ""));
            try
            {
                using var response = await Client.GetAsync(new Uri(current.Address, "health"), cancellation).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    current.Ready = true;
                    return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(300, cancellation).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            if (server is { } current)
                Reset(current);
        }
    }

    private void Reset(ServerProcess current)
    {
        lock (gate)
        {
            if (!ReferenceEquals(server, current))
                return;
            server = null;
            Stop(current.Process);
        }
    }

    private static void Stop(Process process)
    {
        using (process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }
    }
}
