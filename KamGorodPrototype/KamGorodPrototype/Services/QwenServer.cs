using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace KamGorodPrototype.Services;

internal sealed partial class QwenServer : IDisposable{
    private const string ModelFileName = "Qwen3-14B-Q4_K_M.gguf";
    private const string ModelAlias = "kamgorod-qwen";
    private const int ContextSize = 16384;
    private const int GroupAnswerTokens = 1536;
    private const int EvidenceAnswerTokens = 2048;
    private const int TokenMargin = 128;

    private readonly string _projectRoot;
    private readonly string _apiKey = Convert.ToHexString(
        RandomNumberGenerator.GetBytes(24));

    private readonly HttpClient _http = new(new HttpClientHandler { UseProxy = false }){

        Timeout = TimeSpan.FromMinutes(20)
    };

    private readonly Queue<string> _recentErrors = new();
    private Process? _process;
    private int _requests;

    public QwenServer(string projectRoot){
        _projectRoot = projectRoot;
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _apiKey);
    }

    public async Task StartAsync(CancellationToken cancellationToken){
        string runtimeDir = Path.Combine(_projectRoot, "analysis", "runtime");
        string exe = Path.Combine(runtimeDir, "llama-server.exe");
        string model = Path.Combine(
            _projectRoot, "analysis", "models", ModelFileName);

        if (!File.Exists(exe))
            throw new FileNotFoundException("Не найден движок Qwen.", exe);

        if (!File.Exists(model))
            throw new FileNotFoundException("Не найден файл модели Qwen.", model);

        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)){
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            _http.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        }

        try{
            await StartEngineAsync(exe, model, false, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            (ex is InvalidOperationException or TimeoutException) &&
            !ex.Message.Contains("bind", StringComparison.OrdinalIgnoreCase)){
            Diagnostic?.Invoke($"Автовыбор устройства: {ex.Message}. Повтор на CPU.");
            await StartEngineAsync(exe, model, true, cancellationToken);
        }
    }

    private async Task StartEngineAsync(string exe, string model, bool cpuOnly, CancellationToken cancellationToken){
        var devices = new System.Collections.Concurrent.ConcurrentQueue<string>();
        lock (_recentErrors) _recentErrors.Clear();
        var startInfo = new ProcessStartInfo{
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        string[] arguments ={
            "-m", model,
            "--alias", ModelAlias,
            "--host", "127.0.0.1",
            "--port", _http.BaseAddress!.Port.ToString(),
            "-c", ContextSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-np", "1",
            "--fit", "on",
            "--reasoning", "off",
            "--no-warmup",
            "--no-webui",
            "--api-key", _apiKey
        };

        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        if (cpuOnly){
            foreach (string arg in new[] { "--device", "none", "-ngl", "0" })
                startInfo.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = startInfo };
        process.ErrorDataReceived += (_, e) =>{
            if (string.IsNullOrWhiteSpace(e.Data))
                return;

            if (e.Data.Contains("using device", StringComparison.OrdinalIgnoreCase) ||
                e.Data.Contains("offloaded", StringComparison.OrdinalIgnoreCase) ||
                e.Data.Contains("model buffer size", StringComparison.OrdinalIgnoreCase))
                devices.Enqueue(e.Data.Trim());

            lock (_recentErrors){
                _recentErrors.Enqueue(e.Data.Replace(_apiKey, "***"));
                if (_recentErrors.Count > 12)
                    _recentErrors.Dequeue();
            }
        };

        try{
            cancellationToken.ThrowIfCancellationRequested();
            Diagnostic?.Invoke($"Загрузка Qwen ({(cpuOnly ? "CPU" : "автовыбор")}), порт {_http.BaseAddress!.Port}.");
            process.Start();
            _process = process;
            process.BeginErrorReadLine();

            using var deadline =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));

            var progress = Stopwatch.StartNew();
            while (true){
                if (progress.Elapsed.TotalSeconds >= 15){
                    string last;
                    lock (_recentErrors) last = _recentErrors.LastOrDefault() ?? "Ожидание сообщения движка.";
                    Diagnostic?.Invoke($"Загрузка Qwen: {last}");
                    progress.Restart();
                }
                cancellationToken.ThrowIfCancellationRequested();

                if (process.HasExited){
                    string details;
                    lock (_recentErrors)
                        details = string.Join(Environment.NewLine, _recentErrors);

                    throw new InvalidOperationException(
                        $"Сервер Qwen завершился с кодом {process.ExitCode}.\n{details}");
                }

                try{
                    using var health = await _http.GetAsync("health", deadline.Token);
                    if (health.IsSuccessStatusCode){
                        using var models = await _http.GetAsync("v1/models", deadline.Token);
                        if (models.IsSuccessStatusCode){
                            var json = await models.Content.ReadFromJsonAsync<JsonElement>(
                                cancellationToken: deadline.Token);

                            if (json.GetProperty("data").EnumerateArray().Any(
                                entry => entry.GetProperty("id").GetString() == ModelAlias))
                                return;
                        }
                    }
                }
                catch (HttpRequestException){
                    // При старте процессу нужно время, прежде чем он откроет порт.
                }

                await Task.Delay(500, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested){
            StopProcess();
            string details;
            lock (_recentErrors) details = string.Join(Environment.NewLine, _recentErrors);
            throw new TimeoutException($"Qwen не загрузилась за 5 минут ({(cpuOnly ? "CPU" : "автовыбор")}).\n{details}");
        }
        catch{
            if (_process is null)
                process.Dispose();
            else
                StopProcess();

            throw;
        }
    }

    public event Action<string>? AnalysisStageChanged;
    public event Action<string>? Diagnostic;

    private sealed record Segment(int Id, string Time, string Text, string? Attribution){
        public string Input => Attribution is null ? $"{Id}|{Text}" : $"{Id}|{Attribution}|{Text}";
    }

    private static async Task<Segment[]> ReadSegmentsAsync(string jsonPath, CancellationToken token) {
        await using var file = File.OpenRead(jsonPath);
        using var document = await JsonDocument.ParseAsync(file, cancellationToken: token);
        var lines = new List<Segment>();
        int id = 0;

        foreach(var segment in document.RootElement.GetProperty("segments").EnumerateArray()) {
            id++;
            string? text = segment.GetProperty("text").GetString();
            if (string.IsNullOrWhiteSpace(text))
                continue;
            double start = segment.GetProperty("start").GetDouble();
            double end = segment.GetProperty("end").GetDouble();
            string? attribution = null;
            if (segment.TryGetProperty("role", out var role)){
                string? speaker = segment.TryGetProperty("speaker_id", out var idValue) ? idValue.GetString() : null;
                attribution = $"{speaker ?? "?"}/{role.GetString()}";
            }
            lines.Add(new Segment(id, $"[{FormatTime(start)}-{FormatTime(end)}]", text.Trim(), attribution));
        }
        if (lines.Count == 0)
            throw new InvalidDataException("В звонке нет распознанной речи.");
        return lines.ToArray();
    }

    private static string FormatTime(double seconds) {
        var time = TimeSpan.FromSeconds(seconds);
        return $"{(int)time.TotalHours:D2}:{time.Minutes:D2}:{time.Seconds:D2}";
    }

   private static List<(string Title, string Instruction)> ReadChecklistGroups(string checklist){
        string[] lines = checklist.Replace("\r\n", "\n").Split('\n');
        int criteria = Array.FindIndex(lines, line => line.Trim() == "КРИТЕРИИ");
        int format = Array.FindIndex(lines, line => line.Trim() == "ФОРМАТ ОТВЕТА");
        if (criteria < 0 || format <= criteria)
            throw new InvalidDataException(
                "В checklist.txt нужны отдельные строки КРИТЕРИИ и ФОРМАТ ОТВЕТА.");
        string generalRules = string.Join("\n", lines[..criteria]);
        string[] prefixes = { "A1.", "A2.", "A3.", "A4.", "A5.", "A6.", "B.", "C." };
        var starts = new List<int>();
        int searchFrom = criteria + 1;
        foreach (string prefix in prefixes){
            int index = Array.FindIndex(lines, searchFrom, format - searchFrom,
                line => line.TrimStart().StartsWith(prefix + " ", StringComparison.Ordinal));
            if (index < 0)
                throw new InvalidDataException($"В checklist.txt отсутствует заголовок {prefix}");
            starts.Add(index);
            searchFrom = index + 1;
        }
        var groups = new List<(string Title, string Instruction)>();
        for (int i = 0; i < starts.Count; i++){
            int start = starts[i];
            int end = i + 1 < starts.Count ? starts[i + 1] : format;
            string section = string.Join("\n", lines[start..end]);

            string instruction = generalRules + "\n\n" + section;
            groups.Add((lines[start].Trim(), instruction));
        }
        return groups;
    }

    private static object[] MakeMessages(string instruction, string text) => new object[]{
        new { role = "system", content = instruction + "\nЕсли у реплики есть разметка SPEAKER/роль, учитывай её как предположение. При неопределённом или противоречивом авторстве, когда от него зависит оценка, ставь Д (недостаточно данных). В режиме извлечения событий укажи неизвестного автора." },
        new { role = "user", content = "Транскрипт звонка:\n" + text }
        };

    private async Task<JsonElement> PostJsonAsync(string route, object body, CancellationToken token){
        Diagnostic?.Invoke($"Отправлен POST /{route}");
        using var response = await _http.PostAsJsonAsync(route, body, token);
        Diagnostic?.Invoke($"/{route}: HTTP {(int)response.StatusCode}");
        if (!response.IsSuccessStatusCode){
            string details = await response.Content.ReadAsStringAsync(token);
            throw new HttpRequestException(
                $"{route}: HTTP {(int)response.StatusCode}.\n{details}");
        }
        return await response.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: token);
    }

    private async Task<bool> FitsAsync(string instruction, string text, int answerTokens, CancellationToken token){
        var rendered = await PostJsonAsync("apply-template", new{
            messages = MakeMessages(instruction, text)
        }, token);
        string formatted = rendered.GetProperty("prompt").GetString()
            ?? throw new InvalidDataException("Сервер не вернул шаблон запроса.");
        var counted = await PostJsonAsync("tokenize", new{
            content = formatted,
            add_special = false,
            parse_special = true
        }, token);
        int inputTokens = counted.GetProperty("tokens").GetArrayLength();
        Diagnostic?.Invoke($"Вход {inputTokens}, резерв ответа {answerTokens}, запас {TokenMargin}, окно {ContextSize}.");
        return inputTokens + answerTokens + TokenMargin <= ContextSize;
    }

    private async Task<string?> GenerateAsync(string instruction, string text, int answerTokens, CancellationToken token, Func<string, bool>? acceptLine = null, Func<bool>? allReceived = null){
        _requests++;
        var elapsed = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_http.Timeout);
        var callerToken = token;
        token = deadline.Token;
        try{
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions");
        request.Content = JsonContent.Create(new{
            model = ModelAlias,
            stream = true,
            stream_options = new { include_usage = true },
            max_tokens = answerTokens,
            messages = MakeMessages(instruction, text)
        });
        Diagnostic?.Invoke($"Запрошена генерация, максимум {answerTokens} токенов. Ожидание сервера.");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        Diagnostic?.Invoke($"Генерация: HTTP {(int)response.StatusCode}. Чтение ответа.");

        if (!response.IsSuccessStatusCode){
            string details = await response.Content.ReadAsStringAsync(token);
            if ((int)response.StatusCode == 400 &&
                details.Contains("exceed_context_size_error", StringComparison.Ordinal)){
                Diagnostic?.Invoke("Сервер отклонил размер запроса. Переход к меньшему заданию.");
                return null;
            }
            throw new HttpRequestException(
                $"Qwen вернула HTTP {(int)response.StatusCode}.\n{details}");
        }
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        var answer = new System.Text.StringBuilder();
        int lineStart = 0, lastAccepted = 0;
        int pieces = 0, reasoningChars = 0;
        int? lastUsage = null;
        bool firstContent = false;
        string serverSpeed = "н/д";
        var interval = Stopwatch.StartNew();
        string? finish = null;
        string? line;
        while ((line = await reader.ReadLineAsync(token)) is not null){
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") break;
            using var chunk = JsonDocument.Parse(data);
            var root = chunk.RootElement;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object &&
                usage.TryGetProperty("completion_tokens", out var tokens) && tokens.TryGetInt32(out var generated))
                lastUsage = generated;
            if (root.TryGetProperty("timings", out var timing) && timing.TryGetProperty("predicted_per_second", out var speed))
                serverSpeed = speed.ToString();
            if (root.TryGetProperty("error", out var error))
                throw new InvalidDataException($"Ошибка генерации: {error}");
            var choices = root.GetProperty("choices");
            if (choices.GetArrayLength() == 0) continue;
            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                finish = reason.GetString();
            var delta = choice.GetProperty("delta");
            int previousLength = answer.Length;
            if (delta.TryGetProperty("content", out var content))
                answer.Append(content.GetString());
            if (answer.Length > previousLength){
                deadline.CancelAfter(_http.Timeout);
                if (acceptLine != null){
                    for (int i = previousLength; i < answer.Length; i++){
                        if (answer[i] != '\n') continue;
                        if (acceptLine(answer.ToString(lineStart, i - lineStart))) lastAccepted = i + 1;
                        lineStart = i + 1;
                    }
                    if (allReceived?.Invoke() == true) return answer.ToString();
                    if (answer.Length - lastAccepted >= 768){
                        Diagnostic?.Invoke("768 символов без новой корректной строки. Завершаю этот запрос.");
                        return null;
                    }
                }
            }
            if (!firstContent && answer.Length > 0){
                firstContent = true;
                Diagnostic?.Invoke($"Первый текст через {elapsed.Elapsed.TotalSeconds:F1} с.");
            }
            if (delta.TryGetProperty("reasoning_content", out var thinking))
                reasoningChars += thinking.GetString()?.Length ?? 0;
            pieces++;
            if (pieces == 1 || interval.Elapsed.TotalSeconds >= 3){
                Diagnostic?.Invoke($"Получено частей потока: {pieces}; символов отчёта: {answer.Length}, рассуждения: {reasoningChars}.");
                interval.Restart();
            }
        }
        Diagnostic?.Invoke($"Поток завершён: {finish ?? "причина не получена"}, символов отчёта: {answer.Length}.");
        Diagnostic?.Invoke($"Запрос №{_requests}: {elapsed.Elapsed.TotalSeconds:F1} с; токены: {lastUsage?.ToString() ?? "н/д"}; скорость сервера: {serverSpeed} ток/с.");
        if (finish == "length"){
            Diagnostic?.Invoke("Исчерпан лимит ответа. Переход к меньшему заданию.");
            return null;
        }
        if (finish != "stop")
            throw new InvalidDataException("Поток Qwen завершился без подтверждения полного ответа.");
        string report = answer.ToString();
        if (string.IsNullOrWhiteSpace(report))
            throw new InvalidDataException("Qwen вернула пустой ответ.");
        if (acceptLine != null && lineStart < answer.Length) acceptLine(report[lineStart..]);
        return report;
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested){
            Diagnostic?.Invoke("Истекло время ожидания ответа Qwen.");
            if (acceptLine != null) return null;
            throw new TimeoutException("Движок Qwen не прислал текст за 20 минут.");
        }
    }


    private const string EvidencePrompt = """
        Ты извлекаешь наблюдаемые события из фрагмента звонка.
        Это только часть разговора. Финальные оценки менеджеру не выставляй.

        Ищи события по направлениям:
        • квалификация: численность, оборот, общий порядок оплаты;
        • конкуренты, ИРО, причины выбора и условия партнёрства;
        • возражение клиента и ответ менеджера;
        • потребность ЛПР, программы, количество слушателей, безопасность,
          узкие специалисты, ПП;
        • презентация ценности, РИНО, Сколково, предложение партнёрства;
        • цена, условия сделки, способ оплаты, дальнейшие действия и сроки;
        • активное слушание, прямые обращения по имени, инфоповод;
        • приветствие, прощание, вежливость и понятность речи.

        Формат каждой строки:
        исходные числовые номера реплик | наблюдаемое событие | кто сказал | короткая точная цитата.

        Отдельно фиксируй прямые обращения к ЛПР с номером каждого сегмента.
        Различай вопрос менеджера, слова клиента, предложение и подтверждение.
        Если ответ на возражение находится за границей фрагмента, зафиксируй
        само возражение. Не додумывай продолжение. Отсутствие события в этой
        части не означает отсутствия во всём звонке.
        """;

    private async Task CollectEvidenceAsync(Segment[] segments, int start, int end,
        List<string> evidence, CancellationToken token){
        token.ThrowIfCancellationRequested();
        int count = end - start;
        AnalysisStageChanged?.Invoke($"сегменты {start + 1}–{end} из {segments.Length}");
        string text = string.Join("\n", segments.Skip(start).Take(count).Select(s => s.Input));
        if (await FitsAsync(EvidencePrompt, text, EvidenceAnswerTokens, token)){
            string? result = await GenerateAsync(
                EvidencePrompt, text, EvidenceAnswerTokens, token);
            if (result is not null){
                evidence.Add(
                    $"## Фрагмент {evidence.Count + 1}\n\n" +
                    $"От {segments[start].Id} до {segments[end - 1].Id}\n\n" +
                    result);
                return;
            }
        }

        if (count == 1){
            throw new InvalidDataException(
                $"Не удалось обработать даже один сегмент {segments[start].Id}. " +
                "Проверьте длину сегмента и лимит ответа. Разбор не завершён.");
        }
        int middle = start + count / 2;
        int overlap = count >= 6 ? 1 : 0;
        await CollectEvidenceAsync(segments, start, middle + overlap, evidence, token);
        await CollectEvidenceAsync(segments, middle - overlap, end, evidence, token);
    }

    private void StopProcess(){
        var process = _process;
        _process = null;

        if (process is null)
            return;

        try{
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException){
            // Процесс уже завершился.
        }
        finally{
            process.Dispose();
        }
    }

    public void Dispose(){
        StopProcess();
        _http.Dispose();
    }
}

