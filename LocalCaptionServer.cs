using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace KoVideo;

internal sealed class LocalCaptionServer : IDisposable
{
    private readonly Process process;
    private readonly bool useGpu;
    public static HttpClient Client { get; } = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
    public Uri Address { get; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private volatile bool ready;

    public LocalCaptionServer(LocalTranslationTools tools)
    {
        useGpu = tools.UseGpu;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Address = new Uri($"http://127.0.0.1:{port}/");
        var settings = new ProcessStartInfo(tools.Server)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(tools.Server)!
        };
        foreach (string key in settings.Environment.Keys.Where(key => key.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase)
            || key is "OPENAI_API_KEY" or "ANTHROPIC_API_KEY").ToArray())
            settings.Environment.Remove(key);
        foreach (string argument in new[] { "--model", tools.Model, "--alias", "Qwen3-4B", "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture), "--api-key", Token, "--offline",
            "--no-webui", "--no-slots", "--ctx-size", "4096", "--parallel", "1",
            "--device", tools.UseGpu ? "Vulkan0" : "none", "--n-gpu-layers", tools.UseGpu ? "all" : "0" })
            settings.ArgumentList.Add(argument);
        process = Process.Start(settings) ?? throw new InvalidOperationException("로컬 번역 서버를 시작할 수 없습니다.");
    }

    public async Task WaitUntilReadyAsync(CancellationToken cancellation)
    {
        while (!ready)
        {
            cancellation.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new InvalidOperationException($"Qwen3-4B 모델을 시작할 수 없습니다 (종료 코드 {process.ExitCode})."
                    + (useGpu ? " Vulkan 드라이버와 GPU 메모리를 확인하거나 설정에서 CPU를 선택하세요." : ""));
            try
            {
                using var response = await Client.GetAsync(new Uri(Address, "health"), cancellation).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    ready = true;
                    return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(300, cancellation).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        using (process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }
}
