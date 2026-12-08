using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace KoVideo;

internal sealed class LocalCaptionServer(LocalTranslationTools tools, CaptionDiagnostics? diagnostics = null) : IDisposable
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
    private readonly object gate = new();
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private ServerProcess? server;
    private bool disposed;
    private int deviceProbeStarted;
    public string ModelName => tools.ModelName;

    private sealed class ServerProcess(Process process, Uri address, long startedAt)
    {
        public Process Process { get; } = process;
        public Uri Address { get; } = address;
        public long StartedAt { get; } = startedAt;
        public volatile bool Ready;
        public int ConsecutiveFailures;
    }

    public async Task<HttpResponseMessage> SendAsync(Func<Uri, HttpRequestMessage> createRequest, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (tools.UseGpu && diagnostics is not null && Interlocked.Exchange(ref deviceProbeStarted, 1) == 0)
            await LogVulkanDevicesAsync(cancellation).ConfigureAwait(false);
        var current = GetOrStartServer();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        bool largeModel = tools.Size == QwenCaptionModel.EightB;
        var requestTimeout = TimeSpan.FromSeconds(largeModel ? 45 : 25);
        timeout.CancelAfter(TimeSpan.FromSeconds(largeModel ? 120 : 90));
        bool startedRequest = false;
        try
        {
            if (!current.Ready && diagnostics is not null)
            {
                diagnostics.QwenLoadState = CaptionModelLoadState.Loading;
                diagnostics.ShowProgress($"{ModelName} 모델 로딩 중", cancellation);
            }
            await WaitUntilReadyAsync(current, timeout.Token).ConfigureAwait(false);
            if (diagnostics is not null)
                diagnostics.QwenLoadState = CaptionModelLoadState.Ready;
            diagnostics?.ShowProgress($"{ModelName} 로딩 100% · 자막 번역 중", cancellation);
            timeout.CancelAfter(requestTimeout);
            startedRequest = true;
            using var request = createRequest(current.Address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await Client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                diagnostics?.Write($"Qwen 요청 실패 · HTTP {(int)response.StatusCode}");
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
            diagnostics?.Write($"Qwen {phase} 시간 초과");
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

    private async Task LogVulkanDevicesAsync(CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Process? probe = null;
        try
        {
            var settings = new ProcessStartInfo(tools.Server)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(tools.Server)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            settings.ArgumentList.Add("--list-devices");
            settings.ArgumentList.Add("--device");
            settings.ArgumentList.Add("Vulkan0");
            probe = Process.Start(settings) ?? throw new InvalidOperationException();
            var outputs = await Task.WhenAll(probe.StandardOutput.ReadToEndAsync(timeout.Token),
                probe.StandardError.ReadToEndAsync(timeout.Token)).ConfigureAwait(false);
            await probe.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            diagnostics?.Write($"Vulkan 장치 조회 · exit={probe.ExitCode}");
            foreach (string line in outputs.SelectMany(output => output.Split('\n')))
            {
                if (CaptionDiagnostics.SelectQwenDiagnostic(line) is { } detail)
                    diagnostics?.Write($"Vulkan 장치 · {detail}");
            }
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is Win32Exception or IOException or InvalidOperationException or OperationCanceledException)
        {
            diagnostics?.Failure("Vulkan 장치 조회", error);
        }
        finally
        {
            if (probe is not null)
                Stop(probe);
        }
        cancellation.ThrowIfCancellationRequested();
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
                diagnostics?.Write($"Qwen 서버 종료 감지 · exit={current.Process.ExitCode} · 재시작");
                server = null;
                current.Process.Dispose();
            }
            try { return server = StartServer(); }
            catch (Exception error) when (error is Win32Exception or SocketException)
            {
                diagnostics?.Failure("Qwen 서버 시작", error);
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
            RedirectStandardError = diagnostics is not null,
            RedirectStandardOutput = diagnostics is not null,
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
        diagnostics?.Write($"Qwen 시작 · {ModelName} · 장치={(tools.UseGpu ? "Vulkan0" : "CPU")} · GPU 레이어={(tools.UseGpu ? "all" : "0")}");
        long startedAt = Stopwatch.GetTimestamp();
        var process = Process.Start(settings) ?? throw new InvalidOperationException($"{ModelName} 로컬 번역 서버를 시작할 수 없습니다.");
        if (diagnostics is not null)
        {
            void CaptureDiagnostic(object sender, DataReceivedEventArgs args)
            {
                if (args.Data is not { } line)
                    return;
                if (line.TrimEnd().EndsWith("server_run_i: model loaded", StringComparison.Ordinal))
                    diagnostics.Write(FormattableString.Invariant(
                        $"Qwen 모델 로딩 완료 · {ModelName} · {Stopwatch.GetElapsedTime(startedAt).TotalSeconds:F2}초 소요"));
                else if (CaptionDiagnostics.SelectQwenDiagnostic(line) is { } detail)
                    diagnostics.Write($"Qwen · {detail}");
            }
            process.ErrorDataReceived += CaptureDiagnostic;
            process.OutputDataReceived += CaptureDiagnostic;
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
        }
        return new(process, address, startedAt);
    }

    private async Task WaitUntilReadyAsync(ServerProcess current, CancellationToken cancellation)
    {
        while (!current.Ready)
        {
            cancellation.ThrowIfCancellationRequested();
            if (current.Process.HasExited)
            {
                diagnostics?.Write($"Qwen 모델 로딩 중 종료 · exit={current.Process.ExitCode}");
                throw new InvalidOperationException($"{ModelName} 모델을 시작할 수 없습니다 (종료 코드 {current.Process.ExitCode})."
                    + (tools.UseGpu ? " Vulkan 드라이버와 GPU 메모리를 확인하거나 설정에서 CPU를 선택하세요." : ""));
            }
            try
            {
                using var response = await Client.GetAsync(new Uri(current.Address, "health"), cancellation).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    current.Ready = true;
                    diagnostics?.Write(FormattableString.Invariant(
                        $"Qwen 서버 준비 완료 · {ModelName} · 시작부터 {Stopwatch.GetElapsedTime(current.StartedAt).TotalSeconds:F2}초 소요"));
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
            if (diagnostics is not null)
                diagnostics.QwenLoadState = CaptionModelLoadState.Waiting;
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
