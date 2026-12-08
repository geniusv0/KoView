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
    }

    public async Task<HttpResponseMessage> SendAsync(Func<Uri, HttpRequestMessage> createRequest, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var current = GetOrStartServer();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(tools.Size == QwenCaptionModel.EightB ? 45 : 25));
        try
        {
            await WaitUntilReadyAsync(current, timeout.Token).ConfigureAwait(false);
            using var request = createRequest(current.Address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await Client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode >= 500)
                Reset(current);
            return response;
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        {
            Reset(current);
            throw new InvalidOperationException($"{ModelName} 응답 시간이 초과됐습니다.", error);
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
