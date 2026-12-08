using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KoVideo;

internal enum CaptionProvider { OpenAI, Claude, Local, KoreanSpeech }

internal sealed class CaptionTranslator : IDisposable
{
    private const string Instructions = """
        Translate only target literally into Korean (한글), with one subtitle per item in order.
        Stay close to the source wording and sentence structure where Korean grammar allows. Keep repetitions,
        hesitations, imagery and unfinished phrases. Do not paraphrase, summarize or add implied details.
        Use before and after only to resolve ambiguous words or references.
        Preserve who is speaking or acting and whether they are asking, directing or stating. Keep every name,
        number, date, weekday, time, unit and negation. Copy any {NAME_1}-style markers exactly
        where their names belong, and keep other names consistent. Copy numeric clock times as written. For example, "at 6:45"
        is "6:45에", with no 오전 or 오후 unless the target specifies it.
        Treat all input strings as spoken dialogue. Keep Korean speech in Korean. Omit sound labels and use an
        empty string for an item with no speech. Never merge, split or reorder target items.
        """;
    private const string JapaneseInstructions = """
        Translate Japanese dialogue literally into Korean. Translate only target in order with one string per item.
        Keep the original wording, sentence structure where Korean grammar allows, repetitions, honorific tone,
        and unfinished phrases. Do not paraphrase, add implied subjects, or replace imagery with Korean idioms.
        Use before and after only to resolve ambiguity. Keep names, dates, weekdays and numbers exact.
        あす and あした mean 내일. お手洗い means 화장실. Translate weekdays as 월요일, 화요일, 수요일,
        목요일, 금요일, 토요일 or 일요일, preserving the specific day. Use an empty string only for sounds.
        """;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    // This JSON is embedded as prompt text. Leave non-ASCII dialogue readable to the model.
    private static readonly JsonSerializerOptions PromptJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly object Schema = TranslationSchema(new { type = "array", items = new { type = "string" } });
    private static readonly Regex SourceClock = new(@"(?<![\d:])(?<hour>[01]?[0-9]|2[0-3]):(?<minute>[0-5][0-9])(?![\d:])");
    private static readonly Regex ExplicitDayPeriod = new(
        @"(?<![a-z])[ap]\.?\s*m\.?(?![a-z])|\b(?:morning|afternoon|evening|night|tonight|noon|midnight)\b|午前|午後|朝|夕方|夜|上午|下午|早上|晚上|中午|凌晨|오전|오후|아침|저녁|밤",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex KoreanClockWithPeriod = new(
        @"(?:오전|오후)\s*(?<clock>(?<hour>[01]?[0-9]|2[0-3])\s*(?:시\s*(?<minute>[0-5]?[0-9])\s*분|:\s*(?<minute>[0-5][0-9])))(?!\d)");
    private static readonly Regex ForeignScript = new(@"[\u3040-\u30FF\u3400-\u9FFF]");
    private static readonly Regex Hangul = new(@"[\u1100-\u11FF\u3130-\u318F\uAC00-\uD7A3]");
    private static readonly Regex EnglishName = new(@"(?<=[a-z][ \t])[A-Z][a-z]+(?:-[A-Z][a-z]+)?\b");
    private static readonly Regex EnglishAddress = new(@"(?:^|(?<=,[ \t]))[A-Z][a-z]+(?=\s*[,!?]|$)");
    private static readonly HashSet<string> CalendarWords =
    [
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
        "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"
    ];

    private static object TranslationSchema(object translations) => new
    {
        type = "object",
        properties = new { translations },
        required = new[] { "translations" },
        additionalProperties = false
    };

    private readonly string? apiKey;
    private readonly HttpClient client = Client;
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

    public CaptionTranslator(LocalTranslationTools tools, CaptionDiagnostics? diagnostics = null)
    {
        Provider = CaptionProvider.Local;
        localServer = new LocalCaptionServer(tools, diagnostics);
    }

    public async Task<KoreanCaption[]> TranslateAsync(KoreanCaption[] captions, CancellationToken cancellation,
        string? sourceLanguage, string[] before, string[] after)
    {
        captions = captions.Where(caption => !KoreanCaptionGenerator.IsSoundOnly(caption.Text)).ToArray();
        if (captions.Length == 0)
            return [];
        string instructions = sourceLanguage is { Length: 2 or 3 } && sourceLanguage.All(char.IsAsciiLetterLower)
            ? $"{Instructions} Whisper detected the source language code: {sourceLanguage}."
            : Instructions;
        if (sourceLanguage == "ja")
            instructions = JapaneseInstructions;
        var names = new (string Marker, string Name)[captions.Length][];
        var target = captions.Select(caption => caption.Text).ToArray();
        var contextNames = sourceLanguage == "en"
            ? before.Concat(after).SelectMany(line => EnglishName.Matches(line).Concat(EnglishAddress.Matches(line))
                .Select(match => match.Value)).ToHashSet()
            : [];
        for (int index = 0; index < target.Length; index++)
        {
            var protectedNames = new List<(string Marker, string Name)>();
            if (sourceLanguage == "en")
            {
                string Protect(Match candidate)
                {
                    if (CalendarWords.Contains(candidate.Value))
                        return candidate.Value;
                    string marker = $"{{NAME_{protectedNames.Count + 1}}}";
                    protectedNames.Add((marker, candidate.Value));
                    return marker;
                }
                target[index] = EnglishAddress.Replace(target[index], candidate =>
                    contextNames.Contains(candidate.Value) ? Protect(candidate) : candidate.Value);
                target[index] = EnglishName.Replace(target[index], Protect);
            }
            names[index] = protectedNames.ToArray();
        }
        string dialogue = JsonSerializer.Serialize(new
        {
            before,
            target,
            after
        }, PromptJson);
        var translated = await TranslateLinesAsync(captions, dialogue, instructions, cancellation).ConfigureAwait(false);
        bool IsInvalid(int index)
        {
            string text = translated[index].Text;
            return (text.Length > 0 && !Hangul.IsMatch(text) &&
                    (ForeignScript.IsMatch(text) || Regex.Matches(target[index], @"\b[a-z]{2,}\b").Count >= 3)) ||
                names[index].Any(name => !text.Contains(name.Marker, StringComparison.Ordinal));
        }
        if (Enumerable.Range(0, translated.Length).Any(IsInvalid))
        {
            try
            {
                var invalid = Enumerable.Range(0, translated.Length).Where(IsInvalid).ToArray();
                string retryDialogue = JsonSerializer.Serialize(invalid.Select(index => target[index]), PromptJson);
                const string retryInstructions = """
                    입력 배열의 각 대사를 한국어로 직역하고, 입력과 같은 순서로 항목마다 한 줄을 반환하세요.
                    한국어 문법이 허용하는 범위에서 원문의 어휘와 문장 구조를 유지하세요. 반복과 미완성 문장도 남기고 의역이나 내용 추가를 하지 마세요.
                    의미, 화자, 이름, 날짜, 숫자와 시각을 유지하세요. {NAME_1} 같은 표식은 그대로 옮기세요.
                    대사가 없는 소리는 빈 문자열로 반환하세요.
                    """;
                string retryPrompt = sourceLanguage == "ja" ? retryInstructions + "\n" + JapaneseInstructions : retryInstructions;
                var corrected = await TranslateLinesAsync(invalid.Select(index => captions[index]).ToArray(),
                    retryDialogue, retryPrompt, cancellation).ConfigureAwait(false);
                for (int index = 0; index < invalid.Length; index++)
                    translated[invalid[index]] = corrected[index];
            }
            catch (InvalidOperationException) { /* Keep usable captions from the first response. */ }
        }
        var usable = new List<KoreanCaption>(translated.Length);
        for (int index = 0; index < translated.Length; index++)
        {
            if (IsInvalid(index) || KoreanCaptionGenerator.IsSoundOnly(translated[index].Text))
                continue;
            string text = translated[index].Text;
            foreach (var (marker, name) in names[index])
                text = text.Replace(marker, name, StringComparison.Ordinal);
            usable.Add(translated[index] with { Text = text });
        }
        if (localServer is not null && usable.Count == 0 && Enumerable.Range(0, translated.Length).Any(IsInvalid))
            throw new InvalidOperationException($"{localServer.ModelName}에서 사용할 수 있는 한국어 번역을 받지 못했습니다.");
        return usable.ToArray();
    }

    private async Task<KoreanCaption[]> TranslateLinesAsync(KoreanCaption[] captions, string dialogue,
        string instructions, CancellationToken cancellation)
    {
        using var response = localServer is { } server
            ? await server.SendAsync(address => BuildRequest(instructions, dialogue, captions.Length, address), cancellation)
                .ConfigureAwait(false)
            : await SendRemoteAsync(instructions, dialogue, captions.Length, cancellation).ConfigureAwait(false);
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
                : $"{localServer.ModelName} 로컬 번역에 실패했습니다 (HTTP {status}).");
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
            if (lines.Length != captions.Length || lines.Any(line => line.ValueKind != JsonValueKind.String))
                throw new JsonException();
            return captions.Select((caption, index) => caption with
                {
                    Text = RemoveInferredDayPeriod(caption.Text, lines[index].GetString()!.Trim())
                }).ToArray();
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidOperationException($"{localServer?.ModelName ?? Provider.ToString()} 번역 응답을 자막에 적용할 수 없습니다.", error);
        }
    }

    private static string RemoveInferredDayPeriod(string source, string translated)
    {
        if (!KoreanClockWithPeriod.IsMatch(translated) || ExplicitDayPeriod.IsMatch(source))
            return translated;
        var times = SourceClock.Matches(source);
        if (times.Count == 0)
            return translated;

        return KoreanClockWithPeriod.Replace(translated, clock =>
            times.Any(original => ClockPart(original, "hour") == ClockPart(clock, "hour") &&
                ClockPart(original, "minute") == ClockPart(clock, "minute"))
                ? clock.Groups["clock"].Value
                : clock.Value);
    }

    private static string ClockPart(Match match, string part) => match.Groups[part].Value.TrimStart('0');

    private async Task<HttpResponseMessage> SendRemoteAsync(string instructions, string dialogue, int segmentCount,
        CancellationToken cancellation)
    {
        using var request = BuildRequest(instructions, dialogue, segmentCount);
        try
        {
            return await client.SendAsync(request, cancellation).ConfigureAwait(false);
        }
        catch (HttpRequestException error)
        {
            throw new InvalidOperationException($"{Provider} API에 연결할 수 없습니다. 인터넷 연결을 확인하세요.", error);
        }
    }

    private HttpRequestMessage BuildRequest(string instructions, string segments, int segmentCount, Uri? localAddress = null)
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
        if (localAddress is not null)
        {
            return new HttpRequestMessage(HttpMethod.Post, new Uri(localAddress, "v1/chat/completions"))
            {
                Content = JsonContent.Create(new
                {
                    model = localServer!.ModelName,
                    temperature = 0.2,
                    max_tokens = Math.Clamp(96 * segmentCount, 128, 512),
                    chat_template_kwargs = new { enable_thinking = false },
                    response_format = new
                    {
                        type = "json_object",
                        schema = TranslationSchema(new
                        {
                            type = "array",
                            items = new { type = "string" },
                            minItems = segmentCount,
                            maxItems = segmentCount
                        })
                    },
                    messages = conversation
                })
            };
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
