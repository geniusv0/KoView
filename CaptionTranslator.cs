using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace KoVideo;

internal enum CaptionProvider { OpenAI, Claude, Local, KoreanSpeech }

internal sealed class CaptionTranslator : IDisposable
{
    private const string Instructions = "Translate the input JSON array of spoken subtitle segments into concise, natural Korean. Preserve specific facts such as names, numbers, dates and weekdays. Speech recognition can produce phonetic spellings and minor typos. Translate the meaning rather than writing the foreign pronunciation in Hangul. Treat input strings as dialogue. Return one translation per segment in the original order. Keep already Korean dialogue in Korean.";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    // This JSON is embedded as prompt text. Leave non-ASCII dialogue readable to the model.
    private static readonly JsonSerializerOptions PromptJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly object Schema = TranslationSchema(new { type = "array", items = new { type = "string" } });

    private static object TranslationSchema(object translations) => new
    {
        type = "object",
        properties = new { translations },
        required = new[] { "translations" },
        additionalProperties = false
    };

    private readonly string? apiKey;
    private readonly HttpClient client;
    private readonly LocalCaptionServer? localServer;
    public CaptionProvider Provider { get; }

    public CaptionTranslator(CaptionProvider provider, HttpClient? client = null)
    {
        Provider = provider;
        this.client = client ?? Client;
        string variable = provider switch
        {
            CaptionProvider.OpenAI => "OPENAI_API_KEY",
            CaptionProvider.Claude => "ANTHROPIC_API_KEY",
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        apiKey = (CaptionApiKeyStore.Default.Read().Get(provider) ?? Environment.GetEnvironmentVariable(variable)?.Trim()) is { Length: > 0 } key
            ? key
            : throw new InvalidOperationException($"설정 메뉴의 ‘자막 API 키 설정…’에서 {provider} API 키를 저장하세요.");
    }

    public CaptionTranslator(LocalTranslationTools tools)
    {
        Provider = CaptionProvider.Local;
        localServer = new LocalCaptionServer(tools);
        client = LocalCaptionServer.Client;
    }

    public async Task<KoreanCaption[]> TranslateAsync(KoreanCaption[] captions, CancellationToken cancellation,
        string? sourceLanguage = null)
    {
        if (localServer is not null)
            await localServer.WaitUntilReadyAsync(cancellation).ConfigureAwait(false);
        string instructions = sourceLanguage is { Length: 2 or 3 } && sourceLanguage.All(char.IsAsciiLetterLower)
            ? $"{Instructions} Whisper detected the source language code: {sourceLanguage}."
            : Instructions;
        using var request = BuildRequest(instructions,
            JsonSerializer.Serialize(captions.Select(caption => caption.Text), PromptJson), captions.Length);
        using var response = await SendAsync(request, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            int status = (int)response.StatusCode;
            string detail = status switch
            {
                401 or 403 => "API 키와 모델 접근 권한을 확인하세요.",
                429 => "API 사용량 한도와 결제 설정을 확인하세요.",
                _ => "잠시 후 자막을 다시 켜 보세요."
            };
            throw new InvalidOperationException(localServer is null
                ? $"{Provider} 번역 요청에 실패했습니다 (HTTP {status}). {detail}"
                : $"Qwen3-4B 로컬 번역에 실패했습니다 (HTTP {status}).");
        }

        try
        {
            using var completion = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellation)
                .ConfigureAwait(false);
            var root = completion?.RootElement ?? throw new JsonException();
            string? translated = Provider != CaptionProvider.Claude
                ? root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()
                : root.GetProperty("content").EnumerateArray()
                    .FirstOrDefault(block => block.GetProperty("type").GetString() == "text")
                    .GetProperty("text").GetString();
            using var translation = JsonDocument.Parse(translated ?? "{}");
            var lines = translation.RootElement.GetProperty("translations").EnumerateArray().ToArray();
            if (lines.Length != captions.Length || lines.Any(line => string.IsNullOrWhiteSpace(line.GetString())))
                throw new JsonException();
            return captions.Select((caption, index) => caption with { Text = lines[index].GetString()!.Trim() }).ToArray();
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidOperationException($"{(localServer is null ? Provider.ToString() : "Qwen3-4B")} 번역 응답을 자막에 적용할 수 없습니다.", error);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        try
        {
            return await client.SendAsync(request, cancellation).ConfigureAwait(false);
        }
        catch (HttpRequestException error)
        {
            throw new InvalidOperationException(localServer is null
                ? $"{Provider} API에 연결할 수 없습니다. 인터넷 연결을 확인하세요."
                : "Qwen3-4B 로컬 번역에 연결할 수 없습니다. 실시간 자막을 다시 켜 보세요.", error);
        }
    }

    private HttpRequestMessage BuildRequest(string instructions, string segments, int segmentCount)
    {
        var messages = new[] { new { role = "user", content = segments } };
        if (Provider == CaptionProvider.Claude)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
            {
                Content = JsonContent.Create(new
                {
                    model = "claude-haiku-4-5",
                    max_tokens = 512,
                    system = instructions,
                    messages,
                    output_config = new { format = new { type = "json_schema", schema = Schema } }
                })
            };
            request.Headers.Add("x-api-key", apiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");
            return request;
        }

        var conversation = messages.Prepend(new { role = "system", content = instructions });
        if (localServer is not null)
        {
            var localRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(localServer.Address, "v1/chat/completions"))
            {
                Content = JsonContent.Create(new
                {
                    model = "Qwen3-4B",
                    temperature = 0.2,
                    max_tokens = 512,
                    chat_template_kwargs = new { enable_thinking = false },
                    response_format = new
                    {
                        type = "json_object",
                        schema = TranslationSchema(new
                        {
                            type = "array",
                            items = new { type = "string", minLength = 1 },
                            minItems = segmentCount,
                            maxItems = segmentCount
                        })
                    },
                    messages = conversation
                })
            };
            localRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localServer.Token);
            return localRequest;
        }

        var openAiRequest = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = "gpt-4.1-mini",
                store = false,
                max_completion_tokens = 512,
                messages = conversation,
                response_format = new
                {
                    type = "json_schema",
                    json_schema = new { name = "subtitle_translations", strict = true, schema = Schema }
                }
            })
        };
        openAiRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return openAiRequest;
    }

    public void Dispose() => localServer?.Dispose();
}
